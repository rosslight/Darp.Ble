using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Hci.Package;

namespace Darp.Ble.Hci.Transport;

/// <summary> The controller sent a type byte that starts no packet the host can receive </summary>
/// <param name="type"> The byte </param>
/// <param name="remaining"> The bytes that were received after it </param>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Only the packet reader creates it"
)]
internal sealed class InvalidH4PacketTypeException(HciPacketType type, ReadOnlySpan<byte> remaining)
    : InvalidOperationException($"Received invalid packet type: {type}. This is not supported")
{
    /// <summary> The byte </summary>
    public HciPacketType Type { get; } = type;

    /// <summary> The bytes that were received after it, in hex </summary>
    public string Remaining { get; } = Convert.ToHexString(remaining);
}
