using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the controller reports of an attempt to connect after <see cref="BleCentral.ConnectAsync"/> gave up on it </summary>
public sealed class LeftoverAttemptTests
{
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private const HciOpCode Cancel = HciOpCode.HCI_LE_Create_Connection_Cancel;
    private const ushort Late = 0x0001;
    private const ushort Next = 0x0002;

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly HciMessage Accepted = FakeController.CommandStatus(Connect);
    private static readonly HciMessage Cancelled = HciMessage.CommandCompleteEventToHost("010E2000");
    private static readonly HciMessage LateLink = HciAdapter.ConnectionComplete(Late);
    private static readonly BleAddress Other = BleAddress.CreateRandomAddress((UInt48)0x223344556677);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What the controller answers to the attempt and to its cancellation in time, and what it sends once the attempt failed </summary>
    public static IEnumerable<ITheoryDataRow> LateLinks =>
        new TheoryData<HciMessage[], HciMessage[], HciMessage[]>() { { [Accepted], [Cancelled], [LateLink] } };

    [Theory]
    [MemberData(nameof(LateLinks))]
    internal async Task ALinkThatComesUpLate_IsTakenDown(HciMessage[] connect, HciMessage[] cancel, HciMessage[] late)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Answer(Connect, _ => connect);
        controller.Answer(Cancel, _ => cancel);
        await CancelConnectAsync(adapter, controller, time);

