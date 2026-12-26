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
    private const string Restart = "Change the parameters and restart";

    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static readonly Dictionary<string, Func<AdvertisingSet, Task>> OperationsByName = new(
        StringComparer.Ordinal
    )
    {
        ["Stop"] = set => set.StopAsync(Token),
        ["Change the parameters"] = set => set.SetAdvertisingParametersAsync(new AdvertisingParameters(), Token),
        [Restart] = set => set.SetAdvertisingParametersAndRestartAsync(new AdvertisingParameters(), Token),
        ["Change the address"] = set => set.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token),
        ["Dispose"] = set => set.DisposeAsync().AsTask(),
    };

    // How long a command waits at most for the lost answer to an earlier one that timed out: half the command timeout
    private static readonly TimeSpan LostAnswerWait = TimeSpan.FromSeconds(2.5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What an app may do with a set after its start or stop failed </summary>
    public static TheoryData<string> Operations => [.. OperationsByName.Keys];

    public static TheoryData<string> OperationsWithoutRestart => [.. OperationsByName.Keys.Except([Restart])];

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

        time.Advance(LostAnswerWait);
        await using AdvertisingSet next = await StartAsync(adapter).WithWatchdog();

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

    [Fact]
    public async Task ClosingTheAdapter_RemovesASetWhoseRemovalWasNotAnswered_OnceTheControllerAnswersAgain()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        AdvertisingSet unanswered = await StartAsync(adapter);
        // The controller does nothing with the commands whose answers are lost
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        sets.LoseNextAnswer(FakeAdvertisingSets.Enable);
        sets.LoseNextAnswer(FakeAdvertisingSets.Remove);
        await TimeOutAsync(unanswered.DisposeAsync().AsTask(), time);
        sets.Accept();
        sets.OnAir.ShouldBe([0]);
        await adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);

        await TimeOutAsync(adapter.DisposeAsync().AsTask(), time);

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
    public async Task AfterAStartWithoutAnAnswer_TheNextOperationTakesTheSetOffTheAir(string operation)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        AdvertisingSet set = await CreateAsync(adapter);
        sets.LoseNextAnswer(FakeAdvertisingSets.Enable);
        BleException exception = await Should.ThrowAsync<BleException>(TimeOutAsync(set.StartAsync(Token), time));
        exception.IsTransient.ShouldBeTrue();
        sets.OnAir.ShouldBe([0]);

        time.Advance(LostAnswerWait);
        await OperationsByName[operation](set).WithWatchdog();

        sets.OnAir.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(OperationsWithoutRestart))]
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
    public async Task AfterAStopWithoutAnAnswer_StartingTheSetPutsItOnTheAir()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartAsync(adapter);
        sets.LoseNextAnswer(FakeAdvertisingSets.Enable);
        await Should.ThrowAsync<BleException>(TimeOutAsync(set.StopAsync(Token), time));
        sets.OnAir.ShouldBeEmpty();

        time.Advance(LostAnswerWait);
        await set.StartAsync(Token).WithWatchdog();

        sets.OnAir.ShouldBe([0]);
    }

    [Fact]
    public async Task ASetTheControllerRefusedToStart_NeedsNoStop()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet set = await CreateAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        controller.StartRecording();

        await set.DisposeAsync();

        controller.Commands.ShouldBe([FakeAdvertisingSets.Remove]);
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
