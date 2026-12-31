using Darp.Ble.Connections;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.Tests;

/// <summary> A mock adapter and the one simulated peripheral it can reach, which hosts a service and advertises </summary>
internal sealed class MockHost : IAsyncDisposable
{
    /// <summary> The UUID of the hosted service </summary>
    public const ushort ServiceUuid = 0x180F;

    private readonly BleAdapter? _secondCentral;

    private MockHost(
        BleAdapter adapter,
        BleAdapter host,
        BleAdapter? secondCentral,
        AdvertisingSet advertising,
        FakeTimeProvider time
    )
    {
        Adapter = adapter;
        Host = host;
        _secondCentral = secondCentral;
        Advertising = advertising;
        Time = time;
    }

    /// <summary> The adapter of the app, the central of the tests </summary>
    public BleAdapter Adapter { get; }

    /// <summary> The adapter of the simulated peripheral </summary>
    public BleAdapter Host { get; }

    /// <summary> The set the peripheral advertises with </summary>
    public AdvertisingSet Advertising { get; }

    /// <summary> The clock of both adapters </summary>
    public FakeTimeProvider Time { get; }

    /// <summary> The central the peripheral is connected to </summary>
    public ConnectedCentral Central => Host.Peripheral.ConnectedCentrals.Single();

    /// <summary> Opens the adapter; the peripheral hosts a service with what is built </summary>
    public static Task<MockHost> OpenAsync(
        Action<LocalGattServiceBuilder> build,
        bool hasSecondCentral = false,
        bool autoRestart = false,
        bool includeGattService = true,
        ILoggerFactory? loggerFactory = null,
        Action<BleManagerBuilder>? configure = null
    ) =>
        HostAsync(
            host =>
            {
                var service = new LocalGattServiceBuilder(ServiceUuid);
                build(service);
                return host.Peripheral.AddServiceAsync(service);
            },
            hasSecondCentral,
            autoRestart,
            includeGattService,
            loggerFactory,
            configure
        );

    /// <summary> Opens the adapter; the peripheral hosts the services that <paramref name="addServices"/> adds to it </summary>
    public static async Task<MockHost> HostAsync(
        Func<BleAdapter, Task> addServices,
        bool hasSecondCentral = false,
        bool autoRestart = false,
        bool includeGattService = true,
        ILoggerFactory? loggerFactory = null,
        Action<BleManagerBuilder>? configure = null
    )
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var hosting = new TaskCompletionSource<(BleAdapter Host, AdvertisingSet Advertising)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        BleAdapter? secondCentral = null;
        var manager = new BleManager(
            builder =>
            {
                configure?.Invoke(builder);
                builder.AddMock(options =>
                {
                    options.AddPeripheral(
                        async (peripheral, _) =>
                        {
                            await addServices(peripheral);
                            AdvertisingSet advertising = await peripheral.Broadcaster.StartAdvertisingAsync(
                                AdvertisingData.Empty,
                                TimeSpan.FromMilliseconds(100),
                                autoRestart: autoRestart
                            );
                            hosting.SetResult((peripheral, advertising));
                        },
                        includeGattService: includeGattService
                    );
                    if (hasSecondCentral)
                        options.AddPeripheral(
                            (peripheral, _) =>
                            {
                                secondCentral = peripheral;
                                return Task.CompletedTask;
                            },
                            "Second central"
                        );
                });
            },
            loggerFactory,
            time
        );
        BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(token))[0].OpenAsync(token);
        (BleAdapter host, AdvertisingSet advertising) = await hosting.Task.WithWatchdog();
        return new MockHost(adapter, host, secondCentral, advertising, time);
    }

    /// <summary> Connects the adapter to the peripheral </summary>
    public Task<ConnectedPeripheral> ConnectAsync() => ConnectAsync(Adapter);

    /// <summary> Connects the second central to the peripheral, which advertises again for it </summary>
    public async Task<ConnectedPeripheral> ConnectSecondAsync()
    {
        BleAdapter central = _secondCentral ?? throw new InvalidOperationException("Opened without a second central");
        await Advertising.StartAsync(TestContext.Current.CancellationToken);
        return await ConnectAsync(central);
    }

    /// <summary> Connects the adapter to the peripheral and finds the hosted service </summary>
    public async Task<RemoteGattService> ConnectToServiceAsync()
    {
        ConnectedPeripheral connection = await ConnectAsync();
        return await connection.DiscoverServiceAsync(ServiceUuid, TestContext.Current.CancellationToken);
    }

    /// <summary> Connects the adapter to the peripheral and finds the first characteristic of the hosted service </summary>
    public async Task<RemoteGattCharacteristic> ConnectToCharacteristicAsync() =>
        (await DiscoverAsync(await ConnectAsync()))[0];

    /// <summary> Finds the characteristics of the hosted service, in the order they were built </summary>
    public static async Task<IReadOnlyList<RemoteGattCharacteristic>> DiscoverAsync(ConnectedPeripheral connection)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RemoteGattService service = await connection.DiscoverServiceAsync(ServiceUuid, token);
        return await service.DiscoverCharacteristicsAsync(token);
    }

    public async ValueTask DisposeAsync() => await Adapter.DisposeAsync().AsTask().WithWatchdog();

    private Task<ConnectedPeripheral> ConnectAsync(BleAdapter central) =>
        central.Central.ConnectAsync(
            Advertising.RandomAddress,
            cancellationToken: TestContext.Current.CancellationToken
        );
}
