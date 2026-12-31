using Darp.Ble.Hci.Payload.Att;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci.Payload.Att;

public sealed class AttReadByTypeRspTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("0807180008190061FF", 0)]
    [InlineData("0907180008190061", 0)]
    [InlineData("0907180008190061FF00", 0)]
    [InlineData("0907", 0)]
    [InlineData("0901180008190061FF", 0)]
    public void TryReadLittleEndian_ShouldBeInvalid(string hexBytes, int expectedBytesDecoded)
    {
        byte[] bytes = Convert.FromHexString(hexBytes);
        bool success = AttReadByTypeRsp.TryReadLittleEndian(bytes, out _, out int decoded);

        success.ShouldBeFalse();
        decoded.ShouldBe(expectedBytesDecoded);
    }
}
