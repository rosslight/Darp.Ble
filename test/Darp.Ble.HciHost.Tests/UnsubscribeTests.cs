using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.HciHost.Tests.Fakes;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A central turns notifications or indications off while some still wait for a buffer of the controller </summary>
public sealed class UnsubscribeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const byte FirstCccd = 0x0F;

    // The controller has 3 buffers
    private const byte Buffers = 3;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValuesThatWait_AreDroppedQuietly_AndANewStreamStartsWithoutThem(bool toAll)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        (LocalGattCharacteristic first, _) = await HostAsync(adapter);
        var central = new FakeCentral(controller, 0x0001);
        ConnectedCentral connected = await ConnectAsync(adapter, central);
        await central.RequestAsync(0x12, FirstCccd, 0x00, 0x01, 0x00);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < Buffers; i++)
            await NotifyAsync(i);

        // One waits for a buffer, the others for their turn
        Task[] waiting = [NotifyAsync(10), NotifyAsync(11), NotifyAsync(12)];
        await central.SendAsync(0x12, FirstCccd, 0x00, 0x00, 0x00);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(central.Handle, Buffers);
        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5), Token);
        byte[] off = await central.NextAnswerAsync();
        byte[] on = await central.RequestAsync(0x12, FirstCccd, 0x00, 0x01, 0x00);
        await NotifyAsync(20);
        // Its answer comes after everything sent before
        await central.RequestAsync(0x0A, FirstCccd, 0x00);

        off.ShouldBe([0x13]);
        on.ShouldBe([0x13]);
        central.Notifications.Select(n => n.Value[0]).ShouldBe([(byte)0, (byte)1, (byte)2, (byte)20]);

        Task NotifyAsync(byte value) =>
            toAll
                ? first.NotifyAllAsync(new[] { value }, Token).AsTask()
                : first.NotifyAsync(connected, new[] { value }, Token).AsTask();
    }

    private static async Task<(LocalGattCharacteristic First, LocalGattCharacteristic Second)> HostAsync(
        BleAdapter adapter
    )
    {
        var service = new LocalGattServiceBuilder(0x180F);
        LocalGattCharacteristic first = service.AddCharacteristic(0x2A19, GattProperty.Notify);
        LocalGattCharacteristic second = service.AddCharacteristic(0x2A1B, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return (first, second);
    }

    private static async Task<ConnectedCentral> ConnectAsync(BleAdapter adapter, FakeCentral central)
    {
        await central.ConnectAsync();
        return adapter.Peripheral.ConnectedCentrals.Single(connected => connected.Address == central.Address);
    }
}
