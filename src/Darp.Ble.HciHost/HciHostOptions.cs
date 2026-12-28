using Darp.Ble.Data;
using Darp.Ble.Hci;

namespace Darp.Ble.HciHost;

/// <summary> Options of one HCI adapter, e.g. on a given serial port or stream </summary>
public sealed class HciHostOptions
{
    /// <summary> The adapter's name, shown in <see cref="BleAdapterInfo.Name"/>; for a serial port the port name when null </summary>
    public string? Name { get; set; }

    /// <summary> The random address the adapter starts with; a new random static address when null </summary>
    public BleAddress? RandomAddress { get; set; }

    /// <summary> How long the controller may take to answer a command it got; 2 s by default </summary>
    /// <remarks>
    /// Has to be more than zero and at most 30 days. A controller that takes longer counts as lost: the adapter is over with
    /// everything on it, see <see cref="BleAdapter.Closed"/>. The wait of a command for its turn does not count.
    /// The time runs on while the process is stopped, e.g. at a breakpoint, or while a callback blocks. When that takes longer
    /// than this, the adapter can be over although the controller works
    /// </remarks>
    public TimeSpan CommandTimeout { get; set; } = HciSettings.Default.CommandTimeout;

    /// <summary> Whether the adapter serves the GATT service with Service Changed and Database Hash; true by default </summary>
    /// <remarks> Without it, centrals cannot learn that services changed, as with devices that do not serve it </remarks>
    public bool IncludeGattService { get; set; } = true;
}
