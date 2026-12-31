using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// The controller reports a link as up on a handle the host still has a link for: it is a new one, and the end of the old
/// link got lost
/// </summary>
public sealed class KnownHandleTests
{
    private const ushort Handle = 0x0001;

    // The value of the device name, after the GAP service and its declaration
    private const byte DeviceNameHandle = 0x03;
    private const ushort DefaultMtu = 23;

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
