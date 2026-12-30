using Darp.Ble.Connections;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Mock;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Darp.Ble.Testing;

/// <summary> A mock adapter and the one simulated peripheral it can reach, which hosts a service and advertises </summary>
internal sealed class MockHost : IAsyncDisposable
{
    /// <summary> The UUID of the hosted service </summary>
    public const ushort ServiceUuid = 0x180F;

    private MockHost(BleAdapter adapter, BleAdapter host, AdvertisingSet advertising, FakeTimeProvider time)
    {
        Adapter = adapter;
        Host = host;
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

    /// <summary> Opens the adapter; the peripheral hosts a service with what is built </summary>
    public static async Task<MockHost> OpenAsync(Action<LocalGattServiceBuilder> build)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var hosting = new TaskCompletionSource<(BleAdapter Host, AdvertisingSet Advertising)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var manager = new BleManager(
            builder =>
                builder.AddMock(options =>
                    options.AddPeripheral(
                        async (peripheral, _) =>
                        {
                            var service = new LocalGattServiceBuilder(ServiceUuid);
                            build(service);
                            await peripheral.Peripheral.AddServiceAsync(service);
                            AdvertisingSet advertising = await peripheral.Broadcaster.StartAdvertisingAsync(
                                AdvertisingData.Empty,
                                TimeSpan.FromMilliseconds(100)
                            );
                            hosting.SetResult((peripheral, advertising));
                        }
                    )
                ),
            timeProvider: time
        );
        BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(token))[0].OpenAsync(token);
        (BleAdapter host, AdvertisingSet advertising) = await hosting.Task.WithWatchdog();
        return new MockHost(adapter, host, advertising, time);
    }

    /// <summary> Connects the adapter to the peripheral </summary>
    public Task<ConnectedPeripheral> ConnectAsync() =>
        Adapter.Central.ConnectAsync(
            Advertising.RandomAddress,
            cancellationToken: TestContext.Current.CancellationToken
        );

    /// <summary> Finds the characteristics of the hosted service, in the order they were built </summary>
    public static async Task<IReadOnlyList<RemoteGattCharacteristic>> DiscoverAsync(ConnectedPeripheral connection)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RemoteGattService service = await connection.DiscoverServiceAsync(ServiceUuid, token);
        return await service.DiscoverCharacteristicsAsync(token);
    }

    public ValueTask DisposeAsync() => Adapter.DisposeAsync();
}
