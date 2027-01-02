using Darp.Ble.Backends;
using Darp.Ble.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Gap;

/// <summary> The broadcaster role of an adapter: advertises with advertising sets </summary>
public sealed class BleBroadcaster
{
    private readonly IBroadcasterDriver _driver;
    private readonly TimeProvider _timeProvider;
    private readonly DiagnosticsSettings _diagnostics;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly List<AdvertisingSet> _sets = [];

    // Disposal waits for every creation it admitted
    private readonly OperationTracker _creations = new();

    internal BleBroadcaster(
        BleAdapter adapter,
        IBroadcasterDriver driver,
        TimeProvider timeProvider,
        DiagnosticsSettings diagnostics,
        ILogger logger
    )
    {
        Adapter = adapter;
        _driver = driver;
        _timeProvider = timeProvider;
        _diagnostics = diagnostics;
        _logger = logger;
    }

    /// <summary> The adapter this broadcaster belongs to </summary>
    public BleAdapter Adapter { get; }

    /// <summary> Creates a stopped advertising set; start it with <see cref="AdvertisingSet.StartAsync"/> </summary>
    /// <param name="parameters"> How the set advertises </param>
    /// <param name="data"> The advertising data; empty when null </param>
    /// <param name="scanResponseData"> The scan response data, if the set has one </param>
    /// <param name="cancellationToken"> Cancels creating </param>
    /// <returns> The set. Disposing it stops and removes it; disposing the adapter disposes it too </returns>
    /// <exception cref="ArgumentOutOfRangeException"> An interval is shorter than 20 ms or longer than 10485.759375 s; or the data are too long, more than 31 bytes for a legacy type of advertising </exception>
    /// <exception cref="ArgumentException"> The maximum interval is shorter than the minimum </exception>
    /// <exception cref="BleException"> The backend did not create the set, e.g. because it could not stop an earlier one that was disposed; or the adapter is lost </exception>
    public Task<AdvertisingSet> CreateAdvertisingSetAsync(
        AdvertisingParameters parameters,
        AdvertisingData? data = null,
        AdvertisingData? scanResponseData = null,
        CancellationToken cancellationToken = default
    ) => CreateCoreAsync(parameters, data, scanResponseData, autoRestart: false, cancellationToken);

    private async Task<AdvertisingSet> CreateCoreAsync(
        AdvertisingParameters parameters,
        AdvertisingData? data,
        AdvertisingData? scanResponseData,
        bool autoRestart,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate(nameof(parameters));
        parameters.ValidateData(data, nameof(data));
        parameters.ValidateData(scanResponseData, nameof(scanResponseData));
        data ??= AdvertisingData.Empty;
        _creations.Enter(typeof(BleBroadcaster), Adapter);
        try
        {
            var events = new AdvertisingSetEvents();
            IAdvertisingSetDriver setDriver = await _driver
                .CreateAdvertisingSetAsync(parameters, data, scanResponseData, events, cancellationToken)
                .ConfigureAwait(false);
            var set = new AdvertisingSet(
                this,
                setDriver,
                parameters,
                data,
                scanResponseData,
                autoRestart,
                _timeProvider,
                _diagnostics,
                _logger
            );
            events.Attach(set);
            bool closed;
            lock (_lock)
            {
                closed = _creations.IsClosed;
                if (!closed)
                    _sets.Add(set);
            }
            if (closed)
            {
                // The adapter closed while the set was being created; release it before disposal continues
                await set.DisposeAsync().ConfigureAwait(false);
                throw Adapter.NotAdmitted(typeof(BleBroadcaster));
            }
            return set;
        }
        finally
        {
            _creations.Exit();
        }
    }

    /// <summary> Creates an advertising set and starts it </summary>
    /// <param name="data"> The advertising data </param>
    /// <param name="interval"> How often the set advertises </param>
    /// <param name="type"> The type of the advertising events </param>
    /// <param name="scanResponseData"> The scan response data, if the set has one </param>
    /// <param name="autoRestart"> Whether the set starts again once no central is connected any more.
    /// A connection always stops the set it came through. A restart that fails is logged and tried again every 5 seconds
    /// while no central is connected, until the set is stopped </param>
    /// <param name="cancellationToken"> Cancels creating and starting </param>
    /// <returns> The advertising set. Disposing it stops advertising </returns>
    /// <exception cref="ArgumentOutOfRangeException"> The interval is shorter than 20 ms or longer than 10485.759375 s; or the data are too long, more than 31 bytes for a legacy type of advertising </exception>
    /// <exception cref="BleException"> The backend did not create or start the set, or the adapter is lost </exception>
    public async Task<AdvertisingSet> StartAdvertisingAsync(
        AdvertisingData data,
        TimeSpan interval,
        BleEventType type = BleEventType.AdvInd,
        AdvertisingData? scanResponseData = null,
        bool autoRestart = false,
        CancellationToken cancellationToken = default
    )
    {
        var parameters = new AdvertisingParameters
        {
            Type = type,
            MinPrimaryAdvertisingInterval = interval,
            MaxPrimaryAdvertisingInterval = interval,
        };
        AdvertisingSet set = await CreateCoreAsync(parameters, data, scanResponseData, autoRestart, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await set.StartAsync(cancellationToken).ConfigureAwait(false);
            return set;
        }
        catch
        {
            await set.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal void Remove(AdvertisingSet set)
    {
        lock (_lock)
            _sets.Remove(set);
    }

    /// <summary> A central left; called on the driver's thread </summary>
    internal void OnCentralLeft()
    {
        AdvertisingSet[] sets;
        lock (_lock)
            sets = [.. _sets];
        foreach (AdvertisingSet set in sets)
            set.BeginRestart();
    }

    /// <summary> Closes admission so no set can be created any more </summary>
    internal void CloseAdmission()
    {
        _creations.Close();
        AdvertisingSet[] sets;
        lock (_lock)
            sets = [.. _sets];
        foreach (AdvertisingSet set in sets)
            set.CloseAdmission();
    }

    /// <summary> Closes admission and disposes every set, then waits until the creations in flight returned </summary>
    internal async Task DisposeAsync()
    {
        _creations.Close();
        // All there are: a creation in flight adds no set any more, but disposes its own
        AdvertisingSet[] sets;
        lock (_lock)
            sets = [.. _sets];
        // At once: each set and each creation would wait its own timeout for a controller that does not answer
        await Task.WhenAll(sets.Select(set => set.DisposeAsync().AsTask()).Append(_creations.CloseAndWaitAsync()))
            .ConfigureAwait(false);
    }
}
