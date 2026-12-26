using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the controller holds after it refused a command of an advertising set, or its answer was lost </summary>
public sealed class AdvertisingSetOutcomeTests
{
    private const int LeftoverWarning = 2112;

    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
    public async Task ASetWhoseRemovalWasNotAnswered_GivesItsHandleBackOnceItIsGone()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        // One set only, so the next one needs its handle
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, "013B200001");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        AdvertisingSet unanswered = await CreateAsync(adapter);
        sets.LoseNextAnswer(FakeAdvertisingSets.Remove);
        await TimeOutAsync(unanswered.DisposeAsync().AsTask(), time);

        await using AdvertisingSet next = await StartAsync(adapter);

        sets.OnAir.ShouldBe([0]);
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

    /// <summary> Lets the wait for the lost answer time out </summary>
    private static async Task TimeOutAsync(Task operation, FakeTimeProvider time)
    {
        await HciAdapter.TimeOutAsync(operation, time);
        await operation.WithWatchdog();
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
