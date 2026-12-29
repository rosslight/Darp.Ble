using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the controller holds after it refused a command of an advertising set </summary>
public sealed class AdvertisingSetOutcomeTests
{
    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static readonly Dictionary<string, Func<AdvertisingSet, Task>> OperationsByName = new(
        StringComparer.Ordinal
    )
    {
        ["Stop"] = set => set.StopAsync(Token),
        ["Change the parameters"] = set => set.SetAdvertisingParametersAsync(new AdvertisingParameters(), Token),
        ["Change the address"] = set => set.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token),
        ["Dispose"] = set => set.DisposeAsync().AsTask(),
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> What an app may do with a set after its stop failed </summary>
    public static TheoryData<string> Operations => [.. OperationsByName.Keys];

    [Fact]
    public async Task ASetTheControllerDoesNotRemove_IsLogged_AndTheNextSetFailsWithTheControllersStatus()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: loggerFactory);
        AdvertisingSet refused = await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);

        await refused.DisposeAsync();

        sets.OnAir.ShouldBe([0]);
        loggerFactory.Entries.Count(entry => entry.EventId.Name is "AdvertisingCleanupFailed").ShouldBe(2);
        BleException exception = await Should.ThrowAsync<BleException>(() => CreateAsync(adapter));
        exception.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
    }

    [Fact]
    public async Task ASetTheControllerStoppedButDoesNotRemove_IsTakenOverByTheNextSet()
    {
        await using var controller = new FakeController();
        // The controller has this one set
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, "013B200001");
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet kept = await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Remove, HciCommandStatus.UnspecifiedError);

        await kept.DisposeAsync();

        sets.OnAir.ShouldBeEmpty();
        await using AdvertisingSet next = await StartAsync(adapter);
        sets.OnAir.ShouldBe([0]);
    }

    /// <summary> Also when the controller refused to create it: removing it is asked for then too </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASetTheControllerDoesNotKnow_CountsAsRemoved(bool isCreated)
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        // The controller has this one set
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, "013B200001");
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        sets.Refuse(FakeAdvertisingSets.Remove, HciCommandStatus.UnknownAdvertisingIdentifier);
        if (isCreated)
        {
            await (await CreateAsync(adapter)).DisposeAsync();
        }
        else
        {
            sets.Refuse(FakeAdvertisingSets.SetParameters, HciCommandStatus.UnsupportedFeatureOrParameterValue);
            await Should.ThrowAsync<BleException>(() => CreateAsync(adapter));
        }

        logs.Entries.Select(entry => entry.EventId.Name)
            .ShouldNotContain(name => name == "AdvertisingCleanupFailed" || name == "AdvertisingSetCleanupFailed");
        // Its handle is free again
        sets.Accept();
        await using AdvertisingSet next = await StartAsync(adapter);
        sets.OnAir.ShouldBe([0]);
    }

    [Fact]
    public async Task ClosingTheAdapter_ClosesTheTransport_WhenTheControllerDoesNotStopOrRemoveASet()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        controller.IsClosed.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task AfterAStopThatFailed_TheNextOperationTakesTheSetOffTheAir(string operation)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet set = await StartAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        BleException refusal = await Should.ThrowAsync<BleException>(() => set.StopAsync(Token));
        refusal.NativeCode.ShouldBe((int)HciCommandStatus.UnspecifiedError);
        sets.Accept();
        sets.OnAir.ShouldBe([0]);

        await OperationsByName[operation](set).WithWatchdog();

        sets.OnAir.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASetTheControllerNeitherStartsNorStops_IsRemoved()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet set = await CreateAsync(adapter);
        sets.Refuse(FakeAdvertisingSets.Enable, HciCommandStatus.UnspecifiedError);
        BleException refusal = await Should.ThrowAsync<BleException>(() => set.StartAsync(Token));
        refusal.NativeCode.ShouldBe((int)HciCommandStatus.UnspecifiedError);
        controller.StartRecording();

        await set.DisposeAsync();

        controller.Commands.ShouldBe([FakeAdvertisingSets.Enable, FakeAdvertisingSets.Remove]);
    }

    private static Task<AdvertisingSet> CreateAsync(BleAdapter adapter) =>
        adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), Data, cancellationToken: Token);

    private static async Task<AdvertisingSet> StartAsync(BleAdapter adapter)
    {
        AdvertisingSet set = await CreateAsync(adapter);
        await set.StartAsync(Token);
        return set;
    }
}
