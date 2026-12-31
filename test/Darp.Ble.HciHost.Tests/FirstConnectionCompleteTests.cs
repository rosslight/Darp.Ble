using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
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
        await controller.ReadAclAsync(Token).AsTask().WithWatchdog();
        await controller.PushAsync(HciMessages.AttExchangeMtuResponse(Handle, serverRxMtu: 65));

        ConnectedPeripheral connection = await connecting.WaitAsync(Watchdog, Token);
        connection.Address.ShouldBe(HciAdapter.Peer);
        adapter.Central.Connections.ShouldBe([connection]);
    }
}
