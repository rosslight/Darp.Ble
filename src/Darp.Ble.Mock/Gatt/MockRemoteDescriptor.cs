using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Mock.Connections;

namespace Darp.Ble.Mock.Gatt;

/// <summary> A descriptor of a mock peripheral, as its central discovers it; requests reach the peripheral's handlers </summary>
internal sealed class MockRemoteDescriptor(MockLink link, GattDescriptorDefinition definition) : IRemoteDescriptorDriver
{
    private readonly MockLink _link = link;
    private readonly GattDescriptorDefinition _definition = definition;

    public BleUuid Uuid => _definition.Uuid;

    public Task<byte[]> ReadAsync(GattRequest request) => _link.ReadAsync(_definition, request);

    public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) =>
        _link.WriteAsync(_definition, value, request);
}
