using System.Buffers;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Hci.Tests.Transport;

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

    [Fact]
    public async Task AFailure_ReachesTheHost_BeforeItIsLogged()
    {
        var isReported = false;
        var logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loggerFactory = new RecordingLoggerFactory(onLog: _ => logged.TrySetResult(isReported));
        await using var transport = new H4TransportLayer(
            new MemoryStream([0xFF, 0x01]),
            HciSettings.Default,
            loggerFactory.CreateLogger<H4TransportLayer>()
        );

        await transport.InitializeAsync(_ => { }, _ => isReported = true, Token);

        (await logged.Task.WaitAsync(Watchdog, Token)).ShouldBeTrue();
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
    public async Task AStreamThatDoesNotClose_HasItsReadCancelled_BeforeThatIsLogged()
    {
        await using var stream = new UnclosableStream();
        var logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "H4StreamCloseFailed")
                logged.TrySetResult(stream.IsReadCancelled);
        });
        var transport = new H4TransportLayer(
            stream,
            HciSettings.Default,
            loggerFactory.CreateLogger<H4TransportLayer>()
        );
        await transport.InitializeAsync(_ => { }, _ => { }, Token);
        await stream.Reading.WaitAsync(Watchdog, Token);

        await transport.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);

        (await logged.Task.WaitAsync(Watchdog, Token)).ShouldBeTrue();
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
    public async Task AFailure_ReachesEverySubscriberAndTheWaitingCommand_WhenTheFirstDisposesAndClosingThePortHangs()
    {
        var port = new SilentPort();
        using var closes = new ManualResetEventSlim();
        var transport = new H4TransportLayer(
            new ClosingStream(port, () => closes.Wait(3 * Watchdog, Token)),
            HciSettings.Default,
            null
        );
        // The clock stands still, so the command does not time out
        var device = new HciDevice(transport, 0xC0FFEEC0FFEE, HciSettings.Default, new FakeTimeProvider(), null);
        Task disposal = Task.CompletedTask;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Host.TransportFailed += (_, _) => disposal = device.DisposeAsync().AsTask();
        device.Host.TransportFailed += (_, _) => second.TrySetResult();
        Task waiting = device.InitializeAsync(Token);
        await port.Written.WaitAsync(Watchdog, Token);

        _ = Task.Run(port.Break, Token);

        await second.Task.WaitAsync(Watchdog, Token);
        await Should.ThrowAsync<BleException>(() => waiting.WaitAsync(Watchdog, Token));
        closes.Set();
        await disposal.WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task AFailureOfBothReadingAndSending_IsReportedOnce()
    {
        var port = new SilentPort();
        var transport = new H4TransportLayer(new ClosingStream(port, () => { }), HciSettings.Default, null);
        var reports = 0;
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(
            _ => { },
            _ =>
            {
                Interlocked.Increment(ref reports);
                reported.TrySetResult();
            },
            Token
        );
        transport.Enqueue(new HciCommandPacket<HciResetCommand>(default));
        await port.Written.WaitAsync(Watchdog, Token);

        port.BreakReading();
        await reported.Task.WaitAsync(Watchdog, Token);
        // The sending loop has handled its failure when this returns, so the disposal cannot hide a second report
        port.BreakWriting();

        reports.ShouldBe(1);
        await transport.DisposeAsync();
    }

    [Fact]
    public async Task APacketThatArrivesAfterSendingFailed_DoesNotReachTheHost()
    {
        var port = new LateAnswerPort();
        var transport = new H4TransportLayer(port, HciSettings.Default, null);
        var packets = 0;
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(
            _ => Interlocked.Increment(ref packets),
            exception => failed.TrySetResult(exception),
            Token
        );

        transport.Enqueue(new HciCommandPacket<HciResetCommand>(default));
        (await failed.Task.WaitAsync(Watchdog, Token)).ShouldBeOfType<IOException>();
        await port.Handled.WaitAsync(Watchdog, Token);

        packets.ShouldBe(0);
        await transport.DisposeAsync();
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

    [Fact]
    public async Task ATransportDisposedBeforeItStarted_ClosesItsStream_AndDoesNotStart()
    {
        var closes = 0;
        var transport = new H4TransportLayer(
            new ClosingStream(new SilentPort(), () => closes++),
            HciSettings.Default,
            null
        );

        await transport.DisposeAsync();

        closes.ShouldBe(1);
        await Should.ThrowAsync<ObjectDisposedException>(async () =>
            await transport.InitializeAsync(_ => { }, _ => { }, Token)
        );
    }

    [Fact]
    public async Task ACancelledStart_IsRefused()
    {
        await using var transport = new H4TransportLayer(
            new ClosingStream(new MemoryStream(), () => { }),
            HciSettings.Default,
            null
        );

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await transport.InitializeAsync(_ => { }, _ => { }, new CancellationToken(canceled: true))
        );
    }

    [Fact]
    public async Task APacketThatCannotBeEncoded_IsRefused_AndReturnsItsArrayOnce()
    {
        using var loggerFactory = new RecordingLoggerFactory();
        await using var transport = new H4TransportLayer(
            new ClosingStream(new MemoryStream(), () => { }),
            HciSettings.Default,
            loggerFactory.CreateLogger<H4TransportLayer>()
        );

        ShouldReturnItsArrayOnce(() => Should.Throw<HciException>(() => transport.Enqueue(new Packet(() => false))));

        loggerFactory.Entries.ShouldHaveSingleItem().EventId.Name.ShouldBe("PacketSendingErrorEncoding");
    }

    [Fact]
    public async Task APacketWhoseEncoderThrows_IsRefused_AndReturnsItsArrayOnce()
    {
        await using var transport = new H4TransportLayer(
            new ClosingStream(new MemoryStream(), () => { }),
            HciSettings.Default,
            null
        );
        var packet = new Packet(() => throw new FormatException("The packet has a bug"));

        ShouldReturnItsArrayOnce(() => Should.Throw<FormatException>(() => transport.Enqueue(packet)));
    }

    [Fact]
    public async Task APacketAfterTheTransportFailed_IsRefused_AndReturnsItsArrayOnce()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var transport = new H4TransportLayer(
            new ClosingStream(new MemoryStream(), () => closed.TrySetResult()),
            HciSettings.Default,
            null
        );
        await StartAndFailAsync(transport);
        await closed.Task.WaitAsync(Watchdog, Token);

        ShouldReturnItsArrayOnce(() => Should.Throw<HciException>(() => transport.Enqueue(new Packet(() => true))));
    }

    [Fact]
    public async Task APacketThatIsEncodedWhileTheDisposalStarts_IsRefused_AndReturnsItsArrayOnce()
    {
        var port = new SilentPort();
        var transport = new H4TransportLayer(new ClosingStream(port, () => { }), HciSettings.Default, null);
        await transport.InitializeAsync(_ => { }, _ => { }, Token);
        await port.Reading.WaitAsync(Watchdog, Token);
        Task disposal = Task.CompletedTask;
        // The disposal waits for the port, so it cannot be over before the packet is encoded
        var packet = new Packet(() =>
        {
            disposal = transport.DisposeAsync().AsTask();
            return true;
        });

        ShouldReturnItsArrayOnce(() => Should.Throw<HciException>(() => transport.Enqueue(packet)));

        port.Break();
        await disposal.WaitAsync(Watchdog, Token);
    }

    /// <summary> Relies on the pool handing out the array this thread returned last </summary>
    private static void ShouldReturnItsArrayOnce(Action enqueue)
    {
        byte[] pooled = ArrayPool<byte>.Shared.Rent(Packet.Length);
        ArrayPool<byte>.Shared.Return(pooled);

        enqueue();

        byte[] first = ArrayPool<byte>.Shared.Rent(Packet.Length);
        // An array that was returned twice would be handed out twice
        byte[] second = ArrayPool<byte>.Shared.Rent(Packet.Length);
        first.ShouldBeSameAs(pooled);
        second.ShouldNotBeSameAs(pooled);
        ArrayPool<byte>.Shared.Return(first);
        ArrayPool<byte>.Shared.Return(second);
    }

    private static async Task<Exception> StartAndFailAsync(H4TransportLayer transport)
    {
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => { }, exception => failed.TrySetResult(exception), Token);
        return await failed.Task.WaitAsync(Watchdog, Token);
    }

    /// <summary> Fails to close, so only the token of the read ends it </summary>
    private sealed class UnclosableStream : MemoryStream
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _readToken;
        private bool _isDisposed;

        public Task Reading => _reading.Task;

        public bool IsReadCancelled => _readToken.IsCancellationRequested;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            _readToken = cancellationToken;
            _reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override ValueTask DisposeAsync()
        {
            // The test disposes it too
            if (_isDisposed)
                return ValueTask.CompletedTask;
            _isDisposed = true;
            return ValueTask.FromException(new IOException("The port does not close"));
        }
    }

    /// <summary> Fails every write, and delivers a packet while it is closed. It is closed once that packet was handled </summary>
    private sealed class LateAnswerPort : MemoryStream
    {
        private readonly TaskCompletionSource _closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _isDelivered;

        /// <summary> Completes with the read after the one that delivered the packet </summary>
        public Task Handled => _handled.Task;

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromException(new IOException("The port is gone"));

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await _closing.Task;
            if (_isDelivered)
            {
                _handled.TrySetResult();
                return 0;
            }
            _isDelivered = true;
            byte[] packet = [0x04, 0x10, 0x00];
            packet.CopyTo(buffer);
            return packet.Length;
        }

        public override async ValueTask DisposeAsync()
        {
            _closing.TrySetResult();
            await _handled.Task;
            await base.DisposeAsync();
        }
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
