using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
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
    internal async Task ALinkThatStayedUpAfterARefusal_IsDisconnectedOnceTheControllerReportsItsEnd(
        HciLeConnectionRole role
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        RefuseNextDisconnect(controller);
        await Should.ThrowAsync<BleException>(link.DisconnectAsync().WaitAsync(Watchdog, Token));
        link.Disconnected.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        (await link.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
        DisconnectCount(controller).ShouldBe(1);
    }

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
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);
        link.Disconnected.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await attempt.WaitAsync(Watchdog, Token);
        (await link.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
        DisconnectCount(controller).ShouldBe(1);
    }

    [Fact]
    public async Task ALinkGivenUp_MayGoDownWhileTheAdapterStillClosesAnother()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link first = await ConnectAsync(adapter, controller, HciLeConnectionRole.Central);
        Link second = await ConnectAsync(adapter, controller, HciLeConnectionRole.Peripheral, 2);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        Task pending = second.DisconnectAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);
        RefuseNextDisconnect(controller);
        Task closing = adapter.DisposeAsync().AsTask();
        (await first.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LocalRequest);
        closing.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(2));
        await Task.WhenAll(pending, closing).WaitAsync(Watchdog, Token);
    }

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ADisconnectWaitingBehindACommand_IsNotSent_OnceItsLinkWentDown(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task earlierCommand = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        Task disconnecting = link.DisconnectAsync();
        // Long enough for the disconnect to queue behind the command
        await Task.Delay(50, Token);

        // The peer is faster, and the controller gives the handle to the next link
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        var next = new FakeCentral(controller, Handle);
        await next.ConnectAsync();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await earlierCommand;
        await disconnecting.WaitAsync(Watchdog, Token);

        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        adapter.Peripheral.ConnectedCentrals.Select(central => central.Address).ShouldBe([next.Address]);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task AFailedDisconnectionComplete_LeavesTheConnectionUsable(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);

        await controller.PushAsync(FailedDisconnection());
        await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 100 }));

        HciMessage answer = await controller.ReadAclAsync(Token).AsTask().WaitAsync(Watchdog, Token);
        // ACL header (4), L2CAP header (4), then the ATT PDU
        answer.PduBytes[8].ShouldBe((byte)AttOpCode.ATT_EXCHANGE_MTU_RSP);
        link.Disconnected.IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ADisconnectTheControllerRefuses_FailsAtOnceWithItsStatus(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        RefuseNextDisconnect(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);

        BleException exception = await Should.ThrowAsync<BleException>(() =>
            link.DisconnectAsync().WaitAsync(Watchdog, Token)
        );

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
    }

    /// <summary> The controller accepted, but the link stays up: the caller learns it once the time for the end is over </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ADisconnectThatIsAcceptedAndFailsLater_Fails(HciLeConnectionRole role)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect), FailedDisconnection()]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        Link link = await ConnectAsync(adapter, controller, role);

        Task disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, time);

        await Should.ThrowAsync<BleException>(disconnecting.WaitAsync(Watchdog, Token));
        AcceptDisconnects(controller);
        await link.DisconnectAsync().WaitAsync(Watchdog, Token);
    }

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
        ConnectedCentral connected = await WaitForCentralAsync(adapter);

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

    /// <summary> The controller answers in the order in which things happened: the end, the next link on the handle, the refusal </summary>
    [Fact]
    public async Task ARefusalThatComesAfterTheNextLinkOnTheHandle_LeavesThatLinkUp()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [
                HciMessages.HciDisconnectionCompleteEvent(Handle),
                HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral),
                UnknownLink(),
            ]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, HciLeConnectionRole.Central);

        await link.DisconnectAsync().WaitAsync(Watchdog, Token);

        await ShouldBeServedAsync(controller, Handle);
        adapter.Peripheral.ConnectedCentrals.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ATransportLostWhileDisconnecting_IsTheEndOfTheConnection(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        Task disconnecting = link.DisconnectAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);

        controller.Fail(new IOException("The serial port is gone"));

        await disconnecting.WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task AWithdrawnDisconnect_DoesNotRunTheAppsCodeOnTheReadLoop()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));
        ConnectedCentral central = await WaitForCentralAsync(adapter);
        using var release = new ManualResetEventSlim();
        central.GetOrAddState(() => new BlockingState(release));
        // The controller has no room for the disconnect
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        Task disconnecting = central.DisconnectAsync(Token);
        await Task.Delay(50, Token);

        try
        {
            await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle)).WaitAsync(Watchdog, Token);
            await disconnecting.WaitAsync(Watchdog, Token);
        }
        finally
        {
            release.Set();
        }
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ATransportThatRefusesAnAclPacket_EndsTheConnection(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        controller.AclFailure = new IOException("The port is gone");

        // The connection answers the peer's request
        await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 100 }));

        (await link.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.TransportLost);
    }

    [Fact]
    public async Task DisconnectingACentralWhoseAttTimeoutTakesTheLinkDown_WaitsForThatDisconnect()
    {
        const byte serviceChangedCccd = 0x09;
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        var central = new FakeCentral(controller, Handle);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);
        await central.RequestAsync(0x12, serviceChangedCccd, 0x00, 0x02, 0x00);
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token);
        await central.NextAnswerAsync();
        // The central does not acknowledge, and the controller refuses a second disconnect meanwhile
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
        {
            controller.Answer(HciOpCode.HCI_Disconnect, _ =>
                [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
            );
            return [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)];
        });
        time.Advance(TimeSpan.FromSeconds(30));
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);

        Task disconnecting = connected.DisconnectAsync(Token);
        await Task.Delay(50, Token);
        await central.DisconnectAsync(HciCommandStatus.ConnectionTimeout);

        await disconnecting.WaitAsync(Watchdog, Token);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ADisconnectThatFailed_CanBeTriedAgain(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        RefuseNextDisconnect(controller);
        await Should.ThrowAsync<BleException>(() => link.DisconnectAsync().WaitAsync(Watchdog, Token));

        await link.DisconnectAsync().WaitAsync(Watchdog, Token);

        DisconnectCount(controller).ShouldBe(2);
        // Now the link is down, so there is nothing left to do
        await link.DisconnectAsync().WaitAsync(Watchdog, Token);
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);
        DisconnectCount(controller).ShouldBe(2);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task AnotherTryAfterTheLinkWentDownByItself_SucceedsAndLeavesTheNextLinkOnItsHandleUp(
        HciLeConnectionRole role
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        RefuseNextDisconnect(controller);
        await Should.ThrowAsync<BleException>(() => link.DisconnectAsync().WaitAsync(Watchdog, Token));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        var next = new FakeCentral(controller, Handle);
        await next.ConnectAsync();

        await link.DisconnectAsync().WaitAsync(Watchdog, Token);

        DisconnectCount(controller).ShouldBe(1);
        adapter.Peripheral.ConnectedCentrals.Select(central => central.Address).ShouldBe([next.Address]);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task DisconnectsAtTheSameTime_ShareOneCommand_AlsoWhenTheyTryAgain(HciLeConnectionRole role)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        Link link = await ConnectAsync(adapter, controller, role);
        // Each is accepted, and its Disconnection Complete follows later
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        Task[] first = [link.DisconnectAsync(), link.DisconnectAsync()];
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);
        await controller.PushAsync(FailedDisconnection());
        await HciAdapter.TimeOutAsync(Task.WhenAll(first), time);
        foreach (Task disconnecting in first)
            await Should.ThrowAsync<BleException>(disconnecting.WaitAsync(Watchdog, Token));

        Task[] second = [link.DisconnectAsync(), link.DisconnectAsync()];
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 2).WaitAsync(Watchdog, Token);
        // Long enough for another command
        await Task.Delay(50, Token);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await Task.WhenAll(second).WaitAsync(Watchdog, Token);

        DisconnectCount(controller).ShouldBe(2);
    }

    private static int DisconnectCount(FakeController controller) =>
        controller.Commands.Count(opCode => opCode is HciOpCode.HCI_Disconnect);

    /// <summary> The controller refuses one disconnect and does the ones after it </summary>
    private static void RefuseNextDisconnect(FakeController controller) =>
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
        {
            AcceptDisconnects(controller);
            return [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)];
        });

    private static void AcceptDisconnects(FakeController controller) =>
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [
                FakeController.CommandStatus(HciOpCode.HCI_Disconnect),
                HciMessages.HciDisconnectionCompleteEvent(Handle, HciCommandStatus.ConnectionTerminatedByLocalHost),
            ]
        );

    /// <summary> Disconnection Complete with the status Command Disallowed: the link stays up </summary>
    private static HciMessage FailedDisconnection() =>
        HciMessages.HciDisconnectionCompleteEvent(Handle, status: HciCommandStatus.CommandDisallowed);

    /// <summary> The controller refuses a disconnect because it has no link with the handle </summary>
    private static HciMessage UnknownLink() =>
        FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier);

    /// <summary> The host still answers the requests of the peer on the link </summary>
    private static async Task ShouldBeServedAsync(FakeController controller, ushort handle)
    {
        controller.StartRecording();
        await controller.PushAsync(HciMessages.AttToHost(handle, new AttExchangeMtuReq { ClientRxMtu = 100 }));
        // ACL header (4), L2CAP header (4), then the ATT PDU
        controller
            .AclPackets.ShouldHaveSingleItem()
            .ShouldSatisfyAllConditions(
                sent => sent.Handle.ShouldBe(handle),
                sent => sent.Packet[8].ShouldBe((byte)AttOpCode.ATT_EXCHANGE_MTU_RSP)
            );
    }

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
        while (true)
        {
            if (adapter.Peripheral.ConnectedCentrals.FirstOrDefault(central => central.Address == peer) is { } central)
                return central;
            await Task.Delay(5, Token);
        }
    }

    private static async Task<ConnectedCentral> WaitForCentralAsync(BleAdapter adapter)
    {
        while (adapter.Peripheral.ConnectedCentrals.Count == 0)
            await Task.Delay(5, Token);
        return adapter.Peripheral.ConnectedCentrals[0];
    }

    /// <summary> What the app has of a connection, in either role </summary>
    private sealed record Link(Func<Task> DisconnectAsync, Task<DisconnectInfo> Disconnected);

    /// <summary> State of the app whose disposal blocks until the test lets it go </summary>
    private sealed class BlockingState(ManualResetEventSlim release) : IDisposable
    {
        private readonly ManualResetEventSlim _release = release;

        public void Dispose() => _release.Wait(Token);
    }
}
