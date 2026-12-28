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
    public async Task ALinkLostWhileNotificationsAreTurnedOn_EndsTheStreamWithTheDisconnect()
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
        Task enabling = characteristic.EnableNotificationsAsync(Token);
        PendingRequest enable = await driver.NextRequestAsync(Token);
        enable.Request.HandOffToken.Register(() =>
        {
            enable.Fail(new OperationCanceledException());
            // Long enough for the failure to reach the stream
            Thread.Sleep(100);
        });
        Task<byte[]> reading = stream.FirstAsync(Token).AsTask();

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        await Should.ThrowAsync<BleDisconnectedException>(enabling.WithWatchdog());
        await Should.ThrowAsync<BleDisconnectedException>(reading.WithWatchdog());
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
