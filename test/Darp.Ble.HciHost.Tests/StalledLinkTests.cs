using System.Buffers.Binary;
using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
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
/// down after 10 s without progress, once another link needs a buffer
/// </summary>
public sealed class StalledLinkTests
{
    /// <summary> Two more looks at the links, one second apart, have to find the same </summary>
    private static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(2);

    /// <summary> The 10 s every link has, and the confirmation </summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(10) + Confirmation;
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(1);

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

    /// <summary> A peripheral that listens every 4 s takes 44 s for the 10 parts of a packet of 251 bytes and the acknowledgement, longer than a request may </summary>
    [Fact]
    public async Task ALinkWithALongIntervalAndLatency_HasLonger()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(
            adapter,
            controller,
            1,
            interval: 0x0320,
            latency: 0x0003,
            supervisionTimeout: 0x0321
        );
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task waiting = stored.WriteWithoutResponseAsync(new byte[1], Token).AsTask();

        _time.Run(TimeSpan.FromSeconds(44) + Confirmation - Rest);
        await Task.Delay(50, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        _time.Run(Rest);

        await waiting.WithWatchdog();
        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The update arrives during the stall: 1 s between two events, so 10 parts and the acknowledgement with a latency of 1 take 22 s </summary>
    [Theory]
    [InlineData(HciCommandStatus.Success, 22)]
    [InlineData(HciCommandStatus.UnsupportedRemoteFeature, 10)]
    internal async Task AConnectionUpdate_GivesARunningStallItsNewLimit_UnlessItFailed(
        HciCommandStatus status,
        int limitSeconds
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task waiting = stored.WriteWithoutResponseAsync(new byte[1], Token).AsTask();
        _time.Run(TimeSpan.FromSeconds(5));

        await UpdateAsync(controller, 0x0001, interval: 0x0320, latency: 0x0001, supervisionTimeout: 0x0191, status);
        _time.Run(TimeSpan.FromSeconds(limitSeconds - 5) + Confirmation - Rest);
        await Task.Delay(50, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        _time.Run(Rest);

        await waiting.WithWatchdog();
        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The link had 44 s for its packet; from the update on it has 10 s </summary>
    [Fact]
    public async Task AConnectionUpdateToAShortInterval_LeavesARunningPacketTheNewLimit()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(
            adapter,
            controller,
            1,
            interval: 0x0320,
            latency: 0x0003,
            supervisionTimeout: 0x0321
        );
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task waiting = stored.WriteWithoutResponseAsync(new byte[1], Token).AsTask();
        _time.Run(TimeSpan.FromSeconds(16));

        await UpdateAsync(controller, 0x0001, interval: 0x0018, latency: 0x0000, supervisionTimeout: 0x01F4);
        _time.Run(StallTimeout - Rest);
        await Task.Delay(50, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        _time.Run(Rest);

        await waiting.WithWatchdog();
        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The buffers are full before the second link exists, and the stall is older than 10 s when it comes </summary>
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
        ConnectedCentral toStalled = await FindAsync(adapter, stalled);
        ConnectedCentral toHealthy = await FindAsync(adapter, healthy);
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
        Task<byte[]> answer = healthy.RequestAsync(0x0A, 0x0F, 0x00);
        await Task.Delay(50, Token);
        answer.IsCompleted.ShouldBeFalse();

        _time.Run(TimeSpan.FromSeconds(6) + Confirmation);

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

    /// <summary> The host can be disposed without its device, and a reset replaces its queue </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisposedHost_ReportsNoStalledLink(bool isResetBefore)
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, _time, loggerFactory: null);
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

        if (isResetBefore)
            await device.Host.ResetAsync(Token);
        device.Host.Dispose();
        _time.Run(StallTimeout);

        waiting.IsCompleted.ShouldBeFalse();
        reports.ShouldBe(0);
    }

    /// <summary> Two links stalled, and the transport fails while the first one is reported </summary>
    [Fact]
    public async Task ATransportThatFailsDuringAReport_LeavesNoOtherLinkToReport()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, _time, loggerFactory: null);
        await device.InitializeAsync(Token);
        for (ushort i = 1; i <= 3; i++)
            await controller.PushAsync(HciAdapter.ConnectionComplete(i));
        device.TryGetConnection(1, out AclConnection? first).ShouldBeTrue();
        device.TryGetConnection(2, out AclConnection? second).ShouldBeTrue();
        device.TryGetConnection(3, out AclConnection? other).ShouldBeTrue();
        var reports = 0;
        first.Stalled += (_, _) => controller.Fail(new IOException("transport lost"));
        second.Stalled += (_, _) => reports++;
        controller.CompletePacketsAutomatically = false;
        var write = new AttWriteCmd { Handle = 0x0003, Value = new byte[1] };
        await first.SendGattPacketAsync(write, onHandOff: null, Token);
        await second.SendGattPacketAsync(write, onHandOff: null, Token);
        await second.SendGattPacketAsync(write, onHandOff: null, Token);
        Task waiting = other.SendGattPacketAsync(write, onHandOff: null, Token).AsTask();

        _time.Run(StallTimeout);

        await Should.ThrowAsync<HciException>(waiting);
        reports.ShouldBe(0);
    }

