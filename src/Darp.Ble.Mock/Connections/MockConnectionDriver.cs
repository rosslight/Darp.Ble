using Darp.Ble.Backends;

namespace Darp.Ble.Mock.Connections;

/// <summary> The central's side of a mock link; the peripheral answers at once </summary>
internal sealed class MockConnectionDriver(MockLink link) : IConnectionDriver
{
    /// <summary> The largest MTU the mock peripheral accepts, as many controllers do </summary>
    private const int PeripheralMtu = 247;

    private readonly MockLink _link = link;

    public Task<int> ExchangeMtuAsync(int clientMtu, GattRequest request)
    {
        int mtu = Math.Min(clientMtu, PeripheralMtu);
        _link.Mtu = mtu;
        return Task.FromResult(mtu);
    }

    /// <summary> The GAP and GATT services first, as on a real peripheral, then the added primary services </summary>
    public Task<IReadOnlyList<IRemoteServiceDriver>> DiscoverServicesAsync(GattRequest request) =>
        Task.FromResult<IReadOnlyList<IRemoteServiceDriver>>([
            _link.GapService,
            .. (_link.GattService is { } gatt ? [gatt] : Array.Empty<IRemoteServiceDriver>()),
            .. _link.PeripheralDriver.Services.Where(service => service.IsPrimary).Select(_link.GetService),
        ]);

    public Task DisconnectAsync()
    {
        _link.DisconnectFromCentral();
        return Task.CompletedTask;
    }

    // The link holds nothing once it is down
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
