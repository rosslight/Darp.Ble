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

    // Owns the end of the link, and the lock that guards the fields below
    private readonly LinkLifetime _link;

    private readonly RequestQueue _requests;

    // The address as logs may show it
    private readonly object _peer;
    private readonly DiagnosticsSettings _diagnostics;

    // Set by the MTU exchange before the connection is handed out; grows when the backend reports a larger MTU
    private int _maxWritePayloadLength;

    // Guarded by the link's lock: the driver's thread delivers notifications and ends the connection while the app uses it
    private readonly Dictionary<IRemoteCharacteristicDriver, NotificationChannel> _notifications = [];
    private readonly Dictionary<(IRemoteCharacteristicDriver, Type), object> _helpers = [];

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
        _link = new Link(this, driver, backend, diagnostics, logger);
        // An ATT timeout leaves the link up; the driver has to take it down
        _requests = new RequestQueue(
            address,
            backend,
            diagnostics,
            timeProvider,
            info => _ = _link.EndAsync(info),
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

    /// <summary> Completes once, when the connection ended and its link is down, with why it ended. While the backend cannot take the link down, it waits: until the link goes down after all, or is given up as the adapter closes </summary>
    /// <remarks>
    /// So it may never complete while the adapter is open: after a <see cref="DisconnectAsync"/> that failed, and without an error
    /// here after an ATT timeout or a <see cref="DisposeAsync"/> that could not take the link down. Limit the wait, or call
    /// <see cref="DisconnectAsync"/> once a request failed with <see cref="BleDisconnectedException"/>: it completes with the
    /// link down, or says why not. On a lost link it completes before the requests fail and the streams end; otherwise after them
    /// </remarks>
    public Task<DisconnectInfo> Disconnected => _link.Disconnected;

    /// <summary> Ends the connection. Calling it meanwhile waits for the same end; once the link is down, it does nothing </summary>
    /// <param name="cancellationToken"> Stops waiting; the connection still ends </param>
    /// <returns> A task that completes once the connection ended and its backend released it </returns>
    /// <exception cref="BleException"> The backend could not take the link down, which may still be up. Requests and streams ended all the same. Calling it again tries again to take the link down, and closing the adapter does so one last time </exception>
    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        _link.DisconnectAsync(cancellationToken);

    /// <summary> Ends the connection like <see cref="DisconnectAsync"/>, but only logs when the backend could not take the link down. After a <see cref="DisconnectAsync"/> that failed, it tries again too </summary>
    /// <returns> A task that completes once the link is down and its backend released it, or once the backend could not take it down. The link is then kept, for another call or until the adapter closes </returns>
    public ValueTask DisposeAsync() => new(_link.EndAsync(new DisconnectInfo(DisconnectReason.LocalRequest)));

    /// <summary> The end of the link </summary>
    internal LinkLifetime Lifetime => _link;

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
        lock (_link.Lock)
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
        lock (_link.Lock)
        {
            if (!_notifications.TryGetValue(characteristic, out channel))
            {
                channel = new NotificationChannel(characteristic, Backend);
                _notifications.Add(characteristic, channel);
            }
        }
        // A channel created after the end ends at once, so its streams end like all others
        if (_link.Ending is { } ending)
            channel.End(ending);
        return channel;
    }

    internal void OnNotification(IRemoteCharacteristicDriver characteristic, ReadOnlySpan<byte> value)
    {
        NotificationChannel? channel;
        lock (_link.Lock)
            _notifications.TryGetValue(characteristic, out channel);
        // Without a channel nobody subscribed: dropped
        channel?.Deliver(value);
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
        lock (_link.Lock)
            _maxWritePayloadLength = Math.Max(_maxWritePayloadLength, AttPayload.MaxLength(mtu));
    }

    /// <summary> What ends with the link: requests, notification streams and the driver </summary>
    private sealed class Link(
        ConnectedPeripheral connection,
        IConnectionDriver driver,
        string backend,
        DiagnosticsSettings diagnostics,
        ILogger logger
    ) : LinkLifetime(driver, backend, "central", connection._peer, diagnostics, logger)
    {
        private readonly ConnectedPeripheral _connection = connection;

        protected override void Stop(DisconnectInfo info)
        {
            // Streams first, so none sees an enable that this end cancels. They deliver what they queued, then end
            NotificationChannel[] channels;
            lock (Lock)
                channels = [.. _connection._notifications.Values];
            foreach (NotificationChannel channel in channels)
                channel.End(info);
            // Requests fail with this end from now on; the ones running end with the driver
            _connection._requests.Close(info);
        }

        protected override async Task ReleaseAsync()
        {
            await _connection._requests.WhenHandOffsEnded.ConfigureAwait(false);
            try
            {
                await _connection._driver.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await _connection._requests.DrainAsync().ConfigureAwait(false);
            }
        }

        protected override void LogDisconnected(DisconnectInfo info) =>
            _connection._logger.LogDisconnected(_connection._peer, info.Reason);

        protected override void Forget() => _connection._central.Remove(_connection);
    }
}
