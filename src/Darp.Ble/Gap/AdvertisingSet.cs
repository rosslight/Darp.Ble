using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Gap;

/// <summary> An advertising set: what an adapter advertises, and how </summary>
/// <remarks>
/// Its operations run one at a time. Its state changes only after the backend accepted a change.
/// A change that is refused throws and is not undone: the set has the settings the backend took last.
/// After a start or stop that failed, the backend may advertise or not, so every start stops the set first.
/// A central that connects through the set stops it; with autoRestart the set starts again once no central is connected any more.
/// A set the backend stopped because of an error, e.g. the radio turned off, stays stopped until it is started again
/// </remarks>
[SuppressMessage(
    "Usage",
    "CA2213:Disposable fields should be disposed",
    Justification = "The semaphore outlives disposal: late calls still wait on it to see the disposed state. It holds no wait handle"
)]
public sealed class AdvertisingSet : IAsyncDisposable
{
    private readonly BleBroadcaster _broadcaster;
    private readonly IAdvertisingSetDriver _driver;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly Lazy<Task> _disposal;
    private readonly bool _autoRestart;
    private readonly TimeProvider _timeProvider;

    // Between two tries of a restart that fails while no central is connected
    private static readonly TimeSpan RestartPause = TimeSpan.FromSeconds(5);

    // Guards the fields below: the driver's thread stops the set when a central connects, without waiting for the operations
    private readonly Lock _lock = new();

    // Set before the driver starts, as a central may connect as soon as the set advertises
    private bool _isAdvertising;

    // Whether the backend took a stop, and no start since. Reports of the backend leave it alone, as the flag above may be
    // wrong after one that comes late: such a set is still stopped when the app asks for it, and before it starts
    private bool _isStopped = true;

    // Set by a start of the app, cleared by a stop and by an error of the backend: whether an automatic restart may start the set
    private bool _isWanted;

    // Set while the parameters of a set that advertises change. It still counts as advertising while it is stopped for that,
    // so a central that connected through it or an error ends it then too
    private bool _isChanging;

    // The number of the restart that counts: an earlier one that still waits ends, also once the app stops the set or changes
    // the parameters while it advertises
    private int _lastRestart;

    // Set by disposal under the operations, so later calls fail
    private bool _isDisposed;

    // Cancelled once the set or its adapter closes: nothing puts the set back on air any more
    private readonly CancellationTokenSource _closing = new();

    // Restarts after the last central left; disposal waits for them
    private readonly OperationTracker _restarts = new();

    internal AdvertisingSet(
        BleBroadcaster broadcaster,
        IAdvertisingSetDriver driver,
        AdvertisingParameters parameters,
        AdvertisingData data,
        AdvertisingData? scanResponseData,
        bool autoRestart,
        TimeProvider timeProvider,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        _timeProvider = timeProvider;
        _autoRestart = autoRestart;
        _broadcaster = broadcaster;
        _driver = driver;
        _diagnostics = diagnostics;
        _logger = logger;
        Parameters = parameters;
        Data = data;
        ScanResponseData = scanResponseData;
        _disposal = new Lazy<Task>(DisposeCoreAsync);
    }

    /// <summary> The broadcaster this set belongs to </summary>
    public BleBroadcaster Broadcaster => _broadcaster;

    /// <summary> The address the set advertises with </summary>
    public BleAddress RandomAddress => _driver.RandomAddress;

    /// <summary> How the set advertises </summary>
    public AdvertisingParameters Parameters { get; private set; }

    /// <summary> The advertising data </summary>
    public AdvertisingData Data { get; private set; }

    /// <summary> The scan response data, if the set has one </summary>
    public AdvertisingData? ScanResponseData { get; private set; }

    /// <summary> Starts advertising; does nothing if the set already advertises </summary>
    /// <remarks> When it fails, a set with autoRestart tries again once the last central disconnected, unless it is stopped before. A start that is cancelled changes nothing </remarks>
    /// <param name="cancellationToken"> Cancels starting </param>
    /// <returns> A task that completes once the set advertises </returns>
    /// <exception cref="BleException"> The backend did not start the set, or the adapter is lost </exception>
    public Task StartAsync(CancellationToken cancellationToken = default) =>
        RunAsync(
            async () =>
            {
                bool wasWanted;
                lock (_lock)
                {
                    wasWanted = _isWanted;
                    _isWanted = true;
                }
                try
                {
                    await StartCoreAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Never sent, so as if the app had not asked; an error meanwhile still counts
                    lock (_lock)
                        _isWanted &= wasWanted;
                    throw;
                }
            },
            cancellationToken
        );

