using Darp.Ble.Data;
using Darp.Ble.HciHost.Connections;

namespace Darp.Ble.HciHost.Gatt;

/// <summary> An attribute of the peer an app holds an object for: a service, a characteristic's value or a descriptor </summary>
internal abstract class HciHostRemoteAttribute(HciHostConnectionDriver connection, ushort handle, BleUuid uuid)
{
    /// <summary> The connection the attribute was found on </summary>
    protected HciHostConnectionDriver Connection { get; } = connection;

    /// <summary> Its handle; requests take it from <see cref="RemoteAttributes.HandleOf"/>, which knows whether it still holds </summary>
    public ushort Handle { get; } = handle;

    public BleUuid Uuid { get; } = uuid;

    /// <summary> The last handle that belongs to it, as the discovery that found it saw it; requests take it from <see cref="RemoteAttributes.EndOf"/> </summary>
    public ushort EndHandle { get; set; }

    /// <summary> The service of a characteristic or the characteristic of a descriptor; set by <see cref="RemoteAttributes"/> </summary>
    public HciHostRemoteAttribute? Parent { get; set; }
}
