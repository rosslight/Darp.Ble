using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The failure table of the core </summary>
public sealed class HostCoreTests
{
    private const HciOpCode Address = HciOpCode.HCI_LE_Set_Random_Address;
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
    private static readonly TimeSpan Timeout = HciSettings.Default.CommandTimeout;
    private static readonly TimeSpan Step = Timeout / 10;
    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<HciDevice> DeviceAsync(FakeController controller, ILoggerFactory? logger = null)
    {
        var device = new HciDevice(controller, 0, HciSettings.Default, _time, logger);
        await device.InitializeAsync(Token);
        controller.StartRecording();
        return device;
    }

    private static async Task<CommandOutcome> SetAddressAsync(
        HciDevice device,
        Action<CommandOutcome>? onAnswered = null,
        CancellationToken cancellationToken = default
    ) =>
        (
            await device.Host.RunCommandAsync<HciLeSetRandomAddressCommand, HciLeSetRandomAddressResult>(
                new HciLeSetRandomAddressCommand(1),
                onAnswered,
                cancellationToken
            )
        ).Outcome;

    [Fact]
    public async Task AnAnswer_IsHandledBeforeTheNextEvent_HoweverLateTheCallerGoesOn()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        var order = new List<string>();
        using IDisposable subscription = device.Host.Subscribe(new UpListener(_ => order.Add("event")));
        controller.Answer(Address, _ =>
            [HciMessage.CommandCompleteEventToHost("01052000"), HciAdapter.ConnectionComplete(1)]
        );

