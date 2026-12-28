using Darp.Ble.Gap;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Darp.Ble.HciHost.Tests.RestartRig;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The controller's reports of a central come in an unusual order, more than once, not at all, or cross the answers to the host's commands </summary>
public sealed class RestartOrderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> Which sets start again. The one left out advertises, or its end was never reported </summary>
    [Theory]
    [InlineData("L0D", "0")]
    [InlineData("0LD", "0")]
    [InlineData("L0LD", "0")]
    [InlineData("L00D", "0")]
    [InlineData("LDL1D", "1")]
    [InlineData("LDL10D", "01")]
    public async Task OnceTheCentralsLeft_TheSetsWhoseEndWasReportedStartAgain(string reports, string restarted)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartSetAsync(adapter);
        await using AdvertisingSet second = await StartSetAsync(adapter);
        controller.StartRecording();

        await PushAsync(controller, reports);

        await Watchdog.UntilAsync(() => restarted.All(set => Starts(controller, set - '0') is 1));
        await SettleAsync();
        Sent(controller).Split(' ').Length.ShouldBe(2 * restarted.Length);
    }

    /// <summary> A late second end of a set that started again counts it as stopped, which nothing but one more restart follows from </summary>
    [Fact]
    public async Task AnEndThatIsReportedTwice_LeavesTheSetStoppable_AndRestartsItOnceMore()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartSetAsync(adapter);
        await using AdvertisingSet second = await StartSetAsync(adapter);
        controller.StartRecording();
        await PushAsync(controller, "L0D");
        await Watchdog.UntilAsync(() => Starts(controller) is 1);
        await first.SetAdvertisingDataAsync(first.Data, Token);

        controller.StartRecording();
        await PushAsync(controller, "L01D");
        await Watchdog.UntilAsync(() => Starts(controller, 0) is 1 && Starts(controller, 1) is 1);
        await first.SetAdvertisingDataAsync(first.Data, Token);
        await PushAsync(controller, "0");
        controller.StartRecording();
        await first.StopAsync(Token);

        Sent(controller).ShouldBe("stop0");
    }

    /// <summary> The host has no other way to learn that the set is off </summary>
    [Fact]
    public async Task ASetWhoseEndIsNeverReported_StaysOff_UntilTheAppStopsAndStartsIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        controller.StartRecording();

        await PushAsync(controller, "LD");
        await SettleAsync();
        await set.StartAsync(Token);
        Sent(controller).ShouldBeEmpty();
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        Sent(controller).ShouldBe("stop0 start0");

        // The next central is an ordinary one
        await PushAsync(controller, "L0D");
        await Watchdog.UntilAsync(() => Starts(controller) is 2);
    }

    /// <summary> Also when the link itself was never reported: the end of an unknown link starts nothing </summary>
    [Theory]
    [InlineData("LD", "")]
    [InlineData("", "D")]
    public async Task ASetWhoseEndIsReportedWithoutALinkThatEndsAfterIt_StartsWithTheApp(string before, string after)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        controller.StartRecording();

        await PushAsync(controller, before);
        // The disconnection starts nothing, as the set still counts as advertising
        await SettleAsync();
        await PushAsync(controller, "0" + after);
        await SettleAsync();
        Sent(controller).ShouldBeEmpty();
        await set.StartAsync(Token);

        Sent(controller).ShouldBe("stop0 start0");
    }

    /// <summary> The reports come before the answer to a start, or after the answers to a stop and a start </summary>
    [Theory]
    [InlineData("start")]
    [InlineData("change")]
    [InlineData("answered start")]
    public async Task ACentralThatCrossesAStart_LeavesTheSetStoppable_AndRestartsIt(string call)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        bool isAnswered = call.StartsWith("answered", StringComparison.Ordinal);
        if (!isAnswered)
            controller.Answer(Enable, command => IsStart(command) ? [.. Reports("L0"), Accepted] : [Accepted]);
        if (call.Equals("change", StringComparison.Ordinal))
        {
            await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        }
        else
        {
            await set.StopAsync(Token);
            await set.StartAsync(Token);
        }
        AcceptAll(controller);
        if (isAnswered)
            await PushAsync(controller, "L0");
        controller.StartRecording();

        await PushAsync(controller, "D");
        await Watchdog.UntilAsync(() => Starts(controller) is 1);
        await set.StopAsync(Token);
        await SettleAsync();
        Sent(controller).ShouldBe("stop0 start0 stop0");
    }

    /// <summary> The set is on air, or the central came through it, while the host counts it as stopped </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopWhileACentralThatCrossedAStartIsConnected_ReachesTheController_AndEndsTheRestarts(
        bool isBeforeTheAnswer
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await set.StopAsync(Token);
        if (isBeforeTheAnswer)
            controller.Answer(Enable, _ => [.. Reports("L0"), Accepted]);
        await set.StartAsync(Token);
        AcceptAll(controller);
        if (!isBeforeTheAnswer)
            await PushAsync(controller, "L0");
        controller.StartRecording();

        await set.StopAsync(Token);
        await PushAsync(controller, "D");
        await SettleAsync();

        Sent(controller).ShouldBe("stop0");
    }

    /// <summary> The central crosses a start the controller refuses because of it; the end of the set may follow later </summary>
    [Theory]
    [InlineData("L0", "", false)]
    [InlineData("L0", "", true)]
    [InlineData("L", "0", false)]
    public async Task ACentralThatCrossesAStartThatIsRefused_IsFollowedByARestart(
        string reports,
        string later,
        bool isChange
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        if (!isChange)
            await set.StopAsync(Token);
        controller.Answer(Enable, command => IsStart(command) ? [.. Reports(reports), Refused] : [Accepted]);

        await Should.ThrowAsync<BleException>(() =>
            isChange ? set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token) : set.StartAsync(Token)
        );
        AcceptAll(controller);
        controller.StartRecording();
        await PushAsync(controller, later + "D");

        await Watchdog.UntilAsync(() => Starts(controller) is 1);
    }

    /// <summary> A command that was sent takes effect, so the cancelled start completes like any other </summary>
    [Fact]
    public async Task AStartThatIsCancelledAfterItWasSent_IsFollowedByRestarts()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        await set.StopAsync(Token);
        controller.Hold(Enable);
        controller.StartRecording();
        using var cancellation = new CancellationTokenSource();
        Task starting = set.StartAsync(cancellation.Token);
        await controller.WaitForCommandAsync(Enable).WithWatchdog();

        await cancellation.CancelAsync();
        AcceptAll(controller);
        await controller.PushAsync(Accepted);
        await starting.WithWatchdog();
        await PushAsync(controller, "L0D");

        await Watchdog.UntilAsync(() => Sent(controller).Equals("start0 stop0 start0", StringComparison.Ordinal));
    }

    /// <summary> The controller started the set all the same, as a central connected through it </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartWithoutAnAnswer_IsFollowedByARestart_OnceTheCentralLeft(bool isRestart)
    {
        var time = new FakeTimeProvider();
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logs);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        if (!isRestart)
            await set.StopAsync(Token);
        controller.Answer(Enable, command => IsStart(command) ? [] : [Accepted]);
        controller.StartRecording();
        Task starting = isRestart ? PushAsync(controller, "L0D") : set.StartAsync(Token);
        await controller.WaitForCommandAsync(Enable, isRestart ? 2 : 1).WithWatchdog();

        await PushAsync(controller, "L0");
        if (isRestart)
        {
            await Watchdog.UntilAsync(
                () => logs.Entries.Any(entry => entry.EventId.Id is 1202),
                step: () => time.Advance(TimeSpan.FromSeconds(0.1))
            );
        }
        else
        {
            await HciAdapter.TimeOutAsync(starting, time);
            await Should.ThrowAsync<BleException>(starting);
        }
        AcceptAll(controller);
        // The answer arrives after all
        await controller.PushAsync(Accepted);
        controller.StartRecording();
        await PushAsync(controller, "D");

        await Watchdog.UntilAsync(() => Starts(controller) is 1);
        await SettleAsync();
        Sent(controller).ShouldBe("stop0 start0");
    }

    /// <summary> The app's logger holds up the reports about an earlier run until the next start was sent </summary>
    [Theory]
    [InlineData("L0D", "CentralConnected", true)]
    [InlineData("L0D", "CentralConnected", false)]
    [InlineData("LD", "ConnectionDisconnected", true)]
    [InlineData("LD", "ConnectionDisconnected", false)]
    public async Task ReportsThatAreHandledLate_DoNotKeepTheNextStopFromTheController(
        string reports,
        string heldUpIn,
        bool autoRestart
    )
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!string.Equals(entry.EventId.Name, heldUpIn, StringComparison.Ordinal))
                return;
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await using AdvertisingSet set = await StartSetAsync(adapter, autoRestart);
        await set.StopAsync(Token);

        Task reported = PushAsync(controller, reports);
        await entered.Task.WithWatchdog();
        controller.StartRecording();
        Task starting = set.StartAsync(Token);
        await controller.WaitForCommandAsync(Enable).WithWatchdog();
        release.Set();
        await reported;
        await starting;
        await set.StopAsync(Token);

        // A restart may come first; nothing may follow the stop
        await SettleAsync();
        Sent(controller).ShouldStartWith("start0");
        Sent(controller).ShouldEndWith("stop0");
    }
}
