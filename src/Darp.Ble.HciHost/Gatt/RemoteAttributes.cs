using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Data;
using Darp.Ble.Gatt;

namespace Darp.Ble.HciHost.Gatt;

/// <summary> The attributes of the peer as the last discoveries found them, and which object stands for each </summary>
/// <remarks>
/// An object stands for the attribute with its handle and UUID in the same service or characteristic. A discovery that finds
/// the attribute again returns the same object. One that covers the handle and does not find it, or finds the service or
/// characteristic around it gone or ending before it, leaves the object without an attribute for good: its operations fail
/// instead of reaching whatever took over the handle, also when the service or characteristic grows again
/// </remarks>
internal sealed class RemoteAttributes
{
    // Guards the map and where its attributes lie: a discovery changes them while writes without response and the read
    // loop look attributes up
    private readonly Lock _lock = new();

    // Only the attributes that are still there: each one belongs to a parent that is in here too and reaches up to it
    private readonly Dictionary<ushort, HciHostRemoteAttribute> _byHandle = [];

    /// <summary> Takes over what a discovery of the services, characteristics or descriptors in a handle range found </summary>
    /// <param name="parent"> The service or characteristic they belong to; null for services </param>
    /// <param name="start"> The first handle of the range </param>
    /// <param name="end"> The last handle of the range </param>
    /// <param name="found"> The attributes, each with its UUID as value </param>
    /// <param name="create"> Creates the object of an attribute that was not known </param>
    /// <returns> The objects of the attributes, in their order </returns>
    public T[] Update<T>(
        HciHostRemoteAttribute? parent,
        ushort start,
        ushort end,
        IReadOnlyList<DiscoveredAttribute> found,
        Func<ushort, BleUuid, T> create
    )
        where T : HciHostRemoteAttribute
    {
        var attributes = new T[found.Count];
        lock (_lock)
        {
            for (var i = 0; i < found.Count; i++)
            {
                ushort handle = found[i].Handle;
                BleUuid uuid = BleUuid.Read(found[i].Value.Span);
                T attribute =
                    _byHandle.GetValueOrDefault(handle) is T known
                    && known.Uuid == uuid
                    && ReferenceEquals(known.Parent, parent)
                        ? known
                        : create(handle, uuid);
                attribute.Parent = parent;
                attribute.EndHandle = found[i].EndHandle;
                attributes[i] = attribute;
            }
            foreach (T old in _byHandle.Values.OfType<T>().Where(a => a.Handle >= start && a.Handle <= end).ToArray())
                _byHandle.Remove(old.Handle);
            foreach (T attribute in attributes)
                _byHandle[attribute.Handle] = attribute;
            // A service or characteristic that is gone or shrank takes what it no longer holds with it
            foreach (HciHostRemoteAttribute lost in _byHandle.Values.Where(a => !IsInItsParent(a)).ToArray())
                _byHandle.Remove(lost.Handle);
        }
        return attributes;
    }

    /// <summary> The handle for a request to the attribute </summary>
    /// <exception cref="GattException"> A later discovery no longer found the attribute (<see cref="GattErrorKind.NotFound"/>) </exception>
    public ushort HandleOf(HciHostRemoteAttribute attribute)
    {
        if (IsFound(attribute))
            return attribute.Handle;
        throw new GattException(
            GattErrorKind.NotFound,
            $"The peer's services changed and {attribute.Uuid} is no longer at handle 0x{attribute.Handle:X4}; discover it again"
        );
    }

    /// <summary> The last handle that belongs to the attribute; the service around it may have shrunk since it was found </summary>
    public ushort EndOf(HciHostRemoteAttribute attribute)
    {
        lock (_lock)
            return EndOfCore(attribute);
    }

    /// <summary> The known attributes of a kind </summary>
    public T[] Get<T>()
        where T : HciHostRemoteAttribute
    {
        lock (_lock)
            return [.. _byHandle.Values.OfType<T>()];
    }

    /// <summary> Whether the attribute is still there, as far as the last discoveries tell </summary>
    public bool IsFound(HciHostRemoteAttribute attribute)
    {
        lock (_lock)
            return IsKnown(attribute);
    }

    /// <summary> The attribute of the kind at a handle, if a discovery found one </summary>
    public bool TryFind<T>(ushort handle, [NotNullWhen(true)] out T? attribute)
        where T : HciHostRemoteAttribute
    {
        lock (_lock)
        {
            attribute = _byHandle.GetValueOrDefault(handle) as T;
            return attribute is not null;
        }
    }

    /// <summary> Called under <see cref="_lock"/> </summary>
    private bool IsKnown(HciHostRemoteAttribute attribute) =>
        ReferenceEquals(_byHandle.GetValueOrDefault(attribute.Handle), attribute);

    /// <summary> Called under <see cref="_lock"/> </summary>
    private bool IsInItsParent(HciHostRemoteAttribute attribute) =>
        attribute.Parent is not { } parent
        || (
            attribute.Handle > parent.Handle
            && attribute.Handle <= EndOfCore(parent)
            && IsKnown(parent)
            && IsInItsParent(parent)
        );

    /// <summary> Called under <see cref="_lock"/> </summary>
    private static ushort EndOfCore(HciHostRemoteAttribute attribute) =>
        attribute.Parent is { } parent ? Math.Min(attribute.EndHandle, EndOfCore(parent)) : attribute.EndHandle;
}
