using System.Diagnostics;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gatt;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary> A central connected to the adapter's peripheral role. It ends once; afterwards it cannot be used again </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The app does not own a central; its connection's end releases them once the handlers returned"
)]
public sealed class ConnectedCentral
{
    private readonly BlePeripheral _peripheral;
    private readonly IPeripheralDriver _driver;
    private readonly ICentralConnectionDriver _connection;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly DiagnosticsSettings _diagnostics;

    // Completes when the link is down or the driver failed to take it down. Its handlers may still be returning then, so a
    // handler can await it
    private readonly TaskCompletionSource<DisconnectInfo> _disconnected = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Takes the link down through the driver
    private readonly LinkTakeDown _takeDown;

    // Completes once no handler or notification starts any more and the ones running were cancelled; the link goes down only then
    private readonly TaskCompletionSource _endedForApp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Completes after _disconnected did, the handlers returned and the states were disposed; adapter disposal waits for it
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Guards _ending, _counted, _subscriptions and the write commands: the driver's thread ends the connection while the app uses it
    private readonly Lock _lock = new();

    // Why the connection ends, once it started ending; the first reason wins
    private DisconnectInfo? _ending;

    // The first attempt to take the link down
    private Task<Exception?>? _firstAttempt;

    // Whether this connection counts in darp.ble.connection.count; set when the peripheral takes it in
    private bool _counted;

    // The characteristics this central turned notifications on for, each with the lifetime of its notifications: cancelled
    // once the central turns them off, or by _notificationLifetime. None is added once the connection ends
    private readonly Dictionary<GattCharacteristicDefinition, CancellationTokenSource> _subscriptions = [];

    // State of the app for this connection. Its own lock: a slow factory must not block the driver's thread,
    // which takes _lock to end the connection
    private readonly Lock _stateLock = new();
    private readonly Dictionary<Type, object> _states = [];
    private bool _statesSealed;

    // Hosted handlers of this central: one at a time, cancelled and awaited when the connection ends
    private readonly SemaphoreSlim _handlerTurn = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly OperationTracker _handlers = new();

    // Writes without response whose handler did not return yet. Nothing slows the central down when they pile up behind
    // a slow handler, so the ones beyond the limit are dropped
    private int _writeCommands;
    private bool _droppedWriteCommand;

    // Notifications to this central, sent one after another in call order; the connection's end cancels and awaits them
    private readonly OperationTracker _notifications = new();

    // Not the handlers' lifetime: the app's code that blocks in reaction to that one would hold the notifications back
    private readonly CancellationTokenSource _notificationLifetime = new();
    private readonly SemaphoreSlim _notifyTurn = new(1, 1);

    internal ConnectedCentral(
        BlePeripheral peripheral,
        IPeripheralDriver driver,
        ICentralConnectionDriver connection,
        TimeProvider timeProvider,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        _peripheral = peripheral;
        _driver = driver;
        _connection = connection;
        _timeProvider = timeProvider;
        _logger = logger;
        Address = connection.Address;
        Peer = diagnostics.Peer(connection.Address);
        _diagnostics = diagnostics;
        _takeDown = new LinkTakeDown(TakeLinkDownAsync, onDone: RemoveOnceReleased, () => peripheral.Adapter.IsClosing);
    }

    /// <summary> The address of the central </summary>
    public BleAddress Address { get; }

    /// <summary> The longest value a notification to this central can carry, from the MTU it agreed on; it may grow later </summary>
    /// <remarks>
    /// 20 bytes until the central asks for a larger MTU, which many do right after connecting. At most 512 bytes, the
    /// longest value of an attribute. Longer notifications are rejected on every backend
    /// </remarks>
    public int MaxNotificationLength => AttPayload.MaxLength(_connection.Mtu);

    /// <summary> Completes once, when the connection ended and its link is down, with why it ended; also when the backend could not take the link down, which <see cref="DisconnectAsync"/> reports </summary>
    /// <remarks>
    /// Handlers that still run then were cancelled and may still be returning; the states are disposed after they returned.
    /// So a handler of this central can await it
    /// </remarks>
    public Task<DisconnectInfo> Disconnected => _disconnected.Task;

