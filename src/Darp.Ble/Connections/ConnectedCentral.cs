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
    private readonly ICentralConnectionDriver _connection;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly DiagnosticsSettings _diagnostics;

    // Owns the end of the link, and the lock that guards the subscriptions and the write commands
    private readonly LinkLifetime _link;

    // Completes once the handlers returned and the states were disposed; adapter disposal waits for it
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
        ICentralConnectionDriver connection,
        TimeProvider timeProvider,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        _peripheral = peripheral;
        _connection = connection;
        _timeProvider = timeProvider;
        _logger = logger;
        Address = connection.Address;
        Peer = diagnostics.Peer(connection.Address);
        _diagnostics = diagnostics;
        _link = new Link(this, connection, peripheral.Adapter.Backend, diagnostics, logger);
    }

    /// <summary> The address of the central </summary>
    public BleAddress Address { get; }

    /// <summary> The longest value a notification to this central can carry, from the MTU it agreed on; it may grow later </summary>
    /// <remarks>
    /// 20 bytes until the central asks for a larger MTU, which many do right after connecting. At most 512 bytes, the
    /// longest value of an attribute. Longer notifications are rejected on every backend
    /// </remarks>
    public int MaxNotificationLength => AttPayload.MaxLength(_connection.Mtu);

    /// <summary> Completes once, when the connection ended and its link is down, with why it ended. While the backend cannot take the link down, which <see cref="DisconnectAsync"/> reports, it waits: until the link goes down after all, or is given up as the adapter closes </summary>
    /// <remarks>
    /// After a failed disconnect it may never complete while the adapter is open, so limit the wait.
    /// Handlers that still run then were cancelled and may still be returning; the states are disposed after they returned.
    /// So a handler of this central can await it
    /// </remarks>
    public Task<DisconnectInfo> Disconnected => _link.Disconnected;

    /// <summary> Ends the connection. Calling it meanwhile waits for the same end; once the link is down, it does nothing </summary>
    /// <remarks> Does not wait for the handlers, so a handler of this central can await it </remarks>
    /// <param name="cancellationToken"> Stops waiting; the connection still ends </param>
    /// <returns> A task that completes once the connection ended and its link is down </returns>
    /// <exception cref="BleException"> The backend could not take the link down, which may still be up. The connection ended for this app all the same. Calling it again tries again to take the link down, and closing the adapter does so one last time </exception>
    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        _link.DisconnectAsync(cancellationToken);

    /// <summary>
    /// Ends the connection as its adapter closes and waits for its notifications too, so the driver can be released. The
    /// link gets one last try when it stayed up. Only logs when the backend could not take it down
    /// </summary>
    internal async Task CloseAsync()
    {
        try
        {
            await _link.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            await _notifications.CloseAndWaitAsync().ConfigureAwait(false);
        }
    }

    /// <summary> The end of the link </summary>
    internal LinkLifetime Lifetime => _link;

    /// <summary> Whether the link is over and no notification is with the driver any more; handlers may still run </summary>
    internal bool IsOffDriver => _link.IsOver && _notifications.IsDrained;

    /// <summary> Completes once the connection ended, the handlers returned and the states were disposed </summary>
    internal Task Released => _released.Task;

    /// <summary> The address as logs and spans may show it </summary>
    internal object Peer { get; }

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
                await _connection.NotifyAsync(characteristic, value, token).ConfigureAwait(false);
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
        lock (_link.Lock)
        {
            if (_link.Ending is null && !_subscriptions.ContainsKey(characteristic))
                _subscriptions.Add(
                    characteristic,
                    CancellationTokenSource.CreateLinkedTokenSource(_notificationLifetime.Token)
                );
        }
    }

    // Also while the connection ends: its end cancels them on another thread, maybe only after the write is answered
    private CancellationTokenSource? TakeSubscription(GattCharacteristicDefinition characteristic)
    {
        lock (_link.Lock)
            return _subscriptions.Remove(characteristic, out CancellationTokenSource? source) ? source : null;
    }

    /// <summary>
    /// The lifetime of the notifications the central has on; <see cref="CancellationToken.None"/> when they are off or the
    /// connection ends
    /// </summary>
    internal CancellationToken SubscriptionOf(GattCharacteristicDefinition characteristic)
    {
        // The token is read under the lock too: the source is disposed once it left the dictionary
        lock (_link.Lock)
            return
                _link.Ending is null && _subscriptions.TryGetValue(characteristic, out CancellationTokenSource? source)
                ? source.Token
                : CancellationToken.None;
    }

    /// <summary> Takes in a write without response, unless too many of this central still wait for their handler </summary>
    /// <returns> Whether to run its handler and call <see cref="ReleaseWriteCommand"/> afterwards; otherwise it is dropped </returns>
    internal bool TryAdmitWriteCommand()
    {
        bool isFirstDrop;
        lock (_link.Lock)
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
        lock (_link.Lock)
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

    /// <summary>
    /// What ends with the link: handlers, notifications and the app's states. There is nothing to release with it: a handler
    /// that ignores its cancellation delays only the release of its state
    /// </summary>
    private sealed class Link(
        ConnectedCentral central,
        ICentralConnectionDriver driver,
        string backend,
        DiagnosticsSettings diagnostics,
        ILogger logger
    ) : LinkLifetime(driver, backend, "peripheral", central.Peer, diagnostics, logger)
    {
        private readonly ConnectedCentral _central = central;

        protected override void Stop(DisconnectInfo info) => _central.Stop();

        // Also when the driver did not report the end, as the app asked for it
        protected override void OnDisconnected() => _central._peripheral.Adapter.OnCentralLeft();

        protected override void LogDisconnected(DisconnectInfo info) =>
            _central._logger.LogCentralDisconnected(_central.Peer, info.Reason);

        protected override void Forget() => _ = _central.ForgetAsync();
    }

    /// <summary> The peripheral keeps the central until its handlers returned too </summary>
    private async Task ForgetAsync()
    {
        await Released.ConfigureAwait(false);
        _peripheral.Remove(_connection);
    }

    private void Stop()
    {
        // No handler or notification starts from now on. The handlers' token is cancelled before the notifications are, so a
        // handler that waits for one the core cancels sees its own cancellation. A backend may still fail the notification
        // before that, when it notices the lost link first. Only the callbacks run later, on another thread
        Task handlersReturned = Task.WhenAll(_handlers.CloseAndWaitAsync(), CancelAsync(_lifetime));
        _notifications.Close();
        Task notificationsEnded = Task.WhenAll(CancelAsync(_notificationLifetime), _notifications.CloseAndWaitAsync());
        // Warns once when handlers still run 5 s after the connection started ending
        ITimer slowHandlers = _timeProvider.CreateTimer(
            _ => WarnSlowHandlers(handlersReturned),
            state: null,
            SlowHandlerWarning,
            Timeout.InfiniteTimeSpan
        );
        // Off the caller's thread: the driver reports a disconnect from its own loop
        _ = Task.Run(() => ReleaseAsync(handlersReturned, notificationsEnded, slowHandlers));
    }

    /// <summary> Waits for the app's code, which never delays the end of the link </summary>
    private async Task ReleaseAsync(Task handlersReturned, Task notificationsEnded, ITimer slowHandlers)
    {
        // Every step runs: disposal waits for the end of this connection
        var steps = new DisposalSteps();
        await steps.RunAsync(() => handlersReturned).ConfigureAwait(false);
        await steps.RunAsync(() => slowHandlers.DisposeAsync().AsTask()).ConfigureAwait(false);
        await steps.RunAsync(() => notificationsEnded).ConfigureAwait(false);
        await steps.RunAsync(DisposeStatesAsync).ConfigureAwait(false);
        _lifetime.Dispose();
        _notificationLifetime.Dispose();
        _handlerTurn.Dispose();
        _notifyTurn.Dispose();
        _released.TrySetResult();
        steps.ThrowIfAnyFailed();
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

    /// <summary> The connection ends: the request gets no answer, as the link is going down </summary>
    private OperationCanceledException Ended() => new("The connection of the central ended", _lifetime.Token);

    private bool IsEnding => _link.Ending is not null;

    private BleDisconnectedException DisconnectedError(Exception? innerException)
    {
        DisconnectInfo info = _link.Ending ?? throw new InvalidOperationException("The connection did not end");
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
}
