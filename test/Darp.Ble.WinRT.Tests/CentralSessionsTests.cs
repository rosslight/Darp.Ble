using System.Runtime.CompilerServices;
using Darp.Ble.WinRT.Connections;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary> One central per device for the connection's lifetime, across Windows' sessions </summary>
public sealed class CentralSessionsTests
{
    private readonly CentralSessions<object, string> _sessions = new();
    private int _created;

    private string Create() => $"central {++_created}";

    [Fact]
    public void ADevicesSessions_ShareOneCentral_WhichIsNewOnce()
    {
        object first = new();
        object second = new();
        _sessions.Find(first).ShouldBeNull();

        _sessions.Resolve("device", first, Create).ShouldBe(("central 1", true));
        _sessions.Resolve("device", first, Create).ShouldBe(("central 1", false));
        _sessions.Resolve("device", second, Create).ShouldBe(("central 1", false));
        _sessions.Resolve("other", new object(), Create).ShouldBe(("central 2", true));

        _sessions.Find(second).ShouldBe("central 1");
    }

    [Fact]
    public void ACentralEnds_WhenItsSessionCloses_AndTheNextActivityGetsANewOne()
    {
        object first = new();
        object second = new();
        _sessions.Resolve("device", first, Create);
        _sessions.Resolve("device", second, Create);
        _sessions.Resolve("other", new object(), Create);

        _sessions.Close(first).ShouldBe("central 1");

        _sessions.Find(second).ShouldBeNull();
        _sessions.Resolve("device", new object(), Create).ShouldBe(("central 3", true));
        _sessions.Resolve("other", new object(), Create).ShouldBe(("central 2", false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateCallbacks_OfAnEndedConnection_AreIgnored_AlsoOnceTheDeviceIsBack(bool isClosedByWindows)
    {
        object first = new();
        object second = new();
        string central = _sessions.Resolve("device", first, Create).Central.ShouldNotBeNull();
        _sessions.Resolve("device", second, Create);
        if (isClosedByWindows)
            _sessions.Close(first).ShouldBe(central);
        else
            _sessions.End(central).ShouldBeTrue();

        _sessions.End(central).ShouldBeFalse();
        _sessions.Resolve("device", second, Create).ShouldBe((null, false));
        _sessions.Resolve("device", new object(), Create).ShouldBe(("central 2", true));

        _sessions.Resolve("device", first, Create).ShouldBe((null, false));
        _sessions.Close(second).ShouldBeNull();
        _sessions.Resolve("device", new object(), Create).ShouldBe(("central 2", false));
    }

    /// <summary>
    /// Windows hands out a new session with almost every request, and each one that is kept costs it handles. The first
    /// one has to stay while the link is up, or Windows never reports that it went down
    /// </summary>
    [Fact]
    public void OfAConnectionsSessions_OnlyTheFirstIsKept_UntilTheConnectionEnds()
    {
        WeakReference first = ResolveNew();
        WeakReference second = ResolveNew();
        object last = new();
        string central = _sessions.Resolve("device", last, Create).Central.ShouldNotBeNull();

        GC.Collect();
        first.IsAlive.ShouldBeTrue();
        second.IsAlive.ShouldBeFalse();

        _sessions.End(central);
        GC.Collect();
        first.IsAlive.ShouldBeFalse();
        // Another one that is still in use keeps nothing alive
        _sessions.Resolve("device", last, Create).ShouldBe((null, false));
    }

    // Not inlined, so no local variable of the test keeps the session
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference ResolveNew()
    {
        object session = new();
        _sessions.Resolve("device", session, Create);
        return new WeakReference(session);
    }
}
