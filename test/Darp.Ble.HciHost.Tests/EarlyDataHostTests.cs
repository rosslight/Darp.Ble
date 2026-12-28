using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the host does with early data while it logs, and across a reset </summary>
public sealed class EarlyDataHostTests
{
    private const ushort Handle = 0x0001;
    private const ushort OtherHandle = 0x0002;
    private const int DroppedWarning = 2092;
    private const int KeptDebug = 2094;
    private const int Room = 32;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(1);
    private static readonly byte[] MtuRequest = [(byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00];

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The app's logger takes time, in which the old link has to count as down already </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileExpiredDataIsLogged_NoDisconnectGoesToTheNextLink(bool isEndReported)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        using var isLogging = new ManualResetEventSlim();
        using var isDone = new ManualResetEventSlim();
        var isPausedUntilDone = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Id != DroppedWarning)
                return;
            isLogging.Set();
            isPausedUntilDone = isDone.Wait(Watchdog, CancellationToken.None);
        });
        await using HciDevice device = Device(controller, time, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        await controller.PushAsync(HciMessages.AttToHost(OtherHandle, MtuRequest));
        time.Advance(Patience);
        controller.StartRecording();

        Task next = controller.PushAsync(
            isEndReported
                ? HciMessages.HciDisconnectionCompleteEvent(Handle)
                : HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral)
        );
        isLogging.Wait(Watchdog, Token).ShouldBeTrue();
        Task disconnecting = DisconnectAsync(old);
        await Task.WhenAny(disconnecting, controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect))
            .WaitAsync(Watchdog, Token);
        IReadOnlyList<HciOpCode> sent = controller.Commands;
        isDone.Set();
        await next;

        await Record.ExceptionAsync(() => disconnecting.WaitAsync(Watchdog, Token));
        isPausedUntilDone.ShouldBeTrue();
        sent.ShouldBeEmpty();
    }

    /// <summary> The answer has to be taken before the log, or a command sent meanwhile takes it for its own </summary>
    [Fact]
    public async Task WhileExpiredDataIsLogged_ALateAnswerDoesNotAnswerTheNextCommand()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var isLogging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var isDone = new ManualResetEventSlim();
        var isPausedUntilDone = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Id != DroppedWarning)
                return;
            isLogging.TrySetResult();
            isPausedUntilDone = isDone.Wait(Watchdog, CancellationToken.None);
        });
        await using HciDevice device = Device(controller, time, logger);
        await device.InitializeAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = device.SetRandomAddressAsync(1, Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        // Room for the next command
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(HciSettings.Default.CommandTimeout);
        await Should.ThrowAsync<TimeoutException>(first);
        // The next command waits for the late answer half a timeout longer; the data expires right before that ends
        TimeSpan wait = HciSettings.Default.CommandTimeout * 0.5;
        time.Advance(wait - Patience - Moment);
        await controller.PushAsync(HciMessages.AttToHost(OtherHandle, MtuRequest));
        time.Advance(Patience);

        // Command Disallowed
        Task lateAnswer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await isLogging.Task.WaitAsync(Watchdog, Token);
        time.Advance(Moment);
        Task second = device.SetRandomAddressAsync(2, Token);
        await controller
            .WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2)
            .WaitAsync(Watchdog, Token);
        isDone.Set();
        await lateAnswer;
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        await second.WaitAsync(Watchdog, Token);
        isPausedUntilDone.ShouldBeTrue();
    }

    /// <summary> The links are gone with the reset, whether the data came before it or during the setup that follows </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DataFromBeforeARepeatedReset_DoesNotReachTheNextLinkOnTheHandle(bool isBeforeReset)
    {
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using HciDevice device = Device(controller, new FakeTimeProvider(), logger);
        await device.Host.ResetAsync(Token);
        HciMessage request = HciMessages.AttToHost(Handle, MtuRequest);
        if (isBeforeReset)
            await controller.PushAsync(request);
        else
            controller.Answer(HciOpCode.HCI_LE_Set_Event_Mask, _ =>
                [request, HciMessage.CommandCompleteEventToHost("01012000")]
            );

        await device.Host.ResetAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldBeEmpty();
        // During the setup it is not even kept, as the setup may end at any moment
        logger.Entries.Count(entry => entry.EventId.Id == KeptDebug).ShouldBe(isBeforeReset ? 1 : 0);
        logger.Entries.Count(entry => entry.EventId.Id == DroppedWarning).ShouldBe(1);
    }

    /// <summary> The host gave up on the reset, but the controller did it </summary>
    [Fact]
    public async Task DataFromBeforeAResetThatIsAnsweredLate_DoesNotReachTheNextLinkOnTheHandle()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using HciDevice device = new(
            controller,
            randomAddress: 0,
            HciSettings.Default with
            {
                CommandTimeout = Patience * 0.5,
            },
            time,
            loggerFactory: null
        );
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        controller.Hold(HciOpCode.HCI_Reset);
        controller.StartRecording();
        Task reset = device.Host.ResetAsync(Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Reset);
        time.Advance(Patience * 0.5);
        await Should.ThrowAsync<TimeoutException>(reset);

        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01030C00"));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldBeEmpty();
    }

    /// <summary> The controller did not reset, so its links and their data are still good </summary>
    [Fact]
    public async Task ARequestThatOvertakesItsConnectionComplete_IsAnswered_AfterAResetThatFailed()
    {
        await using var controller = new FakeController();
        await using HciDevice device = Device(controller, new FakeTimeProvider(), loggerFactory: null);
        await device.InitializeAsync(Token);
        controller.AnswerCommandComplete(HciOpCode.HCI_Reset, "01030C0C");
        await Should.ThrowAsync<HciCommandFailedException>(() => device.Host.ResetAsync(Token));

        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldHaveSingleItem();
    }

    /// <summary> Only the time until the link was reported counts, not the time the app's logger takes with the report </summary>
    [Fact]
    public async Task ARequestThatExpiresWhileItsConnectionCompleteIsLogged_IsAnswered()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var isSlow = false;
        using var logger = new RecordingLoggerFactory(onLog: _ =>
        {
            if (isSlow)
                time.Advance(Moment);
        });
        await using HciDevice device = Device(controller, time, logger);
        await device.InitializeAsync(Token);

        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        time.Advance(Patience - Moment);
        isSlow = true;
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldHaveSingleItem();
    }

    /// <summary> The time the app's logger takes with a packet that expired does not bring it past the end of the old link </summary>
    [Fact]
    public async Task DataSoonAfterTheEndOfALink_IsDropped_AlsoWhenTheLoggerIsSlow()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Id == DroppedWarning)
                time.Advance(Moment);
        });
        await using HciDevice device = Device(controller, time, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciMessages.AttToHost(OtherHandle, MtuRequest));
        time.Advance(Moment);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
        time.Advance(Patience - Moment);

        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldBeEmpty();
    }

    /// <summary> The time counts from the end of the old link, however the host learns of it, not from when the app's logger is done with it </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestLongEnoughAfterTheEndOfALink_IsAnswered_AlsoWhenTheLoggerIsSlow(bool isEndReported)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Disconnect);
        var isSlow = false;
        using var logger = new RecordingLoggerFactory(onLog: _ =>
        {
            if (isSlow)
                time.Advance(Moment);
        });
        await using HciDevice device = Device(controller, time, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        Task disconnecting = DisconnectAsync(old);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        DateTimeOffset end = time.GetUtcNow();
        isSlow = true;
        await controller.PushAsync(
            isEndReported
                ? HciMessages.HciDisconnectionCompleteEvent(Handle)
                : FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier)
        );
        isSlow = false;
        time.Advance(end + Patience - Moment - time.GetUtcNow());

        // Still too soon, so it is not answered
        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        time.Advance(Moment);
        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldHaveSingleItem();
        controller.Fail(new IOException("The dongle was unplugged"));
        await Record.ExceptionAsync(() => disconnecting.WaitAsync(Watchdog, Token));
    }

    /// <summary> The time the app's logger takes with the packet itself counts too </summary>
    [Fact]
    public async Task DataThatExpiresWhileItIsLogged_IsDropped()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Id == KeptDebug)
                time.Advance(Patience);
        });
        await using HciDevice device = Device(controller, time, logger);
        await device.InitializeAsync(Token);

        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldBeEmpty();
    }

    /// <summary> Data nobody waits for must not cost the next link its request </summary>
    [Fact]
    public async Task ExpiredData_TakesNoRoom()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using HciDevice device = Device(controller, time, loggerFactory: null);
        await device.InitializeAsync(Token);
        for (var i = 0; i < Room; i++)
            await controller.PushAsync(HciMessages.AttToHost(OtherHandle, MtuRequest));
        time.Advance(Patience);

        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral));

        controller.AclPackets.ShouldHaveSingleItem().Handle.ShouldBe(Handle);
    }

    private static Task DisconnectAsync(AclConnection link) =>
        link.Device.Host.QueryCommandStatusAsync(
            new HciDisconnectCommand
            {
                ConnectionHandle = link.ConnectionHandle,
                Reason = HciCommandStatus.RemoteUserTerminatedConnection,
            },
            cancellationToken: link.DisconnectToken
        );

    private static HciDevice Device(FakeController controller, TimeProvider time, ILoggerFactory? loggerFactory) =>
        new(controller, randomAddress: 0, HciSettings.Default, time, loggerFactory);
}
