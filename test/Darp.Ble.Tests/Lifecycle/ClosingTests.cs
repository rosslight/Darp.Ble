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
