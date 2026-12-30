using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Utils.Messaging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci;

/// <summary> Reassembling frames from ACL packets, which a peer may have malformed </summary>
public sealed class L2CapAssemblerTests
{
    private const ushort Handle = 0x0001;
    private const string Next = "0100400009";

    private readonly L2CapAssembler _assembler = new(Handle, HciSettings.Default, logger: null);
    private readonly PduSink _received = new();

    public L2CapAssemblerTests() => _assembler.Subscribe(_received);

    /// <summary>
    /// A start fragment begins with the first octet of the header or is empty (Core 6.0, Vol 3, Part A, 1.4); nothing
    /// says that it holds the whole header
    /// </summary>
    [Theory]
    [InlineData("0040:010203", "0300400001", "02", "03")]
    [InlineData("0040:010203", "03", "0040", "00010203")]
    [InlineData("0040:010203", "", "0300", "", "4000", "010203")]
    [InlineData("0040:", "0000", "4000")]
    public void AFrameInSeveralFragments_IsAssembled(string frame, string start, params string[] continuations)
    {
        Start(start);
        foreach (string continuation in continuations)
        {
            _received.Pdus.ShouldBeEmpty();
            Continue(continuation);
        }
        Start(Next);

        _received.Pdus.ShouldBe([frame, "0040:09"]);
    }

    [Theory]
    // Longer than announced: in the start fragment, in a continuation, in the one that completes the header
    [InlineData("010040000102", "03")]
    [InlineData("0200400001", "0203", "04")]
    [InlineData("0100", "40000102", "03")]
    // Never finished, also within the header
    [InlineData("0300400001")]
    [InlineData("02")]
    public void AMalformedFrame_IsDroppedWithWhatContinuesIt_AndTheNextOneArrives(
        string start,
        params string[] continuations
    )
    {
        Start(start);
        foreach (string continuation in continuations)
            Continue(continuation);
        Start("0100");
        Continue("400009");
        // Continues nothing
        Continue(Next);

        _received.Pdus.ShouldBe(["0040:09"]);
    }

    /// <summary> Some controllers start frames with the flag that is meant for the host's own packets </summary>
    [Fact]
    public void AStartFragmentWithTheFlagOfTheHost_StartsAFrameToo()
    {
        Start("0300400001");
        Start("0200400002", PacketBoundaryFlag.FirstNonAutoFlushable);
        Continue("03");

        _received.Pdus.ShouldBe(["0040:0203"]);
    }

    private void Start(string hex, PacketBoundaryFlag flag = PacketBoundaryFlag.FirstAutoFlushable) =>
        Receive(hex, flag);

    private void Continue(string hex) => Receive(hex, PacketBoundaryFlag.ContinuingFragment);

    private void Receive(string hex, PacketBoundaryFlag flag)
    {
        byte[] data = Convert.FromHexString(hex);
        _assembler.OnAclPacket(new HciAclPacket(Handle, flag, BroadcastFlag.PointToPoint, (ushort)data.Length, data));
    }

    /// <summary> Keeps the frames as "channel:payload" </summary>
    private sealed class PduSink : IMessageSink<L2CapPdu>
    {
        public List<string> Pdus { get; } = [];

        public void Publish(in L2CapPdu message) =>
            Pdus.Add($"{message.ChannelId:X4}:{Convert.ToHexString(message.Pdu)}");
    }
}
