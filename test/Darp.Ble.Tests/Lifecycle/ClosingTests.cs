using Darp.Ble.Data;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Connections;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> Closing an adapter while code of the app runs in it, reacts to it or asks for it itself </summary>
public sealed class ClosingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

    private static async Task<BleAdapter> OpenAsync(TestAdapterDriver driver)
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
