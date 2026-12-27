using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// What an app sees when the answer to a command is lost, the controller takes commands again, and the next one of the
/// same kind waits until that answer counts as lost
/// </summary>
public sealed class HeldBackCommandTests
{
    private const HciOpCode Enable = FakeAdvertisingSets.Enable;
    private const HciOpCode EnableScan = HciOpCode.HCI_LE_Set_Extended_Scan_Enable;
    private const HciOpCode Disconnect = HciOpCode.HCI_Disconnect;

    // Within the command timeout of five seconds, but longer than what is left of it once the lost answer was waited for
    private static readonly TimeSpan SlowAnswer = TimeSpan.FromSeconds(3.75);

    private static readonly AdvertisingData Earlier = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });
    private static readonly AdvertisingData Later = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x04 });
    private static readonly HciMessage Room = FakeController.CommandStatus(HciOpCode.None);
    private static readonly HciMessage NoRoom = HciMessage.CommandCompleteEventToHost("000000");
    private static readonly HciMessage Enabled = HciMessage.CommandCompleteEventToHost("01392000");
    private static readonly HciMessage ScanEnabled = HciMessage.CommandCompleteEventToHost("01422000");
    private static readonly HciMessage Report = HciMessage.LeEventToHost(
        "0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000"
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The start of the change gets no answer, and the stop that undoes the change a slow one </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // A central connects before the slow answer, so the set starts again only once it left
    public async Task AChangeOfAnAdvertisingSet_IsUndone_AlsoWhenTheControllerAnswersSlowly(bool isCentralConnecting)
    {
        var time = new LockingFakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            Earlier,
            TimeSpan.FromSeconds(1),
            BleEventType.AdvInd,
            autoRestart: isCentralConnecting,
            cancellationToken: Token
        );
        AdvertisingParameters parameters = set.Parameters;
        controller.StartRecording();
        AnswerInTurn(controller, Enable, [Enabled], [Room], [], [Enabled]);

        Task changing = set.SetAdvertisingParametersAndRestartAsync(
            parameters with
            {
                MinPrimaryAdvertisingInterval = TimeSpan.FromSeconds(2),
                MaxPrimaryAdvertisingInterval = TimeSpan.FromSeconds(3),
            },
            Token
        );
        await SentAsync(controller, time, Enable, occurrence: 3);
        if (isCentralConnecting)
        {
            await controller.PushAsync(HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral));
            await controller.PushAsync(HciAdapter.SetTerminated(0, 1));
        }
        await AnswerSlowlyAsync(controller, time, Enabled);
        await HciAdapter.TimeOutAsync(changing, time);
        await Should.ThrowAsync<BleException>(changing);
        if (isCentralConnecting)
        {
            await controller.PushAsync(
                HciMessages.HciDisconnectionCompleteEvent(1, HciCommandStatus.RemoteUserTerminatedConnection)
            );
        }

        HciMessage last = await controller.WaitForCommandAsync(Enable, occurrence: 4).WithWatchdog();
        last.PduBytes[3].ShouldBe((byte)0x01);
        set.Parameters.ShouldBe(parameters);
    }

    /// <summary> The start with the new settings gets no answer, and the stop that undoes the change a slow one </summary>
    [Fact]
    public async Task AScanWhoseSettingsWereChanged_GoesOn_AlsoWhenTheControllerAnswersSlowly()
    {
        var time = new LockingFakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        Task<bool> first = scan.MoveNextAsync().AsTask();
        await controller.WaitForCommandAsync(EnableScan);
        await controller.PushAsync(Report);
        await first.WithWatchdog();
        controller.StartRecording();
        AnswerInTurn(controller, EnableScan, [ScanEnabled], [Room], [], [ScanEnabled]);

        Task changing = adapter.Observer.ConfigureAsync(new BleScanParameters { ScanType = ScanType.Active }, Token);
        await SentAsync(controller, time, EnableScan, occurrence: 3);
        await AnswerSlowlyAsync(controller, time, ScanEnabled);
        await HciAdapter.TimeOutAsync(changing, time);
        await Should.ThrowAsync<BleException>(changing);

        await controller.PushAsync(Report);
        (await scan.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
    }

    /// <summary> The change waited for room, so its answer counts as lost only long after the change failed </summary>
    [Fact]
    public async Task AdvertisingDataWithoutAnAnswer_AreTakenBack_AlsoWhenTheyWereSentLate()
    {
        var time = new LockingFakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            Earlier,
            TimeSpan.FromSeconds(1),
            BleEventType.AdvNonConnInd,
            cancellationToken: Token
        );
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();
        controller.StartRecording();
        await controller.PushAsync(NoRoom);
        sets.LoseNextAnswer(FakeAdvertisingSets.SetData);

        Task changing = set.SetAdvertisingDataAsync(Later, Token);
        time.Advance(TimeSpan.FromSeconds(4));
        await controller.PushAsync(Room);
        await controller.WaitForCommandAsync(FakeAdvertisingSets.SetData).WithWatchdog();
        await HciAdapter.TimeOutAsync(changing, time);
        await Should.ThrowAsync<BleException>(changing);

        set.Data.ShouldBe(Earlier);
        sets.Sent(0).ShouldBe(sent);
    }

    [Fact]
    public async Task ADisconnect_IsSent_AlsoWhenItStartedSoonAfterOneWithoutAnAnswer()
    {
        var time = new LockingFakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        ConnectedPeripheral first = await HciAdapter.ConnectAsync(adapter, controller, handle: 1);
        controller.StartRecording();
        ConnectedPeripheral second = await HciAdapter.ConnectAsync(adapter, controller, handle: 2);
        controller.StartRecording();
        AnswerInTurn(controller, Disconnect, [Room, Down(1)], [FakeController.CommandStatus(Disconnect), Down(2)]);
        Task disconnectingFirst = first.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(Disconnect);
        time.Advance(TimeSpan.FromSeconds(1));

        Task disconnectingSecond = second.DisconnectAsync(Token);
        await HciAdapter.TimeOutAsync(disconnectingSecond, time);

        await disconnectingFirst.WithWatchdog();
        await disconnectingSecond.WithWatchdog();
        (await second.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    /// <summary> The missing answer comes early, so most of the time to wait for it is left when the command is sent </summary>
    [Fact]
    public async Task ACommandThatWasHeldBack_DoesNotKeepADisconnectFromBeingSent_WhenItGetsNoAnswerEither()
    {
        const HciOpCode setAddress = HciOpCode.HCI_LE_Set_Random_Address;
        var time = new LockingFakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);
        controller.StartRecording();
        controller.Answer(setAddress, _ => [Room]);
        Task first = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(setAddress);
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<BleException>(first.WithWatchdog());

        Task second = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await controller.WaitForCommandAsync(setAddress, occurrence: 2).WithWatchdog();
        time.Advance(TimeSpan.FromSeconds(1));
        Task disconnecting = connection.DisconnectAsync(Token);
        // Long enough for the disconnect to queue behind the command
        await Task.Delay(50, Token);
        // The adapter closes before the asserts, as it needs the clock when they fail
        await HciAdapter.TimeOutAsync(Task.WhenAll(disconnecting, second), time);
        await HciAdapter.TimeOutAsync(adapter.DisposeAsync().AsTask(), time);

        await disconnecting.WithWatchdog();
        await Should.ThrowAsync<BleException>(second.WithWatchdog());
    }

    /// <summary>
    /// A known limit, not a goal: the command that was held back uses most of its timeout, and its answer leaves no room, as
    /// after any slow command. The disconnect behind it is never sent
    /// </summary>
    [Fact]
    public async Task KnownLimit_ADisconnectBehindASlowHeldBackCommand_IsNotSent_WhenTheAnswerLeavesNoRoom()
    {
        const HciOpCode setAddress = HciOpCode.HCI_LE_Set_Random_Address;
        var time = new LockingFakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);
        controller.StartRecording();
        controller.Answer(setAddress, _ => [Room]);
        Task lost = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(setAddress).WithWatchdog();
        time.Advance(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<BleException>(lost.WithWatchdog());

        // At 5 s, and sent at 7.5 s
        Task heldBack = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await Task.Delay(50, Token);
        time.Advance(TimeSpan.FromSeconds(2.5));
        await controller.WaitForCommandAsync(setAddress, occurrence: 2).WithWatchdog();
        time.Advance(TimeSpan.FromSeconds(0.5));
        // At 8 s
        Task disconnecting = connection.DisconnectAsync(Token);
        await Task.Delay(50, Token);
        time.Advance(TimeSpan.FromSeconds(3.5));
        // At 11.5 s; without the time it was held back the command would have ended at 10 s
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("00052000"));
        Exception? heldBackFailure = await Record.ExceptionAsync(() => heldBack.WithWatchdog());
        // Its clock may have started a little later than at 8 s on a busy machine
        await HciAdapter.TimeOutAsync(disconnecting, time);
        Exception? disconnectFailure = await Record.ExceptionAsync(() => disconnecting.WithWatchdog());
        // The adapter closes before the asserts, as it needs the clock when they fail
        await HciAdapter.TimeOutAsync(adapter.DisposeAsync().AsTask(), time);

        heldBackFailure.ShouldBeNull();
        disconnectFailure.ShouldBeAssignableTo<BleException>();
        controller.Commands.ShouldNotContain(Disconnect);
    }

    private static HciMessage Down(ushort handle) =>
        HciMessages.HciDisconnectionCompleteEvent(handle, HciCommandStatus.ConnectionTerminatedByLocalHost);

    /// <summary> Lets the time pass until the host sent the command that often </summary>
    private static async Task SentAsync(
        FakeController controller,
        FakeTimeProvider time,
        HciOpCode opCode,
        int occurrence
    )
    {
        Task sent = controller.WaitForCommandAsync(opCode, occurrence);
        await HciAdapter.TimeOutAsync(sent, time);
        await sent.WithWatchdog();
    }

    private static async Task AnswerSlowlyAsync(FakeController controller, FakeTimeProvider time, HciMessage answer)
    {
        time.Advance(SlowAnswer);
        await controller.PushAsync(answer);
    }

    /// <summary> Answers each command with the next answer; the last one stays </summary>
    private static void AnswerInTurn(FakeController controller, HciOpCode opCode, params HciMessage[][] answers)
    {
        var number = 0;
        controller.Answer(opCode, _ => answers[Math.Min(number++, answers.Length - 1)]);
    }
}
