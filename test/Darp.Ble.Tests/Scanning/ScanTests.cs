using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Tests.Scanning;

/// <summary> How scans share the radio and how their queues behave, at the driver boundary </summary>
public sealed class ScanTests
{
    private static readonly BleScanParameters Active = new() { ScanType = ScanType.Active };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly TestObserverDriver _driver = new();

    [Fact]
    public async Task TwoScans_EachGetEveryReport_AndShareOneRadioScan()
    {
        await using BleAdapter adapter = await OpenAsync();
        ScanSession first = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        ScanSession second = await StartScanAsync(adapter.Observer.ScanAsync(Token), skipWarmUpOf: first);

        _driver.Report(Adv(1), Adv(2));

        (await first.TakeAsync(2)).ShouldBe([Adv(1), Adv(2)]);
        (await second.TakeAsync(2)).ShouldBe([Adv(1), Adv(2)]);
        _driver.Starts.Count.ShouldBe(1);
        await first.DisposeAsync();
        _driver.StopCount.ShouldBe(0);
        await second.DisposeAsync();
        _driver.StopCount.ShouldBe(1);
    }

    [Fact]
    public async Task FailMode_EndsOnlyThatScan_AfterItsQueuedReports()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession failing = await StartScanAsync(
            adapter.Observer.ScanAsync(new QueueOptions(2, QueueFullMode.Fail), Token)
        );
        await using ScanSession other = await StartScanAsync(adapter.Observer.ScanAsync(Token), skipWarmUpOf: failing);

        _driver.Report(Adv(1), Adv(2), Adv(3));

