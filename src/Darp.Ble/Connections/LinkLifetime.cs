using System.Diagnostics;
using Darp.Ble.Backends;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary>
/// Owns the end of one link: why it ends, the one attempt that takes it down, and when the app learns of it. Each role
/// derives what stops and what is released with its link. The first reason wins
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

    // Takes the link down; null before the connection ends
    private Task? _attempt;

    // The driver reported the link down, so there is nothing to ask it for
    private bool _isDown;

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

    /// <summary> Completes once, when the link is down </summary>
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

    /// <summary> Ends the connection because this app or its adapter is done with it </summary>
    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        EndAsync(new DisconnectInfo(DisconnectReason.LocalRequest)).WaitAsync(cancellationToken);

    /// <summary> Ends the connection and takes its link down. Whoever asks meanwhile shares the attempt </summary>
    public Task EndAsync(DisconnectInfo info) => End(info, isDown: false);

    /// <summary> Ends the connection like <see cref="EndAsync"/> if there is still a reason to </summary>
    /// <param name="info"> Why it ends </param>
    /// <param name="isDue"> Decides it, under <see cref="Lock"/>: the reason counts from the decision on. Must not run anyone's code </param>
    /// <returns> Whether it ends for this reason </returns>
    public bool TryEnd(DisconnectInfo info, Func<bool> isDue)
    {
        lock (Lock)
        {
            if (!isDue() || !TryBeginEnd(info, isDown: false, out _))
                return false;
        }
        StopWork(info);
        return true;
    }

    /// <summary> The driver reports that the link is down </summary>
    public void ReportDown(DisconnectInfo info) => _ = End(info, isDown: true);

    /// <summary>
    /// The connection ends: nothing new starts from now on. Called once, under <see cref="Lock"/>, so whoever sees the end
    /// can start nothing any more. Must not run anyone's code on this thread
    /// </summary>
    protected virtual void CloseAdmission(DisconnectInfo info) { }

    /// <summary> What runs or waits is cancelled or fails with this end. Called once, after <see cref="CloseAdmission"/>. Must not block or throw </summary>
    protected abstract void Stop(DisconnectInfo info);

    /// <summary> Releases what belongs to the link once it is down. Called once, after <see cref="Stop"/> </summary>
    protected virtual Task ReleaseAsync() => Task.CompletedTask;

    /// <summary> <see cref="Disconnected"/> completed: tells who else waits for the end of the link, before it is measured and logged. Called once </summary>
    protected virtual void OnDisconnected() { }

    /// <summary> The connection is over for the app. Called once </summary>
    protected abstract void LogDisconnected(DisconnectInfo info);

    /// <summary> Nothing is left to do or to report, so the role need not keep the link for closing the adapter. Called once, last </summary>
    protected abstract void Forget();

    private Task End(DisconnectInfo info, bool isDown)
    {
        bool isFirst;
        Task attempt;
        lock (Lock)
            isFirst = TryBeginEnd(info, isDown, out attempt);
        if (isFirst)
            StopWork(info);
        return attempt;
    }

    /// <summary> The step in which the connection ends, under <see cref="Lock"/>. Whoever it returns true for calls <see cref="StopWork"/> next, off the lock </summary>
    /// <returns> Whether the connection ends for this reason; otherwise it ends for an earlier one </returns>
    private bool TryBeginEnd(DisconnectInfo info, bool isDown, out Task attempt)
    {
        bool isFirst = _ending is null;
        _ending ??= info;
        _isDown |= isDown;
        if (isFirst)
            CloseAdmission(info);
        // A lost link is down already: whoever sees its work fail afterwards finds the connection disconnected
        if (isFirst && isDown)
            _disconnected.TrySetResult(info);
        // Off the caller's thread: a driver may report the end from its read loop, and the attempt calls back into it
        attempt = _attempt ??= Task.Run(() => TakeDownAsync(info));
        return isFirst;
    }

    private void StopWork(DisconnectInfo info)
    {
        try
        {
            Stop(info);
        }
        finally
        {
            _stopped.SetResult();
        }
    }

    /// <summary> Takes the link down, releases it, wakes who waits for its end, then measures and logs. Whoever closes the adapter waits for this, so everything is reported before it completes </summary>
    private async Task TakeDownAsync(DisconnectInfo info)
    {
        await _stopped.Task.ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            if (!IsDown())
                await _driver.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // A driver must not fail this. The link counts as down then: nobody could do anything more about it
            failure = e;
        }
        try
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The link is over either way; whoever waits for the end has nothing to do about it
            failure ??= e;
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
