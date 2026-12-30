using System.Text;
using System.Text.Unicode;
using Darp.Ble.Data;
using Shouldly;

namespace Darp.Ble.Tests.Data;

public sealed class BleUuidTests
{
    [Theory]
    [InlineData("0229", BleUuidType.Uuid16, "2902")]
    [InlineData("FF00", BleUuidType.Uuid16, "00FF")]
    [InlineData("78563412", BleUuidType.Uuid32, "12345678")]
    [InlineData("0F180000", BleUuidType.Uuid32, "0000180F")]
    [InlineData("9ECADC240EE5A9E093F3A3B50100406E", BleUuidType.Uuid128, "6e400001-b5a3-f393-e0a9-e50e24dcca9e")]
    // Stays in the width it was sent in
    [InlineData("FB349B5F80000080001000000F180000", BleUuidType.Uuid128, "0000180f-0000-1000-8000-00805f9b34fb")]
    public void AUuid_IsReadAndWrittenLeastSignificantByteFirst_AndShownInItsWidth(
        string onAirHex,
        BleUuidType type,
        string text
    )
    {
        byte[] onAir = Convert.FromHexString(onAirHex);

        BleUuid uuid = BleUuid.Read(onAir);

        uuid.Type.ShouldBe(type);
        uuid.ToByteArray().ShouldBe(onAir);
        uuid.ToString().ShouldBe(text);
        uuid.ToString("D", formatProvider: null).ShouldBe(text);
        $"{uuid}".ShouldBe(text);
        var utf8 = new byte[36];
        Utf8.TryWrite(utf8, $"{uuid}", out int written).ShouldBeTrue();
        Encoding.UTF8.GetString(utf8.AsSpan(0, written)).ShouldBe(text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(15)]
    public void Read_OfAnotherLength_Fails(int length)
    {
        var bytes = new byte[length];

        BleUuid.TryRead(bytes, out BleUuid? uuid).ShouldBeFalse();
        uuid.ShouldBeNull();
        Should.Throw<ArgumentOutOfRangeException>(() => BleUuid.Read(bytes));
    }

    [Fact]
    public void Parse_ReadsA128BitUuid()
    {
        const string text = "6e400001-b5a3-f393-e0a9-e50e24dcca9e";
        BleUuid expected = BleUuid.FromGuid(Guid.Parse(text));

        BleUuid.Parse(text, provider: null).ShouldBe(expected);
        BleUuid.TryParse(text, provider: null, out BleUuid? uuid).ShouldBeTrue();
        uuid.ShouldBe(expected);
        uuid.Type.ShouldBe(BleUuidType.Uuid128);
        BleUuid.TryParse("invalid", provider: null, out _).ShouldBeFalse();
        BleUuid.TryParse(null, provider: null, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("00001800-0000-1000-8000-00805F9B34FB", BleUuidType.Uuid16)]
    [InlineData("AABBCCDD-0000-1000-8000-00805F9B34FB", BleUuidType.Uuid32)]
    [InlineData("00000000-0000-0000-0000-000000000000", BleUuidType.Uuid128)]
    [InlineData("00001800-0000-0000-8000-00805F9B34FB", BleUuidType.Uuid128)]
    public void FromGuid_InfersTheShortestWidth_WhenAskedTo(string guid, BleUuidType expected)
    {
        BleUuid.FromGuid(Guid.Parse(guid), inferType: true).Type.ShouldBe(expected);
        BleUuid.FromGuid(Guid.Parse(guid)).Type.ShouldBe(BleUuidType.Uuid128);
    }

    [Fact]
    public void Equality_ComparesTheUuid_NotTheWidthItIsWrittenIn()
    {
        BleUuid uuid16 = 0x180F;
        BleUuid uuid32 = BleUuid.FromUInt32(0x180F);
        BleUuid uuid128 = BleUuid.FromGuid(Guid.Parse("0000180F-0000-1000-8000-00805F9B34FB"));

        uuid16.ShouldBe(uuid32);
        uuid16.ShouldBe(uuid128);
        (uuid16 == uuid128).ShouldBeTrue();
        new HashSet<BleUuid> { uuid16, uuid32, uuid128 }.Count.ShouldBe(1);
        uuid16.ShouldNotBe(BleUuid.FromUInt16(0x180A));
    }
}
