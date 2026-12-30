using System.Buffers.Binary;
using Darp.Ble.Hci.Package;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Hci.Tests;

/// <summary> Reassembling frames from ACL packets a peer may have malformed </summary>
public sealed class L2CapAssemblerTests
{
    private const ushort Handle = 0x0001;

    private readonly L2CapAssembler _assembler = new(Handle, HciSettings.Default, logger: null);
    private readonly PduSink _received = new();

    public L2CapAssemblerTests() => _assembler.Subscribe(_received);

    [Fact]
    public void AFrameInSeveralFragments_IsAssembled()
    {
        Start("0300400001");
        Continue("02");
        Continue("03");

        _received.Pdus.ShouldBe(["0040:010203"]);
    }

    /// <summary>
    /// A start fragment begins with the first octet of the header or is empty (Core 6.0, Vol 3, Part A, 1.4); nothing
    /// says that it holds the whole header
    /// </summary>
    [Theory]
    [InlineData("", "03004000010203")]
    [InlineData("03", "004000010203")]
    [InlineData("0300", "4000010203")]
    [InlineData("030040", "00010203")]
    [InlineData("03", "0040", "00010203")]
    [InlineData("", "0300", "", "4000", "010203")]
    [InlineData("03", "00", "40", "00", "01", "02", "03")]
    public void AFrameWhoseHeaderIsSpreadOverFragments_IsAssembled(string first, params string[] others)
    {
        Start(first);
        foreach (string other in others)
            Continue(other);
        Start("0100400004");

        _received.Pdus.ShouldBe(["0040:010203", "0040:04"]);
    }

    [Fact]
    public void AFrameWithoutPayload_IsAssembledFromAHeaderInTwoFragments()
    {
        Start("0000");
        Continue("4000");

        _received.Pdus.ShouldBe(["0040:"]);
    }

    /// <summary> Some controllers start frames with the flag that is meant for the host's own packets </summary>
    [Fact]
    public void AStartFragmentWithTheFlagOfTheHost_StartsAFrameToo()
    {
        Start("0300400001");
        Start("0200400002", PacketBoundaryFlag.FirstNonAutoFlushable);
        Continue("03");

        _received.Pdus.ShouldBe(["0040:0203"]);
    }

    [Fact]
    public void AFragmentWithTheReservedFlag_IsDropped()
    {
        Start("0100400001", (PacketBoundaryFlag)0b11);

        _received.Pdus.ShouldBeEmpty();
    }

    [Fact]
    public void AStartFragmentLongerThanItsFrame_IsDropped_WithWhatContinuesIt()
    {
        Start("010040000102");
        Continue("03");
        Start("0100400004");

        _received.Pdus.ShouldBe(["0040:04"]);
    }

    [Fact]
    public void AContinuationBeyondTheFrame_DropsTheFrame_WithWhatContinuesIt()
    {
        Start("0200400001");
        Continue("0203");
        Continue("04");
        Start("0100400005");

        _received.Pdus.ShouldBe(["0040:05"]);
    }

    [Fact]
    public void AStartFragment_ReplacesAFrameThatWasNeverFinished()
    {
        Start("0300400001");
        Start("0200400002");
        Continue("03");

        _received.Pdus.ShouldBe(["0040:0203"]);
    }

    /// <summary> The unfinished frame is the one that is lost, also when the packet that replaces it holds a whole one </summary>
    [Theory]
    [InlineData("")]
    [InlineData("03")]
    [InlineData("0300400001")]
    public void AWholeFrameInOnePacket_ReplacesAFrameThatWasNeverFinished(string unfinished)
    {
        Start(unfinished);
        Start("0100400002");
        // Continues neither of the two
        Continue("03");
        Start("0100400004");

        _received.Pdus.ShouldBe(["0040:02", "0040:04"]);
    }

