using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Verify;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Opens the device below an adapter, for what the public API does not show </summary>
internal static class HciDevices
{
    public static async Task<HciDevice> OpenAsync(
        ITransportLayer transport,
        TimeProvider time,
        ILoggerFactory? logger = null
    )
    {
        var device = new HciDevice(transport, 0, HciSettings.Default, time, logger);
        device.TakeLinks();
        await device.InitializeAsync(TestContext.Current.CancellationToken);
        if (transport is FakeController controller)
            controller.StartRecording();
        return device;
    }

    /// <summary> Owns every link that comes up, as a role of an adapter does: the host takes down a link without an owner </summary>
    public static void TakeLinks(this HciDevice device) =>
        device.Host.Subscribe(
            new UpListener(evt =>
            {
                if (device.TryGetConnection(evt.ConnectionHandle, out AclConnection? link))
                    link.OnEnded = _ => { };
            })
        );

    /// <summary> Sends a command and tells what became of it </summary>
    public static async Task<CommandOutcome> SetAddressAsync(
        HciDevice device,
        Action<CommandOutcome>? onAnswered = null,
        CancellationToken cancellationToken = default
    )
    {
        (CommandOutcome outcome, _) = await device.Host.RunCommandAsync<
            HciLeSetRandomAddressCommand,
            HciLeSetRandomAddressResult
        >(new HciLeSetRandomAddressCommand(1), onAnswered, cancellationToken);
        return outcome;
    }
}

/// <summary> Hears of every link that comes up </summary>
internal sealed partial class UpListener(Action<HciLeEnhancedConnectionCompleteV1Event> onUp)
{
    private readonly Action<HciLeEnhancedConnectionCompleteV1Event> _onUp = onUp;

    [MessageSink]
    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event evt) => _onUp(evt);
}
