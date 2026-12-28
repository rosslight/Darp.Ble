using Darp.Ble.Hci.Transport;
using Darp.BinaryObjects;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The cases of the review of revision 1, with the behaviour of revision 2 </summary>
public sealed class ReviewTests
{
    private const HciOpCode Address = HciOpCode.HCI_LE_Set_Random_Address;
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
    private static readonly TimeSpan Timeout = HciSettings.Default.CommandTimeout;
    private static readonly TimeSpan Step = Timeout / 10;
    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<HciDevice> DeviceAsync(FakeController controller, ILoggerFactory? logger = null)
    {
        var device = new HciDevice(controller, 0, HciSettings.Default, _time, logger);
        await device.InitializeAsync(Token);
        controller.StartRecording();
        return device;
    }

    private static async Task<CommandOutcome> SetAddressAsync(
        HciDevice device,
        Action<CommandOutcome>? onAnswered = null,
        CancellationToken cancellationToken = default
    ) =>
        (
            await device.Host.RunCommandAsync<HciLeSetRandomAddressCommand, HciLeSetRandomAddressResult>(
                new HciLeSetRandomAddressCommand(1),
                onAnswered,
                cancellationToken
            )
        ).Outcome;

    private const HciOpCode Disconnect = HciOpCode.HCI_Disconnect;

