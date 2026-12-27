using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A change of settings that is refused leaves what ran before as it was, and the app sees what the controller does </summary>
public sealed class RefusedSettingsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(41)] // Above the 40.96 s of the specification: refused before the controller learns of it
    [InlineData(20)] // Refused by the controller
    public async Task ScanSettingsTheControllerDoesNotTake_LeaveTheScansAsTheyWere(int intervalSeconds)
    {
        await using var controller = new FakeController();
        // The interval follows the opcode, the length, address type, filter policy, PHYs and scan type
        controller.Answer(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters, command =>
            [
                HciMessage.CommandCompleteEventToHost(
                    BitConverter.ToUInt16(command.PduBytes, 7) > 16000 ? "01412012" : "01412000"
                ),
            ]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        BleScanParameters parameters = adapter.Observer.Parameters;
        await using IAsyncEnumerator<IGapAdvertisement> running = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        await HearAsync(running, controller, 1);

        await Should.ThrowAsync<Exception>(() =>
            adapter.Observer.ConfigureAsync(
                new BleScanParameters { ScanInterval = TimeSpan.FromSeconds(intervalSeconds) },
                Token
            )
        );

        adapter.Observer.Parameters.ShouldBe(parameters);
        await HearAsync(running, controller, 2);
        await running.DisposeAsync();
        await using IAsyncEnumerator<IGapAdvertisement> later = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        await HearAsync(later, controller, 3);
    }

    /// <summary> Reports advertisements with this number until the scan delivers one; those of an earlier call do not count </summary>
    private static async Task HearAsync(
        IAsyncEnumerator<IGapAdvertisement> scan,
        FakeController controller,
        byte number
    )
    {
        Task hearing = ReadUntilAsync(scan, number);
        // Again and again, as a scan that is starting does not listen yet
        await Watchdog.UntilAsync(() => hearing.IsCompleted, step: () => _ = controller.PushAsync(Report(number)));
        await hearing;
    }

    private static async Task ReadUntilAsync(IAsyncEnumerator<IGapAdvertisement> scan, byte number)
    {
        do (await scan.MoveNextAsync()).ShouldBeTrue();
        while (scan.Current.Data.ToByteArray()[^1] != number);
    }

    /// <summary> One legacy report; the number is the last byte of its data </summary>
    private static HciMessage Report(byte number) =>
        HciMessage.LeEventToHost($"0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C00120200{number:X2}");
}
