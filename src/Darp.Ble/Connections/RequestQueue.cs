using System.Diagnostics;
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
    private readonly Action<DisconnectInfo> _end;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _closed = new();
    private readonly ITimer _timer;
    private readonly TaskCompletionSource _handOffsEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Holds the send order for a write without response that has no turn of its own
    private static readonly object FastCommand = new();

    // Guards the fields below: callers, the driver's callbacks and the ATT timer all move operations along
    private readonly Lock _lock = new();

    // Operations waiting for their turn, in call order
    private readonly LinkedList<Turn> _waiting = new();

    // The operation handed over that has not left the send order yet; the shared command request on the fast path
    private object? _sending;

    // The request that holds the ATT slot
    private Turn? _slotOwner;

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
    /// <param name="end"> Ends the connection, when the peer stops answering </param>
    /// <param name="logger"> The logger </param>
    public RequestQueue(
        BleAddress address,
        string backend,
        DiagnosticsSettings diagnostics,
        TimeProvider timeProvider,
        Action<DisconnectInfo> end,
        ILogger logger
    )
    {
        _backend = backend;
        _peer = diagnostics.Peer(address);
        _diagnostics = diagnostics;
        _timeProvider = timeProvider;
        _end = end;
        _logger = logger;
        _timer = timeProvider.CreateTimer(
            _ => OnTimer(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
    }

    /// <summary> Completes once every operation admitted before <see cref="Close"/> reached the driver; then the driver may be released </summary>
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
        var turn = new Turn(isRequest: true);
        try
        {
            await WaitForTurnAsync(turn, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            EndRefused(turn, span, e);
            throw;
        }
        var request = GattRequest.ForRequest(this, turn, _timeProvider.GetTimestamp(), _closed.Token);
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
        Task<T> finished = FinishAsync(answer, span, request, turn, registration);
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
        catch (Exception e) when (IsClosed)
        {
            // The driver fails what it ran when the link goes; the caller learns why the connection ended
            throw Disconnected(e);
        }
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
        bool fast;
        lock (_lock)
        {
            if (_closedInfo is not null)
            {
                var disconnected = new BleDisconnectedException(_closedInfo);
                End(span, Telemetry.Disconnected, disconnected);
                return ValueTask.FromException(disconnected);
            }
            fast = _waiting.Count == 0 && _sending is null && !cancellationToken.IsCancellationRequested;
            if (fast)
            {
                _sending = FastCommand;
                _invoking++;
                _unfinished++;
            }
        }
        return fast
            ? InvokeCommand(span, driver, value, turn: null, cancellationToken)
            : QueueCommandAsync(span, driver, value, cancellationToken);
    }

    /// <summary> Fails queued and new operations with the end of the connection; running ones end with the driver. Called once </summary>
    public void Close(DisconnectInfo info)
    {
        Turn[] dropped;
        lock (_lock)
        {
            _closedInfo = info;
            _transaction = null;
            dropped = [.. _waiting];
            _waiting.Clear();
            foreach (Turn turn in dropped)
                turn.State = TurnState.Dropped;
            if (_invoking == 0)
                _handOffsEnded.TrySetResult();
            if (_unfinished == 0)
                _drained.TrySetResult();
        }
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _closed.Cancel();
        foreach (Turn turn in dropped)
        {
            turn.Granted.TrySetException(new BleDisconnectedException(info));
            // A caller that cancels right now no longer waits; reading the exception marks it as observed
            _ = turn.Granted.Task.Exception;
        }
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
        bool leftSendOrder;
        lock (_lock)
        {
            if (_closedInfo is not null)
                return;
            _transaction = request;
            _sentAt = _timeProvider.GetTimestamp();
            // The first transaction puts the request on its way; the next operation may follow
            leftSendOrder = ReferenceEquals(_sending, request.Turn);
            if (leftSendOrder)
                _sending = null;
            _timer.Change(AttTimeout, Timeout.InfiniteTimeSpan);
        }
        if (leftSendOrder)
            Dispatch();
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

    private async Task WaitForTurnAsync(Turn turn, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_closedInfo is not null)
                throw new BleDisconnectedException(_closedInfo);
            _waiting.AddLast(turn);
            turn.State = TurnState.Waiting;
            _unfinished++;
        }
        Dispatch();
        try
        {
            await turn.Granted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Withdraw(turn);
            throw;
        }
        bool admitted;
        lock (_lock)
        {
            // Teardown waits for admitted hand-offs, so the driver is not released before it got the operation
            admitted = _closedInfo is null && !cancellationToken.IsCancellationRequested;
            if (admitted)
                _invoking++;
        }
        if (admitted)
            return;
        Leave(turn);
        cancellationToken.ThrowIfCancellationRequested();
        throw Disconnected(innerException: null);
    }

    /// <summary> Ends an operation that never got to the driver. Disposal waits for it, unless the queue was closed before it came </summary>
    private void EndRefused(Turn turn, Span span, Exception exception)
    {
        string outcome = Telemetry.OutcomeOf(exception);
        if (turn.State is TurnState.New)
            End(span, outcome, exception);
        else
            EndOperation(span, outcome, exception);
    }

    private async ValueTask QueueCommandAsync(
        Span span,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        var turn = new Turn(isRequest: false);
        try
        {
            await WaitForTurnAsync(turn, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            EndRefused(turn, span, e);
            throw;
        }
        await InvokeCommand(span, driver, value, turn, cancellationToken).ConfigureAwait(false);
    }

    /// <summary> Hands a write without response to the driver; the operation holds the send order until the backend accepted it </summary>
    private ValueTask InvokeCommand(
        Span span,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        Turn? turn,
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
            LeaveSendOrder(turn);
            Exception error = Translate(e, cancellationToken);
            EndOperation(span, Telemetry.OutcomeOf(error), error);
            return ValueTask.FromException(error);
        }
        finally
        {
            EndInvocation();
        }
        if (!accepted.IsCompletedSuccessfully)
            return AwaitCommandAsync(span, accepted, turn, cancellationToken);
        // Consumes the result, so a pooled source behind the task can be reused; it completed, so this never blocks
#pragma warning disable CA1849
        accepted.GetAwaiter().GetResult();
#pragma warning restore CA1849
        LeaveSendOrder(turn);
        if (IsClosed)
        {
            BleDisconnectedException disconnected = Disconnected(innerException: null);
            EndOperation(span, Telemetry.Disconnected, disconnected);
            return ValueTask.FromException(disconnected);
        }
        EndOperation(span, Telemetry.Success, exception: null);
        return ValueTask.CompletedTask;
    }

    private async ValueTask AwaitCommandAsync(
        Span span,
        ValueTask accepted,
        Turn? turn,
        CancellationToken cancellationToken
    )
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
        LeaveSendOrder(turn);
        EndOperation(span, error is null ? Telemetry.Success : Telemetry.OutcomeOf(error), error);
        if (error is not null)
            throw error;
    }

    /// <summary> Waits for the driver's task, then gives up the request's turn and ends its span, before the caller learns the result </summary>
    private async Task<T> FinishAsync<T>(
        Task<T> answer,
        Span span,
        GattRequest request,
        Turn turn,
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
            Leave(turn);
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

    /// <summary> The backend accepted a write without response or failed it, so the next operation can run </summary>
    private void LeaveSendOrder(Turn? turn)
    {
        if (turn is not null)
        {
            Leave(turn);
            return;
        }
        lock (_lock)
        {
            if (ReferenceEquals(_sending, FastCommand))
                _sending = null;
        }
        Dispatch();
    }

    /// <summary> Gives the next operation its turn, if the send order is free and, for a request, the ATT slot too </summary>
    private void Dispatch()
    {
        Turn granted;
        lock (_lock)
        {
            if (_closedInfo is not null || _sending is not null || _waiting.First is not { } head)
                return;
            if (head.Value.IsRequest && _slotOwner is not null)
                return;
            _waiting.RemoveFirst();
            granted = head.Value;
            granted.State = TurnState.Granted;
            _sending = granted;
            if (granted.IsRequest)
                _slotOwner = granted;
        }
        granted.Granted.TrySetResult();
    }

    /// <summary> A caller gave up while its operation waited; it may already have got its turn </summary>
    private void Withdraw(Turn turn)
    {
        TurnState state;
        lock (_lock)
        {
            state = turn.State;
            if (state is TurnState.Waiting)
            {
                _waiting.Remove(turn);
                turn.State = TurnState.Dropped;
            }
        }
        switch (state)
        {
            case TurnState.Granted:
                Leave(turn);
                break;
            case TurnState.Waiting:
                // The withdrawn turn may have held up the operations behind it
                Dispatch();
                break;
            case TurnState.New:
            case TurnState.Dropped:
                // It is not in the send order
                break;
        }
    }

    /// <summary> The operation leaves the send order and gives up the ATT slot, so the next one can run. Disposal still waits for it </summary>
    private void Leave(Turn turn)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_sending, turn))
                _sending = null;
            if (ReferenceEquals(_slotOwner, turn))
                _slotOwner = null;
        }
        Dispatch();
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
        var timeout = new DisconnectInfo(DisconnectReason.AttTimeout);
        lock (_lock)
        {
            if (_closedInfo is not null || _transaction is null)
                return;
            // A timer armed for an earlier transaction may fire before the one waiting now is due
            TimeSpan remaining = AttTimeout - _timeProvider.GetElapsedTime(_sentAt);
            if (remaining > TimeSpan.Zero)
            {
                _timer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            _transaction = null;
            // Together with the decision: an answer that is late by a moment does not count, and nothing follows it
            _closedInfo = timeout;
        }
        // First: this timer does not fire again, so nothing else would end the link
        _end(timeout);
        _logger.LogAttTimeout(_peer);
    }

    private BleDisconnectedException Disconnected(Exception? innerException)
    {
        DisconnectInfo info;
        lock (_lock)
            info = _closedInfo ?? throw new InvalidOperationException("The queue is not closed");
        return new BleDisconnectedException(info, innerException);
    }

    private enum TurnState
    {
        New,
        Waiting,
        Granted,
        Dropped,
    }

    /// <summary> The telemetry of one operation: its span, nothing when nobody listens, and when it was queued </summary>
    private readonly record struct Span(GattOperation Operation, Activity? Activity, long Started);

    /// <summary> An operation waiting for its turn in the send order. Its state changes under the queue's lock </summary>
    private sealed class Turn(bool isRequest)
    {
        public bool IsRequest { get; } = isRequest;

        public TurnState State { get; set; }

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