        CommandOutcome outcome = await SetAddressAsync(device, _ => order.Add("answer"), Token).WithWatchdog();
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));

        outcome.Result.ShouldBe(CommandResult.Accepted);
        order.ShouldBe(["answer", "event"]);
    }

    [Fact]
    public async Task ALoggerThatThrowsBeforeTheSending_LeavesTheWayFree()
    {
        await using var controller = new FakeController();
        var throws = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (throws && entry.Message.Contains("_COMMAND", StringComparison.Ordinal))
                throw new InvalidOperationException("log");
        });
        await using HciDevice device = await DeviceAsync(controller, logger);
        throws = true;
        await Should.ThrowAsync<InvalidOperationException>(SetAddressAsync(device).WithWatchdog());
        throws = false;

        (await SetAddressAsync(device).WithWatchdog()).IsAccepted.ShouldBeTrue();
        controller.Commands.ShouldBe([Address]);
    }

    [Fact]
    public async Task ALoggerThatThrowsAtTheAnswer_DoesNotHideWhatTheControllerDid()
    {
        await using var controller = new FakeController();
        var throws = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (throws && entry.Message.Contains("_EVENT", StringComparison.Ordinal))
                throw new InvalidOperationException("log");
        });
        await using HciDevice device = await DeviceAsync(controller, logger);
        throws = true;

        (await SetAddressAsync(device).WithWatchdog()).IsAccepted.ShouldBeTrue();
        (await SetAddressAsync(device).WithWatchdog()).IsAccepted.ShouldBeTrue();
    }

    [Fact]
    public async Task ATransportThatDoesNotTakeACommand_EndsTheSession()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();

        // The fake controller throws for a command it does not know
        CommandOutcome outcome = await device
            .Host.SendCommandAsync(new HciReadRssiProbe(), null, null, null, Token)
            .WithWatchdog();

        outcome.Result.ShouldBe(CommandResult.Unanswered);
        (await link.Ended.WithWatchdog()).Failure.ShouldBeOfType<InvalidOperationException>();
        (await SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    [Fact]
    public async Task ACommandWithoutAnAnswer_EndsTheSession_AndEveryOwnerIsTold_AlsoWhenOneThrows()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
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
        Task<CommandOutcome> sent = SetAddressAsync(device);
        Task<CommandOutcome> waiting = SetAddressAsync(device);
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

    /// <summary> The waiting command is slow to go on, so the time that ran for the room must not end the session </summary>
    [Fact]
    public async Task RoomThatArrives_EndsTheTimeForIt()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        Task<CommandOutcome> waiting = SetAddressAsync(device);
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
    public async Task ALinkReportedDuringTheSetup_IsIgnored()
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_LE_Set_Event_Mask);
        Task<HciDevice> opening = DeviceAsync(controller);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Event_Mask);

        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01012000"));

        await using HciDevice device = await opening.WithWatchdog();
        device.TryGetConnection(1, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task AControllerThatOnlyReportsEvents_IsStillSilent()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        controller.Hold(Address);
        Task<CommandOutcome> sent = SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);

        for (var i = 0; i < 51 && !sent.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        }

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task AControllerWithoutRoom_EndsTheSession_OnlyOnceACommandWaits()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        _time.Run(TimeSpan.FromMinutes(1));
        device.Host.Session.Failure.ShouldBeNull();
        using var cancelled = new CancellationTokenSource();
        Task<CommandOutcome> given = SetAddressAsync(device, cancellationToken: cancelled.Token);
        await cancelled.CancelAsync();
        (await given.WithWatchdog()).Result.ShouldBe(CommandResult.Cancelled);
        _time.Run(TimeSpan.FromMinutes(1));
        device.Host.Session.Failure.ShouldBeNull();

        Task<CommandOutcome> waiting = SetAddressAsync(device);
        _time.Run(Timeout - Step);
        _time.Run(Step);

        (await waiting.WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
        controller.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelledCommand_IsNotSent_AndASentOneTellsItsOutcome()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        controller.Hold(Address);
        using var cancelled = new CancellationTokenSource();
        Task<CommandOutcome> sent = SetAddressAsync(device, cancellationToken: cancelled.Token);
        Task<CommandOutcome> waiting = SetAddressAsync(device, cancellationToken: cancelled.Token);
        await controller.WaitForCommandAsync(Address);
        await cancelled.CancelAsync();

        (await waiting.WithWatchdog()).Result.ShouldBe(CommandResult.Cancelled);
        sent.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));

        CommandOutcome outcome = await sent.WithWatchdog();
        outcome.IsRefusedWith(HciCommandStatus.CommandDisallowed).ShouldBeTrue();
        controller.Commands.ShouldBe([Address]);
    }

    [Fact]
    public async Task ClosingADevice_EndsACommandAtOnce()
    {
        await using var controller = new FakeController();
        HciDevice device = await DeviceAsync(controller);
        controller.Hold(Address);
        Task<CommandOutcome> sent = SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);

        await device.DisposeAsync();

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task ARefusalThatOvertakesTheEndOfTheLink_EndsItOnce()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        var ends = 0;
        link.OnEnded = _ => ends++;
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [
                FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier),
                HciMessages.HciDisconnectionCompleteEvent(1),
            ]
        );

        (await link.DisconnectAsync().WithWatchdog()).Result.ShouldBe(DisconnectResult.Down);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));

        ends.ShouldBe(1);
        device.TryGetConnection(1, out AclConnection? next).ShouldBeTrue();
        next.ShouldNotBe(link);
        next.IsDown.ShouldBeFalse();
    }

    [Fact]
    public async Task ALinkOnAKnownHandle_IsANewOne_AndTheOldOneEndsFirst()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? old).ShouldBeTrue();
        var order = new List<string>();
        old.OnEnded = _ => order.Add("end");
        using IDisposable subscription = device.Host.Subscribe(new UpListener(_ => order.Add("up")));

        await controller.PushAsync(HciAdapter.ConnectionComplete(1));

        order.ShouldBe(["end", "up"]);
        device.TryGetConnection(1, out AclConnection? next).ShouldBeTrue();
        next.ShouldNotBe(old);
    }

    [Fact]
    public async Task ARefusedDisconnect_IsNotTheEndOfTheCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            autoRestart: true,
            cancellationToken: Token
        );
        await new FakeCentral(controller, 1).ConnectAsync(advertisingHandle: 0);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        controller.StartRecording();

        await Should.ThrowAsync<BleException>(central.DisconnectAsync(Token).WithWatchdog());
        await Task.Delay(100, Token);

        central.Disconnected.IsCompleted.ShouldBeFalse();
        adapter.Peripheral.ConnectedCentrals.ShouldBe([central]);
        controller.Commands.ShouldNotContain(Enable);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(1));
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        await controller.WaitForCommandAsync(Enable).WithWatchdog();
    }

    [Fact]
    public async Task ADisconnectWithoutAnEnd_FailsAlone_AndTheNextTryWorks()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        Task<DisconnectOutcome> disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, _time);

        (await disconnecting).Result.ShouldBe(DisconnectResult.NotReported);
        device.Host.Session.Failure.ShouldBeNull();
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier)]
        );
        (await link.DisconnectAsync().WithWatchdog()).Result.ShouldBe(DisconnectResult.Down);
    }

    [Fact]
    public async Task ARefusedConnect_IsBusy_AndTheNextOneWorks_WhenItOvertookTheEndOfTheLastLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        ConnectedPeripheral first = await HciAdapter.ConnectAsync(adapter, controller);
        controller.Answer(Connect, _ => [FakeController.CommandStatus(Connect, HciCommandStatus.ConnectionAlreadyExists)]);

        BleConnectException refused = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WithWatchdog()
        );
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(1));
        controller.Answer(Connect, _ => [FakeController.CommandStatus(Connect)]);
        controller.StartRecording();
        await HciAdapter.ConnectAsync(adapter, controller);

        refused.Kind.ShouldBe(BleConnectErrorKind.Busy);
        first.Disconnected.IsCompleted.ShouldBeTrue();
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

    /// <summary> The end that comes while a link is announced waits for the announcement </summary>
    [Fact]
    public async Task AFailureWhileALinkIsAnnounced_EndsItAfterwards()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        var order = new List<string>();
        using IDisposable subscription = device.Host.Subscribe(
            new UpListener(evt =>
            {
                device.TryGetConnection(evt.ConnectionHandle, out AclConnection? link).ShouldBeTrue();
                Task.Run(() => controller.Fail(new IOException("gone")), Token).Wait(Token);
                link.OnEnded = _ => order.Add("end");
                order.Add("up");
            })
        );

        await controller.PushAsync(HciAdapter.ConnectionComplete(1));

        order.ShouldBe(["up", "end"]);
    }

    /// <summary> The buffers of the link that ends first must not let data of the other one out </summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task ATransportThatFails_LetsNoWaitingDataOut(ushort full, ushort waits)
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciAdapter.ConnectionComplete(2));
        device.TryGetConnection(full, out AclConnection? first).ShouldBeTrue();
        device.TryGetConnection(waits, out AclConnection? second).ShouldBeTrue();
        controller.CompletePacketsAutomatically = false;
        var write = new AttWriteCmd { Handle = 0x0003, Value = new byte[1] };
        for (var i = 0; i < 3; i++)
            await first.SendGattPacketAsync(write, onHandOff: null, Token);
        Task waiting = second.SendGattPacketAsync(write, onHandOff: null, Token).AsTask();
        waiting.IsCompleted.ShouldBeFalse();

        controller.Fail(new IOException("gone"));

        await Should.ThrowAsync<HciException>(waiting.WithWatchdog());
    }

    private readonly struct HciReadRssiProbe : IHciCommand
    {
        public static HciOpCode OpCode => (HciOpCode)0xFC01;

        public int GetByteCount() => 0;

        public bool TryWriteLittleEndian(Span<byte> destination) => true;

        public bool TryWriteLittleEndian(Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            return true;
        }

        public bool TryWriteBigEndian(Span<byte> destination) => throw new NotSupportedException();

        public bool TryWriteBigEndian(Span<byte> destination, out int bytesWritten) =>
            throw new NotSupportedException();
    }
}

/// <summary> Hears of every link that comes up </summary>
internal sealed partial class UpListener(Action<HciLeEnhancedConnectionCompleteV1Event> onUp)
{
    private readonly Action<HciLeEnhancedConnectionCompleteV1Event> _onUp = onUp;

    [MessageSink]
    private void OnConnectionComplete(HciLeEnhancedConnectionCompleteV1Event evt) => _onUp(evt);
}
