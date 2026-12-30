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
    public async Task AnEndingPeripheral_EndsReadsAndStreams_WhileItsLinkGoesDown(Path path)
    {
        var driver = new TestCentralDriver();
        var owner = new TestAdapterDriver
        {
            Central = driver,
            Observer = new TestObserverDriver(),
            HoldDisposal = true,
        };
        BleAdapter adapter = await OpenAsync(owner);
        ConnectedPeripheral link = await adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: Token
        );
        TestConnectionDriver peer = await driver.Connection;
        var discovery = link.DiscoverServicesAsync(Token);
        (await peer.NextRequestAsync(Token)).Complete(BleUuid.FromUInt16(0x180F));
        var level = (await (await discovery).Single().DiscoverCharacteristicsAsync(Token)).Single();
        using NotificationStream<byte[]> stream = level.Subscribe();
        Task enable = level.EnableNotificationsAsync(Token);
        PendingRequest request = await peer.NextRequestAsync(Token);
        request.Send();
        request.Answer();
        await enable.WithWatchdog();
        await using var values = stream.GetAsyncEnumerator(Token);
        Task<bool> reading = values.MoveNextAsync().AsTask();
        Task current = level.ReadAsync(Token);
        (await peer.NextRequestAsync(Token)).Send();
        Task queued = link.DiscoverServicesAsync(Token);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.HoldDisconnect = hold;
        await ExerciseAsync(
            path,
            owner,
            adapter,
            hold,
            link.Disconnected,
            () => link.DisconnectAsync(Token),
            () => peer.DisconnectCount,
            () => adapter.Central.Connections.Count,
            () => peer.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost)),
            async () =>
            {
                await Should.ThrowAsync<BleDisconnectedException>(current.WithWatchdog());
                await Should.ThrowAsync<BleDisconnectedException>(queued.WithWatchdog());
                (await reading.WithWatchdog()).ShouldBeFalse();
                await Should.ThrowAsync<BleDisconnectedException>(link.DiscoverServicesAsync(Token));
                peer.DisposeCount.ShouldBe(0);
            }
        );
        peer.DisposeCount.ShouldBe(1);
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

    /// <summary> The handler looks without a pause, so it notices a token that is cancelled a moment later in nearly every round </summary>
    [Fact]
    public async Task AHandlerThatSeesItsCentralDisconnected_HasACancelledToken()
    {
        const int rounds = 20;
        var driver = new TestPeripheralDriver();
        await using BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = driver }
        );
        var entered = new SemaphoreSlim(0);
        var early = 0;
        var hasEnded = false;
        var service = new LocalGattServiceBuilder(0x180F);
        service.AddCharacteristic(0x2A19, GattProperty.Notify | GattProperty.Read, onRead: (central, ct) =>
        {
            entered.Release();
            hasEnded = central.Disconnected.SpinWithWatchdog();
            if (!ct.IsCancellationRequested)
                early++;
            return ValueTask.FromResult<byte[]>([]);
        });
        await adapter.Peripheral.AddServiceAsync(service, Token);

        for (var round = 0; round < rounds; round++)
        {
            TestCentralConnection peer = driver.ConnectSubscribed(1);
            Task read = driver.Sink.OnReadRequest(peer, driver.AddedCharacteristic);
            await entered.WaitAsync(Token);
            driver.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.RemoteRequest));
            await read.WithWatchdog();
            hasEnded.ShouldBeTrue("the handler did not see its central disconnected");
        }

        early.ShouldBe(0);
    }

    [Fact]
    public async Task ACentralBeingDisconnected_IsNotYieldedToANewLoop_AndItsRequestsAreRefused()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new TestPeripheralDriver { HoldDisconnect = hold };
        var owner = new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = driver };
        BleAdapter adapter = await OpenAsync(owner);
        var service = new LocalGattServiceBuilder(0x180F);
        service.AddCharacteristic(0x2A19, GattProperty.Notify | GattProperty.Write, onWrite: (_, _, _) =>
            ValueTask.FromResult(GattProtocolStatus.Success)
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        TestCentralConnection peer = driver.ConnectSubscribed(1);
        driver.ConnectSubscribed(2);
        IReadOnlyList<ConnectedCentral> centrals = adapter.Peripheral.ConnectedCentrals;
        Task disconnecting = centrals[0].DisconnectAsync(Token);
        try
        {
            await using var arrivals = adapter.Peripheral.WatchCentralsAsync(Token).GetAsyncEnumerator(Token);
            (await arrivals.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();

            arrivals.Current.ShouldBeSameAs(centrals[1]);
            adapter.Peripheral.ConnectedCentrals.ShouldBe(centrals);
            // Until then a request ends as cancelled
            await centrals[0].Released.WithWatchdog();
            GattException refusal = await Should.ThrowAsync<GattException>(
                driver.Sink.OnWriteRequest(peer, driver.AddedCharacteristic, new byte[] { 1 }).WithWatchdog()
            );
            refusal.AttStatus.ShouldBe(GattProtocolStatus.UnlikelyError);
        }
        finally
        {
            hold.TrySetResult();
            await disconnecting.WithWatchdog();
            await adapter.DisposeAsync().AsTask().WithWatchdog();
        }
    }

    [Fact]
    public async Task TheFirstReasonOfAnEnd_AlsoCountsForCallsAfterTheLinkWentDownForAnother()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new TestPeripheralDriver { HoldDisconnect = hold };
        var owner = new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = driver };
        BleAdapter adapter = await OpenAsync(owner);
        var service = new LocalGattServiceBuilder(0x180F);
        LocalGattCharacteristic level = service.AddCharacteristic(0x2A19, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        TestCentralConnection peer = driver.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        Task disconnecting = central.DisconnectAsync(Token);
        try
        {
            driver.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost));

            BleDisconnectedException ended = await Should.ThrowAsync<BleDisconnectedException>(
                level.NotifyAsync(central, new byte[] { 1 }, Token).AsTask()
            );
            ended.Info.Reason.ShouldBe(DisconnectReason.LocalRequest);
        }
        finally
        {
            hold.TrySetResult();
            await disconnecting.WithWatchdog();
            await adapter.DisposeAsync().AsTask().WithWatchdog();
        }
    }

    [Fact]
    public async Task ClosingTheAdapter_WaitsForACallbackThatOutlivesItsHandler()
    {
        var driver = new TestPeripheralDriver();
        var owner = new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = driver };
        BleAdapter adapter = await OpenAsync(owner);
        var service = new LocalGattServiceBuilder(0x180F);
        var joined = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        service.AddCharacteristic(0x2A19, GattProperty.Notify | GattProperty.Read, onRead: (_, ct) =>
        {
            registration = ct.Register(() =>
            {
                Task closing = adapter.DisposeAsync().AsTask();
                joined.SetResult(closing.Wait(TimeSpan.FromMilliseconds(500), CancellationToken.None));
            });
            return ValueTask.FromResult<byte[]>([]);
        });
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var peer = driver.ConnectSubscribed(1);
        await driver.Sink.OnReadRequest(peer, driver.AddedCharacteristic).WithWatchdog();
        driver.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost));
        (await joined.Task.WithWatchdog()).ShouldBeFalse();
        await registration.DisposeAsync();
        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    [Fact]
    public async Task ANotificationThePlatformAlreadyHas_OutlivesTheLink_AndClosingWaitsForIt()
    {
        var driver = new TestPeripheralDriver { IgnoresCancellation = true };
        var owner = new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = driver };
        BleAdapter adapter = await OpenAsync(owner);
        var service = new LocalGattServiceBuilder(0x180F);
        var level = service.AddCharacteristic(0x2A19, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var peer = driver.ConnectSubscribed(1);
        var link = adapter.Peripheral.ConnectedCentrals.Single();
        TaskCompletionSource release = driver.Hold(peer);
        Task notify = level.NotifyAsync(link, new byte[] { 1 }, Token).AsTask();
        try
        {
            await link.DisconnectAsync(Token).WithWatchdog();
            link.Disconnected.IsCompleted.ShouldBeTrue();
            notify.IsCompleted.ShouldBeFalse();
            Task closing = adapter.DisposeAsync().AsTask();
            closing.IsCompleted.ShouldBeFalse();
            owner.DisposeCount.ShouldBe(0);
        }
        finally
        {
            release.TrySetResult();
            await notify.WithWatchdog();
            await adapter.DisposeAsync().AsTask().WithWatchdog();
        }
        driver.Accepted.Count.ShouldBe(1);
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

    [Fact]
    public async Task ALostLink_IsDisconnectedAtOnce_ARequestedEndOnlyOnceTheDriverIsReleased()
    {
        foreach (bool loss in new[] { true, false })
        {
            var driver = new TestCentralDriver();
            var owner = new TestAdapterDriver { Central = driver, Observer = new TestObserverDriver() };
            await using BleAdapter adapter = await OpenAsync(owner);
            var link = await adapter.Central.ConnectAsync(
                BleAddress.NewRandomStaticAddress(),
                cancellationToken: Token
            );
            var peer = await driver.Connection;
            peer.HoldDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (loss)
                peer.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));
            Task ending = link.DisconnectAsync(Token);
            try
            {
                await Watchdog.UntilAsync(() => peer.DisposeCount == 1);
                link.Disconnected.IsCompleted.ShouldBe(loss);
                ending.IsCompleted.ShouldBeFalse();
                peer.DisconnectCount.ShouldBe(loss ? 0 : 1);
            }
            finally
            {
                peer.HoldDispose.TrySetResult();
                await ending.WithWatchdog();
            }
            (await link.Disconnected).Reason.ShouldBe(loss ? DisconnectReason.LinkLost : DisconnectReason.LocalRequest);
        }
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

    [Fact]
    public async Task ALinkWhoseDisconnectFailed_IsReleased_AlsoWhenTheLoggerThrows()
    {
        using var logs = new RecordingLoggerFactory(onLog: entry =>
        {
            if (string.Equals(entry.EventId.Name, "ConnectionCleanupFailed", StringComparison.Ordinal))
                throw new InvalidOperationException("cleanup logger threw");
        });
        var driver = new TestCentralDriver { FailingDisconnects = 1 };
        var owner = new TestAdapterDriver { Central = driver, Observer = new TestObserverDriver() };
        BleAdapter adapter = await OpenAsync(owner, logs);
        var link = await adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: Token);
        var peer = await driver.Connection;
        try
        {
            await adapter.DisposeAsync().AsTask().WithWatchdog();
        }
        catch (Exception e) when (e.ToString().Contains("cleanup logger threw", StringComparison.Ordinal)) { }
        (owner.DisposeCount, peer.DisposeCount, link.Disconnected.IsCompleted).ShouldBe((1, 1, true));
    }

    private static async Task<BleAdapter> OpenAsync(TestAdapterDriver driver, ILoggerFactory? logs = null)
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)), logs);
        return await (await manager.EnumerateAdaptersAsync(Token)).Single().OpenAsync(Token);
    }
}
