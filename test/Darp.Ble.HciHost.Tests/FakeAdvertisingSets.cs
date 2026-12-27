using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The advertising sets of a fake controller, which refuses what a controller refuses (Core Vol 4 Part E 7.8.52 to 7.8.59) </summary>
internal sealed class FakeAdvertisingSets
{
    public const HciOpCode SetAddress = HciOpCode.HCI_LE_SET_ADVERTISING_SET_RANDOM_ADDRESS;
    public const HciOpCode SetParameters = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1;
    public const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
    public const HciOpCode Remove = HciOpCode.HCI_LE_Remove_Advertising_Set;

    private const byte Success = 0x00;
    private const byte CommandDisallowed = 0x0C;
    private const byte UnknownAdvertisingIdentifier = 0x42;

    // Guards the fields below: the host sends commands on any thread
    private readonly Lock _lock = new();
    private readonly Dictionary<byte, bool> _isOnAirByHandle = [];
    private readonly Dictionary<HciOpCode, byte> _refusals = [];
    private readonly HashSet<HciOpCode> _lost = [];

    public FakeAdvertisingSets(FakeController controller)
    {
        // The answer to the parameters also has the selected power
        controller.Answer(SetParameters, command => Run(command, SetParameters, Configure, returned: [0x00]));
        controller.Answer(SetAddress, command => Run(command, SetAddress, ChangeAddress));
        controller.Answer(Enable, command => Run(command, Enable, EnableOrDisable));
        controller.Answer(Remove, command => Run(command, Remove, RemoveSet));
    }

    /// <summary> The handles of the sets that advertise </summary>
    public IReadOnlyList<byte> OnAir
    {
        get
        {
            lock (_lock)
                return [.. _isOnAirByHandle.Where(set => set.Value).Select(set => set.Key).Order()];
        }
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
        if (_isOnAirByHandle.GetValueOrDefault(parameters[0]))
            return CommandDisallowed;
        _isOnAirByHandle[parameters[0]] = false;
        return Success;
    }

    private byte ChangeAddress(byte[] parameters)
    {
        if (!_isOnAirByHandle.TryGetValue(parameters[0], out bool isOnAir))
            return UnknownAdvertisingIdentifier;
        return isOnAir ? CommandDisallowed : Success;
    }

    private byte EnableOrDisable(byte[] parameters)
    {
        // Enable, the number of sets, the handle
        if (!_isOnAirByHandle.ContainsKey(parameters[2]))
            return UnknownAdvertisingIdentifier;
        _isOnAirByHandle[parameters[2]] = parameters[0] is 0x01;
        return Success;
    }

    private byte RemoveSet(byte[] parameters)
    {
        if (!_isOnAirByHandle.TryGetValue(parameters[0], out bool isOnAir))
            return UnknownAdvertisingIdentifier;
        if (isOnAir)
            return CommandDisallowed;
        _isOnAirByHandle.Remove(parameters[0]);
        return Success;
    }
}
