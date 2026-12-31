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
    public async Task DisposeAsync_WhenTheBackendFailsToEndTheRoles_StillEndsConnectionsRequestsAndSets()
    {
        (BleAdapter adapter, TestAdapterDriver driver, TestBroadcasterDriver broadcaster) = await OpenBusyAsync(
            new RecordingLoggerFactory()
        );
        ConnectedPeripheral connection = adapter.Central.Connections.ShouldHaveSingleItem();
        Task pendingRequest = connection.DiscoverServicesAsync(Token);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters(),
            cancellationToken: Token
        );
        await set.StartAsync(Token);
        driver.Observer.ShouldBeOfType<Scanning.TestObserverDriver>().StopFailure = new BleException("Still scans");
        broadcaster.Failing.UnionWith(["stop", "dispose"]);

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        await Should.ThrowAsync<BleDisconnectedException>(() => pendingRequest.WithWatchdog());
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        // Later calls see the disposed set instead of waiting for its disposal forever
        await Should.ThrowAsync<ObjectDisposedException>(() => set.StartAsync(Token).WithWatchdog());
        driver.DisposeCount.ShouldBe(1);
    }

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
            new TestCentralConnection(peripheral, new BleAddress(BleAddressType.Public, (UInt48)0x02))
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
