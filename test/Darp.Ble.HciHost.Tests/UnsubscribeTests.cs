using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.HciHost.Verify;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A central turns notifications or indications off while some still wait for a buffer of the controller </summary>
public sealed class UnsubscribeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Service Changed's CCCD. After the GATT service: the first characteristic's value 14 with its CCCD 15, and the
    // second one's value 17 with its CCCD 18
    private const byte ServiceChangedCccd = 0x09;
    private const byte First = 0x0E;
    private const byte FirstCccd = 0x0F;
    private const byte Second = 0x11;
    private const byte SecondCccd = 0x12;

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

    [Fact]
    public async Task ValuesOfOtherCharacteristicsAndToOtherCentrals_StillArrive()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        (LocalGattCharacteristic first, LocalGattCharacteristic second) = await HostAsync(adapter);
        var leaving = new FakeCentral(controller, 0x0001);
        var staying = new FakeCentral(controller, 0x0002);
        ConnectedCentral toLeaving = await ConnectAsync(adapter, leaving);
        ConnectedCentral toStaying = await ConnectAsync(adapter, staying);
        await leaving.RequestAsync(0x12, FirstCccd, 0x00, 0x01, 0x00);
        await leaving.RequestAsync(0x12, SecondCccd, 0x00, 0x01, 0x00);
        await staying.RequestAsync(0x12, FirstCccd, 0x00, 0x01, 0x00);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < Buffers; i++)
            await first.NotifyAsync(toLeaving, new[] { i }, Token);

        Task[] waiting =
        [
            first.NotifyAsync(toLeaving, new byte[] { 10 }, Token).AsTask(),
            second.NotifyAsync(toLeaving, new byte[] { 11 }, Token).AsTask(),
            first.NotifyAsync(toLeaving, new byte[] { 12 }, Token).AsTask(),
            second.NotifyAsync(toLeaving, new byte[] { 13 }, Token).AsTask(),
            first.NotifyAsync(toStaying, new byte[] { 14 }, Token).AsTask(),
        ];
        await leaving.SendAsync(0x12, FirstCccd, 0x00, 0x00, 0x00);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(leaving.Handle, Buffers);
        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5), Token);
        await leaving.NextAnswerAsync();
        await leaving.RequestAsync(0x0A, FirstCccd, 0x00);
        await staying.RequestAsync(0x0A, FirstCccd, 0x00);

        leaving
            .Notifications.Select(n => (n.Handle, n.Value[0]))
            .ShouldBe([(First, 0), (First, 1), (First, 2), (Second, 11), (Second, 13)]);
        staying.Notifications.Select(n => (n.Handle, n.Value[0])).ShouldBe([(First, 14)]);
    }

    [Fact]
    public async Task AValueThatIsPartlyInTheController_IsSentCompletely_BeforeTheAnswer()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        (LocalGattCharacteristic first, _) = await HostAsync(adapter);
        var central = new FakeCentral(controller, 0x0001);
        ConnectedCentral connected = await ConnectAsync(adapter, central);
        await central.RequestAsync(0x02, 0x05, 0x02);
        await central.RequestAsync(0x12, FirstCccd, 0x00, 0x01, 0x00);
        controller.CompletePacketsAutomatically = false;
        byte[] value = [.. Enumerable.Range(0, 512).Select(i => (byte)i)];
        await first.NotifyAsync(connected, new byte[] { 1 }, Token);

        // It takes three packets, and two buffers are left
        await first.NotifyAsync(connected, value, Token);
        await central.SendAsync(0x12, FirstCccd, 0x00, 0x00, 0x00);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(central.Handle, Buffers);
        byte[] off = await central.NextAnswerAsync();

        off.ShouldBe([0x13]);
        central.Notifications.Count.ShouldBe(2);
        central.Notifications[1].Value.ShouldBe(value);
    }

    [Fact]
    public async Task AServiceChangedIndicationThatWaits_IsDropped_AndLaterChangesAreIndicatedAgain()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        (LocalGattCharacteristic first, _) = await HostAsync(adapter);
        var central = new FakeCentral(controller, 0x0001);
        ConnectedCentral connected = await ConnectAsync(adapter, central);
        await central.RequestAsync(0x12, FirstCccd, 0x00, 0x01, 0x00);
        await central.RequestAsync(0x12, ServiceChangedCccd, 0x00, 0x02, 0x00);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < Buffers; i++)
            await first.NotifyAsync(connected, new[] { i }, Token);

        // The first change waits for a buffer, the second one for the confirmation of the first
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180A), Token);
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x1805), Token);
        await central.SendAsync(0x12, ServiceChangedCccd, 0x00, 0x00, 0x00);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(central.Handle, Buffers);
        byte[] off = await central.NextAnswerAsync();
        byte[] on = await central.RequestAsync(0x12, ServiceChangedCccd, 0x00, 0x02, 0x00);
        byte[] read = await central.RequestAsync(0x0A, ServiceChangedCccd, 0x00);
        bool indicatedAnOldChange = central.HasPendingAnswer;
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x1806), Token);
        byte[] indication = await central.NextAnswerAsync();

        off.ShouldBe([0x13]);
        on.ShouldBe([0x13]);
        read.ShouldBe([0x0B, 0x02, 0x00]);
        indicatedAnOldChange.ShouldBeFalse();
        indication[0].ShouldBe((byte)0x1D);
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
