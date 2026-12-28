using System.Buffers;
using System.Buffers.Binary;
using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Gatt;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Connections;

/// <summary> This adapter's link to one peripheral </summary>
internal sealed partial class HciHostConnectionDriver : IConnectionDriver
{
    private readonly HciDevice _device;
    private readonly AclConnection _connection;
    private readonly LinkDisconnector _disconnector;

    // Null for a link nobody waits for, which is only there to be taken down
    private readonly IConnectionSink? _sink;
    private readonly IDisposable _hostSubscription;
    private readonly IDisposable _assemblerSubscription;
    private const int MinimumMtu = 23;

    // The longest value of an attribute
    private const int MaxValueLength = 512;

    // How often the peer exchanged the MTU. Only the read loop changes it, before it passes on any later answer
    private int _peerMtuExchanges;

    private readonly TaskCompletionSource<DisconnectInfo> _down = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Set by the first disposal; the ones after a failure share it
    private Task? _listeningEnded;

    /// <summary> Takes over the link; called on the read loop right when it came up, so nothing it receives is missed </summary>
    public HciHostConnectionDriver(HciDevice device, AclConnection connection, IConnectionSink? sink, ILogger logger)
    {
        _disconnector = new LinkDisconnector(connection, _down.Task, logger);
        _device = device;
        _connection = connection;
        _sink = sink;
        Client = new AttClient(connection);
        _hostSubscription = device.Host.Subscribe(this);
        _assemblerSubscription = connection.Assembler.Subscribe(this);
        device.Host.TransportFailed += OnTransportFailed;
    }

    /// <summary> Whether the link is down </summary>
    public bool IsDown => _down.Task.IsCompleted;

    /// <summary> The controller's handle of the link </summary>
    public ushort ConnectionHandle => _connection.ConnectionHandle;

    /// <summary> The ATT client of the link </summary>
    public AttClient Client { get; }

    /// <summary> What the discoveries on this link found </summary>
    public RemoteAttributes Attributes { get; } = new();

    public async Task<int> ExchangeMtuAsync(int clientMtu, GattRequest request)
    {
        // The exchange is optional: without it the link keeps its MTU, the default one unless the peer exchanged it itself
        AttExchangeMtuRsp? response = await Client
            .QueryUnlessAsync<AttExchangeMtuReq, AttExchangeMtuRsp>(
                new AttExchangeMtuReq { ClientRxMtu = (ushort)clientMtu },
                AttErrorCode.RequestNotSupportedError,
                request
            )
            .ConfigureAwait(false);
        if (response is { } agreed)
            _connection.AttMtu = (ushort)Math.Max(MinimumMtu, Math.Min(clientMtu, agreed.ServerRxMtu));
        return _connection.AttMtu;
    }

    /// <summary> Reads the primary service declarations page by page </summary>
    public async Task<IReadOnlyList<IRemoteServiceDriver>> DiscoverServicesAsync(GattRequest request)
    {
        IReadOnlyList<DiscoveredAttribute> declarations = await Client
            .DiscoverAsync<AttReadByGroupTypeReq<ushort>, AttReadByGroupTypeRsp>(
                0x0001,
                0xFFFF,
                start => new AttReadByGroupTypeReq<ushort>
                {
                    StartingHandle = start,
                    EndingHandle = 0xFFFF,
                    AttributeGroupType = 0x2800,
                },
                page => page.AttributeDataList.Select(a => new DiscoveredAttribute(a.Handle, a.EndGroup, a.Value)),
                request
            )
            .ConfigureAwait(false);
        HciHostRemoteService[] services = Attributes.Update(
            parent: null,
            0x0001,
            0xFFFF,
            declarations,
            (handle, uuid) => new HciHostRemoteService(this, handle, uuid)
        );
        foreach (HciHostRemoteCharacteristic characteristic in Attributes.Get<HciHostRemoteCharacteristic>())
            characteristic.ForgetDescriptors();
        return services;
    }

    /// <summary> Sends a write request; the core rejects values longer than one write carries </summary>
    public async Task WriteAsync(HciHostRemoteAttribute attribute, ReadOnlyMemory<byte> value, GattRequest request) =>
        await Client
            .QueryAsync<AttWriteReq, AttWriteRsp>(
                new AttWriteReq { AttributeHandle = Attributes.HandleOf(attribute), AttributeValue = value },
                request
            )
            .ConfigureAwait(false);

    /// <summary> Sends a write command, which the peer does not answer </summary>
    public ValueTask WriteCommandAsync(
        HciHostRemoteAttribute attribute,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    )
    {
        // Completes once the controller has a buffer for the command, which paces a loop of writes
        return _connection.SendGattPacketAsync(
            new AttWriteCmd { Handle = Attributes.HandleOf(attribute), Value = value },
            onHandOff: null,
            cancellationToken,
            connectionClosed
        );
    }

