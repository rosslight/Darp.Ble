using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit.Sdk;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the tests that stage something from a log event rely on: they fail once the event does not come any more </summary>
public sealed class HookedLoggerFactoryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHookThatDidNotFire_FailsTheTest_AndIsNamed()
    {
        using var logger = new HookedLoggerFactory();
        Task sent = logger.NextAsync(LogPoint.Command(HciOpCode.HCI_Reset));
        logger.OnNext(LogPoint.Command(HciOpCode.HCI_Disconnect), () => { });

        await ResetAsync(logger);

        await sent.WithWatchdog();
        Should
            .Throw<FailException>(logger.ShouldHaveFired)
            .Message.ShouldContain("2005 (Source = Host, PacketName = HCI_DISCONNECT_COMMAND)");
    }

    /// <summary> The same event of another link is another case </summary>
    [Fact]
    public async Task AHook_FiresForItsLinkOnly()
    {
        await using var controller = new FakeController();
        using var logger = new HookedLoggerFactory();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, new FakeTimeProvider(), logger);
        await device.InitializeAsync(Token);
        var ended = 0;
        logger.OnEach(LogPoint.ConnectionDisconnected(0x0002), () => ended++);
        foreach (ushort handle in new ushort[] { 0x0001, 0x0002 })
            await controller.PushAsync(HciAdapter.ConnectionComplete(handle));

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(0x0001));
        int endedAfterFirst = ended;
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(0x0002));

        endedAfterFirst.ShouldBe(0);
        ended.ShouldBe(1);
    }

    private static async Task ResetAsync(HookedLoggerFactory logger)
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, new FakeTimeProvider(), logger);
        await device.InitializeAsync(Token);
    }
}
