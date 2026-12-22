using Darp.Ble.Backends;
using Darp.Ble.Data;

namespace Darp.Ble.WinRT.Connections;

/// <summary> A central's connection to this app's services: one per device for as long as its sessions last </summary>
internal sealed class WinRTCentralLink(string deviceId, BleAddress address) : ICentralConnectionDriver
{
    /// <summary> Windows' id of the device; opaque </summary>
    public string DeviceId { get; } = deviceId;

    public BleAddress Address { get; } = address;

    /// <summary> The default until Windows reports the MTU of a session </summary>
    public int Mtu { get; private set; } = 23;

    /// <summary> Keeps the largest MTU a session of the device reported: an MTU never shrinks. Called under the driver's lock </summary>
    public void GrowMtu(int mtu) => Mtu = Math.Max(Mtu, mtu);
}
