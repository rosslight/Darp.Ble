using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Sharing the controller's 3 ACL buffers of 251 bytes between links </summary>
public sealed class FlowControlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(
        BleAdapter Adapter,
        RemoteGattCharacteristic Characteristic,
        FakePeripheral Peripheral
    )> ConnectAsync(
        FakeController controller,
        BleAdapter? adapter = null,
        ushort handle = 0x0001,
        TimeProvider? time = null
    )
    {
        adapter ??= await HciAdapter.OpenAsync(controller, time);
        var peripheral = new FakePeripheral(controller, handle) { Mtu = 517 }.AddService(0x180F, service =>
            service.AddCharacteristic(0xFF01, GattProperty.WriteWithoutResponse | GattProperty.Read)
        );
        _ = FakePeripheral.ServeAsync(controller, peripheral);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        // The n-th link is the n-th connection attempt
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1, occurrence: handle);
        await controller.PushAsync(HciAdapter.ConnectionComplete(handle));
        ConnectedPeripheral connection = await connecting;
        RemoteGattCharacteristic characteristic = (
            await (await connection.DiscoverServiceAsync(0x180F, Token)).DiscoverCharacteristicsAsync(Token)
        )[0];
        return (adapter, characteristic, peripheral);
    }

    [Fact]
    public async Task AWriteWithoutResponse_CompletesOnceTheControllerHasABufferForIt()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;

        for (byte i = 0; i < 3; i++)
            characteristic.WriteWithoutResponseAsync(new[] { i }, Token).IsCompletedSuccessfully.ShouldBeTrue();
        ValueTask fourth = characteristic.WriteWithoutResponseAsync(new byte[] { 3 }, Token);
        fourth.IsCompleted.ShouldBeFalse();
        await controller.CompletePacketsAsync(0x0001);

        await fourth;
    }

    [Fact]
    public async Task AWriteCancelledWhileWaitingForABuffer_IsNeverSent()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) = await ConnectAsync(
            controller
        );
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        ValueTask cancelled = characteristic.WriteWithoutResponseAsync(new byte[] { 0xCC }, cancel.Token);

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled.AsTask());
        await controller.CompletePacketsAsync(0x0001, 3);
        controller.CompletePacketsAutomatically = true;
        await characteristic.WriteWithoutResponseAsync(new byte[] { 0xDD }, Token);
        await characteristic.ReadAsync(Token);

        byte[][] commands = [.. peripheral.Received.Where(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_CMD)];
        commands.Select(pdu => pdu[3]).ShouldBe([0, 1, 2, 0xDD]);
    }

    [Fact]
    public async Task ALongWrite_IsSentInFragments_AndTheCallerMayReuseItsBufferOnceItCompleted()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) = await ConnectAsync(
            controller
        );
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        // One buffer left for the first fragment
        await characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        await characteristic.WriteWithoutResponseAsync(new byte[] { 2 }, Token);
        byte[] value = [.. Enumerable.Range(0, 300).Select(i => (byte)i)];
        byte[] expected = [.. value];

        await characteristic.WriteWithoutResponseAsync(value, Token);
        Array.Clear(value);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(0x0001, 3);
        await characteristic.ReadAsync(Token);

        byte[] write = peripheral.Received.Single(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_CMD && pdu.Length > 4);
        write[3..].ShouldBe(expected);
        controller.AclPackets.Count(packet => packet.Packet.Length > 100).ShouldBe(1);
    }

    [Theory]
    [InlineData("01022000000000")]
    // Either value of zero means that there are no buffers for LE alone
    [InlineData("01022000FB0000")]
    [InlineData("01022000000003")]
    public async Task AControllerWithoutLeBuffers_GetsPacketsAsItsSharedBuffersAllow(string leBufferSize)
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Buffer_Size_V1, leBufferSize);
        // 64 bytes per ACL packet, 2 packets in the controller; 255 bytes and 8 packets for synchronous data
        controller.AnswerCommandComplete(HciOpCode.HCI_Read_Buffer_Size, "010510004000FF02000800");
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller)
            .WaitAsync(TimeSpan.FromSeconds(5), Token);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        controller.StartRecording();

        // 100 bytes with 7 bytes of L2CAP and ATT headers take both buffers
        await characteristic.WriteWithoutResponseAsync(new byte[100], Token);
        ValueTask waiting = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        waiting.IsCompleted.ShouldBeFalse();
        await controller.CompletePacketsAsync(0x0001);
        await waiting;

        // Each with an ACL header of 4 bytes
        controller.AclPackets.Select(packet => packet.Packet.Length).ShouldBe([4 + 64, 4 + 43, 4 + 8]);
    }

    [Fact]
    public async Task ALinkThatGoesDown_FailsItsWaitingWrite_AndReturnsItsBuffers()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic first, FakePeripheral peripheral) = await ConnectAsync(
            controller,
            handle: 0x0001
        );
        await using BleAdapter owned = adapter;
        (_, RemoteGattCharacteristic second, _) = await ConnectAsync(controller, adapter, handle: 0x0002);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await first.WriteWithoutResponseAsync(new[] { i }, Token);
        ValueTask waiting = first.WriteWithoutResponseAsync(new byte[] { 4 }, Token);

        await peripheral.DisconnectAsync();

        await Should.ThrowAsync<BleDisconnectedException>(waiting.AsTask());
        // The controller freed the buffers of the link that went down
        second.WriteWithoutResponseAsync(new byte[] { 5 }, Token).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task ARequestCancelledAfterItWasSent_LeavesNoUnobservedException_WhenItsLinkGoesDown()
    {
        (await FindUnobservedAsync(RunAsync)).ShouldBeEmpty();

        static async Task RunAsync(HciCommandStatus reason)
        {
            await using var controller = new FakeController();
            (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) =
                await ConnectAsync(controller);
            await using BleAdapter owned = adapter;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            peripheral.HoldAnswers = true;
            Task<byte[]> read = characteristic.ReadAsync(cancel.Token);
            await peripheral.WaitForReceivedAsync(received => received[^1][0] == (byte)AttOpCode.ATT_READ_REQ);
            await cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(read);

            await peripheral.DisconnectAsync(reason);
        }
    }

    /// <summary> Finds what an action that ends its link with the given reason leaves behind </summary>
    private static Task<IReadOnlyList<Exception>> FindUnobservedAsync(Func<HciCommandStatus, Task> action)
    {
        // No other test uses this reason
        const HciCommandStatus reason = HciCommandStatus.RemoteDeviceTerminatedConnectionDueToLowResources;
        return UnobservedExceptions.FindAsync(
            () => action(reason),
            e => e.ToString().Contains(reason.ToString(), StringComparison.Ordinal)
        );
    }
}
