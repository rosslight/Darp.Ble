using Darp.Ble.Data;
using Shouldly;

namespace Darp.Ble.Tests.Data;

public sealed class BleAddressTests
{
    [Theory]
    [InlineData("AA:BB:CC:DD:EE:FF", 0xAABBCCDDEEFF)]
    [InlineData("00:11:22:33:44:55", 0x001122334455)]
    public void Parse_ValidString_ShouldBeSuccessful(string input, ulong expectedRawValue)
    {
        var expectedValue = (UInt48)expectedRawValue;

        bool success = BleAddress.TryParse(input, provider: null, out BleAddress? result);
        BleAddress result2 = BleAddress.Parse(input, provider: null);

        success.ShouldBeTrue();
        result.ShouldNotBeNull();
        result!.Type.ShouldBe(BleAddressType.NotAvailable);
        result.Value.ShouldBe(expectedValue);
        result2.Type.ShouldBe(BleAddressType.NotAvailable);
        result2.Value.ShouldBe(expectedValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00:11:22:33:44")]
    [InlineData("00112233445500000")]
    [InlineData("00:11223344550000")]
    [InlineData("00:11:22334455000")]
    [InlineData("00:11:22:33445500")]
    [InlineData("00:11:22:33:44550")]
    [InlineData("GG:HH:II:JJ:KK:LL")]
    [InlineData("0/:00:00:00:00:00")]
    [InlineData("@@:00:00:00:00:00")]
    [InlineData("+1:00:00:00:00:00")]
    [InlineData("AA:BB:CC:DD:EE:FFjunk")]
    [InlineData("X:AA:BB:CC:DD:EE:FF")]
    public void Parse_InvalidString_ShouldNotBeSuccessful(string? input)
    {
        // Act
        Action act = () => BleAddress.Parse(input!, provider: null);
        bool success = BleAddress.TryParse(input, provider: null, out BleAddress? result);

        // Assert
        if (input is not null)
            act.ShouldThrow<FormatException>();
        success.ShouldBeFalse();
        result.ShouldBeNull();
    }

    [Fact]
    public void ToString_Returns_ColonSeparatedUppercaseHex()
    {
        // Arrange
        var addr = new BleAddress((UInt48)0x0a1b2c3d4e5f);
        // Act
        string s = addr.ToString();
        // Assert
        s.ShouldBe("0A:1B:2C:3D:4E:5F");
    }

    [Theory]
    [InlineData(BleAddressType.Public, "P:CC:F3:72:C1:1A:0A")]
    [InlineData(BleAddressType.Random, "R:CC:F3:72:C1:1A:0A")]
    public void FormatT_KeepsTheType_AndParseReadsItBack(BleAddressType type, string expected)
    {
        var address = new BleAddress(type, (UInt48)0xCCF372C11A0A);

        string text = $"{address:T}";

        text.ShouldBe(expected);
        BleAddress.Parse(text, provider: null).ShouldBe(address);
    }

    [Fact]
    public void Parse_ReadsToString_Back()
    {
        var addr = new BleAddress(BleAddressType.Random, (UInt48)0xCCF372C11A0A);

        BleAddress parsed = BleAddress.Parse(addr.ToString(), provider: null);

        parsed.Value.ShouldBe(addr.Value);
    }

    [Fact]
    public void TryParse_LowercaseHex_IsAccepted()
    {
        // Arrange
        string input = "aa:bb:cc:dd:ee:ff";
        // Act
        bool ok = BleAddress.TryParse(input, provider: null, out var result);
        // Assert
        ok.ShouldBeTrue();
        result!.Value.ShouldBe((UInt48)0xAABBCCDDEEFF);
    }

    [Fact]
    public void Equals_BleAddress_IgnoresNullAndTypeMismatch()
    {
        const ulong value = 0x112233445566;
        var publicAddress = new BleAddress(BleAddressType.Public, (UInt48)value);
        var randomAddress = new BleAddress(BleAddressType.Random, (UInt48)value);
        var secondPublicAddress = new BleAddress(BleAddressType.Public, (UInt48)value);
        BleAddress? nullAddr = null;

        publicAddress.Equals(publicAddress).ShouldBeTrue();
        publicAddress.Equals(randomAddress).ShouldBeFalse();
        publicAddress.Equals(secondPublicAddress).ShouldBeTrue();
        publicAddress.Equals(nullAddr).ShouldBeFalse();
    }

    [Fact]
    public void NewRandomStaticAddress_HasHighTwoBitsSetAndStaticRandomKind()
    {
        var rand = BleAddress.NewRandomStaticAddress();

        // the top two bits of the 48‐bit value must be 11
        ulong hi2 = (rand.Value >> 46) & 0b11;
        hi2.ShouldBe(0b11UL);
        rand.Type.ShouldBe(BleAddressType.Random);
        rand.RandomKind.ShouldBe(BleRandomAddressKind.Static);
    }

    [Theory]
    [InlineData(0b00, BleRandomAddressKind.NonResolvablePrivate)]
    [InlineData(0b01, BleRandomAddressKind.ResolvablePrivate)]
    [InlineData(0b11, BleRandomAddressKind.Static)]
    [InlineData(0b10, null)]
    public void CreateRandomAddress_InfersRandomKindFromTopTwoBits(int bits, BleRandomAddressKind? expectedKind)
    {
        // put bits into bits 47-46
        var u48 = (UInt48)(((ulong)bits << 46) | 0x1122_3344_5566UL);

        var addr = BleAddress.CreateRandomAddress(u48);

        addr.Value.ShouldBe(u48);
        addr.Type.ShouldBe(BleAddressType.Random);
        addr.RandomKind.ShouldBe(expectedKind);
    }
}
