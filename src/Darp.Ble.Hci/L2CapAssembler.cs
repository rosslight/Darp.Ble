using System.Buffers.Binary;
using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Att;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci;

/// <summary>
/// Reassembles L2CAP PDUs for a specific ACL connection.
/// </summary>
/// <param name="connectionHandle">The connection handle to filter for.</param>
/// <param name="logger">An optional logger.</param>
public sealed partial class L2CapAssembler(ushort connectionHandle, ILogger<L2CapAssembler>? logger) : IMessageSource
{
    // The length and the channel of the L2CAP basic header
    private const int HeaderLength = 4;

    private readonly MessageSinks _sinks = new();

    /// <inheritdoc />
    public IDisposable Subscribe(IMessageSink sink) => _sinks.Subscribe(sink);

    private void PublishMessage<T>(in T message)
        where T : allows ref struct => _sinks.Publish(message);

    private readonly ushort _connectionHandle = connectionHandle;
    private readonly ILogger<L2CapAssembler>? _logger = logger;

    // The frame being assembled, empty between frames; never longer than the length its header announces
    private readonly List<byte> _frame = [];
    private int _frameLength;

    /// <summary> Adds an incoming ACL packet; a complete PDU goes to the subscribers </summary>
    /// <param name="packet"> The ACL packet </param>
    /// <remarks> A malformed frame is dropped with everything that continues it; the next start fragment begins a new one </remarks>
    public void OnAclPacket(HciAclPacket packet)
    {
        if (packet.ConnectionHandle != _connectionHandle)
            return;
        ReadOnlySpan<byte> fragment = packet.DataBytes.Span;
        switch (packet.PacketBoundaryFlag)
        {
            // Controllers are to start every frame with FirstAutoFlushable, but some use the flag of the host's own
            // packets. It only ever marks a start, so the frame cannot be mistaken for a continuation
            case PacketBoundaryFlag.FirstAutoFlushable or PacketBoundaryFlag.FirstNonAutoFlushable:
                if (_frame.Count > 0)
                {
                    LogDropped("its rest never arrived", packet);
                    _frame.Clear();
                }
                if (fragment.Length < HeaderLength)
                {
                    LogDropped("its first fragment is too short for the header", packet);
                    return;
                }
                _frameLength = HeaderLength + BinaryPrimitives.ReadUInt16LittleEndian(fragment);
                break;
            case PacketBoundaryFlag.ContinuingFragment when _frame.Count > 0:
                break;
            case PacketBoundaryFlag.ContinuingFragment:
                LogDropped("it continues no frame", packet);
                return;
            default:
                _logger?.LogUnsupportedPacketBoundaryFlag(_connectionHandle, packet);
                return;
        }

        if (_frame.Count + fragment.Length > _frameLength)
        {
            LogDropped("it is longer than its header announces", packet);
            _frame.Clear();
            return;
        }
        _frame.AddRange(fragment);
        if (_frame.Count < _frameLength)
            return;
        ReadOnlySpan<byte> frame = _frame.ToArray();
        // Before the subscribers run, so one that throws does not leave the frame behind
        _frame.Clear();
        ushort channelId = BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]);
        PublishL2CapPdu(new L2CapPdu(channelId, frame[HeaderLength..]));
    }

    private void LogDropped(string reason, HciAclPacket packet) =>
        _logger?.LogL2CapFrameDropped(_connectionHandle, reason, _frame.Count, packet);

    private void PublishL2CapPdu(L2CapPdu l2Cap)
    {
        if (l2Cap.ChannelId is not 0x04 || l2Cap.Pdu.Length < 1)
        {
            PublishMessage(l2Cap);
            return;
        }

        var opCode = (AttOpCode)l2Cap.Pdu[0];
        switch (opCode)
        {
            case AttOpCode.ATT_ERROR_RSP when AttErrorRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_EXCHANGE_MTU_REQ when TryReadRequest(l2Cap.Pdu, out AttExchangeMtuReq req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_EXCHANGE_MTU_RSP when AttExchangeMtuRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_FIND_INFORMATION_REQ when TryReadRequest(l2Cap.Pdu, out AttFindInformationReq req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_FIND_INFORMATION_RSP
                when AttFindInformationRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_FIND_BY_TYPE_VALUE_REQ when TryReadRequest(l2Cap.Pdu, out AttFindByTypeValueReq req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_FIND_BY_TYPE_VALUE_RSP
                when AttFindByTypeValueRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            // 128-bit types go on as the raw PDU
            case AttOpCode.ATT_READ_BY_TYPE_REQ when TryReadRequest(l2Cap.Pdu, out AttReadByTypeReq<ushort> req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_BY_TYPE_RSP when AttReadByTypeRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_REQ when TryReadRequest(l2Cap.Pdu, out AttReadReq req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_RSP when AttReadRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_BLOB_REQ when TryReadRequest(l2Cap.Pdu, out AttReadBlobReq req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_BLOB_RSP when AttReadBlobRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ
                when TryReadRequest(l2Cap.Pdu, out AttReadByGroupTypeReq<ushort> req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_READ_BY_GROUP_TYPE_RSP
                when AttReadByGroupTypeRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_WRITE_REQ when TryReadRequest(l2Cap.Pdu, out AttWriteReq req):
                PublishEventPacketAndLog(req, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_WRITE_RSP when AttWriteRsp.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_WRITE_CMD when AttWriteCmd.TryReadLittleEndian(l2Cap.Pdu, out var cmd):
                PublishEventPacketAndLog(cmd, l2Cap.Pdu);
                break;
            case AttOpCode.ATT_HANDLE_VALUE_NTF when AttHandleValueNtf.TryReadLittleEndian(l2Cap.Pdu, out var rsp):
                PublishEventPacketAndLog(rsp, l2Cap.Pdu);
                break;
            default:
                using (_logger?.ForContext("PacketPayload", l2Cap.Pdu.ToArray()))
                {
                    _logger?.LogReceivedUnknownAttPacket("Controller", "Host", _connectionHandle, opCode);
                }
                PublishMessage(l2Cap);
                break;
        }
    }

    /// <summary> Reads a request that takes up the whole PDU. One with bytes left after its fields goes on as the raw PDU, as a truncated one does </summary>
    private static bool TryReadRequest<T>(ReadOnlySpan<byte> pdu, out T request)
        where T : struct, IAttPdu, IBinaryReadable<T> =>
        T.TryReadLittleEndian(pdu, out request, out int bytesRead) && bytesRead == pdu.Length;

    private void PublishEventPacketAndLog<T>(T packet, ReadOnlySpan<byte> packetPayloadBytes, bool shouldLog = true)
        where T : IAttPdu
    {
        if (shouldLog)
        {
            LogPacketControllerToHost(packet, packetPayloadBytes, $"{T.ExpectedOpCode.ToString().ToUpperInvariant()}");
        }
        PublishMessage(packet);
    }

    private void LogPacketControllerToHost<T>(T packet, ReadOnlySpan<byte> packetPayloadBytes, string packetName)
    {
        using (
            _logger?.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["@Packet"] = packet,
                    ["PacketPayload"] = packetPayloadBytes.ToArray(),
                }
            )
        )
        {
            _logger?.LogAttPacketTransmission("Controller", "Host", _connectionHandle, packetName);
        }
    }
}
