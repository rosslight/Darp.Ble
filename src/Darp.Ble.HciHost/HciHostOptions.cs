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

    /// <summary> How long the controller may take to answer a command, including the wait for its turn; 5 s by default </summary>
    /// <remarks>
    /// Has to be more than zero and at most 30 days. A command may take longer when an earlier one of the same kind got no
    /// answer: it is held back up to one and a half times as long, which does not count
    /// </remarks>
    public TimeSpan CommandTimeout { get; set; } = HciSettings.Default.CommandTimeout;

    /// <summary> Whether the adapter serves the GATT service with Service Changed and Database Hash; true by default </summary>
    /// <remarks> Without it, centrals cannot learn that services changed, as with devices that do not serve it </remarks>
    public bool IncludeGattService { get; set; } = true;
}
