using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.HciHost.Connections;

namespace Darp.Ble.HciHost.Gatt;

/// <summary> A descriptor of the peer </summary>
internal sealed class HciHostRemoteDescriptor(HciHostConnectionDriver connection, ushort handle, BleUuid uuid)
    : HciHostRemoteAttribute(connection, handle, uuid),
        IRemoteDescriptorDriver
{
    public Task<byte[]> ReadAsync(GattRequest request) => Connection.ReadAsync(this, request);

    public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) =>
        Connection.WriteAsync(this, value, request);
}
