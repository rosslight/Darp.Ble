using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Mock.Connections;
using Darp.Ble.Mock.Gap;

namespace Darp.Ble.Mock;

/// <summary> The radio space of one opened mock adapter and its peripherals: advertising reaches every other adapter that scans </summary>
internal sealed class MockAir(TimeProvider timeProvider, Func<TxPowerLevel, Rssi> txPowerToRssi)
{
    private readonly Func<TxPowerLevel, Rssi> _txPowerToRssi = txPowerToRssi;
    private readonly Lock _lock = new();
    private MockScan[] _scans = [];
    private readonly List<MockAdvertisingSetDriver> _advertising = [];

    // The links between two adapters, from the connect on
    private readonly List<MockLink> _links = [];

    public TimeProvider TimeProvider { get; } = timeProvider;

    public void StartListening(MockScan scan)
    {
        lock (_lock)
            _scans = [.. _scans, scan];
    }

    public void StopListening(MockAdapterDriver adapter)
    {
        lock (_lock)
            _scans = [.. _scans.Where(scan => !ReferenceEquals(scan.Adapter, adapter))];
    }

    public void StartAdvertising(MockAdvertisingSetDriver set)
    {
        lock (_lock)
            _advertising.Add(set);
    }

    public void StopAdvertising(MockAdvertisingSetDriver set)
    {
        lock (_lock)
            _advertising.Remove(set);
    }

    /// <summary> The links that are up, and those that went down since the last one was added </summary>
    public MockLink[] Links
    {
        get
        {
            lock (_lock)
                return [.. _links];
        }
    }

    public void Add(MockLink link)
    {
        lock (_lock)
        {
            _links.RemoveAll(other => other.IsDown);
            _links.Add(link);
        }
    }

    /// <summary> Finds a set that advertises connectable with this address, from another adapter in range than the central's </summary>
    /// <returns> The set, or null also when the central is out of range </returns>
    public MockAdvertisingSetDriver? FindConnectable(MockAdapterDriver central, BleAddress address)
    {
        if (!central.IsInRange)
            return null;
        MockAdvertisingSetDriver[] advertising;
        lock (_lock)
            advertising = [.. _advertising];
        // Outside the air's lock: a set takes its own lock and may register with the air while holding it
        return Array.Find(advertising, set =>
            !ReferenceEquals(set.Adapter, central)
            && set.Adapter.IsInRange
            // An address without its type, e.g. parsed from text, is looked up by its value
            && (
                set.RandomAddress == address
                || (address.Type is BleAddressType.NotAvailable && set.RandomAddress.Value == address.Value)
            )
            && set.Type.HasFlag(BleEventType.Connectable)
        );
    }

    /// <summary> Delivers one advertising event of a set to every listening adapter in range except the sender </summary>
    public void Transmit(MockAdapterDriver sender, MockAdvertisingState advertising)
    {
        if (!sender.IsInRange)
            return;
        MockScan[] scans;
        lock (_lock)
            scans = _scans;
        DateTimeOffset now = TimeProvider.GetUtcNow();
        Rssi rssi = _txPowerToRssi(advertising.Parameters.AdvertisingTxPower);
        foreach (MockScan scan in scans)
        {
            if (!ReferenceEquals(scan.Adapter, sender) && scan.Adapter.IsInRange)
                scan.Receive(advertising, now, rssi);
        }
    }
}