        (await failing.TakeAsync(2)).ShouldBe([Adv(1), Adv(2)]);
        BleQueueOverflowException exception = await Should.ThrowAsync<BleQueueOverflowException>(failing.MoveNextAsync);
        exception.Capacity.ShouldBe(2);
        (await other.TakeAsync(3)).ShouldBe([Adv(1), Adv(2), Adv(3)]);
        _driver.IsScanning.ShouldBeTrue();
    }

    [Theory]
    [InlineData(QueueFullMode.DropOldest, new byte[] { 2, 3 })]
    [InlineData(QueueFullMode.DropNewest, new byte[] { 1, 2 })]
    public async Task DropModes_KeepTheirEndOfTheQueue(QueueFullMode mode, byte[] kept)
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(
            adapter.Observer.ScanAsync(new QueueOptions(2, mode), Token)
        );

        _driver.Report(Adv(1), Adv(2), Adv(3));

        (await scan.TakeAsync(2)).ShouldBe(kept.Select(Adv).ToArray());
    }

    [Fact]
    public async Task AConfiguredQueue_IsUsedByScansThatDoNotBringTheirOwn()
    {
        await using BleAdapter adapter = await OpenAsync(configureQueues: queues =>
        {
            // What the README promises to scans of an app that configures nothing
            (queues.Advertisements.Capacity, queues.Advertisements.FullMode).ShouldBe(
                (10_000, QueueFullMode.DropOldest)
            );
            queues.Advertisements = new QueueOptions(2, QueueFullMode.DropOldest);
        });
        await using ScanSession configured = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        await using ScanSession own = await StartScanAsync(
            adapter.Observer.ScanAsync(new QueueOptions(3, QueueFullMode.DropNewest), Token),
            skipWarmUpOf: configured
        );

        _driver.Report(Adv(1), Adv(2), Adv(3), Adv(4));

        (await configured.TakeAsync(2)).ShouldBe([Adv(3), Adv(4)]);
        (await own.TakeAsync(3)).ShouldBe([Adv(1), Adv(2), Adv(3)]);
    }

    [Fact]
    public async Task ARadioThatFails_EndsEveryScanAfterItsQueuedReports_AndIsLoggedOnce()
    {
        using var logs = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(logs);
        ScanSession first = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        ScanSession second = await StartScanAsync(adapter.Observer.ScanAsync(Token), skipWarmUpOf: first);
        var failure = new BleException("Controller reset");

        _driver.Report(Adv(1));
        _driver.Fail(failure);

        foreach (ScanSession scan in new[] { first, second })
        {
            (await scan.TakeAsync(1)).ShouldBe([Adv(1)]);
            (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
            await scan.DisposeAsync();
        }
        logs.Entries.Single(entry => entry.EventId.Id == 1103).Exception.ShouldBeSameAs(failure);
        _driver.StopCount.ShouldBe(0); // the radio stopped by itself
        await using ScanSession next = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        _driver.Starts.Count.ShouldBe(2);
        _driver.StopCount.ShouldBe(1); // stopping is safe after a failure, so it comes first
    }

    [Fact]
    public async Task ARadioThatCannotStart_FailsTheScan_AndTheNextOneTriesAgain()
    {
        await using BleAdapter adapter = await OpenAsync();
        var failure = new BleException("No radio");
        _driver.StartFailure = failure;

        BleException thrown = await Should.ThrowAsync<BleException>(() =>
            adapter.Observer.ScanAsync(Token).FirstAsync(Token).AsTask()
        );

        thrown.ShouldBeSameAs(failure);
        _driver.StartFailure = null;
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        _driver.Starts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARadioThatDoesNotStop_LeavesTheExceptionOfTheLoop_AndTheNextScanStopsItFirst()
    {
        using var logs = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(logs);
        var stopFailure = new BleException("Stop rejected");
        _driver.StopFailure = stopFailure;

        await Should.ThrowAsync<FormatException>(async () =>
        {
            await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
            throw new FormatException("The app failed");
        });

        logs.Entries.Single(entry => entry.Level is LogLevel.Warning).Exception.ShouldBeSameAs(stopFailure);
        _driver.StopFailure = null;
        await using ScanSession next = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        _driver.StopCount.ShouldBe(2);
        _driver.Starts.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CancellingAScan_EndsIt_WhetherItWaitsOrHasReportsQueued()
    {
        await using BleAdapter adapter = await OpenAsync();
        using var cancellation = new CancellationTokenSource();
        ScanSession waiting = await StartScanAsync(adapter.Observer.ScanAsync(cancellation.Token));
        ScanSession behind = await StartScanAsync(
            adapter.Observer.ScanAsync(cancellation.Token),
            skipWarmUpOf: waiting
        );
        _driver.Report(Adv(1), Adv(2));
        await waiting.TakeAsync(2);
        Task<bool> next = waiting.MoveNextAsync();

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(next);
        await Should.ThrowAsync<OperationCanceledException>(behind.MoveNextAsync);
        await waiting.DisposeAsync();
        await behind.DisposeAsync();
        _driver.StopCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConfigureAsync_WhileScanning_RestartsTheRadio_AndTheScanGoesOn()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        var oldRun = _driver.Sink;

        await adapter.Observer.ConfigureAsync(Active, Token);
        // Too late to matter
        oldRun.OnReport(Adv(2));
        oldRun.OnFailed(new BleException("Old run failed"));
        _driver.Report(Adv(1));

        (await scan.TakeAsync(1)).ShouldBe([Adv(1)]);
        _driver.Starts.ShouldBe([new BleScanParameters(), Active]);
        _driver.StopCount.ShouldBe(1);
        adapter.Observer.Parameters.ShouldBe(Active);
    }

    [Fact]
    public async Task ConfigureAsync_WhenTheRestartFails_EndsTheScans_AndTheNextOneHasTheEarlierSettings()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        var failure = new BleException("Start rejected");
        _driver.StartFailure = failure;

        await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(Active, Token));

        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
        adapter.Observer.Parameters.ShouldBe(new BleScanParameters());
        _driver.StartFailure = null;
        await using ScanSession next = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        _driver.Starts.ShouldBe([new BleScanParameters(), new BleScanParameters()]);
        // For the change only: a start that failed left the radio off
        _driver.StopCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConfigureAsync_WithAWindowLongerThanTheInterval_Throws()
    {
        await using BleAdapter adapter = await OpenAsync();
        var parameters = new BleScanParameters
        {
            ScanInterval = TimeSpan.FromMilliseconds(50),
            ScanWindow = TimeSpan.FromMilliseconds(100),
        };

        await Should.ThrowAsync<ArgumentException>(() => adapter.Observer.ConfigureAsync(parameters, Token));
    }

    [Fact]
    public async Task DisposingTheAdapter_EndsItsScansAndStopsTheRadio()
    {
        BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await scan.MoveNextAsync()).ShouldBeFalse();
        _driver.StopCount.ShouldBe(1);
        await Should.ThrowAsync<ObjectDisposedException>(() =>
            adapter.Observer.ScanAsync(Token).FirstAsync(Token).AsTask()
        );
    }

    private async Task<BleAdapter> OpenAsync(
        ILoggerFactory? loggerFactory = null,
        Action<BleQueueDefaults>? configureQueues = null
    )
    {
        var manager = new BleManager(
            builder =>
                builder
                    .AddBackend(new TestBackend(new TestAdapterDriver { Observer = _driver }))
                    .ConfigureQueues(configureQueues ?? (_ => { })),
            loggerFactory
        );
        return await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
    }

    /// <summary> Starts a scan; the warm-up report also reaches a scan that already runs, which reads it here </summary>
    private async Task<ScanSession> StartScanAsync(
        IAsyncEnumerable<IGapAdvertisement> scan,
        ScanSession? skipWarmUpOf = null
    )
    {
        ScanSession session = await ScanSession.StartAsync(scan, _driver, Adv(0));
        if (skipWarmUpOf is not null)
            await skipWarmUpOf.TakeAsync(1);
        return session;
    }

    private static IGapAdvertisement Adv(byte number) => TestAdvertisements.Get(number);
}
