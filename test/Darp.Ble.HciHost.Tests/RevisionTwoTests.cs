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
public sealed class RevisionTwoTests
{
    private const HciOpCode Address = HciOpCode.HCI_LE_Set_Random_Address;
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

    [Fact]
    public async Task TimerJitter_DoesNotAccumulate()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        controller.Hold(Address);
        Task<CommandOutcome> sent = SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);
        for (int i = 0; i < 9; ++i)
            _time.Advance(TimeSpan.FromMilliseconds(510));
        _time.Advance(TimeSpan.FromMilliseconds(410));
        // Exactly the timeout has passed
        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task AnAnswerReadyBeforeTheDeadline_Counts_AfterAPauseOf900Milliseconds()
    {
        await using var controller = new FakeController();
        var wire = new BufferedWire(controller);
        await using var device = new HciDevice(wire, 0, HciSettings.Default, _time, null);
        await device.InitializeAsync(Token);
        controller.StartRecording();
        wire.BeforeReceive = () => _time.Advance(TimeSpan.FromMilliseconds(900));
        controller.Answer(Address, _ =>
        {
            _time.Run(Timeout - Step);
            return [HciMessage.CommandCompleteEventToHost("01052000")];
        });
        (await SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
    }

    [Fact]
    public async Task ATimeoutOfOneMillisecond_IsNotLost()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await DeviceAsync(controller);
        controller.Hold(Address);
        CommandChannel? pending = null;
        var session = new HciSession(error => pending!.End(error));
        using var channel = new CommandChannel(controller, TimeProvider.System, TimeSpan.FromMilliseconds(1), session);
        pending = channel;
        Task<CommandOutcome> sent = channel.SendAsync(
            new HciCommandPacket<HciLeSetRandomAddressCommand>(new HciLeSetRandomAddressCommand(1)),
            null, null, null, _ => { }, Token);
        await controller.WaitForCommandAsync(Address);
        (await sent.WithWatchdog()).Cause.ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task ALossRightBeforeTheDisposal_IsTold()
    {
        int lost = 0;
        for (int i = 0; i < 30; i++)
        {
            await using var controller = new FakeController();
            BleAdapter adapter = await HciAdapter.OpenAsync(controller);
            controller.Fail(new IOException("gone"));
            await adapter.DisposeAsync().AsTask().WithWatchdog();
            if (await adapter.Closed.WithWatchdog() is null)
                lost++;
        }
        TestContext.Current.TestOutputHelper!.WriteLine($"Lost {lost} of 30 reasons");
        lost.ShouldBe(0);
    }

    /// <summary> The assumption: a process that is stopped for longer than the timeout can lose an adapter that is fine </summary>
    [Fact]
    public async Task AnAnswerBehindABacklogAfterALongPause_IsLost()
    {
        await using var controller = new FakeController();
        var wire = new BufferedWire(controller);
        bool busy = false;
        int seen = 0;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (busy && entry.EventId.Name == "PacketTransmission")
            {
                ++seen;
                _time.Advance(TimeSpan.FromMilliseconds(50));
            }
        });
        await using var device = new HciDevice(wire, 0, HciSettings.Default, _time, logger);
        await device.InitializeAsync(Token);
        controller.StartRecording();
        wire.BeforeReceive = () =>
        {
            wire.BeforeReceive = null;
            _time.Advance(TimeSpan.FromMinutes(10));
            busy = true;
        };
        controller.Answer(Address, _ =>
        {
            _time.Run(Timeout - Step);
            return [.. Enumerable.Repeat(HciMessages.HciNumberOfCompletedPacketsEvent(9, 0), 21),
                HciMessage.CommandCompleteEventToHost("01052000")];
        });
        (await SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        // The allowance is over after 500 ms, i.e. ten packets; the session ended there
        seen.ShouldBe(10);
    }

    [Fact]
    public async Task AWatcherStillYieldsWhatWasQueued_AfterClosed()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using var loop = adapter.Peripheral.WatchCentralsAsync(Token).GetAsyncEnumerator(Token);
        Task<bool> first = loop.MoveNextAsync().AsTask();
        await new FakeCentral(controller, 1).ConnectAsync();
        (await first.WithWatchdog()).ShouldBeTrue();
        await new FakeCentral(controller, 2).ConnectAsync();
        controller.Fail(new IOException("gone"));
        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull();
        (await loop.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        loop.Current.Disconnected.IsCompleted.ShouldBeTrue();
        (await loop.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeFalse();
    }
}
