using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.HciHost;
using Shouldly;

namespace Darp.Ble.WinRT.Hardware.Tests;

/// <summary>
/// Windows' radio against the nRF52840 dongle on the same machine, which runs HciHost.
/// Each test opens both adapters, so they run one after another
/// </summary>
[Collection(nameof(HardwareTests))]
[CollectionDefinition(nameof(HardwareTests), DisableParallelization = true)]
public sealed class HardwareTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // Windows gives up a request without an answer 30 s after it was sent
    private static readonly TimeSpan UnansweredPatience = TimeSpan.FromSeconds(45);

    // The release of a session ends the link after about 3 s
    private static readonly TimeSpan LinkLinger = TimeSpan.FromSeconds(8);

    private static readonly BleUuid ServiceUuid = BleUuid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E", null);
    private static readonly BleUuid AddedServiceUuid = BleUuid.Parse("6E400003-B5A3-F393-E0A9-E50E24DCCA9E", null);
    private static readonly BleUuid ValueUuid = BleUuid.Parse("6E400002-B5A3-F393-E0A9-E50E24DCCA9E", null);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<BleAdapter> OpenAsync(Action<BleManagerBuilder> add)
    {
        IReadOnlyList<BleAdapterInfo> adapters = await new BleManager(add).EnumerateAdaptersAsync(Token);
        return await adapters.ShouldHaveSingleItem().OpenAsync(Token);
    }

    private static Task<BleAdapter> OpenWindowsAsync() => OpenAsync(builder => builder.AddWinRT());

    private static Task<BleAdapter> OpenDongleAsync() => OpenAsync(builder => builder.AddSerialHciHost());

    private static AdvertisingData Marker(byte id) =>
        AdvertisingData.From([(AdTypes.ManufacturerSpecificData, new byte[] { 0xFF, 0xFF, 0xDA, 0x7B, id })]);

    private static async Task<IGapAdvertisement> FindAsync(BleAdapter adapter, Func<IGapAdvertisement, bool> match)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Patience);
        await foreach (IGapAdvertisement advertisement in adapter.Observer.ScanAsync(timeout.Token))
        {
            if (match(advertisement))
                return advertisement;
        }
        throw new TimeoutException("Nothing matching was heard");
    }

    private static bool HasMarker(IGapAdvertisement advertisement, byte id) =>
        advertisement.Data.TryGetFirstType(AdTypes.ManufacturerSpecificData, out ReadOnlyMemory<byte> bytes)
        && bytes.Span.SequenceEqual(new byte[] { 0xFF, 0xFF, 0xDA, 0x7B, id });

    [Fact]
    public async Task TheDefaultAdapter_Opens_WithItsRoles()
    {
        await using BleAdapter windows = await OpenWindowsAsync();

        windows.Backend.ShouldBe(BleBackends.WinRT);
        windows.Capabilities.HasFlag(Capabilities.Observer).ShouldBeTrue();
        TestContext.Current.SendDiagnosticMessage($"Capabilities: {windows.Capabilities}");
    }

    [Fact]
    public async Task Windows_HearsTheDongleAdvertise()
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        await using AdvertisingSet set = await dongle.Broadcaster.StartAdvertisingAsync(
            Marker(1),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvNonConnInd,
            cancellationToken: Token
        );

        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 1));

        heard.Address.Value.ShouldBe(set.RandomAddress.Value);
    }

    [Fact]
    public async Task TheDongle_HearsWindowsAdvertise()
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        await using AdvertisingSet set = await windows.Broadcaster.StartAdvertisingAsync(
            Marker(2),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvNonConnInd,
            cancellationToken: Token
        );

        await FindAsync(dongle, advertisement => HasMarker(advertisement, 2));
    }

    [Fact]
    public async Task Windows_UsesTheServicesTheDongleHosts()
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        byte[] stored = [42];
        var service = new LocalGattServiceBuilder(ServiceUuid);
        LocalGattCharacteristic value = service.AddCharacteristic(
            ValueUuid,
            GattProperty.Read | GattProperty.Write | GattProperty.Notify,
            onRead: (_, _) => ValueTask.FromResult(stored),
            onWrite: (_, written, _) =>
            {
                stored = written.ToArray();
                return ValueTask.FromResult(GattProtocolStatus.Success);
            }
        );
        await dongle.Peripheral.AddServiceAsync(service, Token);
        await using AdvertisingSet set = await dongle.Broadcaster.StartAdvertisingAsync(
            Marker(3),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: true,
            cancellationToken: Token
        );
        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 3));

        await using ConnectedPeripheral connection = await ConnectAsync(windows, heard.Address);
        RemoteGattCharacteristic remote = (
            await (await connection.DiscoverServiceAsync(ServiceUuid, Token)).DiscoverCharacteristicsAsync(Token)
        ).Single(c => c.Uuid.Value == ValueUuid.Value);
        byte[] read = await remote.ReadAsync(Token);
        await remote.WriteAsync(new byte[] { 7 }, Token);
        using NotificationStream<byte[]> notifications = remote.Subscribe();
        await remote.EnableNotificationsAsync(Token);
        await value.NotifyAllAsync(new byte[] { 9 }, Token);

        read.ShouldBe([42]);
        stored.ShouldBe([7]);
        (await notifications.FirstAsync(Token).AsTask().WaitAsync(Patience, Token)).ShouldBe([9]);
    }

    [Fact]
    public async Task TheDongle_UsesTheServicesWindowsHosts()
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        byte[] stored = [42];
        var service = new LocalGattServiceBuilder(ServiceUuid);
        LocalGattCharacteristic value = service.AddCharacteristic(
            ValueUuid,
            GattProperty.Read | GattProperty.Write | GattProperty.Notify,
            onRead: (_, _) => ValueTask.FromResult(stored),
            onWrite: (_, written, _) =>
            {
                stored = written.ToArray();
                return ValueTask.FromResult(GattProtocolStatus.Success);
            }
        );
        await windows.Peripheral.AddServiceAsync(service, Token);
        await using AdvertisingSet set = await windows.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            cancellationToken: Token
        );
        // Windows advertises the added service's UUID
        IGapAdvertisement heard = await FindAsync(dongle, advertisement =>
            advertisement.Data.GetServiceUuids().Any(uuid => uuid.Value == ServiceUuid.Value)
        );

        await using ConnectedPeripheral connection = await ConnectAsync(dongle, heard.Address);
        RemoteGattCharacteristic remote = (
            await (await connection.DiscoverServiceAsync(ServiceUuid, Token)).DiscoverCharacteristicsAsync(Token)
        ).Single(c => c.Uuid.Value == ValueUuid.Value);
        byte[] read = await remote.ReadAsync(Token);
        await remote.WriteAsync(new byte[] { 7 }, Token);
        using NotificationStream<byte[]> notifications = remote.Subscribe();
        await remote.EnableNotificationsAsync(Token);
        byte[] notified = await NotifyUntilHeardAsync(value, [9], notifications);

        read.ShouldBe([42]);
        stored.ShouldBe([7]);
        notified.ShouldBe([9]);
    }

    /// <summary>
    /// The dongle tells Windows that its services changed, and Windows closes its objects of the ones it knew. What the next
    /// discovery returns has to work all the same, also for a service that was there before
    /// </summary>
    [Fact]
    public async Task Windows_UsesOldAndNewServices_AfterTheDongleAddedOne()
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        await HostAsync(dongle, ServiceUuid, [42]);
        await using AdvertisingSet set = await AdvertiseAsync(dongle, 5);
        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 5));
        await using ConnectedPeripheral connection = await ConnectAsync(windows, heard.Address);
        byte[] before = await (await FindValueAsync(connection)).ReadAsync(Token);

        await HostAsync(dongle, AddedServiceUuid, [43]);
        IReadOnlyList<RemoteGattService> services = await connection.DiscoverServicesAsync(Token);
        byte[] old = await (await FindValueAsync(services, ServiceUuid)).ReadAsync(Token);
        byte[] added = await (await FindValueAsync(services, AddedServiceUuid)).ReadAsync(Token);

        before.ShouldBe([42]);
        old.ShouldBe([42]);
        added.ShouldBe([43]);
    }

    /// <summary>
    /// Once the services and the characteristics were discovered again, what the app already had goes on: the characteristic
    /// reads and writes, and its stream gets every value once. Only a change of the services makes the app turn
    /// notifications on again
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Windows_GoesOnWithWhatItHad_AfterItDiscoveredAgain(bool isServiceAdded)
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        byte[] stored = [42];
        LocalGattCharacteristic value = await HostAsync(dongle, ServiceUuid, stored);
        await using AdvertisingSet set = await AdvertiseAsync(dongle, 6);
        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 6));
        await using ConnectedPeripheral connection = await ConnectAsync(windows, heard.Address);
        RemoteGattCharacteristic remote = await FindValueAsync(connection);
        using NotificationStream<byte[]> notifications = remote.Subscribe();
        await using IAsyncEnumerator<byte[]> values = notifications.GetAsyncEnumerator(Token);
        await remote.EnableNotificationsAsync(Token);
        await value.NotifyAllAsync(new byte[] { 1 }, Token);
        List<byte> notified = [await NextAsync(values)];

        if (isServiceAdded)
            await HostAsync(dongle, AddedServiceUuid, [43]);
        await FindValueAsync(connection);
        if (isServiceAdded)
            await remote.EnableNotificationsAsync(Token);
        byte[] read = await remote.ReadAsync(Token);
        await remote.WriteAsync(new byte[] { 7 }, Token);
        for (byte i = 2; i <= 5; i++)
            await value.NotifyAllAsync(new[] { i }, Token);
        for (var i = 2; i <= 5; i++)
            notified.Add(await NextAsync(values));

        read.ShouldBe([42]);
        stored.ShouldBe([7]);
        notified.ShouldBe([1, 2, 3, 4, 5]);
    }

    /// <summary> Every discovery returns new objects of Windows, and one that is not released may keep the link </summary>
    [Fact]
    public async Task Windows_LetsTheLinkGo_AfterItDiscoveredTwice()
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        await HostAsync(dongle, ServiceUuid, [42]);
        await using AdvertisingSet set = await AdvertiseAsync(dongle, 7);
        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 7));
        await using ConnectedPeripheral connection = await ConnectAsync(windows, heard.Address);
        int collections = GC.CollectionCount(0);
        await FindValueAsync(connection);
        await FindValueAsync(connection);
        ConnectedCentral central = dongle.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        await connection.DisconnectAsync(Token);

        await LinkEndsAsync(central, collections);
    }

    /// <summary>
    /// A connect that was cancelled while Windows worked on it leaves nothing behind that holds the link of the next one. The
    /// delays cover the moments at which Windows creates its objects
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(50)]
    [InlineData(100)]
    public async Task Windows_LetsTheNextLinkGo_AfterACancelledConnect(int milliseconds)
    {
        await using BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        await HostAsync(dongle, ServiceUuid, [42]);
        await using AdvertisingSet set = await AdvertiseAsync(dongle, 8);
        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 8));
        int collections = GC.CollectionCount(0);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(milliseconds));
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await using ConnectedPeripheral unexpected = await windows.Central.ConnectAsync(
                heard.Address,
                cancellationToken: cancel.Token
            );
        });

        await using ConnectedPeripheral connection = await ConnectAsync(windows, heard.Address);
        await (await FindValueAsync(connection)).ReadAsync(Token);
        ConnectedCentral central = dongle.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        await connection.DisconnectAsync(Token);

        await LinkEndsAsync(central, collections);
    }

    /// <summary>
    /// Nothing ends a read that Windows has before its answer: Windows keeps it and the link until it gives up, also once the
    /// session is released. The connection and the adapter wait for that and report the end when it is true
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingWithAReadInFlight_Ends(bool isDisconnectedFirst)
    {
        BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        var isReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new LocalGattServiceBuilder(ServiceUuid);
        service.AddCharacteristic(ValueUuid, GattProperty.Read, onRead: async (_, ct) =>
        {
            isReading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        });
        await dongle.Peripheral.AddServiceAsync(service, Token);
        await using AdvertisingSet set = await dongle.Broadcaster.StartAdvertisingAsync(
            Marker(4),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: true,
            cancellationToken: Token
        );
        IGapAdvertisement heard = await FindAsync(windows, advertisement => HasMarker(advertisement, 4));
        ConnectedPeripheral connection = await ConnectAsync(windows, heard.Address);
        RemoteGattCharacteristic remote = await FindValueAsync(connection);
        Task<byte[]> read = remote.ReadAsync(Token);
        await isReading.Task.WaitAsync(Patience, Token);

        // Whichever call ends the connection has the wait
        if (isDisconnectedFirst)
            await connection.DisconnectAsync(Token).WaitAsync(UnansweredPatience, Token);
        await windows.DisposeAsync().AsTask().WaitAsync(isDisconnectedFirst ? Patience : UnansweredPatience, Token);

        await Should.ThrowAsync<BleDisconnectedException>(read.WaitAsync(Patience, Token));
        (await connection.Disconnected.WaitAsync(Patience, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    /// <summary> Nor does it cancel a notification it has, for which the adapter waits </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingWithANotificationInFlight_Ends(bool isDisconnectedFirst)
    {
        BleAdapter windows = await OpenWindowsAsync();
        await using BleAdapter dongle = await OpenDongleAsync();
        var service = new LocalGattServiceBuilder(ServiceUuid);
        LocalGattCharacteristic value = service.AddCharacteristic(ValueUuid, GattProperty.Notify);
        await windows.Peripheral.AddServiceAsync(service, Token);
        await using AdvertisingSet set = await windows.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            cancellationToken: Token
        );
        IGapAdvertisement heard = await FindAsync(dongle, advertisement =>
            advertisement.Data.GetServiceUuids().Any(uuid => uuid.Value == ServiceUuid.Value)
        );
        await using ConnectedPeripheral connection = await ConnectAsync(dongle, heard.Address);
        RemoteGattCharacteristic remote = await FindValueAsync(connection);
        using NotificationStream<byte[]> notifications = remote.Subscribe();
        await remote.EnableNotificationsAsync(Token);
        // Once one arrived, Windows takes the next ones
        await NotifyUntilHeardAsync(value, [0], notifications);
        ConnectedCentral central = windows.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task[] notifying =
        [
            .. Enumerable.Range(1, 20).Select(i => value.NotifyAsync(central, new[] { (byte)i }, Token).AsTask()),
        ];

        if (isDisconnectedFirst)
            await central.DisconnectAsync(Token).WaitAsync(Patience, Token);
        await windows.DisposeAsync().AsTask().WaitAsync(Patience, Token);

        (await central.Disconnected.WaitAsync(Patience, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
        // Each was sent or failed with the end of the connection
        foreach (Task notification in notifying)
        {
            Exception? failure = await Record.ExceptionAsync(() => notification.WaitAsync(Patience, Token));
            if (failure is not null)
                failure.ShouldBeOfType<BleDisconnectedException>().Info.Reason.ShouldBe(DisconnectReason.LocalRequest);
        }
    }

    /// <summary>
    /// Connects, for tests that are about what comes after it. A link may end while it is set up, so it is tried again and
    /// the run shows it; any other failure counts. A dongle that advertises has to restart its set by itself, as the failed
    /// link stopped it
    /// </summary>
    private static async Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter, BleAddress address)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(UnansweredPatience);
            try
            {
                return await adapter.Central.ConnectAsync(address, cancellationToken: timeout.Token);
            }
            catch (BleConnectException e) when (attempt < 3 && e.InnerException is BleDisconnectedException)
            {
                TestContext.Current.AddWarning($"Connect {attempt} failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Notifies from Windows until the dongle hears it. The Windows backend may know of a subscription only after the
    /// dongle got its answer, and a notification before that goes to nobody. Nothing tells an app when a central has
    /// subscribed. The run shows when it took more than one try
    /// </summary>
    private static async Task<byte[]> NotifyUntilHeardAsync(
        LocalGattCharacteristic characteristic,
        byte[] value,
        NotificationStream<byte[]> notifications
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Patience);
        Task<byte[]> heard = notifications.FirstAsync(timeout.Token).AsTask();
        var tries = 0;
        while (!heard.IsCompleted)
        {
            tries++;
            // Windows does not cancel a notification it has, so only the wait for it is limited
            await characteristic.NotifyAllAsync(value, Token).AsTask().WaitAsync(timeout.Token);
            await Task.WhenAny(heard, Task.Delay(TimeSpan.FromMilliseconds(200), Token));
        }
        byte[] first = await heard;
        if (tries > 1)
            TestContext.Current.AddWarning($"The first notification took {tries} tries");
        return first;
    }

    private static async Task<RemoteGattCharacteristic> FindValueAsync(ConnectedPeripheral connection) =>
        await FindValueAsync(await connection.DiscoverServicesAsync(Token), ServiceUuid);

    private static async Task<RemoteGattCharacteristic> FindValueAsync(
        IReadOnlyList<RemoteGattService> services,
        BleUuid uuid
    )
    {
        RemoteGattService service = services.Single(service => service.Uuid.Value == uuid.Value);
        return (await service.DiscoverCharacteristicsAsync(Token)).Single(c => c.Uuid.Value == ValueUuid.Value);
    }

    /// <summary> Adds a service with a value of the length of <paramref name="stored"/>, which holds it </summary>
    private static async Task<LocalGattCharacteristic> HostAsync(BleAdapter adapter, BleUuid uuid, byte[] stored)
    {
        var service = new LocalGattServiceBuilder(uuid);
        LocalGattCharacteristic value = service.AddCharacteristic(
            ValueUuid,
            GattProperty.Read | GattProperty.Write | GattProperty.Notify,
            onRead: (_, _) => ValueTask.FromResult(stored.ToArray()),
            onWrite: (_, written, _) =>
            {
                written.CopyTo(stored);
                return ValueTask.FromResult(GattProtocolStatus.Success);
            }
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return value;
    }

    private static Task<AdvertisingSet> AdvertiseAsync(BleAdapter dongle, byte marker) =>
        dongle.Broadcaster.StartAdvertisingAsync(
            Marker(marker),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: true,
            cancellationToken: Token
        );

    /// <summary>
    /// Fails when Windows keeps the link, and says whether a garbage collection released it: then this process left an object.
    /// Without that, the link stays for reasons of Windows' own
    /// </summary>
    /// <param name="central"> Windows, as the dongle sees it </param>
    /// <param name="collections"> The count of collections before an object could be left; one since then may have released it </param>
    private static async Task LinkEndsAsync(ConnectedCentral central, int collections)
    {
        if (await EndsAsync(central))
        {
            if (GC.CollectionCount(0) != collections)
                TestContext.Current.AddWarning("A garbage collection ran, so this run proves nothing");
            return;
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        bool isReleased = await EndsAsync(central);
        Assert.Fail($"Windows kept the link; released by a garbage collection: {isReleased}");
    }

    private static async Task<bool> EndsAsync(ConnectedCentral central)
    {
        await Task.WhenAny(central.Disconnected, Task.Delay(LinkLinger, Token));
        return central.Disconnected.IsCompleted;
    }

    private static async Task<byte> NextAsync(IAsyncEnumerator<byte[]> values)
    {
        (await values.MoveNextAsync().AsTask().WaitAsync(Patience, Token)).ShouldBeTrue();
        return values.Current.ShouldHaveSingleItem();
    }
}