    /// <summary> A first packet with less than its header announces waits for the rest, however little is missing </summary>
    [Theory]
    [InlineData("02004000", "0102")]
    [InlineData("0200400001", "02")]
    public void AFirstPacketThatAnnouncesMoreThanItHolds_IsNoWholeFrame(string first, string rest)
    {
        Start(first);
        _received.Pdus.ShouldBeEmpty();

        Continue(rest);
        _received.Pdus.ShouldBe(["0040:0102"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("02")]
    [InlineData("020040")]
    public void AStartFragment_ReplacesAFrameWithoutAWholeHeader(string unfinished)
    {
        Start(unfinished);
        Start("0200");
        Continue("40000203");

        _received.Pdus.ShouldBe(["0040:0203"]);
    }

    [Fact]
    public void AShortStartFragment_ReplacesAFrameThatWasNeverFinished()
    {
        Start("0200400001");
        Start("01");
        Continue("00400002");

        _received.Pdus.ShouldBe(["0040:02"]);
    }

    [Fact]
    public void AContinuationWithoutAStart_IsDropped()
    {
        Continue("0100400001");
        Start("0100400002");
        Continue("0100400003");

        _received.Pdus.ShouldBe(["0040:02"]);
    }

    [Fact]
    public void AContinuationThatCompletesTheHeaderButIsTooLong_DropsTheFrame_WithWhatContinuesIt()
    {
        Start("0100");
        Continue("40000102");
        Continue("03");
        Start("0100400004");

        _received.Pdus.ShouldBe(["0040:04"]);
    }

    /// <summary>
    /// A buffer that doubles as the fragments arrive takes twice the frame. Adding parts of them separately, such as the
    /// header, puts it on another path of doubling that takes a third more
    /// </summary>
    [Fact]
    public void AFrameInManyFragments_IsAssembledWithoutAllocatingMuchMoreThanItsBuffer()
    {
        const int frameLength = 49_152;
        var frame = new byte[frameLength];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, frameLength - 4);
        for (var i = 4; i < frameLength; i++)
            frame[i] = (byte)(i % 251);
        // Fragments of 6, 2, 13 and then 21 bytes. The last one comes after measuring, so that only the buffer allocates
        List<HciAclPacket> packets =
        [
            Packet(PacketBoundaryFlag.FirstAutoFlushable, frame[..6]),
            Packet(PacketBoundaryFlag.ContinuingFragment, frame[6..8]),
            Packet(PacketBoundaryFlag.ContinuingFragment, frame[8..21]),
        ];
        var start = 21;
        for (; start + 21 < frameLength; start += 21)
            packets.Add(Packet(PacketBoundaryFlag.ContinuingFragment, frame[start..(start + 21)]));

        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (HciAclPacket packet in packets)
            _assembler.OnAclPacket(packet);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        _assembler.OnAclPacket(Packet(PacketBoundaryFlag.ContinuingFragment, frame[start..]));
        allocated.ShouldBeLessThan(frameLength * 5L / 2);
        _received.Pdus.ShouldHaveSingleItem().ShouldBe($"0000:{Convert.ToHexString(frame.AsSpan(4))}");
    }

    /// <summary> A fragment that fits no frame is not kept, so a peer cannot grow the buffer beyond what it announces </summary>
    [Theory]
    // 0xC000 bytes of payload announced, 4 bytes of them missing when 5 more arrive
    [InlineData(0xC000, 192, 256, 5)]
    // The fragment that completes the header brings too much at once
    [InlineData(1, 2, 1, 1000)]
    public void AFragmentBeyondTheFrame_IsDroppedWithoutBeingCopied(
        int payloadLength,
        int fragmentLength,
        int fragmentCount,
        int lastLength
    )
    {
        var data = new byte[fragmentLength * fragmentCount];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)payloadLength);
        for (var i = 0; i < fragmentCount; i++)
        {
            PacketBoundaryFlag flag = i is 0
                ? PacketBoundaryFlag.FirstAutoFlushable
                : PacketBoundaryFlag.ContinuingFragment;
            _assembler.OnAclPacket(Packet(flag, data[(i * fragmentLength)..((i + 1) * fragmentLength)]));
        }
        HciAclPacket last = Packet(PacketBoundaryFlag.ContinuingFragment, new byte[lastLength]);

