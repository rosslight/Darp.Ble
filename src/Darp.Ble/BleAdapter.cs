using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gap;
using Microsoft.Extensions.Logging;

namespace Darp.Ble;

/// <summary> An opened adapter: the local radio, e.g. a USB dongle or the computer's Bluetooth </summary>
/// <remarks> Opened by <see cref="BleAdapterInfo.OpenAsync"/>. The caller owns it; disposing it ends everything started on it </remarks>
public sealed class BleAdapter : IAsyncDisposable
{
    private readonly IBleAdapterDriver _driver;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly ILogger _logger;

    // Why the adapter is over: null when it was disposed. The first reason wins
    private readonly TaskCompletionSource<BleException?> _over = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<BleException?> _closed = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Ends everything started on the adapter, once: when it is lost or, if that comes first, when it is disposed
    private readonly Lazy<Task> _ending;

    // Closing completes without the app's handlers, which may still return then; the disposal waits for them too
    private readonly Lazy<Task> _closing;
    private readonly Lazy<Task> _disposal;
    private readonly BleObserver? _observer;
    private readonly BleBroadcaster? _broadcaster;
    private readonly BleCentral? _central;
    private readonly BlePeripheral? _peripheral;

    // Adapter-level operations, e.g. changing the address; disposal waits for them before releasing the driver
    private readonly OperationTracker _operations = new();

    internal BleAdapter(
        string backend,
        string? name,
        IBleAdapterDriver driver,
        BleCoreOptions options,
        TimeProvider timeProvider,
        ILogger logger
    )
    {
        Backend = backend;
        Name = name;
        _driver = driver;
        _diagnostics = options.Diagnostics;
        _logger = logger;
        _ending = new Lazy<Task>(EndRolesAsync);
        _closing = new Lazy<Task>(CloseAsync);
        _disposal = new Lazy<Task>(DisposeCoreAsync);
        // Connecting needs scanning, and accepting connections needs advertising
        if (driver.Central is not null && driver.Observer is null)
            throw new InvalidOperationException($"The backend {backend} has a central role without an observer role");
        if (driver.Peripheral is not null && driver.Broadcaster is null)
            throw new InvalidOperationException(
                $"The backend {backend} has a peripheral role without a broadcaster role"
            );
        Capabilities =
            driver.Features
            | (driver.Observer is null ? Capabilities.None : Capabilities.Observer)
            | (driver.Broadcaster is null ? Capabilities.None : Capabilities.Broadcaster)
            | (driver.Central is null ? Capabilities.None : Capabilities.Central)
            | (driver.Peripheral is null ? Capabilities.None : Capabilities.Peripheral);
        if (driver.Observer is not null)
            _observer = new BleObserver(this, driver.Observer, options, logger);
        if (driver.Broadcaster is not null)
            _broadcaster = new BleBroadcaster(this, driver.Broadcaster, timeProvider, _diagnostics, logger);
        if (driver.Central is not null && _observer is not null)
            _central = new BleCentral(this, driver.Central, _observer, timeProvider, options, logger);
        if (driver.Peripheral is not null)
            _peripheral = new BlePeripheral(this, driver.Peripheral, timeProvider, _diagnostics, logger);
        if (driver.Failed is { } failed)
            _ = EndOnceLostAsync(failed);
    }

    /// <summary>
    /// Completes once, when the adapter is over: with null when it was disposed, otherwise with why it was lost, e.g.
    /// unplugged. Dispose a lost adapter; <see cref="BleAdapterInfo.OpenAsync"/> can open it again
    /// </summary>
    /// <remarks>
    /// By then the adapter takes no calls any more, its scans and sets ended, and every connection completed its
    /// Disconnected. A <see cref="BlePeripheral.WatchCentralsAsync"/> loop still yields the centrals that were queued, then it ends.
    /// It does not wait for handlers of hosted services that still run, so they can await it. A lost adapter has to be disposed
    /// too: only <see cref="DisposeAsync"/> releases everything it holds, although a serial port may be closed already.
    /// A backend that cannot tell when its adapter is lost completes it only on disposal
    /// </remarks>
    public Task<BleException?> Closed => _closed.Task;

