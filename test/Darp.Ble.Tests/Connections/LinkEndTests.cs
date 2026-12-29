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

    /// <summary>
    /// The app sees the loss and calls again while the streams still end. The many streams make that take long enough;
    /// notifications are on, so the call needs no answer that would fail it
    /// </summary>
    [Fact]
    public async Task WhoeverSawALostLink_CannotStartARequestOnItAnyMore()
    {
        for (var round = 0; round < 10; round++)
        {
            var central = new TestCentralDriver();
            await using BleAdapter adapter = await OpenAsync(central);
            ConnectedPeripheral connection = await ConnectAsync(adapter);
            TestConnectionDriver driver = await central.Connection;
            RemoteGattCharacteristic characteristic = await DiscoverAsync(connection, driver);
            Task enabled = characteristic.EnableNotificationsAsync(Token);
            (await driver.NextRequestAsync(Token)).Complete();
            await enabled;
            NotificationStream<byte[]>[] streams =
            [
                .. Enumerable.Range(0, 2_000).Select(_ => characteristic.Subscribe()),
            ];
            Task later = EnableOnceLostAsync(connection, characteristic);

            driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

            (await Should.ThrowAsync<BleDisconnectedException>(later.WithWatchdog())).Info.Reason.ShouldBe(
                DisconnectReason.LinkLost
            );
            foreach (NotificationStream<byte[]> stream in streams)
                stream.Dispose();
        }
    }

    /// <summary> Neither comes first: whoever gets a failure of a lost link finds it disconnected, and the other way round </summary>
    [Fact]
    public async Task ALostLink_RefusesWritesAndIsDisconnected_AtTheSameMoment()
    {
        for (var round = 0; round < 300; round++)
        {
            var central = new TestCentralDriver();
            await using BleAdapter adapter = await OpenAsync(central);
            ConnectedPeripheral connection = await ConnectAsync(adapter);
            TestConnectionDriver driver = await central.Connection;
            driver.Characteristic.AcceptCommandsAtOnce = true;
            RemoteGattCharacteristic characteristic = await DiscoverAsync(connection, driver);
            Task losing = Task.Run(
                () => driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost)),
                Token
            );

            var isRefused = false;
            while (!isRefused)
            {
                Task write;
                bool isDisconnected;
                // The link ends under this lock, so nothing changes between the two looks
                lock (connection.Lifetime.Lock)
                {
                    write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask();
                    isDisconnected = connection.Disconnected.IsCompleted;
                }
                isRefused = write.IsFaulted;
                isDisconnected.ShouldBe(isRefused);
            }
            await losing.WithWatchdog();
        }
    }

    /// <summary>
    /// Completed a moment after the lock was left, a refused caller could still find it open. Whoever completes a task hands
    /// its continuations to their scheduler, so the scheduler sees whether the lock is held
    /// </summary>
    [Fact]
    public async Task ALostLink_IsDisconnectedUnderTheLockThatRefusesRequests()
    {
        var central = new TestCentralDriver();
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        var scheduler = new LockWatchingScheduler(connection.Lifetime.Lock);
        Task told = connection.Disconnected.ContinueWith(_ => { }, Token, TaskContinuationOptions.None, scheduler);

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        await told.WithWatchdog();
        scheduler.WasLockHeld.ShouldBeTrue();
    }

    /// <summary> With a lock of its own the queue could refuse a call before the app can see that the link is lost </summary>
    [Fact]
    public async Task WhetherACallIsAdmitted_IsDecidedUnderTheLockOfTheLink()
    {
        var central = new TestCentralDriver();
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        driver.Characteristic.AcceptCommandsAtOnce = true;
        RemoteGattCharacteristic characteristic = await DiscoverAsync(connection, driver);

        Task write;
        bool isDecided;
        lock (connection.Lifetime.Lock)
        {
            write = Task.Run(() => characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask(), Token);
#pragma warning disable xUnit1031 // The lock has to be held meanwhile
            isDecided = write.Wait(TimeSpan.FromMilliseconds(100), Token);
#pragma warning restore xUnit1031
        }

        isDecided.ShouldBeFalse();
        await write.WithWatchdog();
    }

    [Fact]
    public async Task ADisconnect_RefusesNewCallsAtOnce_WhileTheLinkIsStillUp()
    {
        var central = new TestCentralDriver { HoldDisconnect = new TaskCompletionSource() };
        BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        driver.Characteristic.AcceptCommandsAtOnce = true;
        RemoteGattCharacteristic characteristic = await DiscoverAsync(connection, driver);

        Task disconnecting = connection.DisconnectAsync(Token);
        Task write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask();

        (await Should.ThrowAsync<BleDisconnectedException>(write)).Info.Reason.ShouldBe(DisconnectReason.LocalRequest);
        connection.Disconnected.IsCompleted.ShouldBeFalse();
        central.HoldDisconnect.SetResult();
        await disconnecting.WithWatchdog();
        // Not in a using: an adapter whose connection does not end would hide the failure behind its own wait
        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    private static async Task EnableOnceLostAsync(
        ConnectedPeripheral connection,
        RemoteGattCharacteristic characteristic
    )
    {
        await connection.Disconnected.ConfigureAwait(false);
        await characteristic.EnableNotificationsAsync(Token);
    }

    [Fact]
    public async Task ALinkLostWhileNotificationsAreTurnedOnAgain_EndsTheStreamWithTheDisconnect()
    {
        var central = new TestCentralDriver();
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        RemoteGattCharacteristic characteristic = await DiscoverAsync(connection, driver);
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

    private static async Task<RemoteGattCharacteristic> DiscoverAsync(
        ConnectedPeripheral connection,
        TestConnectionDriver driver
    )
    {
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        (await driver.NextRequestAsync(Token)).Complete(BleUuid.FromUInt16(0x180F));
        return (await (await discovery).Single().DiscoverCharacteristicsAsync(Token)).Single();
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

    /// <summary> Notes whether the thread that hands it a task holds the lock </summary>
    private sealed class LockWatchingScheduler(Lock watched) : TaskScheduler
    {
        private readonly Lock _watched = watched;

        public bool WasLockHeld { get; private set; }

        protected override void QueueTask(Task task)
        {
            WasLockHeld = _watched.IsHeldByCurrentThread;
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }
}
