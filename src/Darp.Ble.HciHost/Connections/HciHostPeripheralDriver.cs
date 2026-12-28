using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Gatt;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost.Connections;

/// <summary> The peripheral role: serves the attribute database to every central that connects </summary>
internal sealed partial class HciHostPeripheralDriver : IPeripheralDriver, IDisposable
{
    private readonly HciDevice _device;
    private readonly AttributeDatabase _database;
    private readonly ILogger _logger;

    private readonly Lock _lock = new();
    private readonly List<HciHostCentralLink> _links = [];
    private readonly IDisposable _subscription;
    private IGattServerSink? _sink;

    public HciHostPeripheralDriver(HciDevice device, bool includeGattService, ILogger logger)
    {
        _logger = logger;
        _device = device;
        _database = new AttributeDatabase(includeGattService);
        _subscription = device.Host.Subscribe(this);
    }

    public void Attach(IGattServerSink sink) => _sink = sink;

    public Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int lastHandle = _database.Add(service);
        HciHostCentralLink[] links;
        lock (_lock)
            links = [.. _links];
        // Centrals that asked for it learn that the database changed
        foreach (HciHostCentralLink link in links)
            link.IndicateServiceChanged(lastHandle);
        return Task.CompletedTask;
    }

    public void SetGapIdentity(string deviceName, AppearanceValues appearance) =>
        _database.Identity = (deviceName, appearance);

    [MessageSink]
    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event hciEvent)
    {
        if (
            hciEvent.Role is not HciLeConnectionRole.Peripheral
            || hciEvent.Status is not HciCommandStatus.Success
            || _sink is not { } sink
            || !_device.TryGetConnection(hciEvent.ConnectionHandle, out AclConnection? connection)
        )
        {
            return;
        }
        var address = new BleAddress(
            (BleAddressType)hciEvent.PeerAddressType,
            (Data.UInt48)hciEvent.PeerAddress.ToUInt64()
        );
        // On the read loop, so the link serves the central's first request
#pragma warning disable CA2000 // The driver owns the link until Disconnection Complete
        var link = new HciHostCentralLink(
            connection,
            address,
            _database,
            sink,
            _device.TimeProvider,
            OnTransactionTimeout,
            _logger
        );
#pragma warning restore CA2000
        connection.OnEnded = end => OnEnded(link, end);
        // The end of the link cannot come meanwhile: it is handled after this event
        sink.OnCentralConnected(link);
        lock (_lock)
            _links.Add(link);
    }

    /// <summary> Also for a disconnect this adapter asked for: the core ends the central's connection here </summary>
    private void OnEnded(HciHostCentralLink link, LinkEnd end)
    {
        lock (_lock)
            _links.Remove(link);
        DisconnectInfo info = link.ToInfo(end);
        link.Dispose();
        _sink?.OnCentralDisconnected(link, info);
    }

    // A request or an indication took longer than the ATT timeout, so ATT failed on the link, which goes down
    private void OnTransactionTimeout(HciHostCentralLink link) => _ = DisconnectTimedOutAsync(link);

    private static async Task DisconnectTimedOutAsync(HciHostCentralLink link)
    {
        try
        {
            await link.DisconnectAsync().ConfigureAwait(false);
        }
        catch (BleException)
        {
            // The controller did not take the link down; it lasts until the central or the app ends it
        }
    }

    public void Dispose()
    {
        _subscription.Dispose();
        HciHostCentralLink[] links;
        lock (_lock)
        {
            links = [.. _links];
            _links.Clear();
        }
        // The controller did not take these down. The core let go of them, though handlers may still run: their ATT
        // timeouts must not disconnect them later
        foreach (HciHostCentralLink link in links)
        {
            link.Connection.OnEnded = null;
            link.Dispose();
        }
    }
}
