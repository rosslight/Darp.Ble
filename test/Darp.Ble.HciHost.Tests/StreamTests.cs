using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Transport;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the app gets from an adapter on a stream it opens itself </summary>
public sealed class StreamTests
{
    private const int H4StreamCloseFailed = 2014;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAdapter_OpensAgain_AfterItWasClosed_LostItsController_OrFailedToOpen()
    {
        var closed = new ControllerStream();
        var lost = new ControllerStream();
        var refusing = new ControllerStream();
        refusing.End();
        var last = new ControllerStream();
        var streams = new Queue<ControllerStream>([closed, lost, refusing, last]);
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromResult<Stream>(streams.Dequeue()));

        await (await info.OpenAsync(Token)).DisposeAsync();
        BleAdapter second = await info.OpenAsync(Token);
        lost.End();
        await second.DisposeAsync();
        await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));
        await (await info.OpenAsync(Token)).DisposeAsync();

        new[] { closed, lost, refusing, last }.ShouldAllBe(stream => stream.CloseCount == 1);
    }

    [Fact]
    public async Task ABleOpenExceptionOfTheApp_ReachesTheCallerAsItIs()
    {
        var failure = new BleOpenException(BleOpenErrorKind.MissingPermission, "Not allowed", false, null, null);
        BleAdapterInfo info = await AdapterAsync(_ => throw failure);

        (await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token))).ShouldBeSameAs(failure);
    }

    /// <summary> Whether another try makes sense is only known for some exceptions; a function that knows more throws a <see cref="BleOpenException"/> </summary>
    public static TheoryData<Exception, bool> OtherFailures =>
        new()
        {
            { new SocketException((int)SocketError.ConnectionRefused), false },
            { new IOException("The connection broke"), true },
            { new InvalidOperationException("Not connected", new TimeoutException()), true },
        };

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task AnotherExceptionOfTheApp_IsTheCauseOfNotAvailable(Exception failure, bool isTransient)
    {
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromException<Stream>(failure));

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));

        exception.Kind.ShouldBe(BleOpenErrorKind.NotAvailable);
        exception.IsTransient.ShouldBe(isTransient);
        exception.InnerException.ShouldBeSameAs(failure);
    }

    /// <summary> A process that ended without closing leaves it behind; nothing but the next try tells that it is gone </summary>
    [Fact]
    public async Task TheRestOfAPacketFromAnEarlierSession_FailsTheOpening_AndIsTransient()
    {
        var stream = new ControllerStream();
        stream.Push(0x20, 0x07, 0x00, 0x03);
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromResult<Stream>(stream));

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));

        exception.GetBaseException().ShouldBeOfType<InvalidH4PacketTypeException>();
        exception.IsTransient.ShouldBeTrue();
    }

    /// <summary> A single byte too many, and the rest is a report with the address of a peer. The exception holds all of it </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task BytesThatAreNoPacket_ReachLogsAndSpansOnlyWithAddresses(bool isOpen, bool includeAddresses)
    {
        byte[] bytes = Convert.FromHexString(
            "FF043E220D011000016655443322110100FF7FB40000FF0000000000000807FF4C00ABCD9137"
        );
        var spans = new ConcurrentQueue<Activity>();
        // Tells the spans of this test from those of others that run at the same time
        using Activity root = new Activity("Test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Darp.Ble", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                if (span.TraceId == root.TraceId && span.Status is ActivityStatusCode.Error)
                    spans.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var logger = new RecordingLoggerFactory();
        var stream = new ControllerStream(closingFailure: new IOException("Does not close"));
        var manager = new BleManager(
            builder =>
                builder
                    .ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
                    .AddHciHost(_ => ValueTask.FromResult<Stream>(stream)),
            logger
        );
        BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();

        Exception? failure;
        if (isOpen)
        {
            await using BleAdapter adapter = await info.OpenAsync(Token);
            await adapter.Broadcaster.StartAdvertisingAsync(
                AdvertisingData.Empty,
                TimeSpan.FromMilliseconds(100),
                cancellationToken: Token
            );
            await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
                .Observer.ScanAsync(Token)
                .GetAsyncEnumerator(Token);
            Task<bool> next = scan.MoveNextAsync().AsTask();
            await Watchdog.UntilAsync(() => logger.Entries.Any(entry => entry.EventId.Name is "ScanStarted"));
            stream.Push(bytes);
            await Should.ThrowAsync<BleException>(next.WithWatchdog());
            failure = await adapter.Closed.WithWatchdog();
        }
        else
        {
            stream.Push(bytes);
            failure = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));
        }

        int[] events = isOpen ? [1103, 1203, 2001, H4StreamCloseFailed, 2107] : [1002, 2001, H4StreamCloseFailed];
        RecordingLoggerFactory.Entry[] Logged() =>
            [.. logger.Entries.Where(entry => events.Contains(entry.EventId.Id))];
        await Watchdog.UntilAsync(() => Logged().Length == events.Length);
        Logged().ShouldAllBe(entry => entry.Exception != null == includeAddresses);
        Logged()
            .ShouldContain(entry =>
                entry.Message.Contains(
                    includeAddresses ? "Received invalid packet type" : "exception InvalidH4PacketTypeException.",
                    StringComparison.Ordinal
                )
            );
        // The app gets the cause either way
        failure.ShouldNotBeNull().GetBaseException().ShouldBeOfType<InvalidH4PacketTypeException>();
        spans.ShouldNotBeEmpty();
        if (includeAddresses)
            return;
        logger.Entries.ShouldAllBe(entry => entry.Exception == null);
        spans.ShouldAllBe(span => !span.Events.Any());
        spans.ShouldAllBe(span =>
            span.StatusDescription != null && span.StatusDescription.EndsWith("Exception", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task CancellingWhileTheAppConnects_EndsTheOpeningAsCancelled()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        BleAdapterInfo info = await AdapterAsync(async token =>
        {
            using var own = CancellationTokenSource.CreateLinkedTokenSource(token);
            await source.CancelAsync();
            await Task.Delay(Timeout.Infinite, own.Token);
            return Stream.Null;
        });

        (
            await Should.ThrowAsync<OperationCanceledException>(() => info.OpenAsync(source.Token))
        ).CancellationToken.ShouldBe(source.Token);
    }

    [Fact]
    public async Task ALoggerThatCannotBeCreated_LeavesNoStreamOpen()
    {
        foreach (string category in (string[])["H4TransportLayer", "HciHost"])
        {
            var stream = new ControllerStream();
            var opened = 0;
            var manager = new BleManager(
                builder =>
                    builder.AddHciHost(_ =>
                    {
                        opened++;
                        return ValueTask.FromResult<Stream>(stream);
                    }),
                new RefusingLoggerFactory(category)
            );
            BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();

            await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));

            stream.CloseCount.ShouldBe(opened, category);
        }
    }

    [Fact]
    public async Task ACallbackOnTheTokenThatThrows_DoesNotHoldUpTheFailure()
    {
        var stream = new ControllerStream(token => token.Register(() => throw new InvalidOperationException()));
        stream.End();
        using var logger = new RecordingLoggerFactory();
        // The setup would wait this long if it did not learn of the failure
        BleAdapterInfo info = await AdapterAsync(
            _ => ValueTask.FromResult<Stream>(stream),
            options => options.CommandTimeout = TimeSpan.FromMinutes(1),
            logger
        );

        await Should
            .ThrowAsync<BleOpenException>(() => info.OpenAsync(Token))
            .WaitAsync(TimeSpan.FromSeconds(10), Token);

        stream.CloseCount.ShouldBe(1);
        logger.Entries.ShouldContain(entry => entry.EventId.Id == H4StreamCloseFailed);
    }

    [Fact]
    public async Task AStreamThatFailsToClose_CountsAsClosed_AndIsLogged()
    {
        var failure = new IOException("Does not close");
        var stream = new ControllerStream(closingFailure: failure);
        using var logger = new RecordingLoggerFactory();
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromResult<Stream>(stream), loggerFactory: logger);

        await (await info.OpenAsync(Token)).DisposeAsync();

        stream.CloseCount.ShouldBe(1);
        logger.Entries.Single(entry => entry.EventId.Id == H4StreamCloseFailed).Exception.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task AClockWhoseTimersDoNotStop_LeavesNoStreamOpen()
    {
        var stream = new ControllerStream();
        var time = new UnstoppableTimeProvider();
        BleAdapterInfo info = await AdapterAsync(_ => ValueTask.FromResult<Stream>(stream), time: time);
        BleAdapter adapter = await info.OpenAsync(Token);

        time.IsStuck = true;
        await adapter.DisposeAsync();

        time.HasThrown.ShouldBeTrue();
        stream.CloseCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Timeout.Infinite)]
    // More than 30 days, which the timers of the waits for a command could not take
    [InlineData(30L * 24 * 60 * 60 * 1000 + 1)]
    public void ACommandTimeoutOutOfRange_IsRefused(long milliseconds)
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(milliseconds);
        Action<BleManagerBuilder>[] registrations =
        [
            builder => builder.AddHciHost(_ => new(Stream.Null), options => options.CommandTimeout = timeout),
            builder => builder.AddSerialHciHost("COM3", options => options.CommandTimeout = timeout),
            builder => builder.AddSerialHciHost(options => options.CommandTimeout = timeout),
        ];

        foreach (Action<BleManagerBuilder> register in registrations)
            Should.Throw<ArgumentOutOfRangeException>(() => new BleManager(register));
    }

    private static async Task<BleAdapterInfo> AdapterAsync(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        Action<HciHostOptions>? configure = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? time = null
    )
    {
        var manager = new BleManager(builder => builder.AddHciHost(openStream, configure), loggerFactory, time);
        return (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
    }

    /// <summary> Its timers throw when they are disposed, once it is stuck </summary>
    private sealed class UnstoppableTimeProvider : FakeTimeProvider
    {
        public bool IsStuck { get; set; }

        public bool HasThrown { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new UnstoppableTimer(this, base.CreateTimer(callback, state, dueTime, period));

        private sealed class UnstoppableTimer(UnstoppableTimeProvider clock, ITimer timer) : ITimer
        {
            private readonly UnstoppableTimeProvider _clock = clock;
            private readonly ITimer _timer = timer;

            public bool Change(TimeSpan dueTime, TimeSpan period) => _timer.Change(dueTime, period);

            public void Dispose()
            {
                _timer.Dispose();
                if (!_clock.IsStuck)
                    return;
                _clock.HasThrown = true;
                throw new InvalidOperationException("The timer does not stop");
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RefusingLoggerFactory(string category) : ILoggerFactory
    {
        private readonly string _category = category;

        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith(_category, StringComparison.Ordinal)
                ? throw new InvalidOperationException(categoryName)
                : NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}
