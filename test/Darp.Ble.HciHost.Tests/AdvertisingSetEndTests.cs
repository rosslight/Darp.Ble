using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Which run of an advertising set the controller's report of its end belongs to </summary>
public sealed class AdvertisingSetEndTests
{
    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static readonly HciMessage Link = LinkOf(1);
    private static readonly HciMessage End = EndOf(1);
    private static readonly HciMessage Refused = HciMessage.CommandCompleteEventToHost("0139200C");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> A controller that breaks the specification reports the end of the set twice for the first central </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnEndThatIsReportedTwice_DoesNotStopLaterRestarts(bool endsBeforeTheLink, bool isRepeatedLate)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: true);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        for (var central = 1; central <= 4; central++)
        {
            await PushAsync(controller, endsBeforeTheLink ? [End, Link] : [Link, End]);
            if (central is 1 && !isRepeatedLate)
                await controller.PushAsync(End);
            await DisconnectAsync(controller);
            int restarts = central;
            await Watchdog.UntilAsync(() => enables.Sent.Length >= restarts);
            // Runs after the restart, so the set advertises again
            await set.SetAdvertisingDataAsync(Data, Token);
            if (central is 1 && isRepeatedLate)
                await controller.PushAsync(End);
        }

        enables.Sent.ShouldBe([true, true, true, true]);
    }

    /// <summary> The end is repeated after the restart, and the next central gets another connection handle </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndThatIsRepeatedAfterTheRestart_DoesNotHideTheEndOfTheNextCentral(bool endsBeforeTheLink)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: true);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);
        await enables.ShouldEndWithAsync(set, [true]);
        await controller.PushAsync(EndOf(1));

        await PushAsync(controller, endsBeforeTheLink ? [EndOf(2), LinkOf(2)] : [LinkOf(2), EndOf(2)]);
        await DisconnectAsync(controller, connectionHandle: 2);
        await enables.ShouldEndWithAsync(set, [true, true]);

        // The repeated end does not wait for the next link with its handle either
        await PushAsync(controller, endsBeforeTheLink ? [EndOf(1), LinkOf(1)] : [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);
        await enables.ShouldEndWithAsync(set, [true, true, true]);
    }

    /// <summary> The app starts the set again between the repeated end and the next central, which gets the same connection handle </summary>
    [Fact]
    public async Task AnEndThatIsRepeatedBeforeAnotherStart_DoesNotHideTheEndOfTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);
        await set.StartAsync(Token);
        await controller.PushAsync(EndOf(1));
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([true]);
    }

    /// <summary> The central before was reported while a change started the set, so its end was the one of an earlier run too </summary>
    [Fact]
    public async Task AnEndThatIsRepeatedAfterAChange_DoesNotHideTheEndOfTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);
        await set.StartAsync(Token);
        var enables = new RecordedEnables(controller, number =>
            number is 2 ? [EndOf(1), LinkOf(1), RecordedEnables.Accepted] : [RecordedEnables.Accepted]
        );
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await DisconnectAsync(controller);
        await controller.PushAsync(EndOf(1));
        await set.StartAsync(Token);

        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([false, true, false, true, true]);
    }

    /// <summary> The first central is still connected when the set, which the app started again, gets another one </summary>
    [Fact]
    public async Task AnEndThatIsRepeatedWhileItsCentralIsConnected_DoesNotEndTheNewRun()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await set.StartAsync(Token);

        await controller.PushAsync(EndOf(1));
        await PushAsync(controller, [LinkOf(2), EndOf(2)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([true, true]);
    }

    /// <summary> Two sets; the end of the first is repeated when a link of the second has its connection handle </summary>
    [Fact]
    public async Task AnEndThatIsRepeated_LeavesTheLinkToTheSetItCameThrough()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartAsync(adapter, autoRestart: false);
        await using AdvertisingSet second = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);

        await PushAsync(controller, [LinkOf(1), EndOf(1), EndOf(1, advertisingHandle: 1)]);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);
        await second.StartAsync(Token);

        enables.Sent.ShouldBe([true]);
    }

    /// <summary> No end is repeated, but the first one comes so late that it counts for the run a change started since. The end of that run follows </summary>
    [Fact]
    public async Task AnEndOfARunThatEndedAlready_DoesNotHideTheEndOfTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        for (var central = 0; central < 2; central++)
        {
            await PushAsync(controller, [EndOf(1), LinkOf(1)]);
            await DisconnectAsync(controller);
        }
        await set.StartAsync(Token);

        await PushAsync(controller, [EndOf(1), LinkOf(1)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([false, true, true, true]);
    }

    /// <summary> No end is repeated, but a change starts the set between the end and the link of a central, so the next end counts for that link. The next link then waits for an end that does not come </summary>
    [Fact]
    public async Task ALinkThatNeverGetsItsEnd_DoesNotTakeTheEndOfALaterCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);
        await set.StartAsync(Token);
        await controller.PushAsync(EndOf(1));
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await controller.PushAsync(LinkOf(1));
        await DisconnectAsync(controller);
        await PushAsync(controller, [EndOf(1), LinkOf(1)]);
        await DisconnectAsync(controller);
        await set.StartAsync(Token);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        await PushAsync(controller, [EndOf(1), LinkOf(1)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([true]);
    }

    /// <summary> As before, but the set starts once more before the end of the later central </summary>
    [Fact]
    public async Task ALinkThatNeverGetsItsEnd_DoesNotTakeTheEndOfALaterRun()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        // The end was counted for a link before this one
        await controller.PushAsync(LinkOf(1));
        await DisconnectAsync(controller);
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        await PushAsync(controller, [EndOf(1), LinkOf(1)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([true]);
    }

    /// <summary> The app started the set twice between the disconnection and the end, which then waits for a link that is not its own </summary>
    [Fact]
    public async Task AnEndReportedTwoStartsAfterItsCentralLeft_DoesNotHideTheEndOfTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await controller.PushAsync(LinkOf(1));
        await DisconnectAsync(controller);
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await controller.PushAsync(EndOf(1));
        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([true]);
    }

    /// <summary> The next central gets the handle of the repeated end, and its own end is reported last </summary>
    [Fact]
    public async Task AnEndAfterTheDisconnection_StillCountsWhenAnEarlierOneWasRepeated()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [LinkOf(1), EndOf(1)]);
        await DisconnectAsync(controller);
        await controller.PushAsync(EndOf(1));
        await set.StartAsync(Token);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        await controller.PushAsync(LinkOf(1));
        await DisconnectAsync(controller);
        await controller.PushAsync(EndOf(1));
        await set.StartAsync(Token);

        enables.Sent.ShouldBe([true]);
    }

    [Fact]
    public async Task TheEndOfARemovedSet_DoesNotEndTheNextSetOnItsHandle()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet removed = await StartAsync(adapter, autoRestart: false);
        await controller.PushAsync(LinkOf(1));
        await removed.DisposeAsync();
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        var enables = new RecordedEnables(controller, _ => [RecordedEnables.Accepted]);

        await controller.PushAsync(EndOf(1));
        await set.StopAsync(Token);

        enables.Sent.ShouldBe([false]);
    }

    /// <summary> The app started the set twice since the link came up; a change of the parameters replaces only the last of these runs </summary>
    [Fact]
    public async Task AnEndReportedTwoStartsLate_DoesNotStopAChange()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await controller.PushAsync(LinkOf(2));
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        var enables = new RecordedEnables(controller, number =>
            number is 2 ? [EndOf(2), RecordedEnables.Accepted] : [RecordedEnables.Accepted]
        );

        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);

        enables.Sent.ShouldBe([false, true]);
    }

    /// <summary> A central connects while the app stops the set, and the controller reports it only while the app starts the set again </summary>
    [Theory]
    [InlineData("Link", "End")]
    [InlineData("", "Link, End")]
    [InlineData("", "End, Link")]
    public async Task AnEndReportedWhileTheNextStartIsUnanswered_DoesNotStopTheNewRun(
        string duringTheStop,
        string duringTheStart
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: true);
        var enables = new RecordedEnables(controller, number =>
            number switch
            {
                1 => [.. Reports(duringTheStop), RecordedEnables.Accepted],
                2 => [.. Reports(duringTheStart), RecordedEnables.Accepted],
                _ => [RecordedEnables.Accepted],
            }
        );
        await set.StopAsync(Token);
        await set.StartAsync(Token);

        await set.StopAsync(Token);

        enables.Sent.ShouldBe([false, true, false]);
    }

    /// <summary> A central connects while a change stops the set, and the controller reports it only while the change starts the set again </summary>
    [Theory]
    [InlineData("Link", "End", false, false)]
    [InlineData("Link", "End", false, true)]
    [InlineData("Link", "End", true, false)]
    [InlineData("Link", "End", true, true)]
    [InlineData("", "End, Link", false, true)]
    [InlineData("", "End, Link", true, true)]
    public async Task ACentralThatIsReportedWhileTheStartOfAChangeIsUnanswered_StopsTheSet(
        string duringTheStop,
        string duringTheStart,
        bool isRefused,
        bool autoRestart
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart);
        var enables = new RecordedEnables(controller, number =>
            number switch
            {
                1 => [.. Reports(duringTheStop), RecordedEnables.Accepted],
                2 => [.. Reports(duringTheStart), isRefused ? Refused : RecordedEnables.Accepted],
                _ => [RecordedEnables.Accepted],
            }
        );
        AdvertisingParameters slower = set.Parameters with { MaxPrimaryAdvertisingInterval = TimeSpan.FromSeconds(3) };

        Task changing = set.SetAdvertisingParametersAndRestartAsync(slower, Token);

        if (isRefused)
            await Should.ThrowAsync<BleException>(changing);
        else
            await changing;
        // The controller took the start, so it has to stop the set again
        bool[] whileConnected = isRefused ? [false, true] : [false, true, false];
        enables.Sent.ShouldBe(whileConnected);
        await DisconnectAsync(controller);
        await enables.ShouldEndWithAsync(set, autoRestart ? [.. whileConnected, true] : whileConnected);
    }

    /// <summary> The central of the replaced run is gone, so only the one of the new run keeps the set from starting again </summary>
    [Fact]
    public async Task ACentralThatEndsTheNewRunOfAChange_ReplacesTheRestartOfTheEarlierRun()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: true);
        HciMessage gone = HciMessages.HciDisconnectionCompleteEvent(1, HciCommandStatus.RemoteUserTerminatedConnection);
        var enables = new RecordedEnables(controller, number =>
            number switch
            {
                1 => [LinkOf(1), gone, RecordedEnables.Accepted],
                2 => [EndOf(1), RecordedEnables.Accepted, LinkOf(2), EndOf(2)],
                _ => [RecordedEnables.Accepted],
            }
        );

        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        // An operation that runs after a restart would have
        await set.SetAdvertisingDataAsync(Data, Token);

        enables.Sent.Count(isStart => isStart).ShouldBe(1);
        await DisconnectAsync(controller, connectionHandle: 2);
        await Watchdog.UntilAsync(() => enables.Sent.Count(isStart => isStart) is 2);
    }

    /// <summary> The central of the new run is as fast as the answer to its start </summary>
    [Theory]
    [InlineData("Link, End")]
    [InlineData("End, Link")]
    public async Task AnEndReportedRightAfterTheAnswerToTheStart_EndsTheNewRun(string afterTheAnswer)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        var enables = new RecordedEnables(controller, number =>
            number is 2 ? [RecordedEnables.Accepted, .. Reports(afterTheAnswer)] : [RecordedEnables.Accepted]
        );
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        // Handled after the reports
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));

        await set.StopAsync(Token);

        enables.Sent.ShouldBe([false, true]);
    }

    private static HciMessage LinkOf(ushort connectionHandle) =>
        HciAdapter.ConnectionComplete(connectionHandle, role: HciLeConnectionRole.Peripheral);

    private static HciMessage EndOf(ushort connectionHandle, byte advertisingHandle = 0) =>
        HciAdapter.SetTerminated(advertisingHandle, connectionHandle);

    private static HciMessage[] Reports(string names) =>
        [.. names.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(name => name is "Link" ? Link : End)];

    private static async Task PushAsync(FakeController controller, HciMessage[] messages)
    {
        foreach (HciMessage message in messages)
            await controller.PushAsync(message);
    }

    private static Task DisconnectAsync(FakeController controller, ushort connectionHandle = 1) =>
        controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(connectionHandle, HciCommandStatus.RemoteUserTerminatedConnection)
        );

    private static Task<AdvertisingSet> StartAsync(BleAdapter adapter, bool autoRestart) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            Data,
            TimeSpan.FromSeconds(1),
            BleEventType.AdvInd,
            autoRestart: autoRestart,
            cancellationToken: Token
        );
}
