using System.Buffers;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Transport;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci;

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
        queue.OnHciNumberOfPacketsEvent(CompletedPackets(count, links));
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
