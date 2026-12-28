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
    [InlineData(HciLeConnectionRole.Central, false)]
    [InlineData(HciLeConnectionRole.Central, true)]
    [InlineData(HciLeConnectionRole.Peripheral, false)]
    [InlineData(HciLeConnectionRole.Peripheral, true)]
    internal async Task ADisconnectTheControllerCannotDo_FailsWithItsStatus(HciLeConnectionRole role, bool isAccepted)
    {
        await using var controller = new FakeController();
        // Refused right away, or accepted and failed later
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            isAccepted
                ? [FakeController.CommandStatus(HciOpCode.HCI_Disconnect), FailedDisconnection()]
                : [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);

        BleException exception = await Should.ThrowAsync<BleException>(() =>
            link.DisconnectAsync().WaitAsync(Watchdog, Token)
        );

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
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
    internal async Task ARefusalThatComesAfterTheDisconnectTimedOut_StillFreesTheHandle(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        Task disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(disconnecting);

        await controller.PushAsync(UnknownLink());
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        await ShouldBeServedAsync(controller, Handle);
    }

    /// <summary> An answer names no link, so once one got lost, the next may belong to the disconnect before </summary>
    [Fact]
    public async Task ALateRefusalOfAnEarlierDisconnect_LeavesTheLinkOfTheNextOneUp()
    {
        const ushort otherHandle = 0x0002;
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, HciLeConnectionRole.Central);
        await controller.PushAsync(HciAdapter.ConnectionComplete(otherHandle, role: HciLeConnectionRole.Peripheral));
        ConnectedCentral other = await WaitForCentralAsync(adapter);
        Task disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(disconnecting);
        // The controller has room for a command again, and its answer counts as lost
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        Task disconnectingOther = other.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 2).WaitAsync(Watchdog, Token);

        await controller.PushAsync(UnknownLink());

        await ShouldBeServedAsync(controller, otherHandle);
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(otherHandle, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        await disconnectingOther.WaitAsync(Watchdog, Token);
    }

    /// <summary> The late answer to the first disconnect is taken for the second one's, and that for the third one's </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ARefusalThatMayBelongToAnEarlierDisconnect_LeavesTheLinkUp(HciLeConnectionRole role)
    {
        const ushort secondHandle = 0x0002;
        const ushort thirdHandle = 0x0003;
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link third = await ConnectAsync(adapter, controller, role, thirdHandle);
        ConnectedCentral first = await ConnectCentralAsync(adapter, controller, Handle);
        ConnectedCentral second = await ConnectCentralAsync(adapter, controller, secondHandle);
        controller.StartRecording();
        Task disconnectingFirst = first.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnectingFirst, time);
        await Should.ThrowAsync<BleException>(disconnectingFirst);
        // The controller has room for a command again, and its answer counts as lost
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        Task disconnectingSecond = second.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 2).WaitAsync(Watchdog, Token);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        Task disconnectingThird = third.DisconnectAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 3).WaitAsync(Watchdog, Token);

        await controller.PushAsync(UnknownLink());

        await ShouldBeServedAsync(controller, thirdHandle);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(thirdHandle));
        await disconnectingThird.WaitAsync(Watchdog, Token);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(secondHandle));
        await disconnectingSecond.WaitAsync(Watchdog, Token);
    }

    /// <summary> The controller answers the second disconnect before the first one </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ARefusalThatComesAfterTheAnswerToALaterDisconnect_LeavesTheLaterLinkUp(HciLeConnectionRole role)
    {
        const ushort laterHandle = 0x0002;
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link later = await ConnectAsync(adapter, controller, role, laterHandle);
        ConnectedCentral earlier = await ConnectCentralAsync(adapter, controller, Handle);
        Task disconnecting = earlier.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(disconnecting);
        // The controller has room for a command again, and its answer counts as lost
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        await Should.ThrowAsync<BleException>(() => later.DisconnectAsync().WaitAsync(Watchdog, Token));

        await controller.PushAsync(UnknownLink());

        await ShouldBeServedAsync(controller, laterHandle);
    }

    [Fact]
    public async Task ADisconnectThatIsNeverAnswered_DoesNotKeepTheEndedConnection()
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, HciAdapter.Address.Value, HciSettings.Default, time, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        WeakReference connection = ConnectionOf(device);
        Task disconnecting = SendDisconnectAsync(device, Handle);
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<TimeoutException>(disconnecting);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));

        // Other threads may still be leaving the code that used the connection
        for (var i = 0; i < 50 && connection.IsAlive; i++)
        {
            await Task.Delay(10, Token);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        connection.IsAlive.ShouldBeFalse();
    }

    /// <summary> The second disconnect never reached the controller, so the refusal can only be for the first one </summary>
    [Fact]
    public async Task ARefusalThatComesAfterTheTransportRefusedAnotherDisconnect_StillFreesTheHandle()
    {
        const ushort otherHandle = 0x0002;
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, HciAdapter.Address.Value, HciSettings.Default, time, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await controller.PushAsync(HciAdapter.ConnectionComplete(otherHandle));
        Task disconnecting = SendDisconnectAsync(device, Handle);
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<TimeoutException>(disconnecting);
        // The controller has room for a command again, and its answer counts as lost
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        controller.Answer(HciOpCode.HCI_Disconnect, _ => throw new IOException("The transport is busy"));
        await Should.ThrowAsync<HciException>(() => SendDisconnectAsync(device, otherHandle));

        await controller.PushAsync(UnknownLink());

        device.TryGetConnection(Handle, out _).ShouldBeFalse();
        device.TryGetConnection(otherHandle, out _).ShouldBeTrue();
    }

    private static Task SendDisconnectAsync(HciDevice device, ushort handle) =>
        device.Host.QueryCommandStatusAsync(
            new HciDisconnectCommand
            {
                ConnectionHandle = handle,
                Reason = HciCommandStatus.RemoteUserTerminatedConnection,
            },
            cancellationToken: Token
        );

    // Not inlined, so no local of the test keeps the connection
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ConnectionOf(HciDevice device)
    {
        device.TryGetConnection(Handle, out AclConnection? connection).ShouldBeTrue();
        return new WeakReference(connection);
    }

    /// <summary> The host gave the first disconnect up without an answer, but both are for the same link </summary>
    [Fact]
    public async Task ARefusedSecondDisconnectOfALink_EndsAtOnce()
    {
        const byte serviceChangedCccd = 0x09;
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);
        await central.RequestAsync(0x12, serviceChangedCccd, 0x00, 0x02, 0x00);
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token);
        await central.NextAnswerAsync();
        controller.Hold(HciOpCode.HCI_Disconnect);
        // The ATT timeout of the indication takes the link down
        time.Advance(TimeSpan.FromSeconds(30));
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);
        // The driver gives up unseen; the controller has room for a command again, and its answer counts as lost
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(10, Token);
            time.Advance(TimeSpan.FromSeconds(0.5));
        }
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [UnknownLink()]);

        Task disconnecting = connected.DisconnectAsync(Token);

        (await Task.WhenAny(disconnecting, Task.Delay(Watchdog, Token))).ShouldBe(disconnecting);
        await disconnecting;
        controller.Commands.Count(opCode => opCode is HciOpCode.HCI_Disconnect).ShouldBe(2);
    }

    /// <summary> The end of the link came before the late refusal, which changes nothing then but stays visible </summary>
    [Fact]
    public async Task ALateRefusalForALinkThatIsGone_IsLogged()
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, HciLeConnectionRole.Central);
        Task disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(disconnecting);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));

        await controller.PushAsync(UnknownLink());

        logger.Entries.Select(entry => entry.EventId.Name).ShouldContain("LateCommandAnswer");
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
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        // Each is accepted, and its Disconnection Complete follows later
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        Task[] first = [link.DisconnectAsync(), link.DisconnectAsync()];
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);
        await controller.PushAsync(FailedDisconnection());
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

    /// <summary> Two disconnects were unanswered at the same time, so it could not be told which link is unknown </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task AnotherTryAfterARefusalThatNamedNoLink_EndsTheLinkTheControllerDoesNotKnow(
        HciLeConnectionRole role
    )
    {
        const ushort earlierHandle = 0x0002;
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        ConnectedCentral earlier = await ConnectCentralAsync(adapter, controller, earlierHandle);
        Task disconnectingEarlier = earlier.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnectingEarlier, time);
        await Should.ThrowAsync<BleException>(disconnectingEarlier);
        // The controller has room for a command again, and its answer counts as lost
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [UnknownLink()]);
        Task disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(disconnecting);
        // The late answer to the earlier one
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));

        await link.DisconnectAsync().WaitAsync(Watchdog, Token);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));
        await ShouldBeServedAsync(controller, Handle);
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task AnotherTryAfterTheControllerWasSilent_EndsTheLink(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        Task disconnecting = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(disconnecting);
        // The controller takes commands again
        AcceptDisconnects(controller);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));

        Task again = link.DisconnectAsync();
        await HciAdapter.TimeOutAsync(again, time);

        await again.WaitAsync(Watchdog, Token);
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
