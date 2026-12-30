using Darp.Ble.Hci.Payload.Att;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci.Payload.Att;

public sealed class AttReadByGroupTypeRspTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("100601000B000018", 0)]
    [InlineData("110601000B0000", 0)]
    [InlineData("110601000B00001800", 0)]
    [InlineData("1106", 0)]
    [InlineData("110001000B000018", 0)]
    public void TryReadLittleEndian_16Bit_ShouldBeInvalid(string hexBytes, int expectedBytesDecoded)
    {
        byte[] bytes = Convert.FromHexString(hexBytes);
        bool success = AttReadByGroupTypeRsp.TryReadLittleEndian(bytes, out _, out int decoded);

        success.ShouldBeFalse();
        decoded.ShouldBe(expectedBytesDecoded);
    }
}
