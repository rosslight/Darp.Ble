using Darp.Ble.Connections;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Connections;

/// <summary>
/// Takes one link down: when its owner asks for it, and when the link stalled and another one needs its buffers in the
/// controller. A disconnect on its way is shared: the controller may refuse a second one
/// </summary>
internal sealed class LinkDisconnector
{
    private readonly AclConnection _connection;
    private readonly Task<DisconnectInfo> _down;
    private readonly ILogger _logger;

    // Guards the fields below: the app, timers and the read loop all end links
    private readonly Lock _lock = new();

    // The last disconnect of the link
    private Task? _disconnecting;

    // The last disconnect that was sent because the link stalled
    private Task? _stallDisconnect;

    /// <summary> Takes the link down from now on when it stalled </summary>
    /// <param name="connection"> The link </param>
    /// <param name="down"> Completes once the owner of the link knows that it is down </param>
    /// <param name="logger"> Logs a link that stalled </param>
    public LinkDisconnector(AclConnection connection, Task<DisconnectInfo> down, ILogger logger)
    {
        _connection = connection;
        _down = down;
        _logger = logger;
        connection.Stalled += OnStalled;
    }

    /// <summary> Takes the link down unless it is down already, and waits until it is </summary>
    /// <exception cref="BleException"> The controller could not take the link down; it stays up </exception>
    public Task DisconnectAsync()
    {
        lock (_lock)
        {
            if (_disconnecting is { IsCompleted: false } running)
                return running;
            Task disconnecting = HciDisconnects.DisconnectAsync(_connection, _down);
            _disconnecting = disconnecting;
            return disconnecting;
        }
    }

    /// <summary> Why the link went down, from what the controller reports. A stalled link that ended another way, e.g. because the peer is gone, keeps that reason </summary>
    public DisconnectInfo ToInfo(HciCommandStatus reason)
    {
        DisconnectInfo info = HciDisconnects.ToInfo(reason);
        lock (_lock)
        {
            // An assumption from the sources of some controllers, not checked against Core Vol 6 Part B 5.1.6 and Vol 4 Part E
            // 7.1.6: they report 0x16 for a disconnect of this host, also when the peer never acknowledged it. Others may
            // report an LL response timeout (0x22) then, and a peer that is gone ends with a supervision timeout (0x08).
            // Those two say nothing about the stall, so they stay a lost link
            return
                _stallDisconnect is { } disconnecting
                && !IsRefused(disconnecting)
                && reason is HciCommandStatus.ConnectionTerminatedByLocalHost
                ? info with
                {
                    Reason = DisconnectReason.Stalled,
                }
                : info;
        }
    }

    // Off the timer that looks at the links, as the app's logger may block
    private void OnStalled(object? sender, EventArgs args) => _ = Task.Run(TakeStalledDownAsync);

    private async Task TakeStalledDownAsync()
    {
        Task disconnecting;
        lock (_lock)
        {
            // Its owner takes it down already
            if (_down.IsCompleted || _disconnecting is { IsCompleted: false })
                return;
            // Before the log, which may block until the link works again
            disconnecting = DisconnectAsync();
            _stallDisconnect = disconnecting;
        }
        TryLog(() => _logger.LogStalledLink(_connection.ConnectionHandle));
        try
        {
            await disconnecting.ConfigureAwait(false);
        }
        catch (BleException) when (_connection.DisconnectToken.IsCancellationRequested)
        {
            // The link is down; only its owner, who gave it up before, did not hear of it
        }
        catch (Exception e) when (e is BleException or ObjectDisposedException)
        {
            // The queue reports the link again if it still blocks another one
            TryLog(() => _logger.LogStalledLinkStaysUp(_connection.ConnectionHandle, e));
        }
    }

    // The controller refused, so a later end has another reason. Without an answer it may still end the link
    private static bool IsRefused(Task disconnecting) =>
        disconnecting.Exception?.InnerException is BleException { NativeCode: not null };

    // The link has to go down also when the app's logger throws, and nobody waits here who could be told
    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Nowhere left to report it
        }
    }
}
