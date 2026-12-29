using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Connections;
using Darp.Ble.Tests.Scanning;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> Which of a loss and a disposal <see cref="BleAdapter.Closed"/> tells of, and when </summary>
public sealed class AdapterClosedTests
{
    private readonly TaskCompletionSource<BleException> _failed = new();
    private readonly TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALoss_IsToldOnceWhatRunsEnded_AlsoWhenTheAdapterIsDisposedMeanwhile()
    {
        (BleAdapter adapter, Task changing) = await OpenWhileChangingAsync();
        var loss = new BleException("The dongle was unplugged");

        _failed.SetResult(loss);
        Task closing = adapter.DisposeAsync().AsTask();
        // Long enough to complete too early
        await Task.Delay(50, Token);
        bool isEarly = adapter.Closed.IsCompleted;
        _change.SetResult();

        (await adapter.Closed.WithWatchdog()).ShouldBe(loss);
        isEarly.ShouldBeFalse();
        await closing.WithWatchdog();
        await changing.WithWatchdog();
    }

    [Fact]
    public async Task ADisposal_IsTold_AlsoWhenTheAdapterIsLostMeanwhile()
    {
        (BleAdapter adapter, Task changing) = await OpenWhileChangingAsync();

        Task closing = adapter.DisposeAsync().AsTask();
        _failed.SetResult(new BleException("The dongle was unplugged"));
        await Task.Delay(50, Token);
        bool isEarly = adapter.Closed.IsCompleted;
        _change.SetResult();

        (await adapter.Closed.WithWatchdog()).ShouldBeNull();
        isEarly.ShouldBeFalse();
        await closing.WithWatchdog();
        await changing.WithWatchdog();
    }

    /// <summary> The backend ends its connections first and tells it then </summary>
    [Fact]
    public async Task ALossTheBackendKnowsOfButHasNotTold_IsTold()
    {
        var loss = new BleException("The dongle was unplugged");
        BleAdapter adapter = await OpenAsync(new TestAdapterDriver { Failed = _failed.Task, KnownLoss = loss });

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await adapter.Closed.WithWatchdog()).ShouldBe(loss);
    }

    [Fact]
    public async Task ALossAndADisposalAtTheSameTime_AgreeOnTheReason()
    {
        for (var i = 0; i < 500; i++)
        {
            var failed = new TaskCompletionSource<BleException>(TaskCreationOptions.RunContinuationsAsynchronously);
            BleAdapter adapter = await OpenAsync(new TestAdapterDriver { Failed = failed.Task });
            using var start = new Barrier(2);
            Task failing = Task.Run(
                () =>
                {
                    start.SignalAndWait(Token);
                    failed.SetResult(new BleException("The dongle was unplugged"));
                },
                Token
            );
            Task closing = Task.Run(
                () =>
                {
                    start.SignalAndWait(Token);
                    return adapter.DisposeAsync().AsTask();
                },
                Token
            );
            await Task.WhenAll(failing, closing).WithWatchdog();

            (await adapter.Closed.WithWatchdog()).ShouldBe(adapter.Loss);
        }
    }

    [Fact]
    public async Task ABackendThatCannotTell_CompletesItOnDisposal()
    {
        BleAdapter adapter = await OpenAsync(new TestAdapterDriver());
        adapter.Closed.IsCompleted.ShouldBeFalse();

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await adapter.Closed.WithWatchdog()).ShouldBeNull();
    }

    /// <summary> A loss does not cancel the attempts, as each fails with its reason; one the backend still completes leaves no link behind </summary>
    [Fact]
    public async Task AConnectionThatComesUpAfterTheLoss_IsTakenDown()
    {
        var central = new TestCentralDriver { HoldConnect = new TaskCompletionSource() };
        await using BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver
            {
                Observer = new TestObserverDriver(),
                Central = central,
                Failed = _failed.Task,
            }
        );
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: Token
        );
        await central.Connecting.Task.WithWatchdog();

        _failed.SetResult(new BleException("The dongle was unplugged"));
        // Long enough for the adapter to end the connections it finds
        await Task.Delay(50, Token);
        central.HoldConnect.SetResult();

        await adapter.Closed.WithWatchdog();
        (await central.Connection).DisconnectCount.ShouldBe(1);
        await Record.ExceptionAsync(() => connecting.WithWatchdog());
    }

    /// <summary> Whatever ends the adapter waits for the change of the address </summary>
    private async Task<(BleAdapter Adapter, Task Changing)> OpenWhileChangingAsync()
    {
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver
            {
                Features = Capabilities.SetRandomAddress,
                HoldAddressChange = _change,
                Failed = _failed.Task,
            }
        );
        return (adapter, adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token));
    }

    private static async Task<BleAdapter> OpenAsync(TestAdapterDriver driver)
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
