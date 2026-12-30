using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Verify;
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
    private const ushort CccdHandle = 0x0004;

    // The value of the second one: a declaration follows the CCCD of the first
    private const ushort SecondValueHandle = 0x0006;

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

    [Fact]
    public async Task ACharacteristicThatIsGone_IsNotFound_AlsoWhenNoOtherTookItsHandle()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic before = await DiscoverFirstAsync(connection);

        // A descriptor in front moves the characteristic by one, so its old handle is the new declaration
        peripheral
            .RemoveServices()
            .AddService(0x180F, service =>
            {
                service.AddDescriptor(0x2802, []);
                service.AddCharacteristic(0x2A19, Everything);
            });
        await DiscoverFirstAsync(connection);

        await ShouldBeNotFoundAsync(() => before.ReadAsync(Token));
    }

    [Fact]
    public async Task ACharacteristicOfAServiceThatIsGone_IsNotFound_AndItsStreamGetsNothingOfTheOther()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        RemoteGattCharacteristic before = (await service.DiscoverCharacteristicsAsync(Token))[0];
        RemoteDescriptor descriptor = (await before.DiscoverDescriptorsAsync(Token))[0];
        using NotificationStream<byte[]> stream = before.Subscribe();
        await before.EnableNotificationsAsync(Token);

        peripheral.RemoveServices().AddService(0x180A, other => other.AddCharacteristic(0x2A1A, Everything));
        // Only the services are discovered again
        await connection.DiscoverServicesAsync(Token);
        await peripheral.NotifyAsync(ValueHandle, [1]);

        await ShouldBeNotFoundAsync(() => service.DiscoverCharacteristicsAsync(Token));
        await ShouldBeNotFoundAsync(() => before.ReadAsync(Token));
        await ShouldBeNotFoundAsync(() => descriptor.ReadAsync(Token));
        await connection.DisconnectAsync(Token);
        (await stream.ToArrayAsync(Token).AsTask().WithWatchdog()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACharacteristicBehindTheEndOfAServiceThatShrank_IsNotFound()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = new FakePeripheral(controller, 0x0001).AddService(0x180F, service =>
        {
            service.AddCharacteristic(0x2A19, GattProperty.Read, [1]);
            service.AddCharacteristic(0x2A1A, GattProperty.Read, [2]);
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        IReadOnlyList<RemoteGattCharacteristic> before = await service.DiscoverCharacteristicsAsync(Token);

        peripheral
            .RemoveServices()
            .AddService(0x180F, shrunk => shrunk.AddCharacteristic(0x2A19, GattProperty.Read, [1]))
            .AddService(0x180A, other => other.AddCharacteristic(0x2A29, GattProperty.Read, [3]));
        await connection.DiscoverServicesAsync(Token);

        (await before[0].ReadAsync(Token)).ShouldBe([1]);
        await ShouldBeNotFoundAsync(() => before[1].ReadAsync(Token));
    }

    /// <summary> The object before has the same service, and its handle is in the range of it again </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACharacteristicThatWasRemoved_StaysNotFound_WhenItsServiceGrowsAgain(bool discoversAllOfTheShrunk)
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller, 0x2A19, 0x2A1A);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        RemoteGattCharacteristic removed = (await service.DiscoverCharacteristicsAsync(Token))[1];
        RemoteDescriptor itsCccd = (await removed.DiscoverDescriptorsAsync(Token))[0];

        AddService(peripheral.RemoveServices(), 0x2A19);
        await connection.DiscoverServicesAsync(Token);
        if (discoversAllOfTheShrunk)
            await service.DiscoverCharacteristicsAsync(Token);
        AddService(peripheral.RemoveServices(), 0x2A19, 0x2A1B);
        // Only the services are discovered again
        await connection.DiscoverServicesAsync(Token);

        await ShouldBeNotFoundAsync(() => removed.WriteAsync(new byte[] { 9 }, Token));
        await ShouldBeNotFoundAsync(() => itsCccd.WriteAsync(new byte[] { 1, 0 }, Token));
        peripheral.ValueOf(SecondValueHandle).ShouldBeEmpty();
        peripheral.ValueOf((ushort)(SecondValueHandle + 1)).ShouldBe([0x00, 0x00]);
        (await service.DiscoverCharacteristicsAsync(Token))[1].Uuid.ShouldBe(BleUuid.FromUInt16(0x2A1B));
    }

    [Fact]
    public async Task ACharacteristicOfAServiceThatShrank_DoesNotReachIntoTheNextService()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic before = await DiscoverFirstAsync(connection);

        peripheral
            .RemoveServices()
            .AddService(0x180F, shrunk => shrunk.AddCharacteristic(0x2A19, GattProperty.Read))
            .AddService(0x180A, other => other.AddCharacteristic(0x2A1A, Everything));
        // Only the services are discovered again
        RemoteGattService next = await connection.DiscoverServiceAsync(0x180A, Token);

        (await before.DiscoverDescriptorsAsync(Token)).ShouldBeEmpty();
        await ShouldBeNotFoundAsync(() => before.EnableNotificationsAsync(Token));
        (await next.DiscoverCharacteristicsAsync(Token)).ShouldHaveSingleItem();
        peripheral.Received.ShouldNotContain(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_REQ);
    }

    [Fact]
    public async Task ADescriptorOfACharacteristicThatWasReplaced_IsNotFound_AlsoWhenTheOtherHasOneThere()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteDescriptor before = (await (await DiscoverFirstAsync(connection)).DiscoverDescriptorsAsync(Token))[0];

        peripheral.RemoveServices().AddService(0x180F, service => service.AddCharacteristic(0x2A1A, Everything));
        await (await DiscoverFirstAsync(connection)).DiscoverDescriptorsAsync(Token);

        await ShouldBeNotFoundAsync(() => before.WriteAsync(new byte[] { 1, 0 }, Token));
        peripheral.ValueOf(CccdHandle).ShouldBe([0x00, 0x00]);
    }

    [Fact]
    public async Task ADescriptorWhoseHandleAnotherTookOver_IsNotFound()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverFirstAsync(connection);
        RemoteDescriptor before = (await characteristic.DiscoverDescriptorsAsync(Token))[0];

        MoveTheCccd(peripheral);
        await characteristic.DiscoverDescriptorsAsync(Token);

        await ShouldBeNotFoundAsync(() => before.WriteAsync(new byte[] { 1, 0 }, Token));
        peripheral.ValueOf(CccdHandle).ShouldBeEmpty();
    }

    [Fact]
    public async Task AServiceThatGrew_IsStillTheSameService_ForTheObjectFromBeforeToo()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService before = await connection.DiscoverServiceAsync(0x180F, Token);
        await before.DiscoverCharacteristicsAsync(Token);
        MoveTheCccd(peripheral);
        RemoteGattCharacteristic after = await DiscoverFirstAsync(connection);

        // With the end of the service from before, the CCCD would be behind it
        await before.DiscoverCharacteristicsAsync(Token);
        await after.EnableNotificationsAsync(Token);

        peripheral.ValueOf(CccdHandle + 1).ShouldBe([0x01, 0x00]);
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

    [Fact]
    public async Task EnablingAgain_AfterOnlyTheServicesWereDiscovered_WritesTheCccdThatWasReset()
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = Peripheral(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattCharacteristic characteristic = await DiscoverFirstAsync(connection);
        await characteristic.EnableNotificationsAsync(Token);

        // The peripheral added the same service again, with notifications off
        peripheral.SetValue(CccdHandle, [0x00, 0x00]);
        await connection.DiscoverServicesAsync(Token);
        await characteristic.EnableNotificationsAsync(Token);

        peripheral.ValueOf(CccdHandle).ShouldBe([0x01, 0x00]);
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

    private static async Task ShouldBeNotFoundAsync(Func<Task> operation) =>
        (await Should.ThrowAsync<GattException>(operation)).Kind.ShouldBe(GattErrorKind.NotFound);
}
