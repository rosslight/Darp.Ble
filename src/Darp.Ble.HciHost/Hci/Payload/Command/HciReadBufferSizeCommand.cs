using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;

namespace Darp.Ble.Hci.Payload.Command;

/// <summary>
/// This command reads the size and number of the buffers for ACL and synchronous data, which BR/EDR and LE share when the Controller has none for LE alone.
/// Produces a <see cref="HciCommandCompleteEvent{TParameters}"/> with <see cref="HciReadBufferSizeResult"/>
/// </summary>
/// <remarks> Core Vol 4 Part E 7.4.5 </remarks>
[BinaryObject]
internal readonly partial record struct HciReadBufferSizeCommand : IHciCommand
{
    /// <inheritdoc />
    public static HciOpCode OpCode => HciOpCode.HCI_Read_Buffer_Size;
}
