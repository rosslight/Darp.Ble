using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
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

    [Fact]
    public async Task WorkAStateLeftBehind_WaitsForTheOtherStatesWhenItClosesTheAdapter()
    {
        var firstDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task closing = Task.CompletedTask;
        BleAdapter adapter = await HostAsync((_, _, _) => Task.CompletedTask);
        Connect(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        async Task CloseLaterAsync()
        {
            await secondDisposing.Task;
            await adapter.DisposeAsync();
        }
        // The states are disposed in either order, so each does the part whose turn it is
        async ValueTask DisposeStateAsync()
        {
            if (firstDisposed.TrySetResult())
            {
                closing = CloseLaterAsync();
                return;
            }
            secondDisposing.SetResult();
            await release.Task;
        }
        central.GetOrAddState(() => new DisposableState(DisposeStateAsync));
        central.GetOrAddState(() => new OtherState(DisposeStateAsync));

        await central.DisconnectAsync(Token);
        await secondDisposing.Task.WithWatchdog();
        await Watchdog.UntilAsync(() => _driver.DisposeCount == 1);
        // Time for a call that returns too early
        await Task.Delay(50, Token);

        closing.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await closing.WithWatchdog();
    }

    /// <summary> What a handler starts keeps the handler's execution context, e.g. a timer of the app that never ends </summary>
    [Fact]
    public async Task AClosedAdapter_IsCollected_AlthoughAHandlerLeftATimerBehind()
    {
        (WeakReference adapter, Timer timer) = await CloseWithTimerAsync();
        using Timer running = timer;

        await Watchdog.UntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !adapter.IsAlive;
        });
    }

    private static async Task<(WeakReference Adapter, Timer Timer)> CloseWithTimerAsync()
    {
        // Not those of the test class, which would keep the adapter
        var tests = new ClosingTests();
        var started = new TaskCompletionSource<Timer>(TaskCreationOptions.RunContinuationsAsynchronously);
        BleAdapter adapter = await tests.HostAsync(
            (_, _, _) =>
            {
                started.SetResult(new Timer(_ => { }, state: null, Timeout.Infinite, Timeout.Infinite));
                return Task.CompletedTask;
            }
        );
        tests.Write(tests.Connect(1));
        Timer timer = await started.Task.WithWatchdog();
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        return (new WeakReference(adapter), timer);
    }

    /// <summary> Only the handler itself cannot be waited for; what it started and left behind waits like everyone else </summary>
    [Fact]
    public async Task WorkAHandlerLeftBehind_WaitsForTheHandlersWhenItClosesTheAdapter()
    {
        var firstReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task closing = Task.CompletedTask;
        TestCentralConnection first = Connecting(_peripheral, 1);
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

    [Fact]
    public async Task NotificationsThatFailBecauseTheAdapterCloses_CanCloseTheAdapterToo()
    {
        BleAdapter adapter = await HostAsync((_, _, _) => Task.CompletedTask);
        _peripheral.Hold(_peripheral.ConnectSubscribed(1));
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        async Task NotifyOrCloseAsync()
        {
            try
            {
                await NotifyAsync(central).ConfigureAwait(false);
            }
            catch (BleDisconnectedException)
            {
                adapter.DisposeAsync().AsTask().Wait(Token);
            }
        }
        // The second one waits for the first
        Task notifying = Task.WhenAll(NotifyOrCloseAsync(), NotifyOrCloseAsync());

        await Task.Run(() => adapter.DisposeAsync().AsTask(), Token).WithWatchdog();

        await notifying.WithWatchdog();
    }

    [Fact]
    public async Task AHandlerThatBlocksOnceItIsCancelled_DoesNotHoldANotificationBack()
    {
        using var finish = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await HostAsync(
            async (_, _, ct) =>
            {
                await using CancellationTokenRegistration callback = ct.Register(() => finish.Wait());
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        );
        TestCentralConnection connection = _peripheral.ConnectSubscribed(1);
        _peripheral.Hold(connection);
        Task notifying = NotifyAsync(adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem());
        // After the notification: callbacks run last to first
        Write(connection);
        await started.Task.WithWatchdog();
        Task closing = adapter.DisposeAsync().AsTask();
        try
        {
            await Should.ThrowAsync<BleDisconnectedException>(notifying.WithWatchdog());
        }
        finally
        {
            finish.Set();
        }
        await closing.WithWatchdog();
    }

    /// <summary> A backend may stop serving its characteristics with the last set, and then fails what it still has to send </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANotificationThatFailsBecauseASetStops_TellsOfTheEndOnlyWhenTheAdapterCloses(bool isClosing)
    {
        var broadcaster = new TestBroadcasterDriver();
        var peripheral = new TestPeripheralDriver { IgnoresCancellation = true };
        var driver = new TestAdapterDriver { Broadcaster = broadcaster, Peripheral = peripheral };
        await using BleAdapter adapter = await OpenAsync(driver);
        var service = new LocalGattServiceBuilder(ServiceUuid);
        service.AddCharacteristic(ValueUuid, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            BleEventType.AdvInd,
            cancellationToken: Token
        );
        TaskCompletionSource hold = peripheral.Hold(peripheral.ConnectSubscribed(1));
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task notifying = NotifyAsync(central, peripheral);
        var failure = new InvalidOperationException("The characteristic is not served any more");
        broadcaster.Sets.ShouldHaveSingleItem().OnStopping = () =>
        {
            hold.TrySetException(failure);
            // The set takes its time to stop, so the notification has ended before anything else happens
            SpinWait.SpinUntil(() => notifying.IsCompleted, TimeSpan.FromSeconds(5));
        };

        await (isClosing ? adapter.DisposeAsync() : set.DisposeAsync()).AsTask().WithWatchdog();

        Exception? reported = await Record.ExceptionAsync(() => notifying.WithWatchdog());
        if (isClosing)
        {
            var disconnected = reported.ShouldBeOfType<BleDisconnectedException>();
            disconnected.Info.Reason.ShouldBe(DisconnectReason.LocalRequest);
            disconnected.InnerException.ShouldBe(failure);
        }
        else
        {
            // The link lives, so it is a fault
            reported.ShouldBe(failure);
        }
    }

    [Fact]
    public async Task ClosingAnAdapter_ReleasesItsDriverAfterItsNotificationsEnded()
    {
        var peripheral = new TestPeripheralDriver { IgnoresCancellation = true };
        var driver = new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = peripheral };
        BleAdapter adapter = await OpenAsync(driver);
        var service = new LocalGattServiceBuilder(ServiceUuid);
        service.AddCharacteristic(ValueUuid, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        TaskCompletionSource hold = peripheral.Hold(peripheral.ConnectSubscribed(1));
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task notifying = NotifyAsync(central, peripheral);

        Task closing = adapter.DisposeAsync().AsTask();
        await central.Disconnected.WithWatchdog();
        // Time for a driver that is released too early
        await Task.Delay(50, Token);

        driver.DisposeCount.ShouldBe(0);
        hold.SetResult();
        await notifying.WithWatchdog();
        await closing.WithWatchdog();
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task ACentralThatConnectsWhileASetStillStops_IsDisconnectedBeforeTheDriverIsReleased()
    {
        var broadcaster = new TestBroadcasterDriver();
        var peripheral = new TestPeripheralDriver { HoldDisconnect = new TaskCompletionSource() };
        var driver = new TestAdapterDriver { Broadcaster = broadcaster, Peripheral = peripheral };
        BleAdapter adapter = await OpenAsync(driver);
        await adapter.Broadcaster.CreateAdvertisingSetAsync(
            new AdvertisingParameters(),
            AdvertisingData.Empty,
            cancellationToken: Token
        );
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broadcaster.Sets.ShouldHaveSingleItem().HoldDisposal = stopped;
        Task closing = adapter.DisposeAsync().AsTask();
        peripheral.Sink.OnCentralConnected(Connecting(peripheral, 1));

        stopped.SetResult();
        // Time for a driver that is released too early
        await Task.Delay(50, Token);

        driver.DisposeCount.ShouldBe(0);
        peripheral.HoldDisconnect.SetResult();
        await closing.WithWatchdog();
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task ClosingAnAdapter_EndsItsSetsWithoutWaitingForOneThatIsStillCreated()
    {
        var broadcaster = new TestBroadcasterDriver();
        BleAdapter adapter = await OpenAsync(new TestAdapterDriver { Broadcaster = broadcaster });
        Task<AdvertisingSet> CreateAsync() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(new AdvertisingParameters(), cancellationToken: Token);
        await CreateAsync();
        TestAdvertisingSetDriver existing = broadcaster.Sets.ShouldHaveSingleItem();
        broadcaster.HoldCreation = new TaskCompletionSource();
        Task creating = CreateAsync();

        Task closing = adapter.DisposeAsync().AsTask();
        await Watchdog.UntilAsync(() => existing.Calls.Contains("dispose"));

        closing.IsCompleted.ShouldBeFalse();
        broadcaster.HoldCreation.SetResult();
        await closing.WithWatchdog();
        await Should.ThrowAsync<ObjectDisposedException>(creating);
        broadcaster.Sets[1].Calls.ShouldBe(["dispose"]);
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

    private static TestCentralConnection Connecting(TestPeripheralDriver driver, byte address) =>
        new(driver, new BleAddress(BleAddressType.Public, (UInt48)address));

    private TestCentralConnection Connect(byte address)
    {
        TestCentralConnection central = Connecting(_peripheral, address);
        _peripheral.Sink.OnCentralConnected(central);
        return central;
    }

    private Task NotifyAsync(ConnectedCentral central) => NotifyAsync(central, _peripheral);

    private static Task NotifyAsync(ConnectedCentral central, TestPeripheralDriver driver) =>
        central.NotifyAsync(driver.AddedCharacteristic, new byte[] { 1 }, Token).AsTask();

    /// <summary> Writes the hosted characteristic; nobody waits for the answer </summary>
    private void Write(TestCentralConnection central) =>
        _peripheral.Sink.OnWriteCommand(central, _peripheral.AddedCharacteristic, new byte[] { 1 });

    private sealed class OtherState(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        private readonly Func<ValueTask> _onDispose = onDispose;

        public ValueTask DisposeAsync() => _onDispose();
    }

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
