using Darp.Ble.Connections;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Commands the controller refuses, and the refusals that are fine </summary>
public sealed class RefusedCommandTests
{
    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The forms in which a controller refuses the command to read the number of advertising sets </summary>
    public static IEnumerable<ITheoryDataRow> Refusals =>
        new TheoryData<HciMessage>()
        {
            FakeController.CommandStatus(
                HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets,
                HciCommandStatus.CommandDisallowed
            ),
            HciMessage.CommandCompleteEventToHost("013B200C00"),
            // The status alone, without the number of sets
            HciMessage.CommandCompleteEventToHost("013B200C"),
        };

    [Theory]
    [MemberData(nameof(Refusals))]
    internal async Task ARefusedCommand_FailsWithItsStatus_WhicheverEventCarriesIt(HciMessage refusal)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, _ => [refusal]);
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);

        BleException exception = await Should.ThrowAsync<BleException>(() =>
            device.Host.RunAsync<
                HciLeReadNumberOfSupportedAdvertisingSetsCommand,
                HciLeReadNumberOfSupportedAdvertisingSetsResult
            >(default, "read the number of advertising sets", Token)
        );

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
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
        exception
            .InnerException.ShouldBeOfType<HciException>()
            .Message.ShouldContain(nameof(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters));
    }

    [Fact]
    public async Task StoppingAScanTheControllerAlreadyEnded_Succeeds()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        IAsyncEnumerator<IGapAdvertisement> scan = await StartScanAsync(adapter, controller);
        // Command Disallowed
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "0142200C");

        await scan.DisposeAsync();

        controller.Commands.Count(command => command == HciOpCode.HCI_LE_Set_Extended_Scan_Enable).ShouldBe(2);
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "ScanStopFailed");
    }

    [Fact]
    public async Task AScanTheControllerDoesNotStop_EndsForTheApp_AndClosingTheAdapterStopsItAgain()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: loggerFactory);
        IAsyncEnumerator<IGapAdvertisement> scan = await StartScanAsync(adapter, controller);
        // Hardware Failure
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422003");

        await scan.DisposeAsync();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422000");
        await adapter.DisposeAsync();

        controller.Commands.Count(command => command == HciOpCode.HCI_LE_Set_Extended_Scan_Enable).ShouldBe(3);
        loggerFactory
            .Entries.Single(entry => entry.EventId.Id == 1105)
            .Exception.ShouldBeOfType<BleException>()
            .NativeCode.ShouldBe(0x03);
    }

    /// <summary> The forms in which a controller refuses to disconnect, which it normally answers with Command Status </summary>
    public static IEnumerable<ITheoryDataRow> StatusRefusals =>
        new TheoryData<HciMessage>()
        {
            FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed),
            HciMessage.CommandCompleteEventToHost("0106040C"),
        };

    [Theory]
    [MemberData(nameof(StatusRefusals))]
    internal async Task ARefusedCommandAnsweredWithAStatus_FailsWithIt_WhicheverEventCarriesIt(HciMessage refusal)
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [refusal]);
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);

        CommandOutcome outcome = await device
            .Host.SendCommandAsync(
                new HciDisconnectCommand
                {
                    ConnectionHandle = 0x0001,
                    Reason = HciCommandStatus.RemoteUserTerminatedConnection,
                },
                link: null,
                read: null,
                onAnswered: null,
                Token
            )
            .WithWatchdog();

        outcome.IsRefusedWith(HciCommandStatus.CommandDisallowed).ShouldBeTrue();
    }

    [Theory]
    [InlineData("0143200C", BleConnectErrorKind.Busy, HciCommandStatus.CommandDisallowed)]
    [InlineData("01432001", BleConnectErrorKind.Rejected, HciCommandStatus.UnknownHciCommand)]
    internal async Task AnAttemptRefusedWithACommandComplete_FailsAtOnce(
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

    [Theory]
    [InlineData(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters, "01412001")]
    [InlineData(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, "01422001")]
    internal async Task AfterAScanTheControllerRefused_ConnectingAndClosingWork(HciOpCode opCode, string refusal)
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // Unknown HCI Command, e.g. a controller without the scanning role, which would refuse to stop too
        controller.AnswerCommandComplete(opCode, refusal);
        await Should.ThrowAsync<BleException>(async () =>
        {
            await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(Token)) { }
        });
        controller.StartRecording();

        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller).WaitAsync(Watchdog, Token);
        await adapter.DisposeAsync().AsTask().WaitAsync(Watchdog, Token);

        controller.Commands.ShouldNotContain(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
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
}
