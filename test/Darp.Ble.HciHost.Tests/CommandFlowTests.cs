using System.Collections.Concurrent;
using System.Diagnostics;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Sending commands only while the controller has room for them (Core Vol 4 Part E 4.4) </summary>
public sealed class CommandFlowTests
{
    private static readonly TimeSpan Timeout = HciSettings.Default.CommandTimeout;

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
}
