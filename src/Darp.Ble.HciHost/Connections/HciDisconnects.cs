using Darp.Ble.Connections;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload;
using Microsoft.Extensions.Logging;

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

    /// <summary> Why a link ended, in the terms of the core </summary>
    public static DisconnectInfo ToInfo(LinkEnd end)
    {
        if (end.Reason is not { } reason)
            return new DisconnectInfo(DisconnectReason.TransportLost);
        DisconnectInfo info = ToInfo(reason);
        return end.IsStalled ? info with { Reason = DisconnectReason.Stalled } : info;
    }

    /// <summary> Throws when a link could not be taken down </summary>
    /// <exception cref="BleException"> The controller could not take the link down; it stays up </exception>
    public static void ThrowIfUp(this DisconnectOutcome outcome)
    {
        switch (outcome.Result)
        {
            case DisconnectResult.Down:
                return;
            case DisconnectResult.Refused:
                throw HciCommands.Failed(outcome.Status, "disconnect");
            default:
                throw new BleException(
                    "The controller did not report the end of the link",
                    isTransient: true,
                    nativeCode: null,
                    innerException: null
                );
        }
    }

    /// <summary> Takes the link down when it stalled and another one needs its buffers in the controller </summary>
    public static void EndWhenStalled(this AclConnection connection, ILogger logger) =>
        // Off the timer that looks at the links, as the app's logger may block
        connection.Stalled += (_, _) => _ = Task.Run(() => EndStalledAsync(connection, logger));

    private static async Task EndStalledAsync(AclConnection connection, ILogger logger)
    {
        if (connection.Ended.IsCompleted)
            return;
        // Before the log, which may block until the link works again
        Task<DisconnectOutcome> disconnecting = connection.DisconnectAsync(isStalled: true);
        logger.LogStalledLink(connection.ConnectionHandle);
        DisconnectOutcome outcome = await disconnecting.ConfigureAwait(false);
        try
        {
            outcome.ThrowIfUp();
        }
        catch (BleException e)
        {
            // The queue reports the link again if it still blocks another one
            logger.LogStalledLinkStaysUp(connection.ConnectionHandle, e);
        }
    }
}
