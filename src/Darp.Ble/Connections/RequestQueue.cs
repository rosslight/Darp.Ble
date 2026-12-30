using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary> Hands a connection's operations to its driver in call order and ends the connection when the peer stops answering </summary>
/// <remarks>
/// Two things are separate: the send order, which every operation keeps, and the one ATT slot, which only requests take.
/// An operation leaves the send order once it is on its way: a request at its first transaction, a write without response once
/// the backend accepted it. A request keeps the slot until the driver's task ends, also after its caller gave up, so a write
/// without response may follow a sent request but never overtakes a request still waiting for the slot
/// <para/>
/// The call order rests on an assumption: a turn that is given back goes to the operation that waits longest, and nobody
/// who comes meanwhile gets it. <see cref="SemaphoreSlim"/> does so on .NET 10 for waits made with WaitAsync, but its
/// documentation does not promise it. <see cref="ConnectedCentral"/> rests on the same. If a runtime changes it, writes
/// overtake silently, and two tests fail: EveryOperationThatWaits_GetsItsTurnInCallOrder when another one that waits is
/// first, and AWriteCalledWhileATurnIsHandedOver_StaysBehindThoseThatWait when a newcomer is
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The connection drains the queue once it ended; draining releases the timer and the token source"
)]
internal sealed class RequestQueue
{
    /// <summary> How long a peer may take to answer a transaction (Core spec Vol 3 Part F 3.3.3) </summary>
    private static readonly TimeSpan AttTimeout = TimeSpan.FromSeconds(30);

    private readonly string _backend;
    private readonly object _peer;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly TimeProvider _timeProvider;
    private readonly Func<DisconnectInfo, Func<bool>, bool> _tryEnd;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _closed = new();
    private readonly ITimer _timer;
    private readonly TaskCompletionSource _handOffsEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The send order, which every operation takes in call order, and the one ATT slot, which a request takes while it holds
    // the send order. So nothing overtakes a request that waits for the slot.
    // Without a maximum of 1, because Close gives each one turn more than it had. So a turn that is given back twice goes
    // unnoticed here; the tests of the turns notice it. Neither has a wait handle, so there is nothing to dispose
    private readonly SemaphoreSlim _sendOrder = new(1);
    private readonly SemaphoreSlim _slot = new(1);

    // The link's lock. Guards the fields below: callers, the driver's callbacks and the ATT timer all move operations along
    private readonly Lock _lock;

    // Driver calls in progress, and operations admitted whose span has not ended yet
    private int _invoking;
    private int _unfinished;

    // Why the connection ended, once it did; queued and new operations fail with it
    private DisconnectInfo? _closedInfo;

    // The transaction waiting for its answer, and when it was sent, as a monotonic timestamp of the time provider
    private GattRequest? _transaction;
    private long _sentAt;

