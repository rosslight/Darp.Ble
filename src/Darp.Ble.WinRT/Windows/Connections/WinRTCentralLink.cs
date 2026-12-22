using Darp.Ble.Backends;
using Darp.Ble.Data;

namespace Darp.Ble.WinRT.Connections;

/// <summary> A central's connection to this app's services: one per device for as long as its sessions last </summary>
internal sealed class WinRTCentralLink(string deviceId, BleAddress address) : ICentralConnectionDriver
{
    private readonly Lock _lock = new();

    // The default until Windows reports the MTU of a session
    private int _mtu = 23;

    /// <summary> Windows' id of the device; opaque </summary>
    public string DeviceId { get; } = deviceId;

    public BleAddress Address { get; } = address;

    public int Mtu
    {
        get
        {
            lock (_lock)
                return _mtu;
        }
    }

    /// <summary> Keeps the largest MTU a session of the device reported: an MTU never shrinks </summary>
    public void GrowMtu(int mtu)
    {
        lock (_lock)
            _mtu = Math.Max(_mtu, mtu);
    }
}
