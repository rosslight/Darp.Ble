using System.Buffers.Binary;
using Darp.BinaryObjects;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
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

    [Fact]
    public async Task ParameterRequestsAtTheController_AreMasked_SoTheControllerAnswersThem()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(
            controller,
            0,
            HciSettings.Default,
            new FakeTimeProvider(),
            loggerFactory: null
        );
        device.TakeLinks();

        await device.Host.ResetAsync(Token);

        // Opcode (2), length (1), mask (8)
        HciMessage command = await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Event_Mask);
        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(command.PduBytes.AsSpan(3));
        (mask & 0b10_0000).ShouldBe(0UL);
    }

    [Fact]
    public async Task APeripheralAskingOnTheSignallingChannelForOtherParameters_IsRejected()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await ConnectAsync(controller, HciLeConnectionRole.Central);

        await SendSignalAsync(controller, "12070800" + Parameters);

        Signals(controller).ShouldBe(["13070200" + "0100"]);
    }

    [Theory]
    // LE Credit Based Connection Request, and a code no version of the specification defines
    [InlineData(HciLeConnectionRole.Central, "14050A00" + "80004000170017000100", "01050200" + "0000")]
    [InlineData(HciLeConnectionRole.Peripheral, "FF060000", "01060200" + "0000")]
    // Only a peripheral may ask for other parameters here
    [InlineData(HciLeConnectionRole.Peripheral, "12070800" + Parameters, "01070200" + "0000")]
    // Disconnection Request: no such channel, with the ends in the order of the request
    [InlineData(HciLeConnectionRole.Central, "06050400" + "40004100", "01050600" + "0200" + "40004100")]
    // 24 bytes, one more than the signalling MTU: one command, and two in one frame
    [InlineData(
        HciLeConnectionRole.Central,
        "14081400" + "0000000000000000000000000000000000000000",
        "01080400" + "0100" + "1700"
    )]
    [InlineData(
        HciLeConnectionRole.Central,
        "12080800" + Parameters + "12090800" + Parameters,
        "01080400" + "0100" + "1700"
    )]
    internal async Task ASignallingCommandThatIsNotSupported_GetsACommandReject(
        HciLeConnectionRole role,
        string command,
        string expectedAnswer
    )
    {
        await using var controller = new FakeController();
        await using HciDevice device = await ConnectAsync(controller, role);

        await SendSignalAsync(controller, command);

        Signals(controller).ShouldBe([expectedAnswer]);
    }

    [Theory]
    // Responses to requests this host never sent: Command Reject, Connection Parameter Update Response
    [InlineData("010102000000")]
    [InlineData("130102000000")]
    // The invalid identifier 0, a header cut short, and lengths that do not match the frame
    [InlineData("120008000600" + "0C000000F401")]
    [InlineData("120108")]
    [InlineData("120108000600")]
    [InlineData("FF010000" + "FF020000")]
    public async Task AResponseOrAMalformedSignallingFrame_IsNotAnswered(string frame)
    {
        await using var controller = new FakeController();
        await using HciDevice device = await ConnectAsync(controller, HciLeConnectionRole.Central);

        await SendSignalAsync(controller, frame);

        Signals(controller).ShouldBeEmpty();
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
