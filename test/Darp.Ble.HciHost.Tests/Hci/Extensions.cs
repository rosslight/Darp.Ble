using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;

namespace Darp.Ble.HciHost.Tests.Hci;

public static class Extensions
{
    public static bool TryWriteLittleEndian<T>(this T encodable, Span<byte> destination)
        where T : IBinaryWritable => encodable.TryWriteLittleEndian(destination);

    public static int GetByteCount<T>(this T encodable)
        where T : IBinaryWritable => encodable.GetByteCount();

    public static bool TryReadLittleEndian<T>(
        ReadOnlySpan<byte> memory,
        [NotNullWhen(true)] out T? result,
        out int decoded
    )
        where T : IBinaryReadable<T> => T.TryReadLittleEndian(memory, out result, out decoded);
}
