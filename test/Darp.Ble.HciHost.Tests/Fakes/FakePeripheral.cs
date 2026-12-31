using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Testing;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> The GATT server of a peripheral at the other end of a link, answering from an attribute table </summary>
internal sealed class FakePeripheral
{
    private readonly FakeController _controller;
    private readonly List<Attribute> _attributes = [];
    private readonly Queue<HciMessage> _held = new();
    private readonly Dictionary<ushort, AttErrorCode> _errors = [];
    private readonly Lock _lock = new();
    private TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> Creates the peripheral, which answers on the link from then on </summary>
    public FakePeripheral(FakeController controller, ushort handle)
    {
        _controller = controller;
        Handle = handle;
        _ = ServeAsync(controller.ReadPdusOf(handle));
    }

    public ushort Handle { get; }

    /// <summary> The MTU this peripheral agrees on, which its answers fill at most </summary>
    public ushort Mtu { get; set; } = 65;

    /// <summary> Whether answers wait for <see cref="ReleaseAsync"/> </summary>
    public bool HoldAnswers { get; set; }

    /// <summary> Answers a request with a PDU in hex, e.g. a malformed one; null answers it from the attribute table </summary>
    public Func<byte[], string?>? Script { get; set; }

    /// <summary> The ATT PDUs the host sent on this link, reassembled, in order </summary>
    public List<byte[]> Received { get; } = [];

    /// <summary> Adds a primary service; returns its handles through the builder </summary>
    public FakePeripheral AddService(BleUuid uuid, Action<ServiceBuilder> build)
    {
        var start = (ushort)(_attributes.Count + 1);
        var declaration = new Attribute(start, 0x2800, uuid.ToByteArray());
        _attributes.Add(declaration);
        build(new ServiceBuilder(this));
        declaration.GroupEnd = (ushort)_attributes.Count;
        return this;
    }

    /// <summary> Removes every service, so the ones added next take over the handles from the first one on </summary>
    public FakePeripheral RemoveServices()
    {
        _attributes.Clear();
        return this;
    }

    /// <summary> Changes the value of an attribute </summary>
    public void SetValue(ushort attributeHandle, byte[] value) => _attributes[attributeHandle - 1].Value = value;

    /// <summary> Waits until the received PDUs fulfil the condition </summary>
    public Task WaitForReceivedAsync(
        Func<IReadOnlyList<byte[]>, bool> condition,
        [CallerArgumentExpression(nameof(condition))] string awaited = ""
    ) => WaitForAsync(condition).WithWatchdog(awaited);

    private async Task WaitForAsync(Func<IReadOnlyList<byte[]>, bool> condition)
    {
        while (true)
        {
            Task received;
            lock (_lock)
            {
                if (condition(Received))
                    return;
                received = _received.Task;
            }
            await received;
        }
    }

    /// <summary> The value of an attribute, e.g. after the host wrote it </summary>
    public byte[] ValueOf(ushort attributeHandle) => _attributes[attributeHandle - 1].Value;

    /// <summary> Answers every request for the attribute with the given error </summary>
    public void Fail(ushort attributeHandle, AttErrorCode error) => _errors[attributeHandle] = error;

    /// <summary> Sends the oldest held answer </summary>
    public Task ReleaseAsync()
    {
        HciMessage answer;
        lock (_lock)
            answer = _held.Dequeue();
        return _controller.PushAsync(answer);
    }

    /// <summary> Sends a notification </summary>
    public Task NotifyAsync(ushort valueHandle, byte[] value) =>
        _controller.PushAsync(
            HciMessages.AttToHost(Handle, new AttHandleValueNtf { Handle = valueHandle, Value = value })
        );

