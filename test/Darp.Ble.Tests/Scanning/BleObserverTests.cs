using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Tests.Scanning;

/// <summary> How scans share the radio and how their queues behave, at the driver boundary </summary>
public sealed class BleObserverTests
{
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
        ScanSession failing = await StartScanAsync(
            adapter.Observer.ScanAsync(new QueueOptions(2, QueueFullMode.Fail), Token)
        );
        ScanSession other = await StartScanAsync(adapter.Observer.ScanAsync(Token), skipWarmUpOf: failing);

        _driver.Report(Adv(1), Adv(2), Adv(3));

        (await failing.TakeAsync(2)).ShouldBe([Adv(1), Adv(2)]);
        BleQueueOverflowException exception = await Should.ThrowAsync<BleQueueOverflowException>(failing.MoveNextAsync);
        exception.Capacity.ShouldBe(2);
        (await other.TakeAsync(3)).ShouldBe([Adv(1), Adv(2), Adv(3)]);
        adapter.Observer.DroppedAdvertisementCount.ShouldBe(1);
        _driver.IsScanning.ShouldBeTrue();
        await failing.DisposeAsync();
        await other.DisposeAsync();
    }

    [Theory]
    [InlineData(QueueFullMode.DropOldest, new byte[] { 2, 3 })]
    [InlineData(QueueFullMode.DropNewest, new byte[] { 1, 2 })]
    public async Task DropModes_KeepTheirEndOfTheQueue_AndCountTheDrops(QueueFullMode mode, byte[] kept)
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(
            adapter.Observer.ScanAsync(new QueueOptions(2, mode), Token)
        );

        _driver.Report(Adv(1), Adv(2), Adv(3));

        (await scan.TakeAsync(2)).ShouldBe(kept.Select(Adv).ToArray());
        adapter.Observer.DroppedAdvertisementCount.ShouldBe(1);
    }

    [Fact]
    public async Task UnboundedQueue_KeepsEveryReport()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(QueueOptions.Unbounded, Token));
        IGapAdvertisement[] reports = [.. Enumerable.Range(1, 200).Select(n => Adv((byte)n))];

        _driver.Report(reports);

        (await scan.TakeAsync(200)).ShouldBe(reports);
        adapter.Observer.DroppedAdvertisementCount.ShouldBe(0);
    }

    [Fact]
    public async Task RadioFailure_DeliversTheQueuedReportsFirst_ThenTheError()
    {
        await using BleAdapter adapter = await OpenAsync();
        ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        var failure = new BleException("Controller reset");

        _driver.Report(Adv(1));
        _driver.Fail(failure);

        (await scan.TakeAsync(1)).ShouldBe([Adv(1)]);
        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
        await scan.DisposeAsync();
        _driver.StopCount.ShouldBe(0); // the radio stopped by itself
        await using ScanSession next = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        _driver.Starts.Count.ShouldBe(2);
        _driver.StopCount.ShouldBe(1); // stopping is safe after a failure, so it comes first
    }

    [Fact]
    public async Task ConfigureAsync_WhenStoppingTheOldRunFails_EndsTheScans_AndDisposalStopsAgain()
    {
        BleAdapter adapter = await OpenAsync();
        ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        var failure = new BleException("Stop rejected");
        _driver.StopFailure = failure;

        (
            await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(new BleScanParameters(), Token))
        ).ShouldBeSameAs(failure);

        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
        await scan.DisposeAsync();
        _driver.StopFailure = null;
        await adapter.DisposeAsync();
        // The change, going on with the earlier settings, and disposal
        _driver.StopCount.ShouldBe(3);
        _driver.IsScanning.ShouldBeFalse();
    }

    [Fact]
    public async Task ConfigureAsync_WhenTheOldRunFailsDuringTheStop_DoesNotRestartTheRadio()
    {
        await using BleAdapter adapter = await OpenAsync();
        ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        _driver.HoldStop = new TaskCompletionSource();
        var failure = new BleException("Controller reset");
        Task configuring = adapter.Observer.ConfigureAsync(new BleScanParameters(), Token);

        _driver.Fail(failure);
        _driver.HoldStop.SetResult();
        await configuring;

        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
        await scan.DisposeAsync();
        _driver.Starts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ConfigureAsync_WhenTheRestartFails_EndsTheScans()
    {
        await using BleAdapter adapter = await OpenAsync();
        ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        var failure = new BleException("Start rejected");
        _driver.StartFailure = failure;

        await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(new BleScanParameters(), Token));

        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
        await scan.DisposeAsync();
    }

    [Fact]
    public async Task ConfigureAsync_WithSettingsTheRadioDoesNotTake_Throws_AndTheScansGoOnWithTheEarlierOnes()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory);
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        BleScanParameters earlier = adapter.Observer.Parameters;
        _driver.RefusedSettings = Refused;

        await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(Refused, Token));

        adapter.Observer.Parameters.ShouldBe(earlier);
        _driver.Starts.ShouldBe([earlier, earlier]);
        await using ScanSession later = await StartScanAsync(adapter.Observer.ScanAsync(Token), skipWarmUpOf: scan);
        _driver.Report(Adv(1));
        (await scan.TakeAsync(1)).ShouldBe([Adv(1)]);
        (await later.TakeAsync(1)).ShouldBe([Adv(1)]);
        loggerFactory.Entries.Count(entry => entry.EventId.Id == 1106).ShouldBe(1);
    }

    [Fact]
    public async Task ConfigureAsync_WhenOnlyTheFirstStopFails_Throws_AndTheScansGoOn()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        BleScanParameters earlier = adapter.Observer.Parameters;
        _driver.StopFailure = new BleException("Stop rejected");
        _driver.StopsFailOnce = true;

        await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(Refused, Token));

        adapter.Observer.Parameters.ShouldBe(earlier);
        _driver.Report(Adv(1));
        (await scan.TakeAsync(1)).ShouldBe([Adv(1)]);
    }

    [Fact]
    public async Task ScanAsync_WhenCancelledWithReportsQueued_StopsBeforeTheNextReport()
    {
        await using BleAdapter adapter = await OpenAsync();
        using var cancellation = new CancellationTokenSource();
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(cancellation.Token));
        _driver.Report(Adv(1), Adv(2), Adv(3));
        await scan.TakeAsync(1);

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(scan.MoveNextAsync);
    }

    [Fact]
    public async Task ConfigureAsync_WhileScanning_RestartsTheRadioScan_AndIgnoresTheOldRun()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory);
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
        var oldRun = _driver.Sink;
        var parameters = new BleScanParameters
        {
            ScanType = ScanType.Active,
            ScanWindow = TimeSpan.FromMilliseconds(30),
        };

        await adapter.Observer.ConfigureAsync(parameters, Token);
        oldRun.OnReport(Adv(1));
        oldRun.OnFailed(new BleException("Old run failed"));
        _driver.Report(Adv(2));

        (await scan.TakeAsync(1)).ShouldBe([Adv(2)]);
        _driver.Starts[^1].ShouldBe(parameters);
        _driver.StopCount.ShouldBe(1);
        adapter.Observer.Parameters.ShouldBe(parameters);
        loggerFactory.Entries.ShouldContain(entry => entry.EventId.Id == 1102 && entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ConfigureAsync_WhileNotScanning_AppliesToTheNextScan()
    {
        await using BleAdapter adapter = await OpenAsync();
        var parameters = new BleScanParameters { ScanType = ScanType.Active };

        await adapter.Observer.ConfigureAsync(parameters, Token);
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));

        _driver.Starts.ShouldBe([parameters]);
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
    public async Task ScanAsync_WhenTheRadioCannotStart_Throws_AndTheNextScanTriesAgain()
    {
        await using BleAdapter adapter = await OpenAsync();
        var failure = new BleException("No radio");
        _driver.StartFailure = failure;

        (
            await Should.ThrowAsync<BleException>(() => adapter.Observer.ScanAsync(Token).FirstAsync(Token).AsTask())
        ).ShouldBeSameAs(failure);
        _driver.StartFailure = null;
        await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));

        _driver.Starts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ScanAsync_WhenCancelled_EndsTheScanAndStopsTheRadio()
    {
        await using BleAdapter adapter = await OpenAsync();
        using var cancellation = new CancellationTokenSource();
        IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(cancellation.Token)
            .GetAsyncEnumerator(Token);
        ValueTask<bool> next = scan.MoveNextAsync();

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(next.AsTask());
        await scan.DisposeAsync();
        _driver.StopCount.ShouldBe(1);
    }

    [Fact]
    public async Task ARadioThatDoesNotStop_LeavesTheExceptionOfTheLoop_AndTheNextScanStopsItFirst()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory);
        var stopFailure = new BleException("Stop rejected");
        _driver.StopFailure = stopFailure;

        FormatException exception = await Should.ThrowAsync<FormatException>(async () =>
        {
            await using ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));
            throw new FormatException("The app failed");
        });
        _driver.StopFailure = null;
        await using ScanSession next = await StartScanAsync(adapter.Observer.ScanAsync(Token));

        exception.Message.ShouldBe("The app failed");
        loggerFactory.Entries.Single(entry => entry.Level is LogLevel.Warning).Exception.ShouldBeSameAs(stopFailure);
        _driver.StopCount.ShouldBe(2);
        _driver.Starts.Count.ShouldBe(2);
    }

    [Fact]
    public async Task DisposingTheAdapter_EndsItsScansAndStopsTheRadio()
    {
        BleAdapter adapter = await OpenAsync();
        ScanSession scan = await StartScanAsync(adapter.Observer.ScanAsync(Token));

        await adapter.DisposeAsync();

        (await scan.MoveNextAsync()).ShouldBeFalse();
        await scan.DisposeAsync();
        _driver.StopCount.ShouldBe(1);
        await Should.ThrowAsync<ObjectDisposedException>(() =>
            adapter.Observer.ScanAsync(Token).FirstAsync(Token).AsTask()
        );
    }

    [Fact]
    public async Task Observer_WhenTheAdapterCannotScan_ThrowsNotSupportedException()
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(new TestAdapterDriver())));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        BleAdapter adapter = await adapters[0].OpenAsync(Token);

        Should.Throw<NotSupportedException>(() => adapter.Observer);
    }

    [Fact]
    public async Task OpenAsync_WhenACentralHasNoObserver_ThrowsAndDisposesTheDriver()
    {
        var driver = new TestAdapterDriver { Central = new Connections.TestCentralDriver() };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        await Should.ThrowAsync<InvalidOperationException>(() => adapters[0].OpenAsync(Token));

        driver.DisposeCount.ShouldBe(1);
    }

    private async Task<BleAdapter> OpenAsync(ILoggerFactory? loggerFactory = null)
    {
        var manager = new BleManager(
            builder => builder.AddBackend(new TestBackend(new TestAdapterDriver { Observer = _driver })),
            loggerFactory
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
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

    private static readonly BleScanParameters Refused = new() { ScanType = ScanType.Active };

    private static IGapAdvertisement Adv(byte number) => TestAdvertisements.Get(number);
}
