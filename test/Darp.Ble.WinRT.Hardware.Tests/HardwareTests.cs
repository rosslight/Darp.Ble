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

    private static readonly BleUuid ServiceUuid = BleUuid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E", null);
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

    private static async Task<RemoteGattCharacteristic> FindValueAsync(ConnectedPeripheral connection)
    {
        RemoteGattService service = await connection.DiscoverServiceAsync(ServiceUuid, Token);
        return (await service.DiscoverCharacteristicsAsync(Token)).Single(c => c.Uuid.Value == ValueUuid.Value);
    }
}
