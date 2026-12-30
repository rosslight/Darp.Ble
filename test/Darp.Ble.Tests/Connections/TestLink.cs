using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Time.Testing;

namespace Darp.Ble.Tests.Connections;

/// <summary> An adapter connected to a peripheral the test plays through <see cref="Driver"/>, for what the mock never does </summary>
internal sealed class TestLink : IAsyncDisposable
{
    private TestLink(
        BleAdapter adapter,
        ConnectedPeripheral connection,
        TestConnectionDriver driver,
        RemoteGattCharacteristic characteristic,
        FakeTimeProvider time
    )
    {
        Adapter = adapter;
        Connection = connection;
        Driver = driver;
        Characteristic = characteristic;
        Time = time;
    }

    public BleAdapter Adapter { get; }

    public ConnectedPeripheral Connection { get; }

    public TestConnectionDriver Driver { get; }

    /// <summary> The one characteristic of the peripheral </summary>
    public RemoteGattCharacteristic Characteristic { get; }

    public FakeTimeProvider Time { get; }

    public static async Task<TestLink> OpenAsync()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var central = new TestCentralDriver();
        // A central can always scan too
        var owner = new TestAdapterDriver { Observer = new TestObserverDriver(), Central = central };
        BleAdapter adapter = await TestBackend.OpenAsync(owner, time);
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: token
        );
        TestConnectionDriver driver = await central.Connection;
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(token);
        PendingRequest request = await driver.NextRequestAsync();
        request.Send();
        request.Answer(new[] { new TestRemoteService(driver.Characteristic) });
        RemoteGattService service = (await discovery)[0];
        return new TestLink(adapter, connection, driver, (await service.DiscoverCharacteristicsAsync(token))[0], time);
    }

    public async ValueTask DisposeAsync()
    {
        // Else closing waits for what a failed test did not release
        Driver.ReleaseAll();
        await Adapter.DisposeAsync().AsTask().WithWatchdog();
    }
}
