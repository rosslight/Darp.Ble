using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Gap;

/// <summary> Creates advertising sets on the controller's advertising handles </summary>
internal sealed partial class HciHostBroadcasterDriver : IBroadcasterDriver, IAsyncDisposable
{
    // One command carries at most 251 bytes; longer data would need fragments, which no app uses
    private const int MaxDataPerCommand = 251;

    private readonly HciDevice _device;
    private readonly int _maxDataLength;
    private readonly Func<BleAddress> _adapterAddress;
    private readonly ILogger _logger;
    private readonly IDisposable _subscription;

    // Guards the fields below: the app creates and removes sets while the read loop reports what became of them
    private readonly Lock _lock = new();
    private readonly int _numberOfSets;

    // The sets the controller may hold, by handle. A handle is free once the controller removed its set
    private readonly Dictionary<byte, HciHostAdvertisingSetDriver> _sets = [];

    // Those of the sets above the app is done with, but the controller did not remove. They may still advertise, so
    // removing them is tried again before the next set is created and when the adapter closes
    private readonly List<HciHostAdvertisingSetDriver> _leftovers = [];

    // The controller reports a link and the end of the set it came through as two events, in either order, and the
    // second one may come after the link is down again. The first one waits here for the second, by connection handle.
    // A set that was removed meanwhile waits as null, so its link is not taken for the link of another set
    private readonly Dictionary<ushort, (ICentralConnectionDriver Link, int LastRun, bool IsUp)> _linksWithoutSet = [];
    private readonly Dictionary<ushort, (HciHostAdvertisingSetDriver? Set, byte Handle, int Run)> _setsWithoutLink = [];

    // The advertising handle of the set end that was taken for a link, by connection handle, while that link is up
    private readonly Dictionary<ushort, byte> _takenEnds = [];

    // Numbers the runs of all sets in the order they started. A link came through a run that started before it
    private int _lastRun;

    public HciHostBroadcasterDriver(
        HciDevice device,
        int maxDataLength,
        int numberOfSets,
        Func<BleAddress> adapterAddress,
        ILogger logger
    )
    {
        _device = device;
        _maxDataLength = Math.Min(maxDataLength, MaxDataPerCommand);
        _numberOfSets = numberOfSets;
        _adapterAddress = adapterAddress;
        _logger = logger;
        _subscription = device.Host.Subscribe(this);
        device.Host.TransportFailed += OnTransportFailed;
    }

    public async Task<IAdvertisingSetDriver> CreateAdvertisingSetAsync(
        AdvertisingParameters parameters,
        AdvertisingData data,
        AdvertisingData? scanResponseData,
        IAdvertisingSetSink sink,
        CancellationToken cancellationToken
    )
    {
        HciHostAdvertisingSetDriver.CheckLength(data, _maxDataLength, nameof(data));
        if (scanResponseData is not null)
            HciHostAdvertisingSetDriver.CheckLength(scanResponseData, _maxDataLength, nameof(scanResponseData));
        await RemoveLeftoversAsync(cancellationToken).ConfigureAwait(false);
        HciHostAdvertisingSetDriver set = AddSet(sink);
        try
        {
            await set.CreateAsync(parameters, _adapterAddress(), cancellationToken).ConfigureAwait(false);
            if (data.Count > 0)
                await set.SetDataAsync(data, cancellationToken).ConfigureAwait(false);
            if (scanResponseData is not null)
                await set.SetScanResponseDataAsync(scanResponseData, cancellationToken).ConfigureAwait(false);
            return set;
        }
        catch
        {
            try
            {
                await set.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // The caller needs to know why creating failed
                _logger.LogAdvertisingSetCleanupFailed(set.Handle, e);
            }
            throw;
        }
    }

    /// <summary> Adds a set on a free handle; the controller does not know it yet </summary>
    private HciHostAdvertisingSetDriver AddSet(IAdvertisingSetSink sink)
    {
        lock (_lock)
        {
            byte handle = 0;
            while (_sets.ContainsKey(handle))
                handle++;
            if (handle >= _numberOfSets)
                throw new BleException($"All {_numberOfSets} advertising sets of the controller are in use");
            var set = new HciHostAdvertisingSetDriver(
                _device,
                handle,
                _maxDataLength,
                sink,
                NextRun,
                RemoveAsync,
                _logger
            );
            _sets[handle] = set;
            return set;
        }
    }