    /// <summary> Creates the queue of one connection </summary>
    /// <param name="address"> The peer, for logging </param>
    /// <param name="backend"> The backend, for spans and metrics </param>
    /// <param name="diagnostics"> What spans may contain </param>
    /// <param name="timeProvider"> The clock of the ATT timeout </param>
    /// <param name="tryEnd"> Ends the connection, when the peer stops answering: see <see cref="LinkLifetime.TryEnd"/> </param>
    /// <param name="linkLock"> The lock under which the link ends, so nobody sees that end while the queue still admits operations </param>
    /// <param name="logger"> The logger </param>
    public RequestQueue(
        BleAddress address,
        string backend,
        DiagnosticsSettings diagnostics,
        TimeProvider timeProvider,
        Func<DisconnectInfo, Func<bool>, bool> tryEnd,
        Lock linkLock,
        ILogger logger
    )
    {
        _backend = backend;
        _peer = diagnostics.Peer(address);
        _diagnostics = diagnostics;
        _timeProvider = timeProvider;
        _tryEnd = tryEnd;
        _lock = linkLock;
        _logger = logger;
        _timer = timeProvider.CreateTimer(
            _ => OnTimer(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
    }

    /// <summary> Completes once every operation admitted before <see cref="CloseAdmission"/> reached the driver; then the driver may be released </summary>
    public Task WhenHandOffsEnded => _handOffsEnded.Task;

    private bool IsClosed
    {
        get
        {
            lock (_lock)
                return _closedInfo is not null;
        }
    }

    /// <summary> Runs a request, which takes the ATT slot until the driver's task ends </summary>
    /// <param name="operation"> What the request is, for its span and metric </param>
    /// <param name="send"> Sends the request through the driver </param>
    /// <param name="cancellationToken"> Gives up waiting. A request still queued is dropped; a sent one ends abandoned </param>
    /// <exception cref="BleDisconnectedException"> The connection ended before or while the request ran </exception>
    public async Task<T> RunAsync<T>(
        GattOperation operation,
        Func<GattRequest, Task<T>> send,
        CancellationToken cancellationToken
    )
    {
        // From enqueue to the end of the operation; the driver's own spans nest inside
        var span = new Span(operation, operation.Start(_backend, _peer), _timeProvider.GetTimestamp());
        if (!TryEnter(isInvoking: false))
            throw Refuse(span);
        try
        {
            await WaitForTurnAsync(isRequest: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            EndOperation(span, Telemetry.OutcomeOf(e), e);
            throw;
        }
        var request = GattRequest.ForRequest(this, _timeProvider.GetTimestamp(), _closed.Token);
        // Cancels the hand-off as soon as the caller gives up, also while the driver still runs synchronously
        CancellationTokenRegistration registration = cancellationToken.Register(() => request.Cancel());
        Task<T> answer;
        try
        {
            answer = InvokeAsync(send, request);
        }
        finally
        {
            EndInvocation();
        }
        // Owns the end of the operation, also after the caller gave up: the turn first, then telemetry, then the caller
        Task<T> finished = FinishAsync(answer, span, request, registration);
        T result;
        try
        {
            result = await finished.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            bool isAbandoned = request.Cancel();
            // Nobody waits for the result anymore; a failure is in the request's span and metric
            _ = finished.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
            if (isAbandoned)
                _logger.LogRequestAbandoned(_peer);
            // The driver may have ended with its hand-off token before the wait saw the caller's
            if (e.LacksTokenOf(cancellationToken))
                throw e.WithToken(cancellationToken);
            throw;
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested)
        {
            // The driver failed before the wait saw the caller's token
            throw new OperationCanceledException("The request was cancelled", e, cancellationToken);
        }
        catch (Exception e) when (IsClosed)
        {
            // The driver fails what it ran when the link goes; the caller learns why the connection ended
            throw Disconnected(e);
        }
        // The driver answered before the wait saw the caller's token. It may have stopped halfway, e.g. in a long read, so
        // its answer may be cut short
        cancellationToken.ThrowIfCancellationRequested();
        // An answer that completes once the connection ended does not count; the caller sees the same end as Disconnected
        if (IsClosed)
            throw Disconnected(innerException: null);
        return result;
    }

    /// <summary> Runs a write without response, which leaves the send order once the backend accepted it </summary>
    /// <param name="operation"> What the write is, for its span and metric </param>
    /// <param name="driver"> The characteristic to write </param>
    /// <param name="value"> The value </param>
    /// <param name="cancellationToken"> Cancels the write until the backend accepted it </param>
    /// <remarks> With nothing queued and a driver that accepts at once, this allocates nothing </remarks>
    /// <exception cref="BleDisconnectedException"> The connection ended before the backend accepted the write </exception>
    public ValueTask RunCommandAsync(
        GattOperation operation,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        Activity? previous = Activity.Current;
        try
        {
            var span = new Span(operation, operation.Start(_backend, _peer), _timeProvider.GetTimestamp());
            return RunCommandCore(span, driver, value, cancellationToken);
        }
        finally
        {
            // This method is not async, so the span must not stay current for the caller
            if (!ReferenceEquals(Activity.Current, previous))
                Activity.Current = previous;
        }
    }

    private ValueTask RunCommandCore(
        Span span,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        bool isNext = !cancellationToken.IsCancellationRequested && _sendOrder.Wait(0, CancellationToken.None);
        if (TryEnter(isInvoking: isNext))
        {
            return isNext
                ? InvokeCommand(span, driver, value, cancellationToken)
                : QueueCommandAsync(span, driver, value, cancellationToken);
        }
        if (isNext)
            _sendOrder.Release();
        return ValueTask.FromException(Refuse(span));
    }

    /// <summary> New operations fail with the end of the connection from now on. Called once, before <see cref="Close"/> </summary>
    public void CloseAdmission(DisconnectInfo info)
    {
        lock (_lock)
        {
            _closedInfo = info;
            _transaction = null;
            if (_invoking == 0)
                _handOffsEnded.TrySetResult();
            if (_unfinished == 0)
                _drained.TrySetResult();
        }
    }

    /// <summary> Fails the operations that wait; running ones end with the driver. Called once </summary>
    public void Close()
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _closed.Cancel();
        // Whoever waits gets a turn now, sees that the connection ended and passes the turn on
        _slot.Release();
        _sendOrder.Release();
    }

    /// <summary> Waits until every operation ended, then releases the timer. Call after <see cref="Close"/> and once the driver ended its tasks </summary>
    public async Task DrainAsync()
    {
        await _drained.Task.ConfigureAwait(false);
        await _timer.DisposeAsync().ConfigureAwait(false);
        _closed.Dispose();
    }

    internal void OnTransactionSent(GattRequest request)
    {
        lock (_lock)
        {
            if (_closedInfo is not null)
                return;
            _transaction = request;
            _sentAt = _timeProvider.GetTimestamp();
            _timer.Change(AttTimeout, Timeout.InfiniteTimeSpan);
        }
        // The first transaction puts the request on its way; the next operation may follow
        LeaveSendOrder(request);
    }

    internal void OnTransactionAnswered(GattRequest request)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_transaction, request))
                return;
            _transaction = null;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary> Counts an operation in, so disposal waits for it, unless the connection ended </summary>
    /// <param name="isInvoking"> Whether it goes to the driver at once </param>
    private bool TryEnter(bool isInvoking)
    {
        lock (_lock)
        {
            if (_closedInfo is not null)
                return false;
            _unfinished++;
            if (isInvoking)
                _invoking++;
            return true;
        }
    }

