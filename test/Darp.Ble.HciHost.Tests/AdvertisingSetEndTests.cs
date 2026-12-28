using System.Diagnostics;
using System.Reflection;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A controller that reports the end of an advertising set twice, always on connection handle 1 </summary>
public sealed class AdvertisingSetEndTests
{
    private static readonly HciMessage Link = HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral);
    private static readonly HciMessage End = EndOf(0);
    private static readonly HciMessage Disconnection = HciMessages.HciDisconnectionCompleteEvent(
        1,
        HciCommandStatus.RemoteUserTerminatedConnection
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndThatIsReportedTwice_DoesNotStopLaterRestarts(bool endsBeforeTheLink)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: true);
        var starts = new RecordedStarts(controller);

        await PushAsync(
            controller,
            endsBeforeTheLink ? [End, Link, End, Disconnection] : [Link, End, End, Disconnection]
        );
        await starts.ShouldBeAsync([0], set);
        await PushAsync(controller, [Link, End, Disconnection]);
        await starts.ShouldBeAsync([0, 0], set);
        await PushAsync(controller, [Link, End, Disconnection]);
        await starts.ShouldBeAsync([0, 0, 0], set);
    }

    [Fact]
    public async Task AnEndThatIsReportedTwice_DoesNotStopTheRestartsOfAnotherSet()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartAsync(adapter, autoRestart: true);
        await using AdvertisingSet second = await StartAsync(adapter, autoRestart: true);
        var starts = new RecordedStarts(controller);

        await PushAsync(controller, [Link, End, End, Disconnection]);
        await starts.ShouldBeAsync([0], first, second);
        await PushAsync(controller, [Link, EndOf(1), Disconnection]);
        await starts.ShouldBeAsync([0, 1], first, second);
        await PushAsync(controller, [Link, End, Disconnection]);
        await starts.ShouldBeAsync([0, 1, 0], first, second);
    }

    /// <summary> The next central came through another set, whose end must not be mixed up with the one reported twice </summary>
    [Fact]
    public async Task AnEndThatIsReportedTwice_DoesNotHideTheEndForTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartAsync(adapter, autoRestart: false);
        await using AdvertisingSet second = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, End, End, Disconnection]);
        await PushAsync(controller, [Link, EndOf(1), Disconnection]);
        var starts = new RecordedStarts(controller);

        await second.StartAsync(Token);

        starts.Sent.ShouldBe([1]);
    }

    /// <summary> An end after the disconnection leaves nothing behind that the next central's own end could be taken for </summary>
    [Fact]
    public async Task AnEndAfterTheDisconnection_DoesNotHideTheEndForTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, Disconnection, End]);
        await set.StartAsync(Token);
        await PushAsync(controller, [End, Link]);
        var starts = new RecordedStarts(controller);

        await set.StartAsync(Token);

        starts.Sent.ShouldBe([0]);
    }

    /// <summary> The repeated end is taken for the next link, but stops nothing, as the set was started since </summary>
    [Fact]
    public async Task AnEndThatIsRepeatedAfterTheDisconnection_DoesNotDropTheEndOfTheNextRun()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await StartAsync(adapter, autoRestart: false);
        await using AdvertisingSet second = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, End, Disconnection, End]);
        await first.StartAsync(Token);
        await PushAsync(controller, [Link, End, Disconnection]);
        await PushAsync(controller, [Link, EndOf(1), Disconnection]);
        var starts = new RecordedStarts(controller);

        await first.StartAsync(Token);

        starts.Sent.ShouldBe([0]);
    }

    /// <summary> The new set gets the advertising handle of the removed one, which the repeated end names </summary>
    [Fact]
    public async Task AnEndThatIsRepeatedForARemovedSet_DoesNotDropTheEndOfTheSetThatReplacesIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet removed = await StartAsync(adapter, autoRestart: false);
        await using AdvertisingSet other = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, End, Disconnection, End]);
        await removed.DisposeAsync();
        await using AdvertisingSet replacement = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, End, Disconnection]);
        await PushAsync(controller, [Link, EndOf(1), Disconnection]);
        var starts = new RecordedStarts(controller);

        await replacement.StartAsync(Token);

        starts.Sent.ShouldBe([0]);
    }

    /// <summary> The second disconnection comes when the next central's end is reported already, but not its link </summary>
    [Fact]
    public async Task ADisconnectionThatIsReportedTwice_DoesNotDropTheEndForTheNextCentral()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, Disconnection, End]);
        await set.StartAsync(Token);
        await PushAsync(controller, [End, Disconnection, Link]);
        var starts = new RecordedStarts(controller);

        await set.StartAsync(Token);

        starts.Sent.ShouldBe([0]);
    }

    /// <summary> The controller never reports the first disconnection, but gives the connection handle to the next central </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisconnectionThatIsNotReported_DoesNotHideTheEndForTheNextCentral(bool endsBeforeTheLink)
    {
        bool isDebug =
            typeof(HciDevice).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled is true;
        Assert.SkipWhen(isDebug, "A Debug build of the host asserts that no link has the connection handle yet");
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        AdvertisingSet set = await StartAsync(adapter, autoRestart: false);
        await PushAsync(controller, [Link, End]);
        await set.StartAsync(Token);
        await PushAsync(controller, endsBeforeTheLink ? [End, Link] : [Link, End]);
        var starts = new RecordedStarts(controller);

        await set.StartAsync(Token);

        starts.Sent.ShouldBe([0]);
        // Closing waits for the first disconnection until a timeout
        Task closing = adapter.DisposeAsync().AsTask();
        await HciAdapter.TimeOutAsync(closing, time);
        await closing.WithWatchdog();
    }

    private static HciMessage EndOf(byte advertisingHandle) => HciAdapter.SetTerminated(advertisingHandle, 1);

    private static async Task PushAsync(FakeController controller, HciMessage[] messages)
    {
        foreach (HciMessage message in messages)
            await controller.PushAsync(message);
    }

    private static Task<AdvertisingSet> StartAsync(BleAdapter adapter, bool autoRestart) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 }),
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: autoRestart,
            cancellationToken: Token
        );

    /// <summary> The advertising handles of the sets the host started, in order </summary>
    private sealed class RecordedStarts(FakeController controller)
    {
        private readonly FakeController _controller = controller;
        private readonly int _before = Starts(controller).Length;

        public byte[] Sent => Starts(_controller)[_before..];

        /// <summary> Waits for the restarts </summary>
        public async Task ShouldBeAsync(byte[] expected, params AdvertisingSet[] sets)
        {
            await Watchdog.UntilAsync(() => Sent.Length >= expected.Length);
            // Runs after a restart that began, so the sets advertise again
            foreach (AdvertisingSet set in sets)
                await set.SetAdvertisingDataAsync(set.Data, Token);
            Sent.ShouldBe(expected);
        }

        private static byte[] Starts(FakeController controller) =>
            [
                .. controller
                    .Messages.Where(message =>
                        message.Direction is HciDirection.HostToController
                        && message.PduBytes[0] is 0x39
                        && message.PduBytes[3] is 0x01
                    )
                    .Select(message => message.PduBytes[5]),
            ];
    }
}
