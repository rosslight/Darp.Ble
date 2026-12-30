using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> How the adapter's scans pause while it connects, at the observer driver boundary </summary>
public sealed class ScanPauseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly TestObserverDriver _observer = new();
    private readonly TaskCompletionSource _holdConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TestCentralDriver _central;

    public ScanPauseTests()
    {
        _central = new TestCentralDriver { HoldConnect = _holdConnect };
    }

    [Fact]
    public async Task AConnect_StopsTheRadioScanUntilTheLinkIsUp_AndTheScanKeepsRunning()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            _observer,
            Adv(0)
        );

        Task<ConnectedPeripheral> connecting = ConnectAsync(adapter);
        await _central.Connecting.Task;

        _observer.IsScanning.ShouldBeFalse();
        _holdConnect.SetResult();
        await using ConnectedPeripheral connection = await connecting;
        _observer.Starts.Count.ShouldBe(2);
        _observer.Report(Adv(1));
        (await scan.TakeAsync(1)).ShouldBe([Adv(1)]);
    }

    [Fact]
    public async Task AScanStartedDuringAConnect_StartsTheRadioOnlyAfterIt()
    {
        await using BleAdapter adapter = await OpenAsync();
        Task<ConnectedPeripheral> connecting = ConnectAsync(adapter);
        await _central.Connecting.Task;

        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        ValueTask<bool> first = scan.MoveNextAsync();

        _observer.Starts.ShouldBeEmpty();
        _holdConnect.SetResult();
        await using ConnectedPeripheral connection = await connecting;
        _observer.Starts.Count.ShouldBe(1);
        _observer.Report(Adv(1));
        (await first).ShouldBeTrue();
    }

    [Fact]
    public async Task ARadioScanThatCannotResume_EndsTheScansWithItsError_AndTheConnectionStays()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            _observer,
            Adv(0)
        );
        Task<ConnectedPeripheral> connecting = ConnectAsync(adapter);
        await _central.Connecting.Task;
        var failure = new BleException("The radio is gone");
        _observer.StartFailure = failure;

        _holdConnect.SetResult();

        await using ConnectedPeripheral connection = await connecting;
        adapter.Central.Connections.ShouldBe([connection]);
        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task SettingsChangedDuringAConnect_ThatTheRadioDoesNotTake_EndTheScans_UntilOthersAreSet()
    {
        await using BleAdapter adapter = await OpenAsync();
        ScanSession scan = await ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), _observer, Adv(0));
        BleScanParameters earlier = adapter.Observer.Parameters;
        var refused = new BleScanParameters { ScanType = ScanType.Active };
        _observer.RefusedSettings = refused;
        Task<ConnectedPeripheral> connecting = ConnectAsync(adapter);
        await _central.Connecting.Task;
        // Nothing scans now, so the radio learns of the settings only after the connect
        await adapter.Observer.ConfigureAsync(refused, Token);

        _holdConnect.SetResult();
        await using ConnectedPeripheral connection = await connecting;

        (await Should.ThrowAsync<BleException>(() => scan.MoveNextAsync().WithWatchdog())).ShouldBeSameAs(
            _observer.Refusal
        );
        await scan.DisposeAsync();
        adapter.Observer.Parameters.ShouldBe(refused);
        await Should.ThrowAsync<BleException>(async () => await adapter.Observer.ScanAsync(Token).FirstAsync(Token));
        await adapter.Observer.ConfigureAsync(earlier, Token);
        await using ScanSession next = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            _observer,
            Adv(1)
        );
    }

    [Fact]
    public async Task SettingsRefusedAfterAConnect_AreNotLogged_WhenTheDriverReportedAFailureBefore()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory);
        await using ScanSession scan = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            _observer,
            Adv(0)
        );
        var refused = new BleScanParameters { ScanType = ScanType.Active };
        var reported = new BleException("The radio stopped");
        _observer.RefusedSettings = refused;
        _observer.ReportedWithRefusal = reported;
        Task<ConnectedPeripheral> connecting = ConnectAsync(adapter);
        await _central.Connecting.Task;
        await adapter.Observer.ConfigureAsync(refused, Token);

        _holdConnect.SetResult();
        await using ConnectedPeripheral connection = await connecting;

        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(reported);
        // The next scan gets the refusal, as the settings stay
        loggerFactory
            .Entries.Where(entry => entry.EventId.Id == 1103)
            .Select(entry => entry.Exception)
            .ShouldBe([reported]);
    }

    [Theory]
    [InlineData(false, 0x03, BleConnectErrorKind.Rejected)]
    [InlineData(true, null, BleConnectErrorKind.TimedOut)]
    [InlineData(false, null, BleConnectErrorKind.Unreachable)]
    public async Task ARadioScanThatCannotPause_FailsTheConnect(
        bool isTransient,
        int? nativeCode,
        BleConnectErrorKind kind
    )
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            _observer,
            Adv(0)
        );
        var failure = new BleException("The radio does not stop", isTransient, nativeCode, innerException: null);
        _observer.StopFailure = failure;

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(ConnectAsync(adapter));

        exception.Kind.ShouldBe(kind);
        exception.NativeCode.ShouldBe(nativeCode);
        exception.InnerException.ShouldBeSameAs(failure);
        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task ACancelledConnect_IsCancelled_AlsoWhenTheRadioScanCannotPause()
    {
        await using BleAdapter adapter = await OpenAsync();
        await using ScanSession scan = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            _observer,
            Adv(0)
        );
        var holdStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _observer.HoldStop = holdStop;
        _observer.StopFailure = new BleException("The radio does not stop");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: cancel.Token
        );
        await cancel.CancelAsync();

        holdStop.SetResult();

        await Should.ThrowAsync<OperationCanceledException>(connecting);
    }

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter) =>
        adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: Token);

    private async Task<BleAdapter> OpenAsync(ILoggerFactory? loggerFactory = null)
    {
        var manager = new BleManager(
            builder =>
                builder.AddBackend(new TestBackend(new TestAdapterDriver { Observer = _observer, Central = _central })),
            loggerFactory
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }

    private static IGapAdvertisement Adv(byte number) => TestAdvertisements.Get(number);
}
