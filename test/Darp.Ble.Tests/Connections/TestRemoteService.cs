using Darp.Ble.Backends;
using Darp.Ble.Data;

namespace Darp.Ble.Tests.Connections;

internal sealed class TestRemoteService(IRemoteCharacteristicDriver characteristic) : IRemoteServiceDriver
{
    private readonly IRemoteCharacteristicDriver _characteristic = characteristic;

    public BleUuid Uuid { get; } = BleUuid.FromUInt16(0x180F);

    public Task<IReadOnlyList<IRemoteCharacteristicDriver>> DiscoverCharacteristicsAsync(GattRequest request) =>
        Task.FromResult<IReadOnlyList<IRemoteCharacteristicDriver>>([_characteristic]);
}
