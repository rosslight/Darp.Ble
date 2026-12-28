using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> A central turns notifications off while some still wait for the backend </summary>
public sealed class UnsubscribeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly TestPeripheralDriver _driver = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValuesThatWait_AreDroppedQuietly_AlsoWhenNotificationsAreOnAgainAtOnce(bool canBeCancelled)
    {
        await using BleAdapter adapter = await OpenAsync();
        LocalGattCharacteristic level = await HostAsync(adapter);
        TestCentralConnection connection = _driver.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        TaskCompletionSource hold = _driver.Hold(connection);
        using var caller = new CancellationTokenSource();
        CancellationToken token = canBeCancelled ? caller.Token : CancellationToken.None;

        // The first one waits in the backend, the others for their turn
        Task[] old = [NotifyAsync(1), NotifyAsync(2), NotifyAsync(3)];
        Subscribe(connection, enabled: false);
        Task whileOff = NotifyAsync(4);
        Subscribe(connection, enabled: true);
        Task renewed = NotifyAsync(5);
        await Task.WhenAll([.. old, whileOff]).WithWatchdog();
        hold.SetResult();
        await renewed.WithWatchdog();

        _driver.Accepted.ShouldHaveSingleItem().Value.ShouldBe([5]);

        Task NotifyAsync(byte value) => level.NotifyAsync(central, new[] { value }, token).AsTask();
    }

    [Fact]
    public async Task AppCodeThatBlocksAfterADroppedValue_DoesNotHoldTheBackendsThreadBack()
    {
        await using BleAdapter adapter = await OpenAsync();
        LocalGattCharacteristic level = await HostAsync(adapter);
        TestCentralConnection connection = _driver.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        _driver.Hold(connection);
        using var finish = new ManualResetEventSlim();
        // The second one waits for the first
        Task blocking = Task.WhenAll(NotifyAndBlockAsync(), NotifyAndBlockAsync());

        try
        {
            await Task.Run(() => Subscribe(connection, enabled: false), Token).WithWatchdog();
        }
        finally
        {
            finish.Set();
        }

        await blocking.WithWatchdog();

        async Task NotifyAndBlockAsync()
        {
            await level.NotifyAsync(central, new byte[] { 1 }, Token).ConfigureAwait(false);
            finish.Wait(CancellationToken.None);
        }
    }

    private void Subscribe(TestCentralConnection connection, bool enabled) =>
        _driver.Sink.OnSubscriptionChanged(connection, _driver.AddedCharacteristic, enabled);

    private static async Task<LocalGattCharacteristic> HostAsync(BleAdapter adapter)
    {
        var service = new LocalGattServiceBuilder(0x180F);
        LocalGattCharacteristic level = service.AddCharacteristic(0x2A19, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return level;
    }

    private async Task<BleAdapter> OpenAsync()
    {
        var driver = new TestAdapterDriver
        {
            Broadcaster = new Advertising.TestBroadcasterDriver(),
            Peripheral = _driver,
        };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
