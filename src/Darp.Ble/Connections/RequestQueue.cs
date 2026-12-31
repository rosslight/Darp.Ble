using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary> Hands a connection's operations to its driver and ends the connection when the peer stops answering </summary>
/// <remarks>
/// Requests and writes without response wait apart, each kind in call order: a request for the one ATT slot, which it keeps
/// until the driver's task ends, also after its caller gave up; a write for its turn, which ends once the backend accepted it.
/// Nothing orders a request and a write whose callers awaited neither, so a backlog of the one never holds up the other
/// <para/>
/// The call order rests on an assumption: a turn that is given back goes to the operation that waits longest, and nobody
/// who comes meanwhile gets it. <see cref="SemaphoreSlim"/> does so on .NET 10 for waits made with WaitAsync, but its
/// documentation does not promise it. <see cref="ConnectedCentral"/> rests on the same. If a runtime changes it, operations
/// overtake silently. RequestsAndWritesWithoutResponse_EachKeepTheirCallOrder fails when another one that waits is first;
/// no test covers a newcomer that is
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The connection drains the queue once it ended; draining releases the timer and the token source"
)]
internal sealed class RequestQueue
{
    private readonly string _backend;
    private readonly object _peer;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _closed = new();
    private readonly AttTimeout _attTimeout;

    // Operations admitted whose span has not ended yet, and calls into the driver in progress. Two lifetimes: the driver is
    // released once nothing calls it, while its tasks may still run; draining waits for the operations. Closed together
    private readonly OperationTracker _operations = new();
    private readonly OperationTracker _handOffs = new();

    // The one ATT slot, for requests, and the turn of the writes without response.
    // Without a maximum of 1, because Close gives each one turn more than it had. So a turn that is given back twice goes
    // unnoticed: each operation has to give its turn back exactly once. Neither has a wait handle, so there is nothing to dispose
    private readonly SemaphoreSlim _slot = new(1);
    private readonly SemaphoreSlim _writeTurn = new(1);

    // The link's lock. Guards the field below
    private readonly Lock _lock;

