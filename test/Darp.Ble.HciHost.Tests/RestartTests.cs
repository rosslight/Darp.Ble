using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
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
