using Darp.BinaryObjects;

namespace Darp.Ble.Hci.Payload.Event;

/// <summary> The HCI_Hardware_Error event reports that the controller failed. It lost its links and works again only after a reset </summary>
[BinaryObject]
internal readonly partial record struct HciHardwareErrorEvent : IHciEvent<HciHardwareErrorEvent>
{
    /// <inheritdoc />
    public static HciEventCode EventCode => HciEventCode.HCI_Hardware_Error;

    /// <summary> Hardware_Code. What it means is up to the manufacturer of the controller </summary>
    public required byte HardwareCode { get; init; }
}
