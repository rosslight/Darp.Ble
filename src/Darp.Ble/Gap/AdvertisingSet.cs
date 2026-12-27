using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Gap;

/// <summary> An advertising set: what an adapter advertises, and how </summary>
/// <remarks>
/// Its operations run one at a time. Its state changes only after the backend accepted a change; a change that is refused leaves the set as it was.
/// After a start or stop that failed, the backend may advertise or not, so the next operation that depends on it stops the set first.
/// A central that connects through the set stops it; with autoRestart the set starts again once that central disconnected.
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
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly Lazy<Task> _disposal;
    private readonly bool _autoRestart;

    // Guards the fields below: the driver's thread stops the set when a central connects, without waiting for the operations
    private readonly Lock _lock = new();

    // The latest run, also once it ended. Set before the driver starts, as a central may connect as soon as the set advertises
    private AdvertisingRun? _run;
    private bool _isAdvertising;

    // Set when a start or stop failed: the backend may advertise or not, whatever the flag above says. The next operation
    // that depends on it stops the set first
    private bool _isUncertain;

    // The run that was stopped to change the parameters, until the set advertises again. The set still counts as
    // advertising meanwhile, so a central that connected through this run or a later one, or an error, ends it then too
    private AdvertisingRun? _replacedRun;

    // The restart after the connected central disconnects; starting, stopping or disposing the set cancels it
    private CancellationTokenSource? _pendingRestart;

    // Set by disposal under the operations, so later calls fail
    private bool _isDisposed;

    // Cancelled once the set or its adapter closes: nothing puts the set back on air any more
    private readonly CancellationTokenSource _closing = new();

    // Restarts after a disconnect; disposal waits for them
    private readonly OperationTracker _restarts = new();

    internal AdvertisingSet(
        BleBroadcaster broadcaster,
        IAdvertisingSetDriver driver,
        AdvertisingParameters parameters,
        AdvertisingData data,
        AdvertisingData? scanResponseData,
        bool autoRestart,
        ILogger logger
    )
    {
        _autoRestart = autoRestart;
        _broadcaster = broadcaster;
        _driver = driver;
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
    /// <param name="cancellationToken"> Cancels starting </param>
    /// <returns> A task that completes once the set advertises </returns>
    public Task StartAsync(CancellationToken cancellationToken = default) =>
        RunAsync(
            () =>
            {
                CancelPendingRestart();
                return StartCoreAsync(cancellationToken);
            },
            cancellationToken
        );

    /// <summary> Stops advertising; does nothing if the set does not advertise </summary>
    /// <param name="cancellationToken"> Cancels stopping </param>
    /// <returns> A task that completes once the set stopped </returns>
    public Task StopAsync(CancellationToken cancellationToken = default) =>
        RunAsync(
            async () =>
            {
                try
                {
                    await StopCoreAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    // Afterwards, so it also cancels the restart of a connection that was faster than the stop
                    CancelPendingRestart();
                }
            },
            cancellationToken
        );

    /// <summary> Changes how the set advertises. Controllers reject this while advertising </summary>
    /// <param name="parameters"> The new parameters </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the parameters apply </returns>
    /// <exception cref="InvalidOperationException"> The set advertises; use <see cref="SetAdvertisingParametersAndRestartAsync"/> </exception>
    public Task SetAdvertisingParametersAsync(
        AdvertisingParameters parameters,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate(nameof(parameters));
        return RunAsync(
            async () =>
            {
                if (IsAdvertising)
                {
                    throw new InvalidOperationException(
                        "The parameters of an advertising set cannot change while it advertises"
                    );
                }
                // A start or stop that failed may have left the set on air
                await StopCoreAsync(cancellationToken).ConfigureAwait(false);
                await _driver.SetParametersAsync(parameters, cancellationToken).ConfigureAwait(false);
                Parameters = parameters;
            },
            cancellationToken
        );
    }

    /// <summary> Changes how the set advertises; a set that advertises is stopped first and started again afterwards </summary>
    /// <remarks> A set that waits for its central to disconnect before it starts again keeps waiting, and then starts with the new parameters </remarks>
    /// <param name="parameters"> The new parameters </param>
    /// <param name="cancellationToken"> Cancels the change; a set that advertised then still goes on as before, which the call waits for </param>
    /// <returns> A task that completes once the parameters apply. When it fails, a set that advertised goes on as before; only when that fails too, which is logged, it may stay stopped </returns>
    public Task SetAdvertisingParametersAndRestartAsync(
        AdvertisingParameters parameters,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate(nameof(parameters));
        return RunAsync(
            async () =>
            {
                AdvertisingParameters previous = Parameters;
                bool wasAdvertising;
                lock (_lock)
                {
                    wasAdvertising = _isAdvertising;
                    _replacedRun = wasAdvertising ? _run : null;
                }
                try
                {
                    await StopCoreAsync(cancellationToken).ConfigureAwait(false);
                    await _driver.SetParametersAsync(parameters, cancellationToken).ConfigureAwait(false);
                    Parameters = parameters;
                    if (IsRestarting)
                        await StartCoreAsync(cancellationToken).ConfigureAwait(false);
                }
                catch when (wasAdvertising)
                {
                    await TryAdvertiseAgainAsync(previous).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    lock (_lock)
                        _replacedRun = null;
                }
            },
            cancellationToken
        );
    }

    /// <summary> Changes the advertising data, also while advertising </summary>
    /// <param name="data"> The new data </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the data apply </returns>
    public Task SetAdvertisingDataAsync(AdvertisingData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return RunAsync(
            async () =>
            {
                await _driver.SetDataAsync(data, cancellationToken).ConfigureAwait(false);
                Data = data;
            },
            cancellationToken
        );
    }

    /// <summary> Changes the scan response data, also while advertising </summary>
    /// <param name="data"> The new data </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the data apply </returns>
    public Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return RunAsync(
            async () =>
            {
                await _driver.SetScanResponseDataAsync(data, cancellationToken).ConfigureAwait(false);
                ScanResponseData = data;
            },
            cancellationToken
        );
    }

    /// <summary> Changes the address the set advertises with. Not while it advertises, as controllers refuse that or keep sending the earlier address </summary>
    /// <remarks> A set that waits for its central to disconnect before it starts again keeps waiting, and then starts with the new address </remarks>
    /// <param name="address"> The new address </param>
    /// <param name="cancellationToken"> Cancels the change </param>
    /// <returns> A task that completes once the address applies </returns>
    /// <exception cref="InvalidOperationException"> The set advertises; stop it first </exception>
    /// <exception cref="NotSupportedException"> The adapter cannot set random addresses; see <see cref="BleAdapter.Capabilities"/> </exception>
    public Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        _broadcaster.Adapter.EnsureCanSetRandomAddress();
        return RunAsync(
            async () =>
            {
                if (IsAdvertising)
                {
                    throw new InvalidOperationException(
                        "The address of an advertising set cannot change while it advertises"
                    );
                }
                // A start or stop that failed may have left the set on air
                await StopCoreAsync(cancellationToken).ConfigureAwait(false);
                await _driver.SetRandomAddressAsync(address, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    /// <summary> Stops advertising and removes the set. Calling it again waits for the same disposal </summary>
    /// <remarks> Only logs when the backend could not stop or remove the set. <see cref="StopAsync"/> throws when the backend fails to stop it </remarks>
    /// <returns> A task that completes once the set is removed </returns>
    public ValueTask DisposeAsync() => new(_disposal.Value);

    private async Task DisposeCoreAsync()
    {
        // Every step runs, so later calls never wait for the operations and the broadcaster forgets the set
        var steps = new DisposalSteps();
        // Closed first: it ends an operation that puts the set back on air, and a central connecting now admits no
        // restart that disposal would wait for
        steps.Run(CloseAdmission);
        await _operations.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_lock)
            _isDisposed = true;
        await steps.RunAsync(() => RunCleanupAsync(() => StopCoreAsync(CancellationToken.None))).ConfigureAwait(false);
        _operations.Release();
        await steps.RunAsync(_restarts.CloseAndWaitAsync).ConfigureAwait(false);
        await steps.RunAsync(() => RunCleanupAsync(() => _driver.DisposeAsync().AsTask())).ConfigureAwait(false);
        // Only now, so adapter disposal waits for this set's driver
        _broadcaster.Remove(this);
        steps.ThrowIfAnyFailed();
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
            _logger.LogAdvertisingCleanupFailed(RandomAddress, e);
        }
    }

    /// <summary> The set or its adapter closes: no restart starts any more </summary>
    internal void CloseAdmission()
    {
        _restarts.Close();
        CancelPendingRestart();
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
            _logger.LogAdvertisingCleanupFailed(RandomAddress, e);
        }
    }

    /// <summary> A central connected through this run of the set. Called on the driver's thread </summary>
    private void OnStoppedByConnection(AdvertisingRun run, ICentralConnectionDriver central)
    {
        CancellationTokenSource? restart = null;
        bool wasAdvertising;
        lock (_lock)
        {
            wasAdvertising = _isAdvertising && ReferenceEquals(run, _run);
            if (!TryEnd(run))
                return;
            // A closing adapter wins over the restart
            if (_autoRestart && _restarts.TryEnter())
            {
                restart = new CancellationTokenSource();
                _pendingRestart = restart;
            }
        }
        try
        {
            // Else the stop for the change was logged already
            if (wasAdvertising)
                _logger.LogAdvertisingStopped(RandomAddress);
        }
        finally
        {
            // Disposal waits for the restart admitted above, so it always runs
            if (restart is not null)
                _ = RestartAfterDisconnectAsync(central, restart);
        }
    }

    /// <summary> The backend stopped this run of the set because of an error. Called on the driver's thread </summary>
    private void OnFailed(AdvertisingRun run, BleException error)
    {
        lock (_lock)
        {
            if (!TryEnd(run))
                return;
        }
        _logger.LogAdvertisingFailed(RandomAddress, error);
    }

    /// <summary> The backend ended a run on its own; only called under <see cref="_lock"/> </summary>
    /// <remarks> The end of an earlier run is no end of the set: the app started it again since. Only a change that replaces that run ends with it </remarks>
    /// <returns> Whether the set advertised, or was to advertise again after a change </returns>
    private bool TryEnd(AdvertisingRun run)
    {
        bool isLatest = ReferenceEquals(run, _run);
        if (!isLatest && (_replacedRun is null || run.Number < _replacedRun.Number))
            return false;
        // A restart that is pending while this run has not ended waits for the central of an earlier run. The end of this
        // run decides instead
        bool ended =
            _isAdvertising || _replacedRun is not null || (isLatest && !run.HasEnded && _pendingRestart is not null);
        if (ended)
            CancelPendingRestart();
        run.HasEnded = true;
        // The start of the latest run may be under way, and the end of an earlier one does not take it off air
        _isUncertain = !isLatest && (_isUncertain || _isAdvertising);
        _isAdvertising = false;
        _replacedRun = null;
        return ended;
    }

    /// <summary> Starts the set again once the central disconnected, unless a start, a stop or disposal cancelled the restart </summary>
    private async Task RestartAfterDisconnectAsync(ICentralConnectionDriver central, CancellationTokenSource restart)
    {
        try
        {
            // Not found: the central already disconnected
            ConnectedCentral? connected = _broadcaster.Adapter.FindCentral(central);
            if (connected is not null)
                await connected.Disconnected.WaitAsync(restart.Token).ConfigureAwait(false);
            await RunAsync(
                    async () =>
                    {
                        lock (_lock)
                        {
                            // A start or stop since then decides the set's state instead
                            if (!ReferenceEquals(_pendingRestart, restart))
                                return;
                            _pendingRestart = null;
                        }
                        await StartCoreAsync(CancellationToken.None).ConfigureAwait(false);
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (restart.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (IsDisposed) { }
        catch (Exception e)
        {
            _logger.LogAdvertisingRestartFailed(RandomAddress, e);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_pendingRestart, restart))
                    _pendingRestart = null;
            }
            restart.Dispose();
            _restarts.Exit();
        }
    }

    /// <summary> Whether the set advertises for sure; not after a stop that failed </summary>
    private bool IsAdvertising
    {
        get
        {
            lock (_lock)
                return _isAdvertising && !_isUncertain;
        }
    }

    private bool IsRestarting
    {
        get
        {
            lock (_lock)
                return _replacedRun is not null;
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

    private void CancelPendingRestart()
    {
        lock (_lock)
        {
            _pendingRestart?.Cancel();
            _pendingRestart = null;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (IsAdvertising)
            return;
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        // Before the driver call: a central may connect as soon as the set advertises
        AdvertisingRun run;
        lock (_lock)
        {
            run = new AdvertisingRun(this, (_run?.Number ?? 0) + 1);
            _run = run;
            _isAdvertising = true;
        }
        try
        {
            await _driver.StartAsync(run, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
            {
                _isAdvertising = false;
                _isUncertain = true;
            }
            throw;
        }
        bool hasReplacedRunEnded;
        bool hasEnded;
        lock (_lock)
        {
            hasReplacedRunEnded = _isUncertain;
            hasEnded = !_isAdvertising;
            // The change is through; the end of the run it replaced comes too late from now on
            if (!hasReplacedRunEnded)
                _replacedRun = null;
        }
        if (hasReplacedRunEnded)
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        if (!hasEnded)
            _logger.LogAdvertisingStarted(RandomAddress);
    }

    /// <summary> Undoes a failed change of the parameters of a set that advertised. A failure is only logged, as the caller throws the one of the change </summary>
    /// <remarks> The caller cannot cancel it, as the set would stay off air; it ends when the set or its adapter closes </remarks>
    private async Task TryAdvertiseAgainAsync(AdvertisingParameters previous)
    {
        try
        {
            // The change may have failed at the stop or at the start, so the set may be on air
            await StopCoreAsync(_closing.Token).ConfigureAwait(false);
            if (Parameters != previous)
            {
                await _driver.SetParametersAsync(previous, _closing.Token).ConfigureAwait(false);
                Parameters = previous;
            }
            // Not when a central connected or the backend failed meanwhile, which ends the set as without the change
            if (IsRestarting)
                await StartCoreAsync(_closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception e)
        {
            _logger.LogAdvertisingNotResumed(RandomAddress, e);
        }
    }

    /// <summary> Stops the set if it advertises, or may do so after a failure; a restart that waits for a central stays pending </summary>
    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_isAdvertising && !_isUncertain)
                return;
        }
        try
        {
            await _driver.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
                _isUncertain = true;
            throw;
        }
        lock (_lock)
        {
            _isUncertain = false;
            // A connection or an error was faster, and logged it
            if (!_isAdvertising)
                return;
            _isAdvertising = false;
        }
        _logger.LogAdvertisingStopped(RandomAddress);
    }

    private async Task RunAsync(Func<Task> operation, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await operation().ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary> The set from one start to its end. The driver reports to it, so a late report does not end a later run </summary>
    private sealed class AdvertisingRun(AdvertisingSet set, int number) : IAdvertisingSetSink
    {
        private readonly AdvertisingSet _set = set;

        /// <summary> Counts the runs of the set </summary>
        public int Number { get; } = number;

        /// <summary> Whether its end was reported; only used under the lock of the set </summary>
        public bool HasEnded { get; set; }

        public void OnStoppedByConnection(ICentralConnectionDriver central) =>
            _set.OnStoppedByConnection(this, central);

        public void OnFailed(BleException error) => _set.OnFailed(this, error);
    }
}
