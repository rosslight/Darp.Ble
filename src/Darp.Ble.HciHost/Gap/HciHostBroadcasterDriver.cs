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
    private readonly int _numberOfSets;

    // The sets of the app, by handle. Assumes that the controller stops and removes a set when asked. One it keeps is not
    // tracked: the next set takes over its handle, and while the old one advertises the controller refuses to create that
    private readonly Dictionary<byte, HciHostAdvertisingSetDriver> _sets = [];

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
        BleEventType type = parameters.Type;
        HciHostAdvertisingSetDriver.CheckLength(data, type, _maxDataLength, nameof(data));
        if (scanResponseData is not null)
            HciHostAdvertisingSetDriver.CheckLength(scanResponseData, type, _maxDataLength, nameof(scanResponseData));
        HciHostAdvertisingSetDriver set = AddSet(sink);
        try
        {
            await set.SetParametersAsync(parameters, cancellationToken).ConfigureAwait(false);
            await set.SetRandomAddressAsync(_adapterAddress(), cancellationToken).ConfigureAwait(false);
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
                _logger.LogAdvertisingSetCleanupFailed(set.Handle, _device.Settings.Exception(e));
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
            var set = new HciHostAdvertisingSetDriver(_device, handle, _maxDataLength, sink, FreeHandle);
            _sets[handle] = set;
            return set;
        }
    }

    private void FreeHandle(byte handle)
    {
        lock (_lock)
            _sets.Remove(handle);
    }

    [MessageSink]
    private void OnAdvertisingSetTerminated(HciLeAdvertisingSetTerminatedEvent hciEvent)
    {
        HciHostAdvertisingSetDriver? set;
        lock (_lock)
            set = _sets.GetValueOrDefault(hciEvent.AdvertisingHandle);
        // Assumes that the controller sends this for every connection through a set, before the link ends: without it the core
        // takes the set for advertising, and does not start it again
        if (hciEvent.Status is HciCommandStatus.Success)
            set?.OnStoppedByConnection();
        else
            set?.OnFailed(HciCommands.Failed(hciEvent.Status, "keep advertising"));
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
