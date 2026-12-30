using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci.Transport;

/// <summary> What the host has to learn about, as nothing else tells that no answer will come: failures and packets not taken </summary>
public sealed class H4TransportLayerTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(new byte[] { }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 0xFF, 0x01 }, typeof(InvalidH4PacketTypeException))]
    public async Task AFailure_ReachesTheHostAndClosesThePort(byte[] received, Type cause)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var transport = new H4TransportLayer(
            new ClosingStream(new MemoryStream(received), () => closed.TrySetResult()),
            HciSettings.Default,
            null
        );

        Exception failure = await StartAndFailAsync(transport);
        await closed.Task.WaitAsync(Watchdog, Token);

        failure.ShouldBeOfType(cause);
    }

    /// <summary> The bytes behind an unknown packet type may be a packet with a peer's address </summary>
    [Theory]
    [InlineData(true, "Remaining buffer: 0102.")]
    [InlineData(false, "Remaining buffer: <hidden>.")]
    public async Task TheBytesOfAnUnknownPacket_AreOnlyLoggedWithAddresses(bool includeAddresses, string expected)
    {
        var logged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Id is 2001)
                logged.TrySetResult(entry.Exception);
        });
        await using var transport = new H4TransportLayer(
            new MemoryStream([0xFF, 0x01, 0x02]),
            new HciSettings { IncludeAddresses = includeAddresses },
            loggerFactory.CreateLogger<H4TransportLayer>()
        );

        await transport.InitializeAsync(_ => { }, _ => { }, Token);

        Exception? attached = await logged.Task.WaitAsync(Watchdog, Token);
        loggerFactory.Entries.Single(entry => entry.EventId.Id is 2003).Message.ShouldContain(expected);
        // It holds the bytes too
        (attached is InvalidH4PacketTypeException).ShouldBe(includeAddresses);
        (attached is null).ShouldBe(!includeAddresses);
    }

    [Fact]
    public async Task AFailure_ReachesTheHost_WhenClosingThePortHangs()
    {
        using var closes = new ManualResetEventSlim();
        await using var transport = new H4TransportLayer(
            new ClosingStream(new MemoryStream([]), () => closes.Wait(3 * Watchdog, Token)),
            HciSettings.Default,
            null
        );

        Exception failure = await StartAndFailAsync(transport);

        failure.ShouldBeOfType<EndOfStreamException>();
        // Disposing the transport waits for the port
        closes.Set();
    }

    [Fact]
    public async Task ADisposal_IsNotReportedAsAFailure()
    {
        var port = new SilentPort();
        var transport = new H4TransportLayer(new ClosingStream(port, port.Break), HciSettings.Default, null);
        var reports = 0;
        await transport.InitializeAsync(_ => { }, _ => Interlocked.Increment(ref reports), Token);
        await port.Reading.WaitAsync(Watchdog, Token);

        await transport.DisposeAsync();

        reports.ShouldBe(0);
    }

    [Fact]
    public async Task ASerialPortWhoseDeviceGoesAway_IsReported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no pseudo terminals that are serial ports");
        using var terminal = new PseudoTerminal();
        await using var transport = new H4TransportLayer(
            SerialHciPort.Open(terminal.PortName),
            HciSettings.Default,
            null
        );
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => received.TrySetResult(), _ => failed.TrySetResult(), Token);
        terminal.Write([0x04, 0x10, 0x00]);
        await received.Task.WaitAsync(Watchdog, Token);

        terminal.Dispose();

        await failed.Task.WaitAsync(Watchdog, Token);
    }

    private static async Task<Exception> StartAndFailAsync(H4TransportLayer transport)
    {
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => { }, exception => failed.TrySetResult(exception), Token);
        return await failed.Task.WaitAsync(Watchdog, Token);
    }

    /// <summary> A command whose encoding ends as the test wants </summary>
    private sealed class Packet(Func<bool> encode) : IHciPacket
    {
        public const int Length = 100;
        private readonly Func<bool> _encode = encode;

        public HciPacketType PacketType => HciPacketType.HciCommand;

        public int GetByteCount() => Length;

        public bool TryWriteLittleEndian(Span<byte> destination) => _encode();

        public bool TryWriteLittleEndian(Span<byte> destination, out int bytesWritten) =>
            throw new NotSupportedException();

        public bool TryWriteBigEndian(Span<byte> destination) => throw new NotSupportedException();

        public bool TryWriteBigEndian(Span<byte> destination, out int bytesWritten) =>
            throw new NotSupportedException();
    }
}