    /// <summary> Why the adapter was lost; null while it works and when it was disposed first </summary>
    internal BleException? Loss => _over.Task.IsCompleted ? _over.Task.Result : null;

    /// <summary> What a call gets that comes after the adapter was over </summary>
    internal Exception NotAdmitted(Type owner) =>
        Loss is { } loss
            ? new BleException($"The adapter is lost: {loss.Message}", loss)
            : new ObjectDisposedException(owner.FullName);

    /// <summary> The backend of the adapter, e.g. <see cref="BleBackends.Mock"/> </summary>
    public string Backend { get; }

    /// <summary> The name of the adapter, if the backend knows one </summary>
    public string? Name { get; }

    /// <summary> The roles and features this adapter supports </summary>
    public Capabilities Capabilities { get; }

    /// <summary> Scans for advertisements </summary>
    /// <exception cref="NotSupportedException"> The adapter cannot scan; see <see cref="Capabilities"/> </exception>
    public BleObserver Observer => _observer ?? throw MissingRole(nameof(Observer));

    /// <summary> Advertises with advertising sets </summary>
    /// <exception cref="NotSupportedException"> The adapter cannot advertise; see <see cref="Capabilities"/> </exception>
    public BleBroadcaster Broadcaster => _broadcaster ?? throw MissingRole(nameof(Broadcaster));

    /// <summary> Connects to peripherals </summary>
    /// <exception cref="NotSupportedException"> The adapter cannot connect to peripherals; see <see cref="Capabilities"/> </exception>
    public BleCentral Central => _central ?? throw MissingRole(nameof(Central));

    /// <summary> Accepts connections from centrals </summary>
    /// <exception cref="NotSupportedException"> Centrals cannot connect to the adapter; see <see cref="Capabilities"/> </exception>
    public BlePeripheral Peripheral => _peripheral ?? throw MissingRole(nameof(Peripheral));

    /// <summary> Whether the link to a central is up </summary>
    internal bool HasCentral => _peripheral?.HasLink ?? false;

    /// <summary> A central left; called on the driver's thread </summary>
    internal void OnCentralLeft() => _broadcaster?.OnCentralLeft();

    /// <summary> The adapter's own random address </summary>
    public BleAddress RandomAddress => _driver.RandomAddress;

    /// <summary> Changes the adapter's own random address </summary>
    /// <param name="address"> The new address </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the address applies </returns>
    /// <exception cref="NotSupportedException"> The adapter cannot set random addresses; see <see cref="Capabilities"/> </exception>
    /// <exception cref="BleException"> The controller refused the address, e.g. while it scans or connects; or the adapter is lost, see <see cref="Closed"/> </exception>
    public async Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        EnsureCanSetRandomAddress();
        _operations.Enter(typeof(BleAdapter), this);
        try
        {
            await _driver.SetRandomAddressAsync(address, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Exit();
        }
    }

    /// <summary> Closes the adapter: ends its scans, advertising and connections, disconnects its centrals, then releases its driver. Calling it again waits for the same disposal </summary>
    /// <remarks>
    /// Always closes the adapter: what the backend could not end or release is only logged, e.g. when the controller does not answer.
    /// Only a logger, a metric or trace listener or a <see cref="TimeProvider"/> that throws, which they must not, makes it
    /// throw: the steps left are skipped then, but the driver is released.
    /// It also waits until the handlers of hosted services returned and the states of the centrals were disposed, unless one
    /// of them calls it: such a call waits for everything but them, so a handler can close its own adapter.
    /// A handler must not wait for the closing of another adapter that waits for this handler in turn, as neither ends then: two
    /// handlers that each close the other's adapter, or a handler of a simulated mock peripheral that closes the mock adapter
    /// while it closes already.
    /// The same goes for a callback that a handler registered on its cancellation token: it may run after the handler returned,
    /// and must return without waiting for the closing, which waits for it
    /// </remarks>
    /// <returns> A task that completes once the driver is disposed and, unless a handler or the disposal of a state calls it, the handlers returned and the states are disposed </returns>
    public ValueTask DisposeAsync()
    {
        // Handlers never wait for handlers: neither for itself nor for another one that closes the adapter too
        bool isInHandler = _peripheral is not null && HandlerScope.IsInside(_peripheral);
        return new ValueTask(isInHandler ? _closing.Value : _disposal.Value);
    }