    /// <summary> Takes the link down from the peripheral's side </summary>
    public Task DisconnectAsync(HciCommandStatus reason = HciCommandStatus.RemoteUserTerminatedConnection) =>
        _controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle, reason));

    private async Task ServeAsync(ChannelReader<byte[]> requests)
    {
        await foreach (byte[] pdu in requests.ReadAllAsync())
            await OnPduAsync(pdu);
    }

    private async Task OnPduAsync(byte[] pdu)
    {
        HciMessage? answer = Answer(pdu);
        TaskCompletionSource received;
        lock (_lock)
        {
            Received.Add(pdu);
            received = _received;
            _received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Held before a test learns of the request, so it can release the answer right away
            if (answer is not null && HoldAnswers)
            {
                _held.Enqueue(answer);
                answer = null;
            }
        }
        received.TrySetResult();
        if (answer is not null)
            await _controller.PushAsync(answer);
    }

    private HciMessage? Answer(byte[] pdu)
    {
        if (Script?.Invoke(pdu) is { } scripted)
            return HciMessages.AttToHost(Handle, Convert.FromHexString(scripted));
        var opCode = (AttOpCode)pdu[0];
        ReadOnlySpan<byte> body = pdu.AsSpan(1);
        switch (opCode)
        {
            case AttOpCode.ATT_EXCHANGE_MTU_REQ:
                return HciMessages.AttExchangeMtuResponse(Handle, Mtu);
            case AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ
            or AttOpCode.ATT_READ_BY_TYPE_REQ
            or AttOpCode.ATT_FIND_INFORMATION_REQ:
                return Find(opCode, body) ?? Error(opCode, ReadUInt16(body), AttErrorCode.AttributeNotFoundError);
            case AttOpCode.ATT_READ_REQ
            or AttOpCode.ATT_READ_BLOB_REQ
            or AttOpCode.ATT_WRITE_REQ
            or AttOpCode.ATT_WRITE_CMD:
                return Access(opCode, ReadUInt16(body), body[2..]);
            default:
                // Answers to the peripheral's own requests, e.g. the host's MTU response
                return null;
        }
    }

    /// <summary> Answers with the attributes in the range of the request, as many as fit; null when there is none </summary>
    private HciMessage? Find(AttOpCode opCode, ReadOnlySpan<byte> body)
    {
        ushort start = ReadUInt16(body);
        ushort end = ReadUInt16(body[2..]);
        Attribute[] matches = [.. _attributes.Where(a => a.Handle >= start && a.Handle <= end)];
        if (opCode is AttOpCode.ATT_FIND_INFORMATION_REQ)
        {
            return matches.Length == 0
                ? null
                : HciMessages.AttFindInformationResponse(
                    Handle,
                    [
                        .. matches
                            .Take((Mtu - 2) / 4)
                            .Select(a => new AttFindInformationData(a.Handle, BitConverter.GetBytes(a.Type))),
                    ]
                );
        }
        ushort type = ReadUInt16(body[4..]);
        matches = [.. matches.Where(a => a.Type == type)];
        if (matches.Length == 0)
            return null;
        // One answer holds values of one length
        int length = matches[0].Value.Length;
        bool isGroup = opCode is AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ;
        int fitting = Math.Max(1, (Mtu - 2) / ((isGroup ? 4 : 2) + length));
        IEnumerable<Attribute> page = matches.TakeWhile(a => a.Value.Length == length).Take(fitting);
        return isGroup
            ? HciMessages.AttReadByGroupTypeResponse(
                Handle,
                [.. page.Select(a => new AttGroupTypeData(a.Handle, a.GroupEnd, a.Value))]
            )
            : HciMessages.AttReadByTypeResponse(
                Handle,
                [.. page.Select(a => new AttReadByTypeData(a.Handle, a.Value))]
            );
    }

    /// <summary> Reads or writes one attribute; null for a command, which has no answer </summary>
    private HciMessage? Access(AttOpCode opCode, ushort attributeHandle, ReadOnlySpan<byte> parameters)
    {
        bool isCommand = opCode is AttOpCode.ATT_WRITE_CMD;
        if (!isCommand && _errors.TryGetValue(attributeHandle, out AttErrorCode error))
            return Error(opCode, attributeHandle, error);
        if (attributeHandle == 0 || attributeHandle > _attributes.Count)
            return isCommand ? null : Error(opCode, attributeHandle, AttErrorCode.InvalidHandle);
        Attribute attribute = _attributes[attributeHandle - 1];
        switch (opCode)
        {
            case AttOpCode.ATT_READ_REQ:
                return HciMessages.AttToHost(Handle, new AttReadRsp { AttributeValue = Part(attribute.Value, 0) });
            case AttOpCode.ATT_READ_BLOB_REQ:
                ushort offset = ReadUInt16(parameters);
                return offset > attribute.Value.Length
                    ? Error(opCode, attributeHandle, AttErrorCode.InvalidOffsetError)
                    : HciMessages.AttToHost(
                        Handle,
                        new AttReadBlobRsp { PartAttributeValue = Part(attribute.Value, offset) }
                    );
            default:
                attribute.Value = parameters.ToArray();
                return isCommand ? null : HciMessages.AttToHost(Handle, new AttWriteRsp());
        }
    }

    /// <summary> What one answer holds of a value </summary>
    private ReadOnlyMemory<byte> Part(byte[] value, int offset) =>
        value.AsMemory(offset, Math.Min(value.Length - offset, Mtu - 1));

    private HciMessage Error(AttOpCode opCode, ushort attributeHandle, AttErrorCode error) =>
        HciMessages.AttErrorResponse(Handle, opCode, attributeHandle, error);

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);

    private ushort Add(ushort type, byte[] value)
    {
        var attributeHandle = (ushort)(_attributes.Count + 1);
        _attributes.Add(new Attribute(attributeHandle, type, value));
        return attributeHandle;
    }

    /// <summary> Builds the characteristics of a service </summary>
    public sealed class ServiceBuilder(FakePeripheral peripheral)
    {
        private readonly FakePeripheral _peripheral = peripheral;

        /// <summary> Adds a characteristic with a 16-bit UUID; one with notify or indicate gets a CCCD </summary>
        /// <returns> The handle of its value </returns>
        public ushort AddCharacteristic(ushort uuid, GattProperty properties, byte[]? value = null)
        {
            var valueHandle = (ushort)(_peripheral._attributes.Count + 2);
            byte[] declaration =
            [
                (byte)properties,
                (byte)valueHandle,
                (byte)(valueHandle >> 8),
                (byte)uuid,
                (byte)(uuid >> 8),
            ];
            _peripheral.Add(0x2803, declaration);
            _peripheral.Add(uuid, value ?? []);
            if ((properties & (GattProperty.Notify | GattProperty.Indicate)) is not GattProperty.None)
                _peripheral.Add(0x2902, [0x00, 0x00]);
            return valueHandle;
        }

        /// <summary> Adds a descriptor to the characteristic added last </summary>
        /// <returns> Its handle </returns>
        public ushort AddDescriptor(ushort uuid, byte[] value) => _peripheral.Add(uuid, value);
    }

    private sealed class Attribute(ushort handle, ushort type, byte[] value)
    {
        public ushort Handle { get; } = handle;
        public ushort Type { get; } = type;
        public byte[] Value { get; set; } = value;
        public ushort GroupEnd { get; set; }
    }
}
