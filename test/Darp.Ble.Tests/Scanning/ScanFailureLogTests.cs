using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Connections;
using Darp.Ble.Tests.Lifecycle;
using Shouldly;

namespace Darp.Ble.Tests.Scanning;

/// <summary> A radio scan that fails is logged once, however many scans share it; each of them ends with the error </summary>
public sealed class ScanFailureLogTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly TestObserverDriver _observer = new();
    private readonly TaskCompletionSource _holdConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<BleException> _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RecordingLoggerFactory _logs = new();
    private readonly TestCentralDriver _central;

    public ScanFailureLogTests()
    {
        _central = new TestCentralDriver { HoldConnect = _holdConnect };
    }

    public void Dispose() => _logs.Dispose();

    public enum Failure
    {
        /// <summary> The driver reports that the radio stopped </summary>
        Reported,

        /// <summary> The radio does not stop for other settings </summary>
        StopForSettings,

        /// <summary> The radio does not start with other settings </summary>
        StartWithSettings,

        /// <summary> The radio does not stop for a connect </summary>
        Pause,

        /// <summary> The radio does not start again after a connect </summary>
        Resume,

        /// <summary> The adapter is lost while a connect holds the scans </summary>
        LossWhilePaused,
    }

    [Theory]
    [InlineData(Failure.Reported)]
    [InlineData(Failure.StopForSettings)]
    [InlineData(Failure.StartWithSettings)]
    [InlineData(Failure.Pause)]
    [InlineData(Failure.Resume)]
    [InlineData(Failure.LossWhilePaused)]
    public async Task AFailedRadioScan_IsLoggedOnce_AlsoWhileNobodyReads(Failure way)
    {
        await using BleAdapter adapter = await OpenAsync();
        ScanSession first = await StartScanAsync(adapter);
        ScanSession second = await StartScanAsync(adapter);
        await first.TakeAsync(1); // the warm-up of the second
        _observer.Report(TestAdvertisements.Get(1));
        var failure = new BleException("The radio failed");

        await FailAsync(adapter, way, failure);

        ScanWarnings().ShouldBe([failure]);
        foreach (ScanSession scan in (ScanSession[])[first, second])
        {
            await scan.TakeAsync(1);
            (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
            await scan.DisposeAsync();
        }
        ScanWarnings().ShouldBe([failure]);
    }

    [Fact]
    public async Task AFailureOfAnEarlierRun_IsNotLogged()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter);
        IScanSink earlier = _observer.Sink;
        await adapter.Observer.ConfigureAsync(new BleScanParameters { ScanType = ScanType.Active }, Token);

        earlier.OnFailed(new BleException("Too late"));

        ScanWarnings().ShouldBeEmpty();
        _observer.Report(TestAdvertisements.Get(1));
        await scan.TakeAsync(1);
    }

    [Fact]
    public async Task AFailureReportedTwice_IsLoggedOnce()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter);
        var failure = new BleException("The radio failed");

        _observer.Fail(failure);
        _observer.Fail(new BleException("And again"));

        ScanWarnings().ShouldBe([failure]);
    }

    [Fact]
    public async Task SettingsRefusedAfterAReportedFailure_AreForTheCaller_AndNotLogged()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter);
        var reported = new BleException("The radio stopped");
        var refused = new BleScanParameters { ScanType = ScanType.Active };
        _observer.RefusedSettings = refused;
        _observer.ReportedWithRefusal = reported;

        (await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(refused, Token))).ShouldBeSameAs(
            _observer.Refusal
        );

        ScanWarnings().ShouldBe([reported]);
        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(reported);
    }

    [Fact]
    public async Task AQueueThatOverflows_IsLoggedForItsScanOnly_AndIsNoFailureOfTheRadio()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using var full = new ScanSession(
            adapter.Observer.ScanAsync(new QueueOptions(1, QueueFullMode.Fail), Token).GetAsyncEnumerator(Token)
        );
        Task<bool> first = full.MoveNextAsync();
        await using ScanSession other = await StartScanAsync(adapter);
        (await first).ShouldBeTrue();

        _observer.Report(TestAdvertisements.Get(1), TestAdvertisements.Get(2));

        await full.TakeAsync(1);
        await Should.ThrowAsync<BleQueueOverflowException>(full.MoveNextAsync);
        _logs.Entries.Count(entry => entry.EventId.Id == 1104).ShouldBe(1);
        ScanWarnings().ShouldBeEmpty();
        await other.TakeAsync(2);
    }

    [Fact]
    public async Task ALossTheRunReported_IsNotLoggedAgain_WhenTheAdapterCloses()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await StartScanAsync(adapter);
        var reported = new BleException("The transport failed while scanning");
        _observer.Fail(reported);

        _lost.SetResult(new BleException("The transport failed"));
        await adapter.DisposeAsync();

        ScanWarnings().ShouldBe([reported]);
    }

    private async Task FailAsync(BleAdapter adapter, Failure way, BleException failure)
    {
        var settings = new BleScanParameters { ScanType = ScanType.Active };
        switch (way)
        {
            case Failure.Reported:
                _observer.Fail(failure);
                break;
            case Failure.StopForSettings:
                _observer.StopFailure = failure;
                await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(settings, Token));
                break;
            case Failure.StartWithSettings:
                _observer.StartFailure = failure;
                await Should.ThrowAsync<BleException>(() => adapter.Observer.ConfigureAsync(settings, Token));
                break;
            case Failure.Pause:
                _observer.StopFailure = failure;
                await Should.ThrowAsync<BleConnectException>(ConnectAsync(adapter));
                break;
            case Failure.Resume:
                Task<ConnectedPeripheral> connecting = ConnectAsync(adapter);
                await _central.Connecting.Task;
                _observer.StartFailure = failure;
                _holdConnect.SetResult();
                await connecting;
                break;
            case Failure.LossWhilePaused:
                Task<ConnectedPeripheral> lost = ConnectAsync(adapter);
                await _central.Connecting.Task;
                _lost.SetResult(failure);
                Task closing = adapter.DisposeAsync().AsTask();
                _holdConnect.SetResult();
                await Should.ThrowAsync<BleConnectException>(() => lost.WithWatchdog());
                await closing.WithWatchdog();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(way), way, message: null);
        }
    }

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter) =>
        adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: Token);

    private Task<ScanSession> StartScanAsync(BleAdapter adapter) =>
        ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), _observer, TestAdvertisements.Get(0));

    /// <summary> The exceptions of event 1103 so far </summary>
    private Exception?[] ScanWarnings() =>
        [.. _logs.Entries.Where(entry => entry.EventId.Id == 1103).Select(entry => entry.Exception)];

    private async Task<BleAdapter> OpenAsync()
    {
        var driver = new TestAdapterDriver
        {
            Observer = _observer,
            Central = _central,
            Failed = _lost.Task,
        };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), _logs);
        return await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
    }
}
