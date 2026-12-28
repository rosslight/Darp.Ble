namespace Darp.Ble.Connections;

/// <summary>
/// Takes the link of an ended connection down. One attempt runs at a time and everyone who asks meanwhile shares it; after
/// one that failed, the next who asks starts another, unless it failed while the adapter closed
/// </summary>
internal sealed class LinkTakeDown
{
    private readonly Func<LinkTakeDown, Task> _attempt;
    private readonly Action _onDone;
    private readonly Func<bool> _isClosing;

    // Guards the fields below: the app asks while an attempt ends or the driver reports the link down
    private readonly Lock _lock = new();

    // The attempt that runs
    private TaskCompletionSource<Exception?>? _running;

    // Why the attempt that runs, or the last one, failed
    private Exception? _failure;
    private bool _isReportedDown;
    private bool _isDone;

    // The adapter closes: a link that stayed up is not tried again, as its driver goes with the adapter
    private bool _isClosed;

    /// <summary> Runs nothing yet </summary>
    /// <param name="attempt"> Takes the link down through the driver and says with <see cref="Fail"/> when that failed </param>
    /// <param name="onDone"> Called once, when the link is down and the attempt is over; before those who wait for it go on </param>
    /// <param name="isClosing"> Whether the adapter closes: an attempt that fails then was the last </param>
    public LinkTakeDown(Func<LinkTakeDown, Task> attempt, Action onDone, Func<bool> isClosing)
    {
        _attempt = attempt;
        _onDone = onDone;
        _isClosing = isClosing;
    }

    /// <summary> Whether the link is down and nothing is left to do </summary>
    public bool IsDone
    {
        get
        {
            lock (_lock)
                return _isDone;
        }
    }

    /// <summary> Whether the adapter closed, so nobody tries again </summary>
    public bool IsClosed
    {
        get
        {
            lock (_lock)
                return _isClosed;
        }
    }

    /// <summary> Whether the driver reported the link down </summary>
    public bool IsReportedDown
    {
        get
        {
            lock (_lock)
                return _isReportedDown;
        }
    }

    /// <summary> Joins the attempt that runs, or starts one unless the link is down already or was given up </summary>
    /// <returns> Why the link could not be taken down; null once it is down </returns>
    public Task<Exception?> RunAsync()
    {
        TaskCompletionSource<Exception?> attempt;
        lock (_lock)
        {
            if (_running is not null)
                return _running.Task;
            if (_isDone)
                return Task.FromResult<Exception?>(null);
            // Given up: the driver is not called any more, but the link may still go down by itself
            if (_isClosed && _failure is not null)
                return Task.FromResult(_isReportedDown ? null : _failure);
            attempt = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _running = attempt;
            _failure = null;
        }
        // Off the caller's thread: a driver may report a disconnect from its read loop, and the attempt calls back into it
        _ = Task.Run(() => RunAsync(attempt));
        return attempt.Task;
    }

    /// <summary> Gives a link up that stayed up, once the attempt that runs is over </summary>
    public Task CloseAsync()
    {
        lock (_lock)
        {
            _isClosed = true;
            return _running?.Task ?? Task.CompletedTask;
        }
    }

    /// <summary> The attempt that runs could not take the link down </summary>
    public void Fail(Exception failure)
    {
        lock (_lock)
            _failure = failure;
    }

    /// <summary> The driver reported the link down: no attempt fails from now on. After a failed one, another has to finish </summary>
    public void MarkReportedDown()
    {
        lock (_lock)
            _isReportedDown = true;
    }

    private async Task RunAsync(TaskCompletionSource<Exception?> attempt)
    {
        try
        {
            await _attempt(this).ConfigureAwait(false);
        }
        finally
        {
            // Whatever failed, e.g. the app's logger: disposal waits for this
            Exception? failure;
            lock (_lock)
            {
                if (_isReportedDown)
                    _failure = null;
                failure = _failure;
                _isDone = failure is null;
                // Closing waits for this attempt instead of repeating it, also when it gets to this link only later
                _isClosed |= _isClosing();
                _running = null;
            }
            if (failure is null)
                _onDone();
            attempt.SetResult(failure);
        }
    }
}
