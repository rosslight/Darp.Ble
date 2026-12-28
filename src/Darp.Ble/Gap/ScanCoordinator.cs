using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Backends;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Gap;

/// <summary> Shares one radio scan between all scans of an observer </summary>
/// <remarks>
/// The state has two owners: <see cref="_lock"/> guards what the driver's thread touches, and <see cref="_commands"/>
/// serializes the asynchronous driver commands (start, stop, restart, pause, resume) and guards what only they use
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore outlives disposal: scans that end afterwards still wait on it. It holds no wait handle"
)]
internal sealed class ScanCoordinator(
    IObserverDriver driver,
    string backend,
    ILogger logger,
    Func<Exception> notAdmitted
)
{
    private readonly Func<Exception> _notAdmitted = notAdmitted;
    private readonly IObserverDriver _driver = driver;
    private readonly string _backend = backend;
    private readonly ILogger _logger = logger;

    // Guards the fields below; held only for them, never across a driver call
    private readonly Lock _lock = new();

    // Copy-on-write, so delivering a report doesn't allocate
    private ItemQueue<IGapAdvertisement>[] _listeners = [];

    // The run whose reports and failures count; set before the driver starts, cleared when the scans pause or end
    private RadioRun? _run;

    // Set synchronously by the adapter before it waits for disposal, so scans queued on _commands are rejected
    private bool _closed;

    // Guards the fields below; Parameters is written under it too, while the app may read it at any time
    private readonly SemaphoreSlim _commands = new(1, 1);

    // Once a start was attempted, the radio counts as scanning until a stop succeeded. A start stops first while it
    // is set, so the driver never starts twice, even after a failed run or a failed stop
    private bool _radioMayScan;

    // Overlapping connects each hold a pause; the radio scans again only once the last one resumed
    private int _pauses;

    // The settings the paused scans ran with, or null when nothing scanned. The scans go on with them when the radio
    // does not take the ones the app set during the pause
    private BleScanParameters? _pausedParameters;

    public BleScanParameters Parameters { get; private set; } = new();

    public ScanDropCounter DropCounter { get; } = new();

    public async Task<ItemQueue<IGapAdvertisement>> AddListenerAsync(
        QueueOptions queue,
        CancellationToken cancellationToken
    )
    {
        var listener = new ItemQueue<IGapAdvertisement>(queue, CountDrop);
        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RadioRun? runToStart = null;
            lock (_lock)
            {
                if (_closed)
                    throw _notAdmitted();
                _listeners = [.. _listeners, listener];
                if (_run is null && _pauses == 0)
                {
                    runToStart = new RadioRun(this);
                    _run = runToStart;
                }
            }
            if (runToStart is not null)
                await StartRunAsync(runToStart, listener, cancellationToken).ConfigureAwait(false);
            return listener;
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary> Runs on the driver's thread; allocation-free with the fixed tags </summary>
    private void CountDrop()
    {
        DropCounter.Increment();
        Telemetry.Dropped.Add(
            1,
            new TagList { { Telemetry.BackendTag, _backend }, { Telemetry.QueueTag, "advertisements" } }
        );
    }

    /// <summary> Ends one scan; the last one stops the radio </summary>
    /// <returns> Why the radio could not stop, which is logged; null when it stopped or other scans still need it </returns>
    public async Task<Exception?> RemoveListenerAsync(ItemQueue<IGapAdvertisement> listener)
    {
        listener.Complete();
        await _commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            bool stop;
            lock (_lock)
            {
                _listeners = Without(_listeners, listener);
                stop = _listeners.Length == 0 && _run is not null;
                if (stop)
                    _run = null;
            }
            return stop ? await TryStopRadioAsync().ConfigureAwait(false) : null;
        }
        finally
        {
            _commands.Release();
        }
    }

    public async Task ConfigureAsync(BleScanParameters parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate(nameof(parameters));
        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BleScanParameters previous = Parameters;
            bool isScanning;
            lock (_lock)
            {
                if (_closed)
                    throw _notAdmitted();
                isScanning = _run is not null;
            }
            if (!isScanning)
            {
                Parameters = parameters;
                return;
            }
            _logger.LogScanReconfigured(previous, parameters);
            bool goesOn;
            try
            {
                goesOn = await RestartRadioAsync(parameters).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                await GoOnWithAsync(previous, refused: parameters, e).ConfigureAwait(false);
                throw;
            }
            if (goesOn)
                _logger.LogScanStarted(parameters.ScanType);
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary> Stops the radio scan until the matching <see cref="ResumeAsync"/>; scans stay registered and wait </summary>
    /// <remarks> Pauses count, so overlapping connects each hold one. Throws when the radio cannot stop; the scans then end with the error </remarks>
    public async Task PauseAsync(CancellationToken cancellationToken)
    {
        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RadioRun? run;
            lock (_lock)
            {
                run = _pauses == 0 ? _run : null;
                if (_pauses == 0)
                    _pausedParameters = run is null ? null : Parameters;
                // Reports of the stopped run are ignored from here on
                _run = null;
            }
            try
            {
                await StopRadioAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (run is not null)
                    FailListeners(e);
                throw;
            }
            _pauses++;
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary> Ends one pause; the last one starts the radio again for the scans still registered </summary>
    /// <remarks> Throws only what a logger throws: a radio that cannot start again ends the scans with the error </remarks>
    public async Task ResumeAsync()
    {
        // The caller's cancellation must not keep the radio stopped
        await _commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _pauses--;
            RadioRun? run = null;
            lock (_lock)
            {
                if (_pauses == 0 && !_closed && _listeners.Length > 0)
                {
                    run = new RadioRun(this);
                    _run = run;
                }
            }
            if (run is null)
                return;
            try
            {
                await StartRadioAsync(Parameters, run, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (_pausedParameters is { } previous && previous != Parameters)
            {
                await GoOnWithAsync(previous, refused: Parameters, e).ConfigureAwait(false);
                return;
            }
            catch (Exception e)
            {
                // First: the scans wait for a radio that does not start again
                Fail(run, e);
                _logger.LogScanFailed(e);
                return;
            }
            // Outside the try: the radio is on, so the scans go on
            _logger.LogScanStarted(Parameters.ScanType);
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary> Closes admission so no scan can start any more </summary>
    public void CloseAdmission()
    {
        lock (_lock)
            _closed = true;
    }

    /// <summary> Closes admission, ends every scan and stops the radio </summary>
    /// <param name="loss"> Why the adapter was lost, which a scan that did not run meanwhile learns here; null ends the scans normally </param>
    public async Task DisposeAsync(BleException? loss)
    {
        CloseAdmission();
        await _commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ItemQueue<IGapAdvertisement>[] listeners;
            lock (_lock)
            {
                listeners = _listeners;
                _listeners = [];
                _run = null;
            }
            foreach (ItemQueue<IGapAdvertisement> listener in listeners)
                listener.Complete(loss);
            await TryStopRadioAsync().ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    private async Task StartRunAsync(
        RadioRun run,
        ItemQueue<IGapAdvertisement> listener,
        CancellationToken cancellationToken
    )
    {
        var isStarted = false;
        try
        {
            // A stop that failed earlier is retried first, so the driver never starts twice
            await StopRadioAsync().ConfigureAwait(false);
            await StartRadioAsync(Parameters, run, cancellationToken).ConfigureAwait(false);
            isStarted = true;
            _logger.LogScanStarted(Parameters.ScanType);
        }
        catch
        {
            lock (_lock)
            {
                if (ReferenceEquals(_run, run))
                    _run = null;
                _listeners = Without(_listeners, listener);
            }
            // No scan is left that would stop it
            if (isStarted)
                await TryStopRadioAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartRadioAsync(BleScanParameters parameters, RadioRun run, CancellationToken cancellationToken)
    {
        _radioMayScan = true;
        await _driver.StartScanAsync(parameters, run, cancellationToken).ConfigureAwait(false);
    }

    /// <summary> Restarts the radio with other settings for the running scans; only called under <see cref="_commands"/> </summary>
    /// <returns> Whether the scans go on; not when the radio failed meanwhile, which ended them </returns>
    private async Task<bool> RestartRadioAsync(BleScanParameters parameters)
    {
        await StopRadioAsync().ConfigureAwait(false);
        var run = new RadioRun(this);
        bool isScanning;
        lock (_lock)
        {
            isScanning = _run is not null;
            // Reports and failures of the old run are ignored from here on
            if (isScanning)
                _run = run;
        }
        if (isScanning)
            await StartRadioAsync(parameters, run, CancellationToken.None).ConfigureAwait(false);
        Parameters = parameters;
        return isScanning;
    }

    /// <summary> The radio did not take new settings: the scans go on with the earlier ones, or end with the error when that fails too </summary>
    private async Task GoOnWithAsync(BleScanParameters previous, BleScanParameters refused, Exception refusal)
    {
        Parameters = previous;
        bool goesOn;
        try
        {
            goesOn = await RestartRadioAsync(previous).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            lock (_lock)
                _run = null;
            FailListeners(e);
            // The scans end with the second failure, so the log says why they had to restart
            _logger.LogScanFailed(refusal);
            return;
        }
        if (goesOn)
        {
            _logger.LogScanStarted(previous.ScanType);
            _logger.LogScanSettingsRefused(refused, previous, refusal);
        }
        else
        {
            _logger.LogScanFailed(refusal);
        }
    }

    /// <summary> Stops the radio if it may still scan; only called under <see cref="_commands"/> </summary>
    private async Task StopRadioAsync()
    {
        if (!_radioMayScan)
            return;
        await _driver.StopScanAsync(CancellationToken.None).ConfigureAwait(false);
        _radioMayScan = false;
        _logger.LogScanStopped();
    }

    /// <summary> Stops the radio after its scans ended, which they did either way; a failure is only logged </summary>
    /// <returns> Why the radio may still scan, so the next start stops it first; null once it stopped </returns>
    private async Task<Exception?> TryStopRadioAsync()
    {
        try
        {
            await StopRadioAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception e)
        {
            _logger.LogScanStopFailed(e);
            return e;
        }
    }

    private void Deliver(RadioRun run, IGapAdvertisement advertisement)
    {
        ItemQueue<IGapAdvertisement>[] listeners;
        lock (_lock)
        {
            if (!ReferenceEquals(_run, run))
                return;
            listeners = _listeners;
        }
        foreach (ItemQueue<IGapAdvertisement> listener in listeners)
        {
            if (listener.TryWrite(advertisement))
                continue;
            lock (_lock)
                _listeners = Without(_listeners, listener);
        }
    }

    private void Fail(RadioRun run, Exception error)
    {
        ItemQueue<IGapAdvertisement>[] listeners;
        lock (_lock)
        {
            if (!ReferenceEquals(_run, run))
                return;
            _run = null;
            // In the same step as the check: once the lock is released, a new scan may start a new run
            listeners = _listeners;
            _listeners = [];
        }
        foreach (ItemQueue<IGapAdvertisement> listener in listeners)
            listener.Complete(error);
    }

    /// <summary> Ends every scan with the error; only called under <see cref="_commands"/>, so no scan joins meanwhile </summary>
    private void FailListeners(Exception error)
    {
        ItemQueue<IGapAdvertisement>[] listeners;
        lock (_lock)
        {
            listeners = _listeners;
            _listeners = [];
        }
        foreach (ItemQueue<IGapAdvertisement> listener in listeners)
            listener.Complete(error);
    }

    private static ItemQueue<IGapAdvertisement>[] Without(
        ItemQueue<IGapAdvertisement>[] listeners,
        ItemQueue<IGapAdvertisement> listener
    ) => Array.IndexOf(listeners, listener) < 0 ? listeners : [.. listeners.Where(l => !ReferenceEquals(l, listener))];

    /// <summary> The sink of one radio run. Calls of a run that was stopped or replaced are ignored </summary>
    private sealed class RadioRun(ScanCoordinator coordinator) : IScanSink
    {
        private readonly ScanCoordinator _coordinator = coordinator;

        public void OnReport(IGapAdvertisement advertisement) => _coordinator.Deliver(this, advertisement);

        public void OnFailed(BleException error) => _coordinator.Fail(this, error);
    }
}
