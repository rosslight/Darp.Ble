using System.Buffers.Binary;
using Darp.BinaryObjects;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Answers to what a peer requests of the link itself, outside of ATT </summary>
public sealed class PeerRequestTests
{
    private const ushort Handle = 0x0001;

    // Other connection parameters: 7.5 ms to 15 ms, latency 0, supervision timeout 5 s
    private const string Parameters = "06000C000000F401";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    // A peripheral that asks for other parameters is rejected: the app chose them
    [InlineData(HciLeConnectionRole.Central, "12070800" + Parameters, "13070200" + "0100")]
    // Commands that are not supported get a Command Reject: a code no version of the specification defines, and a central
    // that asks for other parameters
    [InlineData(HciLeConnectionRole.Peripheral, "FF060000", "01060200" + "0000")]
    [InlineData(HciLeConnectionRole.Peripheral, "12070800" + Parameters, "01070200" + "0000")]
    // Disconnection Request: no such channel, with the ends in the order of the request
    [InlineData(HciLeConnectionRole.Central, "06050400" + "40004100", "01050600" + "0200" + "40004100")]
    // Two commands in 24 bytes, one more than the signalling MTU
    [InlineData(
        HciLeConnectionRole.Central,
        "12080800" + Parameters + "12090800" + Parameters,
        "01080400" + "0100" + "1700"
    )]
    // Not answered: a response to a request this host never sent, a header cut short, and a length longer than the frame
    [InlineData(HciLeConnectionRole.Central, "130102000000", null)]
    [InlineData(HciLeConnectionRole.Central, "120108", null)]
    [InlineData(HciLeConnectionRole.Central, "120108000600", null)]
    internal async Task ACommandOnTheSignallingChannel_GetsItsAnswer(
        HciLeConnectionRole role,
        string command,
        string? answer
    )
    {
        await using var controller = new FakeController();
        await using HciDevice device = await ConnectAsync(controller, role);

        await SendSignalAsync(controller, command);

        Signals(controller).ShouldBe(answer is null ? [] : [answer]);
    }

    private static async Task<HciDevice> ConnectAsync(FakeController controller, HciLeConnectionRole role)
    {
        var device = new HciDevice(controller, 0, HciSettings.Default, new FakeTimeProvider(), loggerFactory: null);
        device.TakeLinks();
        await device.Host.ResetAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle, role: role));
        controller.StartRecording();
        return device;
    }

    /// <summary> The peer sends a frame on the LE signalling channel; its answer is sent once this completes </summary>
    private static Task SendSignalAsync(FakeController controller, string hexBytes)
    {
        byte[] pdu = Convert.FromHexString(hexBytes);
        var frame = new byte[4 + pdu.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)pdu.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), 0x0005);
        pdu.CopyTo(frame.AsSpan(4));
        var packet = new HciAclPacket(
            Handle,
            PacketBoundaryFlag.FirstAutoFlushable,
            BroadcastFlag.PointToPoint,
            (ushort)frame.Length,
            frame
        );
        return controller.PushAsync(HciMessage.AclToHost(packet.ToArrayLittleEndian()));
    }

    /// <summary> What the host sent on the signalling channel; every other packet fails the test </summary>
    private static string[] Signals(FakeController controller) =>
        [
            .. controller.AclPackets.Select(sent =>
            {
                ReadOnlySpan<byte> frame = sent.Packet.AsSpan(4);
                BinaryPrimitives.ReadUInt16LittleEndian(frame).ShouldBe((ushort)(frame.Length - 4));
                BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]).ShouldBe((ushort)0x0005);
                return Convert.ToHexString(frame[4..]);
            }),
        ];
}