    /// <summary> The controller refuses to take the link down at first; the others still need its buffers </summary>
    [Fact]
    public async Task AStalledLinkTheControllerKeepsUp_IsTakenDownWithTheNextTry()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        _time.Run(StallTimeout);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        await Task.Delay(50, Token);
        stalled.Disconnected.IsCompleted.ShouldBeFalse();

        AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);
        _time.Run(StallTimeout);

        await read.WithWatchdog();
        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The app disconnects the link again when the controller refused it before, while the stall takes it down as well </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStalledLinkThatStayedUp_IsDisconnectedOnce_WhenTheAppTriesAgain(bool isAppFirst)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        using var unplug = new Unplug(controller);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        RefuseDisconnects(controller);
        await Should.ThrowAsync<BleException>(stalled.DisconnectAsync(Token).WithWatchdog());
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
        // Its packets still fill the buffers
        Task<byte[]> read = stored.ReadAsync(Token);
        controller.StartRecording();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        _time.Run(StallTimeout - Rest);
        await Task.Delay(50, Token);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        Task? disconnecting = isAppFirst ? stalled.DisconnectAsync(Token) : null;
        if (isAppFirst)
            await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        _time.Run(Rest);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        disconnecting ??= stalled.DisconnectAsync(Token);
        // Long enough for another disconnect to be sent
        await Task.Delay(50, Token);

        controller.Commands.Count(command => command == HciOpCode.HCI_Disconnect).ShouldBe(1);
        AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(0x0001, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        await disconnecting.WithWatchdog();
        await read.WithWatchdog();
        // The app ended it first
        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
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
        loggerFactory.Entries.ShouldNotContain(entry => entry.EventId.Name == "StalledLinkStaysUp");
    }

    /// <summary> The controller refused to end the link, which then recovered </summary>
    [Fact]
    public async Task AStalledLinkThatRecovered_EndsWithTheReasonOfItsLaterEnd()
    {
        await using var controller = new FakeController();
        var refused = new TaskCompletionSource();
        var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "StalledLinkStaysUp")
                refused.TrySetResult();
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        _time.Run(StallTimeout);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        controller.StalledLink = null;
        await controller.CompletePacketsAsync(0x0001, 3);
        await Task.WhenAll(writes).WithWatchdog();
        await read.WithWatchdog();
        await refused.Task.WithWatchdog();

        // The same status as for a stalled link that the host took down
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(0x0001, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );

        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    /// <summary>
    /// The app's logger blocks on the first warning until the link stalled a second time and the controller refused to end
    /// it. Then the link recovers, so nothing may take it down any more
    /// </summary>
    [Fact]
    public async Task ARecoveredLink_StaysUp_WhenAnEarlierWarningReturnsLate()
    {
        await using var controller = new FakeController();
        using var release = new ManualResetEventSlim();
        (RecordingLoggerFactory loggerFactory, Task blocked, Task refused) = BlockTheFirstWarning(release);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        RefuseDisconnects(controller);
        _time.Run(StallTimeout);
        await blocked.WithWatchdog();
        // Long enough for the first refusal to arrive, as a second report does nothing before
        await Task.Delay(100, Token);
        _time.Run(StallTimeout);
        await refused.WithWatchdog();
        controller.StalledLink = null;
        await controller.CompletePacketsAsync(0x0001, 3);
        await Task.WhenAll([.. writes, read]).WithWatchdog();
        AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);
        int disconnects = controller.Commands.Count(command => command == HciOpCode.HCI_Disconnect);

        release.Set();
        // Long enough for a disconnect to be sent
        await Task.Delay(50, Token);

        controller.Commands.Count(command => command == HciOpCode.HCI_Disconnect).ShouldBe(disconnects);
        await streamed.ReadAsync(Token).WithWatchdog();
        stalled.Disconnected.IsCompleted.ShouldBeFalse();
    }

    /// <summary> The same, but the link still accepts no data. A refused try leaves the reason of the next one alone </summary>
    [Fact]
    public async Task AStalledLink_EndsAsStalled_WhenAnEarlierWarningReturnsLate()
    {
        await using var controller = new FakeController();
        using var release = new ManualResetEventSlim();
        (RecordingLoggerFactory loggerFactory, Task blocked, Task refused) = BlockTheFirstWarning(release);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        RefuseDisconnects(controller);
        _time.Run(StallTimeout);
        await blocked.WithWatchdog();
        // Long enough for the first refusal to arrive, as a second report does nothing before
        await Task.Delay(100, Token);
        _time.Run(StallTimeout);
        await refused.WithWatchdog();
        AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);

        release.Set();
        await Task.Delay(50, Token);
        _time.Run(StallTimeout);

        (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
        await read.WithWatchdog();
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

    /// <summary> The controller answers the disconnect only after the command timed out, and then ends the link </summary>
    [Theory]
    [InlineData(0x16)]
    [InlineData(0x22)]
    public async Task AStalledLinkWhoseDisconnectIsAnsweredLate_EndsAsStalled(int nativeCode)
    {
        await using var controller = new FakeController();
        var staysUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "StalledLinkStaysUp")
                staysUp.TrySetResult();
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(
            adapter,
            controller,
            1,
            supervisionTimeout: 0x0C80
        );
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.Hold(HciOpCode.HCI_Disconnect);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        _time.Run(TimeSpan.FromSeconds(32) + Confirmation);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        await Watchdog.UntilAsync(() => staysUp.Task.IsCompleted, () => _time.Advance(TimeSpan.FromMilliseconds(100)));

        AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(0x0001, (HciCommandStatus)nativeCode));

        DisconnectInfo info = await stalled.Disconnected.WithWatchdog();
        info.ShouldBe(new DisconnectInfo(DisconnectReason.Stalled, nativeCode));
        await read.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The controller accepts the disconnect late and refuses the next try, as the first one still runs </summary>
    [Theory]
    [InlineData(0x16)]
    [InlineData(0x22)]
    public async Task AStalledLink_EndsAsStalled_WhenTheControllerRefusesASecondDisconnect(int nativeCode)
    {
        await using var controller = new FakeController();
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tries = 0;
        var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "StalledLinkStaysUp" && Interlocked.Increment(ref tries) == 2)
                refused.TrySetResult();
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(
            adapter,
            controller,
            1,
            supervisionTimeout: 0x03E8
        );
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.Hold(HciOpCode.HCI_Disconnect);
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        _time.Run(StallTimeout);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        await Watchdog.UntilAsync(
            () => Volatile.Read(ref tries) == 1,
            () => _time.Advance(TimeSpan.FromMilliseconds(100))
        );
        RefuseDisconnects(controller);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        await Watchdog.UntilAsync(() => refused.Task.IsCompleted, () => _time.Advance(TimeSpan.FromMilliseconds(20)));

        AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(0x0001, (HciCommandStatus)nativeCode));

        DisconnectInfo info = await stalled.Disconnected.WithWatchdog();
        info.ShouldBe(new DisconnectInfo(DisconnectReason.Stalled, nativeCode));
        await read.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
    }

    /// <summary> The disconnect of the stall got no answer, and the link recovered. An LL Response Timeout long after is not its end </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecoveredLinkWhosePeerFallsSilentLater_EndsAsLost(bool isSent)
    {
        const HciCommandStatus llResponseTimeout = (HciCommandStatus)0x22;
        await using var controller = new FakeController();
        var staysUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "StalledLinkStaysUp")
                staysUp.TrySetResult();
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: loggerFactory);
        (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(adapter, controller, 1);
        (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
        controller.Hold(HciOpCode.HCI_Disconnect);
        // Without room for a command the disconnect is given up unsent
        if (!isSent)
            await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        controller.StalledLink = 0x0001;
        Task[] writes = Stream(streamed, 1);
        Task<byte[]> read = stored.ReadAsync(Token);
        _time.Run(StallTimeout);
        if (isSent)
            await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        controller.StalledLink = null;
        await controller.CompletePacketsAsync(0x0001, 3);
        await Task.WhenAll([.. writes, read]).WithWatchdog();
        await Watchdog.UntilAsync(() => staysUp.Task.IsCompleted, () => _time.Advance(TimeSpan.FromMilliseconds(100)));

        // Longer than the disconnect may take
        _time.Run(TimeSpan.FromSeconds(10));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(0x0001, llResponseTimeout));

        DisconnectInfo info = await stalled.Disconnected.WithWatchdog();
        // The adapter can close now, also when the test fails
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(0x0002, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        info.Reason.ShouldBe(DisconnectReason.LinkLost);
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

    /// <summary> The controller refuses at first, so both log messages of a stalled link fail </summary>
    [Fact]
    public async Task AStalledLink_IsTakenDown_WhenTheAppsLoggerThrows()
    {
        var loggingFailure = new InvalidOperationException("Logging failed");
        var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "StalledLink" or "StalledLinkStaysUp")
                throw loggingFailure;
        });

        IReadOnlyList<Exception> unobserved = await UnobservedExceptions.FindAsync(StallAsync, e =>
            ReferenceEquals(e, loggingFailure)
        );

        unobserved.ShouldBeEmpty();
        loggerFactory.Entries.ShouldContain(entry => entry.EventId.Name == "StalledLinkStaysUp");

        async Task StallAsync()
        {
            await using var controller = new FakeController();
            await using BleAdapter adapter = await HciAdapter.OpenAsync(
                controller,
                _time,
                loggerFactory: loggerFactory
            );
            (ConnectedPeripheral stalled, RemoteGattCharacteristic streamed) = await ConnectAsync(
                adapter,
                controller,
                1
            );
            (_, RemoteGattCharacteristic stored) = await ConnectAsync(adapter, controller, 2);
            controller.StalledLink = 0x0001;
            Task[] writes = Stream(streamed, 1);
            Task<byte[]> read = stored.ReadAsync(Token);
            controller.Answer(HciOpCode.HCI_Disconnect, _ =>
                [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
            );
            _time.Run(StallTimeout);
            await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
            // Long enough for the refusal to arrive
            await Task.Delay(50, Token);

            AnswerDisconnects(controller, HciCommandStatus.ConnectionTerminatedByLocalHost);
            _time.Run(StallTimeout);

            (await stalled.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.Stalled);
            await read.WithWatchdog();
            await Should.ThrowAsync<BleDisconnectedException>(Task.WhenAll(writes));
        }
    }

    /// <summary> The controller reports new parameters of the link, or why they were not agreed </summary>
    private static Task UpdateAsync(
        FakeController controller,
        ushort handle,
        ushort interval,
        ushort latency,
        ushort supervisionTimeout,
        HciCommandStatus status = HciCommandStatus.Success
    ) =>
        controller.PushAsync(
            HciMessage.LeEventToHost(
                new HciLeConnectionUpdateCompleteEvent
                {
                    SubEventCode = HciLeConnectionUpdateCompleteEvent.SubEventType,
                    Status = status,
                    ConnectionHandle = handle,
                    ConnectionInterval = interval,
                    PeripheralLatency = latency,
                    SupervisionTimeout = supervisionTimeout,
                }
            )
        );

    /// <summary> Blocks the first warning about a stalled link until the event is set, and tells when that warning came and when the link was logged to stay up </summary>
    private static (RecordingLoggerFactory LoggerFactory, Task Blocked, Task Refused) BlockTheFirstWarning(
        ManualResetEventSlim release
    )
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "StalledLink" && blocked.TrySetResult())
                release.Wait(TimeSpan.FromSeconds(10), Token);
            if (entry.EventId.Name is "StalledLinkStaysUp")
                refused.TrySetResult();
        });
        return (loggerFactory, blocked.Task, refused.Task);
    }

    private static void RefuseDisconnects(FakeController controller) =>
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );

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

    private static async Task<ConnectedCentral> FindAsync(BleAdapter adapter, FakeCentral central)
    {
        while (true)
        {
            if (adapter.Peripheral.ConnectedCentrals.FirstOrDefault(c => c.Address == central.Address) is { } connected)
                return connected;
            await Task.Delay(5, Token);
        }
    }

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