    private async Task DisposeCoreAsync()
    {
        await _closing.Value.ConfigureAwait(false);
        if (_peripheral is not null)
            await _peripheral.WhenHandlersReturnedAsync().ConfigureAwait(false);
    }

    private async Task EndOnceLostAsync(Task<BleException> failed)
    {
        BleException loss = await failed.ConfigureAwait(false);
        if (!_over.TrySetResult(loss))
            return;
        // What fails here fails again for whoever disposes the adapter
        await _ending.Value.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _closed.TrySetResult(loss);
    }

    private async Task CloseAsync()
    {
        // A loss the backend knows of already came first, although it may not have told it yet
        _over.TrySetResult(_driver.Loss);
        _operations.Close();
        // Those of a lost adapter fail by themselves, with the reason; now nobody wants them any more
        _central?.CancelAttempts();
        try
        {
            await _ending.Value.ConfigureAwait(false);
        }
        finally
        {
            // Also when a logger, a listener or the TimeProvider threw, which they must not: the radio must not stay in use
            _closed.TrySetResult(await _over.Task.ConfigureAwait(false));
            await ReleaseAsync(_driver, Backend, Name, _diagnostics, _logger).ConfigureAwait(false);
        }
        _logger.LogAdapterDisposed(Backend, Name);
    }

    /// <summary> Admits nothing new and ends every scan, set, connection and loop. Handlers may still be returning afterwards </summary>
    private async Task EndRolesAsync()
    {
        // Nothing new may start while the adapter shuts down
        _operations.Close();
        _observer?.CloseAdmission();
        _broadcaster?.CloseAdmission();
        _central?.CloseAdmission();
        _peripheral?.CloseAdmission();
        // The roles end at once, so closing takes as long as the slowest scan, set or link and not as long as all together.
        // The centrals first: a backend may fail their notifications once the sets stop, and those report the end only on a
        // connection that is ending
        await Task.WhenAll(
                _peripheral?.DisconnectAllAsync() ?? Task.CompletedTask,
                _observer?.DisposeAsync() ?? Task.CompletedTask,
                _broadcaster?.DisposeAsync() ?? Task.CompletedTask,
                _central?.DisposeAsync() ?? Task.CompletedTask
            )
            .ConfigureAwait(false);
        // Again, for a central that connected before the last set stopped advertising
        if (_peripheral is not null)
            await _peripheral.DisposeAsync().ConfigureAwait(false);
        await _operations.CloseAndWaitAsync().ConfigureAwait(false);
    }

    /// <summary> Disposes the driver of an adapter that closes or could not be created; a failure of the driver is only logged </summary>
    internal static async Task ReleaseAsync(
        IBleAdapterDriver driver,
        string backend,
        string? name,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        try
        {
            await driver.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The adapter is closed for the app either way
            logger.LogAdapterCleanupFailed(backend, name, diagnostics.Exception(e));
        }
    }

    internal void EnsureCanSetRandomAddress()
    {
        if (!Capabilities.HasFlag(Capabilities.SetRandomAddress))
            throw new NotSupportedException($"The adapter {Name} of backend {Backend} cannot set random addresses");
    }

    private NotSupportedException MissingRole(string role) =>
        new($"The adapter {Name} of backend {Backend} has no {role} role; see its Capabilities");
}
