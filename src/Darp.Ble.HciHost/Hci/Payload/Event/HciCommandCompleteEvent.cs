using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;

namespace Darp.Ble.Hci.Payload.Event;

[BinaryObject]
internal readonly partial record struct HciCommandCompleteEvent : IHciEvent<HciCommandCompleteEvent>
{
    /// <inheritdoc />
    public static HciEventCode EventCode => HciEventCode.HCI_Command_Complete;

    /// <summary> The Number of HCI Command packets which are allowed to be sent to the Controller from the Host. </summary>
    public required byte NumHciCommandPackets { get; init; }

    /// <summary> The Command_Opcode </summary>
    public required HciOpCode CommandOpCode { get; init; }

    /// <summary> This is the return parameter(s) for the command specified in the Command_Opcode event parameter. See each command’s definition for the list of return parameters associated with that command </summary>
    public required ReadOnlyMemory<byte> ReturnParameters { get; init; }
}