    /// <summary> Reads a value; while answers may be full, the rest follows with Read Blob from where they ended </summary>
    public async Task<byte[]> ReadAsync(HciHostRemoteAttribute attribute, GattRequest request)
    {
        ushort handle = Attributes.HandleOf(attribute);
        int exchangesAtStart = _peerMtuExchanges;
        int fullAnswer = _connection.AttMtu - 1;
        AttReadRsp first = await Client
            .QueryAsync<AttReadReq, AttReadRsp>(new AttReadReq { AttributeHandle = handle }, request)
            .ConfigureAwait(false);
        fullAnswer = FullAnswer(fullAnswer, exchangesAtStart);
        if (first.AttributeValue.Length < fullAnswer)
            return ToValue(first.AttributeValue.Span);
        var value = new ArrayBufferWriter<byte>();
        value.Write(first.AttributeValue.Span);
        ReadOnlyMemory<byte> part = first.AttributeValue;
        // A shorter part is the last one; an empty one ends a value that ended where an answer did
        while (part.Length >= fullAnswer && value.WrittenCount < MaxValueLength && !request.IsAbandoned)
        {
            int exchangesBefore = _peerMtuExchanges;
            fullAnswer = _connection.AttMtu - 1;
            AttResponse<AttReadBlobRsp> blob = await Client
                .SendAsync<AttReadBlobReq, AttReadBlobRsp>(
                    new AttReadBlobReq { AttributeHandle = handle, ValueOffset = (ushort)value.WrittenCount },
                    request
                )
                .ConfigureAwait(false);
            if (blob.IsError)
            {
                AttErrorCode error = blob.Error.ErrorCode;
                if (!IsEndOfValue(error, isFirstBlob: value.WrittenCount == first.AttributeValue.Length))
                    throw AttClient.Failed(AttOpCode.ATT_READ_BLOB_REQ, blob.Error);
                if (
                    error is AttErrorCode.InvalidOffsetError
                    || _peerMtuExchanges == exchangesAtStart
                    || request.IsAbandoned
                )
                    break;
                // Since the peer exchanged the MTU, the refusal means that one answer of the new size holds the value
                AttReadRsp whole = await Client
                    .QueryAsync<AttReadReq, AttReadRsp>(new AttReadReq { AttributeHandle = handle }, request)
                    .ConfigureAwait(false);
                return ToValue(whole.AttributeValue.Span);
            }
            fullAnswer = FullAnswer(fullAnswer, exchangesBefore);
            part = blob.Value.PartAttributeValue;
            value.Write(part.Span);
        }
        return ToValue(value.WrittenSpan);
    }

    /// <summary>
    /// The least length of an answer that may not be the last one. The peer may size an answer that crosses its MTU
    /// exchange for the MTU before, the new one or the default one, so then every answer that fills the smallest counts
    /// </summary>
    private int FullAnswer(int fullAtRequest, int exchangesAtRequest) =>
        _peerMtuExchanges == exchangesAtRequest ? fullAtRequest : MinimumMtu - 1;

    /// <summary> Copies a value; at a large MTU the answers can hold more than an attribute may </summary>
    private static byte[] ToValue(ReadOnlySpan<byte> read) => read[..Math.Min(read.Length, MaxValueLength)].ToArray();

    /// <summary>
    /// Whether a refused Read Blob means that the value ended with the answer before. Not long and an invalid offset say
    /// so. A peer without Read Blob has no way to send more than its first answer, so that is all an app can get, even if
    /// the value is longer; nothing tells the two apart. One that answered a Read Blob before does support it, so there it
    /// is a failure in the middle of the value, like every other error
    /// </summary>
    private static bool IsEndOfValue(AttErrorCode error, bool isFirstBlob) =>
        error is AttErrorCode.AttributeNotLongError or AttErrorCode.InvalidOffsetError
        || (isFirstBlob && error is AttErrorCode.RequestNotSupportedError);

    [MessageSink]
    private void OnNotification(AttHandleValueNtf notification)
    {
        // Notifications of characteristics nobody discovered have no reader
        if (Attributes.TryFind(notification.Handle, out HciHostRemoteCharacteristic? characteristic))
            _sink?.OnNotification(characteristic, notification.Value.Span);
    }

    /// <summary> The peer exchanged the MTU, which counts for both directions. The connection subscribed first, so it has answered already </summary>
    [MessageSink]
    private void OnExchangeMtuRequest(AttExchangeMtuReq request)
    {
        _peerMtuExchanges++;
        _sink?.OnMtuChanged(_connection.AttMtu);
    }

