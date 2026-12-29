namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// A connection's wrappers of one kind of native GATT object, one per attribute, so every discovery returns the same ones.
/// An attribute is known by its handle and UUID in the same service or characteristic: once the peer changed its services,
/// another one may have taken over the handle, which gets its own wrapper. A rediscovered attribute keeps its wrapper, and
/// also its native object as long as the source is the same, so discovering often costs nothing that stays. From another
/// source the wrapper gets the new object, as the earlier one may be closed; what was found through that one may still use
/// it, so it is released at the end only.
/// <see cref="FoundAttributes"/> learns what each discovery found. Once the connection ended it wraps nothing more: its
/// end hands out what is to be released, and a discovery that completes later releases its native objects instead.
/// Generic over the native and wrapper types so the bookkeeping builds and is tested without Windows
/// </summary>
internal sealed class AttributeWrappers<TNative, TWrapper>
    where TNative : notnull
    where TWrapper : class
{
    private readonly FoundAttributes _found;
    private readonly Func<TNative, (ushort Handle, Guid Uuid)> _identify;
    private readonly Func<TNative, TWrapper> _wrap;
    private readonly Action<TWrapper, TNative> _renew;
    private readonly Action<TNative>? _release;
    private readonly Lock _lock = new();
    private readonly Dictionary<
        (object? Parent, ushort Handle, Guid Uuid),
        (TWrapper Wrapper, object Source)
    > _wrappers = [];

    // The ones to release at the end. A set, as Windows may return an object again
    private readonly HashSet<TNative> _natives = [];
    private bool _ended;

    /// <summary> Starts without wrappers </summary>
    /// <param name="found"> Which wrappers still stand for an attribute; shared by all kinds of a connection </param>
    /// <param name="identify"> The attribute handle and UUID of a native object </param>
    /// <param name="wrap"> Wraps a native object the first time its attribute shows up </param>
    /// <param name="renew"> Gives a wrapper the native object that replaces the one it has </param>
    /// <param name="release"> Releases a native object no wrapper gets; null when it holds nothing </param>
    public AttributeWrappers(
        FoundAttributes found,
        Func<TNative, (ushort Handle, Guid Uuid)> identify,
        Func<TNative, TWrapper> wrap,
        Action<TWrapper, TNative> renew,
        Action<TNative>? release
    )
    {
        _found = found;
        _identify = identify;
        _wrap = wrap;
        _renew = renew;
        _release = release;
    }

    /// <summary> The wrappers of what a discovery returned; null once the connection ended </summary>
    /// <param name="natives"> The native objects, all the discovery found </param>
    /// <param name="source"> What the native objects are good for as long as it stays equal, e.g. the native object they were found through </param>
    /// <param name="parent"> The wrapper of the service or characteristic they belong to; null for services </param>
    public IReadOnlyList<TWrapper>? Wrap(IReadOnlyList<TNative> natives, object source, object? parent = null)
    {
        // Under the lock, so a wrapper is either part of the end or never created
        lock (_lock)
        {
            if (_ended)
            {
                foreach (TNative native in natives)
                    _release?.Invoke(native);
                return null;
            }
            var wrappers = new TWrapper[natives.Count];
            var found = new (ushort Handle, object Wrapper)[natives.Count];
            for (var i = 0; i < natives.Count; i++)
            {
                TNative native = natives[i];
                (ushort handle, Guid uuid) = _identify(native);
                wrappers[i] = Wrap(native, source, (parent, handle, uuid));
                found[i] = (handle, wrappers[i]);
            }
            _found.Update(parent, found);
            return wrappers;
        }
    }

    private TWrapper Wrap(TNative native, object source, (object? Parent, ushort Handle, Guid Uuid) attribute)
    {
        bool isKnown = _wrappers.TryGetValue(attribute, out (TWrapper Wrapper, object Source) known);
        if (isKnown && known.Source.Equals(source))
        {
            if (_release is not null && !_natives.Contains(native))
                _release(native);
            return known.Wrapper;
        }
        if (_release is not null)
            _natives.Add(native);
        if (isKnown)
            _renew(known.Wrapper, native);
        TWrapper wrapper = isKnown ? known.Wrapper : _wrap(native);
        _wrappers[attribute] = (wrapper, source);
        return wrapper;
    }

    /// <summary> The connection ended; returns every wrapper handed out, and every native object the caller has to release </summary>
    public (IReadOnlyList<TWrapper> Wrappers, IReadOnlyList<TNative> Natives) End()
    {
        lock (_lock)
        {
            _ended = true;
            return ([.. _wrappers.Values.Select(known => known.Wrapper)], [.. _natives]);
        }
    }
}
