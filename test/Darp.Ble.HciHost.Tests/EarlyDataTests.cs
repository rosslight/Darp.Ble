using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// Data and events may take separate ways to the host, so the first data of a link can arrive before the event that
/// reports the link, and the last data after the event that reports its end
/// </summary>
public sealed class EarlyDataTests
{
    private const ushort Handle = 0x0001;
    private const ushort OtherHandle = 0x0002;
    private const int DroppedWarning = 2092;

    // How long data waits for its link, and how many packets do
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(1);
    private const int Room = 32;

    // An MTU request of 100 bytes
    private static readonly byte[] MtuRequest = [(byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00];

    // The value of the device name, after the GAP service and its declaration
    private static readonly byte[] NameRequest = [(byte)AttOpCode.ATT_READ_REQ, 0x03, 0x00];

    [Fact]
    public async Task ARequestThatOvertakesItsConnectionComplete_IsAnswered()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);

        await central.SendAsync(MtuRequest);
        time.Advance(Patience - Moment);
        await central.ConnectAsync();

        AnswersTo(controller, Handle).ShouldBe([AttOpCode.ATT_EXCHANGE_MTU_RSP]);
        logger.Entries.ShouldNotContain(entry => entry.EventId.Id == DroppedWarning);
    }

    /// <summary> Also for a link the controller reports with the first event, and as a central, whose peripheral may ask too </summary>
    [Fact]
    public async Task ARequestOfAPeripheralThatOvertakesItsConnectionComplete_IsAnswered()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        Task connecting = adapter.Central.ConnectAsync(
            HciAdapter.Peer,
            cancellationToken: TestContext.Current.CancellationToken
        );
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);

        await controller.PushAsync(HciMessages.AttToHost(Handle, MtuRequest));
        await controller.PushAsync(HciAdapter.FirstConnectionComplete(Handle));

        // The host asks for the MTU itself too
        AnswersTo(controller, Handle).ShouldContain(AttOpCode.ATT_EXCHANGE_MTU_RSP);
        controller.Fail(new IOException("The dongle was unplugged"));
        await Should.ThrowAsync<BleException>(() => connecting);
    }

    [Fact]
    public async Task ARequestWhoseFirstPacketOvertakesTheConnectionComplete_IsAnswered()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);

        // The L2CAP header, then the MTU request as a continuing fragment
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("0120" + "0400" + "03000400")));
        await new FakeCentral(controller, Handle).ConnectAsync();
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("0110" + "0300" + "026400")));

        AnswersTo(controller, Handle).ShouldBe([AttOpCode.ATT_EXCHANGE_MTU_RSP]);
    }

    /// <summary> The controller splits the requests into packets; one request comes only after the link was reported </summary>
    [Fact]
    public async Task EarlyData_IsDeliveredInOrder_AndOnlyToItsLink()
    {
        await using var controller = new FakeController { AclToHostLength = 5 };
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);
        var other = new FakeCentral(controller, OtherHandle);

        await central.SendAsync(NameRequest);
        await other.SendAsync(NameRequest);
        await central.SendAsync(MtuRequest);
        // A failed attempt has no link and changes nothing
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, HciCommandStatus.UnknownConnectionIdentifier));
        await central.ConnectAsync();
        await central.SendAsync(NameRequest);

        AnswersTo(controller, Handle)
            .ShouldBe([AttOpCode.ATT_READ_RSP, AttOpCode.ATT_EXCHANGE_MTU_RSP, AttOpCode.ATT_READ_RSP]);
        AnswersTo(controller, OtherHandle).ShouldBeEmpty();
        await other.ConnectAsync();
        AnswersTo(controller, OtherHandle).ShouldBe([AttOpCode.ATT_READ_RSP]);
    }

    /// <summary> Which of the two links it belongs to cannot be told, so it goes to neither </summary>
    [Fact]
    public async Task DataSoonAfterTheEndOfALink_DoesNotReachTheNextLinkOnTheHandle()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        var old = new FakeCentral(controller, Handle);
        await old.ConnectAsync();
        await old.DisconnectAsync();

        await old.SendAsync(MtuRequest);
        time.Advance(Patience - Moment);
        await old.SendAsync(MtuRequest);
        var next = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await next.ConnectAsync();

        AnswersTo(controller, Handle).ShouldBeEmpty();
        logger.Entries.Count(entry => entry.EventId.Id == DroppedWarning).ShouldBe(2);
    }

    [Fact]
    public async Task ARequestThatOvertakesItsConnectionComplete_IsAnswered_OnTheHandleOfALinkThatEndedEarlier()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        using var unplug = new Unplug(controller);
        var old = new FakeCentral(controller, Handle);
        await old.ConnectAsync();
        await old.DisconnectAsync();
        time.Advance(Patience);

        var next = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await next.SendAsync(MtuRequest);
        await next.ConnectAsync();

        AnswersTo(controller, Handle).ShouldBe([AttOpCode.ATT_EXCHANGE_MTU_RSP]);
    }

    /// <summary> The host never learned of that link, but events keep their order, so the data is from before its end </summary>
    [Fact]
    public async Task DataOfALinkOnlyItsEndIsReportedOf_DoesNotReachTheNextLinkOnTheHandle()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        var unknown = new FakeCentral(controller, Handle);

        await unknown.SendAsync(MtuRequest);
        await unknown.DisconnectAsync();
        await new FakeCentral(controller, Handle, HciAdapter.Peer).ConnectAsync();

        AnswersTo(controller, Handle).ShouldBeEmpty();
    }

    /// <summary> No link comes up before the host is set up </summary>
    [Fact]
    public async Task DataOfALinkFromBeforeTheAdapterOpened_DoesNotReachTheNextLinkOnTheHandle()
    {
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_LE_Set_Event_Mask, _ =>
            [HciMessages.AttToHost(Handle, MtuRequest), HciMessage.CommandCompleteEventToHost("01012000")]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);

        await new FakeCentral(controller, Handle).ConnectAsync();

        AnswersTo(controller, Handle).ShouldBeEmpty();
    }

    [Fact]
    public async Task DataThatGetsNoLinkInTime_IsDropped()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);

        await central.SendAsync(MtuRequest);
        time.Advance(Patience);
        await central.ConnectAsync();

        AnswersTo(controller, Handle).ShouldBeEmpty();
        logger.Entries.Count(entry => entry.EventId.Id == DroppedWarning).ShouldBe(1);
    }

    /// <summary> The room is shared by all handles, so a controller cannot take more with many of them </summary>
    [Fact]
    public async Task EarlyData_TakesOnlySoMuchRoom()
    {
        await using var controller = new FakeController();
        // 64 buffers, so every answer goes out at once
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Buffer_Size_V1, "01022000FB0040");
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        using var unplug = new Unplug(controller);
        var central = new FakeCentral(controller, Handle);
        var other = new FakeCentral(controller, OtherHandle);

        for (var i = 0; i < Room; i++)
        {
            await central.SendAsync(MtuRequest);
            await other.SendAsync(MtuRequest);
        }
        await central.ConnectAsync();
        await other.ConnectAsync();

        AnswersTo(controller, Handle).Count.ShouldBe(Room / 2);
        AnswersTo(controller, OtherHandle).Count.ShouldBe(Room / 2);
    }

    /// <summary> The opcodes the host answered the peer of a link with </summary>
    private static IReadOnlyList<AttOpCode> AnswersTo(FakeController controller, ushort handle) =>
        [
            .. controller
                .AclPackets.Where(sent => sent.Handle == handle)
                // ACL header (4) and L2CAP header (4) go before the ATT PDU
                .Select(sent => (AttOpCode)sent.Packet[8]),
        ];
}
