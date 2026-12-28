using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the controller holds after it refused a command of an advertising set </summary>
public sealed class AdvertisingSetOutcomeTests
{
    private const int LeftoverWarning = 2112;

    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static readonly Dictionary<string, Func<AdvertisingSet, Task>> OperationsByName = new(
        StringComparer.Ordinal
    )
    {
        ["Stop"] = set => set.StopAsync(Token),
        ["Change the parameters"] = set => set.SetAdvertisingParametersAsync(new AdvertisingParameters(), Token),
        ["Change the address"] = set => set.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token),
        ["Dispose"] = set => set.DisposeAsync().AsTask(),
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What an app may do with a set after its stop failed </summary>
    public static TheoryData<string> Operations => [.. OperationsByName.Keys];

    [Fact]
    public async Task ASetTheControllerDoesNotRemove_KeepsItsHandle_UntilALaterCreationRemovesIt()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: loggerFactory);
        AdvertisingSet refused = await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        await refused.DisposeAsync();
        sets.OnAir.ShouldBe([0]);

        // Works although the controller still refuses to stop the old set
        await using AdvertisingSet second = await CreateAsync(adapter);
        loggerFactory.Entries.Count(entry => entry.EventId.Id == LeftoverWarning).ShouldBe(1);
        sets.Accept();
        await second.StartAsync(Token);
        sets.OnAir.ShouldBe([0, 1]);

        // Now the old set goes, and the new one gets its handle
        await using AdvertisingSet third = await CreateAsync(adapter);
        sets.OnAir.ShouldBe([1]);
        await third.StartAsync(Token);
        sets.OnAir.ShouldBe([0, 1]);
    }

    [Fact]
    public async Task ClosingTheAdapter_RemovesASetTheControllerDidNotRemoveEarlier()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet refused = await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        await refused.DisposeAsync();
        sets.Accept();

        await adapter.DisposeAsync();

        sets.OnAir.ShouldBeEmpty();
    }

    [Fact]
    public async Task ClosingTheAdapter_ClosesTheTransport_WhenTheControllerStillDoesNotRemoveASet()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: loggerFactory);
        await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        controller.IsClosed.ShouldBeTrue();
        loggerFactory.Entries.Count(entry => entry.EventId.Id == LeftoverWarning).ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task AfterAStopThatFailed_TheNextOperationTakesTheSetOffTheAir(string operation)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet set = await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        await Should.ThrowAsync<BleException>(() => set.StopAsync(Token));
        sets.Accept();
        sets.OnAir.ShouldBe([0]);

        await OperationsByName[operation](set).WithWatchdog();

        sets.OnAir.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASetTheControllerNeitherStartsNorStops_IsRemoved()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet set = await CreateAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        controller.StartRecording();

        await set.DisposeAsync();

        controller.Commands.ShouldBe([FakeAdvertisingSets.Enable, FakeAdvertisingSets.Remove]);
    }

    [Fact]
    public async Task ASetTheControllerDoesNotKnow_CountsAsRemoved()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        AdvertisingSet set = await CreateAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Remove, HciCommandStatus.UnknownAdvertisingIdentifier);

        await set.DisposeAsync();

        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "AdvertisingCleanupFailed");
    }

    private static Task<AdvertisingSet> CreateAsync(BleAdapter adapter) =>
        adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), Data, cancellationToken: Token);

    private static async Task<AdvertisingSet> StartAsync(BleAdapter adapter)
    {
        AdvertisingSet set = await CreateAsync(adapter);
        await set.StartAsync(Token);
        return set;
    }
}
