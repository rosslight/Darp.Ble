using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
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

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What the controller answers to the attempt and to its cancellation in time, and what it sends once the attempt failed </summary>
    public static TheoryData<HciMessage[], HciMessage[], HciMessage[]> LateLinks =>
        new()
        {
            { [Accepted], [Cancelled], [LateLink] },
            { [Accepted], [], [Cancelled, LateLink] },
            { [], [], [Accepted, LateLink] },
        };

    [Theory]
    [MemberData(nameof(LateLinks))]
    public async Task ALinkThatComesUpLate_IsTakenDown(HciMessage[] connect, HciMessage[] cancel, HciMessage[] late)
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Before the attempt fails
    public async Task ALinkOfAnAttemptWhoseAnswerIsUnreadable_IsTakenDown(bool isEarly)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // Without even a status, so the controller may have started to connect
        HciMessage unreadable = HciMessage.CommandCompleteEventToHost("014320");
        controller.Answer(Connect, _ => isEarly ? [LateLink, unreadable] : [unreadable]);
        await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        if (!isEarly)
            await controller.PushAsync(LateLink);

        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
    }

    /// <summary> The end of the cancelled attempt that is still on its way when the next attempt starts </summary>
    public static TheoryData<HciMessage> LateEnds =>
        new(
            HciAdapter.ConnectionComplete(0, HciCommandStatus.UnknownConnectionIdentifier),
            HciAdapter.ConnectionComplete(0, HciCommandStatus.ConnectionTimeout)
        );

    /// <summary> The controller accepts an attempt only once the one before is over, so what it reports earlier is not the new one's </summary>
    [Theory]
    [MemberData(nameof(LateEnds))]
    public async Task TheLateEndOfACancelledAttempt_DoesNotEndTheNext(HciMessage lateEnd)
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

    [Fact]
    public async Task AnAttemptWhoseEndIsNeverReported_DoesNotHarmTheNext()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Answer(Cancel, _ => [Cancelled]);
        await CancelConnectAsync(adapter, controller, time);
        controller.StartRecording();

        await using ConnectedPeripheral connection = await HciAdapter
            .ConnectAsync(adapter, controller, new FakePeripheral(controller, Next))
            .WaitAsync(Watchdog, Token);

        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
    }

    [Fact]
    public async Task ALinkToAnotherPeer_IsTakenDown_AndTheAttemptGoesOn()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        BleAddress other = BleAddress.CreateRandomAddress((UInt48)0x223344556677);
        controller.Answer(Connect, _ => [Accepted, HciAdapter.ConnectionComplete(Late, peer: other)]);

        await using ConnectedPeripheral connection = await HciAdapter
            .ConnectAsync(adapter, controller, new FakePeripheral(controller, Next))
            .WaitAsync(Watchdog, Token);

        connection.Address.ShouldBe(HciAdapter.Peer);
        (await DisconnectedHandleAsync(controller)).ShouldBe(Late);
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
