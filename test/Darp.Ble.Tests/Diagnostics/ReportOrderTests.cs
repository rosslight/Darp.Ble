using System.Diagnostics;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Connections;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Diagnostics;

/// <summary>
/// The library changes its state, wakes who waits, and only then logs and measures. A log or a listener that throws shows
/// the order: nobody waits forever, and no radio, link or port stays behind
/// </summary>
[Collection(TelemetryCollection.Name)]
public sealed class ReportOrderTests
{
    private static readonly BleAddress Address = new(BleAddressType.Public, (UInt48)0x01);

    private readonly FakeTimeProvider _time = new();
    private readonly TestCentralDriver _central = new();
    private readonly TestObserverDriver _observer = new();
    private readonly TestBroadcasterDriver _broadcaster = new();
    private int _logFailures;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AttTimeout_EndsTheConnectionAndItsRequest()
    {
        await using BleAdapter adapter = await OpenAsync("AttTimeout");
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(Address, cancellationToken: Token);
        TestConnectionDriver link = await _central.Connection;
        Task discovering = connection.DiscoverServicesAsync(Token);
        (await link.NextRequestAsync(Token)).Send();

        Should.Throw<InvalidOperationException>(() => _time.Advance(TimeSpan.FromSeconds(30)));

        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.AttTimeout);
        await Should.ThrowAsync<BleDisconnectedException>(() => discovering.WithWatchdog());
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ScanFailed_EndsTheScanWhoseRadioDidNotStartAgain()
    {
        await using BleAdapter adapter = await OpenAsync("ScanFailed");
        ScanSession scan = await StartScanAsync(adapter);
        _observer.StartFailure = new BleException("The radio does not start");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            adapter.Central.ConnectAsync(Address, cancellationToken: Token).WithWatchdog()
        );

        await Should.ThrowAsync<BleException>(() => scan.MoveNextAsync().WithWatchdog());
        // The link had come up already, and the caller never got it
        (await _central.Connection).DisposeCount.ShouldBe(1);
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ScanFailed_EndsTheScanWhoseRadioReportedAFailure_AndTheNextOneRuns()
    {
        await using BleAdapter adapter = await OpenAsync("ScanFailed");
        ScanSession scan = await StartScanAsync(adapter);

        Should.Throw<InvalidOperationException>(() => _observer.Fail(new BleException("The radio stopped")));

        await Should.ThrowAsync<BleException>(() => scan.MoveNextAsync().WithWatchdog());
        await scan.DisposeAsync();
        await using ScanSession next = await StartScanAsync(adapter);
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ScanFailed_StopsTheRadioOfALostAdapter()
    {
        var failed = new TaskCompletionSource<BleException>(TaskCreationOptions.RunContinuationsAsynchronously);
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Observer = _observer, Failed = failed.Task },
            "ScanFailed"
        );
        ScanSession scan = await StartScanAsync(adapter);
        failed.SetResult(new BleException("The adapter is lost"));
        await adapter.Closed.WithWatchdog();

