using Darp.BinaryObjects;

namespace Darp.Ble.Hci.Payload.Event;

/// <summary> The HCI_Number_Of_Completed_Packets event is used by the Controller to indicate to the Host how many HCI Data packets or HCI ISO Data packets have been completed for each Handle since the previous HCI_Number_Of_Completed_Packets event was sent to the Host </summary>
/// <seealso href="https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/Core-60/out/en/host-controller-interface/host-controller-interface-functional-specification.html#UUID-ca477bbf-f878-bda9-4eab-174c458d7a94"/>
[BinaryObject]
internal readonly partial record struct HciNumberOfCompletedPacketsEvent : IHciEvent<HciNumberOfCompletedPacketsEvent>
{
    /// <inheritdoc />
    public static HciEventCode EventCode => HciEventCode.HCI_Number_Of_Completed_Packets;

    /// <summary> The number of Handles and Num_HCI_Data_Packets parameters pairs contained in this event. </summary>
    public required byte NumHandles { get; init; }

    /// <summary> Connection_Handle or BIS_Handle </summary>
    [BinaryElementCount(nameof(NumHandles))]
    public required HciNumberOfCompletedPackets[] Handles { get; init; }
}
