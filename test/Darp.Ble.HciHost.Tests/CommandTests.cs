using System.Collections.Concurrent;
using System.Diagnostics;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> When a command goes to the controller, how long it may take, and what the app gets when it fails </summary>
public sealed class CommandTests
{
    private const HciOpCode SetAddress = HciOpCode.HCI_LE_Set_Random_Address;
    private const string AddressAccepted = "01052000";
    private const string AddressRefused = "0105200C";

    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AfterTheControllerReportsNoRoomForCommands_TheNextCommandWaitsUntilItReportsRoomAgain()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        // A successful answer that leaves no room for another command
        controller.AnswerCommandComplete(SetAddress, "00052000");
        await SetAddressAsync(adapter);
        controller.AnswerCommandComplete(SetAddress, AddressAccepted);
        controller.StartRecording();

        Task second = SetAddressAsync(adapter);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.None));
        await second.WithWatchdog();

        controller
            .Messages.Select(message => message.Type)
            .ShouldBe([HciPacketType.HciEvent, HciPacketType.HciCommand, HciPacketType.HciEvent]);
    }

    [Fact]
    public async Task AnEventThatOnlyGivesRoomForCommands_DoesNotAnswerTheCommandInFlight()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(SetAddress);
        Task setting = SetAddressAsync(adapter);

        // One credit, opcode 0x0000
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("010000"));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(AddressRefused));

        (await Should.ThrowAsync<BleException>(setting.WithWatchdog())).NativeCode.ShouldBe(0x0C);
    }

    [Fact]
    public async Task AControllerWithoutRoom_IsLost_OnlyOnceACommandWaitedForTheTimeout()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost("000000"));
        using var caller = new CancellationTokenSource();
        Task cancelled = SetAddressAsync(adapter, caller.Token);
        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled.WithWatchdog());
        time.Run(TimeSpan.FromMinutes(1));
        adapter.Closed.IsCompleted.ShouldBeFalse();

        Task waiting = SetAddressAsync(adapter);
        time.Run(HciSettings.Default.CommandTimeout);

        await Should.ThrowAsync<BleException>(waiting.WithWatchdog());
        (await adapter.Closed.WithWatchdog()).ShouldNotBeNull();
        controller.Commands.ShouldBeEmpty();
    }

    [Theory]
    // Just before the timeout of 2 s
    [InlineData(1.9)]
    // The process stood still, e.g. in standby: the answer may have arrived, but nobody could read it
    [InlineData(600)]
    public async Task AnAnswerInTime_OrRightAfterALongPauseOfTheProcess_Counts(double seconds)
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        controller.Hold(SetAddress);
        Task setting = SetAddressAsync(adapter);

        time.Advance(TimeSpan.FromSeconds(seconds));
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(AddressAccepted));

        await setting.WithWatchdog();
        adapter.Closed.IsCompleted.ShouldBeFalse();
    }

    /// <summary> Cancelling withdraws a command as long as it waits for its turn; afterwards only the controller knows how it ends </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledCommand_IsNotSent_AndASentOneTellsItsOutcome(bool isScan)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Hold(SetAddress);
        using var caller = new CancellationTokenSource();
        Task sent = SetAddressAsync(adapter, caller.Token);
        Task waiting = isScan ? BusyAdapter.ScanAsync(adapter, caller.Token) : SetAddressAsync(adapter, caller.Token);

        await caller.CancelAsync();
        var cancelled = await Should.ThrowAsync<OperationCanceledException>(waiting.WithWatchdog());
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(AddressRefused));

        cancelled.CancellationToken.ShouldBe(caller.Token);
        (await Should.ThrowAsync<BleException>(sent.WithWatchdog())).NativeCode.ShouldBe(0x0C);
        controller.Commands.ShouldBe([SetAddress]);
    }

    /// <summary> Half a change would leave the set stopped, or with settings the app does not know of </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeOfASetThatBegan_RunsToItsEnd_AlthoughTheCallerGaveUp(bool isRestart)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await BusyAdapter.AdvertiseAsync(adapter);
        controller.Hold(SetAddress);
        controller.StartRecording();
        Task first = SetAddressAsync(adapter);
        using var caller = new CancellationTokenSource();
        Task changing = isRestart
            ? set.SetAdvertisingParametersAndRestartAsync(new AdvertisingParameters(), caller.Token)
            : set.SetAdvertisingDataAsync(Data, caller.Token);

        await caller.CancelAsync();
        await controller.PushAsync(HciMessage.CommandCompleteEventToHost(AddressAccepted));

        await changing.WithWatchdog();
        await first.WithWatchdog();
        const HciOpCode enable = HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE;
        HciOpCode[] change = isRestart
            ? [enable, HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1, enable]
            : [HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA];
        controller.Commands.ShouldBe([SetAddress, .. change]);
    }

    /// <summary> The operations of an app that run a command, each with the command that fails </summary>
    private static readonly Dictionary<string, Operation> Operations = new(StringComparer.Ordinal)
    {
        ["Set the random address"] = new(SetAddress, Direct(adapter => SetAddressAsync(adapter))),
        ["Start a scan"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Parameters,
            Direct(adapter => BusyAdapter.ScanAsync(adapter))
        ),
        ["Enable a scan"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            Direct(adapter => BusyAdapter.ScanAsync(adapter))
        ),
        ["Create an advertising set"] = new(
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1,
            Direct(CreateSetAsync)
        ),
        ["Create an advertising set with data"] = new(
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA,
            Direct(CreateSetAsync)
        ),
        ["Start advertising"] = new(
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE,
            WithSet(set => set.StartAsync(Token))
        ),
        ["Change the advertising data"] = new(
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA,
            WithSet(set => set.SetAdvertisingDataAsync(Data, Token))
        ),
        ["Change the scan response"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Response_Data,
            WithSet(set => set.SetScanResponseDataAsync(Data, Token))
        ),
        ["Change the advertising parameters"] = new(
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1,
            WithSet(set => set.SetAdvertisingParametersAsync(new AdvertisingParameters(), Token))
        ),
        ["Change the advertising address"] = new(
            HciOpCode.HCI_LE_SET_ADVERTISING_SET_RANDOM_ADDRESS,
            WithSet(set => set.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token))
        ),
        ["Connect"] = new(
            HciOpCode.HCI_LE_Extended_Create_Connection_V1,
            Direct(adapter => adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token))
        ),
        // The scan stops first
        ["Connect while scanning"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((adapter, _) => adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token))
        ),
        ["Change the scan settings"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((adapter, _) => adapter.Observer.ConfigureAsync(new BleScanParameters(), Token))
        ),
    };

    /// <summary> What an app ends, which never fails </summary>
    private static readonly Dictionary<string, Operation> Endings = new(StringComparer.Ordinal)
    {
        ["Remove an advertising set"] = new(
            HciOpCode.HCI_LE_Remove_Advertising_Set,
            WithSet(set => set.DisposeAsync().AsTask())
        ),
        ["Dispose an advertising set that advertises"] = new(
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE,
            async (adapter, _) =>
            {
                AdvertisingSet set = await BusyAdapter.AdvertiseAsync(adapter);
                return () => set.DisposeAsync().AsTask();
            }
        ),
        ["Stop a scan"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((_, stopAsync) => Should.ThrowAsync<OperationCanceledException>(stopAsync))
        ),
        ["Close the adapter while it scans"] = new(
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((adapter, _) => adapter.DisposeAsync().AsTask())
        ),
    };

    public static TheoryData<string> OperationNames => [.. Operations.Keys];

    public static TheoryData<string> EndingNames => [.. Endings.Keys];

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task AnOperationWhoseCommandFails_ThrowsABleException(string operation)
    {
        BleException exception = (await LoseControllerDuringAsync(Operations[operation]))
            .ShouldBeAssignableTo<BleException>()
            .ShouldNotBeNull();

        // Only a controller that refuses gives a status
        exception.NativeCode.ShouldBeNull();
        // Trying to connect again may always help
        exception.IsTransient.ShouldBe(exception is BleConnectException);
    }

    [Theory]
    [MemberData(nameof(EndingNames))]
    public async Task EndingSomethingWhoseCommandFails_Succeeds(string ending) =>
        (await LoseControllerDuringAsync(Endings[ending])).ShouldBeNull();

    /// <summary> Runs the operation and loses the controller at its command </summary>
    /// <returns> What the operation threw; null when it succeeded </returns>
    private static async Task<Exception?> LoseControllerDuringAsync(Operation operation)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Func<Task> run = await operation.Prepare(adapter, controller);
        controller.StartRecording();
        controller.LoseAt(operation.OpCode, Loss.PortError);

        Exception? exception = await Record.ExceptionAsync(() => run().WithWatchdog());

        await adapter.Closed.WithWatchdog();
        controller.Commands.ShouldContain(operation.OpCode);
        return exception;
    }

    [Theory]
    [InlineData(AddressAccepted, HciCommandStatus.Success)]
    [InlineData(AddressRefused, HciCommandStatus.CommandDisallowed)]
    internal async Task TheTraceOfACommand_HasTheStatusTheControllerAnswered(string answer, HciCommandStatus status)
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Darp.Ble.Hci",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.AnswerCommandComplete(SetAddress, answer);
        // Tells the span of this test from those of others that run at the same time
        using Activity root = new Activity("Test").Start();

        await Record.ExceptionAsync(() => SetAddressAsync(adapter));

        bool isAccepted = status is HciCommandStatus.Success;
        Activity span = spans.Where(span => span.TraceId == root.TraceId).ShouldHaveSingleItem();
        span.GetTagItem("Response.Status").ShouldBe(status);
        span.Status.ShouldBe(isAccepted ? ActivityStatusCode.Unset : ActivityStatusCode.Error);
        span.Events.Any(e => e.Name == "exception").ShouldBe(!isAccepted);
    }

    private static Task SetAddressAsync(BleAdapter adapter, CancellationToken? cancellationToken = null) =>
        adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), cancellationToken ?? Token);

    private static Task<AdvertisingSet> CreateSetAsync(BleAdapter adapter) =>
        adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), Data, cancellationToken: Token);

    private static Func<BleAdapter, FakeController, Task<Func<Task>>> Direct(Func<BleAdapter, Task> operation) =>
        (adapter, _) => Task.FromResult<Func<Task>>(() => operation(adapter));

    private static Func<BleAdapter, FakeController, Task<Func<Task>>> WithSet(Func<AdvertisingSet, Task> operation) =>
        async (adapter, _) =>
        {
            AdvertisingSet set = await CreateSetAsync(adapter);
            return () => operation(set);
        };

    /// <summary> Runs the operation while the adapter scans; it gets a function that stops the scan and waits for its end </summary>
    private static Func<BleAdapter, FakeController, Task<Func<Task>>> WhileScanning(
        Func<BleAdapter, Func<Task>, Task> operation
    ) =>
        async (adapter, controller) =>
        {
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Task scan = BusyAdapter.ScanAsync(adapter, cancel.Token);
            await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
            return () => operation(adapter, StopAsync);

            async Task StopAsync()
            {
                await cancel.CancelAsync();
                await scan;
            }
        };

    /// <summary> An operation of an app </summary>
    /// <param name="OpCode"> The command that fails </param>
    /// <param name="Prepare"> Brings the adapter to where the operation is possible and returns the operation </param>
    private sealed record Operation(HciOpCode OpCode, Func<BleAdapter, FakeController, Task<Func<Task>>> Prepare);
}
