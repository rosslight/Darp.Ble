using Darp.Ble.Data;
using Shouldly;

namespace Darp.Ble.Tests.Data;

public sealed class UInt48Tests
{
    [Fact]
    public void LittleEndian_WritesTheLeastSignificantByteFirst_AndReadsItBack()
    {
        var value = (UInt48)0x0123456789AB;
        var bytes = new byte[6];

        UInt48.WriteLittleEndian(bytes, value);

        bytes.ShouldBe([0xAB, 0x89, 0x67, 0x45, 0x23, 0x01]);
        UInt48.ReadLittleEndian(bytes).ShouldBe(value);
    }

    [Fact]
    public void LittleEndian_WithLessThanSixBytes_Throws()
    {
        var bytes = new byte[5];

        Should.Throw<ArgumentOutOfRangeException>(() => UInt48.ReadLittleEndian(bytes));
        Should.Throw<ArgumentOutOfRangeException>(() => UInt48.WriteLittleEndian(bytes, UInt48.MaxValue));
    }

    [Theory]
    [InlineData(0x010000000000, 0x020000000000)]
    [InlineData(0x010100000000, 0x010200000000)]
    [InlineData(0x010101000000, 0x010102000000)]
    [InlineData(0x010101010000, 0x010101020000)]
    [InlineData(0x010101010100, 0x010101010200)]
    [InlineData(0x010101010101, 0x010101010102)]
    [InlineData(0x0000000000FF, 0x000000000100)]
    public void CompareTo_Returns_Correct_Ordering(ulong first, ulong second)
    {
        var value1 = (UInt48)first;
        var value2 = (UInt48)second;

        value1.CompareTo(value2).ShouldBeNegative();
        value2.CompareTo(value1).ShouldBePositive();
        value1.CompareTo((UInt48)first).ShouldBe(0);
        (value1 < value2).ShouldBeTrue();
        (value1 <= value2).ShouldBeTrue();
        (value1 > value2).ShouldBeFalse();
        (value1 >= value2).ShouldBeFalse();
    }
}
