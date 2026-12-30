using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> How a link ends, in both roles, and that nothing of it reaches the next one on its handle </summary>
public sealed class ConnectionEndTests
{
    private const HciOpCode Disconnect = HciOpCode.HCI_Disconnect;
    private const ushort Handle = 0x0001;

    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADisconnect_IsSentOnce_AndWaitsForTheEndOfTheLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        var central = new FakeCentral(controller, handle: 0x0002);
        ConnectedCentral connected = await ConnectAsync(adapter, central);
        controller.Answer(Disconnect, _ => [FakeController.CommandStatus(Disconnect)]);
        controller.StartRecording();

        Task[] disconnects =
        [
            peripheral.DisconnectAsync(Token),
            peripheral.DisconnectAsync(Token),
            connected.DisconnectAsync(Token),
            connected.DisconnectAsync(Token),
        ];
        await controller.WaitForCommandAsync(Disconnect, occurrence: 2);
        // Another disconnect would go out before it
        await adapter.SetRandomAddressAsync(HciAdapter.Address, Token);

        controller.Commands.ShouldBe([Disconnect, Disconnect, HciOpCode.HCI_LE_Set_Random_Address]);
        disconnects.ShouldAllBe(disconnect => !disconnect.IsCompleted);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await central.DisconnectAsync();
        await Task.WhenAll(disconnects).WithWatchdog();
        (await peripheral.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await connected.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    [Theory]
    [InlineData(HciCommandStatus.RemoteUserTerminatedConnection, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.ConnectionTerminatedByLocalHost, DisconnectReason.LocalRequest)]
    [InlineData(HciCommandStatus.ConnectionTimeout, DisconnectReason.LinkLost)]
    // A reason the library does not know does not say that anyone asked
    [InlineData((HciCommandStatus)0xF0, DisconnectReason.LinkLost)]
    internal async Task ALinkThatGoesDown_EndsItsConnectionWithTheReason(
        HciCommandStatus reason,
        DisconnectReason expected
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        await using ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        var central = new FakeCentral(controller, handle: 0x0002);
        ConnectedCentral connected = await ConnectAsync(adapter, central);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle, reason));
        await central.DisconnectAsync(reason);

        var end = new DisconnectInfo(expected, (int)reason);
        (await peripheral.Disconnected.WithWatchdog()).ShouldBe(end);
        (await connected.Disconnected.WithWatchdog()).ShouldBe(end);
    }

    /// <summary> Both sides disconnect at the same time; the controller reports the end before its refusal, or not at all </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectingALinkTheControllerDoesNotKnowAnyMore_EndsAtOnce(bool isEndReported)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        HciMessage end = HciMessages.HciDisconnectionCompleteEvent(Handle);
        HciMessage refusal = FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier);
        controller.Answer(Disconnect, _ => isEndReported ? [end, refusal] : [refusal]);

        await connection.DisconnectAsync(Token).WithWatchdog();

        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        // Nothing is left to take down
        controller.StartRecording();
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        controller.Commands.ShouldNotContain(Disconnect);
    }

    /// <summary> The controller may refuse because the peer ends the link at the same moment, so that end still comes </summary>
    [Theory]
    [InlineData(HciCommandStatus.Success)]
    [InlineData(HciCommandStatus.CommandDisallowed)]
    internal async Task ADisconnectThatWasAcceptedOrRefused_WaitsAsLongAsThePeerMayStaySilent(HciCommandStatus answer)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);
        ConnectedCentral connected = await ConnectAsync(adapter, central);
        // The central moves the link to a supervision timeout of 20 s, longer than any command takes
        await controller.PushAsync(
            HciMessage.LeEventToHost(
                new HciLeConnectionUpdateCompleteEvent
                {
                    SubEventCode = HciLeMetaSubEventType.HCI_LE_Connection_Update_Complete,
                    Status = HciCommandStatus.Success,
                    ConnectionHandle = Handle,
                    ConnectionInterval = 0x0028,
                    PeripheralLatency = 0x0000,
                    SupervisionTimeout = 0x07D0,
                }
            )
        );
        controller.Hold(Disconnect);
        controller.StartRecording();

        Task disconnecting = connected.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect);
        await controller.PushAsync(FakeController.CommandStatus(Disconnect, answer));
        DateTimeOffset end = _time.GetUtcNow() + TimeSpan.FromSeconds(20);
        await Watchdog.UntilAsync(() => _time.GetUtcNow() >= end, step: () => _time.Advance(TimeSpan.FromSeconds(0.2)));
        disconnecting.IsCompleted.ShouldBeFalse();
        // The controller gives up on the acknowledgement
        await central.DisconnectAsync(HciCommandStatus.ConnectionTimeout);

        await disconnecting.WithWatchdog();
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        adapter.Closed.IsCompleted.ShouldBeFalse();
        controller.Commands.ShouldBe([Disconnect]);
    }

    /// <summary> What the host knows of its links is wrong from then on </summary>
    [Fact]
    public async Task ADisconnectWhoseEndIsNeverReported_LosesTheAdapter()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        ConnectedCentral central = await ConnectAsync(adapter, new FakeCentral(controller, 0x0001));
        ConnectedCentral other = await ConnectAsync(adapter, new FakeCentral(controller, 0x0002));
        controller.Answer(Disconnect, _ => [FakeController.CommandStatus(Disconnect)]);

        Task disconnecting = central.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnecting, _time);

        await disconnecting;
        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull();
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await other.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
    }

    /// <summary> A controller uses its handles again. When it never reported the end of the old link, the new one tells of it </summary>
    [Theory]
    [InlineData(true, DisconnectReason.RemoteRequest)]
    [InlineData(false, DisconnectReason.LinkLost)]
    public async Task TheNextLinkOnAHandle_StartsWithTheDefaultMtuAndEveryBuffer(
        bool isEndReported,
        DisconnectReason expected
    )
    {
        // The value of the device name comes after the GAP service and its declaration
        const byte deviceNameHandle = 0x03;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        adapter.Peripheral.DeviceName = new string('n', 100);
        ConnectedPeripheral old = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        // The old link has a larger MTU, and its answers hold the 3 buffers of the controller
        controller.CompletePacketsAutomatically = false;
        for (var i = 0; i < 4; i++)
            await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 200 }));
        controller.StartRecording();

        if (isEndReported)
            await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        var next = new FakeCentral(controller, Handle);
        ConnectedCentral connected = await ConnectAsync(adapter, next);
        for (var i = 0; i < 3; i++)
            await next.SendAsync((byte)AttOpCode.ATT_READ_REQ, deviceNameHandle, 0x00);

        // Each answer is as long as the default MTU of 23 allows, after an ACL and an L2CAP header of 4 bytes
        controller.AclPackets.Select(sent => sent.Packet.Length).ShouldBe([4 + 4 + 23, 4 + 4 + 23, 4 + 4 + 23]);
        (await old.Disconnected.WithWatchdog()).Reason.ShouldBe(expected);
        connected.Disconnected.IsCompleted.ShouldBeFalse();
        controller.Commands.ShouldNotContain(Disconnect);
    }

    private static async Task<ConnectedCentral> ConnectAsync(BleAdapter adapter, FakeCentral central)
    {
        await central.ConnectAsync();
        return adapter.Peripheral.ConnectedCentrals.Single(connected => connected.Address == central.Address);
    }
}
