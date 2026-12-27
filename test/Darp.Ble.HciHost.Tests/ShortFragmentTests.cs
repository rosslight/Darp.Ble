using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// A controller may split what a peer sent into fragments of any length, also shorter than the L2CAP header (4 bytes)
/// </summary>
public sealed class ShortFragmentTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TheAnswersOfAPeripheral_AreReceived(int length)
    {
        await using var controller = new FakeController { AclToHostLength = length };
        FakePeripheral peripheral = new FakePeripheral(controller, 0x0001).AddService(0x180F, service =>
            service.AddCharacteristic(0x2A19, GattProperty.Read, [80])
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);

        await using ConnectedPeripheral connection = await HciAdapter
            .ConnectAsync(adapter, controller, peripheral)
            .WithWatchdog();
        RemoteGattCharacteristic level = await FindAsync(connection);

        (await level.ReadAsync(Token)).ShouldBe([80]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ANotification_IsReceived(int length)
    {
        ushort handle = 0;
        await using var controller = new FakeController();
        FakePeripheral peripheral = new FakePeripheral(controller, 0x0001).AddService(0x180F, service =>
            handle = service.AddCharacteristic(0x2A19, GattProperty.Notify, [80])
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic level = await FindAsync(connection);
        using NotificationStream<byte[]> stream = level.Subscribe();
        await level.EnableNotificationsAsync(Token);

        controller.AclToHostLength = length;
        await peripheral.NotifyAsync(handle, [79]);
        controller.AclToHostLength = null;
        await peripheral.NotifyAsync(handle, [78]);

        // The whole one arrives in any case, so a lost one shows at once
        (await stream.FirstAsync(Token)).ShouldBe([79]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TheRequestOfACentral_IsAnswered(int length)
    {
        await using var controller = new FakeController { AclToHostLength = length };
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        // Exchange MTU Request for 23 bytes
        byte[] answer = await central.RequestAsync(0x02, 23, 0).WithWatchdog();

        answer[0].ShouldBe((byte)0x03);
    }

    private static async Task<RemoteGattCharacteristic> FindAsync(ConnectedPeripheral connection)
    {
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        return (await service.DiscoverCharacteristicsAsync(Token)).Single();
    }
}
