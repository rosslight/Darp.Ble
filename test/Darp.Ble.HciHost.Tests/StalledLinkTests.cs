using System.Buffers.Binary;
using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// A peer that accepts no data keeps its packets in the controller's 3 buffers, which all links share. Its link is taken
/// down after 20 s without progress, once another link needs a buffer
/// </summary>
public sealed class StalledLinkTests
{
    /// <summary> 20 ticks, one second apart </summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);

    /// <summary> Progress between two ticks leaves the first one short </summary>
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(1);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new();

    /// <summary> Short writes fill the buffers with whole frames, long ones leave a frame half sent </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task AReadOfAnotherLink_GoesThrough_AndTheAppOfTheStalledLinkLearnsWhyItEnded(int length)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (ConnectedPeripheral healthy, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        using NotificationStream<byte[]> stream = streamed.Subscribe();
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, length);
        Task<byte[]> pendingRead = streamed.ReadAsync(Token);

        Task<byte[]> read = stored.ReadAsync(Token);
        _time.Run(StallTimeout - Rest);
        await Task.Delay(50, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        _time.Run(Rest);

        await read.WithWatchdog();
        DisconnectInfo info = await stalled.Disconnected.WithWatchdog();
        info.Reason.ShouldBe(DisconnectReason.Stalled);
        info.NativeCode.ShouldBe((int)HciCommandStatus.ConnectionTerminatedByLocalHost);
        // What waited for a buffer, what waited for an answer and the stream all end with the reason
        BleDisconnectedException failure = await Should.ThrowAsync<BleDisconnectedException>(writes[^1]);
        failure.Info.ShouldBe(info);
        failure.IsTransient.ShouldBeTrue();
        (await Should.ThrowAsync<BleDisconnectedException>(pendingRead)).Info.ShouldBe(info);
        BleDisconnectedException streamEnd = await Should.ThrowAsync<BleDisconnectedException>(async () =>
        {
            await foreach (byte[] _ in stream.WithCancellation(Token)) { }
        });
        streamEnd.Info.ShouldBe(info);
        healthy.Disconnected.IsCompleted.ShouldBeFalse();
    }

    /// <summary> The buffers are full before the second link exists, and the stall is older than 20 s when it comes </summary>
    [Fact]
    public async Task ALinkThatConnectsLater_GetsTheBuffersOfASingleStalledLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        _time.Run(TimeSpan.FromMinutes(5));
        await Task.Delay(50, Token);
        // Nobody else needs the buffers
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        stalled.Disconnected.IsCompleted.ShouldBeFalse();

        Task connecting = ConnectAsync(adapter, controller, 2);
        await HciAdapter.TimeOutAsync(connecting, _time);
        await connecting;

        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    [Fact]
    public async Task ACentralThatAcceptsNoData_IsDisconnected_WhenTheAnswerToAnotherWaits()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        var service = new LocalGattServiceBuilder(0x180F);
        LocalGattCharacteristic feed = service.AddCharacteristic(0xFF01, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var stalled = new FakeCentral(controller, 0x0001);
        var healthy = new FakeCentral(controller, 0x0002);
        await stalled.ConnectAsync();
        await healthy.ConnectAsync();
        ConnectedCentral toStalled = await HciAdapter.WaitForCentralAsync(adapter, stalled.Address);
        ConnectedCentral toHealthy = await HciAdapter.WaitForCentralAsync(adapter, healthy.Address);
        // Turns notifications on: GAP and GATT take the handles up to 11, the value has 14 and its CCCD 15
        (await stalled.RequestAsync(0x12, 0x0F, 0x00, 0x01, 0x00)).ShouldBe([0x13]);
        // The host handled the completion of that answer before the clock moves, so it is not progress later
        await controller.CompletePacketsAsync(healthy.Handle, 0);
        controller.StalledLink = 0x0001;
        Task[] notifications =
        [
            .. Enumerable.Range(0, 5).Select(_ => feed.NotifyAsync(toStalled, new byte[] { 1 }, Token).AsTask()),
        ];
        _time.Run(TimeSpan.FromSeconds(4));
        // The host has the request before the clock moves on
        await healthy.SendAsync(0x0A, 0x0F, 0x00).WithWatchdog();
        Task<byte[]> answer = healthy.NextAnswerAsync();
        answer.IsCompleted.ShouldBeFalse();

        _time.Run(TimeSpan.FromSeconds(16));

        (await answer.WithWatchdog()).ShouldBe([0x0B, 0x00, 0x00]);
        (await toStalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        (await Should.ThrowAsync<BleDisconnectedException>(notifications[^1])).Info.Reason.ShouldBe(
            DisconnectReason.Stalled
        );
        toHealthy.Disconnected.IsCompleted.ShouldBeFalse();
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
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral paused, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (ConnectedPeripheral other, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task waiting = stored.WriteWithoutResponseAsync(new byte[1], Token).AsTask();
        _time.Run(TimeSpan.FromSeconds(5));

        for (var i = 0; i < pauses; i++)
        {
            // One jump: the timer fires once, late
            _time.Advance(TimeSpan.FromSeconds(15));
            _time.Run(TimeSpan.FromMilliseconds(500));
        }
        // Long enough for a disconnect to be sent
        await Task.Delay(50, Token);
        controller.StalledLink = null;
        await controller.CompletePacketsAsync(0x0001, 3);

        await Task.WhenAll([.. writes, waiting]).WithWatchdog();
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        loggerFactory.Entries.ShouldNotContain(entry => entry.EventId.Name == "StalledLink");
        paused.Disconnected.IsCompleted.ShouldBeFalse();
        other.Disconnected.IsCompleted.ShouldBeFalse();
    }

    /// <summary> The host can be disposed without its device </summary>
    [Fact]
    public async Task ADisposedHost_ReportsNoStalledLink()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, _time, loggerFactory: null);
        device.TakeLinks();
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0002));
        device.TryGetConnection(0x0001, out AclConnection? stalled).ShouldBeTrue();
        device.TryGetConnection(0x0002, out AclConnection? other).ShouldBeTrue();
        var reports = 0;
        stalled.Stalled += (_, _) => reports++;
        controller.CompletePacketsAutomatically = false;
        var write = new AttWriteCmd { Handle = 0x0003, Value = new byte[1] };
        for (var i = 0; i < 3; i++)
            await stalled.SendGattPacketAsync(write, onHandOff: null, Token);
        Task waiting = other.SendGattPacketAsync(write, onHandOff: null, Token).AsTask();

        device.Host.Dispose();
        _time.Run(StallTimeout);

        await Should.ThrowAsync<HciException>(waiting.WithWatchdog());
        reports.ShouldBe(0);
    }

    /// <summary> The link was down already, and its end was never reported. The refusal frees its buffers and is no stall </summary>
    [Fact]
    public async Task AStalledLinkTheControllerDoesNotKnow_EndsAsLost()
    {
        await using var controller = new FakeController();
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier)]
        );

        _time.Run(StallTimeout);

        await read.WithWatchdog();
        DisconnectInfo info = await stalled.Disconnected.WithWatchdog();
        info.ShouldBe(new DisconnectInfo(DisconnectReason.LinkLost, (int)HciCommandStatus.UnknownConnectionIdentifier));
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The peer never acknowledged the disconnect, which some controllers report as an LL Response Timeout </summary>
    [Fact]
    public async Task AStalledLinkWhosePeerDoesNotAnswerTheController_EndsAsStalled()
    {
        const HciCommandStatus llResponseTimeout = (HciCommandStatus)0x22;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        AnswerDisconnects(controller, llResponseTimeout);

        _time.Run(StallTimeout);

        DisconnectInfo info = await stalled.Disconnected.WithWatchdog();
        info.ShouldBe(new DisconnectInfo(DisconnectReason.Stalled, 0x22));
        await read.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The link ends another way while it is being taken down, so that is the reason, not the stall </summary>
    [Theory]
    [InlineData(HciCommandStatus.RemoteUserTerminatedConnection, DisconnectReason.RemoteRequest)]
    [InlineData(HciCommandStatus.ConnectionTimeout, DisconnectReason.LinkLost)]
    internal async Task AnEndThatComesFirst_IsTheReason(HciCommandStatus status, DisconnectReason reason)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        AnswerDisconnects(controller, status);

        _time.Run(StallTimeout);

        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(reason);
        await read.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    [Fact]
    public async Task AStalledLink_IsTakenDown_WhenTheAppsLoggerThrows()
    {
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is not "StalledLink")
                return;
            thrown.TrySetResult();
            throw new InvalidOperationException("Logging failed");
        });
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);

        _time.Run(StallTimeout);

        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await read.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
        // The host logs after it asked for the disconnect
        await thrown.Task.WithWatchdog();
    }

    /// <summary> The controller takes the links down and reports the given reason </summary>
    private static void AnswerDisconnects(FakeController controller, HciCommandStatus reason) =>
        controller.Answer(HciOpCode.HCI_Disconnect, command =>
            [
                FakeController.CommandStatus(HciOpCode.HCI_Disconnect),
                // Opcode (2), length (1), handle (2), reason (1)
                HciMessages.HciDisconnectionCompleteEvent(
                    BinaryPrimitives.ReadUInt16LittleEndian(command.PduBytes.AsSpan(3)),
                    reason
                ),
            ]
        );

    /// <summary> More writes than the controller has buffers </summary>
    private static Task[] Stream(RemoteGattCharacteristic characteristic, int length) =>
        [
            .. Enumerable
                .Range(0, 5)
                .Select(_ => characteristic.WriteWithoutResponseAsync(new byte[length], Token).AsTask()),
        ];

    /// <summary> Connects the n-th link to a peripheral that answers </summary>
    private static async Task<(ConnectedPeripheral, RemoteGattCharacteristic)> ConnectAsync(
        BleAdapter adapter,
        FakeController controller,
        ushort handle,
        ushort interval = 0x0050,
        ushort latency = 0x0000,
        ushort supervisionTimeout = 0x0048
    )
    {
        var peripheral = new FakePeripheral(controller, handle) { Mtu = 517 }.AddService(0x180F, service =>
            service.AddCharacteristic(
                0xFF01,
                GattProperty.WriteWithoutResponse | GattProperty.Read | GattProperty.Notify
            )
        );
        _ = FakePeripheral.ServeAsync(controller, peripheral);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1, occurrence: handle);
        await controller.PushAsync(
            HciAdapter.ConnectionComplete(
                handle,
                interval: interval,
                latency: latency,
                supervisionTimeout: supervisionTimeout
            )
        );
        ConnectedPeripheral connection = await connecting;
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        return (connection, (await service.DiscoverCharacteristicsAsync(Token))[0]);
    }
}
