using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Mock;
using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.HciHost.Tests.Scenarios;

/// <summary> The backends that behave the same </summary>
public enum Backend
{
    Mock,
    HciHost,
}

/// <summary>
/// Two adapters of one backend: one hosts a service and advertises, the other one connected to it. The scenarios use
/// nothing but the public API of both
/// </summary>
internal sealed class ScenarioLink : IAsyncDisposable
{
    public const ushort ServiceUuid = 0x180F;

    private readonly FakeAir? _air;

    private ScenarioLink(Adapters adapters, AdvertisingSet advertising, ConnectedPeripheral connection)
    {
        _air = adapters.Air;
        Host = adapters.Host;
        Central = adapters.Central;
        Time = adapters.Time;
        Advertising = advertising;
        Connection = connection;
        ConnectedCentral = Host.Peripheral.ConnectedCentrals.Single();
    }

    /// <summary> The adapter that hosts the service </summary>
    public BleAdapter Host { get; }

    /// <summary> The adapter that connected to it </summary>
    public BleAdapter Central { get; }

    /// <summary> The clock of the central </summary>
    public FakeTimeProvider Time { get; }

    /// <summary> The set the central connected through </summary>
    public AdvertisingSet Advertising { get; }

    /// <summary> The connection as the central sees it </summary>
    public ConnectedPeripheral Connection { get; }

    /// <summary> The connection as the host sees it </summary>
    public ConnectedCentral ConnectedCentral { get; }

    /// <summary> Opens both adapters, hosts the service and connects </summary>
    public static async Task<ScenarioLink> ConnectAsync(Backend backend, Action<LocalGattServiceBuilder> build)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        Adapters adapters = backend is Backend.Mock ? await OpenMockAsync(token) : await OpenHciHostAsync();
        var service = new LocalGattServiceBuilder(ServiceUuid);
        build(service);
        await adapters.Host.Peripheral.AddServiceAsync(service, token);
        AdvertisingSet advertising = await adapters.Host.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: token
        );
        ConnectedPeripheral connection = await adapters.Central.Central.ConnectAsync(
            advertising.RandomAddress,
            cancellationToken: token
        );
        return new ScenarioLink(adapters, advertising, connection);
    }

    /// <summary> Finds the characteristics of the hosted service, in the order they were built </summary>
    public async Task<IReadOnlyList<RemoteGattCharacteristic>> DiscoverAsync()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        RemoteGattService service = await Connection.DiscoverServiceAsync(ServiceUuid, token);
        return await service.DiscoverCharacteristicsAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        await Central.DisposeAsync();
        await Host.DisposeAsync();
        if (_air is not null)
            await _air.DisposeAsync();
    }

    private static async Task<Adapters> OpenMockAsync(CancellationToken token)
    {
        var time = new FakeTimeProvider();
        var opened = new TaskCompletionSource<BleAdapter>();
        var manager = new BleManager(
            builder =>
                builder.AddMock(options =>
                    options.AddPeripheral(
                        (host, _) =>
                        {
                            opened.SetResult(host);
                            return Task.CompletedTask;
                        }
                    )
                ),
            timeProvider: time
        );
        BleAdapter central = await (await manager.EnumerateAdaptersAsync(token))[0].OpenAsync(token);
        return new Adapters(await opened.Task, central, time, Air: null);
    }

    private static async Task<Adapters> OpenHciHostAsync()
    {
        BleAddress address = BleAddress.NewRandomStaticAddress();
        var air = new FakeAir(address);
        // The clock of the host stands still, so a timeout is the central's
        var time = new FakeTimeProvider();
        BleAdapter host = await HciAdapter.OpenAsync(air.Host);
        BleAdapter central = await HciAdapter.OpenAsync(air.Central, time, options => options.RandomAddress = address);
        return new Adapters(host, central, time, air);
    }

    private sealed record Adapters(BleAdapter Host, BleAdapter Central, FakeTimeProvider Time, FakeAir? Air);
}
