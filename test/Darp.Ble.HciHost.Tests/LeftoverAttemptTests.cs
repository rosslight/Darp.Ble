using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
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

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly HciMessage Accepted = FakeController.CommandStatus(Connect);
    private static readonly HciMessage Cancelled = HciMessage.CommandCompleteEventToHost("010E2000");
    private static readonly HciMessage LateLink = HciAdapter.ConnectionComplete(Late);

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
        HciMessage disconnect = await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        // Behind the opcode (2) and the length (1)
        return BitConverter.ToUInt16(disconnect.PduBytes, 3);
    }
}
