using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// A controller without the enhanced event reports its links with the first LE Connection Complete event; they come up as
/// any other does
/// </summary>
public sealed class FirstConnectionCompleteTests
{
    private const ushort Handle = 0x0001;
    private const int LinkReportedAgain = 2107;

    private static readonly BleAddress OtherPeer = BleAddress.CreateRandomAddress((UInt48)0xC0C1C2C3C4C5);

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Connecting_ReturnsTheLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HciAdapter.FirstConnectionComplete(Handle));
        await controller.ReadAclAsync(Token).AsTask().WaitAsync(Watchdog, Token);
        await controller.PushAsync(HciMessages.AttExchangeMtuResponse(Handle, serverRxMtu: 65));

        ConnectedPeripheral connection = await connecting.WaitAsync(Watchdog, Token);
        connection.Address.ShouldBe(HciAdapter.Peer);
        adapter.Central.Connections.ShouldBe([connection]);
    }

    [Fact]
    public async Task AFailure_EndsTheAttemptToConnect()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(
            HciAdapter.FirstConnectionComplete(
                handle: 0,
                HciCommandStatus.ConnectionFailedToBeEstablishedOrSynchronizationTimeout
            )
        );

        var failure = await Should.ThrowAsync<BleConnectException>(() => connecting.WaitAsync(Watchdog, Token));
        failure.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
    }

    [Fact]
    public async Task ACentral_IsServed()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle, HciAdapter.Peer);

        await controller.PushAsync(
            HciAdapter.FirstConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral, peer: central.Address)
        );

        adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem().Address.ShouldBe(central.Address);
        byte[] answer = await central
            .RequestAsync((byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00)
            .WaitAsync(Watchdog, Token);
        answer[0].ShouldBe((byte)AttOpCode.ATT_EXCHANGE_MTU_RSP);
    }

    /// <summary> A controller should only send one of the events for a link, but one that sends both has no second link </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkReportedWithBothEvents_StaysOneConnection(bool isFirstEventFirst)
    {
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        HciMessage first = HciAdapter.FirstConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral);
        HciMessage enhanced = HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral);

        await controller.PushAsync(isFirstEventFirst ? first : enhanced);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        await controller.PushAsync(isFirstEventFirst ? enhanced : first);

        adapter.Peripheral.ConnectedCentrals.ShouldBe([central]);
        central.Disconnected.IsCompleted.ShouldBeFalse();
        logger.Entries.ShouldContain(entry => entry.EventId.Id == LinkReportedAgain);
    }

    [Fact]
    public async Task ANewPeerOnTheHandle_EndsTheOldLinkAsLost()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        await controller.PushAsync(HciAdapter.FirstConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));
        ConnectedCentral old = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        await controller.PushAsync(
            HciAdapter.FirstConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral, peer: OtherPeer)
        );

        (await old.Disconnected.WaitAsync(Watchdog, Token)).Reason.ShouldBe(DisconnectReason.LinkLost);
        adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem().Address.ShouldBe(OtherPeer);
    }
}
