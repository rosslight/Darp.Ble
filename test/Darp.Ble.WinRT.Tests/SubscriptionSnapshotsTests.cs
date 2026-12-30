using Darp.Ble.WinRT.Gatt;
using Shouldly;

namespace Darp.Ble.WinRT.Tests;

/// <summary> Turning Windows' lists of subscribed clients into subscription changes </summary>
public sealed class SubscriptionSnapshotsTests
{
    private readonly SubscriptionSnapshots<string, string> _snapshots = new();

    [Fact]
    public void ANewSnapshot_ReportsWhoSubscribedAndWhoLeft_ForEachCharacteristicApart()
    {
        Update("level", ["a", "b"]).ShouldBe(("a b", ""));
        Update("other", ["a"]).ShouldBe(("a", ""));

        Update("level", ["b", "c"]).ShouldBe(("c", "a"));
        Update("level", ["b", "c"]).ShouldBe(("", ""));

        _snapshots.IsSubscribed("level", "b").ShouldBeTrue();
        _snapshots.IsSubscribed("level", "a").ShouldBeFalse();
        _snapshots.IsSubscribed("other", "a").ShouldBeTrue();
    }

    [Fact]
    public void AClientWhoseConnectionEnded_IsForgotten_AndCountsAsNewWhenItSubscribesAgain()
    {
        Update("level", ["a"]);

        _snapshots.Forget("a");

        _snapshots.IsSubscribed("level", "a").ShouldBeFalse();
        Update("level", ["a"]).ShouldBe(("a", ""));
    }

    private (string Added, string Removed) Update(string characteristic, string[] subscribed)
    {
        (IReadOnlyList<string> added, IReadOnlyList<string> removed) = _snapshots.Update(characteristic, subscribed);
        return (string.Join(' ', added), string.Join(' ', removed));
    }
}
