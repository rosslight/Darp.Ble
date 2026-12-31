using Darp.Ble.WinRT.Connections;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary>
/// Every native GATT object of a connection has one owner, also when a discovery completes after the end. A wrapper keeps
/// the one it has until a discovery comes from another source, as Windows closes it when the peer changes its services
/// </summary>
public sealed class AttributeWrappersTests
{
    private readonly List<Native> _released = [];
    private readonly FoundAttributes _found = new();
    private readonly AttributeWrappers<Native, Wrapper> _wrappers;

    public AttributeWrappersTests() => _wrappers = Create();

    private AttributeWrappers<Native, Wrapper> Create() =>
        new(_found, n => (n.Handle, n.Uuid), n => new Wrapper(n), (wrapper, n) => wrapper.Native = n, _released.Add);

    [Fact]
    public void ARediscoveredAttribute_KeepsItsWrapperAndNativeObject_AndTheNewOneIsReleased()
    {
        var first = new Native(1);
        var again = new Native(1);
        Wrapper wrapper = Single(_wrappers, first);

        Single(_wrappers, again).ShouldBeSameAs(wrapper);
        // Windows may return an object it returned before
        Single(_wrappers, first).ShouldBeSameAs(wrapper);

        wrapper.Native.ShouldBeSameAs(first);
        _released.ShouldBe([again]);
        _wrappers.End().Natives.ShouldBe([first]);
    }

    [Fact]
    public void AnAttributeFromAnotherSource_KeepsItsWrapper_WhichGoesOnWithTheNewNativeObject()
    {
        var first = new Native(1);
        var again = new Native(1);
        var later = new Native(1);
        Wrapper wrapper = Single(_wrappers, first);

        Single(_wrappers, again, source: 1).ShouldBeSameAs(wrapper);
        Single(_wrappers, later, source: 1).ShouldBeSameAs(wrapper);

        wrapper.Native.ShouldBeSameAs(again);
        // What was found through the first one still uses it
        _released.ShouldBe([later]);
        _wrappers.End().Natives.ShouldBe([first, again], ignoreOrder: true);
    }

    /// <summary>
    /// The peer changed its services, and a discovery finds something else at the handle. The native object of the old one
    /// may reach the new attribute, so its operations must fail
    /// </summary>
    [Fact]
    public void AnAttributeThatTookOverAHandle_GetsItsOwnWrapper_AndTheOldOneIsGone()
    {
        Wrapper service = Single(_wrappers, new Native(1));
        AttributeWrappers<Native, Wrapper> characteristics = Create();
        Wrapper first = Single(characteristics, new Native(2), service);
        Wrapper descriptor = Single(Create(), new Native(4), first);

        // Of another kind, then of the same kind
        characteristics.Wrap([new Native(2), new Native(4, uuid: 2)], source: 0, service);
        _found.Contains(first).ShouldBeTrue();
        _found.Contains(descriptor).ShouldBeFalse();
        var native = new Native(2, uuid: 2);
        Wrapper second = Single(characteristics, native, service);
        _found.Contains(first).ShouldBeFalse();
        _found.Contains(second).ShouldBeTrue();
        Wrapper ofOtherService = Single(characteristics, new Native(2), parent: new object());

        second.Native.ShouldBeSameAs(native);
        IReadOnlyList<Wrapper> ended = characteristics.End().Wrappers;
        ended.Count.ShouldBe(4);
        foreach (Wrapper wrapper in new[] { first, second, ofOtherService })
            ended.ShouldContain(wrapper);
    }

    [Fact]
    public void AnAttribute_IsGone_WithTheServiceAroundIt_AndBackOnceItIsFoundAgain()
    {
        Wrapper service = Single(_wrappers, new Native(1));
        AttributeWrappers<Native, Wrapper> characteristics = Create();
        AttributeWrappers<Native, Wrapper> descriptors = Create();
        Wrapper characteristic = Single(characteristics, new Native(2), service);
        Wrapper descriptor = Single(descriptors, new Native(4), characteristic);
        _found.Contains(descriptor).ShouldBeTrue();

        Wrapper other = Single(_wrappers, new Native(1, uuid: 2));

        _found.Contains(other).ShouldBeTrue();
        foreach (Wrapper gone in new[] { service, characteristic, descriptor })
            _found.Contains(gone).ShouldBeFalse();

        Single(_wrappers, new Native(1)).ShouldBeSameAs(service);
        _found.Contains(descriptor).ShouldBeTrue();
        _found.Contains(other).ShouldBeFalse();
    }

    [Fact]
    public void ADiscoveryThatCompletesAfterTheEnd_WrapsNothing_AndReleasesItsNativeObjects()
    {
        Wrapper early = Single(_wrappers, new Native(1));

        _wrappers.End().Wrappers.ShouldBe([early]);
        var late = new Native(2);
        var known = new Native(1);

        _wrappers.Wrap([late, known], source: 0).ShouldBeNull();
        _released.ShouldBe([late, known]);
    }

    private static Wrapper Single(
        AttributeWrappers<Native, Wrapper> wrappers,
        Native native,
        object? parent = null,
        int source = 0
    ) => wrappers.Wrap([native], source, parent).ShouldNotBeNull().ShouldHaveSingleItem();

    // Classes, not records: the tests tell apart two native objects of the same handle
    private sealed class Native(ushort handle, int uuid = 1)
    {
        public Guid Uuid { get; } = new(uuid, 0, 0, new byte[8]);

        public ushort Handle { get; } = handle;
    }

    private sealed class Wrapper(Native native)
    {
        public Native Native { get; set; } = native;
    }
}
