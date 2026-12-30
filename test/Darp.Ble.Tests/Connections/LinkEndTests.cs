using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> What ends together with a link to a peripheral, and in which order </summary>
public sealed class LinkEndTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task AnAnswerThatComesWithTheAttTimeout_IsTooLate_AndNothingFollowsIt()
    {
        var central = new TestCentralDriver();
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        Task<IReadOnlyList<RemoteGattService>> first = connection.DiscoverServicesAsync(Token);
        Task<IReadOnlyList<RemoteGattService>> second = connection.DiscoverServicesAsync(Token);
        PendingRequest timingOut = await driver.NextRequestAsync(Token);
        timingOut.Send();
        // Holds the connection's lock, so its end cannot go on once the timeout decided on it
        using var release = new ManualResetEventSlim();
        var isHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holding = Task.Run(() => connection.GetOrAddHelper(driver.Characteristic, () =>
                {
                    isHeld.SetResult();
                    release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
                    return new object();
                }), Token);
        await isHeld.Task.WithWatchdog();
        Task timeout = Task.Run(() => _time.Advance(TimeSpan.FromSeconds(30)), Token);
        // Long enough for the timeout to get to the lock, then for the answer to reach whoever waits for it
        await Task.Delay(100, Token);
        timingOut.Answer();
        await Task.Delay(100, Token);
        release.Set();

        await Should.ThrowAsync<BleDisconnectedException>(first.WithWatchdog());
        await Should.ThrowAsync<BleDisconnectedException>(second.WithWatchdog());
        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.AttTimeout);
        driver.HandedOverCount.ShouldBe(1);
        await Task.WhenAll(holding, timeout).WithWatchdog();
    }

    [Fact]
    public async Task ALinkLostWhileNotificationsAreTurnedOnAgain_EndsTheStreamWithTheDisconnect()
    {
        var central = new TestCentralDriver();
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        (await driver.NextRequestAsync(Token)).Complete(BleUuid.FromUInt16(0x180F));
        RemoteGattCharacteristic characteristic = (
            await (await discovery).Single().DiscoverCharacteristicsAsync(Token)
        ).Single();
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        Task enabled = characteristic.EnableNotificationsAsync(Token);
        (await driver.NextRequestAsync(Token)).Complete();
        await enabled;
        Task<byte[]> reading = stream.FirstAsync(Token).AsTask();
        driver.Characteristic.NotificationsMayBeOff = true;
        Task enabling = characteristic.EnableNotificationsAsync(Token);
        PendingRequest enable = await driver.NextRequestAsync(Token);
        enable.Request.HandOffToken.Register(() =>
        {
            enable.Fail(new BleException("The link is gone"));
            // Long enough for the failure to reach the stream
            Thread.Sleep(100);
        });

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        await Should.ThrowAsync<BleDisconnectedException>(enabling.WithWatchdog());
        await Should.ThrowAsync<BleDisconnectedException>(reading.WithWatchdog());
    }

    /// <summary> Whoever sees its request fail finds the driver still whole </summary>
    [Fact]
    public async Task ADisconnect_StopsTheRequests_BeforeTheDriverTakesTheLinkDown()
    {
        var central = new TestCentralDriver();
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        Task running = connection.DiscoverServicesAsync(Token);
        PendingRequest request = await driver.NextRequestAsync(Token);
        var disconnects = 0;
        request.Request.HandOffToken.Register(() =>
        {
            // Long enough for a disconnect that does not wait
            Thread.Sleep(100);
            disconnects = driver.DisconnectCount;
        });

        await connection.DisconnectAsync(Token).WithWatchdog();

        disconnects.ShouldBe(0);
        driver.DisconnectCount.ShouldBe(1);
        await Should.ThrowAsync<BleDisconnectedException>(running.WithWatchdog());
    }

    /// <summary> Closing found no connection yet, so the attempt to connect ends it before it returns </summary>
    [Fact]
    public async Task ALinkThatComesUpWhileTheAdapterCloses_IsTakenDownAndReleased()
    {
        using var hold = new ManualResetEventSlim();
        var central = new TestCentralDriver { OnConnected = () => hold.Wait(Token) };
        BleAdapter adapter = await OpenAsync(central);
        Task<ConnectedPeripheral> connecting = Task.Run(() => ConnectAsync(adapter), Token);
        TestConnectionDriver driver = await central.Connection.WithWatchdog();
        // Runs up to the wait for the attempt before it returns
        Task closing = adapter.DisposeAsync().AsTask();
        hold.Set();

        await closing.WithWatchdog();

        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
        (driver.DisconnectCount, driver.DisposeCount).ShouldBe((1, 1));
    }

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter) =>
        adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: Token);

    private async Task<BleAdapter> OpenAsync(TestCentralDriver central)
    {
        var driver = new TestAdapterDriver { Observer = new TestObserverDriver(), Central = central };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), timeProvider: _time);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
