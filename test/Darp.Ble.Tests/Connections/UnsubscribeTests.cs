using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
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
        TaskCompletionSource hold = _driver.Hold(connection);
        using var finish = new ManualResetEventSlim();
        // The second one waits for the first
        Task blocking = Task.WhenAll(NotifyAndBlockAsync(), NotifyAndBlockAsync());

        try
        {
            await Task.Run(() => Subscribe(connection, enabled: false), Token).WithWatchdog();
            finish.Set();
            await blocking.WithWatchdog();
        }
        finally
        {
            finish.Set();
            // A value that was not dropped would keep the adapter from closing
            hold.SetResult();
        }

        async Task NotifyAndBlockAsync()
        {
            await level.NotifyAsync(central, new byte[] { 1 }, Token).ConfigureAwait(false);
            finish.Wait(CancellationToken.None);
        }
    }

    /// <summary> The end of a connection cancels its notifications on another thread, maybe only after the write is answered </summary>
    [Fact]
    public async Task AValueThatWaits_IsCancelledWhenNotificationsGoOff_AlsoWhileTheConnectionEnds()
    {
        await using BleAdapter adapter = await OpenAsync();
        var service = new LocalGattServiceBuilder(0x180F);
        LocalGattCharacteristic first = service.AddCharacteristic(0x2A19, GattProperty.Notify);
        LocalGattCharacteristic second = service.AddCharacteristic(0x2A1B, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var connection = new TestCentralConnection(new BleAddress(BleAddressType.Public, (UInt48)1));
        _driver.Sink.OnCentralConnected(connection);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        GattCharacteristicDefinition[] added = [.. _driver.Added.ShouldNotBeNull().Characteristics];
        _driver.Sink.OnSubscriptionChanged(connection, added[0], enabled: true);
        _driver.Sink.OnSubscriptionChanged(connection, added[1], enabled: true);
        _driver.Hold(connection);
        // The end of the connection cancels the value the driver has first, which holds the end up
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _driver.OnNotify = (_, token) =>
        {
            // The other value gets to the driver once this one is cancelled, and is not held up
            _driver.OnNotify = null;
            token.Register(() =>
            {
                held.SetResult();
                release.Wait(CancellationToken.None);
            });
        };
        Task withTheDriver = second.NotifyAsync(central, new byte[] { 2 }, CancellationToken.None).AsTask();
        Task waiting = first.NotifyAsync(central, new byte[] { 1 }, CancellationToken.None).AsTask();

        Task disconnecting = central.DisconnectAsync(Token);
        bool hadEnded;
        try
        {
            await held.Task.WithWatchdog();
            // Otherwise the end got to it first, and what follows proves nothing
            hadEnded = waiting.IsCompleted;
            _driver.Sink.OnSubscriptionChanged(connection, added[0], enabled: false);
            await Should.ThrowAsync<BleDisconnectedException>(waiting.WithWatchdog());
        }
        finally
        {
            release.Set();
        }

        hadEnded.ShouldBeFalse();
        await disconnecting.WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(withTheDriver.WithWatchdog());
        _driver.Accepted.ShouldBeEmpty();
    }

    [Fact]
    public async Task NotifyAllAsync_SkipsACentralThatTurnsThemOffAndOn_BeforeItsTurn()
    {
        await using BleAdapter adapter = await OpenAsync();
        LocalGattCharacteristic level = await HostAsync(adapter);
        TestCentralConnection[] connections = [_driver.ConnectSubscribed(1), _driver.ConnectSubscribed(2)];
        _driver.OnNotify = (central, _) =>
        {
            // While the first one gets its value
            _driver.OnNotify = null;
            TestCentralConnection other = connections.Single(connection => !ReferenceEquals(connection, central));
            Subscribe(other, enabled: false);
            Subscribe(other, enabled: true);
        };

        await level.NotifyAllAsync(new byte[] { 1 }, Token);
        int acceptedOld = _driver.Accepted.Count;
        await level.NotifyAllAsync(new byte[] { 2 }, Token);

        acceptedOld.ShouldBe(1);
        _driver.Accepted.Count.ShouldBe(3);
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
