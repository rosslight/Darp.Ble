using Darp.BinaryObjects;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.Hci.Payload.Result;

/// <summary> Response to <see cref="HciReadBufferSizeCommand"/> </summary>
[BinaryObject]
internal readonly partial record struct HciReadBufferSizeResult
{
    /// <summary> Whether the controller accepted the command </summary>
    public required HciCommandStatus Status { get; init; }

    /// <summary> The ACL_Data_Packet_Length: the maximum length of the data of an ACL packet the Controller accepts </summary>
    public required ushort AclDataPacketLength { get; init; }

    /// <summary> The Synchronous_Data_Packet_Length: the maximum length of the data of a synchronous packet the Controller accepts </summary>
    public required byte SynchronousDataPacketLength { get; init; }

    /// <summary> The Total_Num_ACL_Data_Packets: the number of ACL packets the Controller can buffer </summary>
    public required ushort TotalNumAclDataPackets { get; init; }

    /// <summary> The Total_Num_Synchronous_Data_Packets: the number of synchronous packets the Controller can buffer </summary>
    public required ushort TotalNumSynchronousDataPackets { get; init; }
}
