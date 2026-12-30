using Darp.BinaryObjects;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;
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
    public async Task ACancelledConnect_StaysCancelled_WhenTheControllerDoesNotAnswerTheCancellation()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        controller.Hold(HciOpCode.HCI_LE_Create_Connection_Cancel);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: cancel.Token);
        await controller.WaitForCommandAsync(Connect).WithWatchdog();
        await cancel.CancelAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Create_Connection_Cancel).WithWatchdog();

        await HciAdapter.TimeOutAsync(connecting, _time);

        // Should.ThrowAsync makes a new exception for a cancelled task
        Exception? failure = await Record.ExceptionAsync(() => connecting.WithWatchdog());
        OperationCanceledException cancelled = failure
            .ShouldBeAssignableTo<OperationCanceledException>()
            .ShouldNotBeNull();
        cancelled.CancellationToken.ShouldBe(cancel.Token);
        cancelled.InnerException.ShouldBeAssignableTo<BleException>().ShouldNotBeNull();
    }

    [Fact]
    public async Task AControllerThatOnlyReportsEvents_IsStillSilent()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);

        for (var i = 0; i <= Timeout / TimeSpan.FromSeconds(0.1) && !sent.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        }

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task PacketsInHandWheneverTheTimerWakes_DoNotHideTheSilence()
    {
        await using var controller = new FakeController();
        var isBusy = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (isBusy && entry.EventId.Name == "PacketTransmission")
                _time.Advance(TimeSpan.FromMilliseconds(1));
        });
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time, logger);
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        Task<CommandOutcome> next = HciDevices.SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);
        isBusy = true;
        DateTimeOffset start = _time.GetUtcNow();

        // With the packet that follows, each round takes a quarter of the timeout
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(Timeout / 4 - TimeSpan.FromMilliseconds(1));
            await controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        }
        (_time.GetUtcNow() - start).ShouldBe(Timeout);
        // A packet was in hand at the deadline, which allows half a second more, once
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        }

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        (await next.WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    [Fact]
    public async Task ATimerThatWakesLate_DoesNotMoveTheDeadline()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);

        // In coarse steps, and then exactly the timeout has passed
        for (var i = 0; i < 3; i++)
            _time.Advance(TimeSpan.FromMilliseconds(510));
        _time.Advance(Timeout - 3 * TimeSpan.FromMilliseconds(510));

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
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
    public async Task AnAnswerThatArrivedBeforeAShortPause_Counts()
    {
        await using var controller = new FakeController();
        var transport = new HeldBackTransport(controller);
        await using HciDevice device = await HciDevices.OpenAsync(transport, _time);
        controller.StartRecording();
        transport.BeforeReceive = () => _time.Advance(TimeSpan.FromMilliseconds(900));
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        _time.Run(Timeout - Step);

        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
    }

    /// <summary> The assumption: a process that is stopped for longer than the timeout can lose an adapter that is fine </summary>
    [Fact]
    public async Task AnAnswerBehindABacklogAfterALongPause_IsLost()
    {
        await using var controller = new FakeController();
        var transport = new HeldBackTransport(controller);
        var isBusy = false;
        var seen = 0;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (isBusy && entry.EventId.Name == "PacketTransmission")
            {
                seen++;
                _time.Advance(TimeSpan.FromMilliseconds(50));
            }
        });
        await using HciDevice device = await HciDevices.OpenAsync(transport, _time, logger);
        controller.StartRecording();
        transport.BeforeReceive = () =>
        {
            transport.BeforeReceive = null;
            _time.Advance(TimeSpan.FromMinutes(10));
            isBusy = true;
        };
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        _time.Run(Timeout - Step);

        // More packets than fit into the allowance
        for (var i = 0; i < 21; i++)
            _ = controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        // The allowance is over after 500 ms, i.e. ten packets; the session ended there
        seen.ShouldBe(10);
    }

    /// <summary> The waiting command is slow to go on, so the time that ran for the room must not end the session </summary>
    [Fact]
    public async Task RoomThatArrives_EndsTheTimeForIt()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        Task<CommandOutcome> waiting = HciDevices.SetAddressAsync(device);
        _time.Run(Timeout - Step);

        // The command cannot go on while the lock is held
        lock (device.Host.Session.Lock)
        {
            device.Host.Commands.OnAnswer(HciOpCode.None, 1, HciCommandStatus.Success, []);
            _time.Run(Timeout);
            device.Host.Session.Failure.ShouldBeNull();
        }

        (await waiting.WithWatchdog()).IsAccepted.ShouldBeTrue();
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

    [Fact]
    public async Task TheLongestTimeout_FitsTheTimer()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(
            controller,
            0,
            new HciSettings { CommandTimeout = TimeSpan.FromDays(30) },
            TimeProvider.System,
            null
        );

        await device.InitializeAsync(Token).WithWatchdog();
    }
}