    [MessageSink]
    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent hciEvent)
    {
        // With another status the link is still up
        if (
            hciEvent.ConnectionHandle != _connection.ConnectionHandle
            || hciEvent.Status is not HciCommandStatus.Success
        )
            return;
        LinkDown(
            _disconnector.ToInfo(hciEvent.Reason),
            new BleException($"The link went down: {hciEvent.Reason}", false, (int)hciEvent.Reason, null)
        );
    }

    private void OnTransportFailed(object? sender, HciTransportFailedEventArgs args) =>
        LinkDown(new DisconnectInfo(DisconnectReason.TransportLost), args.Exception);

    /// <summary> The core learns that the link is down before anything waiting on it fails </summary>
    private void LinkDown(DisconnectInfo info, Exception reason)
    {
        if (!_down.TrySetResult(info))
            return;
        _sink?.OnDisconnected(info);
        Client.End(reason);
    }

    // Requests of the peripheral to this adapter's GATT server. There are no services to serve on this side yet
    [MessageSink]
    private void OnReadByGroupTypeRequest(AttReadByGroupTypeReq<ushort> request) =>
        NoGroups(request.StartingHandle, request.EndingHandle, BleUuid.FromUInt16(request.AttributeGroupType));

    [MessageSink]
    private void OnReadByTypeRequest(AttReadByTypeReq<ushort> request) =>
        NotFound(request.OpCode, request.StartingHandle, request.EndingHandle);

    [MessageSink]
    private void OnFindByTypeValueRequest(AttFindByTypeValueReq request) =>
        NotFound(request.OpCode, request.StartingHandle, request.EndingHandle);

    [MessageSink]
    private void OnFindInformationRequest(AttFindInformationReq request) =>
        NotFound(request.OpCode, request.StartingHandle, request.EndingHandle);

    [MessageSink]
    private void OnReadRequest(AttReadReq request) =>
        Error(request.OpCode, request.AttributeHandle, AttErrorCode.InvalidHandle);

    [MessageSink]
    private void OnReadBlobRequest(AttReadBlobReq request) =>
        Error(request.OpCode, request.AttributeHandle, AttErrorCode.InvalidHandle);

    [MessageSink]
    private void OnWriteRequest(AttWriteReq request) =>
        Error(request.OpCode, request.AttributeHandle, AttErrorCode.InvalidHandle);

    // The other requests: 128-bit type queries find nothing either, the rest is malformed or not supported. Unanswered,
    // the peripheral would run into its ATT timeout
    [MessageSink]
    private void OnUnknownPdu(L2CapPdu pdu)
    {
        if (pdu.ChannelId is not 0x0004 || pdu.Pdu.Length == 0)
            return;
        var opCode = (AttOpCode)pdu.Pdu[0];
        if (!AttServer.IsRequest(opCode))
            return;
        ReadOnlySpan<byte> body = pdu.Pdu[1..];
        // Requests with a 128-bit type
        if (opCode is AttOpCode.ATT_READ_BY_TYPE_REQ or AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ && body.Length == 20)
        {
            ushort start = BinaryPrimitives.ReadUInt16LittleEndian(body);
            ushort end = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
            if (opCode is AttOpCode.ATT_READ_BY_TYPE_REQ)
                NotFound(opCode, start, end);
            else
                NoGroups(start, end, BleUuid.Read(body[4..]));
            return;
        }
        Error(opCode, 0x0000, AttServer.RefusalOf(opCode));
    }

    /// <summary> A range starting at handle 1 that does not end before it starts holds nothing here </summary>
    private void NotFound(AttOpCode opCode, ushort start, ushort end) =>
        Error(
            opCode,
            start,
            start == 0 || end < start ? AttErrorCode.InvalidHandle : AttErrorCode.AttributeNotFoundError
        );

    /// <summary> No services in the range, if the type is one that groups at all </summary>
    private void NoGroups(ushort start, ushort end, BleUuid type)
    {
        const AttOpCode opCode = AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ;
        if (start != 0 && end >= start && !AttServer.IsGroupType(type))
            Error(opCode, start, AttErrorCode.UnsupportedGroupTypeError);
        else
            NotFound(opCode, start, end);
    }

    private void Error(AttOpCode opCode, ushort handle, AttErrorCode code) =>
        _connection.EnqueueGattErrorResponse(opCode, handle, code, null);

    /// <summary>
    /// Takes the link down unless it is down already; the core has failed this connection's operations before. A link that
    /// stays up still reports its end, so another try learns of it before the handle can go to the next link
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _disconnector.DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            // Also when disconnecting failed: nothing answers on a released link
            Client.End(new BleException("The connection was released"));
            _assemblerSubscription.Dispose();
            // Waits by itself: a link that stayed up may go down later without another disposal
            if (_listeningEnded is null)
            {
                // The wait may outlive the caller by far and must not keep what flows with it, e.g. the app's async locals
                using AsyncFlowControl _ = ExecutionContext.SuppressFlow();
                _listeningEnded = StopListeningOnceDownAsync();
            }
        }
    }

    private async Task StopListeningOnceDownAsync()
    {
        await _down.Task.ConfigureAwait(false);
        _device.Host.TransportFailed -= OnTransportFailed;
        _hostSubscription.Dispose();
    }
}
