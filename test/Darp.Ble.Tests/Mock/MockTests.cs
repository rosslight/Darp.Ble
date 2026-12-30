using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Mock;

/// <summary> The mock as apps use it in their tests: simulated peripherals that advertise, leave range and do work </summary>
public sealed class MockTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    private static readonly AdvertisingData SensorData = AdvertisingData.Empty.WithCompleteLocalName("Sensor");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task TheMock_ListsOneNamedAdapter_ThatHasEveryRole()
    {
        var manager = new BleManager(builder => builder.AddMock(options => options.Name = "Sensor"));

        BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
        await using BleAdapter adapter = await info.OpenAsync(Token);
        await using BleAdapter opened = await MockBle.OpenAdapterAsync("Physical adapter", Token);

        (info.Backend, info.Name).ShouldBe((BleBackends.Mock, "Sensor"));
        adapter.Capabilities.ShouldBe(
            Capabilities.Observer
                | Capabilities.Broadcaster
                | Capabilities.Central
                | Capabilities.Peripheral
                | Capabilities.SetRandomAddress
                | Capabilities.SetGapIdentity
        );
        (opened.Backend, opened.Name).ShouldBe((BleBackends.Mock, "Physical adapter"));
    }

    [Fact]
    public async Task OpenAsync_WhileTheAdapterIsOpen_Throws_AndOpensAgainOnceItIsDisposed()
    {
        var manager = new BleManager(builder => builder.AddMock());
        BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).Single();
        BleAdapter first = await info.OpenAsync(Token);

        // A second open would be a separate radio world that sees nothing of the first
        BleAdapterInfo listedAgain = (await manager.EnumerateAdaptersAsync(Token)).Single();
        await Should.ThrowAsync<InvalidOperationException>(() => listedAgain.OpenAsync(Token));

        await first.DisposeAsync();
        await using BleAdapter reopened = await info.OpenAsync(Token);
    }

    [Fact]
    public async Task OpenAsync_WhenAPeripheralFails_ClosesTheOnesBeforeIt_AndCanBeTriedAgain()
    {
        List<BleAdapter> opened = [];
        BleAdapterInfo info = await EnumerateAsync(options =>
            options
                .AddPeripheral(
                    (peripheral, _) =>
                    {
                        opened.Add(peripheral);
                        return Task.CompletedTask;
                    }
                )
                .AddPeripheral(
                    (_, _) =>
                        opened.Count == 1 ? throw new InvalidOperationException("Setup failed") : Task.CompletedTask
                )
        );

        await Should.ThrowAsync<InvalidOperationException>(() => info.OpenAsync(Token));

        await Should.ThrowAsync<ObjectDisposedException>(() =>
            opened[0].Broadcaster.StartAdvertisingAsync(SensorData, Interval, cancellationToken: Token)
        );
        await using BleAdapter adapter = await info.OpenAsync(Token);
        opened.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AScan_SeesAPeripheralsAdvertising_EveryInterval_WithTheDataItHasThen()
    {
        var sensor = new SimulatedPeripheral();
        await using BleAdapter adapter = await OpenAsync(options => options.AddPeripheral(sensor.AdvertiseAsync));
        AdvertisingSet set = await sensor.Advertising;
        await using IAsyncEnumerator<IGapAdvertisement> scan = Scan(adapter);

        foreach (AdvertisingData data in new[] { SensorData, SensorData.WithCompleteLocalName("Changed") })
        {
            await set.SetAdvertisingDataAsync(data, Token);
            ValueTask<bool> next = scan.MoveNextAsync();
            _time.Advance(Interval);

            (await next).ShouldBeTrue();
            scan.Current.Address.ShouldBe(set.RandomAddress);
            scan.Current.Data.ToByteArray().ShouldBe(data.ToByteArray());
            scan.Current.Timestamp.ShouldBe(_time.GetUtcNow());
        }
    }

    [Theory]
    [InlineData(ScanType.Active, BleEventType.AdvScanInd | BleEventType.ScanResponse, "Details")]
    [InlineData(ScanType.Passive, BleEventType.AdvScanInd, "Sensor")]
    public async Task OnlyAnActiveScan_GetsTheScanResponseOfAScannableSet(
        ScanType scanType,
        BleEventType expectedType,
        string expectedName
    )
    {
        AdvertisingData scanResponse = AdvertisingData.Empty.WithCompleteLocalName("Details");
        await using BleAdapter adapter = await OpenAsync(options =>
            options.AddPeripheral(
                (peripheral, _) =>
                    peripheral.Broadcaster.StartAdvertisingAsync(
                        SensorData,
                        Interval,
                        BleEventType.AdvScanInd,
                        scanResponse
                    )
            )
        );
        await adapter.Observer.ConfigureAsync(new BleScanParameters { ScanType = scanType }, Token);
        await using IAsyncEnumerator<IGapAdvertisement> scan = Scan(adapter);
        ValueTask<bool> first = scan.MoveNextAsync();

        _time.Advance(Interval * 2);

        (await first).ShouldBeTrue();
        scan.Current.EventType.ShouldBe(BleEventType.AdvScanInd);
        (await scan.MoveNextAsync()).ShouldBeTrue();
        scan.Current.EventType.ShouldBe(expectedType);
        scan.Current.Data.TryGetLocalName(out string? name).ShouldBeTrue();
        name.ShouldBe(expectedName);
    }

    [Fact]
    public async Task TxPowerToRssi_DecidesTheSignalStrengthScansSee()
    {
        var parameters = new AdvertisingParameters { AdvertisingTxPower = (TxPowerLevel)10 };
        await using BleAdapter adapter = await OpenAsync(options =>
        {
            options.TxPowerToRssi = txPower => (Rssi)((sbyte)txPower - 50);
            options.AddPeripheral(
                async (peripheral, _) =>
                {
                    AdvertisingSet set = await peripheral.Broadcaster.CreateAdvertisingSetAsync(parameters, SensorData);
                    await set.StartAsync();
                }
            );
        });
        await using IAsyncEnumerator<IGapAdvertisement> scan = Scan(adapter);
        ValueTask<bool> first = scan.MoveNextAsync();

        _time.Advance(parameters.MaxPrimaryAdvertisingInterval);

        (await first).ShouldBeTrue();
        scan.Current.Rssi.ShouldBe((Rssi)(-40));
    }

    [Fact]
    public async Task AnAddressParsedFromText_ConnectsToThePeripheralWithThatValue()
    {
        await using MockHost host = await MockHost.OpenAsync(_ => { });
        BleAddress parsed = BleAddress.Parse(host.Advertising.RandomAddress.ToString(), provider: null);

        ConnectedPeripheral connection = await host.Adapter.Central.ConnectAsync(parsed, cancellationToken: Token);

        connection.Address.Value.ShouldBe(host.Advertising.RandomAddress.Value);
    }

    [Fact]
    public async Task APeripheralOutOfRange_IsNeitherHeardNorReachable_UntilItEnters()
    {
        var range = new MockRange();
        // Before the mock adapter opens, so the sensor opens out of range
        range.Leave();
        var sensor = new SimulatedPeripheral();
        var other = new SimulatedPeripheral();
        await using BleAdapter adapter = await OpenAsync(options =>
            options.AddPeripheral(sensor.AdvertiseAsync, range: range).AddPeripheral(other.AdvertiseAsync)
        );
        BleAddress address = (await sensor.Advertising).RandomAddress;
        AdvertisingSet otherSet = await other.Advertising;
        await using IAsyncEnumerator<IGapAdvertisement> scan = Scan(adapter);

        ValueTask<bool> first = scan.MoveNextAsync();
        _time.Advance(Interval * 2);

        // Both events are of the other one
        (await first.AsTask().WithWatchdog()).ShouldBeTrue();
        scan.Current.Address.ShouldBe(otherSet.RandomAddress);
        (await scan.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        scan.Current.Address.ShouldBe(otherSet.RandomAddress);
        BleConnectException unreachable = await Should.ThrowAsync<BleConnectException>(() =>
            adapter.Central.ConnectAsync(address, cancellationToken: Token)
        );
        unreachable.Kind.ShouldBe(BleConnectErrorKind.Unreachable);

        await otherSet.StopAsync(Token);
        range.Enter();
        ValueTask<bool> next = scan.MoveNextAsync();
        _time.Advance(Interval);

        (await next.AsTask().WithWatchdog()).ShouldBeTrue();
        scan.Current.Address.ShouldBe(address);
        await adapter.Central.ConnectAsync(address, cancellationToken: Token);
    }

    [Fact]
    public async Task Leave_LosesTheLinkToThePeripheral_AndKeepsTheOneToAnother()
    {
        var range = new MockRange();
        var sensor = new SimulatedPeripheral();
        var other = new SimulatedPeripheral();
        await using BleAdapter adapter = await OpenAsync(options =>
            options.AddPeripheral(sensor.AdvertiseAsync, range: range).AddPeripheral(other.AdvertiseAsync)
        );
        ConnectedPeripheral leaving = await ConnectAsync(adapter, await sensor.Advertising);
        ConnectedPeripheral staying = await ConnectAsync(adapter, await other.Advertising);
        ConnectedCentral central = (
            await sensor.Advertising
        ).Broadcaster.Adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        range.Leave();

        range.IsInRange.ShouldBeFalse();
        (await leaving.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        staying.Disconnected.IsCompleted.ShouldBeFalse();
        // The link itself is up too
        (await staying.DiscoverServicesAsync(Token)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Leave_LosesTheLinkOfASimulatedCentral()
    {
        var range = new MockRange();
        var device = new SimulatedPeripheral();
        await using BleAdapter adapter = await OpenAsync(options =>
            options.AddPeripheral(device.AdvertiseAsync, range: range)
        );
        AdvertisingSet hosting = await adapter.Broadcaster.StartAdvertisingAsync(
            SensorData,
            Interval,
            cancellationToken: Token
        );
        ConnectedPeripheral connection = await ConnectAsync((await device.Advertising).Broadcaster.Adapter, hosting);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        range.Leave();

        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
    }

    [Fact]
    public async Task BackgroundWork_TicksWithTheManagersClock_AndEndsBeforeItsPeripheralCloses()
    {
        var timerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endedWithPeripheralOpen = new TaskCompletionSource();
        BleAdapter adapter = await OpenAsync(options =>
            options.AddPeripheral(
                (peripheral, background) =>
                {
                    background.Run(async cancellationToken =>
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), background.TimeProvider);
                        timerStarted.SetResult();
                        await timer.WaitForNextTickAsync(cancellationToken);
                        ticked.SetResult();
                        await Should.ThrowAsync<OperationCanceledException>(async () =>
                            await timer.WaitForNextTickAsync(cancellationToken)
                        );
                        // Cleanup of the work can still use its peripheral
                        await peripheral.Broadcaster.StartAdvertisingAsync(
                            SensorData,
                            Interval,
                            cancellationToken: CancellationToken.None
                        );
                        endedWithPeripheralOpen.SetResult();
                    });
                    return Task.CompletedTask;
                }
            )
        );
        await timerStarted.Task.WithWatchdog();

        _time.Advance(TimeSpan.FromHours(1));
        await ticked.Task.WithWatchdog();
        await adapter.DisposeAsync();

        endedWithPeripheralOpen.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task FailedBackgroundWork_IsLogged_AndTheMockAdapterStillCloses()
    {
        using var logs = new RecordingLoggerFactory();
        var failure = new InvalidOperationException("The sensor broke");
        BleAdapterInfo info = await EnumerateAsync(
            options =>
                options.AddPeripheral(
                    (_, background) =>
                    {
                        background.Run(_ => Task.FromException(failure));
                        return Task.CompletedTask;
                    }
                ),
            logs
        );
        BleAdapter adapter = await info.OpenAsync(Token);

        await adapter.DisposeAsync();

        RecordingLoggerFactory.Entry entry = logs.Entries.Single(entry => entry.Level > LogLevel.Debug);
        entry.EventId.Name.ShouldBe("BackgroundWorkFailed");
        entry.Exception.ShouldBeSameAs(failure);
    }

    private async Task<BleAdapterInfo> EnumerateAsync(
        Action<MockBackendOptions> configure,
        ILoggerFactory? loggerFactory = null
    )
    {
        var manager = new BleManager(builder => builder.AddMock(configure), loggerFactory, _time);
        return (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
    }

    private async Task<BleAdapter> OpenAsync(Action<MockBackendOptions> configure) =>
        await (await EnumerateAsync(configure)).OpenAsync(Token);

    private static IAsyncEnumerator<IGapAdvertisement> Scan(BleAdapter adapter) =>
        adapter.Observer.ScanAsync(QueueOptions.Unbounded, Token).GetAsyncEnumerator(Token);

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter, AdvertisingSet set) =>
        adapter.Central.ConnectAsync(set.RandomAddress, cancellationToken: Token);

    /// <summary> A peripheral that advertises connectable once the mock adapter opens </summary>
    private sealed class SimulatedPeripheral
    {
        private readonly TaskCompletionSource<AdvertisingSet> _advertising = new();

        public Task<AdvertisingSet> Advertising => _advertising.Task;

        public async Task AdvertiseAsync(BleAdapter peripheral, MockBackgroundWork background) =>
            _advertising.SetResult(await peripheral.Broadcaster.StartAdvertisingAsync(SensorData, Interval));
    }
}
