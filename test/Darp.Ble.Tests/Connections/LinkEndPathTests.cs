using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> What a link ends in both roles, on every way it can end, and what may outlive it </summary>
public sealed class LinkEndPathTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public enum Path
    {
        Accept,
        Loss,
        Close,
    }

    [Theory]
    [InlineData(Path.Accept)]
    [InlineData(Path.Loss)]
    [InlineData(Path.Close)]
    public async Task AnEndingCentral_EndsHandlersAndNotifications_WhileItsLinkGoesDown(Path path)
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new TestPeripheralDriver { HoldDisconnect = hold };
        var owner = new TestAdapterDriver
        {
            Broadcaster = new TestBroadcasterDriver(),
            Peripheral = driver,
            HoldDisposal = true,
        };
        BleAdapter adapter = await OpenAsync(owner);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new LocalGattServiceBuilder(0x180F);
        var level = service.AddCharacteristic(0x2A19, GattProperty.Notify | GattProperty.Read, onRead: async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        });
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var peer = driver.ConnectSubscribed(1);
        var link = adapter.Peripheral.ConnectedCentrals.Single();
        await using var arrivals = adapter.Peripheral.WatchCentralsAsync(Token).GetAsyncEnumerator(Token);
        (await arrivals.MoveNextAsync()).ShouldBeTrue();
        Task<bool> next = arrivals.MoveNextAsync().AsTask();
        Task read = driver.Sink.OnReadRequest(peer, driver.AddedCharacteristic);
        await entered.Task.WithWatchdog();
        driver.Hold(peer);
        Task notify = level.NotifyAsync(link, new byte[] { 1 }, Token).AsTask();
        Task queued = level.NotifyAsync(link, new byte[] { 2 }, Token).AsTask();
        await ExerciseAsync(
            path,
            owner,
            adapter,
            hold,
            link.Disconnected,
            () => link.DisconnectAsync(Token),
            () => driver.DisconnectCount,
            () => adapter.Peripheral.ConnectedCentrals.Count,
            () => driver.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost)),
            async () =>
            {
                await Should.ThrowAsync<OperationCanceledException>(read.WithWatchdog());
                await Should.ThrowAsync<BleDisconnectedException>(notify.WithWatchdog());
                await Should.ThrowAsync<BleDisconnectedException>(queued.WithWatchdog());
                await Should.ThrowAsync<BleDisconnectedException>(
                    level.NotifyAsync(link, new byte[] { 3 }, Token).AsTask()
                );
                driver.Accepted.ShouldBeEmpty();
                next.IsCompleted.ShouldBeFalse();
            }
        );
        (await next.WithWatchdog()).ShouldBeFalse();
    }

    /// <summary> As on Windows, where a request that started is never cancelled </summary>
    [Fact]
    public async Task ARequestThePlatformAlreadyHas_HoldsUpDisconnectingAndClosing_UntilItEnds()
    {
        var central = new TestCentralDriver();
        var owner = new TestAdapterDriver { Central = central, Observer = new TestObserverDriver() };
        BleAdapter adapter = await OpenAsync(owner);
        ConnectedPeripheral link = await adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: Token
        );
        TestConnectionDriver driver = await central.Connection;
        driver.KeepsRunning = true;
        Task running = link.DiscoverServicesAsync(Token);
        PendingRequest request = await driver.NextRequestAsync(Token);
        request.Send();

        Task closing = adapter.DisposeAsync().AsTask();
        await Watchdog.UntilAsync(() => driver.DisposeCount == 1);
        link.Disconnected.IsCompleted.ShouldBeFalse();
        closing.IsCompleted.ShouldBeFalse();
        request.Answer();

        // The answer comes too late to count
        await Should.ThrowAsync<BleDisconnectedException>(running.WithWatchdog());
        await closing.WithWatchdog();
        link.Disconnected.IsCompleted.ShouldBeTrue();
        owner.DisposeCount.ShouldBe(1);
    }

    private static async Task ExerciseAsync(
        Path path,
        TestAdapterDriver owner,
        BleAdapter adapter,
        TaskCompletionSource hold,
        Task<DisconnectInfo> down,
        Func<Task> disconnect,
        Func<int> attempts,
        Func<int> count,
        Action reportLoss,
        Func<Task> checkWork
    )
    {
        try
        {
            Task attempt = disconnect();
            await Watchdog.UntilAsync(() => attempts() == 1);
            await checkWork();
            Task? closing = path == Path.Close ? adapter.DisposeAsync().AsTask() : null;
            if (path == Path.Loss)
                reportLoss();
            down.IsCompleted.ShouldBeFalse();
            attempt.IsCompleted.ShouldBeFalse();
            count().ShouldBe(1);
            hold.SetResult();
            await attempt.WithWatchdog();
            (await down.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
            attempts().ShouldBe(1);
            count().ShouldBe(0);
            if (closing is not null)
                closing.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            hold.TrySetResult();
            owner.CompleteDisposal();
            await adapter.DisposeAsync().AsTask().WithWatchdog();
        }
    }

    private static async Task<BleAdapter> OpenAsync(TestAdapterDriver driver, ILoggerFactory? logs = null)
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), logs);
        return await (await manager.EnumerateAdaptersAsync(Token)).Single().OpenAsync(Token);
    }
}
