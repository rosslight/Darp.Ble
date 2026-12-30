using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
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
    public static IEnumerable<ITheoryDataRow> Successes =>
        new TheoryData<HciMessage[]>(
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
    internal async Task AnAttemptThatIsGone_IsCancelledWithoutACause(HciMessage[] answers)
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => answers);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);

        OperationCanceledException exception = await ConnectAndCancelAsync(adapter, controller, new FakeTimeProvider());

        exception.InnerException.ShouldBeNull();
        controller.Commands.Contains(HciOpCode.HCI_Disconnect).ShouldBe(answers.Contains(LinkUp));
        logs.Entries.Count(entry => entry.EventId.Name == "UnownedLink").ShouldBe(answers.Contains(LinkUp) ? 1 : 0);
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "UnownedLinkStaysUp");
    }

    /// <summary> What the controller answers to the cancellation when the attempt or its link may still be there </summary>
    public static IEnumerable<ITheoryDataRow> Failures =>
        new TheoryData<HciMessage[], int?>()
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
    internal async Task AnAttemptThatMayGoOn_IsCancelledWithTheCause(HciMessage[] answers, int? status)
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

    /// <summary> How the controller answers the command to connect after the app cancelled </summary>
    public enum LateAnswer
    {
        None,
        Malformed,
        Refused,
        TransportLost,
    }

    [Theory]
    // Without an answer the adapter is lost, so nothing can be cancelled and nobody knows what became of the attempt
    [InlineData(LateAnswer.None, false, true)]
    [InlineData(LateAnswer.Malformed, false, true)]
    [InlineData(LateAnswer.Refused, false, false)]
    [InlineData(LateAnswer.TransportLost, false, true)]
    public async Task CancellingBeforeTheControllerAnswered_IsACancellation(
        LateAnswer answer,
        bool isTakenBack,
        bool mayGoOn
    )
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => [Cancelled, AttemptEnded]);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: cancel.Token
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await cancel.CancelAsync();

        if (answer is LateAnswer.Malformed)
            await controller.PushAsync(HciMessage.CommandCompleteEventToHost("014320"));
        if (answer is LateAnswer.Refused)
        {
            await controller.PushAsync(
                FakeController.CommandStatus(
                    HciOpCode.HCI_LE_Extended_Create_Connection_V1,
                    HciCommandStatus.CommandDisallowed
                )
            );
        }
        if (answer is LateAnswer.TransportLost)
            controller.Fail(new IOException("The port is gone"));
        if (answer is LateAnswer.None)
            await HciAdapter.TimeOutAsync(connecting, time);

        Exception? exception = await Record.ExceptionAsync(() => connecting.WaitAsync(Watchdog, Token));
        exception.ShouldBeAssignableTo<OperationCanceledException>();
        (exception?.InnerException is BleException).ShouldBe(mayGoOn);
        controller.Commands.Contains(HciOpCode.HCI_LE_Create_Connection_Cancel).ShouldBe(isTakenBack);
    }

    /// <summary> Nobody knows then whether the attempt ended at the controller </summary>
    [Theory]
    [InlineData("010E2000", false)]
    [InlineData("010E2003", false)]
    [InlineData("010E200C", false)]
    [InlineData("010E2000", true)] // Disposing the lost adapter does not make it another failure
    public async Task LosingTheAdapterBeforeTheAttemptEnded_IsTheCauseOfTheCancellation(string answer, bool isDisposed)
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_LE_Create_Connection_Cancel);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: cancel.Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await cancel.CancelAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Create_Connection_Cancel);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(answer));

        controller.Fail(new IOException("The port is gone"));
        if (isDisposed)
            await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);

        Exception? exception = await Record.ExceptionAsync(() => connecting.WaitAsync(Watchdog, Token));
        OperationCanceledException cancelled = exception
            .ShouldBeAssignableTo<OperationCanceledException>()
            .ShouldNotBeNull();
        cancelled.CancellationToken.ShouldBe(cancel.Token);
        cancelled.InnerException.ShouldNotBeNull().ShouldBeAssignableTo<BleException>();
    }

    [Fact]
    public async Task CancellingDuringTheMtuExchange_HasTheCauseWhenTheLinkStaysUp()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: cancel.Token
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await controller.PushAsync(LinkUp);
        await controller.ReadAclAsync(Token);

        await cancel.CancelAsync();

        Exception? exception = await Record.ExceptionAsync(() => connecting.WaitAsync(Watchdog, Token));
        OperationCanceledException cancelled = exception
            .ShouldBeAssignableTo<OperationCanceledException>()
            .ShouldNotBeNull();
        cancelled
            .InnerException.ShouldBeOfType<BleException>()
            .NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        // Not when the test fails: closing would wait for a timeout of the fake clock then
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);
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

    /// <summary> The app never got the connection, so only closing the adapter can end its link </summary>
    [Fact]
    public async Task ClosingTheAdapter_TriesOnceMoreToEndALinkThatCameUpWhileCancelling()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ => [Cancelled, LinkUp]);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await ConnectAndCancelAsync(adapter, controller, new FakeTimeProvider());
        controller.StartRecording();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);

        controller.IsClosed.ShouldBeFalse();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(Handle, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        await closing.WaitAsync(Watchdog, Token);
        controller.Commands.ShouldBe([HciOpCode.HCI_Disconnect]);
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
