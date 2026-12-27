using System.Buffers.Binary;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The advertising sets of a fake controller, which refuses what a controller refuses (Core Vol 4 Part E 7.8.52 to 7.8.59) </summary>
/// <remarks> By default it takes every interval and any length of data; a real controller has limits of its own </remarks>
internal sealed class FakeAdvertisingSets
{
    public const HciOpCode SetAddress = HciOpCode.HCI_LE_SET_ADVERTISING_SET_RANDOM_ADDRESS;
    public const HciOpCode SetParameters = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1;
    public const HciOpCode SetData = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA;
    public const HciOpCode SetScanResponse = HciOpCode.HCI_LE_Set_Extended_Scan_Response_Data;
    public const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
    public const HciOpCode Remove = HciOpCode.HCI_LE_Remove_Advertising_Set;

    private const byte Success = 0x00;
    private const byte CommandDisallowed = 0x0C;
    private const byte UnsupportedParameterValue = 0x11;
    private const byte UnknownAdvertisingIdentifier = 0x42;
    private const byte PacketTooLong = 0x45;

    // Bits of the event properties
    private const byte Connectable = 0b001;
    private const byte Scannable = 0b010;

    // Guards the fields below: the host sends commands on any thread
    private readonly Lock _lock = new();
    private readonly Dictionary<byte, Set> _sets = [];
    private readonly Dictionary<HciOpCode, byte> _refusals = [];
    private readonly HashSet<HciOpCode> _lost = [];

    public FakeAdvertisingSets(FakeController controller)
    {
        // The answer to the parameters also has the selected power
        controller.Answer(SetParameters, command => Run(command, SetParameters, Configure, returned: [0x00]));
        controller.Answer(SetAddress, command => Run(command, SetAddress, ChangeAddress));
        controller.Answer(SetData, command => Run(command, SetData, set => ChangeData(set, isScanResponse: false)));
        controller.Answer(SetScanResponse, command =>
            Run(command, SetScanResponse, set => ChangeData(set, isScanResponse: true))
        );
        controller.Answer(Enable, command => Run(command, Enable, EnableOrDisable));
        controller.Answer(Remove, command => Run(command, Remove, RemoveSet));
    }

    /// <summary> The handles of the sets that advertise </summary>
    public IReadOnlyList<byte> OnAir
    {
        get
        {
            lock (_lock)
                return [.. _sets.Where(set => set.Value.OnAir is not null).Select(set => set.Key).Order()];
        }
    }

    /// <summary> The shortest advertising interval the controller supports, in units of 0.625 ms </summary>
    public int ShortestInterval { get; init; }

    /// <summary> The most data the controller fits into the air time of an advertisement </summary>
    public int LongestData { get; init; } = int.MaxValue;

    /// <summary> What the set with this handle sends, or null while it does not advertise </summary>
    public Transmission? Sent(byte handle)
    {
        lock (_lock)
            return _sets.GetValueOrDefault(handle)?.OnAir;
    }

    /// <summary> Refuses this command from now on </summary>
    public void Refuse(HciOpCode opCode, HciCommandStatus status)
    {
        lock (_lock)
            _refusals[opCode] = (byte)status;
    }

    /// <summary> Refuses nothing any more but what a controller refuses </summary>
    public void Accept()
    {
        lock (_lock)
            _refusals.Clear();
    }

    /// <summary> Runs the next command of this kind, but its answer is lost; the controller still takes the commands after it </summary>
    public void LoseNextAnswer(HciOpCode opCode)
    {
        lock (_lock)
            _lost.Add(opCode);
    }

    private HciMessage[] Run(HciMessage command, HciOpCode opCode, Func<byte[], byte> run, params byte[] returned)
    {
        lock (_lock)
        {
            // The parameters follow the opcode and the length
            if (!_refusals.TryGetValue(opCode, out byte status))
                status = run(command.PduBytes[3..]);
            if (_lost.Remove(opCode))
                return [FakeController.CommandStatus(HciOpCode.None)];
            byte[] answer = [0x01, .. BitConverter.GetBytes((ushort)opCode), status, .. returned];
            return [HciMessage.CommandCompleteEventToHost(Convert.ToHexString(answer))];
        }
    }

    private byte Configure(byte[] parameters)
    {
        Set set = _sets.GetValueOrDefault(parameters[0], new Set());
        if (set.OnAir is not null)
            return CommandDisallowed;
        // The handle, the event properties, the shortest and the longest interval of three bytes each
        int interval = BinaryPrimitives.ReadInt32LittleEndian([.. parameters.AsSpan(6, 3), 0]);
        if (interval < ShortestInterval)
            return UnsupportedParameterValue;
        _sets[parameters[0]] = set with { Properties = parameters[1], Interval = interval };
        return Success;
    }

    private byte ChangeAddress(byte[] parameters)
    {
        if (!_sets.TryGetValue(parameters[0], out Set? set))
            return UnknownAdvertisingIdentifier;
        if (set.OnAir is not null && (set.Properties & Connectable) is not 0)
            return CommandDisallowed;
        // Goes on air with the next enable (7.8.52)
        _sets[parameters[0]] = set with { Address = Convert.ToHexString(parameters.AsSpan(1, 6)) };
        return Success;
    }

    private byte ChangeData(byte[] parameters, bool isScanResponse)
    {
        if (!_sets.TryGetValue(parameters[0], out Set? set))
            return UnknownAdvertisingIdentifier;
        // The handle, the operation, the fragment preference, the length
        string data = Convert.ToHexString(parameters.AsSpan(4, parameters[3]));
        bool isTooLong = parameters[3] > LongestData;
        // Data that are too long discard the earlier data too (7.8.54 and 7.8.55)
        if (isTooLong)
            data = "";
        set = isScanResponse ? set with { ScanResponse = data } : set with { Data = data };
        if (set.OnAir is { } sent)
            set = set with { OnAir = sent with { Data = set.Data, ScanResponse = set.ScanResponse } };
        _sets[parameters[0]] = set;
        return isTooLong ? PacketTooLong : Success;
    }

    private byte EnableOrDisable(byte[] parameters)
    {
        // Enable, the number of sets, the handle
        if (!_sets.TryGetValue(parameters[2], out Set? set))
            return UnknownAdvertisingIdentifier;
        if (parameters[0] is 0x00)
        {
            _sets[parameters[2]] = set with { OnAir = null };
            return Success;
        }
        // Scannable extended advertising needs a scan response (7.8.56)
        if (set.Properties is Scannable && set.ScanResponse.Length is 0)
            return CommandDisallowed;
        _sets[parameters[2]] = set with
        {
            OnAir = new Transmission(set.Interval, set.Address, set.Data, set.ScanResponse),
        };
        return Success;
    }

    private byte RemoveSet(byte[] parameters)
    {
        if (!_sets.TryGetValue(parameters[0], out Set? set))
            return UnknownAdvertisingIdentifier;
        if (set.OnAir is not null)
            return CommandDisallowed;
        _sets.Remove(parameters[0]);
        return Success;
    }

    /// <summary> What a set sends; the address as the bytes of the command, the interval in units of 0.625 ms </summary>
    internal sealed record Transmission(int Interval, string Address, string Data, string ScanResponse);

    /// <summary> What the controller holds of a set, and what of it is on air </summary>
    private sealed record Set
    {
        public byte Properties { get; init; }
        public int Interval { get; init; }
        public string Address { get; init; } = "";
        public string Data { get; init; } = "";
        public string ScanResponse { get; init; } = "";
        public Transmission? OnAir { get; init; }
    }
}