    private int NextRun()
    {
        lock (_lock)
            return ++_lastRun;
    }

    /// <summary> Removes a set the app is done with; while the controller may still hold it, it keeps its handle </summary>
    private async Task RemoveAsync(HciHostAdvertisingSetDriver set, CancellationToken cancellationToken)
    {
        try
        {
            await set.RemoveFromControllerAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
                _leftovers.Add(set);
            throw;
        }
        lock (_lock)
            _sets.Remove(set.Handle);
    }

    /// <summary> Tries again to remove the sets the controller did not remove; a failure is only logged </summary>
    private async Task RemoveLeftoversAsync(CancellationToken cancellationToken)
    {
        HciHostAdvertisingSetDriver[] leftovers;
        lock (_lock)
        {
            // Taken, so creating another set meanwhile does not remove them too
            leftovers = [.. _leftovers];
            _leftovers.Clear();
        }
        // At once, so the caller does not wait for a timeout per set when the controller does not answer
        await Task.WhenAll(leftovers.Select(RemoveLeftoverAsync)).ConfigureAwait(false);

        async Task RemoveLeftoverAsync(HciHostAdvertisingSetDriver set)
        {
            try
            {
                await RemoveAsync(set, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up; the set stays a leftover
            }
            catch (Exception e)
            {
                _logger.LogLeftoverAdvertisingSetStays(set.Handle, e);
            }
        }
    }

    /// <summary> A central connected; called on the read loop once the core learned of it </summary>
    public void OnCentralConnected(ushort connectionHandle, ICentralConnectionDriver link)
    {
        (HciHostAdvertisingSetDriver? Set, byte Handle, int Run) ended;
        lock (_lock)
        {
            if (!_setsWithoutLink.Remove(connectionHandle, out ended))
            {
                _linksWithoutSet[connectionHandle] = (link, _lastRun, IsUp: true);
                return;
            }
            _takenEnds[connectionHandle] = ended.Handle;
        }
        ended.Set?.OnStoppedByConnection(link, ended.Run);
    }

    [MessageSink]
    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent hciEvent)
    {
        // With another status the link is still up
        if (hciEvent.Status is not HciCommandStatus.Success)
            return;
        ushort connectionHandle = hciEvent.ConnectionHandle;
        lock (_lock)
        {
            _takenEnds.Remove(connectionHandle);
            if (
                _linksWithoutSet.TryGetValue(
                    connectionHandle,
                    out (ICentralConnectionDriver Link, int LastRun, bool IsUp) waiting
                )
            )
            {
                _linksWithoutSet[connectionHandle] = waiting with { IsUp = false };
            }
        }
    }

    [MessageSink]
    private void OnAdvertisingSetTerminated(HciLeAdvertisingSetTerminatedEvent hciEvent)
    {
        HciHostAdvertisingSetDriver? set;
        if (hciEvent.Status is not HciCommandStatus.Success)
        {
            lock (_lock)
                set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
            set?.OnFailed(HciCommands.Failed(hciEvent.Status, "keep advertising"));
            return;
        }
        (ICentralConnectionDriver Link, int LastRun, bool IsUp) connected;
        lock (_lock)
        {
            // Reported twice. While the link is up, no other central can have its connection handle; kept, the second end
            // would be taken for the next link
            if (
                _takenEnds.TryGetValue(hciEvent.ConnectionHandle, out byte taken)
                && taken == hciEvent.AdvertisingHandle
            )
            {
                return;
            }
            set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
            if (!_linksWithoutSet.Remove(hciEvent.ConnectionHandle, out connected))
            {
                _setsWithoutLink[hciEvent.ConnectionHandle] = (set, hciEvent.AdvertisingHandle, set?.Run ?? 0);
                return;
            }
            if (connected.IsUp)
                _takenEnds[hciEvent.ConnectionHandle] = hciEvent.AdvertisingHandle;
        }
        set?.OnStoppedByConnection(connected.Link, connected.LastRun);
    }

    private void OnTransportFailed(object? sender, HciTransportFailedEventArgs args)
    {
        HciHostAdvertisingSetDriver[] sets;
        lock (_lock)
            sets = [.. _sets.Values];
        foreach (HciHostAdvertisingSetDriver set in sets)
            set.OnTransportFailed(args.Exception);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await RemoveLeftoversAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _device.Host.TransportFailed -= OnTransportFailed;
            _subscription.Dispose();
        }
    }
}
