using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Starts sets with autoRestart, plays the controller's reports of a central, and reads which sets the host started and stopped </summary>
internal static class RestartRig
{
    public const HciOpCode Enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
    public static readonly HciMessage Accepted = HciMessage.CommandCompleteEventToHost("01392000");
    public static readonly HciMessage Refused = HciMessage.CommandCompleteEventToHost("0139200D");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static Task<AdvertisingSet> StartSetAsync(BleAdapter adapter, bool autoRestart = true) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 }),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: autoRestart,
            cancellationToken: Token
        );

    /// <summary> Reports in order: L is a link, D its disconnection, both on the same handle; a digit is the end of that set </summary>
    public static async Task PushAsync(FakeController controller, string reports)
    {
        foreach (HciMessage report in Reports(reports))
            await controller.PushAsync(report);
    }

    /// <inheritdoc cref="PushAsync"/>
    public static IEnumerable<HciMessage> Reports(string reports) =>
        reports.Select(report =>
            report switch
            {
                'L' => HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral),
                'D' => HciMessages.HciDisconnectionCompleteEvent(1),
                _ => HciAdapter.SetTerminated((byte)(report - '0'), 1),
            }
        );

    public static void AcceptAll(FakeController controller) => controller.Answer(Enable, _ => [Accepted]);

    /// <summary> Stops are still accepted </summary>
    public static void RefuseStarts(FakeController controller) =>
        controller.Answer(Enable, command => [IsStart(command) ? Refused : Accepted]);

    public static bool IsStart(HciMessage command) => command.PduBytes[3] is 1;

    /// <summary> The starts and stops the host sent since the recording started, with the handle of the set: "stop0 start0" </summary>
    public static string Sent(FakeController controller) =>
        string.Join(
            ' ',
            controller
                .Messages.Where(message => message.Direction is HciDirection.HostToController)
                .Where(message => message.PduBytes[0] is 0x39)
                .Select(message => $"{(IsStart(message) ? "start" : "stop")}{message.PduBytes[5]}")
        );

    /// <summary> How often the host started a set since the recording started </summary>
    public static int Starts(FakeController controller, int set = 0) =>
        Sent(controller).Split(' ').Count(sent => sent.Equals($"start{set}", StringComparison.Ordinal));

    /// <summary> Long enough for a restart that begins at once, to see that none does. One that is expected has a signal to wait for </summary>
    public static Task SettleAsync() => Task.Delay(50, Token);

    /// <summary> Moves the clock on in steps, each long enough for a restart that is due </summary>
    public static async Task PassAsync(FakeTimeProvider time, TimeSpan duration)
    {
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(10, Token);
            time.Advance(duration / 10);
        }
        await SettleAsync();
    }
}

/// <summary> A clock that tells when a restart that failed waits for it, so a test can move it on </summary>
internal sealed class RestartClock : FakeTimeProvider
{
    private static readonly TimeSpan RestartPause = TimeSpan.FromSeconds(5);
    private int _pauses;

    /// <summary> How often a restart that failed began to wait for its next try </summary>
    public int Pauses => Volatile.Read(ref _pauses);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        // The restart waits with Task.Delay, which hands its task to the timer. The end of a central starts a timer that is
        // as long, but has no task
        if (state is Task && dueTime == RestartPause)
            Interlocked.Increment(ref _pauses);
        return timer;
    }
}
