namespace Darp.Ble.HciHost.Gatt;

/// <summary> An attribute as a discovery's answer lists it </summary>
/// <param name="Handle"> Its handle </param>
/// <param name="EndHandle"> The last handle that belongs to it: the end of a service, else its own </param>
/// <param name="Value"> What the answer tells about it: the value of a declaration, or the UUID of a descriptor </param>
internal readonly record struct DiscoveredAttribute(ushort Handle, ushort EndHandle, ReadOnlyMemory<byte> Value);
