using System.Collections.Concurrent;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Hosting services on an HCI adapter for centrals </summary>
public sealed class PeripheralTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // GAP: service 1, device name 2-3, appearance 4-5. GATT: service 6, Service Changed 7-8 with its CCCD 9,
    // Database Hash 10-11. The battery service follows
    private const byte Battery = 0x0C;
    private const byte Level = 0x0E;
    private const byte LevelCccd = 0x0F;

    // A second characteristic for writes: declaration 16, value 17
    private const byte Control = 0x11;

    private static LocalGattCharacteristic? _level;

    private static async Task<BleAdapter> HostAsync(
        FakeController controller,
        OnReadHandler? onRead = null,
        OnWriteHandler? onWrite = null,
        TimeProvider? time = null
    )
    {
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        var service = new LocalGattServiceBuilder(0x180F);
        _level = service.AddCharacteristic(
            0x2A19,
            GattProperty.Read | GattProperty.Notify,
            onRead: onRead ?? ((_, _) => ValueTask.FromResult<byte[]>([80]))
        );
        service.AddCharacteristic(
            0xFF01,
            GattProperty.Write | GattProperty.WriteWithoutResponse,
            onWrite: onWrite ?? ((_, _, _) => ValueTask.FromResult(GattProtocolStatus.Success))
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        controller.StartRecording();
        return adapter;
    }

    [Fact]
    public async Task ACentral_DiscoversTheGapAndGattServicesFirst_AndThenTheHostedServices()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        // Read By Group Type of primary services, then the characteristics and descriptors of the battery service
        byte[] services = await central.RequestAsync(0x10, 0x01, 0x00, 0xFF, 0xFF, 0x00, 0x28);
        byte[] characteristics = await central.RequestAsync(0x08, Battery, 0x00, 0xFF, 0xFF, 0x03, 0x28);
        byte[] descriptors = await central.RequestAsync(0x04, LevelCccd, 0x00, LevelCccd, 0x00);

        Convert.ToHexString(services).ShouldBe("1106" + "010005000018" + "06000B000118" + "0C0011000F18");
        Convert.ToHexString(characteristics).ShouldBe("0907" + "0D00120E00192A" + "10000C110001FF");
        Convert.ToHexString(descriptors).ShouldBe("0501" + "0F00" + "0229");
    }

    [Fact]
    public async Task AReadOfAHostedCharacteristic_IsAnsweredByTheAppsHandler()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] answer = await central.RequestAsync(0x0A, Level, 0x00);

        answer.ShouldBe([0x0B, 80]);
    }

    [Fact]
    public async Task TheGapService_ServesTheDeviceNameAndAppearance()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        adapter.Peripheral.DeviceName = "Sensor";
        adapter.Peripheral.Appearance = AppearanceValues.Phone;
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] name = await central.RequestAsync(0x0A, 0x03, 0x00);
        byte[] appearance = await central.RequestAsync(0x0A, 0x05, 0x00);

        name.ShouldBe([0x0B, .. "Sensor"u8.ToArray()]);
        appearance.ShouldBe([0x0B, (byte)AppearanceValues.Phone, (byte)((ushort)AppearanceValues.Phone >> 8)]);
    }

    [Fact]
    public async Task AWriteRequest_ReachesTheAppsHandler_AndItsStatusIsTheAnswer()
    {
        await using var controller = new FakeController();
        List<byte[]> written = [];
        await using BleAdapter adapter = await HostAsync(controller, onWrite: (_, value, _) =>
        {
            written.Add(value.ToArray());
            return ValueTask.FromResult(
                value.Span[0] == 0xFF ? GattProtocolStatus.WriteRequestRejected : GattProtocolStatus.Success
            );
        });
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] accepted = await central.RequestAsync(0x12, Control, 0x00, 0x01);
        byte[] rejected = await central.RequestAsync(0x12, Control, 0x00, 0xFF);

        accepted.ShouldBe([0x13]);
        rejected.ShouldBe([0x01, 0x12, Control, 0x00, (byte)GattProtocolStatus.WriteRequestRejected]);
        written.Select(Convert.ToHexString).ShouldBe(["01", "FF"]);
    }

    [Fact]
    public async Task AWriteCommand_ReachesTheAppsHandler_WithoutAnAnswer()
    {
        await using var controller = new FakeController();
        var written = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await HostAsync(controller, onWrite: (_, value, _) =>
        {
            written.TrySetResult(value.ToArray());
            return ValueTask.FromResult(GattProtocolStatus.Success);
        });
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        await central.SendAsync(0x52, Control, 0x00, 0x07);

        (await written.Task.WaitAsync(Token)).ShouldBe([0x07]);
        // A read afterwards is the next thing the central gets
        (await central.RequestAsync(0x0A, Level, 0x00)).ShouldBe([0x0B, 80]);
    }

    [Fact]
    public async Task WritingAReadOnlyCharacteristic_IsNotPermitted()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] answer = await central.RequestAsync(0x12, Level, 0x00, 0x01);

        answer.ShouldBe([0x01, 0x12, Level, 0x00, 0x03]);
    }

    [Fact]
    public async Task AnUnsupportedRequest_IsAnsweredAsNotSupported()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        // Prepare Write: long writes are not supported
        byte[] answer = await central.RequestAsync(0x16, Control, 0x00, 0x00, 0x00, 0x01);

        answer[0].ShouldBe((byte)0x01);
        answer[1].ShouldBe((byte)0x16);
        answer[^1].ShouldBe((byte)0x06);
    }

    [Fact]
    public async Task AValueLongerThanOneAnswer_IsReadInPartsWithReadBlob()
    {
        await using var controller = new FakeController();
        byte[] value = [.. Enumerable.Range(0, 40).Select(i => (byte)i)];
        var reads = 0;
        await using BleAdapter adapter = await HostAsync(controller, onRead: (_, _) =>
        {
            reads++;
            return ValueTask.FromResult(value);
        });
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        // At the default MTU an answer carries 22 bytes; the parts end with an empty one where the value ends
        byte[] first = await central.RequestAsync(0x0A, Level, 0x00);
        byte[] second = await central.RequestAsync(0x0C, Level, 0x00, 22, 0x00);
        byte[] end = await central.RequestAsync(0x0C, Level, 0x00, 40, 0x00);
        byte[] beyond = await central.RequestAsync(0x0C, Level, 0x00, 41, 0x00);

        first.ShouldBe([0x0B, .. value[..22]]);
        second.ShouldBe([0x0D, .. value[22..]]);
        end.ShouldBe([0x0D]);
        beyond.ShouldBe([0x01, 0x0C, Level, 0x00, 0x07]);
        // The parts come from one answer of the app, so they belong to the same value
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task ANewRead_AsksTheAppAgain_OnceTheLongReadBeforeItEnded()
    {
        await using var controller = new FakeController();
        byte[] value = [.. Enumerable.Repeat((byte)1, 40)];
        await using BleAdapter adapter = await HostAsync(controller, onRead: (_, _) => ValueTask.FromResult(value));
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        await central.RequestAsync(0x0A, Level, 0x00);
        await central.RequestAsync(0x0C, Level, 0x00, 22, 0x00);
        value = [.. Enumerable.Repeat((byte)2, 40)];

        // Read Blob at offset 0 starts a new read
        byte[] answer = await central.RequestAsync(0x0C, Level, 0x00, 0, 0x00);

        answer.ShouldBe([0x0D, .. value[..22]]);
    }

    [Theory]
    [InlineData(new byte[] { 0x0A, Level, 0x00 }, 22)]
    [InlineData(new byte[] { 0x0C, Level, 0x00, 0, 0x00 }, 22)]
    [InlineData(new byte[] { 0x08, Level, 0x00, Level, 0x00, 0x19, 0x2A }, 19)]
    public async Task AValueThatExactlyFillsTheFirstPart_EndsWithTheSameValue(byte[] firstRequest, byte partLength)
    {
        await using var controller = new FakeController();
        byte[] value = [.. Enumerable.Repeat((byte)1, partLength)];
        var reads = 0;
        await using BleAdapter adapter = await HostAsync(controller, onRead: (_, _) =>
        {
            reads++;
            return ValueTask.FromResult(value);
        });
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        await central.RequestAsync(firstRequest);
        value = [.. Enumerable.Repeat((byte)2, 44)];

        // A full part may not be the last, so the central asks where it ended
        byte[] end = await central.RequestAsync(0x0C, Level, 0x00, partLength, 0x00);

        end.ShouldBe([0x0D]);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task ReadBlob_ContinuesTheValueThatReadByTypeStartedWith()
    {
        await using var controller = new FakeController();
        byte[] value = [.. Enumerable.Repeat((byte)1, 40)];
        await using BleAdapter adapter = await HostAsync(controller, onRead: (_, _) => ValueTask.FromResult(value));
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        await central.RequestAsync(0x0A, Level, 0x00);
        value = [.. Enumerable.Repeat((byte)2, 40)];

        // Read By Type answers MTU - 4 = 19 bytes of the value
        byte[] byType = await central.RequestAsync(0x08, Level, 0x00, Level, 0x00, 0x19, 0x2A);
        value = [.. Enumerable.Repeat((byte)3, 40)];
        byte[] rest = await central.RequestAsync(0x0C, Level, 0x00, 19, 0x00);

        byType[4].ShouldBe((byte)2);
        rest.ShouldBe([0x0D, .. Enumerable.Repeat((byte)2, 21)]);
    }

    [Fact]
    public async Task ALongReadThatStartsWithReadBlob_AsksTheAppOnce()
    {
        await using var controller = new FakeController();
        var reads = 0;
        await using BleAdapter adapter = await HostAsync(controller, onRead: (_, _) =>
            ValueTask.FromResult<byte[]>([.. Enumerable.Repeat((byte)++reads, 40)])
        );
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] first = await central.RequestAsync(0x0C, Level, 0x00, 0, 0x00);
        byte[] second = await central.RequestAsync(0x0C, Level, 0x00, 22, 0x00);

        first[1].ShouldBe((byte)1);
        second[1].ShouldBe((byte)1);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task AWrite_EndsALongRead_SoTheNextPartComesFromTheNewValue()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        byte[] value = [.. Enumerable.Repeat((byte)1, 40)];
        var service = new LocalGattServiceBuilder(0x180F);
        service.AddCharacteristic(
            0xFF02,
            GattProperty.Read | GattProperty.Write,
            onRead: (_, _) => ValueTask.FromResult(value),
            onWrite: (_, written, _) =>
            {
                value = [.. Enumerable.Repeat(written.Span[0], 40)];
                return ValueTask.FromResult(GattProtocolStatus.Success);
            }
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        // The service's characteristic value follows the GAP and GATT services, as for the battery level
        await central.RequestAsync(0x0A, Level, 0x00);

        await central.RequestAsync(0x12, Level, 0x00, 7);
        byte[] rest = await central.RequestAsync(0x0C, Level, 0x00, 22, 0x00);

        rest.ShouldBe([0x0D, .. Enumerable.Repeat((byte)7, 18)]);
    }

    [Fact]
    public async Task ACentralThatTurnsNotificationsOn_GetsThem_AndOthersDoNot()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var subscribed = new FakeCentral(controller, 0x0001);
        var other = new FakeCentral(controller, 0x0002);
        await subscribed.ConnectAsync();
        await other.ConnectAsync();

        (await subscribed.RequestAsync(0x12, LevelCccd, 0x00, 0x01, 0x00)).ShouldBe([0x13]);
        // The core learned of the subscription before the write was answered
        await _level!.NotifyAllAsync(new byte[] { 79 }, Token);

        (ushort handle, byte[] value) = await subscribed.NextNotificationAsync();
        handle.ShouldBe(Level);
        value.ShouldBe([79]);
        (await other.RequestAsync(0x0A, LevelCccd, 0x00)).ShouldBe([0x0B, 0x00, 0x00]);
        other.Notifications.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACentralThatAsksForALargerMtu_GetsNotificationsUpToTheLongestAttributeValue()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);
        await central.RequestAsync(0x12, LevelCccd, 0x00, 0x01, 0x00);
        byte[] longest = [.. Enumerable.Range(0, 512).Select(i => (byte)i)];

        connected.MaxNotificationLength.ShouldBe(20);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await _level!.NotifyAsync(connected, longest, Token)
        );
        // An MTU of 517 has room for 514 bytes, but an attribute value has at most 512
        await central.RequestAsync(0x02, 0x05, 0x02);
        connected.MaxNotificationLength.ShouldBe(512);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await _level!.NotifyAsync(connected, new byte[513], Token)
        );
        await _level!.NotifyAsync(connected, longest, Token);

        (await central.NextNotificationAsync()).Value.ShouldBe(longest);
    }

    [Fact]
    public async Task ACentralThatDisconnects_EndsItsConnection()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);

        await central.DisconnectAsync();

        (await connected.Disconnected).Reason.ShouldBe(DisconnectReason.RemoteRequest);
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
    }

    [Fact]
    public async Task DisconnectingACentral_TakesTheLinkDown()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);

        await connected.DisconnectAsync(Token);

        (await connected.Disconnected).Reason.ShouldBe(DisconnectReason.LocalRequest);
        controller.Commands.ShouldContain(Hci.Package.HciOpCode.HCI_Disconnect);
    }

    [Fact]
    public async Task DisconnectingACentralThatDoesNotAcknowledge_WaitsUntilItsSupervisionTimeoutEndsTheLink()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HostAsync(controller, time: time);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);
        // The central moves the link to a 20 s supervision timeout, longer than any command takes
        await controller.PushAsync(
            HciMessage.LeEventToHost(
                new HciLeConnectionUpdateCompleteEvent
                {
                    SubEventCode = HciLeMetaSubEventType.HCI_LE_Connection_Update_Complete,
                    Status = HciCommandStatus.Success,
                    ConnectionHandle = central.Handle,
                    ConnectionInterval = 0x0028,
                    PeripheralLatency = 0x0000,
                    SupervisionTimeout = 0x07D0,
                }
            )
        );
        controller.Hold(HciOpCode.HCI_Disconnect);

        Task disconnecting = connected.DisconnectAsync(Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        // Within the command timeout first, so the host is waiting for the link to end before the clock passes it
        time.Advance(TimeSpan.FromSeconds(4));
        await Task.Delay(50, Token);
        time.Advance(TimeSpan.FromSeconds(16));
        await Task.Delay(50, Token);
        disconnecting.IsCompleted.ShouldBeFalse();
        // The controller gives up on the acknowledgement once the supervision timeout ran out
        await central.DisconnectAsync(HciCommandStatus.ConnectionTimeout);

        await disconnecting;
        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACentralThatDidNotTurnNotificationsOn_GetsNoneSentToItDirectly()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);

        await _level!.NotifyAsync(connected, new byte[] { 1 }, Token);
        (await central.RequestAsync(0x12, LevelCccd, 0x00, 0x01, 0x00)).ShouldBe([0x13]);
        await _level.NotifyAsync(connected, new byte[] { 2 }, Token);
        (await central.RequestAsync(0x12, LevelCccd, 0x00, 0x00, 0x00)).ShouldBe([0x13]);
        await _level.NotifyAsync(connected, new byte[] { 3 }, Token);
        // A read shows whatever came before it
        await central.RequestAsync(0x0A, Level, 0x00);

        central.Notifications.Select(n => n.Value[0]).ShouldBe([(byte)2]);
    }

    [Fact]
    public async Task ACccdValueTheCharacteristicDoesNotSupport_IsRejected_AndLeavesTheCccdAsItWas()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        // Indications on a characteristic that only notifies
        byte[] answer = await central.RequestAsync(0x12, LevelCccd, 0x00, 0x02, 0x00);

        answer.ShouldBe([0x01, 0x12, LevelCccd, 0x00, 0xFD]);
        (await central.RequestAsync(0x0A, LevelCccd, 0x00)).ShouldBe([0x0B, 0x00, 0x00]);
    }

    [Fact]
    public async Task ATypeIn128Bits_FindsTheSameAttributes()
    {
        await using var controller = new FakeController();
        BleUuid custom = BleUuid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E", null);
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using BleAdapter owned = adapter;
        var service = new LocalGattServiceBuilder(0x180F);
        service.AddCharacteristic(custom, GattProperty.Read, onRead: (_, _) => ValueTask.FromResult<byte[]>([42]));
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] byCustomType = await central.RequestAsync([0x08, 0x01, 0x00, 0xFF, 0xFF, .. custom.ToByteArray()]);
        // The characteristic declaration type 0x2803 in its 128-bit form
        byte[] declarationType = Convert.FromHexString("FB349B5F80000080001000000328" + "0000");
        byte[] byLongDeclarationType = await central.RequestAsync([
            0x08,
            Battery,
            0x00,
            0xFF,
            0xFF,
            .. declarationType,
        ]);

        byCustomType.ShouldBe([0x09, 0x03, 0x0E, 0x00, 42]);
        byLongDeclarationType[0].ShouldBe((byte)0x09);
    }

    [Fact]
    public async Task A32BitUuid_IsSentIn128Bits()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using BleAdapter owned = adapter;
        var service = new LocalGattServiceBuilder(BleUuid.FromUInt32(0x12345678));
        service.AddCharacteristic(BleUuid.FromUInt32(0x12345679), GattProperty.Read, onRead: (_, _) =>
            ValueTask.FromResult<byte[]>([1])
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] services = await central.RequestAsync(0x10, Battery, 0x00, 0xFF, 0xFF, 0x00, 0x28);
        byte[] characteristics = await central.RequestAsync(0x08, Battery, 0x00, 0xFF, 0xFF, 0x03, 0x28);
        byte[] information = await central.RequestAsync(0x04, 0x0E, 0x00, 0x0E, 0x00);

        services[..2].ShouldBe([0x11, 4 + 16]);
        BleUuid.Read(services.AsSpan(6, 16)).Value.ShouldBe(BleUuid.FromUInt32(0x12345678).Value);
        characteristics[..2].ShouldBe([0x09, 2 + 3 + 16]);
        information[..2].ShouldBe([0x05, 0x02]);
        BleUuid.Read(information.AsSpan(4, 16)).Value.ShouldBe(BleUuid.FromUInt32(0x12345679).Value);
    }

    [Fact]
    public async Task FindByTypeValue_FindsAValueTheAppAnswersFor()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        // Battery level 0x2A19 with the value 80
        byte[] answer = await central.RequestAsync(0x06, 0x01, 0x00, 0xFF, 0xFF, 0x19, 0x2A, 80);

        answer.ShouldBe([0x07, Level, 0x00, Level, 0x00]);
    }

    [Fact]
    public async Task FindByTypeValue_FindsAServiceByItsUuidInEitherWidth()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        // Primary service 0x2800 with the value Battery 0x180F, as 16 bits and as the 128-bit Bluetooth base UUID
        byte[] battery128 =
        [
            0xFB,
            0x34,
            0x9B,
            0x5F,
            0x80,
            0x00,
            0x00,
            0x80,
            0x00,
            0x10,
            0x00,
            0x00,
            0x0F,
            0x18,
            0x00,
            0x00,
        ];

        byte[] by16 = await central.RequestAsync(0x06, 0x01, 0x00, 0xFF, 0xFF, 0x00, 0x28, 0x0F, 0x18);
        byte[] by128 = await central.RequestAsync([0x06, 0x01, 0x00, 0xFF, 0xFF, 0x00, 0x28, .. battery128]);

        by16[0].ShouldBe((byte)0x07);
        by128.ShouldBe(by16);
    }

    [Theory]
    [InlineData(0x10)]
    [InlineData(0x08)]
    [InlineData(0x06)]
    public async Task ADiscoveryStartingAtHandleZero_IsAnInvalidHandle(byte opCode)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        byte[] request =
            opCode == 0x06
                ? [opCode, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x28, 0x0F, 0x18]
                : [opCode, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x28];

        byte[] answer = await central.RequestAsync(request);

        answer.ShouldBe([0x01, opCode, 0x00, 0x00, 0x01]);
    }

    [Fact]
    public async Task ReadMultipleVariable_IsAnsweredAsNotSupported()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] answer = await central.RequestAsync(0x20, Level, 0x00, LevelCccd, 0x00);

        answer.ShouldBe([0x01, 0x20, 0x00, 0x00, 0x06]);
    }

    [Theory]
    [InlineData("02")] // Exchange MTU
    [InlineData("0205")]
    [InlineData("02640000")]
    [InlineData("04")] // Find Information
    [InlineData("040100FF")]
    [InlineData("040100FFFF00")]
    [InlineData("06")] // Find By Type Value; its value may be empty
    [InlineData("060100FFFF00")]
    [InlineData("08")] // Read By Type, whose type has 2 or 16 bytes
    [InlineData("080100FFFF03")]
    [InlineData("080100FFFF032800")]
    [InlineData("080100FFFFFB349B5F8000008000100000032800")]
    [InlineData("0A")] // Read
    [InlineData("0A01")]
    [InlineData("0A0200FF")]
    [InlineData("0C")] // Read Blob
    [InlineData("0C0200")]
    [InlineData("0C020000")]
    [InlineData("0C02000000FF")]
    [InlineData("10")] // Read By Group Type, whose type has 2 or 16 bytes
    [InlineData("100100FFFF00")]
    [InlineData("100100FFFF002800")]
    [InlineData("100100FFFFFB349B5F8000008000100000002800")]
    [InlineData("12")] // Write; its value may be empty
    [InlineData("1211")]
    public async Task ARequestWhoseLengthDoesNotFitItsFields_IsAnInvalidPdu(string request)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] answer = await central.RequestAsync(Convert.FromHexString(request));

        Convert.ToHexString(answer).ShouldBe($"01{request[..2]}000004");
        // The link still serves the next request
        (await central.RequestAsync(0x0A, Level, 0x00)).ShouldBe([0x0B, 80]);
    }

    [Theory]
    [InlineData("121100", "13")] // Write
    [InlineData("060100FFFF0028", "010601000A")] // Find By Type Value, which finds no service without a UUID
    public async Task ARequestWithAnEmptyValue_IsServed(string request, string expected)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] answer = await central.RequestAsync(Convert.FromHexString(request));

        Convert.ToHexString(answer).ShouldBe(expected);
    }

    [Theory]
    [InlineData(new byte[] { 0x0A, Level, 0x00 })]
    [InlineData(new byte[] { 0x0C, Level, 0x00, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x08, Level, 0x00, Level, 0x00, 0x19, 0x2A })]
    [InlineData(new byte[] { 0x06, 0x01, 0x00, 0xFF, 0xFF, 0x19, 0x2A, 80 })]
    [InlineData(new byte[] { 0x12, Control, 0x00, 0x01 })]
    public async Task ARequestWhoseHandlerTakesLongerThanTheAttTimeout_GetsNoAnswer_AndTheLinkIsTakenDown(
        byte[] request
    )
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await HostAsync(
            controller,
            onRead: async (_, _) =>
            {
                running.TrySetResult();
                await release.Task;
                return [80];
            },
            onWrite: async (_, _, _) =>
            {
                running.TrySetResult();
                await release.Task;
                return GattProtocolStatus.Success;
            },
            time: time
        );
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);
        await central.RequestAsync(0x12, LevelCccd, 0x00, 0x01, 0x00);
        // The link stays up for a while after the timeout, as with a central that acknowledges the disconnect late
        controller.Hold(HciOpCode.HCI_Disconnect);

        await central.SendAsync(request);
        await running.Task.WaitAsync(Token);
        time.Advance(TimeSpan.FromSeconds(29));
        bool disconnectedEarly = controller.Commands.Contains(HciOpCode.HCI_Disconnect);
        time.Advance(TimeSpan.FromSeconds(1));
        release.SetResult();
        Exception? notifyError = await Record.ExceptionAsync(async () =>
            await _level!.NotifyAsync(connected, new byte[] { 1 }, Token)
        );
        // An answer would be sent within this time
        await Task.Delay(100, Token);
        bool sentAnything = central.HasPending;

        // The link ends before anything is asserted, so a failure cannot hang the adapter's disposal
        bool disconnectRequested = await IsDisconnectSentAsync(controller);
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        await central.DisconnectAsync(HciCommandStatus.ConnectionTerminatedByLocalHost);
        DisconnectInfo info = await connected.Disconnected.WaitAsync(TimeSpan.FromSeconds(5), Token);

        disconnectedEarly.ShouldBeFalse();
        sentAnything.ShouldBeFalse();
        disconnectRequested.ShouldBeTrue();
        info.Reason.ShouldBe(DisconnectReason.AttTimeout);
        notifyError.ShouldBeOfType<BleDisconnectedException>().Info.Reason.ShouldBe(DisconnectReason.AttTimeout);
    }

    [Fact]
    public async Task AnAnswerAndANotificationThatWaitForABufferAtTheAttTimeout_AreNeverSent()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        await using BleAdapter adapter = await HostAsync(controller, time: time);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = await WaitForCentralAsync(adapter);
        await central.RequestAsync(0x12, LevelCccd, 0x00, 0x01, 0x00);
        controller.Hold(HciOpCode.HCI_Disconnect);
        controller.CompletePacketsAutomatically = false;
        // The controller has 3 buffers
        for (byte i = 0; i < 3; i++)
            await _level!.NotifyAsync(connected, new[] { i }, Token);

        Task waiting = _level!.NotifyAsync(connected, new byte[] { 3 }, Token).AsTask();
        // The CCCD is answered on the read loop, so its answer is queued when the clock moves
        await central.SendAsync(0x0A, LevelCccd, 0x00);
        time.Advance(TimeSpan.FromSeconds(30));
        Exception? notifyError = await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), Token));
        bool disconnectRequested = await IsDisconnectSentAsync(controller);
        await controller.CompletePacketsAsync(central.Handle, 3);
        await Task.Delay(100, Token);
        for (var i = 0; i < 3; i++)
            await central.NextNotificationAsync();
        bool sentMore = central.HasPending;
        await controller.PushAsync(FakeController.CommandStatus(HciOpCode.HCI_Disconnect));
        await central.DisconnectAsync(HciCommandStatus.ConnectionTerminatedByLocalHost);
        await connected.Disconnected.WaitAsync(TimeSpan.FromSeconds(5), Token);

        disconnectRequested.ShouldBeTrue();
        sentMore.ShouldBeFalse();
        notifyError.ShouldBeOfType<BleDisconnectedException>().Info.Reason.ShouldBe(DisconnectReason.AttTimeout);
    }

    /// <summary> The disconnect is sent on its own, so it may come right after what it ends </summary>
    private static async Task<bool> IsDisconnectSentAsync(FakeController controller)
    {
        Task sent = controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        return await Task.WhenAny(sent, Task.Delay(TimeSpan.FromSeconds(5), Token)) == sent;
    }

    [Fact]
    public async Task AnAnswerThatWaitsForABufferAsTheTransportFails_LeavesNoUnobservedException()
    {
        // Other tests run at the same time, so only what this failure caused counts
        var reason = new IOException("The serial port is gone");
        var found = new ConcurrentQueue<Exception>();
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await RunAsync();
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        found.ShouldBeEmpty();

        // In a method of its own, so nothing keeps the failed task alive
        async Task RunAsync()
        {
            await using var controller = new FakeController();
            await using BleAdapter adapter = await HostAsync(controller);
            LocalGattCharacteristic level = _level.ShouldNotBeNull();
            var central = new FakeCentral(controller, 0x0001);
            await central.ConnectAsync();
            ConnectedCentral connected = await WaitForCentralAsync(adapter);
            await central.RequestAsync(0x12, LevelCccd, 0x00, 0x01, 0x00);
            controller.CompletePacketsAutomatically = false;
            // The controller has 3 buffers
            for (byte i = 0; i < 3; i++)
                await level.NotifyAsync(connected, new[] { i }, Token);
            // The CCCD is answered on the read loop, so its answer is queued when the transport fails
            await central.SendAsync(0x0A, LevelCccd, 0x00);

            controller.Fail(reason);

            await connected.Disconnected.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            foreach (Exception exception in args.Exception.Flatten().InnerExceptions)
            {
                if (ReferenceEquals(exception.GetBaseException(), reason))
                    found.Enqueue(exception);
            }
        }
    }

    [Fact]
    public async Task ARequestAnsweredInTime_LeavesTheLinkUp_AlsoWhenTheNextOneIsStillRunningAtItsTimeout()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider();
        var reads = 0;
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await HostAsync(
            controller,
            onRead: (_, _) =>
            {
                if (++reads == 1)
                    return ValueTask.FromResult<byte[]>([1]);
                running.SetResult();
                return new ValueTask<byte[]>(release.Task);
            },
            time: time
        );
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        await central.RequestAsync(0x0A, Level, 0x00);
        time.Advance(TimeSpan.FromSeconds(20));
        await central.SendAsync(0x0A, Level, 0x00);
        await running.Task.WaitAsync(Token);
        time.Advance(TimeSpan.FromSeconds(20));
        release.SetResult([2]);

        (await central.NextAnswerAsync()).ShouldBe([0x0B, 2]);
        controller.Commands.ShouldNotContain(HciOpCode.HCI_Disconnect);
    }

    [Fact]
    public async Task ARequestSentBeforeTheAnswerToTheLastOne_IsIgnored()
    {
        await using var controller = new FakeController();
        var reads = 0;
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using BleAdapter adapter = await HostAsync(controller, onRead: (_, _) =>
        {
            reads++;
            return new ValueTask<byte[]>(release.Task);
        });
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        await central.SendAsync(0x0A, Level, 0x00);
        await central.SendAsync(0x0A, Level, 0x00);
        await central.SendAsync(0x0A, LevelCccd, 0x00);
        release.SetResult([80]);
        byte[] first = await central.NextAnswerAsync();
        byte[] afterwards = await central.RequestAsync(0x0A, LevelCccd, 0x00);

        first.ShouldBe([0x0B, 80]);
        afterwards.ShouldBe([0x0B, 0x00, 0x00]);
        reads.ShouldBe(1);
        central.HasPending.ShouldBeFalse();
    }

    [Fact]
    public async Task ACentralThatConnectsAfterTheTransportFailed_IsNotAdmitted()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HostAsync(controller);
        controller.Fail(new IOException("The serial port is gone"));

        await new FakeCentral(controller, 0x0001).ConnectAsync();

        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
    }

    private static async Task<ConnectedCentral> WaitForCentralAsync(BleAdapter adapter)
    {
        await WaitUntilAsync(() => adapter.Peripheral.ConnectedCentrals.Count == 1);
        return adapter.Peripheral.ConnectedCentrals[0];
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
            await Task.Delay(5, Token);
    }
}
