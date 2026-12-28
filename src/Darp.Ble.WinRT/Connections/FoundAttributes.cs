namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// Which wrappers of a connection stand for an attribute the peer still has, as far as the last discoveries tell.
/// A wrapper is gone once a discovery of its service or characteristic no longer finds it, another attribute was found at
/// its handle, or the service or characteristic around it is gone. Its native object might reach whatever took over the
/// handle, so the connection fails its operations
/// </summary>
internal sealed class FoundAttributes
{
    // Discoveries change the map while writes without response and notifications look wrappers up
    private readonly Lock _lock = new();
    private readonly Dictionary<object, (object? Parent, ushort Handle)> _found = [];

    /// <summary> Takes over what a discovery of all services, characteristics or descriptors of a parent found </summary>
    /// <param name="parent"> The wrapper of the service or characteristic they belong to; null for services </param>
    /// <param name="found"> The wrappers, each with the handle of its attribute </param>
    public void Update(object? parent, IReadOnlyCollection<(ushort Handle, object Wrapper)> found)
    {
        HashSet<ushort> handles = [.. found.Select(attribute => attribute.Handle)];
        lock (_lock)
        {
            foreach ((object wrapper, (object? itsParent, ushort handle)) in _found)
            {
                // Removing while enumerating is allowed for a dictionary
                if (ReferenceEquals(itsParent, parent) || handles.Contains(handle))
                    _found.Remove(wrapper);
            }
            foreach ((ushort handle, object wrapper) in found)
                _found[wrapper] = (parent, handle);
        }
    }

    /// <summary> Whether the attribute is still there, as far as the last discoveries tell </summary>
    public bool Contains(object wrapper)
    {
        lock (_lock)
        {
            for (object? current = wrapper; current is not null; )
            {
                if (!_found.TryGetValue(current, out (object? Parent, ushort Handle) attribute))
                    return false;
                current = attribute.Parent;
            }
            return true;
        }
    }
}
