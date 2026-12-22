using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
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
            return new Link(() => peripheral.DisconnectAsync(Token));
        }
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: role));
        ConnectedCentral central = await WaitForCentralAsync(adapter);
        return new Link(() => central.DisconnectAsync(Token));
    }

    private static async Task<ConnectedCentral> WaitForCentralAsync(BleAdapter adapter)
    {
        while (adapter.Peripheral.ConnectedCentrals.Count == 0)
            await Task.Delay(5, Token);
        return adapter.Peripheral.ConnectedCentrals[0];
    }

    /// <summary> What the app has of a connection, in either role </summary>
    private sealed record Link(Func<Task> DisconnectAsync);
}
