using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Taking links down, in both roles </summary>
public sealed class DisconnectTests
{
    private const ushort Handle = 0x0001;

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    public async Task ADisconnectWaitingBehindACommand_IsNotSent_OnceItsLinkWentDown(HciLeConnectionRole role)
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
    public async Task AFailedDisconnectionComplete_LeavesTheConnectionUsable(HciLeConnectionRole role)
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
    public async Task ADisconnectTheControllerCannotDo_FailsWithItsStatus(HciLeConnectionRole role, bool isAccepted)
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
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    public async Task ATransportLostWhileDisconnecting_IsTheEndOfTheConnection(HciLeConnectionRole role)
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
    public async Task ATransportThatRefusesAnAclPacket_EndsTheConnection(HciLeConnectionRole role)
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
    public async Task ACancelledAttemptWhoseLinkCannotBeTakenDown_IsStillCancelled()
    {
        await using var controller = new FakeController();
        // The link comes up as the attempt is cancelled
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ =>
            [HciAdapter.ConnectionComplete(Handle), HciMessage.CommandCompleteEventToHost("010E20000C")]
        );
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect), FailedDisconnection()]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: cancel.Token
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(connecting.WaitAsync(Watchdog, Token));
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

    /// <summary> Disconnection Complete with the status Command Disallowed: the link stays up </summary>
    private static HciMessage FailedDisconnection() =>
        HciMessages.HciDisconnectionCompleteEvent(Handle, status: HciCommandStatus.CommandDisallowed);

    /// <summary> Connects the adapter in the given role to a peer on <see cref="Handle"/> </summary>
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
        ConnectedCentral central = await WaitForCentralAsync(adapter);
        return new Link(() => central.DisconnectAsync(Token), central.Disconnected);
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
