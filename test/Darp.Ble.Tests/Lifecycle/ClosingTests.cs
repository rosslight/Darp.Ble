using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Connections;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> Closing an adapter while code of the app runs in it, reacts to it or asks for it itself </summary>
public sealed class ClosingTests
{
    private static readonly BleUuid ServiceUuid = BleUuid.FromUInt16(0x180F);
    private static readonly BleUuid ValueUuid = BleUuid.FromUInt16(0x2A19);

    private readonly TestPeripheralDriver _peripheral = new();
    private readonly TestAdapterDriver _driver;

    public ClosingTests()
    {
        _driver = new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = _peripheral };
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHandler_CanCloseItsAdapter_WhileOthersStillWaitForTheHandlerAndItsState()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new DisposableState(() => ValueTask.CompletedTask);
        BleAdapter adapter = await HostAsync(
            async (adapter, central, _) =>
            {
                central.GetOrAddState(() => state);
                await adapter.DisposeAsync();
                closed.SetResult();
                await release.Task;
            }
        );
        Write(Connect(1));

        await closed.Task.WithWatchdog();

        _driver.DisposeCount.ShouldBe(1);
        Task closing = adapter.DisposeAsync().AsTask();
        closing.IsCompleted.ShouldBeFalse();
        state.IsDisposed.ShouldBeFalse();
        release.SetResult();
        await closing.WithWatchdog();
        state.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task HandlersOfSeveralCentrals_CanCloseTheirAdapterAtTheSameTime()
    {
        var running = 0;
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BleAdapter adapter = await HostAsync(
            async (adapter, _, _) =>
            {
                if (Interlocked.Increment(ref running) == 2)
                    allRunning.SetResult();
                await allRunning.Task;
                await adapter.DisposeAsync();
            }
        );

        Write(Connect(1));
        Write(Connect(2));
        await allRunning.Task.WithWatchdog();

        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    [Fact]
    public async Task AState_CanCloseItsAdapterWhenItIsDisposed()
    {
        BleAdapter adapter = await HostAsync((_, _, _) => Task.CompletedTask);
        Connect(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        DisposableState state = central.GetOrAddState(() => new DisposableState(adapter.DisposeAsync));

        await central.DisconnectAsync(Token);

        await adapter.DisposeAsync().AsTask().WithWatchdog();
        state.IsDisposed.ShouldBeTrue();
    }

    /// <summary> Only the handler itself cannot be waited for; what it started and left behind waits like everyone else </summary>
    [Fact]
    public async Task WorkAHandlerLeftBehind_WaitsForTheHandlersWhenItClosesTheAdapter()
    {
        var firstReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task closing = Task.CompletedTask;
        TestCentralConnection first = Connecting(1);
        BleAdapter adapter = await HostAsync(
            async (adapter, central, _) =>
            {
                if (central.Address != first.Address)
                {
                    secondStarted.SetResult();
                    await release.Task;
                    return;
                }
                closing = CloseLaterAsync(adapter);
            }
        );
        async Task CloseLaterAsync(BleAdapter toClose)
        {
            await firstReturned.Task;
            await toClose.DisposeAsync();
        }
        _peripheral.Sink.OnCentralConnected(first);
        await _peripheral.Sink.OnWriteRequest(first, _peripheral.AddedCharacteristic, new byte[] { 1 }).WithWatchdog();
        Write(Connect(2));
        await secondStarted.Task.WithWatchdog();

        firstReturned.SetResult();
        await Watchdog.UntilAsync(() => _driver.DisposeCount == 1);

        closing.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await closing.WithWatchdog();
        await adapter.DisposeAsync();
    }

    /// <summary> E.g. a handler that closes a file with a blocking call once its token is cancelled </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppCodeThatBlocksOnceItsHandlerIsCancelled_DoesNotKeepItsCentralConnected(bool isInCallback)
    {
        using var finish = new ManualResetEventSlim();
        var never = new TaskCompletionSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await HostAsync(
            async (_, _, ct) =>
            {
                Task waiting = never.Task.WaitAsync(ct);
                // Callbacks run last to first, so this one runs before the handler goes on
                await using CancellationTokenRegistration callback = ct.Register(() =>
                {
                    if (isInCallback)
                        finish.Wait();
                });
                started.SetResult();
                try
                {
                    await waiting.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    finish.Wait();
                }
            }
        );
        Write(Connect(1));
        await started.Task.WithWatchdog();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        try
        {
            await central.DisconnectAsync(Token).WithWatchdog();

            adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        }
        finally
        {
            finish.Set();
        }
    }

    /// <summary> Several, as the code after one of them must not keep the others from ending </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectsThatFailBecauseTheAdapterCloses_CanCloseTheAdapterToo(bool blocks)
    {
        var central = new TestCentralDriver { HoldConnect = new TaskCompletionSource() };
        var driver = new TestAdapterDriver { Observer = new Scanning.TestObserverDriver(), Central = central };
        BleAdapter adapter = await OpenAsync(driver);
        async Task ConnectOrCloseAsync()
        {
            try
            {
                await adapter
                    .Central.ConnectAsync(new BleAddress(BleAddressType.Public, (UInt48)1), cancellationToken: Token)
                    .ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                Task closing = adapter.DisposeAsync().AsTask();
                if (blocks)
                    closing.Wait(Token);
                await closing.ConfigureAwait(false);
            }
        }
        Task connecting = Task.WhenAll(Task.Run(ConnectOrCloseAsync, Token), Task.Run(ConnectOrCloseAsync, Token));
        await Watchdog.UntilAsync(() => central.ConnectCount == 2);

        await Task.Run(() => adapter.DisposeAsync().AsTask(), Token).WithWatchdog();

        await connecting.WithWatchdog();
        driver.DisposeCount.ShouldBe(1);
    }

    /// <summary> Opens an adapter that hosts a characteristic; writing it runs the handler </summary>
    private async Task<BleAdapter> HostAsync(Func<BleAdapter, ConnectedCentral, CancellationToken, Task> onWrite)
    {
        BleAdapter adapter = await OpenAsync(_driver);
        var service = new LocalGattServiceBuilder(ServiceUuid);
        service.AddCharacteristic(ValueUuid, GattProperty.Write, onWrite: async (central, _, ct) =>
        {
            await onWrite(adapter, central, ct).ConfigureAwait(false);
            return GattProtocolStatus.Success;
        });
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return adapter;
    }

    private static async Task<BleAdapter> OpenAsync(TestAdapterDriver driver)
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }

    private static TestCentralConnection Connecting(byte address) =>
        new(new BleAddress(BleAddressType.Public, (UInt48)address));

    private TestCentralConnection Connect(byte address)
    {
        TestCentralConnection central = Connecting(address);
        _peripheral.Sink.OnCentralConnected(central);
        return central;
    }

    /// <summary> Writes the hosted characteristic; nobody waits for the answer </summary>
    private void Write(TestCentralConnection central) =>
        _peripheral.Sink.OnWriteCommand(central, _peripheral.AddedCharacteristic, new byte[] { 1 });

    private sealed class DisposableState(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        private readonly Func<ValueTask> _onDispose = onDispose;

        public bool IsDisposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await _onDispose();
            IsDisposed = true;
        }
    }
}
