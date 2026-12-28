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
    private const HciCommandStatus LlResponseTimeout = (HciCommandStatus)0x22;

    private readonly AclConnection _connection;
    private readonly Task<DisconnectInfo> _down;
    private readonly ILogger _logger;

    // Guards the fields below: the app, timers and the read loop all end links
    private readonly Lock _lock = new();

    // The last disconnect of the link
    private Task? _disconnecting;

    // The last disconnect because the link stalled; it may still wait to be sent
    private Task? _stallDisconnect;

    // When the controller got the last one it did not refuse
    private long? _stallDisconnectSentAt;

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
        // Before the controller can report the peer again. The app does not come back to the connection if this fails
        _connection.GiveUp();
        var start = new TaskCompletionSource();
        Task disconnecting;
        lock (_lock)
        {
            if (_disconnecting is { IsCompleted: false } running)
                return running;
            disconnecting = DisconnectAsync(start.Task);
            _disconnecting = disconnecting;
        }
        // Not under the lock: the read loop needs it to report the end, which must not wait for the app's logger
        start.SetResult();
        return disconnecting;
    }

    private async Task DisconnectAsync(Task start)
    {
        await start.ConfigureAwait(false);
        await HciDisconnects.DisconnectAsync(_connection, _down).ConfigureAwait(false);
    }

    /// <summary> Why the link went down, from what the controller reports. A stalled link that ended another way, e.g. because the peer is gone, keeps that reason </summary>
    public DisconnectInfo ToInfo(HciCommandStatus reason)
    {
        DisconnectInfo info = HciDisconnects.ToInfo(reason);
        lock (_lock)
        {
            // Controllers differ in what they report when the peer never acknowledges the disconnect: 0x16 or 0x22. Both end
            // a link this host took down for its stall. 0x22 also ends links nobody takes down, so it only counts as long as
            // the disconnect can be its cause
            bool isStalled = reason switch
            {
                // Right after the sending, the end can come before this link learns that it was sent
                HciCommandStatus.ConnectionTerminatedByLocalHost => _stallDisconnectSentAt is not null
                    || _stallDisconnect is { IsCompleted: false },
                LlResponseTimeout => _stallDisconnectSentAt is { } sentAt
                    && _connection.Device.TimeProvider.GetElapsedTime(sentAt)
                        <= HciDisconnects.CompletionTimeout(_connection),
                _ => false,
            };
            return isStalled ? info with { Reason = DisconnectReason.Stalled } : info;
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
            disconnecting = DisconnectStalledAsync();
            _disconnecting = disconnecting;
            _stallDisconnect = disconnecting;
        }
        TryLog(() => _logger.LogStalledLink(_connection.ConnectionHandle));
        try
        {
            await disconnecting.ConfigureAwait(false);
        }
        catch (BleException) when (_connection.DisconnectToken.IsCancellationRequested)
        {
            // The link went down just as the disconnect failed, before its owner heard of it
        }
        catch (Exception e) when (e is BleException or ObjectDisposedException)
        {
            // The queue reports the link again if it still blocks another one
            TryLog(() => _logger.LogStalledLinkStaysUp(_connection.ConnectionHandle, e));
        }
    }

    /// <summary> Notes when the disconnect was sent. A refused one leaves an earlier one alone, which may still end the link </summary>
    private async Task DisconnectStalledAsync()
    {
        long? sentBefore = _stallDisconnectSentAt;
        try
        {
            await HciDisconnects.DisconnectAsync(_connection, _down, OnSent).ConfigureAwait(false);
        }
        catch (BleException e) when (e.NativeCode is not null)
        {
            lock (_lock)
                _stallDisconnectSentAt = sentBefore;
            throw;
        }

        void OnSent()
        {
            lock (_lock)
                _stallDisconnectSentAt = _connection.Device.TimeProvider.GetTimestamp();
        }
    }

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
