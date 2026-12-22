using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.WinRT.Gatt;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;

namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// Hosting on Windows. Windows owns the GAP, GATT, Device Information and Scan Parameters services, so adding
/// those fails. Windows serves a service only while it advertises it, so added services are live while a connectable
/// advertising set runs. A central becomes known through its first request or subscription; Windows has no event for a
/// connection alone, and this app cannot take a central's link down, only end its own part. When the radio turns off and
/// on again, Windows advertises the services again by itself. Requests reach the core in the order Windows raises them;
/// Windows itself regularly swaps a write command and the read or write right behind it, and nothing it reports tells
/// </summary>
internal sealed class WinRTPeripheralDriver(Radio radio, ILogger logger) : IPeripheralDriver, IDisposable
{
    private static readonly HashSet<BleUuid> Reserved =
    [
        BleUuid.FromUInt16(0x1800),
        BleUuid.FromUInt16(0x1801),
        BleUuid.FromUInt16(0x180A),
        BleUuid.FromUInt16(0x1813),
    ];

    // The opcode and the attribute handle
    private const int NotificationHeaderLength = 3;

    private readonly Radio _radio = radio;
    private readonly Lock _lock = new();

    // Resolving and announcing a central, and ending it, happen under this lock: no callback sees a central the core
    // does not know yet or no longer knows
    private readonly Lock _announcing = new();

    // Services are added and advertised one change at a time, through their whole native calls
    private readonly SemaphoreSlim _adding = new(1, 1);

    // What Windows raises about the hosted services, handled one at a time in that order. So address lookups do not overlap
    // either: of several at once, Windows sometimes leaves one hanging for tens of seconds
    private readonly Channel<Func<Task>> _raised = Channel.CreateUnbounded<Func<Task>>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private readonly List<WinRTHostedService> _services = [];
    private readonly CentralSessions<GattSession, WinRTCentralLink> _sessions = new();
    private readonly SubscriptionSnapshots<GattCharacteristicDefinition, WinRTCentralLink> _subscriptions = new();

    // The sessions of each characteristic's current list, kept because Windows lists them again with every change: a
    // central that this app ended must not come back when another one subscribes, and only the same object tells
    private readonly Dictionary<GattCharacteristicDefinition, List<GattSession>> _subscribedSessions = [];
    private readonly Dictionary<string, BleAddress> _addresses = new(StringComparer.Ordinal);
    private IGattServerSink? _sink;
    private int _connectableSets;

    public ILogger Logger { get; } = logger;

    public IGattServerSink Sink =>
        _sink ?? throw new InvalidOperationException("The core did not attach the peripheral");

    public void Attach(IGattServerSink sink)
    {
        _sink = sink;
        _ = HandleRaisedAsync();
    }

    /// <summary> Queues what to do about an event Windows just raised, behind the earlier ones; false after disposal </summary>
    public bool Enqueue(Func<Task> handleAsync) => _raised.Writer.TryWrite(handleAsync);

