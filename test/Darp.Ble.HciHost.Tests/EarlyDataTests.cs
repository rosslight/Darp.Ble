using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Data without a link is dropped, so it never reaches the next link on its handle </summary>
public sealed class EarlyDataTests
{
    private const ushort Handle = 0x0001;
    private const int DroppedWarning = 2092;
    private const int IgnoredWarning = 2006;
    private const int UnexpectedAnswerWarning = 2103;

    // An MTU request of 100 bytes
    private static readonly byte[] MtuRequest = [(byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00];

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
        var next = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await next.ConnectAsync();

        AnswersTo(controller, Handle).ShouldBeEmpty();
        logger.Entries.Count(entry => entry.EventId.Id == DroppedWarning).ShouldBe(1);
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

    /// <summary> What an earlier session left counts for nothing, and the log tells of all of it </summary>
    [Fact]
    public async Task WhatComesBeforeTheAnswerToTheReset_IsLogged_AndTheAdapterOpens()
    {
        await using var controller = new FakeController();
        using var logger = new RecordingLoggerFactory();
        controller.Answer(HciOpCode.HCI_Reset, _ =>
            [
                HciAdapter.ConnectionComplete(Handle),
                HciMessages.AttToHost(Handle, MtuRequest),
                // LE Set Random Address, and no room for a command
                HciMessage.CommandCompleteEventToHost("00052000"),
                HciMessage.CommandCompleteEventToHost("01030C00"),
            ]
        );

        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);

        adapter.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        AnswersTo(controller, Handle).ShouldBeEmpty();
        // Neither the event of the link nor the data nor the answer passes silently
        logger
            .Entries.Where(entry => entry.Level >= LogLevel.Warning)
            .Select(entry => entry.EventId.Id)
            .ShouldBe([IgnoredWarning, DroppedWarning, UnexpectedAnswerWarning]);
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
