using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Objects an app still holds after the peripheral's services changed and it discovered them again </summary>
public sealed class ChangedServicesTests
{
    private const GattProperty Everything =
        GattProperty.Read | GattProperty.Write | GattProperty.WriteWithoutResponse | GattProperty.Notify;

    // The first characteristic of the first service: its value and the CCCD behind it
    private const ushort ValueHandle = 0x0003;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(nameof(RemoteGattCharacteristic.ReadAsync))]
    [InlineData(nameof(RemoteGattCharacteristic.WriteAsync))]
    [InlineData(nameof(RemoteGattCharacteristic.WriteWithoutResponseAsync))]
    [InlineData(nameof(RemoteGattCharacteristic.DiscoverDescriptorsAsync))]
    [InlineData(nameof(RemoteGattCharacteristic.EnableNotificationsAsync))]
    [InlineData(nameof(RemoteGattCharacteristic.DisableNotificationsAsync))]
    public async Task ACharacteristicWhoseHandleAnotherTookOver_IsNotFound_AndSendsNothing(string operation)
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic before = await DiscoverFirstAsync(connection);
        await before.EnableNotificationsAsync(Token);

        peripheral.RemoveServices().AddService(0x180F, service => service.AddCharacteristic(0x2A1A, Everything));
        RemoteGattCharacteristic after = await DiscoverFirstAsync(connection);
        // Finds the CCCD of the other one, which has the handle and UUID of the one before
        await after.EnableNotificationsAsync(Token);
        int sent = peripheral.Received.Count;

        GattException exception = await Should.ThrowAsync<GattException>(() =>
            operation switch
            {
                nameof(RemoteGattCharacteristic.ReadAsync) => before.ReadAsync(Token),
                nameof(RemoteGattCharacteristic.WriteAsync) => before.WriteAsync(new byte[] { 1 }, Token),
                nameof(RemoteGattCharacteristic.WriteWithoutResponseAsync) => before
                    .WriteWithoutResponseAsync(new byte[] { 1 }, Token)
                    .AsTask(),
                nameof(RemoteGattCharacteristic.DiscoverDescriptorsAsync) => before.DiscoverDescriptorsAsync(Token),
                nameof(RemoteGattCharacteristic.EnableNotificationsAsync) => before.EnableNotificationsAsync(Token),
                _ => before.DisableNotificationsAsync(Token),
            }
        );
        exception.Kind.ShouldBe(GattErrorKind.NotFound);
        peripheral.Received.Count.ShouldBe(sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnablingAgain_WritesTheCccdThatMoved_AndTheStreamGoesOn(bool discoversDescriptors)
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic before = await DiscoverFirstAsync(connection);
        using NotificationStream<byte[]> stream = before.Subscribe();
        await before.EnableNotificationsAsync(Token);

        MoveTheCccd(peripheral);
        RemoteGattCharacteristic after = await DiscoverFirstAsync(connection);
        if (discoversDescriptors)
            await after.DiscoverDescriptorsAsync(Token);
        await after.EnableNotificationsAsync(Token);
        await after.EnableNotificationsAsync(Token);
        await peripheral.NotifyAsync(ValueHandle, [1]);

        // One write before the change and one after it
        peripheral
            .Received.Where(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ)
            .Select(Convert.ToHexString)
            .ShouldBe(["12" + "0400" + "0100", "12" + "0500" + "0100"]);
        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([1]);
    }

    /// <summary> A battery service with one characteristic, which has a CCCD </summary>
    private static FakePeripheral Peripheral(FakeController controller) => Peripheral(controller, 0x2A19);

    /// <summary> A battery service with these characteristics, each with a CCCD </summary>
    private static FakePeripheral Peripheral(FakeController controller, params ushort[] characteristics) =>
        AddService(new FakePeripheral(controller, 0x0001), characteristics);

    private static FakePeripheral AddService(FakePeripheral peripheral, params ushort[] characteristics) =>
        peripheral.AddService(0x180F, service =>
        {
            foreach (ushort uuid in characteristics)
                service.AddCharacteristic(uuid, Everything);
        });

    /// <summary> The same characteristic with a description at the handle its CCCD had, and the CCCD behind it </summary>
    private static void MoveTheCccd(FakePeripheral peripheral) =>
        peripheral
            .RemoveServices()
            .AddService(0x180F, service =>
            {
                ushort level = service.AddCharacteristic(0x2A19, GattProperty.Read);
                peripheral.SetValue((ushort)(level - 1), [(byte)Everything, (byte)level, 0x00, 0x19, 0x2A]);
                service.AddDescriptor(0x2901, []);
                service.AddDescriptor(0x2902, [0x00, 0x00]);
            });

    private static async Task<RemoteGattCharacteristic> DiscoverFirstAsync(ConnectedPeripheral connection) =>
        (await (await connection.DiscoverServiceAsync(0x180F, Token)).DiscoverCharacteristicsAsync(Token))[0];
}
