using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Sharing the controller's 3 ACL buffers of 251 bytes between links </summary>
public sealed class FlowControlTests
{
    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AWriteWithoutResponse_CompletesOnceTheControllerHasABufferForIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link link = await ConnectAsync(adapter, controller);
        controller.CompletePacketsAutomatically = false;

        for (byte i = 0; i < 3; i++)
            link.WriteAsync(i).IsCompletedSuccessfully.ShouldBeTrue();
        Task fourth = link.WriteAsync(3);
        fourth.IsCompleted.ShouldBeFalse();
        await controller.CompletePacketsAsync(link.Peripheral.Handle);

        await fourth.WithWatchdog();
    }

    [Fact]
    public async Task AWriteCancelledWhileWaitingForABuffer_IsNeverSent()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link link = await ConnectAsync(adapter, controller);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await link.WriteAsync(i);
        using var cancel = new CancellationTokenSource();
        Task cancelled = link.Characteristic.WriteWithoutResponseAsync(new byte[] { 0xCC }, cancel.Token).AsTask();

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled.WithWatchdog());
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(link.Peripheral.Handle, 3);
        await link.WriteAsync(0xDD);
        // Its answer comes after everything sent before
        await link.Characteristic.ReadAsync(Token);

        link.Peripheral.Received.Where(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_CMD)
            .Select(pdu => pdu[3])
            .ShouldBe([0, 1, 2, 0xDD]);
    }

    [Fact]
    public async Task ALongWrite_IsSentInFragments_AndTheCallerMayReuseItsBufferOnceItCompleted()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link link = await ConnectAsync(adapter, controller);
        controller.CompletePacketsAutomatically = false;
        // One buffer left for the first fragment
        await link.WriteAsync(1);
        await link.WriteAsync(2);
        byte[] value = [.. Enumerable.Range(0, 300).Select(i => (byte)i)];
        byte[] expected = [.. value];

        await link.WriteAsync(value).WithWatchdog();
        Array.Clear(value);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(link.Peripheral.Handle, 3);
        await link.Characteristic.ReadAsync(Token);

        byte[] write = link.Peripheral.Received.Single(pdu =>
            pdu[0] == (byte)AttOpCode.ATT_WRITE_CMD && pdu.Length > 4
        );
        write[3..].ShouldBe(expected);
    }

    /// <summary> A dual-mode controller may have no buffers for LE alone, which either value of zero says </summary>
    [Theory]
    [InlineData("01022000000000")]
    [InlineData("01022000FB0000")]
    public async Task AControllerWithoutLeBuffers_GetsPacketsAsItsSharedBuffersAllow(string leBufferSize)
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Buffer_Size_V1, leBufferSize);
        // 64 bytes per ACL packet, 2 packets in the controller; 255 bytes and 8 packets for synchronous data
        controller.AnswerCommandComplete(HciOpCode.HCI_Read_Buffer_Size, "010510004000FF02000800");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link link = await ConnectAsync(adapter, controller);
        controller.CompletePacketsAutomatically = false;
        controller.StartRecording();

        // 100 bytes with 7 bytes of L2CAP and ATT headers take both buffers
        await link.WriteAsync(new byte[100]).WithWatchdog();
        Task waiting = link.WriteAsync(1);
        waiting.IsCompleted.ShouldBeFalse();
        await controller.CompletePacketsAsync(link.Peripheral.Handle);
        await waiting.WithWatchdog();

        // Each with an ACL header of 4 bytes
        controller.AclPackets.Select(packet => packet.Packet.Length).ShouldBe([4 + 64, 4 + 43, 4 + 8]);
    }

    [Fact]
    public async Task ALinkThatGoesDown_FailsItsWaitingWrite_AndReturnsItsBuffers()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link first = await ConnectAsync(adapter, controller, 0x0001);
        Link second = await ConnectAsync(adapter, controller, 0x0002);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await first.WriteAsync(i);
        Task waiting = first.WriteAsync(4);

        await first.Peripheral.DisconnectAsync();

        await Should.ThrowAsync<BleDisconnectedException>(waiting.WithWatchdog());
        second.WriteAsync(5).IsCompletedSuccessfully.ShouldBeTrue();
    }

    /// <summary>
    /// A peer that accepts no data keeps its packets in the buffers all links share. Its link is taken down after 20 s
    /// without progress, once another link needs one
    /// </summary>
    /// <param name="length"> Short writes fill the buffers with whole frames, long ones leave a frame half sent </param>
    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task AStalledLink_IsTakenDown_SoTheReadOfAnotherOneGoesThrough(int length)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link stalled = await ConnectAsync(adapter, controller, 0x0001);
        Link healthy = await ConnectAsync(adapter, controller, 0x0002);
        using NotificationStream<byte[]> stream = stalled.Characteristic.Subscribe();
        controller.StalledLink = stalled.Peripheral.Handle;
        Task[] writes = [.. Enumerable.Range(0, 5).Select(_ => stalled.WriteAsync(new byte[length]))];
        Task<byte[]> pendingRead = stalled.Characteristic.ReadAsync(Token);

        Task<byte[]> read = healthy.Characteristic.ReadAsync(Token);
        _time.Run(TimeSpan.FromSeconds(20));

        await read.WithWatchdog();
        DisconnectInfo info = await stalled.Connection.Disconnected.WithWatchdog();
        info.Reason.ShouldBe(DisconnectReason.Stalled);
        healthy.Connection.Disconnected.IsCompleted.ShouldBeFalse();
        // What waited for a buffer, what waited for an answer and the stream all end with the reason
        Task[] ended = [writes[^1], pendingRead, stream.FirstAsync(Token).AsTask()];
        foreach (Task task in ended)
        {
            BleDisconnectedException failure = await Should.ThrowAsync<BleDisconnectedException>(task.WithWatchdog());
            failure.Info.ShouldBe(info);
            failure.IsTransient.ShouldBeTrue();
        }
    }

    /// <summary>
    /// The process stands still while both links are busy, e.g. in a debugger or in standby. The controller completes
    /// packets meanwhile, but the host handles their event only after it looked for stalled links
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task APauseOfTheProcess_EndsNoLink(int pauses)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        Link paused = await ConnectAsync(adapter, controller, 0x0001);
        Link other = await ConnectAsync(adapter, controller, 0x0002);
        controller.StalledLink = paused.Peripheral.Handle;
        Task[] writes = [.. Enumerable.Range(0, 5).Select(_ => paused.WriteAsync(1)), other.WriteAsync(2)];
        _time.Run(TimeSpan.FromSeconds(5));

        for (var i = 0; i < pauses; i++)
        {
            // One jump: the timer fires once, late
            _time.Advance(TimeSpan.FromSeconds(15));
            _time.Run(TimeSpan.FromMilliseconds(500));
        }
        controller.StalledLink = null;
        await controller.CompletePacketsAsync(paused.Peripheral.Handle, 3);

        await Task.WhenAll(writes).WithWatchdog();
        await paused.Characteristic.ReadAsync(Token).WithWatchdog();
        // The first reason to take a link down is the one that counts
        await paused.Connection.DisconnectAsync(Token).WithWatchdog();
        (await paused.Connection.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
        other.Connection.Disconnected.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ARequestCancelledAfterItWasSent_LeavesNoUnobservedException_WhenItsLinkGoesDown()
    {
        // No other test uses this reason
        const HciCommandStatus reason = HciCommandStatus.RemoteDeviceTerminatedConnectionDueToLowResources;

        IReadOnlyList<Exception> unobserved = await UnobservedExceptions.FindAsync(CancelAndDisconnectAsync, e =>
            e.ToString().Contains(reason.ToString(), StringComparison.Ordinal)
        );

        unobserved.ShouldBeEmpty();

        async Task CancelAndDisconnectAsync()
        {
            await using var controller = new FakeController();
            await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
            Link link = await ConnectAsync(adapter, controller);
            link.Peripheral.HoldAnswers = true;
            using var cancel = new CancellationTokenSource();
            Task<byte[]> read = link.Characteristic.ReadAsync(cancel.Token);
            await link.Peripheral.WaitForReceivedAsync(received => received[^1][0] == (byte)AttOpCode.ATT_READ_REQ);
            await cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(read.WithWatchdog());

            await link.Peripheral.DisconnectAsync(reason);
        }
    }

    /// <summary> Connects to a peripheral with one characteristic </summary>
    private static async Task<Link> ConnectAsync(BleAdapter adapter, FakeController controller, ushort handle = 0x0001)
    {
        FakePeripheral peripheral = new FakePeripheral(controller, handle) { Mtu = 517 }.AddService(0x180F, service =>
            service.AddCharacteristic(
                0xFF01,
                GattProperty.WriteWithoutResponse | GattProperty.Read | GattProperty.Notify
            )
        );
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        return new Link(connection, (await service.DiscoverCharacteristicsAsync(Token))[0], peripheral);
    }

    private sealed record Link(
        ConnectedPeripheral Connection,
        RemoteGattCharacteristic Characteristic,
        FakePeripheral Peripheral
    )
    {
        /// <summary> Writes without a response </summary>
        public Task WriteAsync(params byte[] value) => Characteristic.WriteWithoutResponseAsync(value, Token).AsTask();
    }
}
