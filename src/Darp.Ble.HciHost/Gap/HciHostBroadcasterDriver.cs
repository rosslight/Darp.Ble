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
    // The end of a set that was removed meanwhile waits as null, so its link is not taken for the link of another set
    private readonly Dictionary<ushort, WaitingLink> _linksWithoutSet = [];
    private readonly Dictionary<ushort, HciHostAdvertisingSetDriver.Run?> _endsWithoutLink = [];

    // The connection handles whose last link has its set end, and whether another end with the handle is a repeated one for
    // sure, as it is while that link is up. Afterwards it may be one, or belong to the next link with the handle, so the
    // handle is remembered until that link is reported
    private readonly Dictionary<ushort, bool> _linksWithSet = [];

    // Numbers the runs of all sets in the order the controller started them. A link came through a run that started before it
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
        CancellationToken cancellationToken
    )
    {
        HciHostAdvertisingSetDriver.CheckLength(data, _maxDataLength, nameof(data));
        if (scanResponseData is not null)
            HciHostAdvertisingSetDriver.CheckLength(scanResponseData, _maxDataLength, nameof(scanResponseData));
        await RemoveLeftoversAsync(cancellationToken).ConfigureAwait(false);
        HciHostAdvertisingSetDriver set = AddSet();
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
    private HciHostAdvertisingSetDriver AddSet()
    {
        lock (_lock)
        {
            byte handle = 0;
            while (_sets.ContainsKey(handle))
                handle++;
            if (handle >= _numberOfSets)
                throw new BleException($"All {_numberOfSets} advertising sets of the controller are in use");
            var set = new HciHostAdvertisingSetDriver(_device, handle, _maxDataLength, NextRun, RemoveAsync, _logger);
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
        HciHostAdvertisingSetDriver.Run? ended;
        lock (_lock)
        {
            bool mayBeRepeated = _linksWithSet.Remove(connectionHandle);
            bool hasEnd = _endsWithoutLink.Remove(connectionHandle, out ended);
            // The end that waited may be a repeated one of the last link, or this link was reported late. When its run
            // ended already or the set started again since, that matters: the end of this link may still come
            bool isUnsure =
                hasEnd && (ended is { HasEnded: true } || (mayBeRepeated && ended is not { IsLatest: true }));
            if (hasEnd)
                _linksWithSet[connectionHandle] = !isUnsure;
            if (!hasEnd || isUnsure)
                _linksWithoutSet[connectionHandle] = new WaitingLink(link, _lastRun, IsUp: true, MayHaveSet: isUnsure);
        }
        ended?.OnStoppedByConnection(link);
    }

    [MessageSink]
    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent hciEvent)
    {
        // With another status the link is still up
        if (hciEvent.Status is not HciCommandStatus.Success)
            return;
        ushort handle = hciEvent.ConnectionHandle;
        lock (_lock)
        {
            if (_linksWithSet.ContainsKey(handle))
                _linksWithSet[handle] = false;
            if (_linksWithoutSet.TryGetValue(handle, out WaitingLink? waiting))
                _linksWithoutSet[handle] = waiting with { IsUp = false };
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
        WaitingLink? connected;
        HciHostAdvertisingSetDriver.Run? run;
        lock (_lock)
        {
            if (_linksWithSet.GetValueOrDefault(hciEvent.ConnectionHandle))
                return;
            set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
            connected = _linksWithoutSet.GetValueOrDefault(hciEvent.ConnectionHandle);
            run = set?.FindEndedRun(connected?.LastRun);
            // The run of the link that waits is over, so its end was counted for another link, or may have been. This one
            // belongs to the next link with the handle
            bool isForNextLink =
                set is not null
                && connected is { IsUp: false }
                && (run is null or { HasEnded: true } || (connected.MayHaveSet && !run.IsLatest));
            if (isForNextLink)
            {
                _linksWithoutSet.Remove(hciEvent.ConnectionHandle);
                _linksWithSet[hciEvent.ConnectionHandle] = false;
                connected = null;
                run = set?.FindEndedRun(lastRun: null);
            }
            if (connected is null)
            {
                _endsWithoutLink[hciEvent.ConnectionHandle] = run;
                return;
            }
            // Either a repeated end, and the link came through another set, or the end of this link, and an earlier one
            // was counted for its run
            if (run is { HasEnded: true } && connected.IsUp)
            {
                _linksWithoutSet[hciEvent.ConnectionHandle] = connected with { MayHaveSet = true };
                return;
            }
            _linksWithoutSet.Remove(hciEvent.ConnectionHandle);
            _linksWithSet[hciEvent.ConnectionHandle] = connected.IsUp;
        }
        run?.OnStoppedByConnection(connected.Link);
    }

    /// <summary> A link whose set end was not reported yet </summary>
    /// <param name="Link"> The link </param>
    /// <param name="LastRun"> The last run it can have come through </param>
    /// <param name="IsUp"> Whether it is still up </param>
    /// <param name="MayHaveSet"> Whether an end was reported that may be the one of this link </param>
    private sealed record WaitingLink(ICentralConnectionDriver Link, int LastRun, bool IsUp, bool MayHaveSet);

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
