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
