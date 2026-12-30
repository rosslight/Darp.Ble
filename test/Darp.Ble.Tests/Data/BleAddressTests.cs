using Darp.Ble.Data;
using Shouldly;

namespace Darp.Ble.Tests.Data;

public sealed class BleAddressTests
{
    [Theory]
    [InlineData("0A:1B:2C:3D:4E:5F", 0x0A1B2C3D4E5F)]
    [InlineData("aa:bb:cc:dd:ee:ff", 0xAABBCCDDEEFF)]
    public void Parse_ReadsTheAddress_WhichIsWrittenInUppercase(string text, ulong expected)
    {
        BleAddress address = BleAddress.Parse(text, provider: null);

        address.ShouldBe(new BleAddress(BleAddressType.NotAvailable, (UInt48)expected));
        address.ToString().ShouldBe(text.ToUpperInvariant());
        BleAddress.TryParse(text, provider: null, out BleAddress? tried).ShouldBeTrue();
        tried.ShouldBe(address);
    }

    [Theory]
    [InlineData("")]
    [InlineData("00:11:22:33:44")]
    [InlineData("00:11:22:33:44550")]
    [InlineData("0/:00:00:00:00:00")]
    [InlineData("+1:00:00:00:00:00")]
    [InlineData("AA:BB:CC:DD:EE:FFjunk")]
    [InlineData("X:AA:BB:CC:DD:EE:FF")]
    public void Parse_OfSomethingElse_Fails(string text)
    {
        Should.Throw<FormatException>(() => BleAddress.Parse(text, provider: null));
        BleAddress.TryParse(text, provider: null, out BleAddress? address).ShouldBeFalse();
        address.ShouldBeNull();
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
    public void Equality_ComparesTheTypeAndTheValue_AndWithANumberOnlyTheValue()
    {
        var value = (UInt48)0x112233445566;
        var address = new BleAddress(BleAddressType.Public, value);

        address.ShouldBe(new BleAddress(BleAddressType.Public, value));
        address.ShouldNotBe(new BleAddress(BleAddressType.Random, value));
        address.ShouldNotBe(new BleAddress(BleAddressType.Public, (UInt48)0x112233445567));
        address.Equals(value).ShouldBeTrue();
    }

    [Fact]
    public void NewRandomStaticAddress_IsARandomAddressOfTheStaticKind()
    {
        BleAddress address = BleAddress.NewRandomStaticAddress();

        address.Type.ShouldBe(BleAddressType.Random);
        address.RandomKind.ShouldBe(BleRandomAddressKind.Static);
    }

    [Theory]
    [InlineData(0x3FFFFFFFFFFF, BleRandomAddressKind.NonResolvablePrivate)]
    [InlineData(0x7FFFFFFFFFFF, BleRandomAddressKind.ResolvablePrivate)]
    [InlineData(0xC00000000000, BleRandomAddressKind.Static)]
    [InlineData(0xBFFFFFFFFFFF, null)]
    public void TheKindOfARandomAddress_ComesFromItsTopTwoBits(ulong value, BleRandomAddressKind? expected)
    {
        BleAddress address = BleAddress.CreateRandomAddress((UInt48)value);

        address.Type.ShouldBe(BleAddressType.Random);
        address.RandomKind.ShouldBe(expected);
    }
}
