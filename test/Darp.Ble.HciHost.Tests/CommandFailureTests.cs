using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Whatever goes wrong with a command, the app gets the documented exception of the operation </summary>
public sealed class CommandFailureTests
{
    private const string RemoveSet = "Remove an advertising set";
    private const string StopSet = "Dispose an advertising set that advertises";
    private const string StopScan = "Stop a scan";
    private const string CloseAdapter = "Close the adapter while it scans";

    // Fails a test that would otherwise wait for a timeout of the fake clock, which never comes
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly AdvertisingData Data = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> How a command fails without the controller refusing it </summary>
    public enum Failure
    {
        NoAnswer,
        MalformedAnswer,
        TransportLost,
        TransportRefuses,
    }

    /// <summary> The operations of an app that run a command, each with the command that fails </summary>
    private static readonly Dictionary<
        string,
        (HciOpCode OpCode, Func<BleAdapter, FakeController, Task<Func<Task>>> Prepare)
    > Operations = new(StringComparer.Ordinal)
    {
        ["Set the random address"] = (
            HciOpCode.HCI_LE_Set_Random_Address,
            Direct(adapter => adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token))
        ),
        ["Start a scan"] = (
            HciOpCode.HCI_LE_Set_Extended_Scan_Parameters,
            Direct(adapter => ScanAsync(adapter, Token))
        ),
        ["Enable a scan"] = (HciOpCode.HCI_LE_Set_Extended_Scan_Enable, Direct(adapter => ScanAsync(adapter, Token))),
        ["Create an advertising set"] = (
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1,
            Direct(CreateSetAsync)
        ),
        ["Create an advertising set with data"] = (
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA,
            Direct(CreateSetAsync)
        ),
        ["Start advertising"] = (
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE,
            WithSet(set => set.StartAsync(Token))
        ),
        ["Change the advertising data"] = (
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_DATA,
            WithSet(set => set.SetAdvertisingDataAsync(Data, Token))
        ),
        ["Change the scan response"] = (
            HciOpCode.HCI_LE_Set_Extended_Scan_Response_Data,
            WithSet(set => set.SetScanResponseDataAsync(Data, Token))
        ),
        ["Change the advertising parameters"] = (
            HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_PARAMETERS_V1,
            WithSet(set => set.SetAdvertisingParametersAsync(new AdvertisingParameters(), Token))
        ),
        ["Change the advertising address"] = (
            HciOpCode.HCI_LE_SET_ADVERTISING_SET_RANDOM_ADDRESS,
            WithSet(set => set.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token))
        ),
        [RemoveSet] = (HciOpCode.HCI_LE_Remove_Advertising_Set, WithSet(set => set.DisposeAsync().AsTask())),
        [StopSet] = (HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE, async (adapter, _) =>
        {
            AdvertisingSet set = await CreateSetAsync(adapter);
            await set.StartAsync(Token);
            return () => set.DisposeAsync().AsTask();
        }),
        ["Connect"] = (
            HciOpCode.HCI_LE_Extended_Create_Connection_V1,
            Direct(adapter => adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token))
        ),
        // The scan stops first
        ["Connect while scanning"] = (
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((adapter, _) => adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token))
        ),
        ["Change the scan settings"] = (
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((adapter, _) => adapter.Observer.ConfigureAsync(new BleScanParameters(), Token))
        ),
        [StopScan] = (HciOpCode.HCI_LE_Set_Extended_Scan_Enable, WhileScanning((_, scan) => scan.StopAsync())),
        [CloseAdapter] = (
            HciOpCode.HCI_LE_Set_Extended_Scan_Enable,
            WhileScanning((adapter, _) => adapter.DisposeAsync().AsTask())
        ),
    };

    // Ending something never fails; the log says what the controller did not undo
    private static readonly string[] Endings = [RemoveSet, StopSet, StopScan, CloseAdapter];

    public static TheoryData<string, Failure> Cases => WithEveryFailure(Operations.Keys.Except(Endings));

    public static TheoryData<string, Failure> EndingCases => WithEveryFailure(Endings);

    private static TheoryData<string, Failure> WithEveryFailure(IEnumerable<string> operations)
    {
        var cases = new TheoryData<string, Failure>();
        foreach (string operation in operations)
        {
            foreach (Failure failure in Enum.GetValues<Failure>())
                cases.Add(operation, failure);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ACommandThatFails_ReachesTheAppAsABleException(string operation, Failure failure)
    {
        Exception? exception = await FailAsync(operation, failure);

        BleException failed = exception.ShouldBeAssignableTo<BleException>().ShouldNotBeNull();
        // Only a controller that refuses gives a status
        failed.NativeCode.ShouldBeNull();
        // Trying to connect again may always help
        failed.IsTransient.ShouldBe(failed is BleConnectException);
    }

    [Theory]
    [MemberData(nameof(EndingCases))]
    public async Task ACommandThatFails_DoesNotFailEndingWhatItBelongsTo(string operation, Failure failure)
    {
        var loggerFactory = new RecordingLoggerFactory();

        Exception? exception = await FailAsync(operation, failure, loggerFactory);

        exception.ShouldBeNull();
        string warning = operation is RemoveSet or StopSet ? "AdvertisingCleanupFailed" : "ScanStopFailed";
        // Each of these failures ends the adapter, and its scans and sets with it, so nothing is left behind
        loggerFactory
            .Entries.Count(entry => string.Equals(entry.EventId.Name, warning, StringComparison.Ordinal))
            .ShouldBe(0);
    }

    /// <summary> Runs the operation while its command fails </summary>
    /// <returns> What the operation threw; null when it succeeded </returns>
    private static async Task<Exception?> FailAsync(
        string operation,
        Failure failure,
        ILoggerFactory? loggerFactory = null
    )
    {
        (HciOpCode opCode, Func<BleAdapter, FakeController, Task<Func<Task>>> prepare) = Operations[operation];
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: loggerFactory);
        Func<Task> run = await prepare(adapter, controller);
        Break(controller, opCode, failure);
        controller.StartRecording();

        Task running = run();
        await controller.WaitForCommandAsync(opCode).WaitAsync(Watchdog, Token);
        if (failure is Failure.NoAnswer)
            await HciAdapter.TimeOutAsync(running, time);
        if (failure is Failure.TransportLost)
            controller.Fail(new IOException("The port is gone"));

        return await Record.ExceptionAsync(() => running.WaitAsync(Watchdog, Token));
    }

    [Fact]
    public async Task ATransportLostWhileAScanStops_IsTheEndOfTheScan_SoClosingTheAdapterSucceeds()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        Task scan = ScanAsync(adapter, Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        controller.Hold(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable, occurrence: 2);
        controller.Fail(new IOException("The port is gone"));

        await closing.WaitAsync(Watchdog, Token);
        await scan.WaitAsync(Watchdog, Token);
    }

    /// <summary> Lets the next command of this kind fail </summary>
    private static void Break(FakeController controller, HciOpCode opCode, Failure failure)
    {
        switch (failure)
        {
            case Failure.MalformedAnswer:
                // Without even a status
                byte[] code = BitConverter.GetBytes((ushort)opCode);
                controller.AnswerCommandComplete(opCode, "01" + Convert.ToHexString(code));
                break;
            case Failure.TransportRefuses:
                controller.Answer(opCode, _ => throw new IOException("The port is busy"));
                break;
            default:
                controller.Hold(opCode);
                break;
        }
    }

    private static Func<BleAdapter, FakeController, Task<Func<Task>>> Direct(Func<BleAdapter, Task> operation) =>
        (adapter, _) => Task.FromResult<Func<Task>>(() => operation(adapter));

    private static Func<BleAdapter, FakeController, Task<Func<Task>>> WithSet(Func<AdvertisingSet, Task> operation) =>
        async (adapter, _) =>
        {
            AdvertisingSet set = await CreateSetAsync(adapter);
            return () => operation(set);
        };

    private static Task<AdvertisingSet> CreateSetAsync(BleAdapter adapter) =>
        adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), Data, cancellationToken: Token);

    private static Func<BleAdapter, FakeController, Task<Func<Task>>> WhileScanning(
        Func<BleAdapter, RunningScan, Task> operation
    ) =>
        async (adapter, controller) =>
        {
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var scan = new RunningScan(ScanAsync(adapter, cancel.Token), cancel);
            await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
            return () => operation(adapter, scan);
        };

    private static async Task ScanAsync(BleAdapter adapter, CancellationToken cancellationToken)
    {
        await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(cancellationToken)) { }
    }

    /// <summary> A scan of the app, which ends when it is stopped </summary>
    private sealed record RunningScan(Task Scan, CancellationTokenSource Cancel)
    {
        public async Task StopAsync()
        {
            await Cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(Scan);
        }
    }
}