        long before = GC.GetAllocatedBytesForCurrentThread();
        _assembler.OnAclPacket(last);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBe(0);
        _received.Pdus.ShouldBeEmpty();
    }

    [Theory]
    // Replaced before anything of it arrived, replaced with a part of its header, and longer than announced
    [InlineData("", PacketBoundaryFlag.FirstAutoFlushable, "01004000", "its rest never arrived: 0 bytes")]
    [InlineData("0100", PacketBoundaryFlag.FirstAutoFlushable, "01004000", "its rest never arrived: 2 bytes")]
    [InlineData("0100", PacketBoundaryFlag.ContinuingFragment, "40000102", "longer than its header announces: 2 bytes")]
    internal void ADroppedFrame_IsLoggedWithWhatHadArrivedOfIt(
        string first,
        PacketBoundaryFlag nextFlag,
        string next,
        string expectedReason
    )
    {
        using var loggerFactory = new RecordingLoggerFactory();
        var assembler = new L2CapAssembler(Handle, HciSettings.Default, loggerFactory.CreateLogger<L2CapAssembler>());

        assembler.OnAclPacket(Packet(PacketBoundaryFlag.FirstAutoFlushable, Convert.FromHexString(first)));
        assembler.OnAclPacket(Packet(nextFlag, Convert.FromHexString(next)));

        loggerFactory.Entries.ShouldHaveSingleItem().Message.ShouldContain(expectedReason);
    }

    [Theory]
    // The peer sends a frame longer than its header announces: event 2010
    [InlineData(PacketBoundaryFlag.FirstAutoFlushable, "00004000FF", "0120050000004000FF")]
    // A flag no controller should use: event 2011
    [InlineData((PacketBoundaryFlag)3, "0100400001", "013005000100400001")]
    internal void ADroppedPacket_IsLoggedWithItsBytes(PacketBoundaryFlag flag, string data, string expected)
    {
        using var loggerFactory = new RecordingLoggerFactory();
        var assembler = new L2CapAssembler(Handle, HciSettings.Default, loggerFactory.CreateLogger<L2CapAssembler>());

        assembler.OnAclPacket(Packet(flag, Convert.FromHexString(data)));

        loggerFactory.Entries.ShouldHaveSingleItem().Message.ShouldEndWith($"packet {expected}");
    }

    [Theory]
    // The start fragment is too long already, and the one that continues it is
    [InlineData("00004000FF", null, "01004000AA")]
    [InlineData("0200400001", "0203", "04")]
    public void AFrameThatIsTooLong_IsDroppedWithWhatContinuesIt(string first, string? second, string continuation)
    {
        HciAclPacket start = Packet(PacketBoundaryFlag.FirstAutoFlushable, Convert.FromHexString(first));

        _assembler.OnAclPacket(start);
        if (second is not null)
            _assembler.OnAclPacket(Packet(PacketBoundaryFlag.ContinuingFragment, Convert.FromHexString(second)));
        _assembler.OnAclPacket(Packet(PacketBoundaryFlag.ContinuingFragment, Convert.FromHexString(continuation)));

        _received.Pdus.ShouldBeEmpty();
    }

    [Fact]
    public void AReceiverThatThrows_DoesNotKeepTheNextFrameFromArriving()
    {
        using IDisposable failing = _assembler.Subscribe(new FailingSink());
        Should.Throw<InvalidOperationException>(() => Start("0100400001"));
        failing.Dispose();

        Start("0100400002");

        _received.Pdus.ShouldBe(["0040:01", "0040:02"]);
    }

    /// <summary> The frame is over before the receivers get it, so nothing that comes later can continue it </summary>
    [Fact]
    public void AReceiverThatThrows_LeavesNoFrameOpen()
    {
        using IDisposable failing = _assembler.Subscribe(new FailingSink());
        Should.Throw<InvalidOperationException>(() => Start("0100400001"));
        failing.Dispose();

        Continue("0100400002");

        _received.Pdus.ShouldBe(["0040:01"]);
    }

    private void Start(string hexBytes, PacketBoundaryFlag flag = PacketBoundaryFlag.FirstAutoFlushable) =>
        _assembler.OnAclPacket(Packet(flag, Convert.FromHexString(hexBytes)));

    private void Continue(string hexBytes) =>
        _assembler.OnAclPacket(Packet(PacketBoundaryFlag.ContinuingFragment, Convert.FromHexString(hexBytes)));

    private static HciAclPacket Packet(PacketBoundaryFlag flag, byte[] data) =>
        new(Handle, flag, BroadcastFlag.PointToPoint, (ushort)data.Length, data);

    /// <summary> Keeps the frames as "channel:payload" </summary>
    private sealed class PduSink : IMessageSink<L2CapPdu>
    {
        public List<string> Pdus { get; } = [];

        public void Publish(in L2CapPdu message) =>
            Pdus.Add($"{message.ChannelId:X4}:{Convert.ToHexString(message.Pdu)}");
    }

    private sealed class FailingSink : IMessageSink<L2CapPdu>
    {
        public void Publish(in L2CapPdu message) => throw new InvalidOperationException("The receiver failed");
    }
}
