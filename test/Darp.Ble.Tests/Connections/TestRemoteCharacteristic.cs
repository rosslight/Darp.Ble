using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;

namespace Darp.Ble.Tests.Connections;

/// <summary> A characteristic whose operations wait until the test answers or accepts them </summary>
internal sealed class TestRemoteCharacteristic(TestConnectionDriver connection) : IRemoteCharacteristicDriver
{
    private readonly TestConnectionDriver _connection = connection;

    public BleUuid Uuid { get; } = BleUuid.FromUInt16(0x2A19);

    public GattProperty Properties => GattProperty.Read | GattProperty.WriteWithoutResponse | GattProperty.Notify;

    public bool NotificationsMayBeOff => false;

    public async Task<byte[]> ReadAsync(GattRequest request) =>
        (byte[]?)await _connection.HandOver("read", request).Done.ConfigureAwait(false) ?? [];

    public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) =>
        throw new NotSupportedException("Not used by the tests");

    public Task<IReadOnlyList<IRemoteDescriptorDriver>> DiscoverDescriptorsAsync(GattRequest request) =>
        throw new NotSupportedException("Not used by the tests");

    public Task SetNotificationsAsync(bool enabled, GattRequest request) =>
        _connection.HandOver(enabled ? "enable" : "disable", request).Done;

    public ValueTask WriteWithoutResponseAsync(
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    ) => new(_connection.HandOver("command", request: null).Done);
}
