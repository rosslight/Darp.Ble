using Darp.Ble.WinRT.Connections;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary> Every native GATT object of a connection has one owner, also when a discovery completes after the end </summary>
public sealed class AttributeWrappersTests
{
    private readonly List<Native> _released = [];
    private readonly FoundAttributes _found = new();
    private readonly AttributeWrappers<Native, Wrapper> _wrappers;

    public AttributeWrappersTests() => _wrappers = Create();

    private AttributeWrappers<Native, Wrapper> Create() =>
        new(_found, n => (n.Handle, n.Uuid), n => new Wrapper(n), _released.Add);

    [Fact]
    public void ARediscoveredAttribute_GetsItsFirstWrapper_AndNothingIsReleased()
    {
        var first = new Native(1);
        var again = new Native(1);
        Wrapper wrapper = _wrappers.Wrap([first]).ShouldNotBeNull().ShouldHaveSingleItem();

        _wrappers.Wrap([again]).ShouldNotBeNull().ShouldHaveSingleItem().ShouldBeSameAs(wrapper);

        // Windows may return the wrapped object again; releasing it would break the wrapper
        _released.ShouldBeEmpty();
    }

    /// <summary> The peer changed its services, and a discovery finds something else at the handle </summary>
    [Fact]
    public void AnAttributeThatTookOverAHandle_GetsItsOwnWrapper_AndTheEndReleasesBoth()
    {
        var service = new object();
        Wrapper first = _wrappers.Wrap([new Native(1)], service).ShouldNotBeNull().ShouldHaveSingleItem();

        var otherUuid = new Native(1, uuid: 2);
        Wrapper second = _wrappers.Wrap([otherUuid], service).ShouldNotBeNull().ShouldHaveSingleItem();
        var otherService = new Native(1);
        Wrapper third = _wrappers.Wrap([otherService], new object()).ShouldNotBeNull().ShouldHaveSingleItem();

        second.Native.ShouldBeSameAs(otherUuid);
        third.Native.ShouldBeSameAs(otherService);
        _wrappers.End().ShouldBe([first, second, third], ignoreOrder: true);
    }

    /// <summary> The native object of the old one may reach the new attribute, so its operations must fail </summary>
    [Fact]
    public void AnAttribute_IsGone_OnceAnotherOneHasItsHandle()
    {
        Wrapper service = Single(_wrappers, new Native(1));
        AttributeWrappers<Native, Wrapper> characteristics = Create();
        AttributeWrappers<Native, Wrapper> descriptors = Create();
        Wrapper first = Single(characteristics, new Native(2), service);
        Wrapper descriptor = Single(descriptors, new Native(4), first);

        // Of the same kind, then of another kind
        IReadOnlyList<Wrapper> later = characteristics
            .Wrap([new Native(2), new Native(4, uuid: 2)], service)
            .ShouldNotBeNull();
        _found.Contains(first).ShouldBeTrue();
        _found.Contains(descriptor).ShouldBeFalse();
        Wrapper second = Single(characteristics, new Native(2, uuid: 2), service);

        _found.Contains(first).ShouldBeFalse();
        _found.Contains(second).ShouldBeTrue();
        // No longer found, although nothing took over its handle
        _found.Contains(later[1]).ShouldBeFalse();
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

    private static Wrapper Single(AttributeWrappers<Native, Wrapper> wrappers, Native native, object? parent = null) =>
        wrappers.Wrap([native], parent).ShouldNotBeNull().ShouldHaveSingleItem();

    [Fact]
    public void ADiscoveryThatCompletesAfterTheEnd_WrapsNothing_AndReleasesItsNativeObjects()
    {
        Wrapper early = _wrappers.Wrap([new Native(1)]).ShouldNotBeNull().ShouldHaveSingleItem();

        _wrappers.End().ShouldBe([early]);
        var late = new Native(2);
        var known = new Native(1);

        _wrappers.Wrap([late, known]).ShouldBeNull();
        _released.ShouldBe([late, known]);
    }

    // Classes, not records: the tests tell apart two native objects of the same handle
    private sealed class Native(ushort handle, int uuid = 1)
    {
        public Guid Uuid { get; } = new(uuid, 0, 0, new byte[8]);

        public ushort Handle { get; } = handle;
    }

    private sealed class Wrapper(Native native)
    {
        public Native Native { get; } = native;
    }
}