    // Why the connection ended, once it did; queued and new operations fail with it
    private DisconnectInfo? _closedInfo;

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
        _lock = linkLock;
        _logger = logger;
        _attTimeout = new AttTimeout(timeProvider, tryEnd, linkLock, _peer, logger);
    }

    /// <summary>
    /// Completes once the connection ended and no call into the driver is in progress; none follows, so the driver may be
    /// released. Operations that still wait for their turn never reach it
    /// </summary>
    public Task WhenHandOffsEnded => _handOffs.Drained;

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
        await EnterAsync(_slot, span, cancellationToken).ConfigureAwait(false);
        // Lives until the driver's task ends
        var handOff = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var request = new GattRequest(
            _attTimeout,
            _lock,
            _timeProvider.GetTimestamp(),
            handOff.Token,
            cancellationToken
        );
        // Owns the end of the operation, also after the caller gave up: the turn first, then telemetry, then the caller
        Task<T> finished = RunToEndAsync(send, request, span, handOff);
        T result;
        try
        {
            result = await finished.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            // Nobody waits for the result anymore; a failure is in the request's span and metric
            _ = finished.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
            if (request.IsUnderWay)
                _logger.LogRequestAbandoned(_peer);
            await LeaveCancellationAsync();
            // The driver may have ended with its hand-off token before the wait saw the caller's
            if (e.LacksTokenOf(cancellationToken))
                throw e.WithToken(cancellationToken);
            throw;
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested)
        {
            // The driver failed before the wait saw the caller's token
            await LeaveCancellationAsync();
            throw new OperationCanceledException("The request was cancelled", e, cancellationToken);
        }
        catch (Exception e) when (IsClosed)
        {
            // The driver fails what it ran when the link goes; the caller learns why the connection ended
            await LeaveCancellationAsync();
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

    /// <summary> Runs a write without response, whose turn ends once the backend accepted it </summary>
    /// <param name="operation"> What the write is, for its span and metric </param>
    /// <param name="driver"> The characteristic to write </param>
    /// <param name="value"> The value </param>
    /// <param name="cancellationToken"> Cancels the write until the backend accepted it </param>
    /// <remarks> With no write before it and a driver that accepts at once, this allocates nothing </remarks>
    /// <exception cref="BleDisconnectedException"> The connection ended before the backend accepted the write </exception>
    public async ValueTask RunCommandAsync(
        GattOperation operation,
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        var span = new Span(operation, operation.Start(_backend, _peer), _timeProvider.GetTimestamp());
        await EnterAsync(_writeTurn, span, cancellationToken).ConfigureAwait(false);
        Exception? error = null;
        try
        {
            await Invoke(driver, value, cancellationToken).ConfigureAwait(false);
            // Accepted once the connection ended does not count, as for a request
            if (IsClosed)
                error = Disconnected(innerException: null);
        }
        catch (Exception e)
        {
            error = Translate(e, cancellationToken);
        }
        _writeTurn.Release();
        EndOperation(span, error is null ? Telemetry.Success : Telemetry.OutcomeOf(error), error);
        if (error is null)
            return;
        await LeaveCancellationAsync();
        // Keeps the stack of the driver's failure
        ExceptionDispatchInfo.Throw(error);
    }

    /// <summary> New operations fail with the end of the connection from now on. Called once, before <see cref="Close"/> </summary>
    public void CloseAdmission(DisconnectInfo info)
    {
        lock (_lock)
        {
            _closedInfo = info;
            _attTimeout.Stop();
            _operations.Close();
            _handOffs.Close();
        }
    }

    /// <summary> Fails the operations that wait; running ones end with the driver. Called once </summary>
    public void Close()
    {
        _closed.Cancel();
        // Whoever waits gets a turn now, sees that the connection ended and passes the turn on
        _slot.Release();
        _writeTurn.Release();
    }

    /// <summary> Waits until every operation ended, then releases the timer. Call after <see cref="Close"/> and once the driver ended its tasks </summary>
    public async Task DrainAsync()
    {
        await _operations.Drained.ConfigureAwait(false);
        await _attTimeout.DisposeAsync().ConfigureAwait(false);
        _closed.Dispose();
    }

    /// <summary> Admits an operation, waits for its turn and admits its hand-off to the driver; when it throws, the operation ended and holds nothing </summary>
    private async Task EnterAsync(SemaphoreSlim turn, Span span, CancellationToken cancellationToken)
    {
        if (!_operations.TryEnter())
        {
            BleDisconnectedException refused = Disconnected(innerException: null);
            End(span, Telemetry.Disconnected, refused);
            throw refused;
        }
        try
        {
            await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            // Teardown waits for admitted hand-offs, so the driver is not released before it got the operation
            if (!cancellationToken.IsCancellationRequested && _handOffs.TryEnter())
                return;
            turn.Release();
            cancellationToken.ThrowIfCancellationRequested();
            throw Disconnected(innerException: null);
        }
        catch (Exception e)
        {
            EndOperation(span, Telemetry.OutcomeOf(e), e);
            throw;
        }
    }

    /// <summary> Lets the caller of an operation go on outside the cancellation, or the end of the connection, that ended it </summary>
    /// <remarks>
    /// A task may complete on the thread that cancels, and what awaits it then goes on there. An app that blocks at that point
    /// would hold up whoever cancels, e.g. the driver that reports a lost link. Waits for a semaphore do this by themselves
    /// </remarks>
    private static ConfiguredTaskAwaitable LeaveCancellationAsync() =>
        Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    /// <summary> Hands a request to the driver, waits for its task, then gives up the request's turn and ends its span, before the caller learns the result </summary>
    private async Task<T> RunToEndAsync<T>(
        Func<GattRequest, Task<T>> send,
        GattRequest request,
        Span span,
        CancellationTokenSource handOff
    )
    {
        Exception? error = null;
        try
        {
            return await InvokeAsync(send, request).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            error = e;
            throw;
        }
        finally
        {
            // Read once: the caller may still give up while this ends
            bool isAbandoned = request.End() && request.IsAbandoned;
            string outcome =
                IsClosed ? Telemetry.Disconnected
                : isAbandoned || error is OperationCanceledException ? Telemetry.Cancelled
                : error is null ? Telemetry.Success
                : Telemetry.OutcomeOf(error);
            handOff.Dispose();
            _attTimeout.Clear(request);
            _slot.Release();
            try
            {
                if (isAbandoned && _logger.IsEnabled(LogLevel.Debug))
                    _logger.LogAbandonedRequestCompleted(_peer, _timeProvider.GetElapsedTime(request.StartedAt));
            }
            finally
            {
                EndOperation(span, outcome, error);
            }
        }
    }

    /// <summary> Ends the span of an operation that was admitted, then counts it as ended: disposal waits for this, so no admitted operation is reported after it </summary>
    private void EndOperation(Span span, string outcome, Exception? exception)
    {
        try
        {
            End(span, outcome, exception);
        }
        finally
        {
            _operations.Exit();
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

    /// <summary> Hands a request that got its turn to the driver; the hand-off ends as the driver returns its task </summary>
    /// <remarks> Async, so what the driver changes in its execution context does not reach the end of the span and the metric </remarks>
    private async Task<T> InvokeAsync<T>(Func<GattRequest, Task<T>> send, GattRequest request)
    {
        Task<T> answer;
        try
        {
            answer = send(request);
        }
        finally
        {
            _handOffs.Exit();
        }
        return await answer.ConfigureAwait(false);
    }

    /// <summary> Hands a write without response that got its turn to the driver </summary>
    private ValueTask Invoke(
        IRemoteCharacteristicDriver driver,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return driver.WriteWithoutResponseAsync(value, cancellationToken, _closed.Token);
        }
        finally
        {
            _handOffs.Exit();
        }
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
