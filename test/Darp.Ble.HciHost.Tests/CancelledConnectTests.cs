using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Cancelling a connection attempt is always a cancellation, whatever the controller does with the attempt </summary>
public sealed class CancelledConnectTests
{
    private const ushort Handle = 0x0001;

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly HciMessage Cancelled = HciMessage.CommandCompleteEventToHost("010E2000");

    // Hardware Failure
    private static readonly HciMessage NotCancelled = HciMessage.CommandCompleteEventToHost("010E2003");
    private static readonly HciMessage AttemptEnded = HciAdapter.ConnectionComplete(
        0,
        HciCommandStatus.UnknownConnectionIdentifier
    );
    private static readonly HciMessage LinkUp = HciAdapter.ConnectionComplete(Handle);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What the controller answers to the cancellation when nothing is left of the attempt afterwards </summary>
    public static TheoryData<HciMessage[]> Successes =>
        new(
            [Cancelled, AttemptEnded],
            // Command Disallowed: the attempt failed meanwhile, and its event follows
            [
                HciMessage.CommandCompleteEventToHost("010E200C"),
                HciAdapter.ConnectionComplete(0, HciCommandStatus.ConnectionTimeout),
            ],
            // The link came up meanwhile and is taken down
            [Cancelled, LinkUp],
            [NotCancelled, LinkUp]
        );

    [Theory]
    [MemberData(nameof(Successes))]
    public async Task AnAttemptThatIsGone_IsCancelledWithoutACause(HciMessage[] answers)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => answers);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        OperationCanceledException exception = await ConnectAndCancelAsync(adapter, controller, new FakeTimeProvider());

        exception.InnerException.ShouldBeNull();
        controller.Commands.Contains(HciOpCode.HCI_Disconnect).ShouldBe(answers.Contains(LinkUp));
    }

    /// <summary> What the controller answers to the cancellation when the attempt or its link may still be there </summary>
    public static TheoryData<HciMessage[], int?> Failures =>
        new()
        {
            { [NotCancelled], 0x03 },
            // No answer to the cancellation at all
            { [], null },
            // An answer without a status
            { [HciMessage.CommandCompleteEventToHost("010E20")], null },
            // The end of the attempt is never reported
            { [Cancelled], null },
            // The link came up meanwhile, and the controller does not take it down
            { [Cancelled, LinkUp], (int)HciCommandStatus.CommandDisallowed },
        };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AnAttemptThatMayGoOn_IsCancelledWithTheCause(HciMessage[] answers, int? status)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => answers);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);

        OperationCanceledException exception = await ConnectAndCancelAsync(adapter, controller, time);

        exception.InnerException.ShouldBeOfType<BleException>().NativeCode.ShouldBe(status);
    }

    [Fact]
    public async Task ClosingTheAdapterWhileItConnects_IsTheEndOfTheAdapter_AlsoWhenTheControllerDoesNotCancel()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => [NotCancelled, LinkUp]);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await adapter.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(connecting.WaitAsync(Watchdog, Token));
    }

    private static async Task<OperationCanceledException> ConnectAndCancelAsync(
        BleAdapter adapter,
        FakeController controller,
        FakeTimeProvider time
    )
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: cancel.Token
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await cancel.CancelAsync();
        await HciAdapter.TimeOutAsync(connecting, time);
        Exception? exception = await Record.ExceptionAsync(() => connecting.WaitAsync(Watchdog, Token));
        return exception.ShouldBeAssignableTo<OperationCanceledException>().ShouldNotBeNull();
    }
}