    /// <summary> Stops advertising and ends every automatic restart that waits; the set stays off until <see cref="StartAsync"/> </summary>
    /// <remarks>
    /// Works on a set that does not advertise too, and may then still tell the controller to stop. When it fails, the set may
    /// still advertise, but is not restarted automatically any more
    /// </remarks>
    /// <param name="cancellationToken"> Cancels stopping. A stop that still waits for an earlier call changes nothing then; a later one ends the automatic restarts all the same </param>
    /// <returns> A task that completes once the set stopped </returns>
    /// <exception cref="BleException"> The backend did not stop the set, or the adapter is lost </exception>
    public Task StopAsync(CancellationToken cancellationToken = default) =>
        RunAsync(
            () =>
            {
                // Also when the stop fails: the library never brings back a set the app stopped
                lock (_lock)
                    GiveUpRestarts();
                return StopCoreAsync(cancellationToken);
            },
            cancellationToken
        );

    /// <summary> Changes how the set advertises. Controllers reject this while advertising </summary>
    /// <param name="parameters"> The new parameters </param>
    /// <param name="cancellationToken"> Cancels waiting for earlier calls; a change that began runs to its end </param>
    /// <returns> A task that completes once the parameters apply </returns>
    /// <exception cref="ArgumentOutOfRangeException"> An interval is shorter than 20 ms or longer than 10485.759375 s; or the type is a legacy one and the set has more than 31 bytes of data; nothing changed </exception>
    /// <exception cref="ArgumentException"> The maximum interval is shorter than the minimum; nothing changed </exception>
    /// <exception cref="InvalidOperationException"> The set advertises; use <see cref="SetAdvertisingParametersAndRestartAsync"/> </exception>
    /// <exception cref="BleException"> The backend did not take the parameters, or the adapter is lost </exception>
    public Task SetAdvertisingParametersAsync(
        AdvertisingParameters parameters,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate(nameof(parameters));
        return ChangeAsync(
            async closing =>
            {
                if (IsAdvertising)
                {
                    throw new InvalidOperationException(
                        "The parameters of an advertising set cannot change while it advertises"
                    );
                }
                ValidateDataFor(parameters);
                // A start or stop that failed may have left the set on air
                await StopCoreAsync(closing).ConfigureAwait(false);
                await _driver.SetParametersAsync(parameters, closing).ConfigureAwait(false);
                Parameters = parameters;
            },
            cancellationToken
        );
    }

