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
internal sealed partial class HciHostBroadcasterDriver : IBroadcasterDriver, IDisposable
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
    private readonly bool[] _handlesInUse;
    private readonly Dictionary<byte, HciHostAdvertisingSetDriver> _sets = [];

    // The controller reports a link and the end of the set it came through as two events, in either order, and the
    // second one may come after the link is down again. The first one waits here for the second, by connection handle.
    // A set that was removed meanwhile waits as null, so its link is not taken for the link of another set
    private readonly Dictionary<ushort, (ICentralConnectionDriver Link, int LastRun)> _linksWithoutSet = [];
    private readonly Dictionary<ushort, (HciHostAdvertisingSetDriver? Set, int Run)> _setsWithoutLink = [];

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
        _handlesInUse = new bool[numberOfSets];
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
        byte handle = TakeHandle();
        var set = new HciHostAdvertisingSetDriver(_device, handle, _maxDataLength, sink, NextRun, () =>
            Release(handle)
        );
        lock (_lock)
            _sets[handle] = set;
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
                _logger.LogAdvertisingSetCleanupFailed(handle, e);
            }
            throw;
        }
    }

    private byte TakeHandle()
    {
        lock (_lock)
        {
            int handle = Array.IndexOf(_handlesInUse, false);
            if (handle < 0)
                throw new BleException($"All {_handlesInUse.Length} advertising sets of the controller are in use");
            _handlesInUse[handle] = true;
            return (byte)handle;
        }
    }

    private int NextRun()
    {
        lock (_lock)
            return ++_lastRun;
    }

    private void Release(byte handle)
    {
        lock (_lock)
        {
            _handlesInUse[handle] = false;
            _sets.Remove(handle);
        }
    }

    /// <summary> A central connected; called on the read loop once the core learned of it </summary>
    public void OnCentralConnected(ushort connectionHandle, ICentralConnectionDriver link)
    {
        (HciHostAdvertisingSetDriver? Set, int Run) ended;
        lock (_lock)
        {
            if (!_setsWithoutLink.Remove(connectionHandle, out ended))
            {
                _linksWithoutSet[connectionHandle] = (link, _lastRun);
                return;
            }
        }
        // The app may have stopped and started the set since; the new run goes on
        if (ended.Set is { } set && set.Run == ended.Run)
            set.Sink.OnStoppedByConnection(link);
    }

    [MessageSink]
    private void OnAdvertisingSetTerminated(HciLeAdvertisingSetTerminatedEvent hciEvent)
    {
        HciHostAdvertisingSetDriver? set;
        if (hciEvent.Status is not HciCommandStatus.Success)
        {
            lock (_lock)
                set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
            set?.Sink.OnFailed(HciCommands.Failed(hciEvent.Status, "keep advertising"));
            return;
        }
        (ICentralConnectionDriver Link, int LastRun) connected;
        lock (_lock)
        {
            set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
            if (!_linksWithoutSet.Remove(hciEvent.ConnectionHandle, out connected))
            {
                _setsWithoutLink[hciEvent.ConnectionHandle] = (set, set?.Run ?? 0);
                return;
            }
        }
        // The app may have stopped and started the set since the link came up; the new run goes on
        if (set is not null && set.Run <= connected.LastRun)
            set.Sink.OnStoppedByConnection(connected.Link);
    }

    private void OnTransportFailed(object? sender, HciTransportFailedEventArgs args)
    {
        HciHostAdvertisingSetDriver[] sets;
        lock (_lock)
            sets = [.. _sets.Values];
        foreach (HciHostAdvertisingSetDriver set in sets)
            set.OnTransportFailed(args.Exception);
    }

    public void Dispose()
    {
        _device.Host.TransportFailed -= OnTransportFailed;
        _subscription.Dispose();
    }
}
