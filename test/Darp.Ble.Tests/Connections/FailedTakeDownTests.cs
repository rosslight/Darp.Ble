using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> Connections whose link the backend cannot take down at first, in both roles </summary>
public sealed class FailedTakeDownTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The role of the adapter in the connection </summary>
    public enum Role
    {
        Central,
        Peripheral,
    }

    [Theory]
    [InlineData(Role.Central)]
    [InlineData(Role.Peripheral)]
    public async Task DisconnectingAgain_TriesAgainUntilTheLinkIsDown(Role role)
    {
        await using Link link = await ConnectAsync(role, failures: 2);
        BleException first = await Should.ThrowAsync<BleException>(link.DisconnectAsync().WithWatchdog());
        BleException second = await Should.ThrowAsync<BleException>(link.DisconnectAsync().WithWatchdog());

        await link.DisconnectAsync().WithWatchdog();

        // Trying again can succeed
        first.IsTransient.ShouldBeTrue();
        second.ShouldNotBeSameAs(first);
        link.Attempts().ShouldBe(3);
        await link.DisconnectAsync().WithWatchdog();
        await link.Adapter.DisposeAsync().AsTask().WithWatchdog();
        link.Attempts().ShouldBe(3);
    }

    [Theory]
    [InlineData(Role.Central)]
    [InlineData(Role.Peripheral)]
    public async Task ClosingTheAdapter_TriesOneLastTime(Role role)
    {
        await using Link link = await ConnectAsync(role, failures: 5);
        await Should.ThrowAsync<BleException>(link.DisconnectAsync().WithWatchdog());

        await link.Adapter.DisposeAsync().AsTask().WithWatchdog();

        link.Attempts().ShouldBe(2);
        // The driver is gone with the adapter, so there is no other try
        BleException givenUp = await Should.ThrowAsync<BleException>(link.DisconnectAsync().WithWatchdog());
        givenUp.IsTransient.ShouldBeFalse();
        link.ReportDown();
        await link.DisconnectAsync().WithWatchdog();
        link.Attempts().ShouldBe(2);
    }

    /// <summary> The driver reports the end while an attempt still runs, which then fails, or after it failed </summary>
    [Theory]
    // Disposing the driver of a peripheral once more releases what is left
    [InlineData(Role.Central, false, 2)]
    [InlineData(Role.Central, true, 1)]
    [InlineData(Role.Peripheral, false, 1)]
    [InlineData(Role.Peripheral, true, 1)]
    public async Task ALinkThatGoesDownByItself_LeavesNothingToDo(Role role, bool isWhileDisconnecting, int attempts)
    {
        var hold = new TaskCompletionSource();
        await using Link link = await ConnectAsync(role, failures: 1, hold);
        Task disconnecting = link.DisconnectAsync();
        await Watchdog.UntilAsync(() => link.Attempts() == 1);
        if (isWhileDisconnecting)
        {
            link.ReportDown();
            hold.SetResult();
            await disconnecting.WithWatchdog();
        }
        else
        {
            hold.SetResult();
            await Should.ThrowAsync<BleException>(disconnecting.WithWatchdog());
            link.ReportDown();
        }

        await link.DisconnectAsync().WithWatchdog();

        link.Attempts().ShouldBe(attempts);
        await link.Adapter.DisposeAsync().AsTask().WithWatchdog();
        link.Attempts().ShouldBe(attempts);
        // What it ended with for the app stays
        (await link.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    [Fact]
    public async Task DisposingAConnection_NeverThrows_AndTriesAgain()
    {
        var central = new TestCentralDriver { FailingDisposals = 2 };
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;

        await connection.DisposeAsync().AsTask().WithWatchdog();
        await connection.DisposeAsync().AsTask().WithWatchdog();
        await connection.DisposeAsync().AsTask().WithWatchdog();
        await connection.DisposeAsync().AsTask().WithWatchdog();

        driver.DisposeCount.ShouldBe(3);
    }

    [Fact]
    public async Task AConnectionWhoseLinkStaysUp_StaysEndedForTheApp()
    {
        var central = new TestCentralDriver { FailingDisposals = 1 };
        await using BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        Task discovering = connection.DiscoverServicesAsync(Token);
        await (await central.Connection).NextRequestAsync(Token);

        await Should.ThrowAsync<BleException>(connection.DisconnectAsync(Token).WithWatchdog());

        await Should.ThrowAsync<BleDisconnectedException>(discovering.WithWatchdog());
        connection.Disconnected.IsCompleted.ShouldBeTrue();
        adapter.Central.Connections.ShouldBeEmpty();
        await connection.DisconnectAsync(Token).WithWatchdog();
        await Should.ThrowAsync<BleDisconnectedException>(connection.DiscoverServicesAsync(Token).WithWatchdog());
    }

    [Fact]
    public async Task ACentralWhoseLinkStaysUp_StaysEndedForTheApp()
    {
        var peripheral = new TestPeripheralDriver { FailingDisconnects = 1 };
        await using BleAdapter adapter = await HostAsync(peripheral);
        TestCentralConnection connection = peripheral.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task released = central.WatchRelease();

        await Should.ThrowAsync<BleException>(central.DisconnectAsync(Token).WithWatchdog());
        await released.WithWatchdog();

        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        // Its requests get an answer instead of running into the ATT timeout
        GattException refused = await Should.ThrowAsync<GattException>(
            peripheral.Sink.OnWriteRequest(connection, peripheral.AddedCharacteristic, new byte[] { 1 }).WithWatchdog()
        );
        refused.AttStatus.ShouldBe(GattProtocolStatus.UnlikelyError);
        await central.DisconnectAsync(Token).WithWatchdog();
    }

    /// <summary> E.g. a handler that reacts to the end of its central while the core still ends the connection </summary>
    [Fact]
    public async Task DisconnectingACentralWhileItsLostLinkIsReported_DoesNotAskTheDriver()
    {
        var peripheral = new TestPeripheralDriver { FailingDisconnects = 1 };
        var time = new CallbackTimeProvider();
        await using BleAdapter adapter = await HostAsync(peripheral, time);
        TestCentralConnection peer = peripheral.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task? disconnecting = null;
        // The core starts its timer for slow handlers in the middle of ending the connection
        time.OnCreateTimer = () => disconnecting ??= central.DisconnectAsync(Token);

        peripheral.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost));

        await disconnecting.ShouldNotBeNull().WithWatchdog();
        peripheral.DisconnectCount.ShouldBe(0);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
    }

    /// <summary> Nobody got the connection, so only closing the adapter can end its link </summary>
    [Fact]
    public async Task ClosingTheAdapter_TriesOnceMoreToEndTheLinkOfACancelledConnect()
    {
        using var cancel = new CancellationTokenSource();
        var central = new TestCentralDriver { FailingDisposals = 1, OnConnected = cancel.Cancel };
        await using BleAdapter adapter = await OpenAsync(central);
        Exception? cancelled = await Record.ExceptionAsync(() =>
            adapter
                .Central.ConnectAsync(new BleAddress(BleAddressType.Public, (UInt48)1), cancellationToken: cancel.Token)
                .WithWatchdog()
        );
        cancelled.ShouldBeAssignableTo<OperationCanceledException>();
        // There is no connection the app could disconnect again
        cancelled?.InnerException.ShouldBeOfType<BleException>().IsTransient.ShouldBeFalse();
        adapter.Central.Connections.ShouldBeEmpty();

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await central.Connection).DisposeCount.ShouldBe(2);
    }

    /// <summary> The disconnect that failed ran while the adapter closed, so it was the last one </summary>
    [Fact]
    public async Task ALinkThatStaysUpWhileTheAdapterCloses_IsNotTouchedAfterwards()
    {
        using var cancel = new CancellationTokenSource();
        var hold = new TaskCompletionSource();
        var central = new TestCentralDriver
        {
            FailingDisposals = 1,
            HoldDispose = hold,
            OnConnected = cancel.Cancel,
        };
        BleAdapter adapter = await OpenAsync(central);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            new BleAddress(BleAddressType.Public, (UInt48)1),
            cancellationToken: cancel.Token
        );
        TestConnectionDriver driver = await central.Connection;
        await Watchdog.UntilAsync(() => driver.DisposeCount == 1);
        Task closing = adapter.DisposeAsync().AsTask();
        hold.SetResult();
        await Should.ThrowAsync<OperationCanceledException>(connecting.WithWatchdog());
        await closing.WithWatchdog();

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        // Another disposal would start on another thread
        await Task.Delay(50, Token);
        driver.DisposeCount.ShouldBe(1);
    }

    /// <summary> Closing waits for another link meanwhile, so the disconnect that failed ran while the adapter closed </summary>
    [Fact]
    public async Task ACentralThatConnectsWhileTheAdapterClosesAndStaysUp_IsNotTouchedAfterwards()
    {
        var hold = new TaskCompletionSource();
        var central = new TestCentralDriver { HoldDispose = hold };
        var holdLate = new TaskCompletionSource();
        var peripheral = new TestPeripheralDriver { FailingDisconnects = 5, HoldDisconnect = holdLate };
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver
            {
                Observer = new TestObserverDriver(),
                Central = central,
                Broadcaster = new TestBroadcasterDriver(),
                Peripheral = peripheral,
            }
        );
        await ConnectAsync(adapter);
        Task closing = adapter.DisposeAsync().AsTask();
        var peer = new TestCentralConnection(new BleAddress(BleAddressType.Public, (UInt48)2));
        peripheral.Sink.OnCentralConnected(peer);
        // The app sees it until the attempt to take its link down is over
        ConnectedCentral late = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        holdLate.SetResult();
        await late.Disconnected.WithWatchdog();
        hold.SetResult();
        await closing.WithWatchdog();

        BleException givenUp = await Should.ThrowAsync<BleException>(late.DisconnectAsync(Token).WithWatchdog());

        givenUp.IsTransient.ShouldBeFalse();
        peripheral.DisconnectCount.ShouldBe(1);
    }

    /// <summary> Closing is still busy with the connect it cancelled when the disconnect fails </summary>
    [Fact]
    public async Task ADisconnectThatFailsBeforeClosingGetsToItsPeripheral_IsNotRepeated()
    {
        var central = new TestCentralDriver { FailingDisposals = 5 };
        BleAdapter adapter = await OpenAsync(central);
        ConnectedPeripheral connection = await ConnectAsync(adapter);
        TestConnectionDriver driver = await central.Connection;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.HoldDispose = hold;
        central.HoldConnect = new TaskCompletionSource();
        Task connecting = ConnectAsync(adapter);
        await Watchdog.UntilAsync(() => central.ConnectCount == 2);
        Task disconnecting = connection.DisconnectAsync(Token);
        await Watchdog.UntilAsync(() => driver.DisposeCount == 1);
        var failedBefore = false;
        central.OnConnectCancelled = () =>
        {
            hold.SetResult();
            failedBefore = ((IAsyncResult)disconnecting).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        };

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        failedBefore.ShouldBeTrue();
        BleException givenUp = await Should.ThrowAsync<BleException>(disconnecting.WithWatchdog());
        givenUp.IsTransient.ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
        driver.DisposeCount.ShouldBe(1);
    }

    /// <summary> Closing is still busy with another central when the disconnect fails </summary>
    [Fact]
    public async Task ADisconnectThatFailsBeforeClosingGetsToItsCentral_IsNotRepeated()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peripheral = new TestPeripheralDriver { FailingDisconnects = 5, HoldDisconnect = hold };
        var time = new CallbackTimeProvider();
        BleAdapter adapter = await HostAsync(peripheral, time);
        peripheral.ConnectSubscribed(1);
        peripheral.ConnectSubscribed(2);
        // Closing gets to the first one before
        ConnectedCentral second = adapter.Peripheral.ConnectedCentrals[1];
        Task disconnecting = second.DisconnectAsync(Token);
        await Watchdog.UntilAsync(() => peripheral.DisconnectCount == 1);
        var failedBefore = false;
        time.OnCreateTimer = () =>
        {
            hold.TrySetResult();
            failedBefore = ((IAsyncResult)disconnecting).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        };

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        failedBefore.ShouldBeTrue();
        BleException givenUp = await Should.ThrowAsync<BleException>(disconnecting.WithWatchdog());
        givenUp.IsTransient.ShouldBeFalse();
        // Once for each central
        peripheral.DisconnectCount.ShouldBe(2);
    }

    /// <summary> Calls at the same time share one attempt, also when the second comes while the first still ends the connection </summary>
    [Fact]
    public async Task DisconnectingACentralWhileAnotherCallEndsIt_SharesItsAttempt()
    {
        var peripheral = new TestPeripheralDriver { FailingDisconnects = 1 };
        var time = new CallbackTimeProvider();
        await using BleAdapter adapter = await HostAsync(peripheral, time);
        peripheral.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task? second = null;
        int early = 0;
        time.OnCreateTimer = () =>
        {
            if (second is not null)
                return;
            second = central.DisconnectAsync(Token);
            // Long enough for an attempt that does not wait for the first call to fail
            Thread.Sleep(100);
            early = peripheral.DisconnectCount;
        };

        await Should.ThrowAsync<BleException>(central.DisconnectAsync(Token).WithWatchdog());

        await Should.ThrowAsync<BleException>(second.ShouldNotBeNull().WithWatchdog());
        // The link goes down only after the first call cancelled what runs on it
        early.ShouldBe(0);
        peripheral.DisconnectCount.ShouldBe(1);
    }

    /// <summary> The first attempt failed, but the first call has not returned yet: the app's logger still runs </summary>
    [Fact]
    public async Task DisconnectingACentralBeforeTheFirstCallReturned_SharesItsAttempt()
    {
        var peripheral = new TestPeripheralDriver { FailingDisconnects = 1 };
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var loggerFactory = new RecordingLoggerFactory(onLog: entry =>
        {
            if (!string.Equals(entry.EventId.Name, "CentralDisconnected", StringComparison.Ordinal))
                return;
            ending.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
        });
        await using BleAdapter adapter = await HostAsync(peripheral, loggerFactory: loggerFactory);
        peripheral.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        Task first = central.DisconnectAsync(Token);
        await ending.Task.WithWatchdog();

        Task second = central.DisconnectAsync(Token);
        release.Set();

        await Should.ThrowAsync<BleException>(first.WithWatchdog());
        await Should.ThrowAsync<BleException>(second.WithWatchdog());
        peripheral.DisconnectCount.ShouldBe(1);
        await central.DisconnectAsync(Token).WithWatchdog();
        peripheral.DisconnectCount.ShouldBe(2);
    }

    /// <summary>
    /// The timeout ends the connection before connecting fails, and both take its link down. Whether the first attempt is
    /// over by then depends on the thread pool, so many connections go through it and each has to end right
    /// </summary>
    [Fact]
    public async Task ConnectingThatFailsWithTheAttTimeout_AsksOnlyOnceToEndTheLink_UntilTheAdapterCloses()
    {
        const int count = 200;
        var time = new FakeTimeProvider();
        var central = new TestCentralDriver { FailingDisposals = 1, IsMtuUnanswered = true };
        await using BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Observer = new TestObserverDriver(), Central = central },
            time
        );
        for (var i = 0; i < count; i++)
        {
            Task connecting = ConnectAsync(adapter);
            TestConnectionDriver driver = await central.NextConnectionAsync(Token).AsTask().WithWatchdog();
            (await driver.NextRequestAsync(Token).AsTask().WithWatchdog()).Send();
            time.Advance(TimeSpan.FromSeconds(30));
            await Should.ThrowAsync<BleConnectException>(connecting.WithWatchdog());
        }

        int[] whileOpen = [.. central.Connections.Select(connection => connection.DisposeCount)];
        await adapter.DisposeAsync().AsTask().WithWatchdog();

        whileOpen.ShouldBe(Enumerable.Repeat(1, count));
        central.Connections.Select(connection => connection.DisposeCount).ShouldBe(Enumerable.Repeat(2, count));
    }

    /// <summary> Opens an adapter that is connected in the given role to a peer whose link stays up at first </summary>
    private static async Task<Link> ConnectAsync(Role role, int failures, TaskCompletionSource? hold = null)
    {
        if (role is Role.Central)
        {
            var central = new TestCentralDriver { FailingDisposals = failures };
            BleAdapter adapter = await OpenAsync(central);
            ConnectedPeripheral connection = await ConnectAsync(adapter);
            TestConnectionDriver driver = await central.Connection;
            driver.HoldDispose = hold;
            return new Link(
                adapter,
                () => connection.DisconnectAsync(Token),
                connection.Disconnected,
                () => driver.DisposeCount,
                () => driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost))
            );
        }
        var peripheral = new TestPeripheralDriver { FailingDisconnects = failures, HoldDisconnect = hold };
        BleAdapter host = await HostAsync(peripheral);
        TestCentralConnection peer = peripheral.ConnectSubscribed(1);
        ConnectedCentral connected = host.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        return new Link(
            host,
            () => connected.DisconnectAsync(Token),
            connected.Disconnected,
            () => peripheral.DisconnectCount,
            () => peripheral.Sink.OnCentralDisconnected(peer, new DisconnectInfo(DisconnectReason.LinkLost))
        );
    }

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter) =>
        adapter.Central.ConnectAsync(new BleAddress(BleAddressType.Public, (UInt48)1), cancellationToken: Token);

    private static async Task<BleAdapter> HostAsync(
        TestPeripheralDriver peripheral,
        TimeProvider? time = null,
        ILoggerFactory? loggerFactory = null
    )
    {
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = peripheral },
            time,
            loggerFactory
        );
        var service = new LocalGattServiceBuilder(BleUuid.FromUInt16(0x180F));
        service.AddCharacteristic(
            BleUuid.FromUInt16(0x2A19),
            GattProperty.Notify | GattProperty.Write,
            onWrite: (_, _, _) => ValueTask.FromResult(GattProtocolStatus.Success)
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return adapter;
    }

    private static Task<BleAdapter> OpenAsync(TestCentralDriver central) =>
        OpenAsync(new TestAdapterDriver { Observer = new TestObserverDriver(), Central = central });

    private static async Task<BleAdapter> OpenAsync(
        TestAdapterDriver driver,
        TimeProvider? time = null,
        ILoggerFactory? loggerFactory = null
    )
    {
        var manager = new BleManager(
            builder => builder.AddBackend(new TestBackend(driver)),
            loggerFactory,
            timeProvider: time
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }

    /// <summary> The system's clock, which tells when a timer is created </summary>
    private sealed class CallbackTimeProvider : TimeProvider
    {
        public Action? OnCreateTimer { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            OnCreateTimer?.Invoke();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary> What the app has of a connection in either role, how often the driver was asked to end its link, and the driver's report that the link went down </summary>
    private sealed record Link(
        BleAdapter Adapter,
        Func<Task> DisconnectAsync,
        Task<DisconnectInfo> Disconnected,
        Func<int> Attempts,
        Action ReportDown
    ) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }
}
