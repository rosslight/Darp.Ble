using Darp.Ble.Connections;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Commands the controller refuses, and the refusals that are fine </summary>
public sealed class RefusedCommandTests
{
    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The forms in which a controller refuses the command to read the number of advertising sets </summary>
    public static TheoryData<HciMessage> Refusals =>
        [
            FakeController.CommandStatus(
                HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets,
                HciCommandStatus.CommandDisallowed
            ),
            HciMessage.CommandCompleteEventToHost("013B200C00"),
            // The status alone, without the number of sets
            HciMessage.CommandCompleteEventToHost("013B200C"),
        ];

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedCommand_FailsWithItsStatus_WhicheverEventCarriesIt(HciMessage refusal)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, _ => [refusal]);
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);

        HciCommandFailedException exception = await Should.ThrowAsync<HciCommandFailedException>(() =>
            device.Host.QueryCommandCompletionAsync<
                HciLeReadNumberOfSupportedAdvertisingSetsCommand,
                HciLeReadNumberOfSupportedAdvertisingSetsResult
            >(Token)
        );

        exception.Status.ShouldBe(HciCommandStatus.CommandDisallowed);
    }

    [Fact]
    public async Task AScanRefusedWithACommandStatus_ReachesTheAppAsABleException()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters, _ =>
            [
                FakeController.CommandStatus(
                    HciOpCode.HCI_LE_Set_Extended_Scan_Parameters,
                    HciCommandStatus.CommandDisallowed
                ),
            ]
        );

        BleException exception = await Should.ThrowAsync<BleException>(async () =>
        {
            await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(Token)) { }
        });

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        exception.InnerException.ShouldBeOfType<HciCommandFailedException>();
    }

    [Fact]
    public async Task StoppingAScanTheControllerAlreadyEnded_Succeeds()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        IAsyncEnumerator<IGapAdvertisement> scan = await StartScanAsync(adapter, controller);
        // Command Disallowed
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "0142200C");

        await scan.DisposeAsync();

        controller.Commands.Count(command => command == HciOpCode.HCI_LE_Set_Extended_Scan_Enable).ShouldBe(2);
    }

    [Fact]
    public async Task AScanTheControllerDoesNotStop_FailsTheEndOfTheScan_AndClosingTheAdapterStopsItAgain()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        IAsyncEnumerator<IGapAdvertisement> scan = await StartScanAsync(adapter, controller);
        // Hardware Failure
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422003");

        BleException exception = await Should.ThrowAsync<BleException>(() => scan.DisposeAsync().AsTask());
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422000");
        await adapter.DisposeAsync();

        exception.NativeCode.ShouldBe(0x03);
        controller.Commands.Count(command => command == HciOpCode.HCI_LE_Set_Extended_Scan_Enable).ShouldBe(3);
    }

    /// <summary> The forms in which a controller refuses to disconnect, which it normally answers with Command Status </summary>
    public static TheoryData<HciMessage> StatusRefusals =>
        [
            FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed),
            HciMessage.CommandCompleteEventToHost("0106040C"),
        ];

    [Theory]
    [MemberData(nameof(StatusRefusals))]
    public async Task ARefusedCommandAnsweredWithAStatus_FailsWithIt_WhicheverEventCarriesIt(HciMessage refusal)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [refusal]);
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);

        HciCommandFailedException exception = await Should.ThrowAsync<HciCommandFailedException>(() =>
            device.Host.QueryCommandStatusAsync(
                new HciDisconnectCommand
                {
                    ConnectionHandle = 0x0001,
                    Reason = HciCommandStatus.RemoteUserTerminatedConnection,
                },
                Token
            )
        );

        exception.Status.ShouldBe(HciCommandStatus.CommandDisallowed);
    }

    [Theory]
    [InlineData("0143200C", BleConnectErrorKind.Busy, HciCommandStatus.CommandDisallowed)]
    [InlineData("01432001", BleConnectErrorKind.Rejected, HciCommandStatus.UnknownHciCommand)]
    public async Task AnAttemptRefusedWithACommandComplete_FailsAtOnce(
        string refusal,
        BleConnectErrorKind kind,
        HciCommandStatus status
    )
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Extended_Create_Connection_V1, refusal);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(() =>
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WaitAsync(Watchdog, Token)
        );

        exception.Kind.ShouldBe(kind);
        exception.NativeCode.ShouldBe((int)status);
    }

    [Fact]
    public async Task CancellingAnAttemptThatJustEnded_IsACancellation()
    {
        await using var controller = new FakeController();
        // Command Disallowed: the attempt failed meanwhile, and its event follows
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ =>
            [
                HciMessage.CommandCompleteEventToHost("010E200C"),
                HciAdapter.ConnectionComplete(0, HciCommandStatus.ConnectionTimeout),
            ]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        await Should.ThrowAsync<OperationCanceledException>(() => ConnectAndCancelAsync(adapter, controller));
    }

    [Fact]
    public async Task AnAttemptTheControllerDoesNotCancel_FailsWithTheStatus_AndItsLinkIsTakenDown()
    {
        await using var controller = new FakeController();
        // Hardware Failure, and the controller goes on connecting
        controller.Answer(HciOpCode.HCI_LE_Create_Connection_Cancel, _ =>
            [HciMessage.CommandCompleteEventToHost("010E2003"), HciAdapter.ConnectionComplete(0x0001)]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(() =>
            ConnectAndCancelAsync(adapter, controller)
        );

        exception.NativeCode.ShouldBe(0x03);
        controller.Commands.ShouldContain(HciOpCode.HCI_Disconnect);
    }

    [Theory]
    [InlineData(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters, "01412001")]
    [InlineData(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422001")]
    public async Task AScanTheControllerRefused_NeedsNoStop_SoConnectingAndClosingStillWork(
        HciOpCode opCode,
        string refusal
    )
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // Unknown HCI Command, e.g. a controller without the scanning role
        controller.AnswerCommandComplete(opCode, refusal);
        await Should.ThrowAsync<BleException>(async () =>
        {
            await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(Token)) { }
        });

        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);
        await adapter.DisposeAsync();

        (await connection.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    private static async Task<IAsyncEnumerator<IGapAdvertisement>> StartScanAsync(
        BleAdapter adapter,
        FakeController controller
    )
    {
        IAsyncEnumerator<IGapAdvertisement> scan = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token);
        ValueTask<bool> next = scan.MoveNextAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        await controller.PushAsync(
            HciMessage.LeEventToHost("0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000")
        );
        (await next).ShouldBeTrue();
        return scan;
    }

    private static async Task ConnectAndCancelAsync(BleAdapter adapter, FakeController controller)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: cancel.Token
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await cancel.CancelAsync();
        await connecting;
    }
}