    /// <summary>
    /// Ends once the driver is disposed and the queue is empty. Disposal does not wait for that, as a native call can take
    /// long
    /// </summary>
    private async Task HandleRaisedAsync()
    {
        await foreach (Func<Task> handleAsync in _raised.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await handleAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // The next ones are still handled; a central's request times out
                Logger.LogHostedRequestFailed(e);
            }
        }
    }

    public async Task AddServiceAsync(GattServiceDefinition service, CancellationToken cancellationToken)
    {
        if (Reserved.Contains(service.Uuid))
            throw new InvalidOperationException($"Windows serves the service {service.Uuid} itself");
        if (!service.IsPrimary)
            throw new NotSupportedException("Windows hosts primary services only");
        await _adding.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // An advertised service starts advertising at once, which waits silently while the radio is off
            if (_connectableSets > 0)
                WinRTRadio.ThrowIfOff(_radio);
            WinRTHostedService? hosted = await WinRTHostedService
                .CreateAsync(this, service, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                if (_connectableSets > 0)
                    await hosted.StartAdvertisingAsync(cancellationToken).ConfigureAwait(false);
                lock (_lock)
                    _services.Add(hosted);
                hosted = null;
            }
            finally
            {
                // Not added: nothing of it stays
                hosted?.Dispose();
            }
        }
        finally
        {
            _adding.Release();
        }
    }

    /// <summary> Whether any service is added; connectable advertising needs one </summary>
    public bool HasServices
    {
        get
        {
            lock (_lock)
                return _services.Count > 0;
        }
    }

    /// <summary>
    /// A connectable advertising set started or stopped: the services are advertised while one runs. The count changes
    /// only when starting succeeded; a failure stops the services it started
    /// </summary>
    public async Task SetAdvertisedAsync(bool advertised, CancellationToken cancellationToken)
    {
        await _adding.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (advertised)
                WinRTRadio.ThrowIfOff(_radio);
            int sets = Math.Max(0, _connectableSets + (advertised ? 1 : -1));
            WinRTHostedService[] services;
            lock (_lock)
                services = [.. _services];
            if (sets > 0 && _connectableSets == 0)
                await StartAdvertisingAsync(services, cancellationToken).ConfigureAwait(false);
            else if (sets == 0)
            {
                foreach (WinRTHostedService service in services)
                    service.StopAdvertising();
            }
            _connectableSets = sets;
        }
        finally
        {
            _adding.Release();
        }
    }

    private static async Task StartAdvertisingAsync(WinRTHostedService[] services, CancellationToken cancellationToken)
    {
        List<WinRTHostedService> started = [];
        try
        {
            foreach (WinRTHostedService service in services)
            {
                await service.StartAdvertisingAsync(cancellationToken).ConfigureAwait(false);
                started.Add(service);
            }
        }
        catch
        {
            foreach (WinRTHostedService service in started)
                service.StopAdvertising();
            throw;
        }
    }

    public async ValueTask NotifyAsync(
        ICentralConnectionDriver central,
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        var link = (WinRTCentralLink)central;
        cancellationToken.ThrowIfCancellationRequested();
        GattLocalCharacteristic? native;
        lock (_lock)
            native = _services
                .Select(service => service.Find(characteristic))
                .FirstOrDefault(found => found is not null);
        if (native is null || !_subscriptions.IsSubscribed(characteristic, link))
            return;
        // The client of this central right now; a session that closed is no longer listed
        GattSubscribedClient? client = native.SubscribedClients.FirstOrDefault(c =>
            string.Equals(c.Session.DeviceId.Id, link.DeviceId, StringComparison.Ordinal)
        );
        if (client is null)
            return;
        // The core checked the link's MTU; Windows would cut a value longer than this client takes without a word
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, client.MaxNotificationSize, nameof(value));
        GattClientNotificationResult result = await native
            .NotifyValueAsync(value.ToArray().AsBuffer(), client)
            .AsTask()
            .ConfigureAwait(false);
        if (result.Status is not GattCommunicationStatus.Success)
            throw new BleException($"Windows could not notify the central: {result.Status}");
    }

    public void SetGapIdentity(string deviceName, AppearanceValues appearance) =>
        throw new NotSupportedException("Windows serves the GAP service itself");

    /// <summary> Ends this app's connection to the central; Windows may keep the link for other apps </summary>
    public Task DisconnectAsync(ICentralConnectionDriver central, CancellationToken cancellationToken)
    {
        var link = (WinRTCentralLink)central;
        lock (_announcing)
        {
            if (_sessions.End(link))
                End(link, new DisconnectInfo(DisconnectReason.LocalRequest));
        }
        return Task.CompletedTask;
    }

    /// <summary> The central of a session; announced to the core before its first request. Null for a session that closed </summary>
    public async Task<WinRTCentralLink?> ResolveAsync(GattSession session)
    {
        string deviceId = session.DeviceId.Id;
        BleAddress address = await AddressOfAsync(deviceId).ConfigureAwait(false);
        // Before the session is recorded: a native call that fails leaves no central behind the core does not know
        int mtu = session.MaxPduSize;
        lock (_announcing)
        {
            // Its link went down before this was handled
            if (session.SessionStatus is GattSessionStatus.Closed)
                return null;
            (WinRTCentralLink? link, bool isNew) = _sessions.Resolve(deviceId, session, () =>
                new WinRTCentralLink(deviceId, address)
            );
            if (link is null)
                return null;
            link.GrowMtu(mtu);
            if (isNew)
            {
                Sink.OnCentralConnected(link);
                session.SessionStatusChanged += OnSessionStatusChanged;
                session.MaxPduSizeChanged += OnMaxPduSizeChanged;
                // Its MTU may have grown, or it may have closed, before the handlers were attached
                link.GrowMtu(session.MaxPduSize);
                if (session.SessionStatus is GattSessionStatus.Closed)
                {
                    Close(session);
                    return null;
                }
            }
            return link;
        }
    }

    /// <summary> Windows reports a new list of subscribed clients; the core learns the changes against the list now </summary>
    public async Task OnSubscribedClientsChangedAsync(
        GattCharacteristicDefinition characteristic,
        GattLocalCharacteristic native
    )
    {
        List<WinRTCentralLink> links = [];
        List<GattSession> sessions = [];
        foreach (GattSubscribedClient client in native.SubscribedClients)
        {
            GattSession session = client.Session;
            sessions.Add(session);
            if (await ResolveAsync(session).ConfigureAwait(false) is not { } link)
                continue;
            // What Windows applies to notifications, in case the session still reports less
            int mtu = client.MaxNotificationSize + NotificationHeaderLength;
            lock (_announcing)
                link.GrowMtu(mtu);
            links.Add(link);
        }
        _subscribedSessions[characteristic] = sessions;
        (IReadOnlyList<WinRTCentralLink> added, IReadOnlyList<WinRTCentralLink> removed) = _subscriptions.Update(
            characteristic,
            links
        );
        foreach (WinRTCentralLink link in added)
            Sink.OnSubscriptionChanged(link, characteristic, enabled: true);
        foreach (WinRTCentralLink link in removed)
            Sink.OnSubscriptionChanged(link, characteristic, enabled: false);
    }

    private void OnMaxPduSizeChanged(GattSession sender, object args)
    {
        lock (_announcing)
            _sessions.Find(sender)?.GrowMtu(sender.MaxPduSize);
    }

    private void OnSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        if (args.Status is GattSessionStatus.Closed)
            Close(sender);
    }

    /// <summary> The watched session of a central closed: its link is down </summary>
    private void Close(GattSession session)
    {
        session.SessionStatusChanged -= OnSessionStatusChanged;
        session.MaxPduSizeChanged -= OnMaxPduSizeChanged;
        lock (_announcing)
        {
            if (_sessions.Close(session) is { } link)
                End(link, new DisconnectInfo(DisconnectReason.RemoteRequest));
        }
    }

    private void End(WinRTCentralLink link, DisconnectInfo info)
    {
        _subscriptions.Forget(link);
        Sink.OnCentralDisconnected(link, info);
    }

    // Only what is queued calls this, so the cache needs no lock
    private async Task<BleAddress> AddressOfAsync(string deviceId)
    {
        if (_addresses.TryGetValue(deviceId, out BleAddress? known))
            return known;
        using BluetoothLEDevice? device = await BluetoothLEDevice.FromIdAsync(deviceId).AsTask().ConfigureAwait(false);
        BleAddress address = device is null
            ? BleAddress.NotAvailable
            : WinRTMapping.ToAddress(device.BluetoothAddress, device.BluetoothAddressType);
        _addresses[deviceId] = address;
        return address;
    }

    public void Dispose()
    {
        WinRTHostedService[] services;
        lock (_lock)
        {
            services = [.. _services];
            _services.Clear();
        }
        foreach (WinRTHostedService service in services)
            service.Dispose();
        _raised.Writer.TryComplete();
        _adding.Dispose();
    }
}
