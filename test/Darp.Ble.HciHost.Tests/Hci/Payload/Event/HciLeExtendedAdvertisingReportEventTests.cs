using Darp.Ble.Hci.Payload.Event;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci.Payload.Event;

public sealed class HciLeExtendedAdvertisingReportEventTests
{
    [Theory]
    [InlineData("")]
    [InlineData("0D")]
    [InlineData("0D01")]
    public void TryReadLittleEndian_Truncated_ShouldBeInvalid(string hexBytes)
    {
        byte[] bytes = Convert.FromHexString(hexBytes);

        bool success = HciLeExtendedAdvertisingReportEvent.TryReadLittleEndian(bytes, out _, out int decoded);

        success.ShouldBeFalse();
        decoded.ShouldBe(0);
    }
}
