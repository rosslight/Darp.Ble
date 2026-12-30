using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Taking links down, in both roles </summary>
public sealed class DisconnectTests
{
    private const ushort Handle = 0x0001;

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ADisconnectTheControllerAccepted_WaitsForTheEndOfTheLink(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        Task attempt = link.DisconnectAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        link.Disconnected.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await attempt.WaitAsync(Watchdog, Token);
        (await link.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
        DisconnectCount(controller).ShouldBe(1);
    }

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    // What the host of the peer can give as its reason (Core Vol 4 Part E 7.1.6)
    [InlineData(HciCommandStatus.AuthenticationFailure, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.RemoteUserTerminatedConnection, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.RemoteDeviceTerminatedConnectionDueToLowResources, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.RemoteDeviceTerminatedConnectionDueToPowerOff, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.UnsupportedRemoteFeature, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.PairingWithUnitKeyNotSupported, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.UnacceptableConnectionParameters, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.ConnectionTerminatedByLocalHost, DisconnectReason.LocalRequest)]
    // The controller gave the link up
    [InlineData(HciCommandStatus.ConnectionTimeout, DisconnectReason.LinkLost)]
    [InlineData((HciCommandStatus)0x22, DisconnectReason.LinkLost)] // LL Response Timeout
    [InlineData((HciCommandStatus)0x28, DisconnectReason.LinkLost)] // Instant Passed
    [InlineData((HciCommandStatus)0x2A, DisconnectReason.LinkLost)] // Different Transaction Collision
    [InlineData((HciCommandStatus)0x3D, DisconnectReason.LinkLost)] // Terminated Due To MIC Failure
    [InlineData(HciCommandStatus.ConnectionFailedToBeEstablishedOrSynchronizationTimeout, DisconnectReason.LinkLost)]
    // A reason the library does not know does not say that anyone asked
    [InlineData((HciCommandStatus)0xF0, DisconnectReason.LinkLost)]
    internal async Task ALinkThatGoesDown_EndsTheConnectionsOfBothRolesWithItsReason(
        HciCommandStatus reason,
        DisconnectReason expected
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        var central = new FakeCentral(controller, handle: 0x0002);
        await central.ConnectAsync();
        ConnectedCentral connected = await HciAdapter.WaitForCentralAsync(adapter);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle, reason));
        await central.DisconnectAsync(reason);

        var end = new DisconnectInfo(expected, (int)reason);
        (await peripheral.Disconnected.WaitAsync(Watchdog, Token)).ShouldBe(end);
        (await connected.Disconnected.WaitAsync(Watchdog, Token)).ShouldBe(end);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task DisconnectingALinkTheControllerDoesNotKnow_EndsAtOnce(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [UnknownLink()]);
        // On the real clock, so closing the adapter ends too when the link was not forgotten
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, TimeProvider.System);
        Link link = await ConnectAsync(adapter, controller, role);

        await link.DisconnectAsync().WaitAsync(Watchdog, Token);

        (await link.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
        // Nothing is left to take down
        controller.StartRecording();
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
    }

    /// <summary> The link went down while the disconnect was on its way; its event may come before or after the refusal, or not at all </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central, null)]
    [InlineData(HciLeConnectionRole.Central, true)]
    [InlineData(HciLeConnectionRole.Central, false)]
    [InlineData(HciLeConnectionRole.Peripheral, null)]
    [InlineData(HciLeConnectionRole.Peripheral, true)]
    [InlineData(HciLeConnectionRole.Peripheral, false)]
    internal async Task TheHandleOfALinkTheControllerDoesNotKnow_ServesTheNextLink(
        HciLeConnectionRole role,
        bool? isReportedFirst
    )
    {
        await using var controller = new FakeController();
        HciMessage end = HciMessages.HciDisconnectionCompleteEvent(Handle);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            isReportedFirst switch
            {
                true => [end, UnknownLink()],
                false => [UnknownLink(), end],
                null => [UnknownLink()],
            }
        );
        // On the real clock, so closing the adapter ends too when the link was not forgotten
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, TimeProvider.System);
        Link link = await ConnectAsync(adapter, controller, role);
        // The controller holds the buffers of the link, and more waits for one
        controller.CompletePacketsAutomatically = false;
        for (var i = 0; i < 4; i++)
            await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 100 }));
        await link.DisconnectAsync().WaitAsync(Watchdog, Token);
        controller.StartRecording();

        var next = new FakeCentral(controller, Handle);
        await next.ConnectAsync();

        for (var i = 0; i < 4; i++)
            await next.SendAsync((byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00);
        // All 3 buffers of the controller are free for the next link, and only its last answer waits
        controller.AclPackets.Count.ShouldBe(3);
        adapter.Peripheral.ConnectedCentrals.Select(central => central.Address).ShouldBe([next.Address]);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task DisconnectsAtTheSameTime_ShareOneCommand(HciLeConnectionRole role)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        Link link = await ConnectAsync(adapter, controller, role);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        Task[] both = [link.DisconnectAsync(), link.DisconnectAsync()];
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        // Long enough for another command
        await Task.Delay(50, Token);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await Task.WhenAll(both).WaitAsync(Watchdog, Token);

        DisconnectCount(controller).ShouldBe(1);
    }

    private static int DisconnectCount(FakeController controller) =>
        controller.Commands.Count(opCode => opCode is HciOpCode.HCI_Disconnect);

    /// <summary> The controller refuses a disconnect because it has no link with the handle </summary>
    private static HciMessage UnknownLink() =>
        FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier);

    /// <summary> Connects the adapter in the given role to a peer on <see cref="Handle"/> </summary>
    private static async Task<Link> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        HciLeConnectionRole role,
        ushort handle = Handle
    )
    {
        if (role is HciLeConnectionRole.Central)
        {
            ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller, handle);
            return new Link(() => peripheral.DisconnectAsync(Token), peripheral.Disconnected);
        }
        ConnectedCentral central = await ConnectCentralAsync(adapter, controller, handle);
        return new Link(() => central.DisconnectAsync(Token), central.Disconnected);
    }

    /// <summary> Lets a central of its own address connect </summary>
    private static async Task<ConnectedCentral> ConnectCentralAsync(
        BleAdapter adapter,
        FakeController controller,
        ushort handle
    )
    {
        var peer = BleAddress.CreateRandomAddress((Data.UInt48)(0xA1A2A3A4A500UL + handle));
        await controller.PushAsync(
            HciAdapter.ConnectionComplete(handle, role: HciLeConnectionRole.Peripheral, peer: peer)
        );
        return await HciAdapter.WaitForCentralAsync(adapter, peer);
    }

    /// <summary> What the app has of a connection, in either role </summary>
    private sealed record Link(Func<Task> DisconnectAsync, Task<DisconnectInfo> Disconnected);
}
