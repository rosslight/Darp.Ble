using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Connecting to peripherals from an HCI adapter </summary>
public sealed class ConnectTests
{
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private const HciOpCode Cancel = HciOpCode.HCI_LE_Create_Connection_Cancel;
    private const ushort Handle = 0x0001;

    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Connecting_CreatesTheLinkAndAgreesOnTheMtu_AndDisposingTakesTheLinkDown()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle, serverMtu: 65);
        await connection.DisposeAsync();

        connection.MaxWritePayloadLength.ShouldBe(62);
        (await connection.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
        await Verifier.Verify(controller.Messages);
    }

    /// <summary> Older controllers and those without LE privacy have no other event </summary>
    [Fact]
    public async Task AControllerThatReportsLinksWithTheFirstConnectionEvent_Connects()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        _ = new FakePeripheral(controller, Handle);
        Task<ConnectedPeripheral> connecting = await HciAdapter.StartConnectingAsync(adapter, controller);

        await controller.PushAsync(
            HciMessage.LeEventToHost(
                new HciLeConnectionCompleteEvent
                {
                    SubEventCode = HciLeMetaSubEventType.HCI_LE_Connection_Complete,
                    Status = HciCommandStatus.Success,
                    ConnectionHandle = Handle,
                    Role = HciLeConnectionRole.Central,
                    PeerAddressType = (byte)HciAdapter.Peer.Type,
                    PeerAddress = HciAdapter.Peer.Value.ToUInt64(),
                    ConnectionInterval = 0x0050,
                    PeripheralLatency = 0x0000,
                    SupervisionTimeout = 0x0048,
                    CentralClockAccuracy = 0x00,
                }
            )
        );

        ConnectedPeripheral connection = await connecting.WithWatchdog();
        connection.Address.ShouldBe(HciAdapter.Peer);
        adapter.Central.Connections.ShouldBe([connection]);
    }

    [Fact]
    public async Task AnAddressWithoutItsType_ConnectsWithTheTypeItWasHeardWith()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using (
            IAsyncEnumerator<IGapAdvertisement> scan = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token)
        )
        {
            ValueTask<bool> next = scan.MoveNextAsync();
            await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
            // A legacy report from the random address EE:66:19:91:C4:15
            await controller.PushAsync(
                HciMessage.LeEventToHost("0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000")
            );
            (await next).ShouldBeTrue();
        }

        _ = await HciAdapter.StartConnectingAsync(
            adapter,
            controller,
            BleAddress.Parse("EE:66:19:91:C4:15", provider: null)
        );

        HciMessage command = await controller.WaitForCommandAsync(Connect);
        // After the opcode and the length: Initiator_Filter_Policy, Own_Address_Type, then Peer_Address_Type
        command.PduBytes[5].ShouldBe((byte)BleAddressType.Random);
    }

    [Fact]
    public async Task AnAddressWithoutItsType_ThatWasNeverHeard_IsUnreachable()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(
                BleAddress.Parse("11:22:33:44:55:66", provider: null),
                cancellationToken: Token
            )
        );

        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        controller.Commands.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingAnAttempt_CancelsItAtTheController(bool isAcceptedFirst)
    {
        await using var controller = new FakeController();
        controller.Hold(Connect);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        using var cancel = new CancellationTokenSource();
        Task connecting = await HciAdapter.StartConnectingAsync(adapter, controller, cancellationToken: cancel.Token);

        if (isAcceptedFirst)
            await controller.PushAsync(FakeController.CommandStatus(Connect));
        await cancel.CancelAsync();
        if (!isAcceptedFirst)
            await controller.PushAsync(FakeController.CommandStatus(Connect));

        (await CancellationOfAsync(connecting)).InnerException.ShouldBeNull();
        controller.Commands.ShouldBe([Connect, Cancel]);
    }

    [Fact]
    public async Task ALinkThatComesUpWhileCancelling_IsTakenDown()
    {
        await using var controller = new FakeController();
        // The link is up before the controller refuses the cancellation
        controller.Answer(Cancel, _ =>
            [HciAdapter.ConnectionComplete(Handle), HciMessage.CommandCompleteEventToHost("010E20000C")]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        using var cancel = new CancellationTokenSource();
        Task connecting = await HciAdapter.StartConnectingAsync(adapter, controller, cancellationToken: cancel.Token);

        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(connecting.WithWatchdog());
        controller.Commands.ShouldBe([Connect, Cancel, HciOpCode.HCI_Disconnect]);
    }

    /// <summary> The controller does not say what became of the attempt, so the app learns why its peer may still connect </summary>
    [Theory]
    [InlineData(Connect, null)]
    [InlineData(Cancel, null)]
    [InlineData(Cancel, "010E2003")] // Hardware Failure
    internal async Task ACancelledAttemptThatMayGoOn_IsCancelledWithTheCause(HciOpCode command, string? answer)
    {
        await using var controller = new FakeController();
        controller.Answer(command, _ => answer is null ? [] : [HciMessage.CommandCompleteEventToHost(answer)]);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);

        OperationCanceledException exception = await CancelUntilGivenUpAsync(adapter, controller);

        exception.InnerException.ShouldBeAssignableTo<BleException>().ShouldNotBeNull();
    }

    [Fact]
    public async Task ALinkThatComesUpAfterItsAttemptWasGivenUp_IsTakenDown()
    {
        await using var controller = new FakeController();
        // The controller cancels the attempt, but does not report its end
        controller.AnswerCommandComplete(Cancel, "010E2000");

        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        await CancelUntilGivenUpAsync(adapter, controller);

        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));

        HciMessage disconnect = await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        // Behind the opcode (2) and the length (1)
        BitConverter.ToUInt16(disconnect.PduBytes, 3).ShouldBe(Handle);
    }

    [Theory]
    [InlineData(HciCommandStatus.CommandDisallowed)]
    [InlineData(HciCommandStatus.ConnectionAlreadyExists)]
    internal async Task AControllerThatCannotConnectNow_IsBusy_AndTheNextAttemptWorks(HciCommandStatus refusal)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(Connect, _ => [FakeController.CommandStatus(Connect, refusal)]);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WithWatchdog()
        );
        controller.Answer(Connect, _ => [FakeController.CommandStatus(Connect)]);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);

        exception.Kind.ShouldBe(BleConnectErrorKind.Busy);
        exception.NativeCode.ShouldBe((int)refusal);
    }

    [Fact]
    public async Task AnAttemptTheControllerGivesUp_IsUnreachable()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task connecting = await HciAdapter.StartConnectingAsync(adapter, controller);

        // Of a failed event only the status is valid, so its role may be anything
        await controller.PushAsync(
            HciAdapter.ConnectionComplete(
                0,
                HciCommandStatus.ConnectionFailedToBeEstablishedOrSynchronizationTimeout,
                HciLeConnectionRole.Peripheral
            )
        );

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog());
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
    }

    /// <summary> The controller is no longer connecting, so waiting on would never end </summary>
    [Fact]
    public async Task ALinkToAnotherPeer_IsTakenDown_AndEndsTheAttempt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Task connecting = await HciAdapter.StartConnectingAsync(adapter, controller);

        // A public and a random address with the same value are different peers
        BleAddress other = HciAdapter.Peer with { Type = BleAddressType.Public };
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, peer: other));

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog());
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
    }

    [Fact]
    public async Task ALostTransport_FailsAPendingAttempt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task connecting = await HciAdapter.StartConnectingAsync(adapter, controller);

        controller.Fail(new IOException("The serial port is gone"));

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog());
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
    }

    [Fact]
    public async Task TwoAttemptsAtOnce_EachGetTheirOwnLink()
    {
        await using var controller = new FakeController();
        BleAddress other = BleAddress.CreateRandomAddress((UInt48)0x223344556677);
        _ = new FakePeripheral(controller, 0x0001) { Mtu = 65 };
        _ = new FakePeripheral(controller, 0x0002) { Mtu = 100 };
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        Task<ConnectedPeripheral> connectingFirst = await HciAdapter.StartConnectingAsync(adapter, controller);
        Task<ConnectedPeripheral> connectingSecond = adapter.Central.ConnectAsync(other, cancellationToken: Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        await using ConnectedPeripheral first = await connectingFirst.WithWatchdog();
        // The controller runs one attempt at a time
        await controller.WaitForCommandAsync(Connect, occurrence: 2);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0002, peer: other));
        await using ConnectedPeripheral second = await connectingSecond.WithWatchdog();

        first.MaxWritePayloadLength.ShouldBe(62);
        second.MaxWritePayloadLength.ShouldBe(97);
    }

    [Fact]
    public async Task ALinkThatGoesDownDuringTheMtuExchange_IsUnreachable()
    {
        const HciCommandStatus reason = HciCommandStatus.ConnectionFailedToBeEstablishedOrSynchronizationTimeout;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task connecting = await StartMtuExchangeAsync(adapter, controller);

        // The peripheral never answered on the new link
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle, reason));

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog());
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        exception.NativeCode.ShouldBe((int)reason);
        adapter.Central.Connections.ShouldBeEmpty();
    }

    // An exchange the peripheral starts sets the MTU for both directions, also when it rejects the one of this host

    [Fact]
    public async Task APeripheralThatRejectsTheMtuExchange_HasTheDefaultMtu_UntilItAsksForALargerOne()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task<ConnectedPeripheral> connecting = await StartMtuExchangeAsync(adapter, controller);
        await controller.PushAsync(MtuExchangeNotSupported);
        await using ConnectedPeripheral connection = await connecting.WithWatchdog();
        connection.MaxWritePayloadLength.ShouldBe(20);

        await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 100 }));

        connection.MaxWritePayloadLength.ShouldBe(97);
        // The answer tells what this host receives
        (await ReadPduAsync(controller)).ShouldBe("030502");
    }

    [Fact]
    public async Task APeripheralThatAsksForALargerMtuWhileConnecting_IsConnectedWithIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task<ConnectedPeripheral> connecting = await StartMtuExchangeAsync(adapter, controller);

        await controller.PushAsync(HciMessages.AttToHost(Handle, new AttExchangeMtuReq { ClientRxMtu = 100 }));
        await controller.PushAsync(MtuExchangeNotSupported);

        await using ConnectedPeripheral connection = await connecting.WithWatchdog();
        connection.MaxWritePayloadLength.ShouldBe(97);
    }

    /// <summary> Our central has no services. A peripheral that gets no answer runs into its ATT timeout </summary>
    [Theory]
    // Discovering primary services, with the type in 16 and in 128 bits, finds none; characteristics neither
    [InlineData("10" + "0100FFFF" + "0028", "01" + "10" + "0100" + "0A")]
    [InlineData("10" + "0100FFFF" + "FB349B5F80000080001000000028" + "0000", "01" + "10" + "0100" + "0A")]
    [InlineData("08" + "0100FFFF" + "FB349B5F80000080001000000328" + "0000", "01" + "08" + "0100" + "0A")]
    // A type that groups nothing, and a range that ends before it starts
    [InlineData("10" + "0100FFFF" + "0328", "01" + "10" + "0100" + "10")]
    [InlineData("08" + "05000100" + "0328", "01" + "08" + "0500" + "01")]
    // Read Blob has no attribute to read, Prepare Write is not supported, and an MTU request of one byte is malformed
    [InlineData("0C" + "03000000", "01" + "0C" + "0300" + "01")]
    [InlineData("16" + "0300000001", "01" + "16" + "0000" + "06")]
    [InlineData("02" + "64", "01" + "02" + "0000" + "04")]
    public async Task ARequestOfAPeripheral_ThatOurCentralCannotServe_GetsAnError(string request, string error)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);

        await controller.PushAsync(HciMessages.AttToHost(Handle, Convert.FromHexString(request)));

        (await ReadPduAsync(controller)).ShouldBe(error);
    }

    private static HciMessage MtuExchangeNotSupported { get; } =
        HciMessages.AttErrorResponse(
            Handle,
            AttOpCode.ATT_EXCHANGE_MTU_REQ,
            0x0000,
            AttErrorCode.RequestNotSupportedError
        );

    /// <summary> Brings the link up until the host asked for the MTU; the test answers </summary>
    private static async Task<Task<ConnectedPeripheral>> StartMtuExchangeAsync(
        BleAdapter adapter,
        FakeController controller
    )
    {
        Task<ConnectedPeripheral> connecting = await HciAdapter.StartConnectingAsync(adapter, controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await ReadPduAsync(controller);
        return connecting;
    }

    /// <summary> The next ATT PDU of the host, in hex </summary>
    private static async Task<string> ReadPduAsync(FakeController controller)
    {
        HciMessage packet = await controller.ReadAclAsync(Token).AsTask().WithWatchdog();
        // The ACL header (4) and the L2CAP header (4) come first
        return Convert.ToHexString(packet.PduBytes, 8, packet.PduBytes.Length - 8);
    }

    /// <summary> Cancels an attempt whose end the controller does not report, until the host waits no longer for it </summary>
    private async Task<OperationCanceledException> CancelUntilGivenUpAsync(
        BleAdapter adapter,
        FakeController controller
    )
    {
        using var cancel = new CancellationTokenSource();
        Task connecting = await HciAdapter.StartConnectingAsync(adapter, controller, cancellationToken: cancel.Token);
        await cancel.CancelAsync();
        await HciAdapter.TimeOutAsync(connecting, _time);
        return await CancellationOfAsync(connecting);
    }

    /// <summary> What a cancelled task threw; Shouldly makes a new exception of it, without the cause </summary>
    private static async Task<OperationCanceledException> CancellationOfAsync(Task cancelled)
    {
        Exception? exception = await Record.ExceptionAsync(() => cancelled.WithWatchdog());
        return exception.ShouldBeAssignableTo<OperationCanceledException>().ShouldNotBeNull();
    }
}
