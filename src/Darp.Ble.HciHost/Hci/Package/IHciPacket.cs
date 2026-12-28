using Darp.BinaryObjects;

namespace Darp.Ble.Hci.Package;

/// <summary> An abstract hci packet </summary>
internal interface IHciPacket : IBinaryWritable
{
    /// <summary> The type of the packet </summary>
    HciPacketType PacketType { get; }
}
