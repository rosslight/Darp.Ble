using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gap;
using Shouldly;

namespace Darp.Ble.Tests.Gap;

/// <summary> Advertising data as it is received, read and built. Sections are written as length, type and content </summary>
public sealed class AdvertisingDataTests
{
    private static readonly BleUuid Uuid32 = BleUuid.FromUInt32(0xAABBCCDD);
    private static readonly BleUuid Uuid128 = BleUuid.Parse("12345678-1234-1234-1234-1234567890AB", provider: null);

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("01")]
    [InlineData("0201")]
    [InlineData("020106", AdTypes.Flags)]
    [InlineData("0201060301", AdTypes.Flags)]
    public void From_WithBytes_ReturnsSectionsBeforeFirstInvalidOne(string hexString, params AdTypes[] sections)
    {
        AdvertisingData advertisingData = AdvertisingData.From(Convert.FromHexString(hexString));

        advertisingData.Count.ShouldBe(sections.Length);
        advertisingData.Select(x => x.Type).ShouldBe(sections);
    }

    [Fact]
    public void From_WithMoreThan255Bytes_ReturnsAllSections()
    {
        const byte manufacturer = (byte)AdTypes.ManufacturerSpecificData;
        // The first section has the most bytes its length byte can describe
        byte[] bytes = [0xFF, manufacturer, .. new byte[254], 0x3B, manufacturer, .. new byte[58], 0x02, 0x0A, 0x08];

        AdvertisingData data = AdvertisingData.From(bytes);

        data.Select(section => (section.Type, section.Bytes.Length))
            .ShouldBe([
                (AdTypes.ManufacturerSpecificData, 254),
                (AdTypes.ManufacturerSpecificData, 58),
                (AdTypes.TxPowerLevel, 1),
            ]);
        data[2].Bytes.ToArray().ShouldBe([0x08]);
    }

    public static TheoryData<string, Func<AdvertisingData, AdvertisingData>> Builders =>
        new()
        {
            { "020102", data => data.WithFlags(AdvertisingDataFlags.GeneralDiscoverableMode) },
            { "020AFC", data => data.WithTxPower((TxPowerLevel)(-4)) },
            { "050944C3A976", data => data.WithCompleteLocalName("Dév") },
            { "050844C3A976", data => data.WithShortenedLocalName("Dév") },
            { "03030D18", data => data.WithCompleteListOfServiceUuids(0x180D) },
            { "0505DDCCBBAA", data => data.WithCompleteListOfServiceUuids(Uuid32) },
            // One section for each width
            {
                "05030D180A18" + "1107AB907856341234123412341278563412",
                data => data.WithCompleteListOfServiceUuids(0x180D, Uuid128, 0x180A)
            },
            { "03020D18", data => data.WithIncompleteListOfServiceUuids(0x180D) },
            { "0504DDCCBBAA", data => data.WithIncompleteListOfServiceUuids(Uuid32) },
            {
                "05020D180A18" + "1106AB907856341234123412341278563412",
                data => data.WithIncompleteListOfServiceUuids(0x180D, Uuid128, 0x180A)
            },
            { "05160D18AABB", data => data.WithServiceData(0x180D, [0xAA, 0xBB]) },
            { "0620DDCCBBAA01", data => data.WithServiceData(Uuid32, [0x01]) },
            { "1221AB907856341234123412341278563412FF", data => data.WithServiceData(Uuid128, [0xFF]) },
            { "05FF4C00AABB", data => data.WithManufacturerSpecificData(CompanyIdentifiers.AppleInc, [0xAA, 0xBB]) },
        };

    [Theory]
    [MemberData(nameof(Builders))]
    public void ABuilder_AddsItsSection(string expected, Func<AdvertisingData, AdvertisingData> build) =>
        Convert.ToHexString(build(AdvertisingData.Empty).ToByteArray()).ShouldBe(expected);

    [Fact]
    public void ABuilder_ReplacesItsSectionInPlace_AndAppendsANewOne_InACopy()
    {
        AdvertisingData original = AdvertisingData.From([(AdTypes.Flags, [0x01]), (AdTypes.TxPowerLevel, [0x08])]);

        AdvertisingData changed = original
            .WithFlags(AdvertisingDataFlags.GeneralDiscoverableMode)
            .WithCompleteLocalName("Dev");

        Convert.ToHexString(changed.ToByteArray()).ShouldBe("020102" + "020A08" + "0409446576");
        changed.Contains(AdTypes.CompleteLocalName).ShouldBeTrue();
        Convert.ToHexString(original.ToByteArray()).ShouldBe("020101" + "020A08");
        original.Contains(AdTypes.CompleteLocalName).ShouldBeFalse();
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("0101", null)]
    [InlineData("020A08", null)]
    [InlineData("020101", AdvertisingDataFlags.LimitedDiscoverableMode)]
    [InlineData(
        "020101" + "020102",
        AdvertisingDataFlags.LimitedDiscoverableMode | AdvertisingDataFlags.GeneralDiscoverableMode
    )]
    public void TryGetFlags_CombinesTheFlagsOfAllSections(string sections, AdvertisingDataFlags? expected)
    {
        bool isFound = Parse(sections).TryGetFlags(out AdvertisingDataFlags flags);

        isFound.ShouldBe(expected is not null);
        flags.ShouldBe(expected ?? AdvertisingDataFlags.None);
    }

    [Theory]
    [InlineData("020101", null, null)]
    [InlineData("0108", "", "")]
    [InlineData("0408446576", "Dev", "Dev")]
    [InlineData("0709446576696365", "Device", null)]
    [InlineData("0408446576" + "0709446576696365", "Device", "Dev")]
    public void TryGetLocalName_PrefersTheCompleteName(string sections, string? expected, string? expectedShortened)
    {
        AdvertisingData data = Parse(sections);

        data.TryGetLocalName(out string? name).ShouldBe(expected is not null);
        name.ShouldBe(expected);
        data.TryGetShortenedLocalName(out string? shortened).ShouldBe(expectedShortened is not null);
        shortened.ShouldBe(expectedShortened);
    }

    [Theory]
    [InlineData("")]
    [InlineData("020101")]
    [InlineData("0302BBAA", "AABB")]
    [InlineData("0503BBAACCAA", "AABB", "AACC")]
    [InlineData("0504DDCCBBAA", "AABBCCDD")]
    [InlineData("0905DDCCBBAAEECCBBAA", "AABBCCDD", "AABBCCEE")]
    [InlineData("1106FFEEDDCCBBAA99887766554433221100", "00112233-4455-6677-8899-aabbccddeeff")]
    [InlineData("1107FFEEDDCCBBAA99887766554433221100", "00112233-4455-6677-8899-aabbccddeeff")]
    [InlineData("0302BBAA" + "0503CCAADDAA", "AABB", "AACC", "AADD")]
    // A list that ends within a UUID
    [InlineData("0403BBAACC", "AABB")]
    [InlineData("0305BBAA")]
    public void GetServiceUuids_ReturnsTheUuidsOfAllLists(string sections, params string[] expected) =>
        Parse(sections).GetServiceUuids().Select(uuid => uuid.ToString()).ShouldBe(expected);

    [Theory]
    [InlineData("", null)]
    [InlineData("02FF4C", null)]
    [InlineData("04FF060001", null)]
    [InlineData("020101" + "07FF4C0012020002", "12020002")]
    [InlineData("04FF060001" + "04FF4C0002", "02")]
    public void TryGetManufacturerSpecificData_FindsTheDataOfTheCompany(string sections, string? expected)
    {
        bool isFound = Parse(sections)
            .TryGetManufacturerSpecificData(CompanyIdentifiers.AppleInc, out ReadOnlyMemory<byte> found);

        isFound.ShouldBe(expected is not null);
        Convert.ToHexString(found.Span).ShouldBe(expected ?? "");
    }

    [Fact]
    public void From_WithSectionLongerThanItsLengthByteCanDescribe_Throws()
    {
        (AdTypes Section, byte[] Bytes)[] sections = [(AdTypes.ManufacturerSpecificData, new byte[255])];

        Should.Throw<ArgumentOutOfRangeException>(() => AdvertisingData.From(sections));
    }

    [Fact]
    public void TryGetManufacturerSpecificData_OfAnyCompany_NamesTheFirstOne()
    {
        AdvertisingData data = Parse("04FF4C0002" + "04FF060001");

        data.TryGetManufacturerSpecificData(out CompanyIdentifiers company, out ReadOnlyMemory<byte> found)
            .ShouldBeTrue();
        company.ShouldBe(CompanyIdentifiers.AppleInc);
        found.ToArray().ShouldBe([0x02]);
        Parse("02FF4C").TryGetManufacturerSpecificData(out _, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("", "26FE", null)]
    [InlineData("021626", "26FE", null)]
    [InlineData("061626FE3E0A6E", "26FF", null)]
    [InlineData("061626FE3E0A6E", "26FE3E0A", null)]
    [InlineData("020101" + "061626FE3E0A6E", "26FE", "3E0A6E")]
    // 0xFE26 in its 128-bit form
    [InlineData("061626FE3E0A6E", "FB349B5F800000800010000026FE0000", "3E0A6E")]
    [InlineData("0620DDCCBBAA01", "DDCCBBAA", "01")]
    [InlineData("1221AB907856341234123412341278563412FF", "AB907856341234123412341278563412", "FF")]
    public void TryGetServiceData_FindsTheDataOfTheService_InAnyWidth(string sections, string uuid, string? expected)
    {
        bool isFound = Parse(sections)
            .TryGetServiceData(BleUuid.Read(Convert.FromHexString(uuid)), out ReadOnlyMemory<byte> found);

        isFound.ShouldBe(expected is not null);
        Convert.ToHexString(found.Span).ShouldBe(expected ?? "");
    }

    private static AdvertisingData Parse(string sections) => AdvertisingData.From(Convert.FromHexString(sections));
}
