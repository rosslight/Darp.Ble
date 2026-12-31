using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Connections;
using Darp.Ble.Tests.Scanning;
using Shouldly;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> What closing an adapter ends and waits for </summary>
public sealed class ClosingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> The adapter is closed for the app either way, whatever the backend fails to end </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingAnAdapter_EndsScansSetsAndBothRoles_AlsoWhenTheBackendFails(bool backendFails)
    {
        var radio = new TestObserverDriver();
        var broadcaster = new TestBroadcasterDriver();
        var peripheral = new TestPeripheralDriver();
        var driver = new TestAdapterDriver
        {
            Observer = radio,
            Broadcaster = broadcaster,
            Central = new TestCentralDriver(),
            Peripheral = peripheral,
        };
        BleAdapter adapter = await TestBackend.OpenAsync(driver);
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: Token
        );
        Task request = connection.DiscoverServicesAsync(Token);
        peripheral.Connect(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        await using ScanSession scan = await ScanSession.StartAsync(
            adapter.Observer.ScanAsync(Token),
            radio,
            TestAdvertisements.Get(0)
        );
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        if (backendFails)
        {
            radio.StopFailure = new BleException("Still scans");
            broadcaster.Failing.UnionWith(["stop", "dispose"]);
        }

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        await Should.ThrowAsync<BleDisconnectedException>(request.WithWatchdog());
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await scan.MoveNextAsync()).ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(set.StartAsync(Token).WithWatchdog());
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task AHandler_CanCloseItsAdapter_WhileOthersWaitForTheHandlerToo()
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MockHost mock = await MockHost.HostAsync(host =>
        {
            var service = new LocalGattServiceBuilder(MockHost.ServiceUuid);
            service.AddCharacteristic(0xFFF1, GattProperty.WriteWithoutResponse, onWrite: async (_, _, _) =>
            {
                // Closing ends the link, which would fail a write that has not returned yet
                await written.Task;
                await host.DisposeAsync();
                closed.SetResult();
                await release.Task;
                return GattProtocolStatus.Success;
            });
            return host.Peripheral.AddServiceAsync(service, Token);
        });
        RemoteGattCharacteristic characteristic = await mock.ConnectToCharacteristicAsync();

        await characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        written.SetResult();

        await closed.Task.WithWatchdog();
        mock.Host.Closed.IsCompleted.ShouldBeTrue();
        Task closing = mock.Host.DisposeAsync().AsTask();
        closing.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await closing.WithWatchdog();
    }
}