        foreach (HciMessage message in late)
            await controller.PushAsync(message);

        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
    }

    /// <summary> The end of the cancelled attempt that is still on its way when the next attempt starts </summary>
    public static IEnumerable<ITheoryDataRow> LateEnds =>
        new TheoryData<HciMessage>(
            HciAdapter.ConnectionComplete(0, HciCommandStatus.UnknownConnectionIdentifier),
            HciAdapter.ConnectionComplete(0, HciCommandStatus.ConnectionTimeout)
        );

    /// <summary> The controller accepts an attempt only once the one before is over, so what it reports earlier is not the new one's </summary>
    [Theory]
    [MemberData(nameof(LateEnds))]
    internal async Task TheLateEndOfACancelledAttempt_DoesNotEndTheNext(HciMessage lateEnd)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Answer(Cancel, _ => [Cancelled]);
        await CancelConnectAsync(adapter, controller, time);
        controller.StartRecording();
        controller.Answer(Connect, _ => [lateEnd, Accepted]);

        var peripheral = new FakePeripheral(controller, Next) { Mtu = 100 };
        await using ConnectedPeripheral connection = await HciAdapter
            .ConnectAsync(adapter, controller, peripheral)
            .WaitAsync(Watchdog, Token);

        connection.MaxWritePayloadLength.ShouldBe(97);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
    }

    /// <summary> The controller refuses to connect a peer it has a link to; the next try succeeds once that link is down </summary>
    [Fact]
    public async Task TheLateLinkOfACancelledAttempt_IsNotTakenForTheNext()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Answer(Cancel, _ => [Cancelled]);
        await CancelConnectAsync(adapter, controller, time);
        controller.Answer(Connect, _ =>
            [LateLink, FakeController.CommandStatus(Connect, HciCommandStatus.ConnectionAlreadyExists)]
        );

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        exception.Kind.ShouldBe(BleConnectErrorKind.Busy);
        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
    }

    /// <summary> The attempt has taken the link when it fails, and its caller never gets it </summary>
    [Fact]
    public async Task ALinkThatComesUpRightBeforeItsAttemptFails_IsTakenDown()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        controller.Answer(Connect, _ =>
            [LateLink, FakeController.CommandStatus(Connect, HciCommandStatus.ConnectionAlreadyExists)]
        );

        await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
        logs.Entries.ShouldContain(entry => entry.EventId.Name == "UnownedLink");
    }

    [Fact]
    public async Task AnAttemptWhoseEndIsNeverReported_DoesNotHarmTheNext()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Answer(Cancel, _ => [Cancelled]);
        await CancelConnectAsync(adapter, controller, time);
        controller.StartRecording();

        await HciAdapter
            .ConnectAsync(adapter, controller, new FakePeripheral(controller, Next))
            .WaitAsync(Watchdog, Token);

        // The controller may still run the earlier attempt, and would refuse the next one then
        controller.Commands.Take(2).ShouldBe([Cancel, Connect]);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
        // Not when the test fails: closing would wait for a timeout of the fake clock then
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task AnAttemptThatWasNeverSent_FailsWithoutWaitingForItsEnd()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        // No room for commands
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);

        time.Run(HciSettings.Default.CommandTimeout);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            connecting.WaitAsync(Watchdog, Token)
        );
        // The controller was never asked, so it did not leave the request without an answer
        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
    }

    [Theory]
    [InlineData(true, BleConnectErrorKind.TimedOut)]
    [InlineData(false, BleConnectErrorKind.Unreachable)] // Behind another command without an answer
    public async Task AnAttemptWithoutAnAnswer_TimedOut_OnlyWhenItWasSent(bool isSent, BleConnectErrorKind kind)
    {
        const HciOpCode setAddress = HciOpCode.HCI_LE_Set_Random_Address;
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Hold(isSent ? Connect : setAddress);
        Task earlier = isSent
            ? Task.CompletedTask
            : adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);

        time.Run(HciSettings.Default.CommandTimeout);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            connecting.WaitAsync(Watchdog, Token)
        );
        exception.Kind.ShouldBe(kind);
        controller.Commands.Contains(Connect).ShouldBe(isSent);
        await Record.ExceptionAsync(() => earlier.WaitAsync(Watchdog, Token));
    }

    /// <summary> The controller runs one attempt at a time and is no longer connecting, so waiting on would never end </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // A public and a random address with the same value are different peers
    public async Task ALinkToAnotherPeer_IsTakenDown_AndEndsTheAttempt(bool hasSameValue)
    {
        BleAddress peer = hasSameValue ? HciAdapter.Peer with { Type = BleAddressType.Public } : Other;
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(Connect, _ => [Accepted, HciAdapter.ConnectionComplete(Late, peer: peer)]);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
    }

    /// <summary> The app learns that connecting failed before the controller was asked to take the link down </summary>
    [Fact]
    public async Task ClosingTheAdapterOnceConnectingFailed_WaitsUntilTheLinkToAnotherPeerIsDown()
    {
        await using var controller = new FakeController();
        using var isClosing = new ManualResetEventSlim();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            // Logged before the link is taken down
            if (entry.EventId.Name == "UnownedLink")
                isClosing.Wait(Watchdog, CancellationToken.None);
        });
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        controller.Answer(Connect, _ => [Accepted, HciAdapter.ConnectionComplete(Late, peer: Other)]);
        await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        Task closing = adapter.DisposeAsync().AsTask();
        bool isClosedTooEarly = controller.IsClosed;
        isClosing.Set();
        await closing.WaitAsync(Watchdog, Token);

        isClosedTooEarly.ShouldBeFalse();
        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
    }

    [Fact]
    public async Task ClosingTheAdapter_WaitsUntilALateLinkIsDown()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        await controller.PushAsync(LateLink);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);

        Task closing = adapter.DisposeAsync().AsTask();
        controller.IsClosed.ShouldBeFalse();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(Late, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        await closing.WaitAsync(Watchdog, Token);

        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task ClosingTheAdapter_TriesOnceMoreToEndALateLinkThatStayedUp()
    {
        await using var controller = new FakeController();
        using var staysUp = new ManualResetEventSlim();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "UnownedLinkStaysUp")
                staysUp.Set();
        });
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        await controller.PushAsync(LateLink);
        staysUp.Wait(Watchdog, Token).ShouldBeTrue();
        controller.StartRecording();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);

        controller.IsClosed.ShouldBeFalse();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(Late, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        await closing.WaitAsync(Watchdog, Token);
        controller.Commands.ShouldBe([HciOpCode.HCI_Disconnect]);
    }

    [Fact]
    public async Task ALinkThatComesUpWhileTheAdapterCloses_IsTakenDownToo()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);
        await controller.PushAsync(LateLink);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.PushAsync(HciAdapter.ConnectionComplete(Next)).WaitAsync(Watchdog, Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 2).WaitAsync(Watchdog, Token);

        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(Late, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        // Long enough for closing to go on without waiting for the other link
        await Task.Delay(50, Token);
        controller.IsClosed.ShouldBeFalse();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(Next, HciCommandStatus.ConnectionTerminatedByLocalHost)
        );
        await closing.WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task ClosingTheAdapter_GivesUpALateLinkItCannotEndAfterOneMoreTry()
    {
        await using var controller = new FakeController();
        using var staysUp = new ManualResetEventSlim();
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "UnownedLinkStaysUp")
                staysUp.Set();
        });
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed)]
        );
        await controller.PushAsync(LateLink);
        staysUp.Wait(Watchdog, Token).ShouldBeTrue();
        controller.StartRecording();

        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);

        controller.Commands.ShouldBe([HciOpCode.HCI_Disconnect]);
    }

    [Fact]
    public async Task ClosingTheAdapter_CompletesWhenTheControllerDoesNotTakeALateLinkDown()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Hold(HciOpCode.HCI_Disconnect);
        await controller.PushAsync(LateLink);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WaitAsync(Watchdog, Token);

        Task closing = adapter.DisposeAsync().AsTask();
        await HciAdapter.TimeOutAsync(closing, time);

        await closing.WaitAsync(Watchdog, Token);
        controller.IsClosed.ShouldBeTrue();
    }

    /// <summary> The caller learns of the loss, so the log does not tell of an attempt the controller may go on with </summary>
    [Fact]
    public async Task ATransportLostWhileConnecting_IsNoAttemptThatWasNotTakenBack()
    {
        await using var controller = new FakeController();
        using var logs = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(Connect);
        // Behind the answer to the attempt
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));

        controller.Fail(new IOException("The port is gone"));

        await Should.ThrowAsync<BleConnectException>(connecting.WaitAsync(Watchdog, Token));
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "AttemptNotTakenBack");
    }

    [Fact]
    public async Task ATransportLostWhileConnecting_LeavesNoUnobservedException()
    {
        const string marker = "The port is gone while connecting";
        List<string> unobserved = [];
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await LoseTransportWhileConnectingAsync(marker);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        lock (unobserved)
            unobserved.ShouldBeEmpty();

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            // Other tests run in the same process
            var text = args.Exception.ToString();
            if (!text.Contains(marker, StringComparison.Ordinal))
                return;
            lock (unobserved)
                unobserved.Add(text);
        }
    }

    [Fact]
    public async Task ARefusedConnect_IsBusy_AndTheNextOneWorks_WhenItOvertookTheEndOfTheLastLink()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, new FakeTimeProvider());
        ConnectedPeripheral first = await HciAdapter.ConnectAsync(adapter, controller);
        controller.Answer(Connect, _ =>
            [FakeController.CommandStatus(Connect, HciCommandStatus.ConnectionAlreadyExists)]
        );

        BleConnectException refused = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WithWatchdog()
        );
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(1));
        controller.Answer(Connect, _ => [FakeController.CommandStatus(Connect)]);
        controller.StartRecording();
        await HciAdapter.ConnectAsync(adapter, controller);

        refused.Kind.ShouldBe(BleConnectErrorKind.Busy);
        first.Disconnected.IsCompleted.ShouldBeTrue();
    }

    // On its own, so nothing on the test's stack keeps the attempt alive
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task LoseTransportWhileConnectingAsync(string marker)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(Connect);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(Connect);

        controller.Fail(new IOException(marker));

        await Should.ThrowAsync<BleConnectException>(connecting.WaitAsync(Watchdog, Token));
    }

    /// <summary> Cancels an attempt whose end the controller does not report in time </summary>
    private static async Task CancelConnectAsync(BleAdapter adapter, FakeController controller, FakeTimeProvider time)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: cancel.Token
        );
        await controller.WaitForCommandAsync(Connect);
        await cancel.CancelAsync();
        await HciAdapter.TimeOutAsync(connecting, time);
        Exception? exception = await Record.ExceptionAsync(() => connecting.WaitAsync(Watchdog, Token));
        exception.ShouldBeAssignableTo<OperationCanceledException>()?.InnerException.ShouldBeOfType<BleException>();
    }

    /// <summary> The connection handle of the first link the host took down </summary>
    private static async Task<ushort> DisconnectedHandleAsync(FakeController controller)
    {
        HciMessage disconnect = await controller
            .WaitForCommandAsync(HciOpCode.HCI_Disconnect)
            .WaitAsync(Watchdog, Token);
        // Behind the opcode (2) and the length (1)
        return BitConverter.ToUInt16(disconnect.PduBytes, 3);
    }
}
