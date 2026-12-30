using System.Buffers;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Transport;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Hci.Tests;

/// <summary> Sharing the controller's ACL buffers between links. A link stalls when its packets are never completed </summary>
public sealed class AclPacketQueueTests : IAsyncDisposable
{
    private const ushort MaxPacketSize = 4;
    private const ushort Stalled = 0x0001;
    private const ushort Healthy = 0x0002;

    /// <summary> 20 ticks, one second apart </summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);

    /// <summary> Progress between two ticks leaves the first one short </summary>
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AlmostStalled = StallTimeout - Rest;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly RecordingTransport _transport = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<ushort> _reported = [];

    // The last link with each handle
    private readonly Dictionary<ushort, AclPacketQueue.Link> _links = [];
    private AclPacketQueue? _queue;

    public ValueTask DisposeAsync()
    {
        _queue?.Close(new ObjectDisposedException("host"));
        return _transport.DisposeAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AStalledLink_IsReported_OnceItHeldItsPackets20s_WhileAnotherLinkWaits(int buffers)
    {
        AclPacketQueue queue = CreateQueue(buffers, Stalled, Healthy);
        Fill(queue, Stalled, buffers);
        Post(queue, Healthy, [0x01]);

        _time.Run(AlmostStalled);
        _reported.ShouldBeEmpty();
        _time.Run(Rest);

        _reported.ShouldBe([Stalled]);
    }

    /// <summary> While buffers are free, the link gets more of them, but it still completes nothing </summary>
    [Fact]
    public void MorePacketsOfAStalledLink_AreNoProgress()
    {
        AclPacketQueue queue = CreateQueue(buffers: 3, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        _time.Run(TimeSpan.FromSeconds(9));
        Fill(queue, Stalled, 2);
        Post(queue, Healthy, [0x02]);
        _reported.ShouldBeEmpty();

        _time.Run(TimeSpan.FromSeconds(11));

        _reported.ShouldBe([Stalled]);
    }

    [Fact]
    public void AnEventThatCompletesNoPacket_IsNoProgress()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        _time.Run(AlmostStalled);

        CompletePackets(queue, count: 0, Stalled);
        _time.Run(Rest);

        _reported.ShouldBe([Stalled]);
    }

    /// <summary> Such an event arrives after nearly every packet while a link streams </summary>
    [Fact]
    public void ACompletedPacketsEvent_AllocatesNothing()
    {
        // Every packet is in the controller, so the events free buffers but send nothing, which would allocate the packet
        AclPacketQueue queue = CreateQueue(buffers: 4000, Stalled, Healthy);
        Fill(queue, Stalled, 2000);
        Fill(queue, Healthy, 2000);
        HciNumberOfCompletedPacketsEvent completed = CompletedPackets(count: 1, Stalled, Healthy);
        Handle(1000);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Handle(1000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Less than one object for each event; the runtime itself may allocate a few
        allocated.ShouldBeLessThan(10_000);
        // The events did free all the buffers
        Fill(queue, Healthy, 5000);
        _transport.Packets.Count.ShouldBe(8000);

        void Handle(int times)
        {
#pragma warning disable CS0618 // The test takes the place of the host
            for (var i = 0; i < times; i++)
                queue.OnHciNumberOfPacketsEvent(completed);
#pragma warning restore CS0618
        }
    }

    /// <summary>
    /// The process stands still, e.g. in a debugger or in standby, while the controller completes packets. Their event is
    /// handled only after the queue looked at the links
    /// </summary>
    [Theory]
    // At the start, and right before the last tick
    [InlineData(0, 21_000, 0)]
    [InlineData(18_500, 600_000, 0)]
    // Two pauses in a row
    [InlineData(17_500, 15_000, 15_000)]
    public void APause_IsNoStall(int silentMs, int pauseMs, int secondPauseMs)
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        _time.Run(TimeSpan.FromMilliseconds(silentMs));

        // One jump: the timer fires once, late
        _time.Advance(TimeSpan.FromMilliseconds(pauseMs));
        _time.Advance(TimeSpan.FromMilliseconds(secondPauseMs));
        _time.Run(TimeSpan.FromMilliseconds(400));
        _reported.ShouldBeEmpty();
        Complete(queue, Stalled);

        _transport.Packets[^1].ShouldBe((Healthy, "First:02"));
    }

    /// <summary> Nobody waited during the pause, so a sender is the first to need the buffers </summary>
    [Fact]
    public void ASenderAfterAPause_ReportsNoStall()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        _time.Run(TimeSpan.FromSeconds(5));
        _time.Advance(TimeSpan.FromSeconds(15));

        Post(queue, Healthy, [0x02]);
        _time.Run(TimeSpan.FromMilliseconds(900));
        _reported.ShouldBeEmpty();
        Complete(queue, Stalled);

        _reported.ShouldBeEmpty();
        _transport.Packets[^1].ShouldBe((Healthy, "First:02"));
    }

