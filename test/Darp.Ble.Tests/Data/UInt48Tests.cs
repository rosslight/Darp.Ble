using Darp.Ble.Data;
using Shouldly;

namespace Darp.Ble.Tests.Data;

public sealed class UInt48Tests
{
    [Fact]
    public void ReadLittleEndian_With_Enough_Bytes()
    {
        // Arrange
        ReadOnlySpan<byte> source = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

        // Act
        UInt48 result = UInt48.ReadLittleEndian(source);

        // Assert
        result.ShouldBe(UInt48.MaxValue);
    }

    [Fact]
    public void ReadLittleEndian_Throws_On_Short_Source()
    {
        // Arrange
        byte[] source = [0xFF, 0xFF]; // Not enough bytes

        // Act
        Action act = () => UInt48.ReadLittleEndian((ReadOnlySpan<byte>)source);

        // Assert
        act.ShouldThrow<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void WriteLittleEndian_Writes_Correct_Bytes()
    {
        // Arrange
        var destination = new byte[6];
        var value = UInt48.MaxValue;

        // Act
        UInt48.WriteLittleEndian((Span<byte>)destination, value);

        // Assert
        destination.ShouldBe([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
    }

    [Fact]
    public void WriteLittleEndian_Throws_On_Short_Destination()
    {
        // Arrange
        var destination = new byte[4]; // Not long enough
        var value = UInt48.MaxValue;

        // Act
        Action act = () => UInt48.WriteLittleEndian((Span<byte>)destination, value);

        // Assert
        act.ShouldThrow<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(0x010000000000, 0x020000000000)]
    [InlineData(0x010100000000, 0x010200000000)]
    [InlineData(0x010101000000, 0x010102000000)]
    [InlineData(0x010101010000, 0x010101020000)]
    [InlineData(0x010101010100, 0x010101010200)]
    [InlineData(0x010101010101, 0x010101010102)]
    public void CompareTo_Returns_Correct_Ordering(ulong first, ulong second)
    {
        // Arrange
        var value1 = (UInt48)first;
        var value2 = (UInt48)second;

        // Act & Assert
        value1.CompareTo(value2).ShouldBeNegative();
        (value1 < value2).ShouldBeTrue();
        (value1 <= value2).ShouldBeTrue();
        value2.CompareTo(value1).ShouldBePositive();
        (value1 > value2).ShouldBeFalse();
        (value1 >= value2).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0x010101010101)]
    public void CompareTo_Returns_Correct_SameValue(ulong value)
    {
        // Arrange
        var value1 = (UInt48)value;
        var value2 = (UInt48)value;

        value1.CompareTo(value2).ShouldBe(0);
        (value1 >= value2).ShouldBeTrue();
        (value1 <= value2).ShouldBeTrue();
        value1.GetHashCode().ShouldBe(value2.GetHashCode());
    }

    [Theory]
    [InlineData(0x000000000000UL)]
    [InlineData(0x0123456789ABUL)]
    [InlineData(0xFEDCBA987654UL)]
    public void ReadThenWrite_LittleEndian_Roundtrip(ulong value)
    {
        // Arrange
        var u48 = (UInt48)value;
        Span<byte> bytes = stackalloc byte[6];
        // Act
        UInt48.WriteLittleEndian(bytes, u48);
        UInt48 readBack = UInt48.ReadLittleEndian(bytes);
        // Assert
        readBack.ShouldBe(u48);
    }
}
