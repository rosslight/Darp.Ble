using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Advertising on an HCI adapter </summary>
public sealed class BroadcasterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly AdvertisingData Data = AdvertisingData.From(Convert.FromHexString("07FF4C0012020000"));

    [Fact]
    public async Task Advertising_ConfiguresAndStartsASet_AndDisposingRemovesIt()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            Data,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvNonConnInd,
            cancellationToken: Token
        );
        await set.DisposeAsync();

        set.RandomAddress.ShouldBe(HciAdapter.Address);
        await Verifier.Verify(controller.Messages);
    }

    [Fact]
    public async Task EachSet_GetsAFreeHandle()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        AdvertisingSet first = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            Parameters(),
            Data,
            cancellationToken: Token
        );
        await using AdvertisingSet second = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            Parameters(),
            Data,
            cancellationToken: Token
        );
        await first.DisposeAsync();
        await using AdvertisingSet third = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            Parameters(),
            Data,
            cancellationToken: Token
        );

        // The handle is the first parameter of Set Extended Advertising Parameters
        controller
            .Messages.Where(message =>
                message.Direction is HciDirection.HostToController && message.PduBytes[0] == 0x36
            )
            .Select(message => message.PduBytes[3])
            .ShouldBe([0, 1, 0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASetTheControllerNeitherConfiguresNorRemoves_FailsWithWhyItCouldNotBeCreated(
        bool includeAddresses
    )
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(
            controller,
            loggerFactory: loggerFactory,
            includeAddresses: includeAddresses
        );
        // Memory Capacity Exceeded for the data, Command Disallowed for the removal
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA, "01372007");
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Remove_Advertising_Set, "013C200C");

        BleException exception = await Should.ThrowAsync<BleException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(Parameters(), Data, cancellationToken: Token)
        );

        exception.NativeCode.ShouldBe(0x07);
        Exception? logged = loggerFactory.Entries.Single(entry => entry.EventId.Id == 2110).Exception;
        (logged as BleException)?.NativeCode.ShouldBe((int)HciCommandStatus.CommandDisallowed);
        (logged is BleException).ShouldBe(includeAddresses);
    }

    [Fact]
    public async Task MoreSetsThanTheControllerHas_FailCreating()
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Number_Of_Supported_Advertising_Sets, "013B200001");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet first = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            Parameters(),
            Data,
            cancellationToken: Token
        );

        await Should.ThrowAsync<BleException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(Parameters(), Data, cancellationToken: Token)
        );
    }

    [Fact]
    public async Task AdvertisingDataLongerThanTheControllerTakes_IsRejected()
    {
        await using var controller = new FakeController();
        // The controller takes 31 bytes
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_READ_MAXIMUM_ADVERTISING_DATA_LENGTH, "013A20001F00");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        byte[] bytes = new byte[33];
        bytes[0] = 32;
        bytes[1] = 0xFF;
        AdvertisingData data = AdvertisingData.From(bytes);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(Parameters(), data, cancellationToken: Token)
        );
    }

    [Fact]
    public async Task ChangingTheDataToMoreThanTheControllerTakes_IsRejected()
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_READ_MAXIMUM_ADVERTISING_DATA_LENGTH, "013A20001F00");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(
            Parameters(),
            Data,
            cancellationToken: Token
        );
        byte[] bytes = new byte[33];
        bytes[0] = 32;
        bytes[1] = 0xFF;
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            set.SetAdvertisingDataAsync(AdvertisingData.From(bytes), Token)
        );
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            set.SetScanResponseDataAsync(AdvertisingData.From(bytes), Token)
        );

        controller.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACentralConnectingThroughASet_StopsIt_AndAnAutoRestartingSetStartsAgainOnceItLeft()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            Data,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: true,
            cancellationToken: Token
        );
        var central = new FakeCentral(controller, 0x0001);
        controller.StartRecording();

        await central.ConnectAsync(advertisingHandle: 0);
        await central.DisconnectAsync();

        await WaitUntilAsync(() => EnabledSets(controller).Contains(true));
        EnabledSets(controller).ShouldBe([false, true]);
    }

    [Fact]
    public async Task ASetACentralConnectedThrough_IsStoppedAllTheSame_BeforeItIsRemoved()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            Data,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            cancellationToken: Token
        );
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync(advertisingHandle: 0);
        await WaitUntilAsync(() => adapter.Peripheral.ConnectedCentrals.Count == 1);
        controller.StartRecording();

        await set.DisposeAsync();

        controller.Commands.ShouldBe([
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE,
            HciOpCode.HCI_LE_Remove_Advertising_Set,
        ]);
    }

    /// <summary> The controller reports the link and the end of its set in any order, also after the link is down again </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASetThatAConnectionStopped_CanStartAgain_InAnyOrderOfTheEvents(bool setEndsBeforeTheLink)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter);
        var central = new FakeCentral(controller, 0x0001);
        if (setEndsBeforeTheLink)
            await central.EndSetAsync(advertisingHandle: 0);
        await central.ConnectAsync();
        await central.DisconnectAsync();
        if (!setEndsBeforeTheLink)
            await central.EndSetAsync(advertisingHandle: 0);
        controller.StartRecording();

        await set.StartAsync(Token);

        EnabledSets(controller).ShouldBe([false, true]);
    }

    [Fact]
    public async Task AnAutoRestartingSetThatEndsBeforeItsLinkIsReported_WaitsUntilTheCentralLeft()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter, autoRestart: true);
        var central = new FakeCentral(controller, 0x0001);
        controller.StartRecording();

        await central.EndSetAsync(advertisingHandle: 0);
        await central.ConnectAsync();
        // Long enough for a restart that does not wait
        await Task.Delay(50, Token);
        controller.Commands.ShouldBeEmpty();
        await central.DisconnectAsync();

        // The restart stops the set first
        await controller
            .WaitForCommandAsync(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE, occurrence: 2)
            .WaitAsync(Watchdog, Token);
    }

    [Fact]
    public async Task ALinkReportedAfterTheAppStartedTheSetAgain_DoesNotStopTheNewRun()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter);
        var central = new FakeCentral(controller, 0x0001);
        await central.EndSetAsync(advertisingHandle: 0);
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        await central.ConnectAsync();
        controller.StartRecording();

        await set.StopAsync(Token);

        EnabledSets(controller).ShouldBe([false]);
    }

    [Fact]
    public async Task AnEndReportedAfterTheAppStartedTheSetAgain_DoesNotStopTheNewRun()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        await central.DisconnectAsync();
        await set.StopAsync(Token);
        await set.StartAsync(Token);
        await central.EndSetAsync(advertisingHandle: 0);
        controller.StartRecording();

        await set.StopAsync(Token);

        EnabledSets(controller).ShouldBe([false]);
    }

    /// <summary> The link of a set that is gone must not be taken for the link of the next set's central </summary>
    [Fact]
    public async Task ALinkWhoseSetWasDisposed_DoesNotRestartTheNextSetTooEarly()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        AdvertisingSet disposed = await StartConnectableAsync(adapter);
        await disposed.DisposeAsync();
        var first = new FakeCentral(controller, 0x0001);
        await first.EndSetAsync(advertisingHandle: 0);
        await first.ConnectAsync();
        await first.DisconnectAsync();
        await using AdvertisingSet set = await StartConnectableAsync(adapter, autoRestart: true);
        var second = new FakeCentral(controller, 0x0001);
        controller.StartRecording();

        await second.EndSetAsync(advertisingHandle: 0);
        await second.ConnectAsync();

        // Long enough for a restart that does not wait
        await Task.Delay(50, Token);
        controller.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACentralThatConnectsWhileTheParametersChange_IsWaitedForBeforeTheRestart()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter, autoRestart: true);
        var central = new FakeCentral(controller, 0x0001);
        HciMessage enableComplete = HciMessage.CommandCompleteEventToHost("01392000");
        // The central is faster than the stop
        controller.Hold(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE);
        controller.StartRecording();
        Task changing = set.SetAdvertisingParametersAndRestartAsync(set.Parameters, Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE);
        await central.ConnectAsync(advertisingHandle: 0);
        controller.Answer(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE, _ => [enableComplete]);
        await controller.PushAsync(enableComplete);
        await changing.WaitAsync(Watchdog, Token);

        EnabledSets(controller).ShouldBe([false]);
        await central.DisconnectAsync();
        await controller
            .WaitForCommandAsync(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE, occurrence: 2)
            .WaitAsync(Watchdog, Token);
        EnabledSets(controller).ShouldBe([false, true]);
    }

    [Fact]
    public async Task ASetTheControllerEndedWithAnError_CanStartAgain()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter);
        await controller.PushAsync(
            HciAdapter.SetTerminated(advertisingHandle: 0, connectionHandle: 0, HciCommandStatus.AdvertisingTimeout)
        );
        controller.StartRecording();

        await set.StartAsync(Token);

        EnabledSets(controller).ShouldBe([false, true]);
    }

    /// <summary> The transport fails before the adapter closes, or while closing waits for the answer to a command </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE)]
    [InlineData(HciOpCode.HCI_LE_Remove_Advertising_Set)]
    internal async Task ClosingAnAdapterThatLostItsController_WhileItAdvertised_DoesNotThrow(HciOpCode? waitingFor)
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await StartConnectableAsync(adapter);
        var failure = new IOException("The serial port is gone");
        Task closing;
        if (waitingFor is { } opCode)
        {
            controller.Hold(opCode);
            controller.StartRecording();
            closing = adapter.DisposeAsync().AsTask();
            await controller.WaitForCommandAsync(opCode);
            controller.Fail(failure);
        }
        else
        {
            controller.Fail(failure);
            closing = adapter.DisposeAsync().AsTask();
        }

        await Should.NotThrowAsync(() => closing.WaitAsync(Watchdog, Token));
    }

    private static Task<AdvertisingSet> StartConnectableAsync(BleAdapter adapter, bool autoRestart = false) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            Data,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            autoRestart: autoRestart,
            cancellationToken: Token
        );

    /// <summary> What the host asked for with each Set Extended Advertising Enable, in order </summary>
    private static IEnumerable<bool> EnabledSets(FakeController controller) =>
        controller
            .Messages.Where(message =>
                message.Direction is HciDirection.HostToController && message.PduBytes[0] == 0x39
            )
            .Select(message => message.PduBytes[3] == 0x01);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
            await Task.Delay(5, Token);
    }

    private static AdvertisingParameters Parameters() =>
        new()
        {
            Type = BleEventType.AdvNonConnInd,
            MinPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(100),
            MaxPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(100),
        };
}
