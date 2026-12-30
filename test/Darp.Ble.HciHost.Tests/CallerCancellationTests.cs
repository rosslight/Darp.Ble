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
    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static readonly Dictionary<string, Func<Roles, CancellationToken, Task>> CallsByName = new(
        StringComparer.Ordinal
    )
    {
        ["Change the address"] = (roles, token) =>
            roles.Adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), token),
        ["Scan"] = (roles, token) => roles.Adapter.Observer.ScanAsync(token).FirstAsync(token).AsTask(),
        ["Create a set"] = (roles, token) =>
            roles.Adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), cancellationToken: token),
        ["Create and start a set"] = (roles, token) =>
            roles.Adapter.Broadcaster.StartAdvertisingAsync(
                AdvertisingData.Empty,
                TimeSpan.FromSeconds(1),
                cancellationToken: token
            ),
        ["Start a set"] = (roles, token) => roles.Stopped.StartAsync(token),
        ["Stop a set"] = (roles, token) => roles.Running.StopAsync(token),
    };

    private static readonly Dictionary<string, Func<Roles, CancellationToken, Task>> ChangesByName = new(
        StringComparer.Ordinal
    )
    {
        ["Parameters"] = (roles, token) =>
            roles.Stopped.SetAdvertisingParametersAsync(new AdvertisingParameters(), token),
        ["Parameters and restart"] = (roles, token) =>
            roles.Running.SetAdvertisingParametersAndRestartAsync(new AdvertisingParameters(), token),
        ["Data"] = (roles, token) => roles.Running.SetAdvertisingDataAsync(Data, token),
        ["Scan response"] = (roles, token) => roles.Running.SetScanResponseDataAsync(Data, token),
        ["Address"] = (roles, token) => roles.Stopped.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), token),
    };

    private readonly CancellationTokenSource _caller = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Calls => [.. CallsByName.Keys];

    public static TheoryData<string> Changes => [.. ChangesByName.Keys];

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
        await using AdvertisingSet stopped = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters(),
            cancellationToken: Token
        );
        await using AdvertisingSet running = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        Task waiting = CallsByName[call](new Roles(adapter, stopped, running), _caller.Token);

        await _caller.CancelAsync();
        // Whatever the call cleans up can go now
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        await ShouldCarryTheCallersTokenAsync(waiting);
        await first.WithWatchdog();
    }

    /// <summary> Half a change would leave the set stopped, or with settings the app does not know of </summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AChangeOfASetThatBegan_RunsToItsEnd_AlthoughTheCallerGaveUp(string change)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet stopped = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters(),
            cancellationToken: Token
        );
        await using AdvertisingSet running = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        controller.Hold(HciOpCode.HCI_LE_Set_Random_Address);
        Task first = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Random_Address);
        Task changing = ChangesByName[change](new Roles(adapter, stopped, running), _caller.Token);

        await _caller.CancelAsync();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("01052000"));

        await changing.WithWatchdog();
        sets.OnAir.ShouldBe([1]);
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

    private static Task<HciStatusResult> SetRandomAddressAsync(HciDevice device, CancellationToken cancellationToken) =>
        device.Host.RunAsync<HciLeSetRandomAddressCommand, HciStatusResult>(
            new HciLeSetRandomAddressCommand(1),
            "set the random address",
            cancellationToken
        );

    private async Task ShouldCarryTheCallersTokenAsync(Task call)
    {
        OperationCanceledException exception = await Should.ThrowAsync<OperationCanceledException>(call.WithWatchdog());
        exception.CancellationToken.ShouldBe(_caller.Token);
    }

    /// <summary> What a call can use: the adapter, a set that does not advertise and one that does </summary>
    private sealed record Roles(BleAdapter Adapter, AdvertisingSet Stopped, AdvertisingSet Running);
}
