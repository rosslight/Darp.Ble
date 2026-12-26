using Darp.Ble.Hci.Package;
using Darp.Utils.Messaging;
using Shouldly;

namespace Darp.Ble.Hci.Tests;

/// <summary> Reassembling frames from ACL packets a peer may have malformed </summary>
public sealed class L2CapAssemblerTests
{
    private const ushort Handle = 0x0001;

    private readonly L2CapAssembler _assembler = new(Handle, logger: null);
    private readonly PduSink _received = new();

    public L2CapAssemblerTests() => _assembler.Subscribe(_received);

    [Fact]
    public void AFrameInSeveralFragments_IsAssembled()
    {
        Start("0300400001");
        Continue("02");
        Continue("03");

        _received.Pdus.ShouldBe(["0040:010203"]);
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

    [Fact]
    public void AFragmentWithTheReservedFlag_IsDropped()
    {
        Start("0100400001", (PacketBoundaryFlag)0b11);

        _received.Pdus.ShouldBeEmpty();
    }

    [Fact]
    public void AStartFragmentLongerThanItsFrame_IsDropped_WithWhatContinuesIt()
    {
        Start("010040000102");
        Continue("03");
        Start("0100400004");

        _received.Pdus.ShouldBe(["0040:04"]);
    }

    [Fact]
    public void AContinuationBeyondTheFrame_DropsTheFrame_WithWhatContinuesIt()
    {
        Start("0200400001");
        Continue("0203");
        Continue("04");
        Start("0100400005");

        _received.Pdus.ShouldBe(["0040:05"]);
    }

    [Fact]
    public void AStartFragment_ReplacesAFrameThatWasNeverFinished()
    {
        Start("0300400001");
        Start("0200400002");
        Continue("03");

        _received.Pdus.ShouldBe(["0040:0203"]);
    }

    [Fact]
    public void AStartFragmentWithoutAWholeHeader_DropsTheUnfinishedFrameToo()
    {
        Start("0200400001");
        Start("0100");
        Continue("02");
        Start("0100400003");

        _received.Pdus.ShouldBe(["0040:03"]);
    }

    [Fact]
    public void AReceiverThatThrows_DoesNotKeepTheNextFrameFromArriving()
    {
        using IDisposable failing = _assembler.Subscribe(new FailingSink());
        Should.Throw<InvalidOperationException>(() => Start("0100400001"));
        failing.Dispose();

        Start("0100400002");

        _received.Pdus.ShouldBe(["0040:01", "0040:02"]);
    }

    private void Start(string hexBytes, PacketBoundaryFlag flag = PacketBoundaryFlag.FirstAutoFlushable) =>
        _assembler.OnAclPacket(Packet(flag, Convert.FromHexString(hexBytes)));

    private void Continue(string hexBytes) =>
        _assembler.OnAclPacket(Packet(PacketBoundaryFlag.ContinuingFragment, Convert.FromHexString(hexBytes)));

    private static HciAclPacket Packet(PacketBoundaryFlag flag, byte[] data) =>
        new(Handle, flag, BroadcastFlag.PointToPoint, (ushort)data.Length, data);

    /// <summary> Keeps the frames as "channel:payload" </summary>
    private sealed class PduSink : IMessageSink<L2CapPdu>
    {
        public List<string> Pdus { get; } = [];

        public void Publish(in L2CapPdu message) =>
            Pdus.Add($"{message.ChannelId:X4}:{Convert.ToHexString(message.Pdu)}");
    }

    private sealed class FailingSink : IMessageSink<L2CapPdu>
    {
        public void Publish(in L2CapPdu message) => throw new InvalidOperationException("The receiver failed");
    }
}
