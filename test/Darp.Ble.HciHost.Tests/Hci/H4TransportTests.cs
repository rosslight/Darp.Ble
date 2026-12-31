using System.Collections.Concurrent;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci;

/// <summary> Packets in the bytes of a controller, however the reads cut them, and the end of these bytes </summary>
public sealed class H4TransportTests
{
    private static readonly byte[] Event = [0x04, 0x13, 0x03, 0x01, 0x02, 0x03];
    private static readonly byte[] EmptyEvent = [0x04, 0x10, 0x00];
    private static readonly byte[] Acl = [0x02, 0x01, 0x20, 0x02, 0x00, 0xAA, 0xBB];
    private static readonly byte[] EmptyAcl = [0x02, 0x01, 0x20, 0x00, 0x00];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PacketsSplitAtAnyByte_AreHandedOverWholeAndInOrder()
    {
        byte[][] packets = [Event, Acl, EmptyEvent, EmptyAcl, Acl];
        byte[] bytes = [.. packets.SelectMany(packet => packet)];

        for (var border = 1; border <= bytes.Length; border++)
        {
            (List<string> received, _) = await ReadAsync(bytes[..border], bytes[border..]);
            received.ShouldBe(Hex(packets), StringComparer.Ordinal, customMessage: $"split at {border}");
        }
        (await ReadAsync([.. bytes.Select(value => new[] { value })])).Packets.ShouldBe(Hex(packets));
    }

    [Fact]
    public async Task PacketsThatDoNotFitTheRestOfTheBuffer_AreHandedOverWhole()
    {
        // 1000 bytes of data each, together longer than any buffer up to 100 kB
        byte[][] packets =
        [
            .. Enumerable
                .Range(0, 100)
                .Select(i => (byte[])[0x02, 0x01, 0x20, 0xE8, 0x03, .. Enumerable.Repeat((byte)i, 1000)]),
        ];

        (await ReadAsync([.. packets.SelectMany(packet => packet)])).Packets.ShouldBe(Hex(packets));
    }

    [Theory]
    [InlineData("", typeof(EndOfStreamException))]
    [InlineData("0201", typeof(EndOfStreamException))]
    // The host never gets a command
    [InlineData("01C0", typeof(InvalidH4PacketTypeException))]
    [InlineData("FFC0", typeof(InvalidH4PacketTypeException))]
    public async Task TheEndOfThePackets_ReachesTheHostAfterThem(string rest, Type cause)
    {
        (List<string> packets, Exception failure) = await ReadAsync([.. Event, .. Convert.FromHexString(rest)]);

        packets.ShouldBe(Hex([Event]));
        failure.ShouldBeOfType(cause);
    }

    /// <summary> Closing the port of a device that was unplugged may take forever </summary>
    [Fact]
    public async Task AFailure_ReachesTheHost_WhenClosingThePortHangs()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = new ControllerStream { Closing = closed.Task };
        port.End();
        await using var transport = new H4TransportLayer(port, HciSettings.Default, null);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        await transport.InitializeAsync(_ => { }, exception => failed.TrySetResult(exception), Token);

        try
        {
            (await failed.Task.WithWatchdog()).ShouldBeOfType<EndOfStreamException>();
        }
        finally
        {
            // Disposing the transport waits for the port
            closed.SetResult();
        }
    }

    [Fact]
    public async Task ADisposal_ClosesThePort_AndIsNotReportedAsAFailure()
    {
        var port = new ControllerStream();
        var transport = new H4TransportLayer(port, HciSettings.Default, null);
        var failures = new ConcurrentQueue<Exception>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => received.TrySetResult(), failures.Enqueue, Token);
        port.Push(Event);
        await received.Task.WithWatchdog();

        await transport.DisposeAsync().AsTask().WithWatchdog();

        port.CloseCount.ShouldBe(1);
        failures.ShouldBeEmpty();
    }

    /// <summary> Hands over what arrives in these chunks, one per read, until the transport reports the end </summary>
    private static async Task<(List<string> Packets, Exception Failure)> ReadAsync(params byte[][] chunks)
    {
        var port = new ControllerStream();
        foreach (byte[] chunk in chunks)
            port.Push(chunk);
        port.End();
        List<string> packets = [];
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var transport = new H4TransportLayer(port, HciSettings.Default, null);
        await transport.InitializeAsync(
            packet => packets.Add(Convert.ToHexString([(byte)packet.PacketType, .. packet.Pdu])),
            exception => failed.TrySetResult(exception),
            Token
        );
        Exception failure = await failed.Task.WithWatchdog();
        await transport.DisposeAsync();
        port.CloseCount.ShouldBe(1);
        return (packets, failure);
    }

    private static string[] Hex(byte[][] packets) => [.. packets.Select(Convert.ToHexString)];
}
