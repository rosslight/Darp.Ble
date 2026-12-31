using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Mock.Connections;

namespace Darp.Ble.Mock.Gatt;

/// <summary> A characteristic of a mock peripheral, as its central discovers it; requests reach the peripheral's handlers </summary>
internal sealed class MockRemoteCharacteristic(MockLink link, GattCharacteristicDefinition definition)
    : IRemoteCharacteristicDriver
{
    private readonly MockLink _link = link;
    private readonly GattCharacteristicDefinition _definition = definition;

    public BleUuid Uuid => _definition.Uuid;

    public GattProperty Properties => _definition.Properties;

    public bool NotificationsMayBeOff => false;

    public Task<byte[]> ReadAsync(GattRequest request) => _link.ReadAsync(_definition, request);

    public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) =>
        _link.WriteAsync(_definition, value, request);

    public Task SetNotificationsAsync(bool enabled, GattRequest request) =>
        _link.SetSubscribedAsync(_definition, enabled, request);

    /// <summary> Accepted once the peripheral has it, usually at once; its handler runs without the central waiting for it </summary>
    public ValueTask WriteWithoutResponseAsync(
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    ) => _link.WriteWithoutResponseAsync(_definition, value, cancellationToken, connectionClosed);

    public Task<IReadOnlyList<IRemoteDescriptorDriver>> DiscoverDescriptorsAsync(GattRequest request) =>
        Task.FromResult<IReadOnlyList<IRemoteDescriptorDriver>>([
            .. _definition.Descriptors.Select(_link.GetDescriptor),
        ]);
}
