using System.Runtime.InteropServices.WindowsRuntime;
using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.WinRT.Connections;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace Darp.Ble.WinRT.Gatt;

/// <summary>
/// Goes on with a new native object once the peer's services changed and it was discovered again. Notifications stay with
/// the object they were enabled through: enabling them again brings them to the new one
/// </summary>
internal sealed class WinRTRemoteCharacteristic : IRemoteCharacteristicDriver
{
    private readonly WinRTConnectionDriver _connection;

    // Replaced once the services changed
    private GattCharacteristic _characteristic;

    // The one whose values count, with the handler attached; null until notifications are enabled
    private GattCharacteristic? _heard;

    // The discovery of the services after which notifications were turned on
    private int _enabledAfter;

    public WinRTRemoteCharacteristic(WinRTConnectionDriver connection, GattCharacteristic characteristic)
    {
        _connection = connection;
        _characteristic = characteristic;
        Uuid = BleUuid.FromGuid(characteristic.Uuid, inferType: true);
        Properties = WinRTMapping.ToProperties(characteristic.CharacteristicProperties);
    }

    public BleUuid Uuid { get; }

    public GattProperty Properties { get; private set; }

    /// <summary> After a new discovery of the services, as they may have changed </summary>
    public bool NotificationsMayBeOff => _enabledAfter != _connection.ServiceDiscoveries;

    /// <summary> Goes on with the object of a later discovery, as the earlier one may be closed </summary>
    public void Renew(GattCharacteristic characteristic)
    {
        _characteristic = characteristic;
        Properties = WinRTMapping.ToProperties(characteristic.CharacteristicProperties);
    }

    public async Task<byte[]> ReadAsync(GattRequest request)
    {
        GattReadResult result = await _connection
            .CallAsync(this, Uuid, () =>
                NativeCall.RunAsync(request, () => _characteristic.ReadValueAsync(BluetoothCacheMode.Uncached))
            )
            .ConfigureAwait(false);
        _connection.ThrowIfFailed(result.Status, result.ProtocolError, "read");
        return result.Value.ToArray();
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request)
    {
        GattWriteResult result = await _connection
            .CallAsync(this, Uuid, () =>
                NativeCall.RunAsync(request, () =>
                    _characteristic.WriteValueWithResultAsync(
                        value.ToArray().AsBuffer(),
                        GattWriteOption.WriteWithResponse
                    )
                )
            )
            .ConfigureAwait(false);
        _connection.ThrowIfFailed(result.Status, result.ProtocolError, "write");
    }

    /// <summary>
    /// Windows has no signal for buffer space: the write is handed off at once, and only waiting in the core's queue
    /// can be cancelled. The task completes with Windows' result; the bytes are copied before the call
    /// </summary>
    public async ValueTask WriteWithoutResponseAsync(
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken,
        CancellationToken connectionClosed
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        GattWriteResult result = await _connection
            .CallAsync(this, Uuid, () =>
                _characteristic
                    .WriteValueWithResultAsync(value.ToArray().AsBuffer(), GattWriteOption.WriteWithoutResponse)
                    .AsTask()
            )
            .ConfigureAwait(false);
        _connection.ThrowIfFailed(result.Status, result.ProtocolError, "write without response");
    }

    public async Task<IReadOnlyList<IRemoteDescriptorDriver>> DiscoverDescriptorsAsync(GattRequest request)
    {
        GattCharacteristic characteristic = _characteristic;
        GattDescriptorsResult result = await _connection
            .CallAsync(this, Uuid, () =>
                NativeCall.RunAsync(request, () => characteristic.GetDescriptorsAsync(BluetoothCacheMode.Uncached))
            )
            .ConfigureAwait(false);
        _connection.ThrowIfFailed(result.Status, result.ProtocolError, "discover descriptors");
        return _connection.WrapDescriptors(this, characteristic, result.Descriptors);
    }

    public async Task SetNotificationsAsync(bool enabled, GattRequest request)
    {
        int discoveries = _connection.ServiceDiscoveries;
        GattWriteResult result = await _connection
            .CallAsync(this, Uuid, () =>
            {
                // Before the CCCD write, so a value the peer sends right after enabling is not lost
                if (enabled)
                    Listen();
                return NativeCall.RunAsync(request, () =>
                    _characteristic.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(
                        enabled
                            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                            : GattClientCharacteristicConfigurationDescriptorValue.None
                    )
                );
            })
            .ConfigureAwait(false);
        _connection.ThrowIfFailed(result.Status, result.ProtocolError, "write the CCCD");
        _enabledAfter = discoveries;
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        // Else the value may be of what took over the handle
        if (_connection.IsFound(this))
            _connection.Sink.OnNotification(this, args.CharacteristicValue.ToArray());
    }

    /// <summary> Only one object has the handler, as Windows may report a value on several </summary>
    private void Listen()
    {
        if (_characteristic.Equals(_heard))
            return;
        Detach();
        _characteristic.ValueChanged += OnValueChanged;
        _heard = _characteristic;
    }

    public void Detach()
    {
        GattCharacteristic? heard = _heard;
        _heard = null;
        if (heard is null)
            return;
        try
        {
            heard.ValueChanged -= OnValueChanged;
        }
        catch (ObjectDisposedException)
        {
            // Windows closed it when the peer's services changed, so it reports nothing anymore
        }
    }
}
