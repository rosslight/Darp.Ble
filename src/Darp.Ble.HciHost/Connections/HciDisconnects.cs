using Darp.Ble.Connections;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.HciHost.Connections;

/// <summary> Taking links down and the reasons they went down </summary>
internal static class HciDisconnects
{
    /// <summary> Why the controller reports a link down </summary>
    public static DisconnectInfo ToInfo(HciCommandStatus reason) =>
        new(
            reason switch
            {
                HciCommandStatus.ConnectionTerminatedByLocalHost => DisconnectReason.LocalRequest,
                // What the peer's host can give as its reason, which the controllers pass on (Core Vol 4 Part E 7.1.6)
                HciCommandStatus.AuthenticationFailure
                or HciCommandStatus.RemoteUserTerminatedConnection
                or HciCommandStatus.RemoteDeviceTerminatedConnectionDueToLowResources
                or HciCommandStatus.RemoteDeviceTerminatedConnectionDueToPowerOff
                or HciCommandStatus.UnsupportedRemoteFeature
                or HciCommandStatus.PairingWithUnitKeyNotSupported
                or HciCommandStatus.UnacceptableConnectionParameters => DisconnectReason.RemoteRequest,
                // A controller gave the link up, e.g. on a timeout, a failed integrity check or a missed instant
                _ => DisconnectReason.LinkLost,
            },
            (int)reason
        );

    /// <summary> How long the Disconnection Complete may take: a peer that does not acknowledge the request lets the link end only after its supervision timeout </summary>
    public static TimeSpan CompletionTimeout(AclConnection connection) =>
        connection.SupervisionTimeout + connection.Device.Settings.CommandTimeout;

    /// <summary> Takes a link down unless it is down already, and waits until it is </summary>
    /// <param name="connection"> The link </param>
    /// <param name="down"> Completes once the owner of the link knows that it is down </param>
    /// <param name="onSent"> Called once the transport took the disconnect. Must not block </param>
    /// <exception cref="BleException"> The controller could not take the link down; it stays up </exception>
    public static async Task DisconnectAsync(AclConnection connection, Task<DisconnectInfo> down, Action? onSent = null)
    {
        if (down.IsCompleted)
            return;
        using var attempt = new DisconnectAttempt(connection);
        try
        {
            await RequestAsync(connection, onSent).ConfigureAwait(false);
        }
        catch (Exception) when (down.IsCompleted)
        {
            // The link ended another way, e.g. with the transport
            return;
        }
        try
        {
            await Task.WhenAny(down, attempt.Failed)
                .WaitAsync(CompletionTimeout(connection), connection.Device.TimeProvider, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            throw new BleException("The controller did not report the end of the link", isTransient: true, null, e);
        }
        if (!down.IsCompleted)
            throw HciCommands.Failed(await attempt.Failed.ConfigureAwait(false), "disconnect");
    }

    /// <summary>
    /// Asks the controller to take a link down; its Disconnection Complete follows within <see cref="CompletionTimeout"/>.
    /// Does nothing once the link is down: the controller may have given its handle to another link
    /// </summary>
    private static async Task RequestAsync(AclConnection connection, Action? onSent)
    {
        try
        {
            await connection
                .Device.StartAsync(
                    new HciDisconnectCommand
                    {
                        ConnectionHandle = connection.ConnectionHandle,
                        Reason = HciCommandStatus.RemoteUserTerminatedConnection,
                    },
                    "disconnect",
                    onSent,
                    // Withdraws the command while it waits behind others
                    connection.DisconnectToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connection.DisconnectToken.IsCancellationRequested)
        {
            // The read loop may have cancelled the wait right here; what follows, up to the app's code, must not block it
            await Task.Yield();
        }
        catch (BleException e) when (e.NativeCode is (int)HciCommandStatus.UnknownConnectionIdentifier)
        {
            // The link is down already; the HCI layer reports its end, also when the controller does not
        }
    }
}
