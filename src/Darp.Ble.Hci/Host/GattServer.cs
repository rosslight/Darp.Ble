using System.Diagnostics;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci.Host;

/// <summary>
/// Handles GATT server behavior for incoming ATT requests and related controller events.
/// </summary>
/// <param name="device">The device that owns the server.</param>
/// <param name="logger">An optional logger.</param>
public sealed class GattServer(HciDevice device, ILogger<GattServer>? logger)
{
    private readonly HciDevice _device = device;
    private readonly ILogger<GattServer>? _logger = logger;

    internal void OnAttExchangeMtuReq(AclConnection connection, AttExchangeMtuReq request)
    {
        using Activity? activity = Logging.StartHandleAttRequestActivity(request, connection);

        connection.EnqueueGattPacket(new AttExchangeMtuRsp { ServerRxMtu = Constants.DefaultMaxAttMtu }, activity);
        // The answer tells what this host receives; the link uses the smaller of both. Only once the answer is queued:
        // whatever another thread sends for the new MTU goes after it
        connection.AttMtu = Math.Max(
            Constants.DefaultAttMtu,
            Math.Min(request.ClientRxMtu, Constants.DefaultMaxAttMtu)
        );
    }

    internal void OnHciLeDataLengthChangeEvent(HciLeDataLengthChangeEvent hciEvent)
    {
        _logger?.LogDebug(
            "Connection [0x{ConnectionHandle:X3}]: Received le datachange event: {@PacketData}",
            hciEvent.ConnectionHandle,
            hciEvent
        );
    }
}
