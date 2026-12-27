using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> When a caller learns that the controller accepted its command </summary>
public sealed class AcceptedCommandTests
{
    private static readonly HciMessage Accepted = HciMessage.CommandCompleteEventToHost("013C2000");
    private static readonly HciMessage Refused = HciMessage.CommandCompleteEventToHost("013C200C");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The next command with the same opcode may be answered before the caller of this one goes on </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task AnAnswerToTheNextCommand_DoesNotCountForThisOne(bool isAccepted, int expected)
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        controller.Answer(FakeAdvertisingSets.Remove, _ => [isAccepted ? Accepted : Refused, Accepted, Accepted]);
        var calls = 0;

        Task<HciLeRemoveAdvertisingSetResult> removing = device.Host.QueryCommandCompletionAsync<
            HciLeRemoveAdvertisingSetCommand,
            HciLeRemoveAdvertisingSetResult
        >(new HciLeRemoveAdvertisingSetCommand { AdvertisingHandle = 0 }, timeout: null, () => calls++, Token);

        if (isAccepted)
            await removing;
        else
            await Should.ThrowAsync<HciCommandFailedException>(removing);
        // Handled after the answers
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));
        calls.ShouldBe(expected);
    }
}
