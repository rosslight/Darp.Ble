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
    private readonly Dictionary<ushort, SetEnd> _setsWithoutLink = [];

    // The advertising handle of the set end that was taken for a link, by connection handle, until the link is down. Only
    // an end of the latest run of a set that was not removed since: a second one is then a repeated one, unless the
    // disconnection is not reported. Then it is the one for the next link, so it is kept until either comes
    private readonly Dictionary<ushort, (byte Handle, SetEnd? Second)> _takenEnds = [];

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
        SetEnd ended;
        lock (_lock)
        {
            bool hasEnded = _setsWithoutLink.Remove(connectionHandle, out ended);
            if (
                _takenEnds.Remove(connectionHandle, out (byte Handle, SetEnd? Second) taken)
                && taken.Second is { } second
            )
            {
                // It came after the one that waits, which would have cleared it
                hasEnded = true;
                ended = second;
            }
            if (!hasEnded)
            {
                _linksWithoutSet[connectionHandle] = (link, _lastRun, IsUp: true);
                return;
            }
            // An end of an earlier run, or of a set that was removed, may be a repeated one. The one for this link may
            // still come, also from a new set on the same advertising handle
            if (ended.Set?.Run == ended.Run && _sets.GetValueOrDefault(ended.Handle) == ended.Set)
                _takenEnds[connectionHandle] = (ended.Handle, Second: null);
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
            set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
            var ended = new SetEnd(set, hciEvent.AdvertisingHandle, set?.Run ?? 0);
            bool isTaken = _takenEnds.TryGetValue(hciEvent.ConnectionHandle, out (byte Handle, SetEnd? Second) taken);
            if (isTaken && taken.Handle == ended.Handle)
            {
                _takenEnds[hciEvent.ConnectionHandle] = (taken.Handle, ended);
                return;
            }
            if (!_linksWithoutSet.Remove(hciEvent.ConnectionHandle, out connected))
            {
                _setsWithoutLink[hciEvent.ConnectionHandle] = ended;
                // The next link takes the latest end
                if (isTaken)
                    _takenEnds[hciEvent.ConnectionHandle] = (taken.Handle, Second: null);
                return;
            }
            // Not for a link that is down: its disconnection may be reported twice, which would then drop the end for
            // the next link
            if (connected.IsUp)
                _takenEnds[hciEvent.ConnectionHandle] = (ended.Handle, Second: null);
        }
        set?.OnStoppedByConnection(connected.Link, connected.LastRun);
    }

    /// <summary> The controller reported that a central stopped a set </summary>
    /// <param name="Set"> The set; null when it was removed meanwhile </param>
    /// <param name="Handle"> The advertising handle </param>
    /// <param name="Run"> The latest run of the set at that time </param>
    private readonly record struct SetEnd(HciHostAdvertisingSetDriver? Set, byte Handle, int Run);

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
