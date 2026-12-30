using Darp.Ble.Hci.Payload.Att;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci.Payload.Att;

public sealed class AttFindInformationRspTests
{
    [Theory]
    [InlineData("050219000000FFE000001000800000805F9B34FB", 0x0019, "0000FFE000001000800000805F9B34FB")]
    public void TryReadLittleEndian_128BitData_ShouldBeValid(string hexBytes, ushort handle, string guidHexString)
    {
        byte[] bytes = Convert.FromHexString(hexBytes);
        byte[] uuidBytes = Convert.FromHexString(guidHexString);
        AttFindInformationData[] findInformationData = [new(handle, uuidBytes)];

        bool success = AttFindInformationRsp.TryReadLittleEndian(
            bytes,
            out AttFindInformationRsp value,
            out int decoded
        );

        success.ShouldBeTrue();
        decoded.ShouldBe(2 + 18 * findInformationData.Length);
        value.OpCode.ShouldBe(AttOpCode.ATT_FIND_INFORMATION_RSP);
        value.Format.ShouldBe(AttFindInformationFormat.HandleAnd128BitUuid);

        value
            .InformationData.ToArray()
            .Zip(findInformationData)
            .ShouldAllSatisfy(x =>
            {
                x.First.Handle.ShouldBe(x.Second.Handle);
                x.First.Uuid.ToArray().ShouldBe(x.Second.Uuid.ToArray());
            });
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("0503190061FF", 0)]
    [InlineData("0401190061FF", 0)]
    [InlineData("0501190061FF00", 0)]
    [InlineData("0501190061", 0)]
    [InlineData("0501", 0)]
    public void TryReadLittleEndian_ShouldBeInvalid(string hexBytes, int expectedBytesDecoded)
    {
        byte[] bytes = Convert.FromHexString(hexBytes);
        bool success = AttFindInformationRsp.TryReadLittleEndian(bytes, out _, out int decoded);

        success.ShouldBeFalse();
        decoded.ShouldBe(expectedBytesDecoded);
    }
}