    [Fact]
    public async Task APauseRightBeforeTheDeadline_StillReadsTheAnswer()
    {
        await using var controller = new FakeController();
        var wire = new BufferedWire(controller);
        await using var device = new HciDevice(wire, 0, HciSettings.Default, _time, null);
        await device.InitializeAsync(Token);
        controller.StartRecording();
        wire.BeforeReceive = () =>
        {
            // Complete has reached the stream. The process pauses before the reader runs.
            _time.Advance(TimeSpan.FromMinutes(10));
        };
        controller.Answer(Address, _ =>
        {
            _time.Run(Timeout - Step);
            return [HciMessage.CommandCompleteEventToHost("01052000")];
        });
        (await SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
        device.Host.Session.Failure.ShouldBeNull();
    }

    [Fact]
    public async Task ShortPacketsCoincidingWithTicksDoNotHideSilence()
    {
        await using var controller = new FakeController();
        bool busy = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (busy && entry.EventId.Name == "PacketTransmission")
                _time.Advance(TimeSpan.FromMilliseconds(1));
        });
        await using HciDevice device = await DeviceAsync(controller, logger);
        controller.Hold(Address);
        Task<CommandOutcome> sent = SetAddressAsync(device);
        Task<CommandOutcome> next = SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);
                busy = true;
        for (int i = 0; i < 10; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(499));
            await controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        }
        // A packet was in hand at the deadline, which allows half a second more, once
        for (int i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await controller.PushAsync(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0));
        }
        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        (await next.WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    [Fact]
    public async Task OldDisconnectStillInTransportReachesNewLink()
    {
        await using var controller = new FakeController();
        var wire = new BufferedWire(controller);
        await using var device = new HciDevice(wire, 0, HciSettings.Default, _time, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(15, role: HciLeConnectionRole.Peripheral));
        device.TryGetConnection(15, out AclConnection? old).ShouldBeTrue();
        Task<DisconnectOutcome> ending = old.DisconnectAsync();
        IHciPacket packet = await wire.Queued.Task.WithWatchdog();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(15, HciCommandStatus.RemoteUserTerminatedConnection));
        (await ending.WithWatchdog()).Result.ShouldBe(DisconnectResult.Down);
        _time.Advance(TimeSpan.FromMilliseconds(20));
        await controller.PushAsync(HciAdapter.ConnectionComplete(15, role: HciLeConnectionRole.Peripheral, peer: HciAdapter.Address));
        device.TryGetConnection(15, out AclConnection? current).ShouldBeTrue();
        current.Ended.IsCompleted.ShouldBeFalse();
        ((ITransportLayer)controller).Enqueue(packet);
        (await current.Ended.WithWatchdog()).Reason.ShouldBe(HciCommandStatus.ConnectionTerminatedByLocalHost);
        device.Host.Session.Failure.ShouldBeNull();
    }

    private sealed class BufferedWire(ITransportLayer controller) : ITransportLayer
    {
        private readonly ITransportLayer _controller = controller;
        public TaskCompletionSource<IHciPacket> Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? BeforeReceive { get; set; }
        public void Enqueue(IHciPacket packet)
        {
            if (packet is HciCommandPacket<HciDisconnectCommand>)
            {
                HciCommandPacket.TryReadLittleEndian(packet.ToArrayLittleEndian(), out var copy).ShouldBeTrue();
                Queued.SetResult(copy);
                return;
            }
            _controller.Enqueue(packet);
        }
        public ValueTask InitializeAsync(Action<HciPacket> onReceived, Action<Exception> onError, CancellationToken token) =>
            _controller.InitializeAsync(packet =>
            {
                BeforeReceive?.Invoke();
                onReceived(packet);
            }, onError, token);
        public ValueTask DisposeAsync() => _controller.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreportedOrFailedEnd(bool failed)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        await new FakeCentral(controller, 1).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.Answer(Disconnect, _ => failed
            ? [FakeController.CommandStatus(Disconnect), HciMessages.HciDisconnectionCompleteEvent(1, status: HciCommandStatus.CommandDisallowed)]
            : [FakeController.CommandStatus(Disconnect)]);
        Task first = central.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(first, _time);
        await Should.ThrowAsync<BleException>(first.WithWatchdog());
        central.Disconnected.IsCompleted.ShouldBeFalse();
        adapter.Peripheral.ConnectedCentrals.ShouldBe([central]);
        controller.Answer(Disconnect, _ => [FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier)]);
        await central.DisconnectAsync(Token).WithWatchdog();
        await central.Disconnected.WithWatchdog();
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
    }

    [Fact]
    public async Task DuplicateConnectionAndDoubleEnd()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        var peer = new FakeCentral(controller, 1);
        await peer.ConnectAsync();
        ConnectedCentral first = adapter.Peripheral.ConnectedCentrals.Single();
        await peer.ConnectAsync();
        await first.Disconnected.WithWatchdog();
        ConnectedCentral second = adapter.Peripheral.ConnectedCentrals.Single();
        second.ShouldNotBeSameAs(first);
        await peer.DisconnectAsync();
        await peer.DisconnectAsync();
        await second.Disconnected.WithWatchdog();
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
    }

    [Fact]
    public async Task UnreadableReturnEndsSession()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        controller.AnswerCommandComplete(Address, "010520");
        (await SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        (await SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    [Fact]
    public async Task SharedDisconnectRefusedThenRetriedWhilePeerLeaves()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        var peer = new FakeCentral(controller, 1);
        await peer.ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.Hold(Disconnect);
        Task a = central.DisconnectAsync(Token);
        Task b = central.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect).WithWatchdog();
        await controller.PushAsync(FakeController.CommandStatus(Disconnect, HciCommandStatus.CommandDisallowed));
        await Should.ThrowAsync<BleException>(a.WithWatchdog());
        await Should.ThrowAsync<BleException>(b.WithWatchdog());
        await central.Released.WithWatchdog();
        central.Disconnected.IsCompleted.ShouldBeFalse();
        Task retry = central.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect, 2).WithWatchdog();
        await peer.DisconnectAsync();
        await controller.PushAsync(FakeController.CommandStatus(Disconnect, HciCommandStatus.UnknownConnectionIdentifier));
        await retry.WithWatchdog();
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        controller.Commands.ShouldBe([Disconnect, Disconnect]);
    }

    [Fact]
    public async Task ABrokenLoggerAtTheDeadline_StopsNothing()
    {
        await using var controller = new FakeController();
        bool fail = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (fail && entry.EventId.Name is "AdvertisingFailed" or "TransportFailureNotHandled")
                throw new InvalidOperationException(entry.EventId.Name);
        });
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: logger);
        await adapter.Broadcaster.StartAdvertisingAsync(AdvertisingData.Empty, TimeSpan.FromMilliseconds(100), cancellationToken: Token);
        controller.Hold(Address);
        Task sent = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(Address).WithWatchdog();
        fail = true;
        _time.Run(Timeout);
        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        fail = false;
        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    [Fact]
    public async Task ASilentCancellation_KeepsItsCause()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        controller.Hold(HciOpCode.HCI_LE_Create_Connection_Cancel);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: cancel.Token);
        await controller.WaitForCommandAsync(Connect).WithWatchdog();
        await cancel.CancelAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Create_Connection_Cancel).WithWatchdog();
        _time.Run(Timeout);
        var failure = await Record.ExceptionAsync(() => connecting.WithWatchdog());
        var cancelled = failure.ShouldBeAssignableTo<OperationCanceledException>().ShouldNotBeNull();
        cancelled.CancellationToken.ShouldBe(cancel.Token);
        cancelled.InnerException.ShouldBeOfType<BleException>();
    }

    [Fact]
    public async Task ClosingDuringConnectDrainsWaitingCommandsAndBothRoles()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        ConnectedPeripheral link = await HciAdapter.ConnectAsync(adapter, controller);
        var peer = new FakeCentral(controller, 15);
        await peer.ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.StartRecording();
        controller.Hold(Connect);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Address, cancellationToken: Token);
        await controller.WaitForCommandAsync(Connect).WithWatchdog();
        Task advertising = adapter.Broadcaster.StartAdvertisingAsync(AdvertisingData.Empty, TimeSpan.FromMilliseconds(100), cancellationToken: Token);
        Task local = central.DisconnectAsync(Token);
        Task closing = adapter.DisposeAsync().AsTask();
        await peer.DisconnectAsync();
        await controller.PushAsync(FakeController.CommandStatus(Connect));
        await Task.WhenAll(local, closing, link.Disconnected, central.Disconnected).WithWatchdog();
        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
        await advertising.WaitAsync(TimeSpan.FromSeconds(3), Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        advertising.IsCompleted.ShouldBeTrue();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task TimeoutEndsScanAdvertisingAndBothLinks()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        ConnectedPeripheral link = await HciAdapter.ConnectAsync(adapter, controller);
        await new FakeCentral(controller, 15).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        await adapter.Broadcaster.StartAdvertisingAsync(AdvertisingData.Empty, TimeSpan.FromMilliseconds(100), cancellationToken: Token);
        await using var scan = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token);
        Task reading = scan.MoveNextAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable).WithWatchdog();
        controller.Hold(Address);
        Task sent = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(Address).WithWatchdog();
        Task queued = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        _time.Run(Timeout);
        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        await Should.ThrowAsync<BleException>(queued.WithWatchdog());
        await Should.ThrowAsync<BleException>(reading.WithWatchdog());
        (await link.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.TransportLost);
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task ALargeTimeout_IsNoProblemForTheTimer()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0,
            new HciSettings { CommandTimeout = TimeSpan.FromDays(30) }, TimeProvider.System, null);
        await device.InitializeAsync(Token).WithWatchdog();
    }

    [Fact]
    public async Task NoDataGoesOutDuringTheEndOfTheSession()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        controller.Hold(Address);
        controller.CompletePacketsAutomatically = false;
        Task? write = null;
        device.Host.TransportFailed += (_, _) =>
        {
            // A concurrent sender reaches the host after failure, before this link is told.
            var packet = new AttWriteCmd { Handle = 3, Value = new byte[1] };
            write = link.SendGattPacketAsync(packet, onHandOff: null, Token).AsTask();
        };
        var sent = SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address).WithWatchdog();
        _time.Run(Timeout);
        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        await Should.ThrowAsync<HciException>(write.ShouldNotBeNull().WithWatchdog());
        controller.AclPackets.ShouldBeEmpty();
        link.Ended.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task AWatcherEndsWithTheSession_AndTheTransportStaysForDisposal()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        await using var watcher = adapter.Peripheral.WatchCentralsAsync(Token).GetAsyncEnumerator(Token);
        Task<bool> next = watcher.MoveNextAsync().AsTask();
        controller.Hold(Address);
        Task sent = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(Address).WithWatchdog();
        _time.Run(Timeout);
        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        await controller.PushAsync(HciAdapter.ConnectionComplete(15, role: HciLeConnectionRole.Peripheral));
        (await next.WithWatchdog()).ShouldBeFalse();
        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull();
        controller.IsClosed.ShouldBeFalse();
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        controller.IsClosed.ShouldBeTrue();
    }
}
