using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.WinRT.Connections;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace Darp.Ble.WinRT.Gatt;

internal sealed class WinRTRemoteService(WinRTConnectionDriver connection, GattDeviceService service)
    : IRemoteServiceDriver
{
    private readonly WinRTConnectionDriver _connection = connection;

    // Replaced once the services changed. The connection owns it
    private GattDeviceService _service = service;

    public BleUuid Uuid { get; } = BleUuid.FromGuid(service.Uuid, inferType: true);

    /// <summary> One Windows call; Windows reads the pages itself, so an abandoned request cannot stop between them </summary>
    public async Task<IReadOnlyList<IRemoteCharacteristicDriver>> DiscoverCharacteristicsAsync(GattRequest request)
    {
        GattDeviceService native = _service;
        GattCharacteristicsResult result = await _connection
            .CallAsync(this, Uuid, () =>
                NativeCall.RunAsync(request, () => native.GetCharacteristicsAsync(BluetoothCacheMode.Uncached))
            )
            .ConfigureAwait(false);
        _connection.ThrowIfFailed(result.Status, result.ProtocolError, "discover characteristics");
        return _connection.WrapCharacteristics(this, native, result.Characteristics);
    }

    /// <summary> Goes on with the object of a later discovery, as the earlier one may be closed </summary>
    public void Renew(GattDeviceService service) => _service = service;
}
