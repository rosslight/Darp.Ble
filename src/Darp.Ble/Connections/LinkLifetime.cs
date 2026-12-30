using System.Diagnostics;
using Darp.Ble.Backends;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary>
/// Owns the end of one link: why it ends, the one attempt that takes it down, and when the app learns of it. Each role
/// derives what stops and what is released with its link. The first reason wins. A link that stays up after a failed attempt
/// is tried again when someone asks, and one last time when its adapter closes
/// </summary>
internal abstract class LinkLifetime
{
    private readonly ILinkDriver _driver;
    private readonly string _backend;
    private readonly string _role;
    private readonly object _peer;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly ILogger _logger;

    private readonly TaskCompletionSource<DisconnectInfo> _disconnected = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Completes once the work was stopped; the link goes down only then
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Why the connection ends, once it started ending
    private DisconnectInfo? _ending;

    // The attempt that runs, or the last one; null before the first
    private Task<Exception?>? _attempt;

    // The last attempt failed and the link is not given up, so the next who asks starts another
    private bool _mayTryAgain;

    // The driver reported the link down, so there is nothing to ask it for
    private bool _isDown;

    // The adapter closes: a link that stays up now is given up
    private bool _isClosing;

    // Whether this connection counts in darp.ble.connection.count
    private bool _isCounted;

    protected LinkLifetime(
        ILinkDriver driver,
        string backend,
        string role,
        object peer,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        _driver = driver;
        _backend = backend;
        _role = role;
        _peer = peer;
        _diagnostics = diagnostics;
        _logger = logger;
    }

    /// <summary> The one lock of the link. Its role guards what must not start once the connection ends with it too </summary>
    public Lock Lock { get; } = new();

    /// <summary> Completes once, when the link is down, or given up as its adapter closed </summary>
    public Task<DisconnectInfo> Disconnected => _disconnected.Task;

    /// <summary> Why the connection ends, once it started ending </summary>
    public DisconnectInfo? Ending
    {
        get
        {
            lock (Lock)
                return _ending;
        }
    }

    /// <summary> Whether the connection was handed out to the app before it ended </summary>
    public bool IsOpened
    {
        get
        {
            lock (Lock)
                return _isCounted;
        }
    }

    /// <summary> Whether nothing is left to do or to report: the link is down or given up, and its driver released </summary>
    public bool IsOver
    {
        get
        {
            lock (Lock)
                return _attempt is { IsCompleted: true } && !_mayTryAgain;
        }
    }

    /// <summary> Hands the connection out: it counts as open until it is disconnected </summary>
    /// <returns> Why it ended already; it is not handed out then </returns>
    public DisconnectInfo? Open()
    {
        lock (Lock)
        {
            if (_ending is not null)
                return _ending;
            _isCounted = true;
        }
        Telemetry.Connections.Add(1, Tags());
        return null;
    }

    /// <summary> Ends the connection for the app </summary>
    /// <exception cref="BleException"> The link stayed up </exception>
    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        Exception? failure = await EndAsync(new DisconnectInfo(DisconnectReason.LocalRequest))
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (failure is null)
            return;
        bool canTryAgain;
        lock (Lock)
            canTryAgain = !_isClosing;
        throw BleException.TakeDownFailed(failure, canTryAgain);
    }

    /// <summary> Ends the connection and takes its link down. Whoever asks meanwhile shares the attempt; after one that failed, the next starts another </summary>
    /// <returns> Why the link stayed up; null once it is down and released </returns>
    public Task<Exception?> EndAsync(DisconnectInfo info) => End(info, isDown: false, isClosing: false);

    /// <summary> The driver reports that the link is down </summary>
    public void ReportDown(DisconnectInfo info) => _ = End(info, isDown: true, isClosing: false);

    /// <summary> Ends the connection as its adapter closes. A link that stays up even now is given up: its driver is released and not called any more </summary>
    public Task CloseAsync() => End(new DisconnectInfo(DisconnectReason.LocalRequest), isDown: false, isClosing: true);

    /// <summary> The connection ends: nothing new starts, and what runs is cancelled or fails with this end. Called once. Must not block or throw </summary>
    protected abstract void Stop(DisconnectInfo info);

    /// <summary> Releases what belongs to the link once it is down or given up. Called once, after <see cref="Stop"/> </summary>
    protected virtual Task ReleaseAsync() => Task.CompletedTask;

    /// <summary> <see cref="Disconnected"/> completed: tells who else waits for the end of the link, before it is measured and logged. Called once </summary>
    protected virtual void OnDisconnected() { }

    /// <summary> The connection is over for the app. Called once </summary>
    protected abstract void LogDisconnected(DisconnectInfo info);

    /// <summary> Nothing is left to do or to report, so the role need not keep the link for closing the adapter. Called once, last </summary>
    protected abstract void Forget();

    private Task<Exception?> End(DisconnectInfo info, bool isDown, bool isClosing)
    {
        bool isFirst;
        Task<Exception?> attempt;
        lock (Lock)
        {
            isFirst = _ending is null;
            DisconnectInfo ending = _ending ??= info;
            _isDown |= isDown;
            _isClosing |= isClosing;
            // A lost link is down already: whoever sees its work fail below finds the connection disconnected
            if (isFirst && isDown)
                _disconnected.TrySetResult(info);
            if (_attempt is null || _mayTryAgain)
            {
                Task previous = _attempt ?? Task.CompletedTask;
                _mayTryAgain = false;
                // Off the caller's thread: a driver may report the end from its read loop, and the attempt calls back into it
                _attempt = Task.Run(() => TakeDownAsync(ending, previous));
            }
            attempt = _attempt;
        }
        if (!isFirst)
            return attempt;
        try
        {
            Stop(info);
        }
        finally
        {
            _stopped.SetResult();
        }
        return attempt;
    }

    /// <summary> Whoever closes the adapter waits for this, so everything is reported before it completes </summary>
    private async Task<Exception?> TakeDownAsync(DisconnectInfo info, Task previous)
    {
        // The one that failed may still log it
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _stopped.Task.ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            if (!IsDown())
                await _driver.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            failure = e;
        }
        bool isOver;
        lock (Lock)
        {
            // Reported down meanwhile: the attempt failed because there was nothing left to end
            if (_isDown)
                failure = null;
            isOver = failure is null || _isClosing;
            _mayTryAgain = !isOver;
        }
        if (isOver)
            await FinishAsync(info).ConfigureAwait(false);
        // Last, so nobody waits for a link that was given up because of what the logger does
        if (failure is not null)
            _logger.LogConnectionCleanupFailed(_peer, _diagnostics.Exception(failure));
        return failure;
    }

    /// <summary> The link is down or given up: releases it, wakes who waits for its end, then measures and logs. Runs once, in the last attempt </summary>
    private async Task FinishAsync(DisconnectInfo info)
    {
        Exception? failure = null;
        try
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The link is over either way; whoever waits for the end has nothing to do about it
            failure = e;
        }
        _disconnected.TrySetResult(info);
        try
        {
            OnDisconnected();
            if (IsOpened)
                Telemetry.Connections.Add(-1, Tags());
            LogDisconnected(info);
            if (failure is not null)
                _logger.LogConnectionCleanupFailed(_peer, _diagnostics.Exception(failure));
        }
        finally
        {
            Forget();
        }
    }

    private bool IsDown()
    {
        lock (Lock)
            return _isDown;
    }

    private TagList Tags() => new() { { Telemetry.BackendTag, _backend }, { Telemetry.RoleTag, _role } };
}
