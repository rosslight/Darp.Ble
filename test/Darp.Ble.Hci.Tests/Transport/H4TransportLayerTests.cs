using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Transport;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Hci.Tests.Transport;

/// <summary> A failure of the transport, which its host has to learn about: nothing else tells that no answer will come </summary>
public sealed class H4TransportLayerTests
{
    private const string H4TransportWithError = nameof(H4TransportWithError);
    private const string PacketReceivingUnknownPacket = nameof(PacketReceivingUnknownPacket);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(new byte[] { }, H4TransportWithError, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 0xFF, 0x01 }, H4TransportWithError, typeof(InvalidH4PacketTypeException))]
    [InlineData(new byte[] { 0xFF, 0x01 }, PacketReceivingUnknownPacket, typeof(InvalidH4PacketTypeException))]
    public async Task AFailure_ReachesTheHostAndClosesThePort_WhenTheLoggerThrows(
        byte[] received,
        string failingEvent,
        Type cause
    )
    {
        using RecordingLoggerFactory loggerFactory = FailingLogger(failingEvent);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var transport = new H4TransportLayer(
            () => new MemoryStream(received),
            () => closed.TrySetResult(),
            loggerFactory.CreateLogger<H4TransportLayer>()
        );

        Exception failure = await StartAndFailAsync(transport);
        await closed.Task.WaitAsync(Watchdog, Token);

        failure.ShouldBeOfType(cause);
    }

    [Fact]
    public async Task AFailure_ReachesTheHost_WhenClosingThePortHangs()
    {
        using var closes = new ManualResetEventSlim();
        await using var transport = new H4TransportLayer(
            () => new MemoryStream([]),
            () => closes.Wait(3 * Watchdog, Token),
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
        var transport = new H4TransportLayer(() => port, () => closes.Wait(3 * Watchdog, Token), null);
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
        await Should.ThrowAsync<HciException>(() => waiting.WaitAsync(Watchdog, Token));
        closes.Set();
        await disposal.WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task AFailureOfBothReadingAndSending_IsReportedOnce()
    {
        var port = new SilentPort();
        var transport = new H4TransportLayer(() => port, () => { }, null);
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
    public async Task ADisposal_IsNotReportedAsAFailure()
    {
        var port = new SilentPort();
        var transport = new H4TransportLayer(() => port, port.Break, null);
        var reports = 0;
        await transport.InitializeAsync(_ => { }, _ => Interlocked.Increment(ref reports), Token);
        await port.Reading.WaitAsync(Watchdog, Token);

        await transport.DisposeAsync();

        reports.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASerialPortWhoseDeviceGoesAway_IsReported(bool loggerThrows)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no pseudo terminals that are serial ports");
        using RecordingLoggerFactory loggerFactory = loggerThrows
            ? FailingLogger(H4TransportWithError)
            : new RecordingLoggerFactory();
        using var terminal = new PseudoTerminal();
        await using var transport = new H4TransportLayer(
            terminal.PortName,
            loggerFactory.CreateLogger<H4TransportLayer>()
        );
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => received.TrySetResult(), _ => failed.TrySetResult(), Token);
        terminal.Write([0x04, 0x10, 0x00]);
        await received.Task.WaitAsync(Watchdog, Token);

        terminal.Dispose();

        await failed.Task.WaitAsync(Watchdog, Token);
    }

    /// <summary> Throws when the transport logs the event </summary>
    private static RecordingLoggerFactory FailingLogger(string failingEvent) =>
        new(onLog: entry =>
        {
            if (string.Equals(entry.EventId.Name, failingEvent, StringComparison.Ordinal))
                throw new InvalidOperationException("Logging failed");
        });

    private static async Task<Exception> StartAndFailAsync(H4TransportLayer transport)
    {
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await transport.InitializeAsync(_ => { }, exception => failed.TrySetResult(exception), Token);
        return await failed.Task.WaitAsync(Watchdog, Token);
    }
}
