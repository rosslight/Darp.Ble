using System.Buffers.Binary;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Transport;
using Shouldly;

namespace Darp.Ble.Hci.Tests.Transport;

/// <summary> Finding the packets in the bytes of a controller, however the reads cut them </summary>
public sealed class H4PacketReaderTests
{
    // Together longer than any buffer up to 100 kB
    private const int ManyPackets = 100;
    private const int MaxPayloadLength = 1000;

    private static readonly byte[] Event = [0x04, 0x13, 0x03, 0x01, 0x02, 0x03];
    private static readonly byte[] EmptyEvent = [0x04, 0x10, 0x00];
    private static readonly byte[] Acl = [0x02, 0x01, 0x20, 0x02, 0x00, 0xAA, 0xBB];
    private static readonly byte[] EmptyAcl = [0x02, 0x01, 0x20, 0x00, 0x00];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PacketsOfEachType_InOneRead_AreHandedOverInOrder()
    {
        byte[][] packets = [Event, Event, Acl, Acl, EmptyEvent, EmptyAcl, Event];
        var stream = new ChunkStream(Join(packets));

        (await ReadUntilTheEndAsync(stream)).ShouldBe(Hex(packets));

        // Each read of a serial port may cost 1 ms: one for all the packets, and one that finds the end
        stream.Reads.ShouldBe(2);
    }

    [Fact]
    public async Task PacketsSplitAtAnyByte_AreHandedOverWhole()
    {
        byte[][] packets = [Event, Acl, EmptyEvent, Acl];
        byte[] bytes = Join(packets);

        for (var border = 1; border < bytes.Length; border++)
            (await ReadUntilTheEndAsync([bytes[..border], bytes[border..]])).ShouldBe(
                Hex(packets),
                StringComparer.Ordinal,
                customMessage: $"split at {border}"
            );
        (await ReadUntilTheEndAsync([.. bytes.Select(value => new[] { value })])).ShouldBe(Hex(packets));
    }

    [Fact]
    public async Task PacketsThatDoNotFitTheRestOfTheBuffer_AreHandedOverWhole()
    {
        byte[][] packets = [.. Enumerable.Range(0, ManyPackets).Select(i => LongAcl(MaxPayloadLength, (byte)i))];

        (await ReadUntilTheEndAsync([Join(packets)])).ShouldBe(Hex(packets));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task AStreamThatEndsInsideAPacket_FailsAfterThePacketsBeforeIt(int received)
    {
        List<string> packets = [];
        var reader = new H4PacketReader(new ChunkStream([.. Event, .. Acl.AsSpan(0, received)]));

        await Should.ThrowAsync<EndOfStreamException>(() => reader.RunAsync(packet => Add(packets, packet), Token));

        packets.ShouldBe(Hex([Event]));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0x03)]
    [InlineData(0x05)]
    [InlineData(0xFF)]
    public async Task AnInvalidType_FailsAfterThePacketsBeforeIt_AndTellsTheBytesAfterIt(byte type)
    {
        List<string> packets = [];
        var reader = new H4PacketReader(new ChunkStream([.. Event, type, 0xC0, .. Acl]));

        var exception = await Should.ThrowAsync<InvalidH4PacketTypeException>(() =>
            reader.RunAsync(packet => Add(packets, packet), Token)
        );

        packets.ShouldBe(Hex([Event]));
        ((byte)exception.Type).ShouldBe(type);
        exception.Remaining.ShouldBe("C0" + Convert.ToHexString(Acl));
    }

    [Fact]
    public async Task APayloadLongerThanSupported_FailsWithoutWaitingForIt()
    {
        var reader = new H4PacketReader(new ChunkStream(LongAcl(MaxPayloadLength + 1, 0x00)[..5]));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => reader.RunAsync(_ => { }, Token));
    }

    [Fact]
    public async Task NoPacketIsHandedOver_OnceTheReadingIsCancelled()
    {
        using var source = new CancellationTokenSource();
        List<string> packets = [];
        var reader = new H4PacketReader(new ChunkStream(Join([Event, Acl])));

        await reader.RunAsync(
            packet =>
            {
                Add(packets, packet);
                source.Cancel();
            },
            source.Token
        );

        packets.ShouldBe(Hex([Event]));
    }

    private static Task<List<string>> ReadUntilTheEndAsync(byte[][] chunks) =>
        ReadUntilTheEndAsync(new ChunkStream(chunks));

    private static async Task<List<string>> ReadUntilTheEndAsync(ChunkStream stream)
    {
        List<string> packets = [];
        var reader = new H4PacketReader(stream);
        await Should.ThrowAsync<EndOfStreamException>(() => reader.RunAsync(packet => Add(packets, packet), Token));
        return packets;
    }

    private static void Add(List<string> packets, HciPacket packet) =>
        packets.Add(Convert.ToHexString([(byte)packet.PacketType, .. packet.Pdu]));

    private static byte[] LongAcl(int payloadLength, byte value)
    {
        byte[] packet = [0x02, 0x01, 0x20, 0x00, 0x00, .. Enumerable.Repeat(value, payloadLength)];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(3), (ushort)payloadLength);
        return packet;
    }

    private static byte[] Join(byte[][] packets) => [.. packets.SelectMany(packet => packet)];

    private static string[] Hex(byte[][] packets) => [.. packets.Select(Convert.ToHexString)];

    /// <summary> Returns one chunk per read, or as much of it as was asked for, and then ends </summary>
    private sealed class ChunkStream(params byte[][] chunks) : MemoryStream
    {
        private readonly Queue<ReadOnlyMemory<byte>> _chunks = new(
            chunks.Select(chunk => new ReadOnlyMemory<byte>(chunk))
        );
        private ReadOnlyMemory<byte> _rest;

        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (_rest.IsEmpty && !_chunks.TryDequeue(out _rest))
                return ValueTask.FromResult(0);
            int count = Math.Min(buffer.Length, _rest.Length);
            _rest[..count].CopyTo(buffer);
            _rest = _rest[count..];
            return ValueTask.FromResult(count);
        }
    }
}
