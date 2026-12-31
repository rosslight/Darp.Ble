using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Commands the controller refuses, and the refusals that are fine </summary>
public sealed class RefusalTests
{
    private const HciOpCode SetAddress = HciOpCode.HCI_LE_Set_Random_Address;
    private const HciOpCode SetScanParameters = HciOpCode.HCI_LE_Set_Extended_Scan_Parameters;
    private const HciOpCode EnableScan = HciOpCode.HCI_LE_Set_Extended_Scan_Enable;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARandomAddress_IsInUse_OnlyIfTheControllerAcceptsIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var address = BleAddress.CreateRandomAddress((UInt48)0xC1C2C3C4C5C6);

        await adapter.SetRandomAddressAsync(address, Token);
        // Command Disallowed, e.g. while the controller scans
        controller.AnswerCommandComplete(SetAddress, "0105200C");
        BleException exception = await Should.ThrowAsync<BleException>(() =>
            adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token)
        );

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        adapter.RandomAddress.ShouldBe(address);
        controller.Messages[0].PduBytes.ShouldBe(Convert.FromHexString("052006C6C5C4C3C2C1"));
    }

    /// <summary> Controllers refuse a command with either event </summary>
    [Theory]
    [InlineData(HciEventCode.HCI_Command_Status, "0C014120")]
    [InlineData(HciEventCode.HCI_Command_Complete, "0141200C")]
    internal async Task ARefusedScan_FailsWithTheStatusAndTheCommand(HciEventCode answer, string refusal)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(SetScanParameters, _ => [HciMessage.EventToHost(answer, Convert.FromHexString(refusal))]);

        BleException exception = await Should.ThrowAsync<BleException>(BusyAdapter.ScanAsync(adapter).WithWatchdog());

        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        exception
            .InnerException.ShouldBeOfType<HciException>()
            .Message.ShouldContain(nameof(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters));
    }

    [Theory]
    [InlineData("0143200C", BleConnectErrorKind.Busy, HciCommandStatus.CommandDisallowed)]
    [InlineData("01432001", BleConnectErrorKind.Rejected, HciCommandStatus.UnknownHciCommand)]
    internal async Task ARefusedConnect_TellsWhetherTheControllerIsOnlyBusy(
        string refusal,
        BleConnectErrorKind kind,
        HciCommandStatus status
    )
    {
        await using var controller = new FakeController();
        // Instead of the Command Status it normally answers with
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Extended_Create_Connection_V1, refusal);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token).WithWatchdog()
        );

        exception.Kind.ShouldBe(kind);
        exception.NativeCode.ShouldBe((int)status);
    }

    [Fact]
    public async Task AfterARefusedScan_ConnectingAndClosingWork()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // Unknown HCI Command, e.g. a controller without the scanning role, which would refuse to stop too
        controller.AnswerCommandComplete(EnableScan, "01422001");
        await Should.ThrowAsync<BleException>(BusyAdapter.ScanAsync(adapter).WithWatchdog());
        controller.StartRecording();

        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller).WithWatchdog();
        await adapter.DisposeAsync().AsTask().WithWatchdog();

        controller.Commands.ShouldNotContain(EnableScan);
        (await connection.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    /// <summary> The scan ends for the app either way; only a controller that may still scan is worth a warning and another try </summary>
    [Theory]
    // Command Disallowed: the controller ended the scan already
    [InlineData("0142200C", false)]
    // Hardware Failure
    [InlineData("01422003", true)]
    public async Task AScanTheControllerRefusesToStop_EndsForTheApp(string refusal, bool mayStillScan)
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        IAsyncEnumerator<IGapAdvertisement> scan = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token);
        ValueTask<bool> next = scan.MoveNextAsync();
        await controller.WaitForCommandAsync(EnableScan);
        await controller.PushAsync(
            HciMessage.LeEventToHost("0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000")
        );
        (await next).ShouldBeTrue();
        controller.StartRecording();
        controller.AnswerCommandComplete(EnableScan, refusal);

        await scan.DisposeAsync().AsTask().WithWatchdog();
        controller.AnswerCommandComplete(EnableScan, "01422000");
        await adapter.DisposeAsync().AsTask().WithWatchdog();

        logs.Entries.Count(entry => entry.EventId.Name is "ScanStopFailed").ShouldBe(mayStillScan ? 1 : 0);
        controller.Commands.Count(command => command is EnableScan).ShouldBe(mayStillScan ? 2 : 1);
    }
}
