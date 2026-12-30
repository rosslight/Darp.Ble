using System.Buffers.Binary;
using System.Threading.Channels;
using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Transport;

namespace Darp.Ble.HciHost.Verify;

/// <summary>
/// A controller for tests: answers commands by their opcode, records the traffic in order, and delivers
/// everything to the host on its own loop, like a transport's read thread
/// </summary>
internal sealed class FakeController : ITransportLayer
{
    // In real time, long enough for a busy machine; only a broken test ever waits this long
    private static readonly TimeSpan CommandLimit = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private readonly Dictionary<HciOpCode, Func<HciMessage, IEnumerable<HciMessage>>> _answers = [];
    private readonly List<HciMessage> _messages = [];

    // The commands whose answers are not queued for the host yet
    private readonly HashSet<HciMessage> _answering = new(ReferenceEqualityComparer.Instance);
    private readonly Channel<(HciMessage Message, TaskCompletionSource Delivered)> _toHost = Channel.CreateUnbounded<(
        HciMessage,
        TaskCompletionSource
    )>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<HciMessage> _aclToController = Channel.CreateUnbounded<HciMessage>();
    private Action<HciPacket>? _onReceived;
    private Action<Exception>? _onError;
    private Task? _loop;
    private int _recordFrom;

    // Why the transport takes no more packets
    private Exception? _failure;
    private TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary> Creates a controller that answers the host's setup and the commands without a connection </summary>
    public FakeController()
    {
        foreach ((HciOpCode opCode, string parameters) in DefaultCommandCompletes)
        {
            HciMessage answer = HciMessage.CommandCompleteEventToHost(parameters);
            _answers[opCode] = _ => [answer];
        }
        Answer(HciOpCode.HCI_Disconnect, command =>
            [CommandStatus(HciOpCode.HCI_Disconnect), DisconnectionComplete(command)]
        );
        Answer(HciOpCode.HCI_LE_Extended_Create_Connection_V1, _ =>
            [CommandStatus(HciOpCode.HCI_LE_Extended_Create_Connection_V1)]
        );
        Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ =>
            [HciMessage.CommandCompleteEventToHost("010E2000"), ConnectionCancelled()]
        );
    }

    /// <summary> The answers to the host's setup, by opcode </summary>
    public static IReadOnlyList<(HciOpCode OpCode, string Parameters)> DefaultCommandCompletes { get; } =
    [
        (HciOpCode.HCI_Reset, "01030C00"),
        (HciOpCode.HCI_Read_Local_Version_Information, "010110000D02110D59000211"),
        (HciOpCode.HCI_Set_Event_Mask, "01010C00"),
        (HciOpCode.HCI_LE_Set_Event_Mask, "01012000"),
        // 251 bytes per ACL packet, 3 packets in the controller
        (HciOpCode.HCI_LE_Read_Buffer_Size_V1, "01022000FB0003"),
        (HciOpCode.HCI_LE_Write_Suggested_Default_Data_Length, "01242000"),
        (HciOpCode.HCI_LE_Set_Random_Address, "01052000"),
        (HciOpCode.HCI_LE_Set_Extended_Scan_Parameters, "01412000"),
        (HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422000"),
        // 251 bytes of advertising data, 4 advertising sets
        (HciOpCode.HCI_LE_READ_MAXIMUM_ADVERTISING_DATA_LENGTH, "013A2000FB00"),
        (HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, "013B200004"),
        (HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1, "0136200000"),
        (HciOpCode.HCI_LE_SET_ADVERTISING_SET_RANDOM_ADDRESS, "01352000"),
        (HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA, "01372000"),
        (HciOpCode.HCI_LE_Set_Extended_Scan_Response_Data, "01382000"),
        (HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE, "01392000"),
        (HciOpCode.HCI_LE_Remove_Advertising_Set, "013C2000"),
    ];

    /// <summary> Whether every ACL packet from the host is reported back as completed at once; turn off to hold the controller's buffers </summary>
    public bool CompletePacketsAutomatically { get; set; } = true;

    /// <summary> Runs after each ACL packet of the host, on the thread that sent it: until it returns, the host does not go on </summary>
    public Action? OnAclSent { get; set; }

    /// <summary> The link of a peer that accepts no data: its packets stay in the controller's buffers </summary>
    public ushort? StalledLink { get; set; }

    /// <summary> What the transport throws for every ACL packet; it takes them when null </summary>
    public Exception? AclFailure { get; set; }

    /// <summary> The most data an ACL packet to the host holds; the controller splits longer ones. Null delivers them as they are </summary>
    public int? AclToHostLength { get; set; }

    /// <summary> The traffic since the last <see cref="StartRecording"/>, in order </summary>
    public IReadOnlyList<HciMessage> Messages
    {
        get
        {
            lock (_lock)
                return _messages.GetRange(_recordFrom, _messages.Count - _recordFrom);
        }
    }

    /// <summary> The commands the host sent since the last <see cref="StartRecording"/> </summary>
    public IReadOnlyList<HciOpCode> Commands =>
        [
            .. Messages
                .Where(message =>
                    message is { Direction: HciDirection.HostToController, Type: HciPacketType.HciCommand }
                )
                .Select(OpCodeOf),
        ];

    /// <summary> Forgets the traffic so far, e.g. the setup </summary>
    public void StartRecording()
    {
        lock (_lock)
            _recordFrom = _messages.Count;
    }

    /// <summary> Answers a command with the given messages; replaces the earlier answer </summary>
    public void Answer(HciOpCode opCode, Func<HciMessage, IEnumerable<HciMessage>> answer)
    {
        lock (_lock)
            _answers[opCode] = answer;
    }

    /// <summary> Answers a command with a command complete event of the given parameters, e.g. "01022000FB0003" </summary>
    public void AnswerCommandComplete(HciOpCode opCode, string parameters)
    {
        HciMessage answer = HciMessage.CommandCompleteEventToHost(parameters);
        Answer(opCode, _ => [answer]);
    }

    /// <summary> Waits until the host sent the command for the given time since the last <see cref="StartRecording"/> </summary>
    /// <returns> The command; its answer reaches the host before anything pushed afterwards </returns>
    /// <exception cref="TimeoutException"> The host did not send it within 30 s of real time </exception>
    public async Task<HciMessage> WaitForCommandAsync(HciOpCode opCode, int occurrence = 1)
    {
        using var limit = new CancellationTokenSource(CommandLimit);
        while (true)
        {
            Task sent;
            lock (_lock)
            {
                HciMessage? command = _messages
                    .Skip(_recordFrom)
                    .Where(message =>
                        message.Type is HciPacketType.HciCommand
                        && OpCodeOf(message) == opCode
                        && !_answering.Contains(message)
                    )
                    .Skip(occurrence - 1)
                    .FirstOrDefault();
                if (command is not null)
                    return command;
                sent = _sent.Task;
            }
            try
            {
                await sent.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
            {
                string commands = Commands is { Count: > 0 } all ? string.Join(", ", all) : "nothing";
                throw new TimeoutException(
                    $"Waited {CommandLimit.TotalSeconds:0} s for {opCode} number {occurrence}. The host sent {commands}",
                    e
                );
            }
        }
    }

    /// <summary> Leaves a command unanswered </summary>
    public void Hold(HciOpCode opCode) => Answer(opCode, _ => []);

    /// <summary> Sends a message to the host </summary>
    /// <returns> A task that completes once the host handled it </returns>
    public Task PushAsync(HciMessage message)
    {
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _toHost.Writer.TryWrite((message, delivered));
        return delivered.Task;
    }

    /// <summary> Hands a message to the host on the calling thread, without recording it, e.g. to measure what the host does. Only while nothing else is on its way to the host </summary>
    public void Receive(HciMessage message) => _onReceived?.Invoke(new HciPacket(message.Type, message.PduBytes));

    /// <summary> Reports ACL packets of a link as sent, which frees the controller's buffers </summary>
    public Task CompletePacketsAsync(ushort connectionHandle, ushort count = 1) =>
        PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(connectionHandle, count));

    /// <summary> The ACL packets the host sent since the last <see cref="StartRecording"/>, by link, in order </summary>
    public IReadOnlyList<(ushort Handle, byte[] Packet)> AclPackets =>
        [
            .. Messages
                .Where(message =>
                    message is { Direction: HciDirection.HostToController, Type: HciPacketType.HciAclData }
                )
                .Select(message =>
                    ((ushort)(BinaryPrimitives.ReadUInt16LittleEndian(message.PduBytes) & 0x0FFF), message.PduBytes)
                ),
        ];

    /// <summary> The next ACL packet the host sent </summary>
    public ValueTask<HciMessage> ReadAclAsync(CancellationToken cancellationToken) =>
        _aclToController.Reader.ReadAsync(cancellationToken);

    /// <summary> Reports a failure of the transport to the host; like a real one, it takes no packets afterwards </summary>
    public void Fail(Exception exception)
    {
        lock (_lock)
            _failure ??= exception;
        _onError?.Invoke(exception);
    }

    /// <summary> A command status event for the given command </summary>
    public static HciMessage CommandStatus(HciOpCode opCode, HciCommandStatus status = HciCommandStatus.Success) =>
        HciMessage.EventToHost(
            new HciCommandStatusEvent
            {
                Status = status,
                NumHciCommandPackets = 1,
                CommandOpCode = opCode,
            }
        );

    private static HciOpCode OpCodeOf(HciMessage command) =>
        (HciOpCode)BinaryPrimitives.ReadUInt16LittleEndian(command.PduBytes);

    private static HciMessage DisconnectionComplete(HciMessage disconnect)
    {
        // Opcode (2), length (1), handle (2), reason (1)
        ushort handle = BinaryPrimitives.ReadUInt16LittleEndian(disconnect.PduBytes.AsSpan(3));
        return HciMessages.HciDisconnectionCompleteEvent(handle, HciCommandStatus.ConnectionTerminatedByLocalHost);
    }

    /// <summary> Lets waiters see the message; one that looked just before waits for this signal, not the next one </summary>
    private void OnSent(HciMessage message)
    {
        lock (_lock)
        {
            _answering.Remove(message);
            _sent.TrySetResult();
            _sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary> The end of the attempt to connect, which follows the answer to its cancellation </summary>
    private static HciMessage ConnectionCancelled() =>
        HciMessages.HciLeEnhancedConnectionCompleteEvent(
            connectionHandle: 0,
            HciLeConnectionRole.Central,
            peerAddressType: 0,
            peerAddress: 0,
            connectionInterval: 0,
            peripheralLatency: 0,
            supervisionTimeout: 0,
            status: HciCommandStatus.UnknownConnectionIdentifier
        );

    void ITransportLayer.Enqueue(IHciPacket packet)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            if (_failure is not null)
                throw new InvalidOperationException("The transport failed and takes no more packets", _failure);
            if (packet.PacketType is HciPacketType.HciAclData && AclFailure is { } failure)
            {
                _failure = failure;
                throw failure;
            }
        }
        // The host may reuse the packet's buffers once Enqueue returned, so the bytes are copied here
        var message = new HciMessage(HciDirection.HostToController, packet.PacketType, packet.ToArrayLittleEndian());
        Func<HciMessage, IEnumerable<HciMessage>>? answer = null;
        lock (_lock)
        {
            _messages.Add(message);
            if (message.Type is HciPacketType.HciCommand && !_answers.TryGetValue(OpCodeOf(message), out answer))
            {
                OnSent(message);
                throw new InvalidOperationException($"The fake controller has no answer to {OpCodeOf(message)}");
            }
            if (answer is not null)
                _answering.Add(message);
        }
        if (answer is not null)
        {
            try
            {
                foreach (HciMessage response in answer(message))
                    _ = PushAsync(response);
            }
            finally
            {
                // Waiters see the command only once its answer is queued for the host
                OnSent(message);
            }
            return;
        }
        OnSent(message);
        if (message.Type is not HciPacketType.HciAclData)
            return;
        // Completed before the test can read the packet, so an answer the test pushes comes after it
        ushort handle = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(message.PduBytes) & 0x0FFF);
        if (CompletePacketsAutomatically && handle != StalledLink)
        {
            _ = PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(handle));
        }
        _aclToController.Writer.TryWrite(message);
        OnAclSent?.Invoke();
    }

    ValueTask ITransportLayer.InitializeAsync(
        Action<HciPacket> onReceived,
        Action<Exception> onError,
        CancellationToken cancellationToken
    )
    {
        _onReceived = onReceived;
        _onError = onError;
        // A host may reset again
        _loop ??= Task.Run(DeliverAsync, CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    private async Task DeliverAsync()
    {
        await foreach ((HciMessage message, TaskCompletionSource delivered) in _toHost.Reader.ReadAllAsync())
        {
            try
            {
                if (
                    message.Type is HciPacketType.HciAclData
                    && AclToHostLength is { } length
                    && HciAclPacket.TryReadLittleEndian(message.PduBytes, out HciAclPacket packet)
                    && packet.DataBytes.Length > length
                )
                {
                    foreach (HciMessage part in Split(packet, length))
                        Deliver(part);
                }
                else
                {
                    Deliver(message);
                }
                delivered.TrySetResult();
            }
            catch (Exception e)
            {
                delivered.TrySetException(e);
            }
        }
    }

    private void Deliver(HciMessage message)
    {
        lock (_lock)
            _messages.Add(message);
        _onReceived?.Invoke(new HciPacket(message.Type, message.PduBytes));
    }

    private static IEnumerable<HciMessage> Split(HciAclPacket packet, int length) =>
        packet
            .DataBytes.ToArray()
            .Chunk(length)
            .Select(
                (data, index) =>
                    HciMessage.AclToHost(
                        new HciAclPacket(
                            packet.ConnectionHandle,
                            index is 0 ? packet.PacketBoundaryFlag : PacketBoundaryFlag.ContinuingFragment,
                            packet.BroadcastFlag,
                            (ushort)data.Length,
                            data
                        ).ToArrayLittleEndian()
                    )
            );

    /// <summary> Whether the host closed the transport </summary>
    public bool IsClosed { get; private set; }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        lock (_lock)
            IsClosed = true;
        _toHost.Writer.TryComplete();
        _aclToController.Writer.TryComplete();
        if (_loop is not null)
            await _loop.ConfigureAwait(false);
    }
}