    private BleDisconnectedException Refuse(Span span)
    {
        BleDisconnectedException disconnected = Disconnected(innerException: null);
        End(span, Telemetry.Disconnected, disconnected);
        return disconnected;
    }

    /// <summary> Waits for the send order and, for a request, the ATT slot; when it throws, the operation holds neither </summary>
    private async Task WaitForTurnAsync(bool isRequest, CancellationToken cancellationToken)
    {
        await _sendOrder.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (isRequest)
                await _slot.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _sendOrder.Release();
            throw;
        }
        lock (_lock)
        {
            // Teardown waits for admitted hand-offs, so the driver is not released before it got the operation
            if (_closedInfo is null && !cancellationToken.IsCancellationRequested)
            {
                _invoking++;
                return;
            }
        }
        if (isRequest)
            _slot.Release();
        _sendOrder.Release();
        cancellationToken.ThrowIfCancellationRequested();
        throw Disconnected(innerException: null);
    }

    private async ValueTask QueueCommandAsync(
        Span span,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await WaitForTurnAsync(isRequest: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            EndOperation(span, Telemetry.OutcomeOf(e), e);
            throw;
        }
        await InvokeCommand(span, driver, value, cancellationToken).ConfigureAwait(false);
    }

    /// <summary> Hands a write without response to the driver; the operation holds the send order until the backend accepted it </summary>
    private ValueTask InvokeCommand(
        Span span,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        ValueTask accepted;
        try
        {
            accepted = driver.WriteWithoutResponseAsync(value, cancellationToken, _closed.Token);
        }
        catch (Exception e)
        {
            _sendOrder.Release();
            Exception error = Translate(e, cancellationToken);
            EndOperation(span, Telemetry.OutcomeOf(error), error);
            return ValueTask.FromException(error);
        }
        finally
        {
            EndInvocation();
        }
        if (!accepted.IsCompletedSuccessfully)
            return AwaitCommandAsync(span, accepted, cancellationToken);
        // Consumes the result, so a pooled source behind the task can be reused; it completed, so this never blocks
#pragma warning disable CA1849
        accepted.GetAwaiter().GetResult();
#pragma warning restore CA1849
        _sendOrder.Release();
        if (IsClosed)
        {
            BleDisconnectedException disconnected = Disconnected(innerException: null);
            EndOperation(span, Telemetry.Disconnected, disconnected);
            return ValueTask.FromException(disconnected);
        }
        EndOperation(span, Telemetry.Success, exception: null);
        return ValueTask.CompletedTask;
    }

    private async ValueTask AwaitCommandAsync(Span span, ValueTask accepted, CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            await accepted.ConfigureAwait(false);
            if (IsClosed)
                error = Disconnected(innerException: null);
        }
        catch (Exception e)
        {
            error = Translate(e, cancellationToken);
        }
        _sendOrder.Release();
        EndOperation(span, error is null ? Telemetry.Success : Telemetry.OutcomeOf(error), error);
        // Keeps the stack of the driver's failure
        if (error is not null)
            ExceptionDispatchInfo.Throw(error);
    }

    /// <summary> Waits for the driver's task, then gives up the request's turn and ends its span, before the caller learns the result </summary>
    private async Task<T> FinishAsync<T>(
        Task<T> answer,
        Span span,
        GattRequest request,
        CancellationTokenRegistration registration
    )
    {
        Exception? error = null;
        try
        {
            return await answer.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            error = e;
            throw;
        }
        finally
        {
            string outcome =
                IsClosed ? Telemetry.Disconnected
                : request.IsAbandoned || error is OperationCanceledException ? Telemetry.Cancelled
                : error is null ? Telemetry.Success
                : Telemetry.OutcomeOf(error);
            await registration.DisposeAsync().ConfigureAwait(false);
            request.Complete();
            OnTransactionAnswered(request);
            LeaveSendOrder(request);
            _slot.Release();
            try
            {
                if (request.IsAbandoned && _logger.IsEnabled(LogLevel.Debug))
                    _logger.LogAbandonedRequestCompleted(_peer, _timeProvider.GetElapsedTime(request.StartedAt));
            }
            finally
            {
                EndOperation(span, outcome, error);
            }
        }
    }

    /// <summary> Ends the span of an operation that was admitted, then counts it as ended: disposal waits for this, and nothing is reported after it </summary>
    private void EndOperation(Span span, string outcome, Exception? exception)
    {
        try
        {
            End(span, outcome, exception);
        }
        finally
        {
            lock (_lock)
            {
                _unfinished--;
                if (_closedInfo is not null && _unfinished == 0)
                    _drained.TrySetResult();
            }
        }
    }

    private void End(Span span, string outcome, Exception? exception)
    {
        Telemetry.Finish(span.Activity, outcome, exception, _diagnostics);
        Telemetry.RequestDuration.Record(
            _timeProvider.GetElapsedTime(span.Started).TotalSeconds,
            new TagList
            {
                { Telemetry.BackendTag, _backend },
                { Telemetry.OperationTag, span.Operation.Name },
                { Telemetry.OutcomeTag, outcome },
            }
        );
    }

    private Exception Translate(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            OperationCanceledException e when cancellationToken.IsCancellationRequested => e.LacksTokenOf(
                cancellationToken
            )
                ? e.WithToken(cancellationToken)
                : e,
            _ => IsClosed ? Disconnected(exception) : exception,
        };

    /// <summary> The request is on its way, or ended before it was; only the first call counts </summary>
    private void LeaveSendOrder(GattRequest request)
    {
        lock (_lock)
        {
            if (!request.HoldsSendOrder)
                return;
            request.HoldsSendOrder = false;
        }
        _sendOrder.Release();
    }

    private void EndInvocation()
    {
        lock (_lock)
        {
            _invoking--;
            if (_invoking == 0 && _closedInfo is not null)
                _handOffsEnded.TrySetResult();
        }
    }

    private static async Task<T> InvokeAsync<T>(Func<GattRequest, Task<T>> send, GattRequest request) =>
        await send(request).ConfigureAwait(false);

    private void OnTimer()
    {
        // The link decides, so the operations and Disconnected name the same reason. First: this timer does not fire again,
        // so nothing else would end the link
        if (_tryEnd(new DisconnectInfo(DisconnectReason.AttTimeout), IsOverdue))
            _logger.LogAttTimeout(_peer);
    }

    /// <summary>
    /// Whether the peer took too long to answer. The link ends in the same step then: an answer that is late by a moment does
    /// not count, and nothing follows it. Called under the link's lock
    /// </summary>
    private bool IsOverdue()
    {
        if (_closedInfo is not null || _transaction is null)
            return false;
        TimeSpan remaining = AttTimeout - _timeProvider.GetElapsedTime(_sentAt);
        if (remaining <= TimeSpan.Zero)
            return true;
        // A timer armed for an earlier transaction may fire before the one waiting now is due
        _timer.Change(remaining, Timeout.InfiniteTimeSpan);
        return false;
    }

    private BleDisconnectedException Disconnected(Exception? innerException)
    {
        DisconnectInfo info;
        lock (_lock)
            info = _closedInfo ?? throw new InvalidOperationException("The queue is not closed");
        return new BleDisconnectedException(info, innerException);
    }

    /// <summary> The telemetry of one operation: its span, nothing when nobody listens, and when it was queued </summary>
    private readonly record struct Span(GattOperation Operation, Activity? Activity, long Started);
}
