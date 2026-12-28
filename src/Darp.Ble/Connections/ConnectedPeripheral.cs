using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gatt;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary> A connection to a peripheral, from the central side. It ends once; afterwards it cannot be used again </summary>
public sealed class ConnectedPeripheral : IAsyncDisposable
{
    /// <summary> The largest ATT MTU the core uses: the longest attribute value (512) plus the header of a prepared write (5) </summary>
    private const int ClientMtu = 517;

    private readonly BleCentral _central;
    private readonly IConnectionDriver _driver;
    private readonly ILogger _logger;

    // Completes when the connection ended for the app: at once when the driver reports the link lost, else once the driver
    // took the link down or failed to
    private readonly TaskCompletionSource<DisconnectInfo> _disconnected = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Takes the link down by disposing the driver; disposal of the connection and its adapter waits for it
    private readonly LinkTakeDown _takeDown;

    // Completes once the requests failed and the streams ended; the link goes down only then
    private readonly TaskCompletionSource<DisconnectInfo> _endedForApp = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    private readonly RequestQueue _requests;

    // The address as logs may show it
    private readonly object _peer;
    private readonly DiagnosticsSettings _diagnostics;

    // Set by the MTU exchange before the connection is handed out; grows when the backend reports a larger MTU
    private int _maxWritePayloadLength;

    // Guards the fields below: the driver's thread delivers notifications and ends the connection while the app uses it
    private readonly Lock _lock = new();
    private readonly Dictionary<IRemoteCharacteristicDriver, NotificationChannel> _notifications = [];
    private readonly Dictionary<(IRemoteCharacteristicDriver, Type), object> _helpers = [];

    // Why the connection ends, once it started ending; the first reason wins
    private DisconnectInfo? _ending;

    // The first attempt to take the link down
    private Task<Exception?>? _firstAttempt;

    // Whether this connection counts in darp.ble.connection.count; set when it is handed out
    private bool _counted;

    // Whether the end was logged and counted: taking the link down again must not repeat it
    private bool _isEndReported;

    internal ConnectedPeripheral(
        BleCentral central,
        BleAddress address,
        IConnectionDriver driver,
        TimeProvider timeProvider,
        QueueOptions notificationQueue,
        string backend,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        Backend = backend;
        _peer = diagnostics.Peer(address);
        _diagnostics = diagnostics;
        NotificationQueue = notificationQueue;
        TimeProvider = timeProvider;
        _central = central;
        _driver = driver;
        _logger = logger;
        _takeDown = new LinkTakeDown(
            TeardownAsync,
            onDone: () => _central.Remove(this),
            () => central.Adapter.IsClosing
        );
        // An ATT timeout leaves the link up; the driver's disposal takes it down
        _requests = new RequestQueue(
            address,
            backend,
            diagnostics,
            timeProvider,
            info => _ = End(info, takeLinkDown: true),
            logger
        );
        Address = address;
    }

    /// <summary> The address of the peripheral </summary>
    public BleAddress Address { get; }

    /// <summary> Discovers the primary services of the peripheral </summary>
    /// <param name="cancellationToken"> Cancels discovery </param>
    /// <returns> The services, in the peripheral's order </returns>
    /// <exception cref="GattException"> The peripheral answered with an ATT error </exception>
    /// <exception cref="BleDisconnectedException"> The connection ended </exception>
    /// <exception cref="BleException"> The platform refused the operation, e.g. it does not let this app use the device, or the peripheral's answer was malformed; the connection stays open </exception>
    public async Task<IReadOnlyList<RemoteGattService>> DiscoverServicesAsync(
        CancellationToken cancellationToken = default
    )
    {
        IReadOnlyList<IRemoteServiceDriver> services = await RunAsync(
                GattOperation.DiscoverServices,
                _driver.DiscoverServicesAsync,
                cancellationToken
            )
            .ConfigureAwait(false);
        return [.. services.Select(service => new RemoteGattService(this, service))];
    }

    /// <summary> Discovers a primary service of the peripheral </summary>
    /// <param name="uuid"> The UUID of the service </param>
    /// <param name="cancellationToken"> Cancels discovery </param>
    /// <returns> The first service with the UUID </returns>
    /// <exception cref="GattException"> The peripheral has no such service (<see cref="GattErrorKind.NotFound"/>) or answered with an ATT error </exception>
    /// <exception cref="BleDisconnectedException"> The connection ended </exception>
    /// <exception cref="BleException"> The platform refused the operation, e.g. it does not let this app use the device, or the peripheral's answer was malformed; the connection stays open </exception>
    public async Task<RemoteGattService> DiscoverServiceAsync(
        BleUuid uuid,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(uuid);
        IReadOnlyList<RemoteGattService> services = await DiscoverServicesAsync(cancellationToken)
            .ConfigureAwait(false);
        return services.FirstOrDefault(service => service.Uuid == uuid)
            ?? throw new GattException(GattErrorKind.NotFound, $"The peripheral has no service {uuid}");
    }

