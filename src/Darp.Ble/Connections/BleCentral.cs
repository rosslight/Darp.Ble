using System.Diagnostics;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gap;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary> The central role of an adapter: connects to peripherals </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The role ends with its adapter, whose disposal disposes it"
)]
public sealed class BleCentral
{
    private readonly ICentralDriver _driver;
    private readonly BleObserver _observer;
    private readonly TimeProvider _timeProvider;
    private readonly QueueOptions _notificationQueue;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();

    // From the link coming up until it is down and the driver released, also those that ConnectAsync never handed out. So
    // disposal waits for every one, and tries again to end the links that stayed up
    private readonly List<ConnectedPeripheral> _connections = [];

    // Disposal cancels the connection attempts it admitted and waits for them. The source has no timer, and the disposal of
    // a lost adapter may still cancel it, so it is not disposed
    private readonly OperationTracker _attempts = new();
    private readonly CancellationTokenSource _closing = new();

    internal BleCentral(
        BleAdapter adapter,
        ICentralDriver driver,
        BleObserver observer,
        TimeProvider timeProvider,
        BleCoreOptions options,
        ILogger logger
    )
    {
        _notificationQueue = options.NotificationQueue;
        _diagnostics = options.Diagnostics;
        Adapter = adapter;
        _driver = driver;
        _observer = observer;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary> The adapter this central belongs to </summary>
    public BleAdapter Adapter { get; }

    /// <summary> The open connections, as a snapshot </summary>
    /// <remarks>
    /// Open means not known to be down: a connection leaves the list once its <see cref="ConnectedPeripheral.Disconnected"/>
    /// completed. So one whose link could not be taken down stays in it, although its calls all fail
    /// </remarks>
    public IReadOnlyList<ConnectedPeripheral> Connections
    {
        get
        {
            lock (_lock)
                return
                [
                    .. _connections.Where(connection =>
                        connection.Lifetime.IsOpened && !connection.Disconnected.IsCompleted
                    ),
                ];
        }
    }

    /// <summary> Connects to a peripheral </summary>
    /// <remarks>
    /// It has no time limit of its own: HciHost and WinRT keep trying until <paramref name="cancellationToken"/> is cancelled,
    /// so pass one that times out. The Mock fails at once for an address nobody advertises connectable.
    /// The adapter's scans pause while the link comes up and continue afterwards
    /// </remarks>
    /// <param name="address"> The address of the peripheral; without its type (<see cref="BleAddressType.NotAvailable"/>, e.g. parsed from text) the backend uses the type the device was heard with, so scan for it first </param>
    /// <param name="parameters"> How the connection runs; the defaults when null </param>
    /// <param name="cancellationToken"> Cancels connecting; the only limit on how long it takes </param>
    /// <returns> The connection once the link is up. The caller owns it; disposing the adapter ends it too </returns>
    /// <exception cref="BleConnectException">
    /// The peripheral could not be connected; <see cref="BleConnectException.Kind"/> says why. A link that goes down
    /// before the connection is set up, or a peripheral that answers its setup wrongly, is
    /// <see cref="BleConnectErrorKind.Unreachable"/>, with the cause as its inner exception
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled. When the backend could not take the attempt back, its inner
    /// exception is the <see cref="BleException"/> that says why; the adapter may then still connect to the peripheral.
    /// HciHost takes such a link down once it comes up, unless the controller stopped taking commands
    /// </exception>
    /// <exception cref="ObjectDisposedException"> The adapter is disposed, or was disposed while connecting. One that was lost before throws a <see cref="BleConnectException"/> with <see cref="BleConnectErrorKind.Unreachable"/> </exception>
    public async Task<ConnectedPeripheral> ConnectAsync(
        BleAddress address,
        BleConnectionParameters? parameters = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(address);
        parameters ??= new BleConnectionParameters();
        parameters.Validate(nameof(parameters));
        if (!_attempts.TryEnter())
            throw Lost() ?? (Exception)new ObjectDisposedException(typeof(BleCentral).FullName);
        try
        {
            return await ConnectTracedAsync(address, parameters, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Closing cancels the attempts one after another, and the caller's code goes on wherever this method ends. It
            // must not go on inside the cancellation: a caller that blocks there would keep the other attempts from ending
            if (_closing.IsCancellationRequested)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            _attempts.Exit();
        }
    }

    /// <summary> What connecting fails with once the adapter is lost; null when it is not </summary>
    private BleConnectException? Lost() =>
        Adapter.Loss is { } loss
            ? new BleConnectException(
                BleConnectErrorKind.Unreachable,
                $"The adapter is lost: {loss.Message}",
                innerException: loss
            )
            : null;

    private async Task<ConnectedPeripheral> ConnectTracedAsync(
        BleAddress address,
        BleConnectionParameters parameters,
        CancellationToken cancellationToken
    )
    {
        // Ends when ConnectAsync returns; the MTU exchange is a request inside it
        using Activity? activity = Telemetry.Source.StartActivity("Connect", ActivityKind.Client);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Telemetry.BackendTag, Adapter.Backend);
            activity.SetTag(Telemetry.AddressTag, Telemetry.Text(_diagnostics.Peer(address)));
        }
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            ConnectedPeripheral connection;
            try
            {
                connection = await ConnectCoreAsync(address, parameters, attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                // The disposal of a lost adapter cancels too, but the loss came first
                throw Lost() ?? (Exception)new ObjectDisposedException("The adapter was disposed while connecting", e);
            }
            catch (OperationCanceledException e) when (e.LacksTokenOf(cancellationToken))
            {
                throw e.WithToken(cancellationToken);
            }
            Telemetry.Finish(activity, Telemetry.Success);
            return connection;
        }
        catch (Exception e)
        {
            Telemetry.Finish(activity, Telemetry.OutcomeOf(e), e, _diagnostics);
            throw;
        }
    }

