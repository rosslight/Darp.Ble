using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;

namespace Darp.Ble.Mock.Connections;

/// <summary> Accepts connections from mock centrals in the same air </summary>
internal sealed class MockPeripheralDriver(bool includeGattService) : IPeripheralDriver
{
    /// <summary> Whether centrals find the GATT service </summary>
    public bool IncludeGattService { get; } = includeGattService;

    // Set once by the core before the adapter is handed out
    private IGattServerSink? _sink;

    // Guards the fields below: centrals in the air connect while the app adds services
    private readonly Lock _lock = new();
    private GattServiceDefinition[] _services = [];
    private (string DeviceName, AppearanceValues Appearance) _identity = ("Darp.Ble", AppearanceValues.Unknown);

    /// <summary> What centrals read from the GAP service </summary>
    public (string DeviceName, AppearanceValues Appearance) Identity
    {
        get
        {
            lock (_lock)
                return _identity;
        }
    }

    /// <summary> The added services, in order </summary>
    public IReadOnlyList<GattServiceDefinition> Services
    {
        get
        {
            lock (_lock)
                return _services;
        }
    }

    public void Attach(IGattServerSink sink) => _sink = sink;

    /// <summary> A central in the air connects to one of this adapter's advertising sets </summary>
    public MockLink Accept(MockCentralDriver central, IConnectionSink centralSink)
    {
        IGattServerSink sink = _sink ?? throw new InvalidOperationException("The core did not attach the peripheral");
        var link = new MockLink(central, centralSink, this, sink);
        sink.OnCentralConnected(link.Peripheral);
        return link;
    }

    public Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken)
    {
        if (IncludeGattService && service.Uuid == BleUuid.FromUInt16(0x1801))
            throw new InvalidOperationException(
                "The mock serves the GATT service itself; leave it out with includeGattService: false to add one of your own"
            );
        lock (_lock)
            _services = [.. _services, service];
        return Task.CompletedTask;
    }

    public void SetGapIdentity(string deviceName, AppearanceValues appearance)
    {
        lock (_lock)
            _identity = (deviceName, appearance);
    }
}
