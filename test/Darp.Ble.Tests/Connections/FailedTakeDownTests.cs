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

/// <summary> Connections whose driver fails to take the link down, in both roles </summary>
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
    public async Task ADriverThatFailsToDisconnect_IsAskedOnce_AndTheConnectionIsOver(Role role)
    {
        await using Link link = await ConnectAsync(role, failures: 2);

        await link.DisconnectAsync(Token).WithWatchdog();
        await link.DisconnectAsync(Token).WithWatchdog();
        await link.Adapter.DisposeAsync().AsTask().WithWatchdog();

        link.Attempts().ShouldBe(1);
        (await link.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
    }

    [Theory]
    [InlineData(Role.Central)]
    [InlineData(Role.Peripheral)]
    public async Task ALinkThatGoesDownWhileItsDisconnectFails_EndsOnce(Role role)
    {
        var hold = new TaskCompletionSource();
        await using Link link = await ConnectAsync(role, failures: 1, hold);
        Task disconnecting = link.DisconnectAsync(Token);
        await Watchdog.UntilAsync(() => link.Attempts() == 1);

        link.ReportDown();
        hold.SetResult();

        await disconnecting.WithWatchdog();
        (await link.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        await link.Adapter.DisposeAsync().AsTask().WithWatchdog();
        link.Attempts().ShouldBe(1);
    }

    [Theory]
    [InlineData(Role.Central)]
    [InlineData(Role.Peripheral)]
    public async Task ACallerThatCancels_OnlyStopsWaiting_AndLeavesTheOtherItsDisconnect(Role role)
    {
        var hold = new TaskCompletionSource();
        await using Link link = await ConnectAsync(role, failures: 0, hold);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task cancelled = link.DisconnectAsync(cancellation.Token);
        Task waiting = link.DisconnectAsync(Token);
        await Watchdog.UntilAsync(() => link.Attempts() == 1);

        try
        {
            await cancellation.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(cancelled.WithWatchdog());
            waiting.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            hold.SetResult();
        }
        await waiting.WithWatchdog();
        (await link.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        link.Attempts().ShouldBe(1);
    }

    /// <summary> E.g. a handler that reacts to the end of its central while the core still ends the connection </summary>
    [Fact]
    public async Task DisconnectingACentralWhileItsLostLinkIsReported_DoesNotAskTheDriver()
    {
        var peripheral = new TestPeripheralDriver();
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

    /// <summary> Calls at the same time share one attempt, also when the second comes while the first still ends the connection </summary>
    [Fact]
    public async Task DisconnectingACentralWhileAnotherCallEndsIt_SharesItsAttempt()
    {
        var peripheral = new TestPeripheralDriver();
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
            // Long enough for an attempt that does not wait for the first call
            Thread.Sleep(100);
            early = peripheral.DisconnectCount;
        };

        await central.DisconnectAsync(Token).WithWatchdog();

        await second.ShouldNotBeNull().WithWatchdog();
        // The link goes down only after the first call cancelled what runs on it
        early.ShouldBe(0);
        peripheral.DisconnectCount.ShouldBe(1);
    }

    /// <summary> Opens an adapter that is connected in the given role to a peer </summary>
    private static async Task<Link> ConnectAsync(Role role, int failures, TaskCompletionSource? hold = null)
    {
        if (role is Role.Central)
        {
            var central = new TestCentralDriver { FailingDisconnects = failures };
            BleAdapter adapter = await OpenAsync(central);
            ConnectedPeripheral connection = await ConnectAsync(adapter);
            TestConnectionDriver driver = await central.Connection;
            driver.HoldDisconnect = hold;
            return new Link(
                adapter,
                connection.DisconnectAsync,
                connection.Disconnected,
                () => driver.DisconnectCount,
                () => driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost))
            );
        }
        var peripheral = new TestPeripheralDriver { FailingDisconnects = failures, HoldDisconnect = hold };
        BleAdapter host = await HostAsync(peripheral);
        TestCentralConnection peer = peripheral.ConnectSubscribed(1);
        ConnectedCentral connected = host.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        return new Link(
            host,
            connected.DisconnectAsync,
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
        Func<CancellationToken, Task> DisconnectAsync,
        Task<DisconnectInfo> Disconnected,
        Func<int> Attempts,
        Action ReportDown
    ) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Adapter.DisposeAsync();
    }
}
