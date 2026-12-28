using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Shouldly;

namespace Darp.Ble.Hci.Tests.Payload.Event;

public sealed class HciLeConnectionCompleteEventTests
{
    [Fact]
    public void ToEnhanced_KeepsWhatWasReported()
    {
        byte[] bytes = Convert.FromHexString("010042000101AABBCCDDEEFF0600F3010A0004");

        bool success = Extensions.TryReadLittleEndian(bytes, out HciLeConnectionCompleteEvent first, out int decoded);

        success.ShouldBeTrue();
        decoded.ShouldBe(19);
        HciLeEnhancedConnectionCompleteV1Event value = first.ToEnhanced();
        ((byte)value.SubEventCode).ShouldBe((byte)0x01);
        value.Status.ShouldBe(HciCommandStatus.Success);
        value.ConnectionHandle.ShouldBe((ushort)0x0042);
        value.Role.ShouldBe(HciLeConnectionRole.Peripheral);
        value.PeerAddressType.ShouldBe((byte)1);
        value.PeerAddress.ToUInt64().ShouldBe(0xFFEEDDCCBBAAUL);
        value.LocalResolvablePrivateAddress.ToUInt64().ShouldBe(0UL);
        value.PeerResolvablePrivateAddress.ToUInt64().ShouldBe(0UL);
        value.ConnectionInterval.ShouldBe((ushort)0x0006);
        value.PeripheralLatency.ShouldBe((ushort)0x01F3);
        value.SupervisionTimeout.ShouldBe((ushort)0x000A);
        value.CentralClockAccuracy.ShouldBe((byte)0x04);
    }
}
