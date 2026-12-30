using System.Buffers;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Transport;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci;

/// <summary> Sharing the controller's ACL buffers between links, in packets of up to 4 bytes </summary>
public sealed class AclPacketQueueTests : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly RecordingTransport _transport = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<ushort> _stalled = [];
    private readonly Dictionary<ushort, AclPacketQueue.Link> _links = [];
    private AclPacketQueue? _queue;

    public ValueTask DisposeAsync()
    {
        _queue?.Close(new ObjectDisposedException("host"));
        return _transport.DisposeAsync();
    }

    /// <summary> A frame that is spread over more connection events than needed slows its link down </summary>
    [Fact]
    public void LinksTakeTurnsAtFrames_SoThePacketsOfTwoFramesNeverMix()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2);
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
    public void AnAnswer_WaitsForTheEndOfAFrame_AndThenGoesWholeBeforeTheOtherFrames()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1);
        Post(queue, 2, [0xA1, 0xA2, 0xA3, 0xA4, 0xA5]);
        // It is the turn of link 1, whose frame has to wait for the answer all the same
        Post(queue, 1, [0x11]);
        Post(queue, 2, [0x21]);
        Post(queue, 2, [0xE1, 0xE2, 0xE3, 0xE4, 0xE5], isAnswer: true);

        for (var i = 0; i < 5; i++)
            Complete(queue, _transport.Packets[i].Handle);

        _transport.Packets.ShouldBe([
            (2, "First:A1A2A3A4"),
            (2, "Continuing:A5"),
            (2, "First:E1E2E3E4"),
            (2, "Continuing:E5"),
            (1, "First:11"),
            (2, "First:21"),
        ]);
    }

    /// <summary> The host knows of the end before the owners of the link do, who have to learn the reason first </summary>
    [Fact]
    public async Task ALinkThatWentDownWithinAFrame_SendsNothingMore_AndOnceItIsFlushed_ItsFramesFailAndTheOthersGetItsBuffers()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2);
        // Its first packet got a buffer, so for its sender the frame is on its way
        await SendAsync(queue, 1, new byte[12]);
        Task waiting = SendAsync(queue, 1, [0x01]);
        Post(queue, 2, [0x21]);
        Post(queue, 2, [0x22]);

        _links[1].GoDown();
        Complete(queue, 1);
        Task late = SendAsync(queue, 1, [0x02]);
        _transport.Packets.ShouldBe([(1, "First:00000000"), (1, "Continuing:00000000"), (2, "First:21")]);
        (waiting.IsCompleted || late.IsCompleted).ShouldBeFalse();
        queue.Flush(_links[1], new IOException("The link is down"));

        await Should.ThrowAsync<IOException>(waiting.WithWatchdog());
        await Should.ThrowAsync<IOException>(late.WithWatchdog());
        _transport.Packets[3..].ShouldBe([(2, "First:22")]);
    }

    [Fact]
    public async Task ALostTransport_FailsWhatWaits_AndWhatFollows()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1);
        await SendAsync(queue, 1, [0x11]);
        Task waiting = SendAsync(queue, 2, [0x21]);
        var loss = new IOException("The dongle was unplugged");

        queue.Close(loss);

        (await Should.ThrowAsync<Exception>(waiting.WithWatchdog())).InnerException.ShouldBeSameAs(loss);
        (await Should.ThrowAsync<Exception>(SendAsync(queue, 1, [0x12]))).InnerException.ShouldBeSameAs(loss);
        _transport.Packets.ShouldBe([(1, "First:11")]);
    }

    /// <summary> The transport still reads the packet, so nobody else may write to its bytes </summary>
    [Fact]
    public void ALinkThatGoesDownWhileItsPacketIsHandedOver_KeepsTheFrameOutOfThePool()
    {
        AclPacketQueue queue = CreateQueue(buffers: 1);
        byte[] frame = Rent(new byte[8]);
        byte[]? rented = null;
        _transport.OnEnqueue = () =>
        {
            queue.Flush(_links[1], new IOException("The link is down"));
            rented = ArrayPool<byte>.Shared.Rent(frame.Length);
        };

        queue.Post(_links[1], frame, frame.Length, isAnswer: false);

        rented.ShouldNotBeNull().ShouldNotBeSameAs(frame);
        ArrayPool<byte>.Shared.Return(rented);
    }

    /// <summary> A link stalls after 20 s without a completed packet, not when its last packet waits for minutes </summary>
    [Fact]
    public void ASlowLink_IsNotReportedAsStalled_WhileItCompletesPackets()
    {
        AclPacketQueue queue = CreateQueue(buffers: 2);
        for (byte i = 0; i < 10; i++)
        {
            Post(queue, 1, [i]);
            Post(queue, 2, [i]);
        }

        for (var i = 0; i < 6; i++)
        {
            _time.Run(TimeSpan.FromSeconds(19));
            Complete(queue, 1, 2);
        }

        _stalled.ShouldBeEmpty();
    }

    /// <summary> Creates a queue with the links 1 and 2 </summary>
    private AclPacketQueue CreateQueue(int buffers)
    {
        var queue = new AclPacketQueue(_transport, maxPacketSize: 4, buffers, _time, onTransportFailed: _ => { });
        _queue = queue;
        foreach (ushort link in (ushort[])[1, 2])
            _links[link] = queue.AddLink(link, () => _stalled.Add(link));
        return queue;
    }

    private Task SendAsync(AclPacketQueue queue, ushort link, byte[] frame) =>
        queue
            .SendAsync(
                _links[link],
                Rent(frame),
                frame.Length,
                isAnswer: false,
                onHandOff: null,
                Token,
                released: CancellationToken.None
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

    /// <summary> The controller reports one sent packet for each of the links, in one event </summary>
    private static void Complete(AclPacketQueue queue, params ushort[] links) =>
        queue.OnHciNumberOfPacketsEvent(
            new HciNumberOfCompletedPacketsEvent
            {
                NumHandles = (byte)links.Length,
                Handles =
                [
                    .. links.Select(link => new HciNumberOfCompletedPackets
                    {
                        ConnectionHandle = link,
                        NumCompletedPackets = 1,
                    }),
                ],
            }
        );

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
