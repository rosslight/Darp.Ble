using System.Diagnostics;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using SetEventMask = Darp.Ble.Hci.Payload.Command.HciSetEventMaskCommand;
using SetLeEventMask = Darp.Ble.Hci.Payload.Command.HciLeSetEventMaskCommand;
using SetRandomAddress = Darp.Ble.Hci.Payload.Command.HciLeSetRandomAddressCommand;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Sending commands only while the controller has room for them (Core Vol 4 Part E 4.4) </summary>
public sealed class CommandFlowTests
{
    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AfterTheControllerReportsNoRoomForCommands_TheNextCommandWaitsUntilItReportsRoomAgain()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // A successful answer that leaves no room for another command
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Random_Address, "00052000");
        await adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Random_Address, "01052000");
        controller.StartRecording();

        Task second = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));
        await second;

        controller
            .Messages.Select(message => message.Type)
            .ShouldBe([HciPacketType.HciEvent, HciPacketType.HciCommand, HciPacketType.HciEvent]);
    }

    [Fact]
    public async Task ACommandThatTimedOut_UsedUpItsRoom_SoTheNextOneWaitsUntilTheControllerReportsRoom()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(first);
        controller.StartRecording();

        Task second = SetEventMaskAsync(device);
        // The fake transport records commands as they are sent, so this needs no wait
        int sentBeforeRoom = controller.Commands.Count;
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));
        await second;

        sentBeforeRoom.ShouldBe(0);
    }

    [Fact]
    public async Task ALateAnswerToACommandThatTimedOut_GivesRoomBack_ButDoesNotAnswerTheNextCommand()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        // Room for two: the next command still waits until the controller reports again
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("020000"));
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(first);

        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        int sentBeforeTheLateAnswer = controller.Commands.Count(command =>
            command == HciOpCode.HCI_LE_Set_Random_Address
        );
        // The first command's answer, Command Disallowed, comes late
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        sentBeforeTheLateAnswer.ShouldBe(1);
        (await second).Status.ShouldBe(HciCommandStatus.Success);
    }

    /// <summary> An answer names only the opcode, so nothing else tells whose it is </summary>
    [Fact]
    public async Task ACommandThatTimedOut_HoldsBackTheNextWithItsOpCode_AlsoWhenTheControllerHasRoom()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        // Room for another command, although the first one is not answered
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(first);

        // Another command goes
        await SetEventMaskAsync(device);
        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        // The first command's answer, Command Disallowed, comes late
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await second).Status.ShouldBe(HciCommandStatus.Success);
    }

    [Fact]
    public async Task ACommandWhoseEarlierAnswerIsMissing_HoldsBackNoOther_AndGoesOnceThatAnswerCountsAsLost()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        await TimeOutWithRoomAsync(device, controller, time);
        controller.StartRecording();
        time.Advance(TimeSpan.FromSeconds(1));

        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        await SetEventMaskAsync(device).WaitAsync(Watchdog, Token);
        HciOpCode[] sentBeforeItIsLost = [.. controller.Commands];
        await HciAdapter.TimeOutAsync(second, time);

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
        sentBeforeItIsLost.ShouldBe([HciOpCode.HCI_Set_Event_Mask]);
    }

    /// <summary> Every answer to another command ends the wait for a moment, which must not cost time either </summary>
    [Fact]
    public async Task ACommandHeldBackForItsOpCode_HasItsWholeTimeoutForItsAnswer_AlsoWhenOthersGoMeanwhile()
    {
        await using var controller = new FakeController();
        var time = new LockingFakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        await TimeOutWithRoomAsync(device, controller, time);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        controller.StartRecording();

        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        time.Advance(TimeSpan.FromSeconds(2));
        await SetEventMaskAsync(device).WaitAsync(Watchdog, Token);
        await SetEventMaskAsync(device).WaitAsync(Watchdog, Token);
        Task sent = controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        // In small steps, so little of its timeout is over once it is sent
        await Testing.Watchdog.UntilAsync(
            () => sent.IsCompleted,
            step: () => time.Advance(TimeSpan.FromMilliseconds(10))
        );
        time.Advance(TimeSpan.FromSeconds(4.5));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    /// <summary> The missing answer comes, but the command held back for it has to wait on, and others queue behind it </summary>
    [Theory]
    [InlineData(false)] // For room
    [InlineData(true)] // For another command in flight
    public async Task ACommandBehindOneThatWasHeldBack_IsSent(bool isAnotherInFlight)
    {
        await using var controller = new FakeController();
        var time = new LockingFakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        await TimeOutWithRoomAsync(device, controller, time);
        // Room for the next command, but no answer
        controller.Answer(HciOpCode.HCI_LE_Set_Random_Address, _ => [FakeController.CommandStatus(HciOpCode.None)]);
        controller.Hold(HciOpCode.HCI_Set_Event_Mask);
        controller.StartRecording();

        Task heldBack = SetRandomAddressAsync(device, 2);
        Task inFlight = isAnotherInFlight ? SetEventMaskAsync(device) : Task.CompletedTask;
        // The missing answer
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(isAnotherInFlight ? "01052000" : "00052000"));
        // Long enough for the command to queue again
        await Task.Delay(50, Token);
        time.Advance(TimeSpan.FromSeconds(1));
        Task behind = SetLeEventMaskAsync(device);
        time.Advance(TimeSpan.FromSeconds(1));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(isAnotherInFlight ? "01010C00" : "010000"));
        await HciAdapter.TimeOutAsync(Task.WhenAll(heldBack, behind), time);

        await behind.WaitAsync(Watchdog, Token);
        await inFlight.WaitAsync(Watchdog, Token);
        await Should.ThrowAsync<TimeoutException>(heldBack.WaitAsync(Watchdog, Token));
    }

    [Theory]
    [InlineData(uint.MaxValue - 1)] // The longest a timer takes
    [InlineData(-1)] // Infinite
    [InlineData(-1.5)] // Timers drop the fraction
    public async Task ACommandWithAnExtremeTimeout_CanBeHeldBack(double milliseconds)
    {
        await using var controller = new FakeController();
        var time = new LockingFakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        await TimeOutWithRoomAsync(device, controller, time);

        Task<HciLeSetRandomAddressResult> second = device.Host.QueryCommandCompletionAsync<
            SetRandomAddress,
            HciLeSetRandomAddressResult
        >(new SetRandomAddress(2), TimeSpan.FromMilliseconds(milliseconds), Token);
        await HciAdapter.TimeOutAsync(second, time);

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    /// <summary> A command waits longer for one earlier answer only, or the last one would wait for all before it </summary>
    [Fact]
    public async Task CommandsWhoseAnswersAreAllMissing_DoNotAddUpTheirWaits()
    {
        await using var controller = new FakeController();
        var time = new LockingFakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        // Room for the next command, but no answer
        controller.Answer(HciOpCode.HCI_LE_Set_Random_Address, _ => [FakeController.CommandStatus(HciOpCode.None)]);
        DateTimeOffset started = time.GetUtcNow();
        var commands = new List<Task>();
        for (var i = 0; i < 5; i++)
        {
            commands.Add(SetRandomAddressAsync(device, 1));
            time.Advance(TimeSpan.FromSeconds(0.9));
        }

        Task all = Task.WhenAll(commands);
        await HciAdapter.TimeOutAsync(all, time);

        await Should.ThrowAsync<TimeoutException>(all.WaitAsync(Watchdog, Token));
        // The last one started after 3.6 seconds and has 5, and 2.5 more for the lost answer to the first
        (time.GetUtcNow() - started).ShouldBeLessThan(TimeSpan.FromSeconds(14));
    }

    /// <summary> The command times out soon after it was sent, but the controller has as long to answer it as any other </summary>
    [Fact]
    public async Task ACommandSentLateInItsTimeout_HoldsBackTheNextWithItsOpCode_AsLongAsItsAnswerMayCome()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_Set_Event_Mask);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        controller.StartRecording();
        Task other = SetEventMaskAsync(device);
        Task first = SetRandomAddressAsync(device, 1);
        time.Advance(TimeSpan.FromSeconds(4));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01010C00"));
        await other;
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(1));
        await Should.ThrowAsync<TimeoutException>(first);

        time.Advance(TimeSpan.FromSeconds(3));
        // Sent at once, if it did not wait
        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        // The first command's answer, Command Disallowed, comes four seconds after it was sent
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    /// <summary> The second command goes while the late answer to the first, whose time is just up, is still being handled </summary>
    [Fact]
    public async Task ALateAnswer_DoesNotEndTheWaitForTheAnswerToACommandSentSince()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        var handlingLateAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var secondIsSent = new ManualResetEventSlim();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name != "LateCommandAnswer")
                return;
            handlingLateAnswer.TrySetResult();
            secondIsSent.Wait(Watchdog, CancellationToken.None);
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(first);
        time.Advance(TimeSpan.FromSeconds(2.499));
        Task lateAnswer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await handlingLateAnswer.Task.WaitAsync(Watchdog, Token);
        time.Advance(TimeSpan.FromSeconds(0.001));
        Task second = SetRandomAddressAsync(device, 2);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        secondIsSent.Set();
        await lateAnswer;
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(second);

        Task<HciLeSetRandomAddressResult> third = SetRandomAddressAsync(device, 3);
        // The second command's answer, Command Disallowed, comes late
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 3);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await third.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    /// <summary> The time of the first command is up between its late answer and whatever logging that answer takes </summary>
    [Fact]
    public async Task ALateAnswer_DoesNotAnswerACommandSentWhileItIsLogged()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        var loggingAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var secondIsSent = new ManualResetEventSlim();
        var isLate = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!isLate || !entry.Message.Contains("COMMAND_COMPLETE", StringComparison.Ordinal))
                return;
            isLate = false;
            loggingAnswer.TrySetResult();
            secondIsSent.Wait(Watchdog, CancellationToken.None);
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(first);
        time.Advance(TimeSpan.FromSeconds(2.499));
        isLate = true;
        // The first command's answer, Command Disallowed, comes late
        Task lateAnswer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await loggingAnswer.Task.WaitAsync(Watchdog, Token);
        time.Advance(TimeSpan.FromSeconds(0.001));

        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        secondIsSent.Set();
        await lateAnswer;
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    [Fact]
    public async Task TheTimeForAnAnswer_StartsWhenTheCommandIsSent_NotWhenItsTurnCame()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        TimeSpan untilSent = TimeSpan.Zero;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            // Logged after the command got its turn, before it is sent
            if (entry.EventId.Name != "PacketTransmission")
                return;
            time.Advance(untilSent);
            untilSent = TimeSpan.Zero;
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        untilSent = TimeSpan.FromSeconds(1);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(4));
        await Should.ThrowAsync<TimeoutException>(first);
        // 7 seconds after the command was sent, 8 after its turn came
        time.Advance(TimeSpan.FromSeconds(3));

        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        // The first command's answer, Command Disallowed, comes late
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    [Fact]
    public async Task AReset_EndsTheWaitForEarlierAnswers()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        await TimeOutWithRoomAsync(device, controller, time);

        await device.Host.ResetAsync(Token);

        HciLeSetRandomAddressResult result = await SetRandomAddressAsync(device, 2).WaitAsync(Watchdog, Token);
        result.Status.ShouldBe(HciCommandStatus.Success);
    }

    /// <summary> The reset gives its turn up before its caller goes on </summary>
    [Fact]
    public async Task AReset_DoesNotEndTheWaitForTheAnswerToACommandSentRightAfterIt()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_Reset);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        controller.StartRecording();
        using var firstIsSent = new ManualResetEventSlim();
        using ActivityListener listener = HoldUpAfterReset(firstIsSent);
        Task reset = device.Host.ResetAsync(Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Reset);
        Task first = SetRandomAddressAsync(device, 1);
        // The commands the reset goes on with time out later than the first one
        time.Advance(TimeSpan.FromSeconds(1));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01030C00"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address).WaitAsync(Watchdog, Token);
        firstIsSent.Set();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        // Until the reset went on, its next command waits behind the first one
        time.Advance(TimeSpan.FromSeconds(4));
        await Should.ThrowAsync<TimeoutException>(first);
        await reset.WaitAsync(Watchdog, Token);

        Task<HciLeSetRandomAddressResult> second = SetRandomAddressAsync(device, 2);
        // The first command's answer, Command Disallowed, comes late
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        (await second.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
    }

    [Fact]
    public async Task ACommandWaitingForRoom_TimesOutLikeAnyCommand()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));

        Task waiting = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        time.Advance(TimeSpan.FromSeconds(5));

        (await Should.ThrowAsync<BleException>(waiting)).IsTransient.ShouldBeTrue();
        controller.Commands.ShouldNotContain(HciOpCode.HCI_LE_Set_Random_Address);
    }

    [Fact]
    public async Task ATransportFailure_EndsACommandWaitingForRoom()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        Task waiting = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);

        controller.Fail(new IOException("The port is gone"));

        (await Should.ThrowAsync<BleException>(waiting)).IsTransient.ShouldBeFalse();
        controller.Commands.ShouldNotContain(HciOpCode.HCI_LE_Set_Random_Address);
    }

    [Fact]
    public async Task ARefusedCommand_GivesItsRoomBack_OnlyIfTheControllerDidNotReportSince()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(HciOpCode.HCI_LE_Set_Random_Address, _ =>
        {
            // The controller reports no room after the command took it, before the transport refuses the command
            controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000")).GetAwaiter().GetResult();
            throw new IOException("The port is busy");
        });
        await Should.ThrowAsync<BleException>(() =>
            adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token)
        );
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Random_Address, "01052000");
        controller.StartRecording();

        Task next = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        int sentBeforeRoom = controller.Commands.Count;
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));
        await next;

        sentBeforeRoom.ShouldBe(0);
    }

    [Fact]
    public async Task AnEventThatOnlyGivesRoomForCommands_DoesNotAnswerTheCommandInFlight()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        var address = BleAddress.CreateRandomAddress((UInt48)0xC1C2C3C4C5C6);
        Task setting = adapter.SetRandomAddressAsync(address, Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);

        // One credit, opcode 0x0000
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await setting;

        adapter.RandomAddress.ShouldBe(address);
    }

    /// <summary> The report of room comes while the answer before it is still on its way to whoever sent the command </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoomReportedRightBehindAnAnswerWithoutRoom_LetsTheNextCommandGo(bool isAfterEveryCommand)
    {
        // The report has to win a race, so once is not enough
        for (var i = 0; i < 5; i++)
        {
            await using var controller = new FakeController();
            foreach ((HciOpCode opCode, string parameters) in FakeController.DefaultCommandCompletes)
            {
                if (opCode is not HciOpCode.HCI_Reset && !isAfterEveryCommand)
                    continue;
                HciMessage withoutRoom = HciMessage.CommandCompleteEventToHost($"00{parameters[2..]}");
                controller.Answer(opCode, _ => [withoutRoom, HciMessage.CommandCompleteEventToHost("010000")]);
            }
            var time = new FakeTimeProvider();
            await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);

            await device.Host.ResetAsync(Token).WaitAsync(Watchdog, Token);
            await SetRandomAddressAsync(device, 1).WaitAsync(Watchdog, Token);
        }
    }

    /// <summary> The command ends before the host is done with its answer, and the controller had reported room before </summary>
    [Fact]
    public async Task AnAnswerWithoutRoom_KeepsTheNextCommandBack_AlsoWhileItIsStillHandled()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task<HciLeSetRandomAddressResult> first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        using var secondHasStarted = new ManualResetEventSlim();
        // Gets the answer after the command
        using IDisposable subscription = device.Host.Subscribe(new BlockingSink(secondHasStarted));
        controller.StartRecording();

        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("00052000"));
        await first.WaitAsync(Watchdog, Token);
        Task second = SetEventMaskAsync(device);
        // The fake transport records commands as they are sent, so this needs no wait
        int sentBeforeRoom = controller.Commands.Count;
        secondHasStarted.Set();
        await answer;
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await second.WaitAsync(Watchdog, Token);

        sentBeforeRoom.ShouldBe(0);
    }

    /// <summary> The answer to an earlier command with the opcode is lost, and the wait for it is over </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommandWhoseTraceThrows_IsNotSent_AndLeavesTheRoomToTheNext(bool isAnEarlierAnswerLost)
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        var failure = new InvalidOperationException("Logging failed");
        var isThrowing = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (isThrowing && entry.Message.Contains("RANDOM_ADDRESS_COMMAND", StringComparison.Ordinal))
                throw failure;
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.Host.ResetAsync(Token);
        if (isAnEarlierAnswerLost)
        {
            await TimeOutWithRoomAsync(device, controller, time);
            time.Advance(TimeSpan.FromSeconds(2.5));
        }
        controller.StartRecording();

        isThrowing = true;
        Exception? thrown = await Record.ExceptionAsync(() =>
            SetRandomAddressAsync(device, 2).WaitAsync(Watchdog, Token)
        );
        isThrowing = false;
        await SetRandomAddressAsync(device, 3).WaitAsync(Watchdog, Token);

        thrown.ShouldBe(failure);
        controller.Commands.ShouldBe([HciOpCode.HCI_LE_Set_Random_Address]);
    }

    /// <summary>
    /// The answer to an earlier command, which counted as lost, comes after all while the next one with its opcode is about
    /// to be sent. The host still handles that answer when the command fails
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACommandThatIsNotSent_GivesNoRoomBack_WhenAnAnswerCameMeanwhile(
        bool isRefusedByTransport,
        bool hasAnswerRoom
    )
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var failSending = new ManualResetEventSlim();
        using var goOnAnswering = new ManualResetEventSlim();
        var isRetrying = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!isRetrying)
                return;
            bool isCommand = entry.Message.Contains("RANDOM_ADDRESS_COMMAND", StringComparison.Ordinal);
            if (isCommand && !isRefusedByTransport && sending.TrySetResult())
                FailAfter(failSending);
            else if (entry.Message.Contains("COMMAND_COMPLETE", StringComparison.Ordinal) && answering.TrySetResult())
            {
                goOnAnswering.Wait(Watchdog, CancellationToken.None);
            }
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, logger);
        await device.Host.ResetAsync(Token);
        await TimeOutWithRoomAsync(device, controller, time);
        time.Advance(TimeSpan.FromSeconds(2.5));
        if (isRefusedByTransport)
        {
            controller.Answer(HciOpCode.HCI_LE_Set_Random_Address, _ =>
            {
                sending.TrySetResult();
                FailAfter(failSending);
                return [];
            });
        }

        isRetrying = true;
        Task retry = Task.Run(() => SetRandomAddressAsync(device, 2), Token);
        await sending.Task.WaitAsync(Watchdog, Token);
        // The earlier command's answer, Command Disallowed
        string lateAnswer = hasAnswerRoom ? "0105200C" : "0005200C";
        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost(lateAnswer));
        await answering.Task.WaitAsync(Watchdog, Token);
        failSending.Set();
        await Should.ThrowAsync<Exception>(retry.WaitAsync(Watchdog, Token));
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Random_Address, "01052000");
        controller.StartRecording();
        // With room the same command, which must not take the answer for its own
        Task next = hasAnswerRoom ? SetRandomAddressAsync(device, 3) : SetEventMaskAsync(device);
        // The fake transport records commands as they are sent, so this needs no wait
        int sentWhileAnswering = controller.Commands.Count;
        goOnAnswering.Set();
        await answer;
        int sentAfterwards = controller.Commands.Count;
        if (!hasAnswerRoom)
            await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await next.WaitAsync(Watchdog, Token);

        sentWhileAnswering.ShouldBe(0);
        if (!hasAnswerRoom)
            sentAfterwards.ShouldBe(0);
    }

    private static void FailAfter(ManualResetEventSlim mayFail)
    {
        mayFail.Wait(Watchdog, CancellationToken.None);
        throw new InvalidOperationException("Sending failed");
    }

    /// <summary> The controller reported room before the answer, and the sender goes on before the host is done with it </summary>
    [Fact]
    public async Task TheRoomOfAnAnswer_IsForOneCommandOnly()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        controller.Hold(HciOpCode.HCI_Set_Event_Mask);
        Task<HciLeSetRandomAddressResult> first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        using var secondHasStarted = new ManualResetEventSlim();
        using IDisposable subscription = device.Host.Subscribe(new BlockingSink(secondHasStarted));
        // The setup sent this command too
        controller.StartRecording();

        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await first.WaitAsync(Watchdog, Token);
        Task second = SetEventMaskAsync(device);
        secondHasStarted.Set();
        await answer;
        await controller.WaitForCommandAsync(HciOpCode.HCI_Set_Event_Mask).WaitAsync(Watchdog, Token);
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(second.WaitAsync(Watchdog, Token));
        controller.StartRecording();
        Task third = SetLeEventMaskAsync(device);
        int sentBeforeRoom = controller.Commands.Count;
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await third.WaitAsync(Watchdog, Token);

        sentBeforeRoom.ShouldBe(0);
    }

    [Fact]
    public async Task AnAnswerWhoseTraceThrows_StillEndsItsCommand_AndGivesRoomForTheNext()
    {
        await using var controller = new FakeController();
        var failure = new InvalidOperationException("Logging failed");
        var isThrowing = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (isThrowing && entry.Message.Contains("COMMAND_COMPLETE", StringComparison.Ordinal))
                throw failure;
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, new FakeTimeProvider(), logger);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task<HciLeSetRandomAddressResult> first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);

        isThrowing = true;
        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        // The transport learns about it, as about anything that fails while a packet is handled
        (await Should.ThrowAsync<InvalidOperationException>(answer)).ShouldBe(failure);
        isThrowing = false;

        (await first.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
        await SetEventMaskAsync(device).WaitAsync(Watchdog, Token);
    }

    /// <summary> Holds up what follows a reset of this test, once the next command may go: the span of the reset ends in between </summary>
    private static ActivityListener HoldUpAfterReset(ManualResetEventSlim goOn)
    {
        // Other tests run in the same process
        var isThisTest = new AsyncLocal<bool> { Value = true };
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Darp.Ble.Hci",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                isThisTest.Value ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (isThisTest.Value && activity.GetTagItem("Name") is "HCI_RESET")
                    goOn.Wait(Watchdog, CancellationToken.None);
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    /// <summary> Lets a command time out although the controller reported room for another; it answers the ones after it </summary>
    private static async Task TimeOutWithRoomAsync(HciDevice device, FakeController controller, FakeTimeProvider time)
    {
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<TimeoutException>(first);
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Random_Address, "01052000");
    }

    private static Task<HciSetEventMaskResult> SetEventMaskAsync(HciDevice device) =>
        device.Host.QueryCommandCompletionAsync<SetEventMask, HciSetEventMaskResult>(default, timeout: null, Token);

    private static Task<HciLeSetEventMaskResult> SetLeEventMaskAsync(HciDevice device) =>
        device.Host.QueryCommandCompletionAsync<SetLeEventMask, HciLeSetEventMaskResult>(default, timeout: null, Token);

    private static Task<HciLeSetRandomAddressResult> SetRandomAddressAsync(
        HciDevice device,
        Hci.Payload.Command.UInt48 address
    ) =>
        device.Host.QueryCommandCompletionAsync<SetRandomAddress, HciLeSetRandomAddressResult>(
            new SetRandomAddress(address),
            timeout: null,
            Token
        );

    private sealed class BlockingSink(ManualResetEventSlim goOn) : IMessageSink<HciCommandCompleteEvent>
    {
        private readonly ManualResetEventSlim _goOn = goOn;

        public void Publish(in HciCommandCompleteEvent message) => _goOn.Wait(Watchdog, CancellationToken.None);
    }
}
