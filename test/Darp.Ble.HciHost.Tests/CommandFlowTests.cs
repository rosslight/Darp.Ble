using System.Collections.Concurrent;
using System.Diagnostics;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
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

    private static readonly TimeSpan Timeout = HciSettings.Default.CommandTimeout;
    private static readonly TimeSpan Moment = TimeSpan.FromSeconds(0.1);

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

    /// <summary> The first caller goes on only after the second change is done, as may happen on a busy machine </summary>
    [Fact]
    public async Task OfTwoAddressChangesAtOnce_TheAdapterKeepsTheOneTheControllerTookLast()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var firstAddress = BleAddress.CreateRandomAddress((UInt48)0xC10000000001);
        var secondAddress = BleAddress.CreateRandomAddress((UInt48)0xC20000000002);
        using var secondIsDone = new ManualResetEventSlim();
        ActivityTraceId firstTrace = default;
        var wasFirstHeld = false;
        // The span of a command ends on the way back to its caller, once the next command has its turn
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Darp.Ble.Hci",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                if (span.TraceId == firstTrace)
                    wasFirstHeld = secondIsDone.Wait(Watchdog, CancellationToken.None);
            },
        };
        ActivitySource.AddActivityListener(listener);

        // Answered below, once both changes wait: an answer that is already there would let the first go on in this test's call
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        controller.StartRecording();
        Task first;
        using (Activity trace = new Activity("First").Start())
        {
            firstTrace = trace.TraceId;
            first = adapter.SetRandomAddressAsync(firstAddress, Token);
        }
        Task second = adapter.SetRandomAddressAsync(secondAddress, Token);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address, occurrence: 2).WithWatchdog();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await second.WithWatchdog();
        secondIsDone.Set();
        await first.WithWatchdog();

        wasFirstHeld.ShouldBeTrue();
        adapter.RandomAddress.ShouldBe(secondAddress);
    }

    /// <summary> An answer that a dongle still had for an earlier session says nothing about the room for the reset </summary>
    [Fact]
    public async Task NoRoomReportedBeforeTheReset_DoesNotHoldItBack()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, new FakeTimeProvider(), null);
        device.Host.Commands.OnAnswer(HciOpCode.HCI_LE_Set_Random_Address, 0, HciCommandStatus.Success, []);

        Task opening = device.InitializeAsync(Token);

        controller.Commands.FirstOrDefault().ShouldBe(HciOpCode.HCI_Reset);
        await opening.WithWatchdog();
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
        untilSent.ShouldBe(TimeSpan.Zero);
        time.Run(Timeout - Moment);

        // The command was sent a second after its turn came
        device.Host.Over.IsCompleted.ShouldBeFalse();
        time.Run(Moment);
        BleException exception = await Should.ThrowAsync<BleException>(first.WaitAsync(Watchdog, Token));
        exception.InnerException.ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task ACommandWaitingForRoom_TimesOutLikeAnyCommand()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));

        Task waiting = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        time.Run(Timeout);

        await Should.ThrowAsync<BleException>(waiting.WithWatchdog());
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
        using var pause = new AnswerPause();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, pause.Logger);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task<HciStatusResult> first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        pause.Arm();
        controller.StartRecording();

        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("00052000"));
        await first.WaitAsync(Watchdog, Token);
        await pause.Reached.WithWatchdog();
        Task second = SetEventMaskAsync(device);
        // The fake transport records commands as they are sent, so this needs no wait
        int sentBeforeRoom = controller.Commands.Count;
        answer.IsCompleted.ShouldBeFalse();
        pause.GoOn();
        await answer;
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await second.WaitAsync(Watchdog, Token);

        sentBeforeRoom.ShouldBe(0);
    }

    [Fact]
    public async Task ACommandWhoseTraceThrows_IsNotSent_AndLeavesTheRoomToTheNext()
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

    /// <summary> The controller reported room before the answer, and the sender goes on before the host is done with it </summary>
    public enum Answer
    {
        Accepted,
        Refused,
        Missing,
        NotSent,
    }

    [Theory]
    [InlineData(Answer.Accepted, HciCommandStatus.Success)]
    [InlineData(Answer.Refused, HciCommandStatus.CommandDisallowed)]
    [InlineData(Answer.Missing, null)]
    [InlineData(Answer.NotSent, null)]
    internal async Task TheTraceOfACommand_HasTheStatusTheControllerAnswered(Answer answer, HciCommandStatus? status)
    {
        const HciOpCode opCode = HciOpCode.HCI_LE_Set_Random_Address;
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Darp.Ble.Hci",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, time);
        if (answer is Answer.Refused)
            controller.AnswerCommandComplete(opCode, "0105200C");
        if (answer is Answer.Missing)
            controller.Hold(opCode);
        using var cancel = new CancellationTokenSource();
        if (answer is Answer.NotSent)
            await cancel.CancelAsync();
        // Tells the span of this test from those of others that run at the same time
        using Activity root = new Activity("Test").Start();

        Task sent = HciDevices.SetAddressAsync(device, cancellationToken: cancel.Token);
        if (answer is Answer.Missing)
            time.Run(Timeout);
        await sent.WithWatchdog();

        Activity span = spans.Where(span => span.TraceId == root.TraceId).ShouldHaveSingleItem();
        span.GetTagItem("Response.Status").ShouldBe(status);
        span.Status.ShouldBe(answer is Answer.Accepted ? ActivityStatusCode.Unset : ActivityStatusCode.Error);
        span.Events.Any(e => e.Name == "exception").ShouldBe(answer is not Answer.Accepted);
    }

    [Fact]
    public async Task TheRoomOfAnAnswer_IsForOneCommandOnly()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        using var pause = new AnswerPause();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, pause.Logger);
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        controller.Hold(HciOpCode.HCI_Set_Event_Mask);
        Task<HciStatusResult> first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        pause.Arm();
        // The setup sent this command too
        controller.StartRecording();

        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await first.WaitAsync(Watchdog, Token);
        await pause.Reached.WithWatchdog();
        Task second = SetEventMaskAsync(device);
        answer.IsCompleted.ShouldBeFalse();
        pause.GoOn();
        await answer;
        await controller.WaitForCommandAsync(HciOpCode.HCI_Set_Event_Mask);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("00010C00"));
        await second.WaitAsync(Watchdog, Token);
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
        Task<HciStatusResult> first = SetRandomAddressAsync(device, 1);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);

        isThrowing = true;
        Task answer = controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        // The transport learns about it, as about anything that fails while a packet is handled
        (await Should.ThrowAsync<InvalidOperationException>(answer)).ShouldBe(failure);
        isThrowing = false;

        (await first.WaitAsync(Watchdog, Token)).Status.ShouldBe(HciCommandStatus.Success);
        await SetEventMaskAsync(device).WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task AnAnswer_IsHandledBeforeTheNextEvent_HoweverLateTheCallerGoesOn()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, new FakeTimeProvider());
        var order = new List<string>();
        using IDisposable subscription = device.Host.Subscribe(new UpListener(_ => order.Add("event")));
        controller.Answer(HciOpCode.HCI_LE_Set_Random_Address, _ =>
            [HciMessage.CommandCompleteEventToHost("01052000"), HciAdapter.ConnectionComplete(1)]
        );

        CommandOutcome outcome = await device
            .Host.SendCommandAsync(
                new SetRandomAddress(1),
                link: null,
                static _ => true,
                _ => order.Add("answer"),
                Token
            )
            .WithWatchdog();
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));

        outcome.Result.ShouldBe(CommandResult.Accepted);
        order.ShouldBe(["answer", "event"]);
    }

    [Fact]
    public async Task ACancelledCommand_IsNotSent_AndASentOneTellsItsOutcome()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, new FakeTimeProvider());
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        using var cancelled = new CancellationTokenSource();
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device, cancellationToken: cancelled.Token);
        Task<CommandOutcome> waiting = HciDevices.SetAddressAsync(device, cancellationToken: cancelled.Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        await cancelled.CancelAsync();

        (await waiting.WithWatchdog()).Result.ShouldBe(CommandResult.Cancelled);
        sent.IsCompleted.ShouldBeFalse();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("0105200C"));

        CommandOutcome outcome = await sent.WithWatchdog();
        outcome.IsRefusedWith(HciCommandStatus.CommandDisallowed).ShouldBeTrue();
        controller.Commands.ShouldBe([HciOpCode.HCI_LE_Set_Random_Address]);
    }

    [Fact]
    public async Task ALinkReportedDuringTheSetup_IsIgnored()
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_LE_Set_Event_Mask);
        Task<HciDevice> opening = HciDevices.OpenAsync(controller, new FakeTimeProvider());
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Event_Mask);

        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01012000"));

        await using HciDevice device = await opening.WithWatchdog();
        device.TryGetConnection(1, out _).ShouldBeFalse();
    }

    /// <summary> Neither is an answer to a command that was sent: one only reports room </summary>
    [Fact]
    public async Task AnAnswerNoCommandWaitsFor_IsLogged()
    {
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using HciDevice device = await HciDevices.OpenAsync(controller, new FakeTimeProvider(), logger);

        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        logger.Entries.Count(entry => entry.EventId.Id is 2103).ShouldBe(1);
        (await HciDevices.SetAddressAsync(device).WithWatchdog()).IsAccepted.ShouldBeTrue();
    }

    /// <summary> What the controller did in the first setup is not known, so a second one needs a device of its own </summary>
    [Fact]
    public async Task ADeviceWhoseSetupFailed_IsNotSetUpAgain()
    {
        await using var controller = new FakeController();
        // Hardware Failure
        controller.AnswerCommandComplete(HciOpCode.HCI_Reset, "01030C03");
        await using var device = new HciDevice(controller, 0, HciSettings.Default, new FakeTimeProvider(), null);
        await Should.ThrowAsync<BleException>(() => device.InitializeAsync(Token).WithWatchdog());

        await Should.ThrowAsync<InvalidOperationException>(() => device.InitializeAsync(Token).WithWatchdog());

        controller.Commands.ShouldBe([HciOpCode.HCI_Reset]);
    }

    private static Task<HciStatusResult> SetEventMaskAsync(HciDevice device) =>
        device.Host.RunAsync<SetEventMask, HciStatusResult>(default, "set the event mask", Token);

    private static Task<HciStatusResult> SetLeEventMaskAsync(HciDevice device) =>
        device.Host.RunAsync<SetLeEventMask, HciStatusResult>(default, "set the LE event mask", Token);

    private static Task<HciStatusResult> SetRandomAddressAsync(HciDevice device, Hci.Payload.Command.UInt48 address) =>
        device.Host.RunAsync<SetRandomAddress, HciStatusResult>(
            new SetRandomAddress(address),
            "set the random address",
            Token
        );

    /// <summary> Holds the host back at the trace of an answer: its command ended, but the host is not done with it </summary>
    private sealed class AnswerPause : IDisposable
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _goOn = new();
        private volatile bool _isArmed;

        public AnswerPause() => Logger = new RecordingLoggerFactory(OnLog);

        public RecordingLoggerFactory Logger { get; }

        /// <summary> Completes once the host is held back </summary>
        public Task Reached => _reached.Task;

        /// <summary> The next answer is the one to hold the host at </summary>
        public void Arm() => _isArmed = true;

        public void GoOn() => _goOn.Set();

        public void Dispose()
        {
            Logger.Dispose();
            _goOn.Dispose();
        }

        private void OnLog(RecordingLoggerFactory.Entry entry)
        {
            if (!_isArmed || !entry.Message.Contains("COMMAND_COMPLETE", StringComparison.Ordinal))
                return;
            _isArmed = false;
            _reached.TrySetResult();
            _goOn.Wait(Watchdog, CancellationToken.None);
        }
    }
}
