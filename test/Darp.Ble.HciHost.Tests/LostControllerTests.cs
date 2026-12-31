using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> However the controller is lost, everything of the adapter ends, and the app learns why </summary>
public sealed class LostControllerTests
{
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private const HciOpCode EnableScan = HciOpCode.HCI_LE_Set_Extended_Scan_Enable;
    private const HciOpCode SetAddress = HciOpCode.HCI_LE_Set_Random_Address;

    private static readonly HciMessage Report = HciMessage.LeEventToHost(
        "0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000"
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Loss.NoAnswer, typeof(TimeoutException))]
    [InlineData(Loss.UnreadableAnswer, typeof(HciException))]
    [InlineData(Loss.HardwareError, typeof(HciHardwareErrorException))]
    [InlineData(Loss.PortError, typeof(IOException))]
    [InlineData(Loss.CommandNotTaken, typeof(IOException))]
    public async Task EverythingOfTheAdapterEnds_BeforeClosedTellsWhy(Loss loss, Type cause)
    {
        using var logs = new RecordingLoggerFactory();
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BusyAdapter busy = await BusyAdapter.OpenAsync(controller, time, logs);
        BleAdapter adapter = busy.Adapter;
        Task watching = WatchCentralsAsync(adapter);
        controller.LoseAt(SetAddress, loss);

        Task sent = SetAddressAsync(adapter);
        Task queued = SetAddressAsync(adapter);
        if (loss is Loss.NoAnswer)
            time.Run(HciSettings.Default.CommandTimeout);
        BleException? told = await adapter.Closed.WithWatchdog();

        told.ShouldNotBeNull().GetBaseException().ShouldBeOfType(cause);
        busy.Peripheral.Disconnected.IsCompletedSuccessfully.ShouldBeTrue();
        (await busy.Peripheral.Disconnected).Reason.ShouldBe(DisconnectReason.TransportLost);
        busy.Central.Disconnected.IsCompletedSuccessfully.ShouldBeTrue();
        (await busy.Central.Disconnected).Reason.ShouldBe(DisconnectReason.TransportLost);
        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        await Should.ThrowAsync<BleException>(queued.WithWatchdog());
        await Should.ThrowAsync<BleException>(busy.Scan.WithWatchdog());
        await Should.ThrowAsync<BleException>(() => busy.Set.StartAsync(Token));
        await watching.WithWatchdog();
        // Nothing comes back to life, and nothing is sent any more
        await controller.PushAsync(HciAdapter.ConnectionComplete(3, role: HciLeConnectionRole.Peripheral));
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        controller.Commands.ShouldBe([SetAddress]);
        // Only the disposal releases what the adapter holds
        controller.IsClosed.ShouldBeFalse();
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        controller.IsClosed.ShouldBeTrue();
        // An app that does not watch Closed finds the reason in its log
        await Watchdog.UntilAsync(() => logs.Entries.Any(entry => entry.EventId.Name is "ControllerLost"));
        logs.Entries.Where(entry => entry.EventId.Name is "ControllerLost")
            .ShouldHaveSingleItem()
            .Exception.ShouldBeOfType(cause);
    }

    [Fact]
    public async Task ACallAfterwards_SaysWhy()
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
    public async Task AnAdapterTheAppClosed_IsNotLost_AlsoWhenTheTransportFailsAfterwards()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(EnableScan);
        Task scan = BusyAdapter.ScanAsync(adapter);

        // Waits for the scan, so the loss comes while it is under way
        Task closing = adapter.DisposeAsync().AsTask();
        controller.Fail(new IOException("The dongle was unplugged"));

        (await adapter.Closed.WithWatchdog()).ShouldBeNull();
        await closing.WithWatchdog();
        await Should.ThrowAsync<Exception>(scan.WithWatchdog());
        foreach (Func<Task> call in Calls(adapter))
            await Should.ThrowAsync<ObjectDisposedException>(call);
    }

    /// <summary> A scan pauses while the adapter connects, so its radio is off when the adapter is lost </summary>
    [Theory]
    [InlineData(Loss.PortError, BleConnectErrorKind.Unreachable, typeof(IOException))]
    [InlineData(Loss.NoAnswer, BleConnectErrorKind.TimedOut, typeof(TimeoutException))]
    public async Task ALossDuringAConnect_IsWhatThePausedScanAndTheAttemptFailWith(
        Loss loss,
        BleConnectErrorKind kind,
        Type cause
    )
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        Task<bool> first = scan.MoveNextAsync().AsTask();
        await controller.WaitForCommandAsync(EnableScan);
        await controller.PushAsync(Report);
        (await first.WithWatchdog()).ShouldBeTrue();
        await controller.PushAsync(Report);
        controller.LoseAt(Connect, loss);

        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        if (loss is Loss.NoAnswer)
            await HciAdapter.TimeOutAsync(connecting, time);

        (await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog())).Kind.ShouldBe(kind);
        // What was heard before still comes first
        (await scan.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        BleException exception = await Should.ThrowAsync<BleException>(scan.MoveNextAsync().AsTask().WithWatchdog());
        exception.GetBaseException().ShouldBeOfType(cause);
    }

    [Fact]
    public async Task AnAppThatClosesTheAdapterBlocking_WhenItsCommandFails_DoesNotHang()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.LoseAt(Connect, Loss.HardwareError);

        await ConnectThenCloseAsync().WithWatchdog();

        controller.IsClosed.ShouldBeTrue();

        async Task ConnectThenCloseAsync()
        {
            try
            {
                // Goes on right where the attempt fails, like an app without a synchronization context
                await adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).ConfigureAwait(false);
            }
            catch (BleConnectException)
            {
#pragma warning disable xUnit1031 // Blocking is what this test is about
                adapter.DisposeAsync().AsTask().WithWatchdog().Wait(Token);
#pragma warning restore xUnit1031
            }
        }
    }

    private static IEnumerable<Func<Task>> Calls(BleAdapter adapter) =>
        [
            () => SetAddressAsync(adapter),
            () => adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token),
            () => BusyAdapter.ScanAsync(adapter),
            () => BusyAdapter.AdvertiseAsync(adapter),
            () => adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token),
            () => WatchCentralsAsync(adapter),
        ];

    private static Task SetAddressAsync(BleAdapter adapter) =>
        adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);

    private static async Task WatchCentralsAsync(BleAdapter adapter)
    {
        await foreach (ConnectedCentral _ in adapter.Peripheral.WatchCentralsAsync(Token)) { }
    }
}
