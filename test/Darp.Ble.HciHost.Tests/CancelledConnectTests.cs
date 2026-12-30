using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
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

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What the controller answers to the cancellation when the attempt or its link may still be there </summary>
    public static IEnumerable<ITheoryDataRow> Failures =>
        new TheoryData<HciMessage[]>(
            [NotCancelled],
            // No answer to the cancellation at all
            [],
            // An answer without a status
            [HciMessage.CommandCompleteEventToHost("010E20")],
            // The end of the attempt is never reported
            [Cancelled]
        );

    [Theory]
    [MemberData(nameof(Failures))]
    internal async Task AnAttemptThatMayGoOn_IsCancelledWithTheCause(HciMessage[] answers)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => answers);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);

        OperationCanceledException exception = await ConnectAndCancelAsync(adapter, controller, time);

        exception.InnerException.ShouldBeAssignableTo<BleException>().ShouldNotBeNull();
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
