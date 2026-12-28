namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// A connection's wrappers of one kind of native GATT object, one per attribute, so every discovery returns the same ones.
/// An attribute is known by its handle and UUID in the same service or characteristic: once the peer changed its services,
/// another one may have taken over the handle, which gets its own wrapper. A rediscovered attribute keeps its wrapper and
/// native object: Windows may return the object the wrapper holds, so releasing the new one could close the wrapped one.
/// <see cref="FoundAttributes"/> learns what each discovery found. Once the connection ended it wraps nothing more: its
/// end hands every wrapper to disposal, and a discovery that completes later releases its native objects instead.
/// Generic over the native and wrapper types so the bookkeeping builds and is tested without Windows
/// </summary>
internal sealed class AttributeWrappers<TNative, TWrapper>
    where TWrapper : class
{
    private readonly FoundAttributes _found;
    private readonly Func<TNative, (ushort Handle, Guid Uuid)> _identify;
    private readonly Func<TNative, TWrapper> _wrap;
    private readonly Action<TNative> _release;
    private readonly Lock _lock = new();
    private readonly Dictionary<(object? Parent, ushort Handle, Guid Uuid), TWrapper> _wrappers = [];
    private bool _ended;

    /// <summary> Starts without wrappers </summary>
    /// <param name="found"> Which wrappers still stand for an attribute; shared by all kinds of a connection </param>
    /// <param name="identify"> The attribute handle and UUID of a native object </param>
    /// <param name="wrap"> Wraps a native object the first time its attribute shows up </param>
    /// <param name="release"> Releases a native object of a discovery that completed after the end </param>
    public AttributeWrappers(
        FoundAttributes found,
        Func<TNative, (ushort Handle, Guid Uuid)> identify,
        Func<TNative, TWrapper> wrap,
        Action<TNative> release
    )
    {
        _found = found;
        _identify = identify;
        _wrap = wrap;
        _release = release;
    }

    /// <summary> The wrappers of what a discovery returned; null once the connection ended </summary>
    /// <param name="natives"> The native objects, all the discovery found </param>
    /// <param name="parent"> The wrapper of the service or characteristic they belong to; null for services </param>
    public IReadOnlyList<TWrapper>? Wrap(IReadOnlyList<TNative> natives, object? parent = null)
    {
        // Under the lock, so a wrapper is either part of the end or never created
        lock (_lock)
        {
            if (_ended)
            {
                foreach (TNative native in natives)
                    _release(native);
                return null;
            }
            var wrappers = new TWrapper[natives.Count];
            var found = new (ushort Handle, object Wrapper)[natives.Count];
            for (var i = 0; i < natives.Count; i++)
            {
                TNative native = natives[i];
                (ushort handle, Guid uuid) = _identify(native);
                if (!_wrappers.TryGetValue((parent, handle, uuid), out TWrapper? wrapper))
                {
                    wrapper = _wrap(native);
                    _wrappers.Add((parent, handle, uuid), wrapper);
                }
                wrappers[i] = wrapper;
                found[i] = (handle, wrapper);
            }
            _found.Update(parent, found);
            return wrappers;
        }
    }

    /// <summary> The connection ended; returns every wrapper handed out, for the caller to release </summary>
    public IReadOnlyList<TWrapper> End()
    {
        lock (_lock)
        {
            _ended = true;
            return [.. _wrappers.Values];
        }
    }
}
