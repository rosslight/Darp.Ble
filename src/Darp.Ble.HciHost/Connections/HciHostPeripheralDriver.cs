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

    // Called on the read loop with each link and its connection handle, once the core learned of it
    private readonly Action<ushort, HciHostCentralLink> _onLinkAnnounced;
    private readonly Lock _lock = new();
    private readonly Dictionary<ushort, HciHostCentralLink> _links = [];
    private readonly IDisposable _subscription;
    private IGattServerSink? _sink;
    private bool _transportFailed;

    public HciHostPeripheralDriver(
        HciDevice device,
        bool includeGattService,
        Action<ushort, HciHostCentralLink> onLinkAnnounced,
        ILogger logger
    )
    {
        _logger = logger;
        _device = device;
        _onLinkAnnounced = onLinkAnnounced;
        _database = new AttributeDatabase(includeGattService);
        _subscription = device.Host.Subscribe(this);
        device.Host.TransportFailed += OnTransportFailed;
    }

    public void Attach(IGattServerSink sink) => _sink = sink;

    public Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int lastHandle = _database.Add(service);
        HciHostCentralLink[] links;
        lock (_lock)
            links = [.. _links.Values.Where(link => link.IsAnnounced)];
        // Centrals that asked for it learn that the database changed
        foreach (HciHostCentralLink link in links)
            link.IndicateServiceChanged(lastHandle);
        return Task.CompletedTask;
    }

    public ValueTask NotifyAsync(
        ICentralConnectionDriver central,
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    ) => ((HciHostCentralLink)central).NotifyAsync(characteristic, value, cancellationToken);

    public void SetGapIdentity(string deviceName, AppearanceValues appearance) =>
        _database.Identity = (deviceName, appearance);

    // The core learns the end from Disconnection Complete, through OnCentralDisconnected
    public Task DisconnectAsync(ICentralConnectionDriver central, CancellationToken cancellationToken) =>
        ((HciHostCentralLink)central).DisconnectAsync().WaitAsync(cancellationToken);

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
        lock (_lock)
        {
            // A link that comes up after the transport failed has nobody to serve it
            if (_transportFailed)
            {
                link.Dispose();
                return;
            }
            _links[hciEvent.ConnectionHandle] = link;
        }
        sink.OnCentralConnected(link);
        _onLinkAnnounced(hciEvent.ConnectionHandle, link);
        // The link may have gone down while the core learned of it; that end is reported now, after its start
        DisconnectInfo? ended;
        lock (_lock)
        {
            link.IsAnnounced = true;
            ended = link.PendingEnd;
        }
        if (ended is not null)
            End(link, ended);
    }

    [MessageSink]
    private void OnDisconnectionComplete(HciDisconnectionCompleteEvent hciEvent)
    {
        // With another status the link is still up
        if (hciEvent.Status is not HciCommandStatus.Success)
            return;
        HciHostCentralLink? link;
        lock (_lock)
        {
#pragma warning disable CA2000 // End disposes the link
            if (!_links.Remove(hciEvent.ConnectionHandle, out link))
                return;
#pragma warning restore CA2000
            if (!link.IsAnnounced)
            {
                link.PendingEnd = link.ToInfo(hciEvent.Reason);
                return;
            }
        }
        End(link, link.ToInfo(hciEvent.Reason));
    }

    private void OnTransportFailed(object? sender, HciTransportFailedEventArgs args)
    {
        var info = new DisconnectInfo(DisconnectReason.TransportLost);
        HciHostCentralLink[] links;
        lock (_lock)
        {
            _transportFailed = true;
            // Links the core does not know yet end once it learned of them
            foreach (HciHostCentralLink pending in _links.Values.Where(link => !link.IsAnnounced))
                pending.PendingEnd = info;
            links = [.. _links.Values.Where(link => link.IsAnnounced)];
            _links.Clear();
        }
        foreach (HciHostCentralLink link in links)
            End(link, info);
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

    /// <summary> Also for a disconnect this adapter asked for: the core ends the central's connection here </summary>
    private void End(HciHostCentralLink link, DisconnectInfo info)
    {
        if (link.TimedOut)
            info = new DisconnectInfo(DisconnectReason.AttTimeout, info.NativeCode);
        if (!link.LinkDown(info))
            return;
        link.Dispose();
        _sink?.OnCentralDisconnected(link, info);
    }

    public void Dispose()
    {
        _device.Host.TransportFailed -= OnTransportFailed;
        _subscription.Dispose();
        HciHostCentralLink[] links;
        lock (_lock)
        {
            links = [.. _links.Values];
            _links.Clear();
        }
        // The controller did not take these down. The core let go of them, though handlers may still run: their ATT
        // timeouts must not disconnect them later
        foreach (HciHostCentralLink link in links)
        {
            link.LinkDown(new DisconnectInfo(DisconnectReason.LocalRequest));
            link.Dispose();
        }
    }
}
