using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload.Event;
using Darp.Utils.Messaging;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> Helps with the device below an adapter, for what the public API does not show </summary>
internal static class HciDevices
{
    /// <summary> Owns every link that comes up, as a role of an adapter does: the host takes down a link without an owner </summary>
    public static void TakeLinks(this HciDevice device) =>
        device.Host.Subscribe(
            new UpListener(evt =>
            {
                if (device.TryGetConnection(evt.ConnectionHandle, out AclConnection? link))
                    link.OnEnded = _ => { };
            })
        );
}

/// <summary> Hears of every link that comes up </summary>
internal sealed partial class UpListener(Action<HciLeEnhancedConnectionCompleteV1Event> onUp)
{
    private readonly Action<HciLeEnhancedConnectionCompleteV1Event> _onUp = onUp;

    [MessageSink]
    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event evt) => _onUp(evt);
}
