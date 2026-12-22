using Darp.Ble.Connections;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.HciHost.Connections;

/// <summary> Taking links down and the reasons they went down </summary>
internal static class HciDisconnects
{
    /// <summary> Why the controller reports a link down </summary>
    public static DisconnectInfo ToInfo(HciCommandStatus reason) =>
        new(
            (byte)reason switch
            {
                (byte)HciCommandStatus.ConnectionTerminatedByLocalHost => DisconnectReason.LocalRequest,
                // Supervision timeout, LL response timeout, failed to be established
                0x08 or 0x22 or 0x3E => DisconnectReason.ConnectionTimeout,
                _ => DisconnectReason.RemoteRequest,
            },
            (int)reason
        );

    /// <summary> How long the Disconnection Complete may take: a peer that does not acknowledge the request lets the link end only after its supervision timeout </summary>
    public static TimeSpan CompletionTimeout(AclConnection connection) =>
        connection.SupervisionTimeout + connection.Device.Settings.CommandTimeout;

    /// <summary>
    /// Asks the controller to take a link down; its Disconnection Complete follows within <see cref="CompletionTimeout"/>.
    /// Does nothing once the link is down: the controller may have given its handle to another link
    /// </summary>
    public static async Task RequestAsync(AclConnection connection)
    {
        HciCommandStatus status;
        try
        {
            status = await connection
                .Device.Host.QueryCommandStatusAsync(
                    new HciDisconnectCommand
                    {
                        ConnectionHandle = connection.ConnectionHandle,
                        Reason = HciCommandStatus.RemoteUserTerminatedConnection,
                    },
                    // Withdraws the command while it waits behind others
                    connection.DisconnectToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connection.DisconnectToken.IsCancellationRequested)
        {
            return;
        }
        // Unknown Connection Identifier: the link went down meanwhile, and its event is on the way
        if (status is not (HciCommandStatus.Success or HciCommandStatus.UnknownConnectionIdentifier))
            throw HciCommands.Failed(status, "disconnect");
    }
}
