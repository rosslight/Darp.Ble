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

        await link.DisconnectAsync().WithWatchdog();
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
        Task ending = old.DisconnectAsync();
        IHciPacket packet = await transport.HeldBack.WithWatchdog();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(15, HciCommandStatus.RemoteUserTerminatedConnection)
        );
        await ending.WithWatchdog();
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
        Task disconnecting = link.DisconnectAsync();
        await Watchdog.UntilAsync(() =>
            logs.Entries.Any(entry => entry.Message.Contains("HCI_DISCONNECT_COMMAND", StringComparison.Ordinal))
        );
        // It is logged right before it looks for room
        await Task.Delay(50, Token);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(1));
        await disconnecting.WithWatchdog();
        _time.Run(HciSettings.Default.CommandTimeout * 2);

        device.Host.Session.Failure.ShouldBeNull();
        other.IsDown.ShouldBeFalse();
        controller.Commands.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(HciCommandStatus.Success)]
    [InlineData(HciCommandStatus.CommandDisallowed)]
    internal async Task ADisconnectWithoutAnEnd_LosesTheAdapter(HciCommandStatus answer)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        await new FakeCentral(controller, 1).ConnectAsync();
        await new FakeCentral(controller, 2).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.First();
        ConnectedCentral other = adapter.Peripheral.ConnectedCentrals.Last();
        controller.Answer(Disconnect, _ => [FakeController.CommandStatus(Disconnect, answer)]);

        Task disconnecting = central.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnecting, _time);

        await disconnecting.WithWatchdog();
        BleException? loss = await adapter.Closed.WithWatchdog();
        loss.ShouldNotBeNull().Message.ShouldContain("0x001");
        loss.Message.Contains(nameof(HciCommandStatus.CommandDisallowed), StringComparison.Ordinal)
            .ShouldBe(answer is HciCommandStatus.CommandDisallowed);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await other.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
    }

    /// <summary> A peer that does not acknowledge the disconnect lets the link end only after its supervision timeout, as last agreed with it </summary>
    [Theory]
    [InlineData(HciCommandStatus.Success, 10)]
    // The update failed, so the link keeps the 5 s it came up with
    [InlineData(HciCommandStatus.UnacceptableConnectionParameters, 5)]
    internal async Task TheEndOfALink_MayTakeItsSupervisionTimeoutAndTheCommandTimeout(
        HciCommandStatus update,
        int supervision
    )
    {
        TimeSpan limit = TimeSpan.FromSeconds(supervision) + HciSettings.Default.CommandTimeout;
        TimeSpan rest = TimeSpan.FromMilliseconds(100);
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        await new FakeCentral(controller, 1).ConnectAsync();
        await controller.PushAsync(
            HciMessage.LeEventToHost(
                new HciLeConnectionUpdateCompleteEvent
                {
                    SubEventCode = HciLeMetaSubEventType.HCI_LE_Connection_Update_Complete,
                    Status = update,
                    ConnectionHandle = 1,
                    ConnectionInterval = 0x0050,
                    PeripheralLatency = 0,
                    SupervisionTimeout = 1000,
                }
            )
        );
        controller.Hold(Disconnect);
        Task disconnecting = adapter.Peripheral.ConnectedCentrals.Single().DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect).WithWatchdog();
        // The time for the answer comes on top
        _time.Run(TimeSpan.FromSeconds(1));
        await controller.PushAsync(FakeController.CommandStatus(Disconnect));
        // Long enough for the wait to start
        await Task.Delay(50, Token);

        _time.Run(limit - rest);
        await Task.Delay(50, Token);
        adapter.Closed.IsCompleted.ShouldBeFalse();
        _time.Run(rest);

        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull();
        await disconnecting.WithWatchdog();
    }

    [Fact]
    public async Task ARefusedDisconnect_WaitsForTheEndOfTheLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        var peer = new FakeCentral(controller, 1);
        await peer.ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.Answer(Disconnect, _ =>
            [FakeController.CommandStatus(Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        Task disconnecting = central.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect).WithWatchdog();
        // Long enough for the refusal to arrive
        await Task.Delay(50, Token);
        disconnecting.IsCompleted.ShouldBeFalse();

        await peer.DisconnectAsync();

        await disconnecting.WithWatchdog();
        adapter.Closed.IsCompleted.ShouldBeFalse();
        controller.Commands.ShouldBe([Disconnect]);
    }
}
