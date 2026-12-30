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

/// <summary> A link ends once, and only when it is down </summary>
public sealed class LinkEndTests
{
    private const HciOpCode Disconnect = HciOpCode.HCI_Disconnect;
    private const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;

    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> Otherwise it would stay up, and its peer could not be connected again </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ALinkNobodyTakes_IsTakenDown(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, _time, loggerFactory: null);
        await device.InitializeAsync(Token);

        await controller.PushAsync(HciAdapter.ConnectionComplete(1, role: role));

        HciMessage disconnect = await controller.WaitForCommandAsync(Disconnect).WithWatchdog();
        // Behind the opcode (2) and the length (1)
        BitConverter.ToUInt16(disconnect.PduBytes, 3).ShouldBe((ushort)1);
    }

    /// <summary> Closing the adapter in answer to the log asks for another try, and would otherwise join the one that failed </summary>
    [Fact]
    public async Task ALinkIsLoggedToStayUp_OnlyOnceItsTryIsOver()
    {
        await using var controller = new FakeController();
        controller.Answer(Disconnect, _ =>
            [FakeController.CommandStatus(Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        AclConnection? link = null;
        var secondTry = new TaskCompletionSource<Task<DisconnectOutcome>>();
        using var logs = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "UnownedLinkStaysUp" && link is not null && !secondTry.Task.IsCompleted)
                secondTry.SetResult(link.DisconnectAsync());
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, _time, logs);
        device.Host.Subscribe(new UpListener(evt => device.TryGetConnection(evt.ConnectionHandle, out link)));
        await device.InitializeAsync(Token);
        controller.StartRecording();

        await controller.PushAsync(HciAdapter.ConnectionComplete(1));

        await (await secondTry.Task.WithWatchdog()).WithWatchdog();
        controller.Commands.ShouldBe([Disconnect, Disconnect]);
        logs.Entries.First(entry => entry.EventId.Name is "UnownedLinkStaysUp")
            .Message.ShouldEndWith(nameof(HciCommandStatus.CommandDisallowed));
    }

    /// <summary> As when the adapter closes and gives up a link of the app, which learned from the outcome that it stays up </summary>
    [Fact]
    public async Task ALinkWhoseOwnerLetsGoOfItDuringTheTry_IsNotLoggedToStayUp()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time, logs);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        controller.Answer(Disconnect, _ =>
        {
            link.OnEnded = null;
            return [FakeController.CommandStatus(Disconnect, HciCommandStatus.CommandDisallowed)];
        });

        (await link.DisconnectAsync().WithWatchdog()).Result.ShouldBe(DisconnectResult.Refused);

        await RestartRig.SettleAsync();
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "UnownedLinkStaysUp");
    }

    [Fact]
    public async Task ARefusalThatOvertakesTheEndOfTheLink_EndsItOnce()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        var ends = 0;
        link.OnEnded = _ => ends++;
        controller.Answer(Disconnect, _ =>
            [
                FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier),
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
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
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
    public async Task ACentralThatIsReportedTwice_HasTwoLinks_AndEachEndsOnce()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        var peer = new FakeCentral(controller, 1);
        await peer.ConnectAsync();
        ConnectedCentral first = adapter.Peripheral.ConnectedCentrals.Single();

        await peer.ConnectAsync();

        await first.Disconnected.WithWatchdog();
        ConnectedCentral second = adapter.Peripheral.ConnectedCentrals.Single();
        second.ShouldNotBeSameAs(first);
        await peer.DisconnectAsync();
        // Twice, too
        await peer.DisconnectAsync();
        await second.Disconnected.WithWatchdog();
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
    }

    /// <summary> The host cannot take a command back that the transport took, so this is what the host accepts </summary>
    [Fact]
    public async Task ADisconnectTheTransportHoldsBack_EndsTheNextLinkOnTheHandle()
    {
        await using var controller = new FakeController();
        var transport = new HeldBackTransport(controller);
        await using HciDevice device = await HciDevices.OpenAsync(transport, _time);
        controller.StartRecording();
        await controller.PushAsync(HciAdapter.ConnectionComplete(15, role: HciLeConnectionRole.Peripheral));
        device.TryGetConnection(15, out AclConnection? old).ShouldBeTrue();
        Task<DisconnectOutcome> ending = old.DisconnectAsync();
        IHciPacket packet = await transport.HeldBack.WithWatchdog();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(15, HciCommandStatus.RemoteUserTerminatedConnection)
        );
        (await ending.WithWatchdog()).Result.ShouldBe(DisconnectResult.Down);
        await controller.PushAsync(
            HciAdapter.ConnectionComplete(15, role: HciLeConnectionRole.Peripheral, peer: HciAdapter.Address)
        );
        device.TryGetConnection(15, out AclConnection? current).ShouldBeTrue();
        current.Ended.IsCompleted.ShouldBeFalse();

        ((ITransportLayer)controller).Enqueue(packet);

        (await current.Ended.WithWatchdog()).Reason.ShouldBe(HciCommandStatus.ConnectionTerminatedByLocalHost);
        device.Host.Session.Failure.ShouldBeNull();
    }

    /// <summary> The state comes first: the handle may belong to another peer once the controller reported the end </summary>
    [Fact]
    public async Task NothingIsSentOnALink_WhileItsOwnerLearnsOfItsEnd()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        Task? sending = null;
        link.OnEnded = _ =>
            sending = link.SendGattPacketAsync(
                    new AttWriteCmd { Handle = 0x0003, Value = new byte[1] },
                    onHandOff: null,
                    Token
                )
                .AsTask();

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(1));

        await Should.ThrowAsync<HciException>(sending.ShouldNotBeNull().WithWatchdog());
        controller.AclPackets.ShouldBeEmpty();
    }

    /// <summary> Nobody needs the command any more, so the room it waited for is none the controller owes </summary>
    [Fact]
    public async Task ADisconnectThatWaitsForRoom_IsWithdrawn_WhenThePeerLeaves()
    {
        await using var controller = new FakeController();
        using var logs = new RecordingLoggerFactory();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time, logs);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciAdapter.ConnectionComplete(2));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        device.TryGetConnection(2, out AclConnection? other).ShouldBeTrue();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        Task<DisconnectOutcome> disconnecting = link.DisconnectAsync();
        await Watchdog.UntilAsync(() =>
            logs.Entries.Any(entry => entry.Message.Contains("HCI_DISCONNECT_COMMAND", StringComparison.Ordinal))
        );
        // It is logged right before it looks for room
        await Task.Delay(50, Token);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(1));
        (await disconnecting.WithWatchdog()).Result.ShouldBe(DisconnectResult.Down);
        _time.Run(HciSettings.Default.CommandTimeout * 2);

        device.Host.Session.Failure.ShouldBeNull();
        other.IsDown.ShouldBeFalse();
        controller.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADisconnectWithoutAnEnd_FailsAlone_AndTheNextTryWorks()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        controller.Answer(Disconnect, _ => [FakeController.CommandStatus(Disconnect)]);
        Task<DisconnectOutcome> disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, _time);

        (await disconnecting).Result.ShouldBe(DisconnectResult.NotReported);
        device.Host.Session.Failure.ShouldBeNull();
        controller.Answer(Disconnect, _ =>
            [FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier)]
        );
        (await link.DisconnectAsync().WithWatchdog()).Result.ShouldBe(DisconnectResult.Down);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADisconnectWithoutAnEnd_LeavesTheCentralConnected_UntilATryThatWorks(bool isFailed)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        await new FakeCentral(controller, 1).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.Answer(Disconnect, _ =>
            isFailed
                ?
                [
                    FakeController.CommandStatus(Disconnect),
                    HciMessages.HciDisconnectionCompleteEvent(1, status: HciCommandStatus.CommandDisallowed),
                ]
                : [FakeController.CommandStatus(Disconnect)]
        );
        Task first = central.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(first, _time);
        BleException exception = await Should.ThrowAsync<BleException>(first.WithWatchdog());
        exception.IsTransient.ShouldBeTrue();
        central.Disconnected.IsCompleted.ShouldBeFalse();
        adapter.Peripheral.ConnectedCentrals.ShouldBe([central]);
        controller.Answer(Disconnect, _ =>
            [FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier)]
        );
        await central.DisconnectAsync(Token).WithWatchdog();
        await central.Disconnected.WithWatchdog();
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        // The driver says itself that a further try can work
        exception.InnerException.ShouldBeOfType<BleException>().IsTransient.ShouldBeTrue();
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
        controller.Answer(Disconnect, _ =>
            [FakeController.CommandStatus(Disconnect, HciCommandStatus.CommandDisallowed)]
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
    public async Task ARefusedDisconnect_FailsForAllWhoShareIt_AndTheNextOneIsSentAgain()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        var peer = new FakeCentral(controller, 1);
        await peer.ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.Hold(Disconnect);
        Task a = central.DisconnectAsync(Token);
        Task b = central.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect).WithWatchdog();
        await controller.PushAsync(FakeController.CommandStatus(Disconnect, HciCommandStatus.CommandDisallowed));
        await Should.ThrowAsync<BleException>(a.WithWatchdog());
        await Should.ThrowAsync<BleException>(b.WithWatchdog());
        await central.Released.WithWatchdog();
        central.Disconnected.IsCompleted.ShouldBeFalse();

        Task retry = central.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect, 2).WithWatchdog();
        await peer.DisconnectAsync();
        await controller.PushAsync(
            FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier)
        );
        await retry.WithWatchdog();
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        controller.Commands.ShouldBe([Disconnect, Disconnect]);
    }
}
