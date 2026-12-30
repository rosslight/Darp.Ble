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
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// The controller reports a link as up on a handle the host still has a link for: the same link again, or a new one because
/// the end of the old link got lost
/// </summary>
public sealed class KnownHandleTests
{
    private const ushort Handle = 0x0001;

    // The value of the device name, after the GAP service and its declaration
    private const byte DeviceNameHandle = 0x03;
    private const ushort DefaultMtu = 23;

    private static readonly BleAddress OtherPeer = BleAddress.CreateRandomAddress((Data.UInt48)0xC0C1C2C3C4C5);

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ALinkReportedTwice_StaysOneConnection(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        Link link = await ConnectAsync(adapter, controller, role);
        controller.StartRecording();

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: role));

        // Commands go in order, so one that takes the link down would be sent by now
        await adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token).WaitAsync(Watchdog, Token);
        controller.Commands.ShouldBe([HciOpCode.HCI_LE_Set_Random_Address]);
        link.Disconnected.IsCompleted.ShouldBeFalse();
        OpenConnections(adapter).ShouldBe(1);
        logger.Entries.ShouldContain(entry => entry.EventId.Id == 2107);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        (await link.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.RemoteRequest);
        OpenConnections(adapter).ShouldBe(0);
    }

    [Fact]
    public async Task ALinkReportedTwice_DoesNotEndTheAttemptToConnectToAnotherPeer()
    {
        const ushort otherHandle = 0x0002;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral first = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.StartRecording();
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(OtherPeer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await controller.PushAsync(HciAdapter.ConnectionComplete(otherHandle, peer: OtherPeer));
        // The answer has to come after the request
        await controller.ReadAclAsync(Token).AsTask().WaitAsync(Watchdog, Token);
        await controller.PushAsync(HciMessages.AttExchangeMtuResponse(otherHandle, serverRxMtu: 65));

        ConnectedPeripheral second = await connecting.WaitAsync(Watchdog, Token);
        second.Address.ShouldBe(OtherPeer);
        first.Disconnected.IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ANewPeerOnTheHandle_EndsTheOldLinkAsLost_AndStartsFresh(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        adapter.Peripheral.DeviceName = new string('n', 100);
        Link old = await ConnectAsync(adapter, controller, role);
        // The old link has a larger MTU and holds every buffer of the controller
        controller.CompletePacketsAutomatically = false;
        for (var i = 0; i < 4; i++)
            await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 200 }));
        controller.StartRecording();

        var next = new FakeCentral(controller, Handle);
        await next.ConnectAsync();

        // An answer is as long as the MTU allows, and all 3 buffers of the controller are free for the new link
        for (var i = 0; i < 3; i++)
            await next.SendAsync((byte)AttOpCode.ATT_READ_REQ, DeviceNameHandle, 0x00);
        // ACL header (4) and L2CAP header (4) go before the ATT PDU
        controller.AclPackets.Select(sent => sent.Packet.Length - 8).ShouldBe([DefaultMtu, DefaultMtu, DefaultMtu]);
        DisconnectInfo end = await old.Disconnected.WaitAsync(Watchdog, Token);
        end.Reason.ShouldBe(DisconnectReason.LinkLost);
        adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem().Address.ShouldBe(next.Address);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        logger.Entries.ShouldContain(entry => entry.EventId.Id == 2106);
    }

    [Fact]
    public async Task TheSamePeerInTheOtherRole_IsANewLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, HciLeConnectionRole.Central);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        (await old.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LinkLost);
        adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem().Disconnected.IsCompleted.ShouldBeFalse();
    }

    /// <summary> A public and a random address with the same value belong to different devices </summary>
    [Fact]
    public async Task TheSameAddressOfTheOtherType_IsANewLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, HciLeConnectionRole.Peripheral);
        BleAddress other = HciAdapter.Peer with { Type = BleAddressType.Public };

        await controller.PushAsync(
            HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral, peer: other)
        );

        (await old.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LinkLost);
        adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem().Address.ShouldBe(other);
    }

    /// <summary>
    /// A central connects through a set after the end of the link before got lost. Also when it is the same central, whose
    /// connection is taken for a repeat, the set learns that it stopped, whichever event comes first
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACentralOnTheHandleOfALostLink_StopsItsSet_AndLaterCentralsDoToo(
        bool isNewPeer,
        bool isSetEndFirst
    )
    {
        const HciOpCode enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            autoRestart: true,
            cancellationToken: Token
        );
        var first = new FakeCentral(controller, Handle);
        await first.ConnectAsync(advertisingHandle: 0);
        await set.StartAsync(Token);
        FakeCentral second = isNewPeer ? new FakeCentral(controller, Handle, HciAdapter.Peer) : first;
        if (isSetEndFirst)
            await second.EndSetAsync(advertisingHandle: 0);
        await second.ConnectAsync(advertisingHandle: isSetEndFirst ? null : 0);

        for (var i = 0; i < 3; i++)
        {
            controller.StartRecording();
            await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
            await controller.WaitForCommandAsync(enable).WaitAsync(Watchdog, Token);
            await new FakeCentral(controller, Handle, OtherPeer).ConnectAsync(advertisingHandle: 0);
        }
    }

    /// <summary> The end of the set may come after the central that came back is gone again </summary>
    [Fact]
    public async Task ACentralThatCameBackOnItsHandle_StopsItsSet_AlsoWhenItIsGoneBeforeTheSetEnds()
    {
        const HciOpCode enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        AdvertisingSet set = await StartSetAsync(adapter, autoRestart: true);
        var central = new FakeCentral(controller, Handle);
        await central.ConnectAsync(advertisingHandle: 0);
        await set.StartAsync(Token);
        controller.StartRecording();

        await central.ConnectAsync();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await central.EndSetAsync(advertisingHandle: 0);

        await controller.WaitForCommandAsync(enable).WaitAsync(Watchdog, Token);
    }

    /// <summary> The app gave the old connection up, so it would never learn of the central otherwise </summary>
    [Fact]
    public async Task ACentralTheAppDisconnected_IsANewLink_WhenItComesBackOnItsHandle()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);
        await central.ConnectAsync();
        ConnectedCentral old = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        controller.StartRecording();
        Task disconnecting = old.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);

        await central.ConnectAsync();

        await disconnecting.WaitAsync(Watchdog, Token);
        controller.StartRecording();
        await ShouldBeTheOnlyLinkAsync(adapter, controller, central);
    }

    /// <summary> The controller only reports the peer an attempt asked for when it had no link to it any more </summary>
    [Fact]
    public async Task ConnectingToThePeerAgain_IsANewLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral old = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.StartRecording();

        ConnectedPeripheral next = await HciAdapter
            .ConnectAsync(adapter, controller, Handle)
            .WaitAsync(Watchdog, Token);

        (await old.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LinkLost);
        adapter.Central.Connections.ShouldBe([next]);
    }

    /// <summary> The end of an earlier attempt may come after the next one was sent, but before the controller accepts it </summary>
    [Fact]
    public async Task ConnectingToThePeerAgain_IsANewLink_AlsoWhenAnEarlierAttemptEndsLate()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        controller.Answer(connect, _ =>
            [
                HciAdapter.ConnectionComplete(0, HciCommandStatus.UnknownConnectionIdentifier),
                FakeController.CommandStatus(connect),
            ]
        );
        await SendConnectAsync(device);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));

        old.DisconnectToken.IsCancellationRequested.ShouldBeTrue();
        device.TryGetConnection(Handle, out AclConnection? current).ShouldBeTrue();
        current.ShouldNotBe(old);
    }

    /// <summary> The new link may come up before the answer, which then tells that it is not a repeat </summary>
    [Fact]
    public async Task ConnectingToThePeerAgain_IsANewLink_AlsoWhenItComesUpBeforeTheAnswer()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral old = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.Answer(connect, _ => [HciAdapter.ConnectionComplete(Handle), FakeController.CommandStatus(connect)]);
        controller.StartRecording();

        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.ReadAclAsync(Token).AsTask().WaitAsync(Watchdog, Token);
        await controller.PushAsync(HciMessages.AttExchangeMtuResponse(Handle, 65));

        ConnectedPeripheral next = await connecting.WaitAsync(Watchdog, Token);
        (await old.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LinkLost);
        adapter.Central.Connections.ShouldBe([next]);
    }

    /// <summary> The link of an attempt may come up before the controller's answer to it </summary>
    [Fact]
    public async Task ALinkReportedTwice_StaysUp_WhenItCameUpBeforeTheAnswerToItsAttempt()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        controller.Answer(connect, _ => [HciAdapter.ConnectionComplete(Handle), FakeController.CommandStatus(connect)]);
        await SendConnectAsync(device);
        device.TryGetConnection(Handle, out AclConnection? link).ShouldBeTrue();

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));

        link.DisconnectToken.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task ALinkReportedTwice_StaysUp_WhileConnectingToTheSameAddressOfTheOtherType()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.StartRecording();
        BleAddress other = HciAdapter.Peer with { Type = BleAddressType.Public };
        Task connecting = adapter.Central.ConnectAsync(other, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));

        connection.Disconnected.IsCompleted.ShouldBeFalse();
        controller.Fail(new IOException("The dongle was unplugged"));
        await Should.ThrowAsync<BleConnectException>(() => connecting.WaitAsync(Watchdog, Token));
    }

    /// <summary> The controller refused to connect because it has a link to the peer, so a report of that link is a repeat </summary>
    [Fact]
    public async Task ALinkReportedTwice_StaysUp_AfterConnectingToItsPeerAgainWasRefused()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.Answer(HciOpCode.HCI_LE_Extended_Create_Connection_V1, _ =>
            [
                FakeController.CommandStatus(
                    HciOpCode.HCI_LE_Extended_Create_Connection_V1,
                    HciCommandStatus.ConnectionAlreadyExists
                ),
            ]
        );
        await Should.ThrowAsync<BleConnectException>(() =>
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));

        // Commands go in order, so one that takes the link down would be sent by now
        await adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token).WaitAsync(Watchdog, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        connection.Disconnected.IsCompleted.ShouldBeFalse();
    }

    /// <summary> Until the controller accepts to connect, nothing tells that its link to the peer is gone </summary>
    [Fact]
    public async Task ALinkReportedTwice_StaysUp_WhileConnectingToItsPeerAgainIsUnanswered()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.StartRecording();
        controller.Hold(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await controller.PushAsync(
            FakeController.CommandStatus(
                HciOpCode.HCI_LE_Extended_Create_Connection_V1,
                HciCommandStatus.ConnectionAlreadyExists
            )
        );

        await Should.ThrowAsync<BleConnectException>(() => connecting.WaitAsync(Watchdog, Token));
        // Commands go in order, so one that takes the link down would be sent by now
        await adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token).WaitAsync(Watchdog, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        connection.Disconnected.IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task ADisconnectWaitingBehindACommand_IsNotSentToANewPeerOnTheHandle(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, role);
        // The controller has no room for the disconnect
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        controller.StartRecording();
        Task disconnecting = old.DisconnectAsync();

        var next = new FakeCentral(controller, Handle);
        await next.ConnectAsync();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));

        await disconnecting.WaitAsync(Watchdog, Token);
        await ShouldBeTheOnlyLinkAsync(adapter, controller, next);
    }

    /// <summary>
    /// The host logs a command right before it sends it, and the app's logger may take its time. The end of the old link is
    /// lost, or reported with a reason that may also end a stalled link
    /// </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central, null)]
    [InlineData(HciLeConnectionRole.Central, (HciCommandStatus)0x22)] // LL Response Timeout
    [InlineData(HciLeConnectionRole.Peripheral, null)]
    [InlineData(HciLeConnectionRole.Peripheral, (HciCommandStatus)0x22)]
    internal async Task ADisconnectAboutToBeSent_IsNotSentToANewPeerOnTheHandle(
        HciLeConnectionRole role,
        HciCommandStatus? end
    )
    {
        await using var controller = new FakeController();
        Action? onDisconnectLogged = null;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.Message.Contains("HCI_DISCONNECT_COMMAND", StringComparison.Ordinal))
                Interlocked.Exchange(ref onDisconnectLogged, value: null)?.Invoke();
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, role);
        var next = new FakeCentral(controller, Handle);
        onDisconnectLogged = () =>
        {
            if (end is { } reason)
                _ = controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle, reason));
            next.ConnectAsync().Wait(Watchdog, Token).ShouldBeTrue();
        };
        controller.StartRecording();

        await old.DisconnectAsync().WaitAsync(Watchdog, Token);

        // The room the disconnect gave back serves the next command
        await adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token).WaitAsync(Watchdog, Token);
        await ShouldBeTheOnlyLinkAsync(adapter, controller, next);
    }

    /// <summary> The host knows that the old link is down but still tells its owners </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central, "HCI_LE_ENHANCED_CONNECTION_COMPLETE_V1_EVENT")]
    [InlineData(HciLeConnectionRole.Central, "has not reported the end of the one before")]
    [InlineData(HciLeConnectionRole.Central, "Received disconnection event")]
    [InlineData(HciLeConnectionRole.Peripheral, "HCI_LE_ENHANCED_CONNECTION_COMPLETE_V1_EVENT")]
    [InlineData(HciLeConnectionRole.Peripheral, "has not reported the end of the one before")]
    [InlineData(HciLeConnectionRole.Peripheral, "Received disconnection event")]
    internal async Task ADisconnect_IsNotSent_WhileTheEndOfItsLinkIsHandled(HciLeConnectionRole role, string logged)
    {
        await using var controller = new FakeController();
        using var isEnding = new ManualResetEventSlim();
        using var hasTried = new ManualResetEventSlim();
        var isReported = false;
        Action? onDisconnectLogged = null;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.Message.Contains("HCI_DISCONNECT_COMMAND", StringComparison.Ordinal))
                Interlocked.Exchange(ref onDisconnectLogged, value: null)?.Invoke();
            if (!isReported || !entry.Message.Contains(logged, StringComparison.OrdinalIgnoreCase))
                return;
            isEnding.Set();
            hasTried.Wait(Watchdog, Token);
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, role);
        var next = new FakeCentral(controller, Handle);
        Task? connectingNext = null;
        onDisconnectLogged = () =>
        {
            isReported = true;
            connectingNext = next.ConnectAsync();
            isEnding.Wait(Watchdog, Token).ShouldBeTrue();
        };
        controller.StartRecording();

        Task disconnecting = old.DisconnectAsync();
        isEnding.Wait(Watchdog, Token).ShouldBeTrue();
        // Commands go in order, so the disconnect was sent or given up once the next one goes
        Task nextCommand = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address).WaitAsync(Watchdog, Token);
        hasTried.Set();

        await disconnecting.WaitAsync(Watchdog, Token);
        await nextCommand.WaitAsync(Watchdog, Token);
        await connectingNext.ShouldNotBeNull().WaitAsync(Watchdog, Token);
        await ShouldBeTheOnlyLinkAsync(adapter, controller, next);
    }

    /// <summary> Another disconnect of the app after one that failed; the core may already know that nothing is left to do </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task DisconnectingAgainAfterAFailure_LeavesANewPeerOnTheHandleAlone(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [RefusedDisconnect()]);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, role);
        await Should.ThrowAsync<BleException>(() => old.DisconnectAsync().WaitAsync(Watchdog, Token));
        var next = new FakeCentral(controller, Handle);
        await next.ConnectAsync();
        controller.StartRecording();

        // Whether it reports the earlier failure again is not the point here
        Exception? failure = await Record.ExceptionAsync(() => old.DisconnectAsync().WaitAsync(Watchdog, Token));
        (failure is null or BleException).ShouldBeTrue($"{failure}");

        await ShouldBeTheOnlyLinkAsync(adapter, controller, next);
    }

    /// <summary> The controller accepted the disconnect but never reported the end of the link, so the core asks the driver again </summary>
    [Theory]
    [InlineData(HciLeConnectionRole.Central, false)]
    [InlineData(HciLeConnectionRole.Peripheral, false)]
    [InlineData(HciLeConnectionRole.Peripheral, true)]
    internal async Task DisconnectingAgainAfterALostEnd_LeavesTheNextLinkOnTheHandleAlone(
        HciLeConnectionRole role,
        bool isSamePeer
    )
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        Link old = await ConnectAsync(adapter, controller, role);
        await ShouldFailToDisconnectAsync(old.DisconnectAsync(), controller, time);
        var next = new FakeCentral(controller, Handle, isSamePeer ? HciAdapter.Peer : null);
        await next.ConnectAsync();
        controller.StartRecording();

        await old.DisconnectAsync().WaitAsync(Watchdog, Token);

        await ShouldBeTheOnlyLinkAsync(adapter, controller, next);
    }

    /// <summary> The app may be done with the old connection long after its link, and disposing disconnects again </summary>
    [Fact]
    public async Task LeavingTheScopeOfAConnectionAfterALostEnd_LeavesANewPeerOnTheHandleAlone()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);

        FakeCentral next = await UseConnectionAsync().WithWatchdog();

        await ShouldBeTheOnlyLinkAsync(adapter, controller, next);

        async Task<FakeCentral> UseConnectionAsync()
        {
            await using ConnectedPeripheral old = await HciAdapter.ConnectAsync(adapter, controller, Handle);
            await ShouldFailToDisconnectAsync(old.DisconnectAsync(Token), controller, time);
            // Not earlier: it reads what the host sends from then on
            var central = new FakeCentral(controller, Handle);
            await central.ConnectAsync();
            controller.StartRecording();
            return central;
        }
    }

    private static async Task ShouldFailToDisconnectAsync(
        Task disconnecting,
        FakeController controller,
        FakeTimeProvider time
    )
    {
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<BleException>(() => disconnecting.WaitAsync(Watchdog, Token));
    }

    /// <summary> The same on the HCI layer, where the second disconnect gets through to the host </summary>
    [Fact]
    public async Task ADisconnectOfTheOldLinkAfterAFailure_IsNotSent()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [RefusedDisconnect()]);
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        await Should.ThrowAsync<HciCommandFailedException>(() => SendDisconnectAsync(old, old.DisconnectToken));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, peer: OtherPeer));
        controller.StartRecording();

        await Should.ThrowAsync<OperationCanceledException>(() => SendDisconnectAsync(old, old.DisconnectToken));

        controller.Commands.ShouldBeEmpty();
        device.TryGetConnection(Handle, out AclConnection? current).ShouldBeTrue();
        current.PeerAddress.ToUInt64().ShouldBe(OtherPeer.Value.ToUInt64());
    }

    /// <summary> A caller of the HCI layer that does not withdraw its disconnect when the link ends </summary>
    [Fact]
    public async Task ADisconnectWaitingBehindACommand_IsForTheLinkItWasCalledFor()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        controller.StartRecording();
        Task disconnecting = SendDisconnectAsync(old, Token);

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, peer: OtherPeer));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));

        await Should.ThrowAsync<HciCommandFailedException>(() => disconnecting.WaitAsync(Watchdog, Token));
        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> The controller may give the handle away before the host has logged the end of the old link </summary>
    [Fact]
    public async Task ADisconnect_IsNotSent_WhileTheReportedEndOfItsLinkIsLogged()
    {
        await using var controller = new FakeController();
        using var isEnding = new ManualResetEventSlim();
        using var hasTried = new ManualResetEventSlim();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!entry.Message.Contains("HCI_DISCONNECTION_COMPLETE", StringComparison.Ordinal))
                return;
            isEnding.Set();
            hasTried.Wait(Watchdog, Token);
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        controller.StartRecording();

        Task ending = controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        isEnding.Wait(Watchdog, Token).ShouldBeTrue();
        Exception? failure = await Record.ExceptionAsync(() =>
            SendDisconnectAsync(old, old.DisconnectToken).WaitAsync(Watchdog, Token)
        );
        hasTried.Set();
        await ending.WaitAsync(Watchdog, Token);

        failure.ShouldBeOfType<HciCommandFailedException>();
        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> The controller has no such link any more, which the host logs before it ends the connection </summary>
    [Theory]
    [InlineData("HCI_COMMAND_STATUS_EVENT")]
    [InlineData("The controller does not know the link")]
    public async Task ADisconnect_IsNotSent_WhileALateRefusalOfTheOneBeforeIsHandled(string logged)
    {
        await using var controller = new FakeController();
        using var isRefused = new ManualResetEventSlim();
        using var hasTried = new ManualResetEventSlim();
        var isTimedOut = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!isTimedOut || !entry.Message.Contains(logged, StringComparison.Ordinal))
                return;
            isRefused.Set();
            hasTried.Wait(Watchdog, Token);
        });
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        controller.Hold(HciOpCode.HCI_Disconnect);
        Task disconnecting = SendDisconnectAsync(old, old.DisconnectToken);
        await HciAdapter.TimeOutAsync(disconnecting, time);
        await Should.ThrowAsync<TimeoutException>(disconnecting);
        isTimedOut = true;
        controller.StartRecording();

        _ = controller.PushAsync(
            FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier)
        );
        Task connectingNext = controller.PushAsync(HciAdapter.ConnectionComplete(Handle, peer: OtherPeer));
        isRefused.Wait(Watchdog, Token).ShouldBeTrue();
        Exception? failure = await Record.ExceptionAsync(() =>
            SendDisconnectAsync(old, old.DisconnectToken).WaitAsync(Watchdog, Token)
        );
        hasTried.Set();
        await connectingNext.WaitAsync(Watchdog, Token);

        controller.Commands.ShouldBeEmpty();
        failure
            .ShouldBeOfType<HciCommandFailedException>()
            .Status.ShouldBe(HciCommandStatus.UnknownConnectionIdentifier);
        device.TryGetConnection(Handle, out AclConnection? current).ShouldBeTrue();
        current.PeerAddress.ToUInt64().ShouldBe(OtherPeer.Value.ToUInt64());
    }

    /// <summary> The new link may also be down again before the answer </summary>
    [Fact]
    public async Task ConnectingToThePeerAgain_Fails_WhenTheNewLinkEndsBeforeTheAnswer()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral old = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.Answer(connect, _ =>
            [
                HciAdapter.ConnectionComplete(Handle),
                HciMessages.HciDisconnectionCompleteEvent(Handle),
                FakeController.CommandStatus(connect),
            ]
        );

        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);

        await Should.ThrowAsync<BleException>(() => connecting.WaitAsync(Watchdog, Token));
        await old.Disconnected.WaitAsync(Watchdog, Token);
        adapter.Central.Connections.ShouldBeEmpty();
    }

    /// <summary> A report from before the answer belongs to its attempt, not to a later one </summary>
    [Fact]
    public async Task ALinkReportedTwice_StaysUp_WhenTheAttemptOfThatTimeFailedAndTheNextIsAccepted()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? link).ShouldBeTrue();
        controller.Hold(connect);
        Task connecting = SendConnectAsync(device);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await HciAdapter.TimeOutAsync(connecting, time);
        await Should.ThrowAsync<TimeoutException>(connecting);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await controller.PushAsync(HciAdapter.ConnectionComplete(0, HciCommandStatus.UnknownConnectionIdentifier));
        time.Advance(HciSettings.Default.CommandTimeout * 2);
        controller.Answer(connect, _ => [FakeController.CommandStatus(connect)]);

        await SendConnectAsync(device).WaitAsync(Watchdog, Token);

        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        link.DisconnectToken.IsCancellationRequested.ShouldBeFalse();
    }

    /// <summary> The late answer to an attempt tells that the link reported before it is a new one </summary>
    [Fact]
    public async Task ADisconnect_IsNotSent_OnceTheAnswerToAnAttemptTellsThatItsLinkIsGone()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        await using var controller = new FakeController();
        using var isAnswered = new ManualResetEventSlim();
        using var hasTried = new ManualResetEventSlim();
        var isTimedOut = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!isTimedOut || !entry.Message.Contains("HCI_COMMAND_STATUS_EVENT", StringComparison.Ordinal))
                return;
            isAnswered.Set();
            hasTried.Wait(Watchdog, Token);
        });
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        controller.Hold(connect);
        Task connecting = SendConnectAsync(device);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await HciAdapter.TimeOutAsync(connecting, time);
        await Should.ThrowAsync<TimeoutException>(connecting);
        controller.StartRecording();
        // Waits for room, which the late answer gives
        Task disconnecting = SendDisconnectAsync(old, Token);
        isTimedOut = true;

        Task answering = controller.PushAsync(FakeController.CommandStatus(connect));
        isAnswered.Wait(Watchdog, Token).ShouldBeTrue();
        Exception? failure = await Record.ExceptionAsync(() => disconnecting.WaitAsync(Watchdog, Token));
        hasTried.Set();
        await answering.WaitAsync(Watchdog, Token);

        failure.ShouldBeOfType<HciCommandFailedException>();
        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> The host also disconnects a stalled link, which its owner goes on with when that fails </summary>
    [Fact]
    public async Task ALinkReportedTwice_StaysUp_AfterADisconnectItsOwnerDidNotAskFor()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [RefusedDisconnect()]);
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? link).ShouldBeTrue();
        await Should.ThrowAsync<HciCommandFailedException>(() => SendDisconnectAsync(link, Token));

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));

        link.DisconnectToken.IsCancellationRequested.ShouldBeFalse();
    }

    /// <summary> The link was gone already when the disconnect was called, so it is for no later one </summary>
    [Fact]
    public async Task ADisconnectOfALinkThatIsGone_IsNotSentToANewPeerOnTheHandle()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        controller.StartRecording();
        Task disconnecting = SendDisconnectAsync(old, Token);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, peer: OtherPeer));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));

        await Should.ThrowAsync<HciCommandFailedException>(() => disconnecting.WaitAsync(Watchdog, Token));
        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> Another peer may have the handle by the time the answer comes </summary>
    [Fact]
    public async Task ALateAnswerToAnAttempt_LeavesANewPeerOnTheHandleAlone()
    {
        const HciOpCode connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        controller.Hold(connect);
        Task connecting = SendConnectAsync(device);
        await controller.WaitForCommandAsync(connect).WaitAsync(Watchdog, Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await controller.PushAsync(
            HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral, peer: OtherPeer)
        );
        device.TryGetConnection(Handle, out AclConnection? other).ShouldBeTrue();

        await controller.PushAsync(FakeController.CommandStatus(connect));

        await connecting.WaitAsync(Watchdog, Token);
        device.TryGetConnection(Handle, out AclConnection? current).ShouldBeTrue();
        current.ShouldBeSameAs(other);
    }

    /// <summary> Once the central that came back is gone, the next one is an ordinary one, whose set may end late </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACentralThatCameBackOnItsHandle_LeavesTheSetsOfLaterCentralsAlone(bool isGoneBeforeTheSetEnds)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        AdvertisingSet set = await StartSetAsync(adapter, autoRestart: false);
        AdvertisingSet otherSet = await StartSetAsync(adapter, autoRestart: false);
        var central = new FakeCentral(controller, Handle);
        await central.ConnectAsync(advertisingHandle: 0);
        await set.StartAsync(Token);
        await central.ConnectAsync(advertisingHandle: isGoneBeforeTheSetEnds ? null : 0);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        if (isGoneBeforeTheSetEnds)
            await central.EndSetAsync(advertisingHandle: 0);
        await set.StartAsync(Token);
        var second = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await second.ConnectAsync();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        await second.EndSetAsync(advertisingHandle: 0);

        await new FakeCentral(controller, Handle, OtherPeer).ConnectAsync(advertisingHandle: 1);

        // Only the set the last central came through has stopped, so only that one is started
        controller.StartRecording();
        await set.StartAsync(Token);
        controller.Commands.ShouldBeEmpty();
        await otherSet.StartAsync(Token);
        controller.Commands.ShouldBe([HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE]);
    }

    /// <summary> Asks the controller to connect to <see cref="HciAdapter.Peer"/> </summary>
    private static Task SendConnectAsync(HciDevice device) =>
        device.Host.QueryCommandStatusAsync(
            new HciLeExtendedCreateConnectionV1Command
            {
                InitiatorFilterPolicy = 0x00,
                OwnAddressType = 0x01,
                PeerAddressType = (byte)HciAdapter.Peer.Type,
                PeerAddress = HciAdapter.Peer.Value.ToUInt64(),
                InitiatingPhys = 0b1,
                ScanInterval = 96,
                ScanWindow = 96,
                ConnectionIntervalMin = 80,
                ConnectionIntervalMax = 80,
                MaxLatency = 0,
                SupervisionTimeout = 72,
                MinCeLength = 0,
                MaxCeLength = 0,
            },
            cancellationToken: Token
        );

    private static Task<AdvertisingSet> StartSetAsync(BleAdapter adapter, bool autoRestart) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            autoRestart: autoRestart,
            cancellationToken: Token
        );

    private static Task SendDisconnectAsync(AclConnection link, CancellationToken cancellationToken) =>
        link.Device.Host.QueryCommandStatusAsync(
            new HciDisconnectCommand
            {
                ConnectionHandle = link.ConnectionHandle,
                Reason = HciCommandStatus.RemoteUserTerminatedConnection,
            },
            cancellationToken: cancellationToken
        );

    private static HciMessage RefusedDisconnect() =>
        FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed);

    /// <summary> No disconnect was sent, and the host has one connection, which answers its peer </summary>
    private static async Task ShouldBeTheOnlyLinkAsync(
        BleAdapter adapter,
        FakeController controller,
        FakeCentral central
    )
    {
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        byte[] answer = await central
            .RequestAsync((byte)AttOpCode.ATT_READ_REQ, DeviceNameHandle, 0x00)
            .WaitAsync(Watchdog, Token);
        answer[0].ShouldBe((byte)AttOpCode.ATT_READ_RSP);
        ConnectedCentral connected = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        connected.Address.ShouldBe(central.Address);
        connected.Disconnected.IsCompleted.ShouldBeFalse();
        adapter.Central.Connections.ShouldBeEmpty();
    }

    private static int OpenConnections(BleAdapter adapter) =>
        adapter.Central.Connections.Count + adapter.Peripheral.ConnectedCentrals.Count;

    /// <summary> Connects the adapter in the given role to <see cref="HciAdapter.Peer"/> on <see cref="Handle"/> </summary>
    private static async Task<Link> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        HciLeConnectionRole role
    )
    {
        if (role is HciLeConnectionRole.Central)
        {
            ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller, Handle);
            return new Link(() => peripheral.DisconnectAsync(Token), peripheral.Disconnected);
        }
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: role));
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        return new Link(() => central.DisconnectAsync(Token), central.Disconnected);
    }

    /// <summary> What the app has of a connection, in either role </summary>
    private sealed record Link(Func<Task> DisconnectAsync, Task<DisconnectInfo> Disconnected);
}