    /// <summary> Ends the connection. Calling it meanwhile waits for the same end; once the link is down, it does nothing </summary>
    /// <remarks> Does not wait for the handlers, so a handler of this central can await it </remarks>
    /// <param name="cancellationToken"> Stops waiting; the connection still ends </param>
    /// <returns> A task that completes once the connection ended and its link is down </returns>
    /// <exception cref="BleException"> The backend could not take the link down, which may still be up. The connection ended for this app all the same. Calling it again tries again to take the link down, and closing the adapter does so one last time; not for a central that connected while the adapter closed </exception>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        Exception? takeDownFailure = await TakeDownAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        await _disconnected.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (takeDownFailure is { } failure)
            throw BleException.TakeDownFailed(failure, canTryAgain: !_takeDown.IsClosed);
    }

    /// <summary>
    /// Ends the connection as its adapter closes and waits for its notifications too, so the driver can be released. The
    /// link gets one last try when it stayed up. Only logs when the backend could not take it down
    /// </summary>
    internal async Task CloseAsync()
    {
        await TakeDownAsync().ConfigureAwait(false);
        await _takeDown.CloseAsync().ConfigureAwait(false);
        await _disconnected.Task.ConfigureAwait(false);
        await _notifications.CloseAndWaitAsync().ConfigureAwait(false);
    }

    /// <summary> Ends the connection and takes its link down; tries again when that failed before </summary>
    /// <returns> Why the link could not be taken down; null once it is down </returns>
    private Task<Exception?> TakeDownAsync() =>
        End(new DisconnectInfo(DisconnectReason.LocalRequest), takeLinkDown: true);

    /// <summary> Whether <see cref="Disconnected"/> completed and no notification is with the driver any more; handlers may still run </summary>
    internal bool IsOffDriver => _disconnected.Task.IsCompleted && _notifications.IsDrained;

    /// <summary> Completes after <see cref="Disconnected"/>, once the handlers returned and the states were disposed </summary>
    internal Task Released => _released.Task;

    /// <summary> The address as logs and spans may show it </summary>
    internal object Peer { get; }

    /// <summary> The peripheral took the connection in; it counts as open until it ends </summary>
    internal void CountOpen()
    {
        lock (_lock)
        {
            // A connection that already started ending is never counted, so its teardown has nothing to take back
            if (_ending is not null)
                return;
            _counted = true;
        }
        Telemetry.Connections.Add(1, Tags());
    }

    /// <summary> The peripheral role this central is connected to </summary>
    internal BlePeripheral Peripheral => _peripheral;

    /// <summary>
    /// Sends a notification to this central, if it turned notifications on. A value that still waits when the central turns
    /// them off is dropped without an error, also when they are on again right after
    /// </summary>
    internal ValueTask NotifyAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    ) => NotifyAsync(characteristic, value, SubscriptionOf(characteristic), cancellationToken);

    /// <summary> Sends a notification that belongs to a subscription of this central </summary>
    /// <param name="characteristic"> The characteristic </param>
    /// <param name="value"> The value </param>
    /// <param name="subscription"> From <see cref="SubscriptionOf"/>, when the app handed the value over </param>
    /// <param name="cancellationToken"> Cancels waiting to send </param>
    internal async ValueTask NotifyAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken subscription,
        CancellationToken cancellationToken
    )
    {
        if (!_notifications.TryEnter())
            throw DisconnectedError(innerException: null);
        try
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, MaxNotificationLength, nameof(value));
            cancellationToken.ThrowIfCancellationRequested();
            if (!subscription.CanBeCanceled)
            {
                if (IsEnding)
                    throw new OperationCanceledException("The connection of the central ended");
                return;
            }
            using CancellationTokenSource? linked = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, subscription)
                : null;
            // The source may be cancelled and disposed while it is linked, which the linked one would never learn
            subscription.ThrowIfCancellationRequested();
            CancellationToken token = linked?.Token ?? subscription;
            // The next notification waits until the backend accepted this one; waiting for the turn stays cancellable
            await _notifyTurn.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await _driver.NotifyAsync(_connection, characteristic, value, token).ConfigureAwait(false);
            }
            finally
            {
                _notifyTurn.Release();
            }
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            if (e.LacksTokenOf(cancellationToken))
                throw e.WithToken(cancellationToken);
            throw;
        }
        catch (Exception e) when (IsEnding)
        {
            // The connection ended meanwhile; the caller learns why, as from Disconnected
            throw DisconnectedError(e);
        }
        catch (OperationCanceledException) when (subscription.IsCancellationRequested)
        {
            // The central does not want the value any more, as if it had turned notifications off before
        }
        finally
        {
            // The caller must not go on inside the cancellation: one that blocks there would hold the others back
            if (subscription.IsCancellationRequested || IsEnding)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            _notifications.Exit();
        }
    }

    /// <summary> Gets the app's state of type <typeparamref name="T"/> for this connection, creating it on first use </summary>
    /// <remarks>
    /// The state is disposed once (<see cref="IAsyncDisposable"/> first, else <see cref="IDisposable"/>) after the connection
    /// ended and its running handlers returned, so a handler can use it until it returns, also after
    /// <see cref="Disconnected"/> completed. A factory that throws leaves no state
    /// </remarks>
    /// <param name="create"> Creates the state; runs at most once per type and connection </param>
    /// <typeparam name="T"> The type of the state; one per type </typeparam>
    /// <returns> The state </returns>
    /// <exception cref="ObjectDisposedException"> The connection ended and its states were disposed </exception>
    public T GetOrAddState<T>(Func<T> create)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(create);
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_statesSealed, this);
            if (_states.TryGetValue(typeof(T), out object? existing))
                return (T)existing;
            T state = create();
            _states.Add(typeof(T), state);
            return state;
        }
    }

    /// <summary>
    /// The central changed its CCCD. Once this returns, the notifications from before the central turned them off are
    /// cancelled. Turning them on is ignored once the connection ends, so a late callback cannot bring it back
    /// </summary>
    internal void SetSubscribed(GattCharacteristicDefinition characteristic, bool enabled)
    {
        if (enabled)
        {
            AddSubscription(characteristic);
            return;
        }
        // Before the backend goes on, e.g. answers the write, so it sends nothing of this subscription after that.
        // Disposing waits for the end of the connection, should it be cancelling the same subscription right now
        using CancellationTokenSource? turnedOff = TakeSubscription(characteristic);
        turnedOff?.Cancel();
    }

    private void AddSubscription(GattCharacteristicDefinition characteristic)
    {
        lock (_lock)
        {
            if (_ending is null && !_subscriptions.ContainsKey(characteristic))
                _subscriptions.Add(
                    characteristic,
                    CancellationTokenSource.CreateLinkedTokenSource(_notificationLifetime.Token)
                );
        }
    }

    // Also while the connection ends: its end cancels them on another thread, maybe only after the write is answered
    private CancellationTokenSource? TakeSubscription(GattCharacteristicDefinition characteristic)
    {
        lock (_lock)
            return _subscriptions.Remove(characteristic, out CancellationTokenSource? source) ? source : null;
    }

    /// <summary>
    /// The lifetime of the notifications the central has on; <see cref="CancellationToken.None"/> when they are off or the
    /// connection ends
    /// </summary>
    internal CancellationToken SubscriptionOf(GattCharacteristicDefinition characteristic)
    {
        // The token is read under the lock too: the source is disposed once it left the dictionary
        lock (_lock)
            return _ending is null && _subscriptions.TryGetValue(characteristic, out CancellationTokenSource? source)
                ? source.Token
                : CancellationToken.None;
    }

    /// <summary> Takes in a write without response, unless too many of this central still wait for their handler </summary>
    /// <returns> Whether to run its handler and call <see cref="ReleaseWriteCommand"/> afterwards; otherwise it is dropped </returns>
    internal bool TryAdmitWriteCommand()
    {
        bool isFirstDrop;
        lock (_lock)
        {
            if (_writeCommands < MaxWriteCommands)
            {
                _writeCommands++;
                return true;
            }
            isFirstDrop = !_droppedWriteCommand;
            _droppedWriteCommand = true;
        }
        Telemetry.Dropped.Add(
            1,
            new TagList
            {
                { Telemetry.BackendTag, _peripheral.Adapter.Backend },
                { Telemetry.QueueTag, "write_commands" },
            }
        );
        // Once per connection: a central that is too fast usually stays too fast
        if (isFirstDrop)
            _logger.LogWriteCommandsDropped(Peer, MaxWriteCommands);
        return false;
    }

    /// <summary> The handler of an admitted write without response returned </summary>
    internal void ReleaseWriteCommand()
    {
        lock (_lock)
            _writeCommands--;
    }

    /// <summary> Runs a hosted handler for this central. An unexpected failure answers with <see cref="GattProtocolStatus.UnlikelyError"/> </summary>
    /// <remarks> Handlers of one central run one at a time; their token is cancelled when the connection ends </remarks>
    internal async Task<T> RunHandlerAsync<T>(
        string operation,
        BleUuid uuid,
        Func<CancellationToken, ValueTask<T>> handler
    )
    {
        if (!_handlers.TryEnter())
            throw Ended();
        try
        {
            CancellationToken lifetime = _lifetime.Token;
            try
            {
                await _handlerTurn.WaitAsync(lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                throw Ended();
            }
            try
            {
                return await RunWithTurnAsync(operation, uuid, handler, lifetime).ConfigureAwait(false);
            }
            finally
            {
                _handlerTurn.Release();
            }
        }
        finally
        {
            _handlers.Exit();
        }
    }

    private async Task<T> RunWithTurnAsync<T>(
        string operation,
        BleUuid uuid,
        Func<CancellationToken, ValueTask<T>> handler,
        CancellationToken lifetime
    )
    {
        // One span per handler run, after its turn; the handler's own spans nest inside
        using Activity? activity = Telemetry.Source.StartActivity("Handle {Operation} {Uuid}", ActivityKind.Server);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Telemetry.OperationTag, operation);
            activity.SetTag(Telemetry.UuidTag, Telemetry.Text(uuid));
            activity.SetTag(Telemetry.AddressTag, Telemetry.Text(Peer));
        }
        try
        {
            // Off the driver's thread: a handler may block before its first await
            T result = await Task.Run(() => InvokeAsync(handler, lifetime), lifetime).ConfigureAwait(false);
            Telemetry.Finish(activity, Telemetry.Success);
            return result;
        }
        catch (GattException e) when (e.AttStatus is not null)
        {
            Telemetry.Finish(activity, Telemetry.AttError, e, _diagnostics);
            throw;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // The connection ends; there is nobody to answer
            Telemetry.Finish(activity, Telemetry.Cancelled);
            throw Ended();
        }
        catch (Exception e)
        {
            _logger.LogHandlerFailed(Peer, _diagnostics.Exception(e));
            Telemetry.Finish(activity, Telemetry.Error, e, _diagnostics);
            throw new GattException(GattProtocolStatus.UnlikelyError, "The handler failed", e);
        }
    }

    private async Task<T> InvokeAsync<T>(Func<CancellationToken, ValueTask<T>> handler, CancellationToken lifetime)
    {
        using HandlerScope scope = HandlerScope.Enter(_peripheral);
        return await handler(lifetime).ConfigureAwait(false);
    }

    /// <summary> Ends the connection exactly once; the first reason wins. Afterwards only a link that stayed up is left to end </summary>
    /// <param name="info"> Why it ended </param>
    /// <param name="takeLinkDown"> Whether the driver still has to take the link down; not when it reported the end </param>
    /// <returns> Why the link could not be taken down; null once it is down </returns>
    internal Task<Exception?> End(DisconnectInfo info, bool takeLinkDown)
    {
        bool isFirst;
        Task<Exception?> attempt;
        lock (_lock)
        {
            isFirst = _ending is null;
            _ending ??= info;
            // Together with the end: whoever sees that the connection ended must not take a link down that is down already
            if (!takeLinkDown)
                _takeDown.MarkReportedDown();
            // Also together: whoever disconnects from now on shares this attempt. It waits until the connection ended for the app.
            // Until the first who asked got its answer, nobody starts another
            bool sharesFirst = takeLinkDown && !_disconnected.Task.IsCompleted && !_takeDown.IsReportedDown;
            attempt = sharesFirst && _firstAttempt is { } first ? first : _takeDown.RunAsync();
            _firstAttempt ??= attempt;
        }
        // Only the link is left: one that stayed up is asked to end again, or it went down by itself
        if (!isFirst)
            return attempt;
        // No handler or notification starts from now on. The handlers' token is cancelled before the notifications are, so a
        // handler that waits for one the core cancels sees its own cancellation. A backend may still fail the notification
        // before that, when it notices the lost link first. Only the callbacks run later, on another thread
        Task handlersReturned = Task.WhenAll(_handlers.CloseAndWaitAsync(), CancelAsync(_lifetime));
        _notifications.Close();
        _ = CancelAsync(_notificationLifetime);
        // Warns once when handlers still run 5 s after the connection started ending
        ITimer slowHandlers = _timeProvider.CreateTimer(
            _ => WarnSlowHandlers(handlersReturned),
            state: null,
            SlowHandlerWarning,
            Timeout.InfiniteTimeSpan
        );
        _endedForApp.SetResult();
        // Off the caller's thread: the driver reports a disconnect from its own loop
        _ = Task.Run(() => TeardownAsync(info, attempt, handlersReturned, slowHandlers));
        return attempt;
    }

    private async Task TeardownAsync(DisconnectInfo info, Task attempt, Task handlersReturned, ITimer slowHandlers)
    {
        // Every step runs, also when the app's logger throws: disposal and the app wait for the end of this connection
        var steps = new DisposalSteps();
        // The app's code never delays the end of the link: a handler that ignores its cancellation or blocks in reaction to
        // it delays only the release of this connection's state. The connection ends for the app also when the link stays up
        await steps.RunAsync(() => attempt).ConfigureAwait(false);
        bool counted;
        lock (_lock)
            counted = _counted;
        if (counted)
            Telemetry.Connections.Add(-1, Tags());
        steps.Run(() => _logger.LogCentralDisconnected(Peer, info.Reason));
        // Before the handlers returned: a handler that awaits the end of its own central must not wait for itself
        _disconnected.TrySetResult(info);

        await steps.RunAsync(() => handlersReturned).ConfigureAwait(false);
        await steps.RunAsync(() => slowHandlers.DisposeAsync().AsTask()).ConfigureAwait(false);
        await steps.RunAsync(_notifications.CloseAndWaitAsync).ConfigureAwait(false);
        await steps.RunAsync(DisposeStatesAsync).ConfigureAwait(false);
        _lifetime.Dispose();
        _notificationLifetime.Dispose();
        _handlerTurn.Dispose();
        _notifyTurn.Dispose();
        _released.TrySetResult();
        RemoveOnceReleased();
        steps.ThrowIfAnyFailed();
    }

    /// <summary> The peripheral keeps the central until its handlers returned and its link is down, whichever is last </summary>
    private void RemoveOnceReleased()
    {
        if (_released.Task.IsCompleted && _takeDown.IsDone)
            _peripheral.Remove(_connection);
    }

    private async Task CancelAsync(CancellationTokenSource lifetime)
    {
        try
        {
            // Runs the cancellation callbacks, also those of the app, on another thread; End may run on the driver's
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // A failing callback must not keep the state from being released
            _logger.LogConnectionCleanupFailed(Peer, _diagnostics.Exception(e));
        }
    }

    private async Task TakeLinkDownAsync(LinkTakeDown takeDown)
    {
        await _endedForApp.Task.ConfigureAwait(false);
        if (takeDown.IsReportedDown)
            return;
        try
        {
            await _driver.DisconnectAsync(_connection, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The connection is over either way; DisconnectAsync reports the failure
            takeDown.Fail(e);
            _logger.LogConnectionCleanupFailed(Peer, _diagnostics.Exception(e));
        }
    }

    /// <summary> The connection ends: the request gets no answer, as the link is going down </summary>
    private OperationCanceledException Ended() => new("The connection of the central ended", _lifetime.Token);

    private bool IsEnding
    {
        get
        {
            lock (_lock)
                return _ending is not null;
        }
    }

    private BleDisconnectedException DisconnectedError(Exception? innerException)
    {
        DisconnectInfo info;
        lock (_lock)
            info = _ending ?? throw new InvalidOperationException("The connection did not end");
        return new BleDisconnectedException(info, innerException);
    }

    /// <summary> Seals the states, then disposes each once; a failing disposal is logged and the others still run </summary>
    private async Task DisposeStatesAsync()
    {
        object[] states;
        lock (_stateLock)
        {
            _statesSealed = true;
            states = [.. _states.Values];
            _states.Clear();
        }
        foreach (object state in states)
        {
            try
            {
                // A state may close the adapter too, e.g. a session that shuts the app down. One scope each: what a state
                // leaves behind waits for the next ones
                using HandlerScope scope = HandlerScope.Enter(_peripheral);
                if (state is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else
                    (state as IDisposable)?.Dispose();
            }
            catch (Exception e)
            {
                _logger.LogStateDisposeFailed(Peer, _diagnostics.Exception(e));
            }
        }
    }

    /// <summary> How many writes without response of one central may wait for their handler, including the one that runs </summary>
    private const int MaxWriteCommands = 1_000;

    /// <summary> How long handlers may keep running after the connection started ending before a warning </summary>
    private static readonly TimeSpan SlowHandlerWarning = TimeSpan.FromSeconds(5);

    private void WarnSlowHandlers(Task handlersReturned)
    {
        if (!handlersReturned.IsCompleted)
            _logger.LogSlowHandlers(Peer, SlowHandlerWarning);
    }

    private TagList Tags() =>
        new() { { Telemetry.BackendTag, _peripheral.Adapter.Backend }, { Telemetry.RoleTag, "peripheral" } };
}
