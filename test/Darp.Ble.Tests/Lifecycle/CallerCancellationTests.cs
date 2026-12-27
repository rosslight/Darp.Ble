using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Gatt.Services;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Connections;
using Darp.Ble.Tests.Scanning;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary>
/// A call its caller cancels throws with the caller's token, so <c>when (e.CancellationToken == token)</c> finds it,
/// whatever token the core waited with
/// </summary>
public sealed class CallerCancellationTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private readonly CancellationTokenSource _caller = new();

    public void Dispose() => _caller.Dispose();

    [Fact]
    public async Task ConnectAsync_ThrowsWithTheCallersToken()
    {
        await using BleAdapter adapter = await OpenMockAsync(_ => Task.CompletedTask);
        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(
            adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: _caller.Token)
        );
    }

    [Fact]
    public async Task ConnectAsync_KeepsWhyTheBackendCouldNotTakeTheAttemptBack()
    {
        var cleanup = new BleException("The controller may still connect");
        var central = new TestCentralDriver { HoldConnect = new TaskCompletionSource(), NotTakenBack = cleanup };
        await using BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Observer = new TestObserverDriver(), Central = central }
        );
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: _caller.Token
        );
        await central.Connecting.Task.WithWatchdog();

        await _caller.CancelAsync();

        OperationCanceledException exception = await ShouldCarryTheCallersTokenAsync(connecting);
        exception.InnerException.ShouldBeSameAs(cleanup);
        exception.Message.ShouldBe("Not taken back");
    }

    [Fact]
    public async Task NotifyAsync_ThrowsWithTheCallersToken()
    {
        var hosted =
            new TaskCompletionSource<(
                BleAdapter Host,
                AdvertisingSet Set,
                LocalCharacteristic<Properties.Notify> Values
            )>();
        await using BleAdapter adapter = await OpenMockAsync(async host =>
        {
            var service = new LocalGattServiceBuilder(BleUuid.FromUInt16(0x180F));
            LocalCharacteristic<Properties.Notify> values = service.AddCharacteristic<Properties.Notify>(
                BleUuid.FromUInt16(0x2A19)
            );
            await host.Peripheral.AddServiceAsync(service, Token);
            hosted.SetResult(
                (host, await host.Broadcaster.StartAdvertisingAsync(AdvertisingData.Empty, Interval), values)
            );
        });
        (BleAdapter host, AdvertisingSet set, LocalCharacteristic<Properties.Notify> values) = await hosted.Task;
        await adapter.Central.ConnectAsync(set.RandomAddress, cancellationToken: Token);
        ConnectedCentral central = host.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(values.NotifyAsync(central, new byte[] { 1 }, _caller.Token).AsTask());
    }

    [Fact]
    public async Task NotifyAllAsync_ThrowsWithTheCallersToken()
    {
        var peripheral = new TestPeripheralDriver();
        await using BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = peripheral }
        );
        var service = new LocalGattServiceBuilder(BleUuid.FromUInt16(0x180F));
        LocalCharacteristic<Properties.Notify> values = service.AddCharacteristic<Properties.Notify>(
            BleUuid.FromUInt16(0x2A19)
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        peripheral.ConnectSubscribed(1);
        peripheral.Hold(peripheral.ConnectSubscribed(2));
        Task notifying = values.NotifyAllAsync(new byte[] { 1 }, _caller.Token).AsTask();

        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(notifying);
    }

    [Fact]
    public async Task ARequestTheDriverEndsWithItsHandOffToken_ThrowsWithTheCallersToken()
    {
        (BleAdapter adapter, ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync();
        await using BleAdapter owned = adapter;
        // The caller gives up while the driver's call still runs, so the driver ends before the core waits for it
        driver.OnHandOver = pending =>
        {
            _caller.Cancel();
            pending.Fail(new OperationCanceledException(pending.Request.HandOffToken));
        };

        await ShouldCarryTheCallersTokenAsync(connection.DiscoverServicesAsync(_caller.Token));
    }

    [Fact]
    public async Task AWriteWithoutResponseTheDriverEndsWithTheConnectionsToken_ThrowsWithTheCallersToken()
    {
        (BleAdapter adapter, ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync();
        await using BleAdapter owned = adapter;
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        (await driver.NextRequestAsync(Token)).Complete(BleUuid.FromUInt16(0x180F));
        RemoteGattCharacteristic characteristic = (
            await (await discovery).Single().DiscoverCharacteristicsAsync(Token)
        ).Single();
        driver.Characteristic.CancelsWithConnectionToken = true;
        ValueTask write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, _caller.Token);
        await driver.NextRequestAsync(Token);

        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(write.AsTask());
    }

    [Fact]
    public async Task AnEchoQuery_ThrowsWithTheCallersToken()
    {
        var hosted = new TaskCompletionSource<AdvertisingSet>();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await OpenMockAsync(async host =>
        {
            await host.Peripheral.AddEchoServiceAsync(0xFD4C, 0xFF71, 0xFF72, async (_, request, ct) =>
            {
                requested.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return request.ToArray();
            });
            hosted.SetResult(await host.Broadcaster.StartAdvertisingAsync(AdvertisingData.Empty, Interval));
        });
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            (await hosted.Task).RandomAddress,
            cancellationToken: Token
        );
        RemoteEchoService echo = await connection.DiscoverEchoServiceAsync(0xFD4C, 0xFF71, 0xFF72, Token);
        Task<byte[]> query = echo.QueryOneAsync(new byte[] { 1 }, cancellationToken: _caller.Token);
        await requested.Task.WithWatchdog();

        await _caller.CancelAsync();

        await ShouldCarryTheCallersTokenAsync(query);
    }

    private async Task<OperationCanceledException> ShouldCarryTheCallersTokenAsync(Task call)
    {
        // Not Should.ThrowAsync, which replaces the exception of a cancelled task and loses its inner exception
        Exception? thrown = await Record.ExceptionAsync(() => call.WithWatchdog());
        OperationCanceledException exception = thrown
            .ShouldBeAssignableTo<OperationCanceledException>()
            .ShouldNotBeNull();
        exception.CancellationToken.ShouldBe(_caller.Token);
        return exception;
    }

    private static async Task<(BleAdapter, ConnectedPeripheral, TestConnectionDriver)> ConnectAsync()
    {
        var central = new TestCentralDriver();
        BleAdapter adapter = await OpenAsync(
            new TestAdapterDriver { Observer = new TestObserverDriver(), Central = central }
        );
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: Token
        );
        return (adapter, connection, await central.Connection);
    }

    private static Task<BleAdapter> OpenAsync(TestAdapterDriver driver) =>
        OpenAsync(builder => builder.AddBackend(new TestBackend(driver)));

    /// <summary> Opens the mock adapter with one peripheral, set up by <paramref name="host"/> </summary>
    private static Task<BleAdapter> OpenMockAsync(Func<BleAdapter, Task> host) =>
        OpenAsync(builder => builder.AddMock(options => options.AddPeripheral((peripheral, _) => host(peripheral))));

    private static async Task<BleAdapter> OpenAsync(Action<BleManagerBuilder> configure)
    {
        var manager = new BleManager(configure);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