    private async Task<ConnectedPeripheral> ConnectCoreAsync(
        BleAddress address,
        BleConnectionParameters parameters,
        CancellationToken cancellationToken
    )
    {
        object peer = _diagnostics.Peer(address);
        _logger.LogConnecting(peer);
        var events = new ConnectionEvents();
        IConnectionDriver driver;
        // The adapter's scans pause until the link is up
        try
        {
            await _observer.PauseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BleException e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BleConnectErrorKind kind = e switch
            {
                { NativeCode: not null } => BleConnectErrorKind.Rejected,
                { IsTransient: true } => BleConnectErrorKind.TimedOut,
                _ => BleConnectErrorKind.Unreachable,
            };
            var failed = new BleConnectException(
                kind,
                $"The adapter's scans could not be paused: {e.Message}",
                e.NativeCode,
                e
            );
            _logger.LogConnectFailed(peer, failed.Kind, _diagnostics.Exception(failed));
            throw failed;
        }
        try
        {
            driver = await _driver.ConnectAsync(address, parameters, events, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await _observer.ResumeAsync().ConfigureAwait(false);
            if (e is BleConnectException failed)
                _logger.LogConnectFailed(peer, failed.Kind, _diagnostics.Exception(failed));
            else if (e is OperationCanceledException { InnerException: BleException cleanup })
                _logger.LogConnectionCleanupFailed(peer, _diagnostics.Exception(cleanup));
            throw;
        }
        // Until the caller gets it, this method owns the connection
        var connection = new ConnectedPeripheral(
            this,
            address,
            driver,
            _timeProvider,
            _notificationQueue,
            Adapter.Backend,
            _diagnostics,
            _logger
        );
        lock (_lock)
            _connections.Add(connection);
        events.Attach(connection);
        try
        {
            await _observer.ResumeAsync().ConfigureAwait(false);
            await connection.ExchangeMtuAsync(cancellationToken).ConfigureAwait(false);
            // A link that comes up after the caller gave up, or while the adapter closes, is never handed out
            cancellationToken.ThrowIfCancellationRequested();
            if (connection.Lifetime.Open() is { } ending)
                throw new BleDisconnectedException(ending);
        }
        catch (Exception e)
        {
            // A link that stays up is left for the disposal of the adapter
            Exception? takeDownFailure = await connection
                .Lifetime.EndAsync(new DisconnectInfo(DisconnectReason.LocalRequest))
                .ConfigureAwait(false);
            // A link that ends this early failed to come up, e.g. a peer that never answered on it, or answered wrongly
            if (e is BleException failure)
            {
                var failed = new BleConnectException(
                    BleConnectErrorKind.Unreachable,
                    $"The connection could not be set up: {failure.Message}",
                    failure.NativeCode,
                    failure
                );
                _logger.LogConnectFailed(peer, failed.Kind, _diagnostics.Exception(failed));
                throw failed;
            }
            if (e is OperationCanceledException && takeDownFailure is not null)
            {
                throw new OperationCanceledException(
                    "Connecting was cancelled, but the link may still be up",
                    BleException.TakeDownFailed(takeDownFailure, canTryAgain: false),
                    cancellationToken
                );
            }
            throw;
        }
        _logger.LogConnected(peer);
        return connection;
    }

    internal void Remove(ConnectedPeripheral connection)
    {
        lock (_lock)
            _connections.Remove(connection);
    }

    internal void CloseAdmission()
    {
        _attempts.Close();
        // Those of a lost adapter fail by themselves, with the reason
        if (Adapter.Loss is null)
            CancelAttempts();
    }

    /// <summary> Cancels the connection attempts in flight; harmless once none is left </summary>
    internal void CancelAttempts() => _closing.Cancel();

    /// <summary> Cancels connection attempts in flight and ends every connection, then waits until the attempts returned and the backend released the connections. Links that stayed up when their connection ended get one last try </summary>
    internal async Task DisposeAsync()
    {
        CloseAdmission();
        // At once: the link to a peripheral that is out of range ends only after its supervision timeout, and an attempt
        // may take as long
        await Task.WhenAll(CloseConnections().Append(_attempts.CloseAndWaitAsync())).ConfigureAwait(false);
        // Links that came up while their attempt was cancelled, if they stayed up then
        await Task.WhenAll(CloseConnections()).ConfigureAwait(false);
    }

    private Task[] CloseConnections()
    {
        ConnectedPeripheral[] connections;
        lock (_lock)
            connections = [.. _connections];
        return [.. connections.Select(connection => connection.Lifetime.CloseAsync())];
    }
}
