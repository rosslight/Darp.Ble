using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What an app can rely on once <see cref="BleAdapter.Closed"/> completes </summary>
public sealed class ClosedTests
{
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private const HciOpCode EnableScan = HciOpCode.HCI_LE_Set_Extended_Scan_Enable;

    private static readonly HciMessage Report = HciMessage.LeEventToHost(
        "0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000"
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALoss_IsTold_OnceEverythingEnded()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller);
        await using IAsyncEnumerator<ConnectedCentral> centrals = adapter
            .Peripheral.WatchCentralsAsync(Token)
            .GetAsyncEnumerator(Token);
        Task<bool> first = centrals.MoveNextAsync().AsTask();
        await new FakeCentral(controller, 2).ConnectAsync();
        (await first.WithWatchdog()).ShouldBeTrue();
        ConnectedCentral central = centrals.Current;
        Task<bool> next = centrals.MoveNextAsync().AsTask();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        Task scan = ScanAsync(adapter);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        adapter.Closed.IsCompleted.ShouldBeFalse();

        controller.Fail(new IOException("The dongle was unplugged"));
        BleException? loss = await adapter.Closed.WithWatchdog();

        loss.ShouldNotBeNull().Message.ShouldContain("The dongle was unplugged");
        peripheral.Disconnected.IsCompletedSuccessfully.ShouldBeTrue();
        (await peripheral.Disconnected).Reason.ShouldBe(DisconnectReason.TransportLost);
        central.Disconnected.IsCompletedSuccessfully.ShouldBeTrue();
        (await central.Disconnected).Reason.ShouldBe(DisconnectReason.TransportLost);
        // The set failed and was not stopped by the app
        logs.Entries.ShouldContain(entry => entry.EventId.Name == "AdvertisingFailed");
        await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        (await next.WithWatchdog()).ShouldBeFalse();
        await Should.ThrowAsync<BleException>(scan.WithWatchdog());
        // Only the disposal releases what the adapter holds
        controller.IsClosed.ShouldBeFalse();
    }

    [Fact]
    public async Task ACallAfterALoss_SaysWhy_AndAfterTheDisposal_ThatItIsDisposed()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Fail(new IOException("The dongle was unplugged"));
        await adapter.Closed.WithWatchdog();

        foreach (Func<Task> call in Calls(adapter))
            (await Should.ThrowAsync<BleException>(call)).Message.ShouldContain("The dongle was unplugged");
        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await adapter.Closed).ShouldNotBeNull();
    }

    [Fact]
    public async Task ADisposal_CompletesItWithNull_AlsoWhenTheTransportFailsAfterwards()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        Task scan = ScanAsync(adapter);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);

        // Waits for the scan, so the loss comes while it is under way
        Task closing = adapter.DisposeAsync().AsTask();
        controller.Fail(new IOException("The dongle was unplugged"));

        (await adapter.Closed.WithWatchdog()).ShouldBeNull();
        await closing.WithWatchdog();
        await Should.ThrowAsync<Exception>(scan.WithWatchdog());
        foreach (Func<Task> call in Calls(adapter))
            await Should.ThrowAsync<ObjectDisposedException>(call);
    }

    /// <summary> The app disposes the lost adapter and opens the same entry again, which gets a transport of its own </summary>
    [Fact]
    public async Task AfterALoss_TheSameEntryOpensAgain_WithASignalOfItsOwn()
    {
        await using var lost = new FakeController();
        await using var replugged = new FakeController();
        var transports = new Queue<FakeController>([lost, replugged]);
        var manager = new BleManager(builder => builder.AddHciHost(() => transports.Dequeue()));
        BleAdapterInfo entry = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
        BleAdapter first = await entry.OpenAsync(Token);
        lost.Fail(new IOException("The dongle was unplugged"));
        (await first.Closed.WithWatchdog()).ShouldNotBeNull();
        await first.DisposeAsync().AsTask().WithWatchdog();

        BleAdapter second = await entry.OpenAsync(Token);

        second.Closed.IsCompleted.ShouldBeFalse();
        await second.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token).WithWatchdog();
        await second.DisposeAsync().AsTask().WithWatchdog();
        (await second.Closed.WithWatchdog()).ShouldBeNull();
    }

    /// <summary> A scan pauses while the adapter connects, so its radio is off when the adapter is lost </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Disposing cancels the attempt to connect, but the loss came first
    public async Task ALossWhileTheAdapterConnects_IsWhatThePausedScanAndTheAttemptFailWith(bool isDisposedAtOnce)
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using IAsyncEnumerator<IGapAdvertisement> scan = await StartScanAsync(adapter, controller);
        await controller.PushAsync(Report);
        Task<ConnectedPeripheral> connecting = await StartConnectingAsync(adapter, controller);

        var loss = new IOException("The dongle was unplugged");
        controller.Fail(loss);
        if (isDisposedAtOnce)
            await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog())).Kind.ShouldBe(
            BleConnectErrorKind.Unreachable
        );
        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull();
        // What was heard before still comes first
        (await scan.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        BleException exception = await Should.ThrowAsync<BleException>(() =>
            scan.MoveNextAsync().AsTask().WithWatchdog()
        );
        exception.GetBaseException().ShouldBeSameAs(loss);
        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    [Fact]
    public async Task ADisposalWhileTheAdapterConnects_EndsThePausedScanNormally()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using IAsyncEnumerator<IGapAdvertisement> scan = await StartScanAsync(adapter, controller);
        Task<ConnectedPeripheral> connecting = await StartConnectingAsync(adapter, controller);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.PushAsync(FakeController.CommandStatus(Connect));

        (await scan.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
        await closing.WithWatchdog();
    }

    private static IEnumerable<Func<Task>> Calls(BleAdapter adapter) =>
        [
            () => adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token),
            () => adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token),
            () => ScanAsync(adapter),
            () =>
                adapter.Broadcaster.StartAdvertisingAsync(
                    AdvertisingData.Empty,
                    TimeSpan.FromSeconds(1),
                    cancellationToken: Token
                ),
            () => adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token),
            () => WatchAsync(adapter),
        ];

    private static async Task WatchAsync(BleAdapter adapter)
    {
        await foreach (ConnectedCentral _ in adapter.Peripheral.WatchCentralsAsync(Token)) { }
    }

    private static async Task<IAsyncEnumerator<IGapAdvertisement>> StartScanAsync(
        BleAdapter adapter,
        FakeController controller
    )
    {
        IAsyncEnumerator<IGapAdvertisement> scan = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token);
        Task<bool> first = scan.MoveNextAsync().AsTask();
        await controller.WaitForCommandAsync(EnableScan).WithWatchdog();
        await controller.PushAsync(Report);
        (await first.WithWatchdog()).ShouldBeTrue();
        return scan;
    }

    /// <summary> Connects without an answer of the controller, with the scans paused </summary>
    private static async Task<Task<ConnectedPeripheral>> StartConnectingAsync(
        BleAdapter adapter,
        FakeController controller
    )
    {
        controller.Hold(Connect);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(Connect).WithWatchdog();
        return connecting;
    }

    private static async Task ScanAsync(BleAdapter adapter)
    {
        await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(Token)) { }
    }
}
