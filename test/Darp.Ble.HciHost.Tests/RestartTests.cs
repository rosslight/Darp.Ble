using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Darp.Ble.HciHost.Tests.RestartRig;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A set with autoRestart starts again once no central is connected any more, unless the app stopped it </summary>
public sealed class RestartTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithTwoCentrals_TheSetsStartAgain_OnceBothLeft()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartSetAsync(adapter);
        await using AdvertisingSet second = await StartSetAsync(adapter);
        var one = new FakeCentral(controller, 1);
        var two = new FakeCentral(controller, 2);
        await one.ConnectAsync(advertisingHandle: 0);
        await two.ConnectAsync(advertisingHandle: 1);
        controller.StartRecording();

        await one.DisconnectAsync();
        await SettleAsync();
        controller.Commands.ShouldBeEmpty();
        await two.DisconnectAsync();

        await Watchdog.UntilAsync(() => Starts(controller, 0) is 1 && Starts(controller, 1) is 1);
    }

    /// <summary> Its connection is over for the app, but the controller still has the link </summary>
    [Fact]
    public async Task ACentralBeingDisconnected_DelaysTheRestart_UntilItsLinkIsDown()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartSetAsync(adapter);
        await using AdvertisingSet second = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        var one = new FakeCentral(controller, 1);
        var two = new FakeCentral(controller, 2);
        await one.ConnectAsync(advertisingHandle: 0);
        await two.ConnectAsync(advertisingHandle: 1);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        controller.StartRecording();

        Task disconnecting = adapter.Peripheral.ConnectedCentrals[1].DisconnectAsync(Token);
        await one.DisconnectAsync();
        await SettleAsync();
        Sent(controller).ShouldBeEmpty();
        await two.DisconnectAsync();

        await disconnecting.WithWatchdog();
        await Watchdog.UntilAsync(() => Starts(controller, 0) is 1 && Starts(controller, 1) is 1);
    }

    [Fact]
    public async Task ASetThatAdvertises_IsLeftAlone_WhenTheLastCentralLeaves()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet stopped = await StartSetAsync(adapter);
        await using AdvertisingSet other = await StartSetAsync(adapter);
        controller.StartRecording();

        await PushAsync(controller, "L0D");

        await Watchdog.UntilAsync(() => Starts(controller) is 1);
        await SettleAsync();
        Sent(controller).ShouldBe("stop0 start0");
    }

    /// <summary> No central is left whose end could start the set, so only the clock does </summary>
    [Fact]
    public async Task ARestartThatIsRefused_IsTriedAgainEvery5Seconds_UntilTheControllerAcceptsIt()
    {
        var time = new RestartClock();
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logs);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await RefuseTheRestartAsync(controller, time);

        controller.StartRecording();
        await PassAsync(time, TimeSpan.FromSeconds(4.9));
        controller.Commands.ShouldBeEmpty();
        await PassAsync(time, TimeSpan.FromSeconds(0.1));
        await Watchdog.UntilAsync(() => time.Pauses is 2);
        Sent(controller).ShouldBe("stop0 start0");
        Warnings(logs).ShouldBe(2);
        AcceptAll(controller);
        await PassAsync(time, TimeSpan.FromSeconds(5));
        await controller.WaitForCommandAsync(Enable, 4);
        await PassAsync(time, TimeSpan.FromMinutes(5));

        Sent(controller).ShouldBe("stop0 start0 stop0 start0");
        Warnings(logs).ShouldBe(2);
    }

    /// <summary> The app also gets the exception of its own start, so nothing else starts the set afterwards </summary>
    [Theory]
    [InlineData("stop")]
    [InlineData("stop, then a start that is refused")]
    [InlineData("stop, then a start that is cancelled before it is sent")]
    [InlineData("error, then a start that is refused")]
    [InlineData("disposal of the set")]
    [InlineData("disposal of the adapter")]
    public async Task ARestartThatWaitsToTryAgain_IsOver_After(string end)
    {
        var time = new RestartClock();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        await RefuseTheRestartAsync(controller, time);

        if (end.StartsWith("stop", StringComparison.Ordinal))
            await set.StopAsync(Token);
        if (end.StartsWith("error", StringComparison.Ordinal))
            await controller.PushAsync(HciAdapter.SetTerminated(0, 0, HciCommandStatus.AdvertisingTimeout));
        if (end.EndsWith("refused", StringComparison.Ordinal))
            await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        if (end.EndsWith("sent", StringComparison.Ordinal))
            await CancelAStartBeforeItIsSentAsync(controller, adapter, set);
        if (end.EndsWith("set", StringComparison.Ordinal))
            await set.DisposeAsync();
        if (end.EndsWith("adapter", StringComparison.Ordinal))
            await adapter.DisposeAsync();
        AcceptAll(controller);
        controller.StartRecording();
        await PassAsync(time, TimeSpan.FromMinutes(1));

        controller.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARestartThatWaitsToTryAgain_GoesOn_AfterAChangeOfTheParameters()
    {
        var time = new RestartClock();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await RefuseTheRestartAsync(controller, time);
        AcceptAll(controller);
        controller.StartRecording();

        await set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await SettleAsync();
        Sent(controller).ShouldBe("stop0");
        await PassAsync(time, TimeSpan.FromSeconds(5));
        await controller.WaitForCommandAsync(Enable, 2);

        Sent(controller).ShouldBe("stop0 start0");
    }

    /// <summary> The set waits for its start until the app has started it; from then on the refusal leaves it off </summary>
    [Theory]
    [InlineData(false, "start0")]
    [InlineData(true, "")]
    public async Task ARestartThatWaitsToTryAgain_GoesOnAfterARefusedChange_UnlessTheSetAdvertisedBefore(
        bool isStartedByTheApp,
        string sent
    )
    {
        var time = new RestartClock();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await RefuseTheRestartAsync(controller, time);
        AcceptAll(controller);
        if (isStartedByTheApp)
            await set.StartAsync(Token);
        controller.AnswerCommandComplete(FakeAdvertisingSets.SetParameters, "0136201200");

        await Should.ThrowAsync<BleException>(() => set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token));
        controller.StartRecording();
        await PassAsync(time, TimeSpan.FromMinutes(1));
        if (!isStartedByTheApp)
            await controller.WaitForCommandAsync(Enable);

        Sent(controller).ShouldBe(sent);
    }

    /// <summary> The central leaves while the app's stop, start and change wait their turn, so the restart comes after them </summary>
    [Theory]
    [InlineData(false, "stop0 start0 stop0")]
    [InlineData(true, "stop0 start0 stop0 start0")]
    public async Task ARestartQueuedBehindAChangeThatIsRefused_DoesNotStartTheSet(bool isStartRefused, string sent)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await PushAsync(controller, "L0");
        controller.StartRecording();
        controller.Hold(Enable);
        Task stopping = set.StopAsync(Token);
        await controller.WaitForCommandAsync(Enable).WithWatchdog();
        Task starting = set.StartAsync(Token);
        Task changing = set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await PushAsync(controller, "D");
        await SettleAsync();

        if (!isStartRefused)
            controller.AnswerCommandComplete(FakeAdvertisingSets.SetParameters, "0136201200");
        var starts = 0;
        controller.Answer(Enable, command =>
            [IsStart(command) && ++starts is 2 && isStartRefused ? Refused : Accepted]
        );
        await controller.PushAsync(Accepted);
        await Task.WhenAll(stopping, starting).WithWatchdog();
        await Should.ThrowAsync<BleException>(changing.WithWatchdog());
        await SettleAsync();

        Sent(controller).ShouldBe(sent);
    }

    /// <summary> Otherwise the tries, and their warnings, would add up with each central that leaves </summary>
    [Fact]
    public async Task ARestartThatWaitsToTryAgain_IsReplacedByTheOneAfterTheNextCentral()
    {
        var time = new RestartClock();
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logs);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await RefuseTheRestartAsync(controller, time);
        await PushAsync(controller, "LD");
        await Watchdog.UntilAsync(() => time.Pauses is 2);
        controller.StartRecording();

        await PassAsync(time, TimeSpan.FromSeconds(5));
        await Watchdog.UntilAsync(() => time.Pauses is 3);

        Starts(controller).ShouldBe(1);
        Warnings(logs).ShouldBe(3);
    }

    [Fact]
    public async Task ARestartThatWaitsToTryAgain_WaitsForACentralThatConnectsMeanwhile()
    {
        var time = new RestartClock();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await using AdvertisingSet other = await StartSetAsync(adapter);
        await RefuseTheRestartAsync(controller, time);
        AcceptAll(controller);
        controller.StartRecording();

        await PushAsync(controller, "L1");
        await PassAsync(time, TimeSpan.FromMinutes(1));
        controller.Commands.ShouldBeEmpty();
        await PushAsync(controller, "D");

        await Watchdog.UntilAsync(() => Starts(controller, 0) is 1 && Starts(controller, 1) is 1);
    }

    /// <summary> The check for centrals is made before the stop, so the start is sent, and refused by a controller with one link </summary>
    [Fact]
    public async Task ACentralThatConnectsWhileTheRestartStopsTheSet_DelaysTheRestart_UntilItLeft()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await using AdvertisingSet other = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        await PushAsync(controller, "L0");
        controller.Hold(Enable);
        controller.StartRecording();
        await PushAsync(controller, "D");
        await controller.WaitForCommandAsync(Enable).WithWatchdog();

        await PushAsync(controller, "L1");
        RefuseStarts(controller);
        await controller.PushAsync(Accepted);
        await controller.WaitForCommandAsync(Enable, 2).WithWatchdog();
        await SettleAsync();
        Sent(controller).ShouldBe("stop0 start0");
        AcceptAll(controller);
        controller.StartRecording();
        await PushAsync(controller, "D");

        await Watchdog.UntilAsync(() => Starts(controller, 0) is 1 && Starts(controller, 1) is 1);
    }

    /// <summary> The start of the restart was sent, and its answer arrives after the app's call </summary>
    [Theory]
    [InlineData("stop", "stop0 start0 stop0")]
    [InlineData("disposal", "stop0 start0 stop0")]
    [InlineData("change", "stop0 start0 stop0 start0")]
    public async Task ACallDuringARestart_TakesEffectAfterIt(string call, string sent)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        controller.StartRecording();
        controller.Answer(Enable, command => IsStart(command) ? [] : [Accepted]);
        await PushAsync(controller, "L0D");
        await controller.WaitForCommandAsync(Enable, 2).WithWatchdog();

        Task calling = call switch
        {
            "stop" => set.StopAsync(Token),
            "disposal" => adapter.DisposeAsync().AsTask(),
            _ => set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token),
        };
        calling.IsCompleted.ShouldBeFalse();
        AcceptAll(controller);
        await controller.PushAsync(Accepted);
        await calling.WithWatchdog();
        await PassAsync(time, TimeSpan.FromMinutes(1));

        Sent(controller).ShouldBe(sent);
    }

    /// <summary> A controller that refuses to stop a set that is off allows no restart. Each try is logged </summary>
    [Fact]
    public async Task ARestartWhoseStopIsRefused_DoesNotStartTheSet_AndIsTriedAgain()
    {
        var time = new RestartClock();
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logs);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        controller.Answer(Enable, command => [IsStart(command) ? Accepted : Refused]);
        controller.StartRecording();

        await PushAsync(controller, "L0D");
        await Watchdog.UntilAsync(() => time.Pauses is 1);
        await PassAsync(time, TimeSpan.FromSeconds(5));
        await Watchdog.UntilAsync(() => time.Pauses is 2);
        Sent(controller).ShouldBe("stop0 stop0");
        Warnings(logs).ShouldBe(2);
        await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        AcceptAll(controller);
        controller.StartRecording();
        await PassAsync(time, TimeSpan.FromSeconds(5));
        await controller.WaitForCommandAsync(Enable, 2);

        Sent(controller).ShouldBe("stop0 start0");
    }

    /// <summary> The app got the exception, and no central is connected whose end would start the set </summary>
    [Fact]
    public async Task AStartOfTheAppThatIsRefusedWithoutACentral_IsNotTriedAgain()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await set.StopAsync(Token);
        RefuseStarts(controller);

        await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        AcceptAll(controller);
        controller.StartRecording();
        await PassAsync(time, TimeSpan.FromMinutes(1));

        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> A controller with one link refuses every start while a central is connected </summary>
    [Theory]
    [InlineData("L0", false)]
    [InlineData("L0", true)]
    [InlineData("L", false)]
    [InlineData("L", true)]
    [InlineData("0L", true)]
    public async Task AStartThatIsRefusedWhileACentralIsConnected_IsTriedAgain_OnceItLeft(string reports, bool isChange)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        await PushAsync(controller, reports);
        RefuseStarts(controller);
        // Without the end of the set, the host counts it as advertising
        bool isOff = reports.Contains('0', StringComparison.Ordinal);

        Task starting = isChange
            ? set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token)
            : set.StartAsync(Token);
        // So a start does nothing then, and a change does not start a set that waits for the central
        if (isOff != isChange)
            await Should.ThrowAsync<BleException>(starting);
        else
            await starting;
        await SettleAsync();
        AcceptAll(controller);
        // The missing end arrives late
        if (!isOff && !isChange)
            await PushAsync(controller, "0");
        controller.StartRecording();
        await PushAsync(controller, "D");

        await Watchdog.UntilAsync(() => Starts(controller) is 1);
    }

    [Fact]
    public async Task ASetTheAppStopped_StaysStopped_AlsoWhenTheStopFailed()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        controller.Answer(Enable, _ => [Refused]);
        await Should.ThrowAsync<BleException>(() => set.StopAsync(Token));
        AcceptAll(controller);
        controller.StartRecording();

        await PushAsync(controller, "L0D");
        await SettleAsync();

        controller.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task AStartThatIsCancelledBeforeItIsSent_LeavesAStoppedSetStopped_OnceTheCentralLeft()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartSetAsync(adapter);
        using var unplug = new Unplug(controller);
        await PushAsync(controller, "L0");
        await set.StopAsync(Token);
        await CancelAStartBeforeItIsSentAsync(controller, adapter, set);
        controller.StartRecording();

        await PushAsync(controller, "D");
        await SettleAsync();

        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> A central connects through the set and leaves, and the controller refuses the restart once, which then waits for the clock </summary>
    private static async Task RefuseTheRestartAsync(FakeController controller, RestartClock time)
    {
        RefuseStarts(controller);
        await PushAsync(controller, "L0D");
        await Watchdog.UntilAsync(() => time.Pauses is 1);
    }

    /// <summary> The start waits behind another command and never reaches the controller </summary>
    private static async Task CancelAStartBeforeItIsSentAsync(
        FakeController controller,
        BleAdapter adapter,
        AdvertisingSet set
    )
    {
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task blocking = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address).WithWatchdog();
        using var cancellation = new CancellationTokenSource();
        Task starting = set.StartAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(starting);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await blocking;
    }

    /// <summary> How often a restart failed </summary>
    private static int Warnings(RecordingLoggerFactory logs) =>
        logs.Entries.Count(entry =>
            string.Equals(entry.EventId.Name, "AdvertisingRestartFailed", StringComparison.Ordinal)
        );
}