    /// <summary> The longest value a write can carry, from the MTU agreed when connecting; it may grow later, e.g. when the peripheral asks for a larger one </summary>
    /// <remarks>
    /// At most 512 bytes, the longest value of an attribute. Longer writes are rejected on every backend; a notification
    /// carries no more than this either
    /// </remarks>
    public int MaxWritePayloadLength => _maxWritePayloadLength;

    /// <summary> Completes once, when the connection ended and its link is down, with why it ended; also when the backend could not take the link down, which <see cref="DisconnectAsync"/> reports </summary>
    /// <remarks> On a lost link it completes before the requests fail and the streams end; otherwise after them, once the link was taken down </remarks>
    public Task<DisconnectInfo> Disconnected => _disconnected.Task;

    /// <summary> Ends the connection. Calling it meanwhile waits for the same end; once the link is down, it does nothing </summary>
    /// <param name="cancellationToken"> Stops waiting; the connection still ends </param>
    /// <returns> A task that completes once the connection ended and its backend released it </returns>
    /// <exception cref="BleException"> The backend could not take the link down, which may still be up. The connection ended for this app all the same. Calling it again tries again to take the link down, and closing the adapter does so one last time </exception>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (await TakeDownAsync().WaitAsync(cancellationToken).ConfigureAwait(false) is { } failure)
            throw BleException.TakeDownFailed(failure, canTryAgain: !_takeDown.IsClosed);
    }

    /// <summary> Ends the connection like <see cref="DisconnectAsync"/>, but only logs when the backend could not take the link down. After a <see cref="DisconnectAsync"/> that failed, it tries again too </summary>
    /// <returns> A task that completes once the connection ended and its backend released it </returns>
    public ValueTask DisposeAsync() => new(TakeDownAsync());

    /// <summary> Ends the connection and takes its link down; tries again when that failed before </summary>
    /// <returns> Why the link could not be taken down; null once it is down </returns>
    internal Task<Exception?> TakeDownAsync() =>
        End(new DisconnectInfo(DisconnectReason.LocalRequest), takeLinkDown: true);

    /// <summary> Ends the connection as its adapter closes. The link gets one last try when it stayed up </summary>
    internal async Task CloseAsync()
    {
        await TakeDownAsync().ConfigureAwait(false);
        await GiveUpAsync().ConfigureAwait(false);
    }

    /// <summary> Leaves a link that stayed up as it is: its driver is not called any more, also when the link goes down later </summary>
    internal Task GiveUpAsync() => _takeDown.CloseAsync();

    /// <summary> Whether the link is down and the driver was released </summary>
    internal bool IsReleased => _takeDown.IsDone;

    /// <summary> Rejects a value one write cannot carry; long writes would need prepared writes, which are left out </summary>
    internal void EnsureFitsOneWrite(ReadOnlyMemory<byte> value) =>
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, MaxWritePayloadLength, nameof(value));

    /// <summary> Runs a request of this connection once the earlier ones ended </summary>
    internal Task<T> RunAsync<T>(
        GattOperation operation,
        Func<GattRequest, Task<T>> send,
        CancellationToken cancellationToken
    ) => _requests.RunAsync(operation, send, cancellationToken);

    /// <summary> Runs a write without response in this connection's send order </summary>
    internal ValueTask RunCommandAsync(
        GattOperation operation,
        IRemoteCharacteristicDriver characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    ) => _requests.RunCommandAsync(operation, characteristic, value, cancellationToken);

    /// <summary> Runs a request without a result of this connection once the earlier ones ended </summary>
    internal Task RunAsync(
        GattOperation operation,
        Func<GattRequest, Task> send,
        CancellationToken cancellationToken
    ) =>
        _requests.RunAsync(
            operation,
            async request =>
            {
                await send(request).ConfigureAwait(false);
                return true;
            },
            cancellationToken
        );

    /// <summary> The queue of a stream that does not bring its own </summary>
    internal QueueOptions NotificationQueue { get; }

    /// <summary> The backend, for spans and metrics </summary>
    internal string Backend { get; }

    /// <summary> State a library helper shares across wrappers of the same characteristic, e.g. an echo query session </summary>
    internal T GetOrAddHelper<T>(IRemoteCharacteristicDriver characteristic, Func<T> create)
        where T : class
    {
        lock (_lock)
        {
            if (!_helpers.TryGetValue((characteristic, typeof(T)), out object? helper))
            {
                helper = create();
                _helpers.Add((characteristic, typeof(T)), helper);
            }
            return (T)helper;
        }
    }

    /// <summary> The manager's clock, for timeouts of helpers built on this connection </summary>
    internal TimeProvider TimeProvider { get; }

    /// <summary> The notifications of a characteristic; the same channel for the same driver object </summary>
    internal NotificationChannel GetNotifications(IRemoteCharacteristicDriver characteristic)
    {
        NotificationChannel? channel;
        DisconnectInfo? ending;
        lock (_lock)
        {
            ending = _ending;
            if (!_notifications.TryGetValue(characteristic, out channel))
            {
                channel = new NotificationChannel(characteristic, Backend);
                _notifications.Add(characteristic, channel);
            }
        }
        // A channel created after the end ends at once, so its streams end like all others
        if (ending is not null)
            channel.End(ending);
        return channel;
    }

    internal void OnNotification(IRemoteCharacteristicDriver characteristic, ReadOnlySpan<byte> value)
    {
        NotificationChannel? channel;
        lock (_lock)
            _notifications.TryGetValue(characteristic, out channel);
        // Without a channel nobody subscribed: dropped
        channel?.Deliver(value);
    }

    /// <summary> The connection is handed out; it counts as open until it ends. Called under the central's lock </summary>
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

    private System.Diagnostics.TagList Tags() =>
        new() { { Telemetry.BackendTag, Backend }, { Telemetry.RoleTag, "central" } };

    /// <summary> Why the connection ends, once it started ending </summary>
    internal DisconnectInfo? Ending
    {
        get
        {
            lock (_lock)
                return _ending;
        }
    }

    /// <summary> Agrees on the MTU, as the connection's first request; before the connection is handed out </summary>
    internal async Task ExchangeMtuAsync(CancellationToken cancellationToken)
    {
        int mtu = await _requests
            .RunAsync(
                GattOperation.ExchangeMtu,
                request => _driver.ExchangeMtuAsync(ClientMtu, request),
                cancellationToken
            )
            .ConfigureAwait(false);
        GrowMtu(mtu);
    }

    /// <summary> The backend reports an MTU agreed outside the exchange of the core </summary>
    internal void OnMtuChanged(int mtu) => GrowMtu(mtu);

    /// <summary> Keeps the larger MTU: an MTU never shrinks, and the exchange and a change may arrive in either order </summary>
    private void GrowMtu(int mtu)
    {
        lock (_lock)
            _maxWritePayloadLength = Math.Max(_maxWritePayloadLength, AttPayload.MaxLength(mtu));
    }

    /// <summary> Ends the connection exactly once; the first reason wins. Afterwards only a link that stayed up is left to end </summary>
    /// <param name="info"> Why it ended </param>
    /// <param name="takeLinkDown"> Whether the driver still has to take the link down; not when it reported the end </param>
    /// <param name="tryAgain"> Whether a link that stayed up is asked to end again; otherwise the first attempt is the answer </param>
    /// <returns> Why the link could not be taken down; null once it is down </returns>
    internal Task<Exception?> End(DisconnectInfo info, bool takeLinkDown, bool tryAgain = true)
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
            // Also together: whoever disconnects from now on shares this attempt. It waits until the connection ended for the app
            attempt = _firstAttempt is { } first && !tryAgain ? first : _takeDown.RunAsync();
            _firstAttempt ??= attempt;
        }
        // Only the link is left: one that stayed up is asked to end again, or it went down by itself
        if (!isFirst)
            return attempt;
        // A lost link is down already: code that catches the failures below sees the end everywhere
        if (!takeLinkDown)
            _disconnected.TrySetResult(info);
        // Streams first, so none sees an enable that this end cancels. They deliver what they queued, then end
        NotificationChannel[] channels;
        lock (_lock)
            channels = [.. _notifications.Values];
        foreach (NotificationChannel channel in channels)
            channel.End(info);
        // Requests fail with this end from now on; the ones running end with the driver
        _requests.Close(info);
        _endedForApp.SetResult(info);
        return attempt;
    }

    /// <summary> Runs again when the link stayed up; then only the driver has something left to do </summary>
    private async Task TeardownAsync(LinkTakeDown takeDown)
    {
        DisconnectInfo info = await _endedForApp.Task.ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            await _requests.WhenHandOffsEnded.ConfigureAwait(false);
            await _driver.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The connection is over either way; DisconnectAsync reports the failure unless the link was down already
            takeDown.Fail(e);
            failure = e;
        }
        await _requests.DrainAsync().ConfigureAwait(false);
        // The connection ends for the app also when the link stays up
        _disconnected.TrySetResult(info);
        if (failure is not null)
            _logger.LogConnectionCleanupFailed(_peer, _diagnostics.Exception(failure));
        ReportEnd(info);
    }

    /// <summary> The connection no longer counts as open. Reported once, after everybody who waits for the end learned of it, and before disposal goes on </summary>
    private void ReportEnd(DisconnectInfo info)
    {
        bool counted;
        lock (_lock)
        {
            if (_isEndReported)
                return;
            _isEndReported = true;
            counted = _counted;
        }
        if (counted)
            Telemetry.Connections.Add(-1, Tags());
        _logger.LogDisconnected(_peer, info.Reason);
    }
}