    /// <summary> A link that really stalled still has the rest of its limit after the pause, and is reported then </summary>
    [Fact]
    public void AStallWithAPause_IsReported_OnceTheHostRanForTheLimit()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        _time.Run(TimeSpan.FromSeconds(4));
        _time.Advance(TimeSpan.FromSeconds(15));

        // The pause itself counts as one second
        _time.Run(TimeSpan.FromSeconds(15) - Rest);
        _reported.ShouldBeEmpty();
        _time.Run(Rest);

        _reported.ShouldBe([Stalled]);
    }

    [Fact]
    public void AStallAfterAnIdleTime_IsReported()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Complete(queue, Stalled);
        _time.Run(TimeSpan.FromMinutes(1));

        Post(queue, Stalled, [0x02]);
        Post(queue, Healthy, [0x03]);
        _time.Run(AlmostStalled);
        _reported.ShouldBeEmpty();
        _time.Run(Rest);

        _reported.ShouldBe([Stalled]);
    }

    [Fact]
    public void AStallAfterATimeWithoutLinks_IsReported()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled);
        Flush(queue, Stalled, new IOException("The link is down"));
        _time.Run(TimeSpan.FromMinutes(1));

        AddLink(queue, Stalled, () => _reported.Add(Stalled));
        AddLink(queue, Healthy, () => _reported.Add(Healthy));
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        _time.Run(StallTimeout);

        _reported.ShouldBe([Stalled]);
    }

    /// <summary> The stall counts from the last progress, not from when the other link comes up or starts to wait </summary>
    [Fact]
    public void ALinkThatStalledEarlier_IsReportedWithTheNextTick_OnceAnotherLinkWaits()
    {
        AclPacketQueue queue = CreateQueue(buffers: 3, Stalled);
        Fill(queue, Stalled, 3);
        _time.Run(TimeSpan.FromMinutes(5));
        // Nobody else needs the buffers yet, also not the frames of the link itself
        Post(queue, Stalled, [0x01]);
        _time.Run(StallTimeout);
        _reported.ShouldBeEmpty();

        AddLink(queue, Healthy, () => _reported.Add(Healthy));
        Post(queue, Healthy, [0x02]);
        _time.Run(TimeSpan.FromSeconds(1));

        _reported.ShouldBe([Stalled]);
    }

    /// <summary> Only the rest of its frame waits, and no frame behind it </summary>
    [Fact]
    public void ALinkInTheMiddleOfItsFrame_WaitsForTheBufferOfAStalledOne()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, new byte[MaxPacketSize * 5]);
        _time.Run(TimeSpan.FromSeconds(8));
        Complete(queue, Healthy);

        _time.Run(StallTimeout - TimeSpan.FromSeconds(8));

        _reported.ShouldBe([Stalled]);
    }

    /// <summary> Otherwise a handler that waits for such a thread would block every link for good </summary>
    [Fact]
    public void WhileAStalledLinkIsReported_OtherThreadsCanUseTheQueue()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1);
        var finished = false;
        AddLink(queue, Stalled, () =>
        {
            var sender = new Thread(() => Post(queue, Healthy, [0x03])) { IsBackground = true };
            sender.Start();
            finished = sender.Join(TimeSpan.FromSeconds(5));
        });
        AddLink(queue, Healthy, () => { });
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);

        _time.Run(StallTimeout);

        finished.ShouldBeTrue();
    }

    /// <summary> Other stalled links are still found meanwhile </summary>
    [Fact]
    public async Task AHandlerThatDoesNotReturn_DoesNotStopTheTicks()
    {
        // The ticks need a thread of their own, as the clock of the other tests waits for the handler
        var time = new BackgroundTimeProvider();
        var queue = new AclPacketQueue(_transport, MaxPacketSize, 2, time, onTransportFailed: _ => { });
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        AddLink(queue, 1, () =>
        {
            blocked.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10), Token);
        });
        AddLink(queue, 2, () => second.TrySetResult());
        AddLink(queue, 3, () => { });
        Post(queue, 1, [0x11]);
        // Its limit ends later than that of the first link, so a later tick has to report it
        await RunUntil(Task.Delay(TimeSpan.FromSeconds(4), time, Token));
        Post(queue, 2, [0x21]);
        Post(queue, 3, [0x31]);

        await RunUntil(blocked.Task);
        second.Task.IsCompleted.ShouldBeFalse();
        await RunUntil(second.Task);
        release.Set();

        async Task RunUntil(Task reached)
        {
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(Token);
            watchdog.CancelAfter(TimeSpan.FromSeconds(10));
            while (!reached.IsCompleted)
            {
                time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(1, watchdog.Token);
            }
        }
    }

    [Fact]
    public void TwoStalledLinks_AreBothReported_WhenAThirdWaits()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, 1, 2, 3);
        Post(queue, 1, [0x11]);
        _time.Run(TimeSpan.FromSeconds(4));
        Post(queue, 2, [0x21]);
        Post(queue, 3, [0x31]);

        _time.Run(TimeSpan.FromSeconds(16));
        _reported.ShouldBe(new ushort[] { 1 });
        _time.Run(TimeSpan.FromSeconds(4));

        _reported.ShouldBe(new ushort[] { 1, 2 });
    }

    /// <summary> The rest of the other link's frame goes next, so it does not wait for the stalled one </summary>
    [Fact]
    public void AStalledLink_IsNotReported_WhileABufferIsFree()
    {
        AclPacketQueue queue = CreateQueue(buffers: 3, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        _time.Run(AlmostStalled);
        _transport.OnEnqueue = () => _time.Run(Rest);

        Post(queue, Healthy, new byte[MaxPacketSize * 2]);

        _reported.ShouldBeEmpty();
    }

    [Fact]
    public void ASlowLink_IsNotReported_WhileItCompletesPackets()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, 1, 2);
        Fill(queue, 1, 10);
        Fill(queue, 2, 10);

        // Their last packets wait for minutes, but both links move
        for (var i = 0; i < 6; i++)
        {
            _time.Run(AlmostStalled);
            CompleteAll(queue, 1, 2);
        }

        _reported.ShouldBeEmpty();
    }

    [Fact]
    public void ALinkThatResumesInTime_IsNotReported()
    {
        AclPacketQueue queue = CreateQueue(buffers: 3, Stalled, Healthy);
        Fill(queue, Stalled, 10);
        Post(queue, Healthy, [0x01]);
        _time.Run(AlmostStalled);

        Complete(queue, Stalled);
        Post(queue, Healthy, [0x02]);
        _time.Run(AlmostStalled);

        _reported.ShouldBeEmpty();
    }

    [Fact]
    public void AFrameThatNoLongerWaits_LeavesTheStalledLinkAlone()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        using var cancel = new CancellationTokenSource();
        Task waiting = Send(queue, Healthy, [0x02], cancel.Token);
        _time.Run(AlmostStalled);

        cancel.Cancel();
        _time.Run(TimeSpan.FromMinutes(5));

        waiting.IsCanceled.ShouldBeTrue();
        _reported.ShouldBeEmpty();
    }

    /// <summary> The controller gives the handle of a link that ended to the next one </summary>
    [Fact]
    public void ANewLinkWithTheHandleOfAStalledOne_IsNotReported()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2);
        // While the first link is reported, the second one ends and its handle is used again
        AddLink(queue, 1, () =>
        {
            Flush(queue, 2, new IOException("The link is down"));
            AddLink(queue, 2, () => _reported.Add(2));
        });
        AddLink(queue, 2, () => { });
        AddLink(queue, 3, () => { });
        Post(queue, 1, [0x11]);
        Post(queue, 2, [0x21]);
        Post(queue, 3, [0x31]);

        _time.Run(StallTimeout);

        _reported.ShouldBeEmpty();
        _transport.Packets[^1].ShouldBe(((ushort)3, "First:31"));
    }

    /// <summary> The other link comes and goes more often than the timer ticks </summary>
    [Fact]
    public void AStalledLink_IsReportedInTime_WhileAnotherLinkComesAndGoes()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        TimeSpan visit = TimeSpan.FromMilliseconds(500);

        for (TimeSpan passed = TimeSpan.Zero; passed < StallTimeout; passed += visit)
        {
            _reported.ShouldBeEmpty();
            AddLink(queue, 3, () => { });
            _time.Run(visit);
            Flush(queue, 3, new IOException("The link is down"));
        }

        _reported.ShouldBe([Stalled]);
    }

    [Fact]
    public void TheTimer_OnlyRunsWhileThereIsALink()
    {
        var time = new CountingTimeProvider();
        var queue = new AclPacketQueue(_transport, MaxPacketSize, 1, time, onTransportFailed: _ => { });
        _queue = queue;
        AddLink(queue, Healthy, () => { });
        time.Run(TimeSpan.FromSeconds(10));
        time.Ticks.ShouldBe(10);

        Flush(queue, Healthy, new IOException("The link is down"));
        time.Run(TimeSpan.FromMinutes(1));

        // The tick that was due already finds no link
        time.Ticks.ShouldBe(11);
    }

    [Fact]
    public void AClosedQueue_ReportsNoStalledLink()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        _time.Run(AlmostStalled);

        queue.Close(new ObjectDisposedException("host"));
        _time.Run(StallTimeout);

        _reported.ShouldBeEmpty();
    }

    /// <summary> Until it is flushed: taking a link down may last longer than the limit </summary>
    [Fact]
    public void ALinkThatStaysUpStalled_IsReportedAgain()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);
        _time.Run(StallTimeout);
        _reported.ShouldBe([Stalled]);

        _time.Run(StallTimeout);

        _reported.ShouldBe([Stalled, Stalled]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void ASingleLink_FillsEveryBuffer(int buffers)
    {
        AclPacketQueue queue = CreateQueue(buffers, Healthy);

        for (byte i = 0; i < 20; i++)
            Post(queue, Healthy, [i]);

        _transport.Packets.Count.ShouldBe(buffers);
    }

    /// <summary> A frame that is spread over more connection events than needed slows its link down </summary>
    [Fact]
    public void LinksTakeTurnsAtFrames()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, 1, 2);
        Post(queue, 1, [0x11]);
        Post(queue, 2, [0x21]);
        Post(queue, 1, [0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6]);
        Post(queue, 2, [0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6]);
        Post(queue, 1, [0x12]);

        for (var i = 0; i < 5; i++)
            Complete(queue, _transport.Packets[i].Handle);

        _transport.Packets.ShouldBe([
            (1, "First:11"),
            (2, "First:21"),
            (1, "First:A1A2A3A4"),
            (1, "Continuing:A5A6"),
            (2, "First:B1B2B3B4"),
            (2, "Continuing:B5B6"),
            (1, "First:12"),
        ]);
    }

    [Fact]
    public void AnAnswer_WaitsForTheEndOfTheFrameOfAnotherLink_ButGoesBeforeItsNextOne()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, 1, 2);
        Post(queue, 1, [0xA1, 0xA2, 0xA3, 0xA4, 0xA5]);
        Post(queue, 1, [0x11]);
        Post(queue, 2, [0xEE], isAnswer: true);

        Complete(queue, 1);
        Complete(queue, 1);
        Complete(queue, 2);

        _transport.Packets.ShouldBe([(1, "First:A1A2A3A4"), (1, "Continuing:A5"), (2, "First:EE"), (1, "First:11")]);
    }

    /// <summary> The rest of the frame would never be sent if it stayed in the way </summary>
    [Fact]
    public void ALinkThatGoesDownWithinItsFrame_LetsTheOthersGoOn()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, 1, 2);
        Post(queue, 1, [0xA1, 0xA2, 0xA3, 0xA4, 0xA5]);
        Post(queue, 2, [0x21]);

        Flush(queue, 1, new IOException("The link is down"));

        _transport.Packets.ShouldBe([(1, "First:A1A2A3A4"), (2, "First:21")]);
    }

    [Fact]
    public void AnAnswer_WaitsForTheEndOfItsLinksFrame_ButGoesBeforeTheOtherFrames()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, 1);
        Post(queue, 1, [0xA1, 0xA2, 0xA3, 0xA4, 0xA5]);
        Post(queue, 1, [0x11]);
        Post(queue, 1, [0xEE], isAnswer: true);

        for (var i = 0; i < 3; i++)
            Complete(queue, 1);

        _transport
            .Packets.Select(packet => packet.Text)
            .ShouldBe(["First:A1A2A3A4", "Continuing:A5", "First:EE", "First:11"]);
    }

    [Fact]
    public void TheRestOfAnAnswer_GoesBeforeTheFramesOfOtherLinks()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, 1, 2);
        Post(queue, 1, [0xE1, 0xE2, 0xE3, 0xE4, 0xE5], isAnswer: true);
        Post(queue, 2, [0x21]);

        Complete(queue, 1);

        _transport.Packets[1].ShouldBe(((ushort)1, "Continuing:E5"));
    }

    /// <summary> The transport still reads the packet, so nobody else may write to its bytes </summary>
    [Fact]
    public void ALinkThatGoesDownWhileItsPacketIsHandedOver_KeepsTheFrameOutOfThePool()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled);
        byte[] frame = Rent(new byte[MaxPacketSize * 2]);
        byte[]? rented = null;
        _transport.OnEnqueue = () =>
        {
            Flush(queue, Stalled, new IOException("The link is down"));
            rented = ArrayPool<byte>.Shared.Rent(frame.Length);
        };

        queue.Post(_links[Stalled], frame, frame.Length, isAnswer: false);

        rented.ShouldNotBeNull().ShouldNotBeSameAs(frame);
        ArrayPool<byte>.Shared.Return(rented);
    }

    [Fact]
    public void AnAnswer_GoesBeforeTheFramesOfOtherLinks()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, 1, 2);
        Post(queue, 1, [0x11]);
        Post(queue, 2, [0x21]);
        Post(queue, 1, [0x12]);
        Post(queue, 2, [0xEE], isAnswer: true);
        AddLink(queue, 0x0003, () => _reported.Add(3));
        Post(queue, 3, [0x31]);

        CompleteAll(queue, 1, 2);

        _transport.Packets[2].ShouldBe(((ushort)2, "First:EE"));
    }

    /// <summary> Who waits for an answer learns that its request is on its way before the answer can arrive </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(MaxPacketSize * 2, false)]
    [InlineData(MaxPacketSize * 2, true)]
    public async Task TheHandOff_IsToldBeforeTheFirstPacketGoesToTheTransport(int length, bool waitsForABuffer)
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, Healthy);
        int before = waitsForABuffer ? 2 : 0;
        for (var i = 0; i < before; i++)
            Post(queue, Healthy, [0x01]);
        List<int> packetsAtHandOff = [];

        Task sending = queue
            .SendAsync(
                _links[Healthy],
                Rent(new byte[length]),
                length,
                isAnswer: false,
                onHandOff: () => packetsAtHandOff.Add(_transport.Packets.Count),
                Token,
                released: default
            )
            .AsTask();
        sending.IsCompleted.ShouldBe(!waitsForABuffer);
        if (waitsForABuffer)
            Complete(queue, Healthy);
        await sending;

        packetsAtHandOff.ShouldBe([before]);
        _transport.Packets.Count.ShouldBeGreaterThan(before);
    }

    /// <summary> The host knows of the end before the owners of the link do, who have to learn the reason first </summary>
    [Fact]
    public async Task ALinkThatWentDown_SendsNothingMore_AndItsFramesFailOnceItIsFlushed()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Task started = Send(queue, Stalled, new byte[MaxPacketSize * 2]);
        Task waiting = Send(queue, Stalled, [0x01]);
        Task other = Send(queue, Healthy, [0x02]);

        _links[Stalled].GoDown();
        Complete(queue, Stalled);
        await other.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Complete(queue, Healthy);
        Task late = Send(queue, Stalled, [0x03]);
        bool failedEarly = waiting.IsCompleted || late.IsCompleted;
        Flush(queue, Stalled, new IOException("The link is down"));

        await started;
        failedEarly.ShouldBeFalse();
        await Should.ThrowAsync<IOException>(waiting);
        await Should.ThrowAsync<IOException>(late);
        _transport.Packets.ShouldBe([(Stalled, "First:00000000"), (Healthy, "First:02")]);
    }

    /// <summary> A PDU may still be encoded when its link ends, and is only queued then </summary>
    [Fact]
    public async Task ALinkThatWasFlushed_AcceptsNoMoreFrames()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled);
        AclPacketQueue.Link old = _links[Stalled];
        Flush(queue, Stalled, new IOException("The link is down"));
        AddLink(queue, Stalled, () => { });

        ValueTask sending = queue.SendAsync(
            old,
            Rent([0x01]),
            1,
            isAnswer: false,
            onHandOff: null,
            Token,
            released: default
        );
        queue.Post(old, Rent([0x02]), 1, isAnswer: true);

        await Should.ThrowAsync<HciException>(() => sending.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token));
        _transport.Packets.ShouldBeEmpty();
    }

    [Fact]
    public void AStalledLink_IsNotReported_ForTheFramesOfALinkThatWentDown()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Stalled, Healthy);
        Post(queue, Stalled, [0x01]);
        Post(queue, Healthy, [0x02]);

        _links[Healthy].GoDown();
        _time.Run(StallTimeout);

        _reported.ShouldBeEmpty();
    }

    /// <summary> Who is told may take its time, in which the controller can give the handle to another peer </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(MaxPacketSize * 2, false)]
    [InlineData(MaxPacketSize * 2, true)]
    public async Task ALinkThatGoesDownWhileTheHandOffIsTold_SendsNothingToTheNextOneOnItsHandle(
        int length,
        bool waitsForABuffer
    )
    {
        AclPacketQueue queue = CreateQueue(buffers: 2, Stalled, Healthy);
        int before = waitsForABuffer ? 2 : 0;
        for (var i = 0; i < before; i++)
            Post(queue, Healthy, [0x01]);

        Task sending = queue
            .SendAsync(
                _links[Stalled],
                Rent(new byte[length]),
                length,
                isAnswer: false,
                onHandOff: () =>
                {
                    Flush(queue, Stalled, new IOException("The link is down"));
                    AddLink(queue, Stalled, () => { });
                },
                Token,
                released: default
            )
            .AsTask();
        if (waitsForABuffer)
            CompletePackets(queue, count: 2, Healthy);
        await sending;
        // The next link has every buffer
        for (byte i = 0; i < 3; i++)
            Post(queue, Stalled, [i]);

        _transport.Packets.Skip(before).ShouldBe([(Stalled, "First:00"), (Stalled, "First:01")]);
    }

    [Fact]
    public async Task ALinkThatGoesDownWithinAFrame_SendsNoMoreOfIt_AndLeavesItsBuffers()
    {
        AclPacketQueue queue = CreateQueue(buffers: 4, Stalled, Healthy);
        // Its first packet got a buffer, so for its sender the frame is on its way
        await Send(queue, Stalled, new byte[MaxPacketSize * 5]);
        Task waiting = Send(queue, Stalled, [0x01]);

        Flush(queue, Stalled, new IOException("The link is down"));
        for (byte i = 0; i < 20; i++)
            Post(queue, Healthy, [i]);

        await Should.ThrowAsync<IOException>(waiting);
        _transport
            .Packets.Select(packet => packet.Handle)
            .ShouldBe([Stalled, Stalled, Stalled, Stalled, .. Enumerable.Repeat(Healthy, 4)]);
    }

    /// <summary> Who cancelled a frame may send an answer next, which the frame must not follow </summary>
    [Fact]
    public async Task AFrameWhoseTokenIsCancelled_IsNotSent_AlsoWhenABufferIsFreeBeforeTheQueueWasToldOfIt()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1, Healthy);
        using var cancel = new CancellationTokenSource();
        Post(queue, Healthy, [0x01]);
        Task cancelled = Send(queue, Healthy, [0x02], cancel.Token);
        Task next = Send(queue, Healthy, [0x03]);
        // Callbacks run last to first, so this one runs before the queue's
        await using CancellationTokenRegistration early = cancel.Token.Register(() => Complete(queue, Healthy));

        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(cancelled.WaitAsync(TimeSpan.FromSeconds(10), Token));
        await next.WaitAsync(TimeSpan.FromSeconds(10), Token);
        _transport.Packets.Select(packet => packet.Text).ShouldBe(["First:01", "First:03"]);
    }

    private AclPacketQueue CreateQueue(int buffers, params ushort[] links) =>
        CreateQueue(buffers, MaxPacketSize, links);

    private AclPacketQueue CreateQueue(int buffers, ushort maxPacketSize, ushort[] links)
    {
        var queue = new AclPacketQueue(_transport, maxPacketSize, buffers, _time, onTransportFailed: _ => { });
        _queue = queue;
        foreach (ushort link in links)
            AddLink(queue, link, () => _reported.Add(link));
        return queue;
    }

    private void AddLink(AclPacketQueue queue, ushort link, Action onStalled) =>
        _links[link] = queue.AddLink(link, onStalled);

    private void Flush(AclPacketQueue queue, ushort link, Exception reason) => queue.Flush(_links[link], reason);

    private void Fill(AclPacketQueue queue, ushort link, int frames)
    {
        for (var i = 0; i < frames; i++)
            Post(queue, link, [(byte)i]);
    }

    private Task Send(AclPacketQueue queue, ushort link, byte[] frame, CancellationToken? token = null) =>
        queue
            .SendAsync(
                _links[link],
                Rent(frame),
                frame.Length,
                isAnswer: false,
                onHandOff: null,
                token ?? Token,
                released: default
            )
            .AsTask();

    private void Post(AclPacketQueue queue, ushort link, byte[] frame, bool isAnswer = false) =>
        queue.Post(_links[link], Rent(frame), frame.Length, isAnswer);

    /// <summary> The queue returns the array to the pool </summary>
    private static byte[] Rent(byte[] frame)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(frame.Length);
        frame.CopyTo(rented, 0);
        return rented;
    }

    private static void Complete(AclPacketQueue queue, ushort link) => CompleteAll(queue, link);

    /// <summary> The controller reports one sent packet for each of the links, in one event </summary>
    private static void CompleteAll(AclPacketQueue queue, params ushort[] links) =>
        CompletePackets(queue, count: 1, links);

    private static void CompletePackets(AclPacketQueue queue, ushort count, params ushort[] links)
    {
#pragma warning disable CS0618 // The test takes the place of the host
        queue.OnHciNumberOfPacketsEvent(CompletedPackets(count, links));
#pragma warning restore CS0618
    }

    private static HciNumberOfCompletedPacketsEvent CompletedPackets(ushort count, params ushort[] links) =>
        new()
        {
            NumHandles = (byte)links.Length,
            Handles =
            [
                .. links.Select(link => new HciNumberOfCompletedPackets
                {
                    ConnectionHandle = link,
                    NumCompletedPackets = count,
                }),
            ],
        };

    /// <summary> Counts how often a timer fired </summary>
    private sealed class CountingTimeProvider : FakeTimeProvider
    {
        public int Ticks { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(
                s =>
                {
                    Ticks++;
                    callback(s);
                },
                state,
                dueTime,
                period
            );
    }

    /// <summary> Runs the timers on other threads, as the clock of the system does </summary>
    private sealed class BackgroundTimeProvider : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(_ => _ = Task.Run(() => callback(state)), state: null, dueTime, period);
    }

    /// <summary> Keeps the packets as "First:bytes" or "Continuing:bytes" </summary>
    private sealed class RecordingTransport : ITransportLayer
    {
        public List<(ushort Handle, string Text)> Packets { get; } = [];

        /// <summary> Runs while a packet is handed over </summary>
        public Action? OnEnqueue { get; set; }

        public void Enqueue(IHciPacket packet)
        {
            var acl = packet.ShouldBeOfType<HciAclPacket>();
            string start = acl.PacketBoundaryFlag is PacketBoundaryFlag.ContinuingFragment ? "Continuing" : "First";
            Packets.Add((acl.ConnectionHandle, $"{start}:{Convert.ToHexString(acl.DataBytes.Span)}"));
            OnEnqueue?.Invoke();
        }

        public ValueTask InitializeAsync(
            Action<HciPacket> onReceived,
            Action<Exception> onError,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
