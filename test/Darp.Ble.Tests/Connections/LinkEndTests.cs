using Darp.Ble.Connections;
using Darp.Ble.Data;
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
}
