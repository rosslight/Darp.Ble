using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> How a central that caches what it discovered learns of a change: Service Changed and the Database Hash </summary>
public sealed class ServiceChangedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // GAP: service 1, device name 2-3, appearance 4-5. GATT: service 6, Service Changed 7-8 with its CCCD 9,
    // Database Hash 10-11
    private const byte ServiceChanged = 0x08;
    private const byte ServiceChangedCccd = 0x09;
    private const byte DatabaseHash = 0x0B;

    [Fact]
    public async Task ACentral_ThatTurnedIndicationsOn_LearnsOfEveryAddedService_OneIndicationAtATime()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] notifications = await central.RequestAsync(0x12, ServiceChangedCccd, 0x00, 0x01, 0x00);
        byte[] indications = await central.RequestAsync(0x12, ServiceChangedCccd, 0x00, 0x02, 0x00);
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token);
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180A), Token);
        byte[] first = await central.NextAnswerAsync();
        bool secondBeforeConfirmation = central.HasPending;
        await central.SendAsync(0x1E);
        byte[] second = await central.NextAnswerAsync();
        await central.SendAsync(0x1E);
        // A third indication would come before the answer
        byte[] afterwards = await central.RequestAsync(0x0A, ServiceChangedCccd, 0x00);

        // Service Changed only indicates
        notifications.ShouldBe([0x01, 0x12, ServiceChangedCccd, 0x00, 0xFD]);
        indications.ShouldBe([0x13]);
        // Handle Value Indication over every handle
        first.ShouldBe([0x1D, ServiceChanged, 0x00, 0x01, 0x00, 0xFF, 0xFF]);
        secondBeforeConfirmation.ShouldBeFalse();
        second.ShouldBe(first);
        afterwards.ShouldBe([0x0B, 0x02, 0x00]);
    }

    [Fact]
    public async Task ACentral_ThatNeverConfirms_IsDisconnectedAfterTheAttTimeout()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();
        ConnectedCentral connected = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        await central.RequestAsync(0x12, ServiceChangedCccd, 0x00, 0x02, 0x00);
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token);
        await central.NextAnswerAsync();
        time.Advance(TimeSpan.FromSeconds(29));
        bool connectedBefore = !connected.Disconnected.IsCompleted;
        time.Advance(TimeSpan.FromSeconds(1));

        connectedBefore.ShouldBeTrue();
        (await connected.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.AttTimeout);
        controller.Commands.ShouldContain(HciOpCode.HCI_Disconnect);
    }

    [Fact]
    public async Task TheDatabaseHash_IsTheAesCmacOfTheDeclarationsAndDescriptors()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        var central = new FakeCentral(controller, 0x0001);
        await central.ConnectAsync();

        byte[] answer = await central.RequestAsync(0x0A, DatabaseHash, 0x00);

        // AES-CMAC with a zero key over the handle, type and value of each declaration and the handle and type of the
        // CCCD, in handle order (Core 6.0, Vol 3, Part G, 7.3):
        // 010000280018 02000328020300002A 04000328020500012A 060000280118 07000328200800052A 09000229 0A000328020B002A2B
        // computed separately, least significant byte first
        answer.ShouldBe([0x0B, .. Convert.FromHexString("3BF4CA3F1A967566745F943BD3CB5523")]);
    }
}