        await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask().WithWatchdog());

        await Should.ThrowAsync<BleException>(() => scan.MoveNextAsync().WithWatchdog());
        _observer.IsScanning.ShouldBeFalse();
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ScanStarted_StopsTheRadioOfTheScanThatFailed()
    {
        await using BleAdapter adapter = await OpenAsync("ScanStarted");
        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);

        await Should.ThrowAsync<InvalidOperationException>(() => scan.MoveNextAsync().AsTask().WithWatchdog());

        _observer.IsScanning.ShouldBeFalse();
        _observer.StopCount.ShouldBe(1);
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task RequestDuration_LetsTheNextRequestRun()
    {
        await using BleAdapter adapter = await OpenAsync();
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(Address, cancellationToken: Token);
        TestConnectionDriver link = await _central.Connection;
        using (ListenerFault fault = ListenerFault.OnMeasure("darp.ble.gatt.client.request.duration"))
        {
            Task first = connection.DiscoverServicesAsync(Token);
            (await link.NextRequestAsync(Token)).Complete();
            await Record.ExceptionAsync(() => first.WithWatchdog());
            fault.Count.ShouldBe(1);
        }

        Task second = connection.DiscoverServicesAsync(Token);

        (await link.NextRequestAsync(Token).AsTask().WithWatchdog()).Complete();
        await second.WithWatchdog();
    }

    [Fact]
    public async Task ConnectionCount_EndsTheConnectionOfALostLink()
    {
        await using BleAdapter adapter = await OpenAsync();
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(Address, cancellationToken: Token);
        TestConnectionDriver link = await _central.Connection;
        // Waits for its turn behind the first
        Task running = connection.DiscoverServicesAsync(Token);
        Task waiting = connection.DiscoverServicesAsync(Token);
        PendingRequest request = await link.NextRequestAsync(Token);
        using ListenerFault fault = ListenerFault.OnMeasure("darp.ble.connection.count");

        link.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        await Should.ThrowAsync<BleDisconnectedException>(() => waiting.WithWatchdog());
        request.Fail(new BleException("The link is gone"));
        await Should.ThrowAsync<BleDisconnectedException>(() => running.WithWatchdog());
        await Watchdog.UntilAsync(() => fault.Count is 1);
    }

    /// <summary> The app may release its telemetry once the adapter is disposed. The listener is held only to fix the order </summary>
    [Theory]
    [InlineData("span")]
    [InlineData("log")]
    public async Task DisposingTheAdapter_WaitsForTheLastReports(string held)
    {
        using var release = new ManualResetEventSlim();
        var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, BleTelemetry.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (held is "span" && activity.OperationName is "Discover services")
                    Hold();
            },
        };
        ActivitySource.AddActivityListener(listener);
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Central = _central, Observer = _observer },
            entry =>
            {
                if (held is "log" && entry.EventId.Name is "Disconnected")
                    Hold();
            }
        );
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(Address, cancellationToken: Token);
        TestConnectionDriver link = await _central.Connection;
        Task request = connection.DiscoverServicesAsync(Token);
        PendingRequest pending = await link.NextRequestAsync(Token);
        Task ending = Task.Run(
            () =>
            {
                if (held is "log")
                    link.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));
                pending.Fail(new BleException("The link is gone"));
            },
            Token
        );
        await reporting.Task.WithWatchdog();

        Task disposing = adapter.DisposeAsync().AsTask();

        await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromMilliseconds(500), Token));
        bool wasDisposed = disposing.IsCompleted;
        release.Set();
        await disposing.WithWatchdog();
        await ending.WithWatchdog();
        await Should.ThrowAsync<BleException>(() => request.WithWatchdog());
        wasDisposed.ShouldBeFalse();

        void Hold()
        {
            reporting.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
        }
    }

    /// <summary> An operation that a lost link ends: a write the driver has, or a read that still waits for its turn </summary>
    [Theory]
    [InlineData("Write without response {Uuid}")]
    [InlineData("Read {Uuid}")]
    public async Task DisposingTheAdapter_WaitsForTheSpanOfAnOperationTheLostLinkEnded(string held)
    {
        using var release = new ManualResetEventSlim();
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, BleTelemetry.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (!string.Equals(activity.OperationName, held, StringComparison.Ordinal))
                    return;
                ending.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            },
        };
        BleAdapter adapter = await OpenAsync();
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(Address, cancellationToken: Token);
        TestConnectionDriver link = await _central.Connection;
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        (await link.NextRequestAsync(Token)).Complete(BleUuid.FromUInt16(0x180F));
        RemoteGattCharacteristic level = (
            await (await discovery).Single().DiscoverCharacteristicsAsync(Token)
        ).Single();
        ActivitySource.AddActivityListener(listener);
        Task write = level.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask();
        await link.NextRequestAsync(Token);
        Task read = level.ReadAsync(Token);
        link.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));
        await ending.Task.WithWatchdog();

        Task disposing = adapter.DisposeAsync().AsTask();

        await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromMilliseconds(500), Token));
        bool wasDisposed = disposing.IsCompleted;
        release.Set();
        await disposing.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(() => write.WithWatchdog());
        await Should.ThrowAsync<BleDisconnectedException>(() => read.WithWatchdog());
        wasDisposed.ShouldBeFalse();
    }

    /// <summary> The link of a central is down for the advertising sets and the app before the listener learns of it </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionCount_EndsTheConnectionOfACentral(bool isLost)
    {
        var peripheral = new TestPeripheralDriver();
        var driver = new TestAdapterDriver { Broadcaster = _broadcaster, Peripheral = peripheral };
        BleAdapter adapter = await OpenAsync(driver);
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            autoRestart: true,
            cancellationToken: Token
        );
        TestAdvertisingSetDriver set = _broadcaster.Sets.ShouldHaveSingleItem();
        var peer = new TestCentralConnection(peripheral, Address);
        peripheral.Sink.OnCentralConnected(peer);
        set.Sink.OnStoppedByConnection();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        using (ListenerFault fault = ListenerFault.OnMeasure("darp.ble.connection.count"))
        {
            if (isLost)
                peripheral.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost));
            else
                await Record.ExceptionAsync(() => central.DisconnectAsync(Token).WithWatchdog());

            await central.Disconnected.WithWatchdog();
            await Watchdog.UntilAsync(() => fault.Count is 1);
            await Watchdog.UntilAsync(() => set.Calls.Count(call => call is "start") == 2);
        }

        await Record.ExceptionAsync(() => adapter.DisposeAsync().AsTask().WithWatchdog());
        driver.DisposeCount.ShouldBe(1);
    }

    /// <summary> As for a peripheral; and a disconnect that failed is logged before the adapter is closed </summary>
    [Theory]
    [InlineData("CentralDisconnected", 0)]
    [InlineData("ConnectionCleanupFailed", 1)]
    public async Task DisposingTheAdapter_WaitsForTheLastLogOfACentral(string held, int failures)
    {
        using var release = new ManualResetEventSlim();
        var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peripheral = new TestPeripheralDriver { FailingDisconnects = failures };
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Broadcaster = _broadcaster, Peripheral = peripheral },
            entry =>
            {
                if (!string.Equals(entry.EventId.Name, held, StringComparison.Ordinal))
                    return;
                reporting.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
        );
        var peer = new TestCentralConnection(peripheral, Address);
        peripheral.Sink.OnCentralConnected(peer);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        if (failures == 0)
            peripheral.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost));
        Task disconnecting = failures == 0 ? Task.CompletedTask : central.DisconnectAsync(Token);
        await reporting.Task.WithWatchdog();

        Task disposing = adapter.DisposeAsync().AsTask();

        await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromMilliseconds(300), Token));
        bool wasDisposed = disposing.IsCompleted;
        release.Set();
        await disposing.WithWatchdog();
        await Record.ExceptionAsync(() => disconnecting.WithWatchdog());
        wasDisposed.ShouldBeFalse();
    }

    /// <summary> The adapter had disconnected its centrals already, and still stops a set </summary>
    [Fact]
    public async Task DisposingTheAdapter_WaitsForTheLastLogOfACentralThatConnectsMeanwhile()
    {
        using var release = new ManualResetEventSlim();
        var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peripheral = new TestPeripheralDriver();
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Broadcaster = _broadcaster, Peripheral = peripheral },
            entry =>
            {
                if (entry.EventId.Name is not "CentralDisconnected")
                    return;
                reporting.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
        );
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _broadcaster.Sets.ShouldHaveSingleItem().HoldDisposal = stopped;
        Task disposing = adapter.DisposeAsync().AsTask();
        peripheral.Sink.OnCentralConnected(new TestCentralConnection(peripheral, Address));
        await reporting.Task.WithWatchdog();

        stopped.SetResult();

        await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromMilliseconds(300), Token));
        bool wasDisposed = disposing.IsCompleted;
        release.Set();
        await disposing.WithWatchdog();
        wasDisposed.ShouldBeFalse();
    }

    [Fact]
    public async Task ConnectionCleanupFailed_EndsTheConnectionWhoseReleaseFailed()
    {
        await using BleAdapter adapter = await OpenAsync("ConnectionCleanupFailed");
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(Address, cancellationToken: Token);
        TestConnectionDriver link = await _central.Connection;
        link.HoldDispose = new TaskCompletionSource();
        link.HoldDispose.SetException(new IOException("The handle is gone"));

        await Should.ThrowAsync<InvalidOperationException>(() => connection.DisconnectAsync(Token).WithWatchdog());

        await connection.Disconnected.WithWatchdog();
        adapter.Central.Connections.ShouldBeEmpty();
        _logFailures.ShouldBe(1);
    }

    /// <summary> The steps after it are skipped, but the radio does not stay in use </summary>
    [Fact]
    public async Task ALogThatThrowsWhileTheAdapterCloses_ReleasesTheDriver_AndDisposeAsyncThrowsIt()
    {
        var driver = new TestAdapterDriver { Broadcaster = _broadcaster };
        BleAdapter adapter = await OpenAsync(driver, "AdvertisingCleanupFailed");
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        _broadcaster.Failing.Add("stop");

        await Should.ThrowAsync<InvalidOperationException>(() => adapter.DisposeAsync().AsTask().WithWatchdog());

        driver.DisposeCount.ShouldBe(1);
        adapter.Closed.IsCompletedSuccessfully.ShouldBeTrue();
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ALogThatThrowsWhileASetIsDisposed_LeavesNoCallOnTheSetWaiting()
    {
        BleAdapter adapter = await OpenAsync("AdvertisingCleanupFailed");
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        _broadcaster.Failing.Add("stop");
        await Should.ThrowAsync<InvalidOperationException>(() => set.DisposeAsync().AsTask().WithWatchdog());

        Task later = set.StartAsync(Token);

        // Nobody holds the set any more, so the call ends without waiting
        later.IsCompleted.ShouldBeTrue();
        await Should.ThrowAsync<ObjectDisposedException>(() => later);
        _logFailures.ShouldBe(1);
        // The adapter waits for the same disposal of the set
        await Should.ThrowAsync<InvalidOperationException>(() => adapter.DisposeAsync().AsTask().WithWatchdog());
    }

    /// <summary> Closing waits for the states, on a background task whose failure nobody else sees </summary>
    [Fact]
    public async Task ALogThatThrowsWhileAStateIsReleased_DoesNotHoldTheAdapter_AndDisposeAsyncThrowsIt()
    {
        var peripheral = new TestPeripheralDriver();
        var driver = new TestAdapterDriver { Broadcaster = _broadcaster, Peripheral = peripheral };
        BleAdapter adapter = await OpenAsync(driver, "StateDisposeFailed");
        peripheral.Sink.OnCentralConnected(new TestCentralConnection(peripheral, Address));
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        central.GetOrAddState(() => new FailingState());

        await central.DisconnectAsync(Token).WithWatchdog();
        await Should.ThrowAsync<InvalidOperationException>(() => adapter.DisposeAsync().AsTask().WithWatchdog());

        driver.DisposeCount.ShouldBe(1);
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ALogThatThrowsWhileASimulatedPeripheralCloses_LetsTheMockOpenAgain()
    {
        BleAdapter? simulated = null;
        var logs = new RecordingLoggerFactory(entry => ThrowOnce(entry, "StateDisposeFailed"));
        var manager = new BleManager(
            builder =>
                builder.AddMock(mock =>
                    mock.AddPeripheral(
                        (peripheral, _) =>
                        {
                            simulated = peripheral;
                            return peripheral.Broadcaster.StartAdvertisingAsync(
                                AdvertisingData.Empty,
                                TimeSpan.FromMilliseconds(100),
                                cancellationToken: Token
                            );
                        }
                    )
                ),
            logs
        );
        BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
        BleAdapter adapter = await info.OpenAsync(Token);
        IGapAdvertisement device = await adapter.Observer.ScanAsync(Token).FirstAsync(Token);
        await adapter.Central.ConnectAsync(device.Address, cancellationToken: Token);
        simulated.ShouldNotBeNull();
        ConnectedCentral central = simulated.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        central.GetOrAddState(() => new FailingState());

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        _logFailures.ShouldBe(1);
        await using BleAdapter again = await info.OpenAsync(Token);
    }

    [Fact]
    public async Task ConnectFailed_LetsTheScansGoOn()
    {
        await using BleAdapter adapter = await OpenAsync("ConnectFailed");
        await using ScanSession scan = await StartScanAsync(adapter);
        _central.HoldConnect = new TaskCompletionSource();
        _central.HoldConnect.SetException(new BleConnectException(BleConnectErrorKind.Unreachable, "Out of range"));

        await Should.ThrowAsync<InvalidOperationException>(() =>
            adapter.Central.ConnectAsync(Address, cancellationToken: Token).WithWatchdog()
        );

        _observer.IsScanning.ShouldBeTrue();
        _logFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectSpan_DoesNotStart_OnAClosedAdapter()
    {
        BleAdapter adapter = await OpenAsync();
        await adapter.DisposeAsync();
        using ListenerFault fault = ListenerFault.OnSpan("Connect", atStart: true);

        await Should.ThrowAsync<ObjectDisposedException>(() =>
            adapter.Central.ConnectAsync(Address, cancellationToken: Token)
        );

        fault.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectSpan_LetsTheAdapterClose(bool atStart)
    {
        BleAdapter adapter = await OpenAsync();
        using (ListenerFault fault = ListenerFault.OnSpan("Connect", atStart))
        {
            (
                await Should.ThrowAsync<InvalidOperationException>(() =>
                    adapter.Central.ConnectAsync(Address, cancellationToken: Token).WithWatchdog()
                )
            ).ShouldBeSameAs(fault.Failure);
        }

        // At its end the span fails a call that took effect: the app finds the connection in the list
        adapter.Central.Connections.Count.ShouldBe(atStart ? 0 : 1);
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        adapter.Central.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task OpenSpan_ReleasesTheDriver()
    {
        var driver = new TestAdapterDriver();
        using ListenerFault fault = ListenerFault.OnSpan("Open adapter {Backend}", atStart: false);

        await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(driver).WithWatchdog());

        fault.Count.ShouldBe(1);
        driver.DisposeCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandlerSpan_LetsTheCentralsNextRequestRun(bool atStart)
    {
        await using BleAdapter adapter = await OpenWithServiceAsync();
        IGapAdvertisement host = await adapter.Observer.ScanAsync(Token).FirstAsync(Token);
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(host.Address, cancellationToken: Token);
        RemoteGattService service = await connection.DiscoverServiceAsync(BleUuid.FromUInt16(0x180F), Token);
        RemoteGattCharacteristic level = (await service.DiscoverCharacteristicsAsync(Token)).ShouldHaveSingleItem();
        using (ListenerFault fault = ListenerFault.OnSpan("Handle {Operation} {Uuid}", atStart))
        {
            await Record.ExceptionAsync(() => level.ReadAsync(Token).WithWatchdog());
            fault.Count.ShouldBe(1);
        }

        (await level.ReadAsync(Token).WithWatchdog()).ShouldBe([1]);
    }

    private Task<ScanSession> StartScanAsync(BleAdapter adapter) =>
        ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), _observer, TestAdvertisements.Get(0));

    /// <summary> Opens an adapter whose logger throws the first time it gets the event </summary>
    private Task<BleAdapter> OpenAsync(string? failingEvent = null) =>
        OpenAsync(
            new TestAdapterDriver
            {
                Central = _central,
                Observer = _observer,
                Broadcaster = _broadcaster,
            },
            failingEvent
        );

    private Task<BleAdapter> OpenAsync(TestAdapterDriver driver, string? failingEvent = null) =>
        OpenAsync(driver, entry => ThrowOnce(entry, failingEvent));

    private void ThrowOnce(RecordingLoggerFactory.Entry entry, string? failingEvent)
    {
        if (
            string.Equals(entry.EventId.Name, failingEvent, StringComparison.Ordinal)
            && Interlocked.CompareExchange(ref _logFailures, 1, 0) == 0
        )
        {
            throw new InvalidOperationException("Logging failed");
        }
    }

    private async Task<BleAdapter> OpenAsync(TestAdapterDriver driver, Action<RecordingLoggerFactory.Entry> onLog)
    {
        var logs = new RecordingLoggerFactory(onLog);
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), logs, _time);
        return await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
    }

    private sealed class FailingState : IDisposable
    {
        public void Dispose() => throw new IOException("The state could not be released");
    }

    private static async Task<BleAdapter> OpenWithServiceAsync()
    {
        var manager = new BleManager(builder =>
            builder.AddMock(mock =>
                mock.AddPeripheral(
                    async (peripheral, _) =>
                    {
                        var service = new LocalGattServiceBuilder(BleUuid.FromUInt16(0x180F));
                        service.AddCharacteristic(BleUuid.FromUInt16(0x2A19), GattProperty.Read, onRead: (_, _) =>
                            ValueTask.FromResult<byte[]>([1])
                        );
                        await peripheral.Peripheral.AddServiceAsync(service, Token);
                        await peripheral.Broadcaster.StartAdvertisingAsync(
                            AdvertisingData.Empty,
                            TimeSpan.FromMilliseconds(100),
                            cancellationToken: Token
                        );
                    },
                    "Host"
                )
            )
        );
        return await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
    }
}
