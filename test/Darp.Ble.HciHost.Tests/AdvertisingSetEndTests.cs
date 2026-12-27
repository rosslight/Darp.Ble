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

    private static readonly HciMessage Link = HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral);
    private static readonly HciMessage End = HciAdapter.SetTerminated(advertisingHandle: 0, connectionHandle: 1);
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

    private static HciMessage[] Reports(string names) =>
        [.. names.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(name => name is "Link" ? Link : End)];

    private static async Task PushAsync(FakeController controller, HciMessage[] messages)
    {
        foreach (HciMessage message in messages)
            await controller.PushAsync(message);
    }

    private static Task DisconnectAsync(FakeController controller) =>
        controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(1, HciCommandStatus.RemoteUserTerminatedConnection)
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
