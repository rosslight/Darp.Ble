using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A command cancelled while it waits for its turn throws with the token it was given, up to the app </summary>
public sealed class CallerCancellationTests : IDisposable
{
    private static readonly Dictionary<string, Func<BleAdapter, AdvertisingSet, CancellationToken, Task>> CallsByName =
        new(StringComparer.Ordinal)
        {
            ["Change the address"] = (adapter, _, token) =>
                adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), token),
            ["Scan"] = (adapter, _, token) => adapter.Observer.ScanAsync(token).FirstAsync(token).AsTask(),
            ["Create a set"] = (adapter, _, token) =>
                adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), cancellationToken: token),
            ["Create and start a set"] = (adapter, _, token) =>
                adapter.Broadcaster.StartAdvertisingAsync(
                    AdvertisingData.Empty,
                    TimeSpan.FromSeconds(1),
                    cancellationToken: token
                ),
            ["Start a set"] = (_, set, token) => set.StartAsync(token),
        };

    private readonly CancellationTokenSource _caller = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Calls => [.. CallsByName.Keys];

    public void Dispose() => _caller.Dispose();

    [Fact]
    public async Task ACommandThatWaitsForItsTurn_ThrowsWithTheTokenItWasGiven()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(
            controller,
            0,
            HciSettings.Default,
            new FakeTimeProvider(),
            loggerFactory: null
        );
        await device.Host.ResetAsync(Token);
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = SetRandomAddressAsync(device, Token);
        Task waiting = SetRandomAddressAsync(device, _caller.Token);

        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(waiting);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));
        await first.WithWatchdog();
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task ACallWhoseCommandWaitsForItsTurn_ThrowsWithTheCallersToken(string call)
    {
        await using var controller = new FakeController();
        _ = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters(),
            cancellationToken: Token
        );
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        Task waiting = CallsByName[call](adapter, set, _caller.Token);

        await _caller.CancelAsync();
        // Whatever the call cleans up can go now
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        await ShouldCarryTheCallersTokenAsync(waiting);
        await first.WithWatchdog();
    }

    [Fact]
    public async Task OpeningAnAdapter_ThrowsWithTheCallersToken()
    {
        await using var controller = new FakeController();
        // The reset succeeds but leaves no room, so the next command of the setup waits
        controller.AnswerCommandComplete(HciOpCode.HCI_Reset, "00030C00");
        IReadOnlyList<BleAdapterInfo> adapters = await HciAdapter.Manager(controller).EnumerateAdaptersAsync(Token);
        Task<BleAdapter> opening = adapters[0].OpenAsync(_caller.Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Reset);

        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(opening);
    }

    private static Task SetRandomAddressAsync(HciDevice device, CancellationToken cancellationToken) =>
        device.Host.QueryCommandCompletionAsync<HciLeSetRandomAddressCommand, HciLeSetRandomAddressResult>(
            new HciLeSetRandomAddressCommand(1),
            timeout: null,
            cancellationToken
        );

    private async Task ShouldCarryTheCallersTokenAsync(Task call)
    {
        OperationCanceledException exception = await Should.ThrowAsync<OperationCanceledException>(call.WithWatchdog());
        exception.CancellationToken.ShouldBe(_caller.Token);
    }
}