    /// <summary> Changes how the set advertises; a set that advertises is stopped first and started again afterwards </summary>
    /// <remarks>
    /// When the parameters or the start are refused, the set is off and nothing is put back: call <see cref="StartAsync"/> to
    /// start it. Calling this method again does not, as it only starts a set again that advertised.
    /// A set that waits until no central is connected keeps waiting, and then starts with the parameters it has, also after a refusal
    /// </remarks>
    /// <param name="parameters"> The new parameters </param>
    /// <param name="cancellationToken"> Cancels waiting for earlier calls; a change that began runs to its end </param>
    /// <returns> A task that completes once the parameters apply and a set that advertised does so again </returns>
    /// <exception cref="ArgumentOutOfRangeException"> An interval is shorter than 20 ms or longer than 10485.759375 s; or the type is a legacy one and the set has more than 31 bytes of data; nothing changed </exception>
    /// <exception cref="ArgumentException"> The maximum interval is shorter than the minimum; nothing changed </exception>
    /// <exception cref="BleException"> The backend did not take the parameters, or did not start with them; or the adapter is lost </exception>
    public Task SetAdvertisingParametersAndRestartAsync(
        AdvertisingParameters parameters,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate(nameof(parameters));
        return ChangeAsync(
            async closing =>
            {
                ValidateDataFor(parameters);
                lock (_lock)
                {
                    _isChanging = _isAdvertising;
                    // An earlier restart is done, as the set advertises. It must not put the set back on air after a refusal
                    if (_isAdvertising)
                        _lastRestart++;
                }
                try
                {
                    await StopCoreAsync(closing).ConfigureAwait(false);
                    await _driver.SetParametersAsync(parameters, closing).ConfigureAwait(false);
                    Parameters = parameters;
                    if (IsChanging)
                        await StartCoreAsync(closing).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lock)
                        _isChanging = false;
                }
            },
            cancellationToken
        );
    }

    /// <summary> Changes the advertising data, also while advertising </summary>
    /// <remarks>
    /// When the data are refused, a set that advertises stays on air. The controller may have discarded the earlier data too: the
    /// set then sends none until it gets new ones, while <see cref="Data"/> still shows the earlier ones
    /// </remarks>
    /// <param name="data"> The new data; at most 31 bytes for a legacy type of advertising </param>
    /// <param name="cancellationToken"> Cancels waiting for earlier calls; a change that began runs to its end </param>
    /// <returns> A task that completes once the data apply </returns>
    /// <exception cref="ArgumentOutOfRangeException"> The data are too long for the set; nothing changed </exception>
    /// <exception cref="BleException"> The backend did not take the data, or the adapter is lost </exception>
    public Task SetAdvertisingDataAsync(AdvertisingData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return ChangeAsync(
            async closing =>
            {
                Parameters.ValidateData(data, nameof(data));
                await _driver.SetDataAsync(data, closing).ConfigureAwait(false);
                Data = data;
            },
            cancellationToken
        );
    }

    /// <summary> Changes the scan response data, also while advertising </summary>
    /// <remarks> A refusal has the same effect as one of <see cref="SetAdvertisingDataAsync"/> </remarks>
    /// <param name="data"> The new data; at most 31 bytes for a legacy type of advertising </param>
    /// <param name="cancellationToken"> Cancels waiting for earlier calls; a change that began runs to its end </param>
    /// <returns> A task that completes once the data apply </returns>
    /// <exception cref="ArgumentOutOfRangeException"> The data are too long for the set; nothing changed </exception>
    /// <exception cref="BleException"> The backend did not take the data, or the adapter is lost </exception>
    public Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return ChangeAsync(
            async closing =>
            {
                Parameters.ValidateData(data, nameof(data));
                await _driver.SetScanResponseDataAsync(data, closing).ConfigureAwait(false);
                ScanResponseData = data;
            },
            cancellationToken
        );
    }

    /// <summary> Changes the address the set advertises with. Not while it advertises, as controllers refuse that or keep sending the earlier address </summary>
    /// <remarks> A set that waits until no central is connected keeps waiting, and then starts with the new address </remarks>
    /// <param name="address"> The new address </param>
    /// <param name="cancellationToken"> Cancels waiting for earlier calls; a change that began runs to its end </param>
    /// <returns> A task that completes once the address applies </returns>
    /// <exception cref="InvalidOperationException"> The set advertises; stop it first </exception>
    /// <exception cref="NotSupportedException"> The adapter cannot set random addresses; see <see cref="BleAdapter.Capabilities"/> </exception>
    /// <exception cref="BleException"> The backend did not take the address, or the adapter is lost </exception>
    public Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        _broadcaster.Adapter.EnsureCanSetRandomAddress();
        return ChangeAsync(
            async closing =>
            {
                if (IsAdvertising)
                {
                    throw new InvalidOperationException(
                        "The address of an advertising set cannot change while it advertises"
                    );
                }
                // A start or stop that failed may have left the set on air
                await StopCoreAsync(closing).ConfigureAwait(false);
                await _driver.SetRandomAddressAsync(address, closing).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    /// <summary> Stops advertising and removes the set. Calling it again waits for the same disposal </summary>
    /// <remarks> Only logs when the backend could not stop or remove the set. <see cref="StopAsync"/> throws when the backend fails to stop it </remarks>
    /// <returns> A task that completes once the set is removed </returns>
    public ValueTask DisposeAsync() => new(_disposal.Value);

    /// <summary> The data the set has must fit the new parameters too </summary>
    private void ValidateDataFor(AdvertisingParameters parameters)
    {
        parameters.ValidateData(Data, nameof(parameters));
        parameters.ValidateData(ScanResponseData, nameof(parameters));
    }

    private async Task DisposeCoreAsync()
    {
        // Closed first: it ends an operation that puts the set back on air, and a central connecting now admits no
        // restart that disposal would wait for
        CloseAdmission();
        await _operations.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lock (_lock)
                _isDisposed = true;
            await RunCleanupAsync(() => StopCoreAsync(CancellationToken.None)).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
        await _restarts.CloseAndWaitAsync().ConfigureAwait(false);
        await RunCleanupAsync(() => _driver.DisposeAsync().AsTask()).ConfigureAwait(false);
        // Only now, so adapter disposal waits for this set's driver
        _broadcaster.Remove(this);
    }

    /// <summary> Runs a step of the backend; the set is over either way, so its failure is only logged </summary>
    private async Task RunCleanupAsync(Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogAdvertisingCleanupFailed(RandomAddress, _diagnostics.Exception(e));
        }
    }

    /// <summary> The set or its adapter closes: no restart starts any more </summary>
    internal void CloseAdmission()
    {
        _restarts.Close();
        _ = CancelOperationsAsync();
    }

    /// <summary> Ends the operation that puts the set back on air </summary>
    /// <remarks> Never awaited: code of the app that waits for that operation may run in here, and wait for the disposal itself </remarks>
    private async Task CancelOperationsAsync()
    {
        try
        {
            // Not Cancel: that code would run within the disposal that closes the set
            await _closing.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogAdvertisingCleanupFailed(RandomAddress, _diagnostics.Exception(e));
        }
    }

    /// <summary> A central connected through the set, which stopped. Called on the driver's thread </summary>
    internal void OnStoppedByConnection()
    {
        bool wasAdvertising;
        lock (_lock)
        {
            wasAdvertising = _isAdvertising;
            TryEnd();
        }
        // Else the stop for a change was logged already
        if (wasAdvertising)
            _logger.LogAdvertisingStopped(RandomAddress);
    }

    /// <summary> The backend stopped the set because of an error. Called on the driver's thread </summary>
    internal void OnFailed(BleException error)
    {
        lock (_lock)
        {
            GiveUpRestarts();
            if (!TryEnd())
                return;
        }
        _logger.LogAdvertisingFailed(RandomAddress, _diagnostics.Exception(error));
    }

    /// <summary> No automatic restart starts the set until the app does, also none that waits already; only called under <see cref="_lock"/> </summary>
    private void GiveUpRestarts()
    {
        _isWanted = false;
        _lastRestart++;
    }

    /// <summary> The backend ended the set on its own; only called under <see cref="_lock"/> </summary>
    /// <returns> Whether the set advertised, or was to advertise again after a change </returns>
    private bool TryEnd()
    {
        bool ended = _isAdvertising || _isChanging;
        _isAdvertising = false;
        _isChanging = false;
        return ended;
    }

    /// <summary> Starts the set again off this thread, if it is to advertise but does not and no central is connected </summary>
    internal void BeginRestart()
    {
        if (!_autoRestart || !_restarts.TryEnter())
            return;
        int restart;
        lock (_lock)
            restart = ++_lastRestart;
        _ = Task.Run(() => RestartAsync(restart));
    }

    /// <summary> Tries to restart the set until nothing is left to do, with a pause after each failure </summary>
    private async Task RestartAsync(int restart)
    {
        try
        {
            while (!await TryRestartAsync(restart).ConfigureAwait(false))
                await Task.Delay(RestartPause, _timeProvider, _closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        finally
        {
            _restarts.Exit();
        }
    }

    /// <summary> Starts the set again, unless a central is connected or the set is not to advertise any more </summary>
    /// <returns> Whether nothing is left to do; false when the start failed </returns>
    private async Task<bool> TryRestartAsync(int restart)
    {
        try
        {
            await RunAsync(
                    async () =>
                    {
                        // With a central connected, the set starts once the last one left
                        if (ShouldRestart(restart) && !_broadcaster.Adapter.HasCentral)
                            await StartCoreAsync(_closing.Token).ConfigureAwait(false);
                    },
                    _closing.Token
                )
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception e) when (e is ObjectDisposedException or BleException && IsDisposed)
        {
            return true;
        }
        catch (Exception e)
        {
            _logger.LogAdvertisingRestartFailed(RandomAddress, _diagnostics.Exception(e));
            return false;
        }
    }

    /// <summary> Whether the set is to advertise, and neither a later restart nor a stop ended this one </summary>
    private bool ShouldRestart(int restart)
    {
        lock (_lock)
            return _isWanted && restart == _lastRestart;
    }

    private bool IsAdvertising
    {
        get
        {
            lock (_lock)
                return _isAdvertising;
        }
    }

    private bool IsChanging
    {
        get
        {
            lock (_lock)
                return _isChanging;
        }
    }

    private bool IsDisposed
    {
        get
        {
            lock (_lock)
                return _isDisposed;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (IsAdvertising)
            return;
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        // Before the driver call: a central may connect as soon as the set advertises
        lock (_lock)
        {
            _isAdvertising = true;
            _isStopped = false;
        }
        try
        {
            await _driver.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
                _isAdvertising = false;
            throw;
        }
        _logger.LogAdvertisingStarted(RandomAddress);
    }

    /// <summary> Stops the set, unless the backend stopped it before and did not start it since </summary>
    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_isStopped)
                return;
        }
        bool wasAdvertising;
        try
        {
            await _driver.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                // Also after a stop that failed: the next start then stops the set first
                wasAdvertising = _isAdvertising;
                _isAdvertising = false;
            }
        }
        lock (_lock)
            _isStopped = true;
        // Else a connection or an error was faster, and logged it
        if (wasAdvertising)
            _logger.LogAdvertisingStopped(RandomAddress);
    }

    /// <summary> Runs a change of the settings to its end once it is its turn, as half a change would leave the set stopped; only closing the set ends it earlier </summary>
    private Task ChangeAsync(Func<CancellationToken, Task> change, CancellationToken cancellationToken) =>
        RunAsync(
            async () =>
            {
                try
                {
                    await change(_closing.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_closing.IsCancellationRequested)
                {
                    throw _broadcaster.Adapter.NotAdmitted(typeof(AdvertisingSet));
                }
            },
            cancellationToken
        );

    private async Task RunAsync(Func<Task> operation, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsDisposed)
                throw _broadcaster.Adapter.NotAdmitted(typeof(AdvertisingSet));
            await operation().ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }
}
