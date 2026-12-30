using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A controller that owes an answer or room for longer than the timeout ends the adapter with everything it does </summary>
public sealed class SilentControllerTests
{
    private const HciOpCode Address = HciOpCode.HCI_LE_Set_Random_Address;
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private static readonly TimeSpan Timeout = HciSettings.Default.CommandTimeout;
    private static readonly TimeSpan Step = Timeout / 10;

    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACommandWithoutAnAnswer_EndsTheSession_AndEveryOwnerIsTold_AlsoWhenOneThrows()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciAdapter.ConnectionComplete(2));
        device.TryGetConnection(1, out AclConnection? first).ShouldBeTrue();
        device.TryGetConnection(2, out AclConnection? second).ShouldBeTrue();
        var told = new List<string>();
        device.Host.TransportFailed += (_, _) => throw new InvalidOperationException("owner");
        device.Host.TransportFailed += (_, _) => told.Add("later");
        first.OnEnded = _ => throw new InvalidOperationException("first");
        second.OnEnded = _ => told.Add("second");
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        Task<CommandOutcome> waiting = HciDevices.SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);

        _time.Run(Timeout - Step);
        sent.IsCompleted.ShouldBeFalse();
        _time.Run(Step);

        CommandOutcome outcome = await sent.WithWatchdog();
        outcome.Result.ShouldBe(CommandResult.Unanswered);
        outcome.Cause.ShouldBeOfType<TimeoutException>();
        (await waiting.WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
        told.ShouldBe(["later", "second"]);
        // Nothing comes back to life
        await controller.PushAsync(HciAdapter.ConnectionComplete(3));
        device.TryGetConnection(3, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ASilentController_TellsTheWholeAdapter()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        ConnectedPeripheral link = await HciAdapter.ConnectAsync(adapter, controller);
        await new FakeCentral(controller, 2).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        controller.Hold(Connect);
        controller.StartRecording();
        Task connecting = adapter.Central.ConnectAsync(
            BleAddress.CreateRandomAddress((Data.UInt48)0xC02233445577),
            cancellationToken: Token
        );
        await controller.WaitForCommandAsync(Connect);

        await HciAdapter.TimeOutAsync(connecting, _time);

        (await Should.ThrowAsync<BleConnectException>(connecting)).Kind.ShouldBe(BleConnectErrorKind.TimedOut);
        (await link.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
    }

    [Fact]
    public async Task ACommandWithoutAnAnswer_EndsTheScanTheAdvertisingAndBothLinks()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        ConnectedPeripheral link = await HciAdapter.ConnectAsync(adapter, controller);
        await new FakeCentral(controller, 15).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: Token
        );
        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        Task reading = scan.MoveNextAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable).WithWatchdog();
        controller.Hold(Address);
        Task sent = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(Address).WithWatchdog();
        Task queued = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);

        await HciAdapter.TimeOutAsync(sent, _time);

        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        await Should.ThrowAsync<BleException>(queued.WithWatchdog());
        await Should.ThrowAsync<BleException>(reading.WithWatchdog());
        (await link.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAnswerThatArrivedBeforeALongPause_Counts()
    {
        await using var controller = new FakeController();
        var transport = new HeldBackTransport(controller);
        await using HciDevice device = await HciDevices.OpenAsync(transport, _time);
        controller.StartRecording();
        transport.BeforeReceive = () => _time.Advance(TimeSpan.FromMinutes(10));
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        _time.Run(Timeout - Step);

        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
        device.Host.Session.Failure.ShouldBeNull();
    }

    [Fact]
    public async Task AControllerWithoutRoom_EndsTheSession_OnlyOnceACommandWaits()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        _time.Run(TimeSpan.FromMinutes(1));
        device.Host.Session.Failure.ShouldBeNull();
        using var cancelled = new CancellationTokenSource();
        Task<CommandOutcome> given = HciDevices.SetAddressAsync(device, cancellationToken: cancelled.Token);
        await cancelled.CancelAsync();
        (await given.WithWatchdog()).Result.ShouldBe(CommandResult.Cancelled);
        _time.Run(TimeSpan.FromMinutes(1));
        device.Host.Session.Failure.ShouldBeNull();

        Task<CommandOutcome> waiting = HciDevices.SetAddressAsync(device);
        _time.Run(Timeout - Step);
        _time.Run(Step);

        (await waiting.WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
        controller.Commands.ShouldBeEmpty();
    }
}
