using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> The adapter lifecycle of the core, through the mock backend where it can show the behaviour </summary>
public sealed class BleManagerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EnumerateAdaptersAsync_ListsTheAdaptersOfAllBackendsInRegistrationOrder()
    {
        var manager = new BleManager(builder =>
            builder.AddMock(options => options.Name = "First").AddMock(options => options.Name = "Second")
        );

        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        adapters.Select(adapter => adapter.Name).ShouldBe(["First", "Second"]);
    }

    [Fact]
    public async Task EnumerateAdaptersAsync_WhenABackendFails_ThrowsItsException()
    {
        var failure = new InvalidOperationException("Probing failed");
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(() => throw failure)));

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            manager.EnumerateAdaptersAsync(Token)
        );

        exception.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task EnumerateAdaptersAsync_WhenCancelled_ThrowsTheCallersCancellation()
    {
        var manager = new BleManager(builder => builder.AddMock());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        OperationCanceledException exception = await Should.ThrowAsync<OperationCanceledException>(() =>
            manager.EnumerateAdaptersAsync(cancellation.Token)
        );

        exception.CancellationToken.ShouldBe(cancellation.Token);
    }

    [Fact]
    public async Task OpenAsync_WhenTheAdapterCannotBeOpened_ThrowsBleOpenExceptionAndLogsIt()
    {
        var loggerFactory = new RecordingLoggerFactory();
        BleAdapterInfo info = await SingleMockAdapterAsync(
            options => options.OpenFailure = BleOpenErrorKind.Disabled,
            loggerFactory
        );

        BleOpenException exception = await Should.ThrowAsync<BleOpenException>(() => info.OpenAsync(Token));

        exception.Kind.ShouldBe(BleOpenErrorKind.Disabled);
        RecordingLoggerFactory.Entry entry = loggerFactory.Entries.ShouldHaveSingleItem();
        entry.Category.ShouldBe("Darp.Ble");
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.EventId.Id.ShouldBe(1002);
        entry.EventId.Name.ShouldBe("AdapterOpenFailed");
        entry.Exception.ShouldBeSameAs(exception);
    }

    [Fact]
    public async Task OpenAsync_WhenCancelled_ThrowsTheCallersCancellationWithoutLoggingAFailure()
    {
        var loggerFactory = new RecordingLoggerFactory();
        BleAdapterInfo info = await SingleMockAdapterAsync(configure: null, loggerFactory);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        OperationCanceledException exception = await Should.ThrowAsync<OperationCanceledException>(() =>
            info.OpenAsync(cancellation.Token)
        );

        exception.CancellationToken.ShouldBe(cancellation.Token);
        loggerFactory.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task OpenAndDisposeAsync_LogTheAdapterOnceEach()
    {
        var loggerFactory = new RecordingLoggerFactory();
        BleAdapterInfo info = await SingleMockAdapterAsync(configure: null, loggerFactory);

        BleAdapter adapter = await info.OpenAsync(Token);
        await adapter.DisposeAsync();
        await adapter.DisposeAsync();

        loggerFactory
            .Entries.Select(entry => (entry.EventId.Id, entry.EventId.Name))
            .ShouldBe([(1000, "AdapterOpened"), (1001, "AdapterDisposed")]);
    }

    [Fact]
    public async Task OpenAsync_WhenTheAdapterCannotBeCreated_AwaitsDisposingTheOpenedDriver()
    {
        var driver = new TestAdapterDriver { HoldDisposal = true };
        var manager = new BleManager(
            builder => builder.AddBackend(new TestBackend(driver)),
            new RecordingLoggerFactory(throwOnLog: true)
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        Task<BleAdapter> opening = adapters[0].OpenAsync(Token);

        opening.IsCompleted.ShouldBeFalse();
        driver.DisposeCount.ShouldBe(1);
        driver.CompleteDisposal();
        await Should.ThrowAsync<InvalidOperationException>(() => opening);
    }

    [Fact]
    public async Task OpenAsync_WhenTheAdapterCannotBeCreatedAndTheDriverDoesNotClose_KeepsTheFirstFailure()
    {
        var loggerFactory = new RecordingLoggerFactory();
        var closingFailure = new BleException("The port does not close");
        // A central without an observer, which the core rejects
        var driver = new TestAdapterDriver { Central = new TestCentralDriver(), DisposalFailure = closingFailure };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), loggerFactory);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        await Should.ThrowAsync<InvalidOperationException>(() => adapters[0].OpenAsync(Token));

        RecordingLoggerFactory.Entry entry = loggerFactory.Entries.ShouldHaveSingleItem();
        entry.EventId.Name.ShouldBe("AdapterCleanupFailed");
        entry.Exception.ShouldBeSameAs(closingFailure);
    }

    [Fact]
    public async Task DisposeAsync_WhenTheBackendFailsEveryStep_RunsThemAllAndLogsEachFailure()
    {
        var loggerFactory = new RecordingLoggerFactory();
        var observer = new Scanning.TestObserverDriver { StopFailure = new BleException("The radio still scans") };
        var broadcaster = new TestBroadcasterDriver();
        var driver = new TestAdapterDriver
        {
            Observer = observer,
            Broadcaster = broadcaster,
            DisposalFailure = new IOException("The port does not close"),
        };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), loggerFactory);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        BleAdapter adapter = await adapters[0].OpenAsync(Token);
        Scanning.ScanSession scan = await Scanning.ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            observer,
            Scanning.TestAdvertisements.Get(0)
        );
        for (var i = 0; i < 2; i++)
        {
            await adapter.Broadcaster.StartAdvertisingAsync(
                AdvertisingData.Empty,
                TimeSpan.FromSeconds(1),
                cancellationToken: Token
            );
        }
        broadcaster.Failing.UnionWith(["stop", "dispose"]);

        await adapter.DisposeAsync();

        (await scan.MoveNextAsync()).ShouldBeFalse();
        driver.DisposeCount.ShouldBe(1);
        RecordingLoggerFactory.Entry[] warnings =
        [
            .. loggerFactory.Entries.Where(entry => entry.Level >= LogLevel.Warning),
        ];
        warnings
            .Select(entry => entry.EventId.Name)
            .ShouldBe([
                "ScanStopFailed",
                "AdvertisingCleanupFailed",
                "AdvertisingCleanupFailed",
                "AdvertisingCleanupFailed",
                "AdvertisingCleanupFailed",
                "AdapterCleanupFailed",
            ]);
        warnings.ShouldAllBe(entry => entry.Exception != null);
    }

    [Fact]
    public async Task DisposeAsync_WhenClosingOneRoleThrowsUnexpectedly_StillClosesTheOthersAndThrowsIt()
    {
        // The app's logger fails for the scan only
        var loggerFactory = new RecordingLoggerFactory(onLog: ThrowFor("ScanStopped", "ScanStopFailed"));
        (BleAdapter adapter, TestAdapterDriver driver, TestBroadcasterDriver broadcaster) = await OpenBusyAsync(
            loggerFactory
        );
        ConnectedPeripheral connection = adapter.Central.Connections.ShouldHaveSingleItem();
        Task pendingRequest = connection.DiscoverServicesAsync(Token);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            adapter.DisposeAsync().AsTask().WithWatchdog()
        );

        exception.Message.ShouldBe("Logging ScanStopFailed failed");
        broadcaster.Sets.ShouldHaveSingleItem().Calls.ShouldBe(["start", "stop", "dispose"]);
        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        await Should.ThrowAsync<BleDisconnectedException>(() => pendingRequest.WithWatchdog());
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task DisposeAsync_WhenClosingSeveralRolesThrowsUnexpectedly_ThrowsThemTogether_AndReleasesTheSet()
    {
        var loggerFactory = new RecordingLoggerFactory(
            onLog: ThrowFor("ScanStopped", "ScanStopFailed", "AdvertisingCleanupFailed")
        );
        (BleAdapter adapter, TestAdapterDriver driver, TestBroadcasterDriver broadcaster) = await OpenBusyAsync(
            loggerFactory
        );
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters(),
            cancellationToken: Token
        );
        await set.StartAsync(Token);
        // Two failures for each of the two sets
        broadcaster.Failing.UnionWith(["stop", "dispose"]);

        AggregateException exception = await Should.ThrowAsync<AggregateException>(() =>
            adapter.DisposeAsync().AsTask().WithWatchdog()
        );

        exception
            .Flatten()
            .InnerExceptions.Select(failure => failure.Message)
            .ShouldBe(
                ["Logging ScanStopFailed failed", .. Enumerable.Repeat("Logging AdvertisingCleanupFailed failed", 4)],
                ignoreOrder: true
            );
        // Later calls see the disposed set instead of waiting for its disposal forever
        await Should.ThrowAsync<ObjectDisposedException>(() => set.StartAsync(Token).WithWatchdog());
        driver.DisposeCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_WhenTheAppsLoggerAlwaysThrows_StillEndsEverythingAndReleasesTheDriver(bool linkLost)
    {
        var broken = false;
        var loggerFactory = new RecordingLoggerFactory(onLog: _ =>
        {
            if (Volatile.Read(ref broken))
                throw new InvalidOperationException("Logging failed");
        });
        (BleAdapter adapter, TestAdapterDriver driver, TestBroadcasterDriver broadcaster) = await OpenBusyAsync(
            loggerFactory
        );
        ConnectedPeripheral connection = adapter.Central.Connections.ShouldHaveSingleItem();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        TestConnectionDriver link = await driver.Central.ShouldBeOfType<TestCentralDriver>().Connection;
        AdvertisingSet restarting = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            autoRestart: true,
            cancellationToken: Token
        );

        Volatile.Write(ref broken, true);
        // A central connects through the set, which then waits for it to leave
        Should.Throw<InvalidOperationException>(() =>
            broadcaster.Sets[1].Sink.OnStoppedByConnection(new TestCentralConnection(restarting.RandomAddress))
        );
        if (linkLost)
        {
            Should.Throw<InvalidOperationException>(() =>
                link.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.ConnectionTimeout))
            );
        }
        await Should.ThrowAsync<AggregateException>(() => adapter.DisposeAsync().AsTask().WithWatchdog());

        await connection.Disconnected.WithWatchdog();
        await central.Disconnected.WithWatchdog();
        driver.DisposeCount.ShouldBe(1);
    }

    private static Action<RecordingLoggerFactory.Entry> ThrowFor(params string[] events) =>
        entry =>
        {
            if (events.Contains(entry.EventId.Name, StringComparer.Ordinal))
                throw new InvalidOperationException($"Logging {entry.EventId.Name} failed");
        };

    /// <summary> Opens an adapter that scans, advertises, and has a connection in both roles </summary>
    private static async Task<(BleAdapter, TestAdapterDriver, TestBroadcasterDriver)> OpenBusyAsync(
        ILoggerFactory loggerFactory
    )
    {
        var observer = new Scanning.TestObserverDriver();
        var broadcaster = new TestBroadcasterDriver();
        var peripheral = new TestPeripheralDriver();
        var driver = new TestAdapterDriver
        {
            Observer = observer,
            Broadcaster = broadcaster,
            Central = new TestCentralDriver(),
            Peripheral = peripheral,
        };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), loggerFactory);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        BleAdapter adapter = await adapters[0].OpenAsync(Token);
        await adapter.Central.ConnectAsync(
            new BleAddress(BleAddressType.Public, (UInt48)0x01),
            cancellationToken: Token
        );
        peripheral.Sink.OnCentralConnected(
            new TestCentralConnection(new BleAddress(BleAddressType.Public, (UInt48)0x02))
        );
        // After connecting, which would pause the scan and log its stop
        await Scanning.ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            observer,
            Scanning.TestAdvertisements.Get(0)
        );
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        return (adapter, driver, broadcaster);
    }

    [Fact]
    public async Task DisposeAsync_AwaitsTheDriversDisposalAndRunsItOnce()
    {
        var driver = new TestAdapterDriver { HoldDisposal = true };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        BleAdapter adapter = await adapters[0].OpenAsync(Token);

        Task firstDisposal = adapter.DisposeAsync().AsTask();
        Task secondDisposal = adapter.DisposeAsync().AsTask();

        firstDisposal.IsCompleted.ShouldBeFalse();
        secondDisposal.IsCompleted.ShouldBeFalse();
        driver.CompleteDisposal();
        await Task.WhenAll(firstDisposal, secondDisposal);
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddBleManager_RegistersOneManagerWithTheConfiguredBackends()
    {
        await using ServiceProvider provider = new ServiceCollection()
            .AddBleManager(builder => builder.AddMock(options => options.Name = "Registered"))
            .BuildServiceProvider();
        BleManager manager = provider.GetRequiredService<BleManager>();

        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        provider.GetRequiredService<BleManager>().ShouldBeSameAs(manager);
        adapters.ShouldHaveSingleItem().Name.ShouldBe("Registered");
    }

    private static async Task<BleAdapterInfo> SingleMockAdapterAsync(
        Action<MockBackendOptions>? configure,
        ILoggerFactory loggerFactory
    )
    {
        var manager = new BleManager(builder => builder.AddMock(configure), loggerFactory);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return adapters.ShouldHaveSingleItem();
    }
}
