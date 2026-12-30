using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gap;
using Shouldly;

namespace Darp.Ble.Tests.Gap;

public sealed class AdvertisingDataTests
{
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
    public void From_WithSectionOfMaximumLength_ReturnsSection()
    {
        byte[] bytes = [0xFF, (byte)AdTypes.ManufacturerSpecificData, .. new byte[254]];

        AdvertisingData advertisingData = AdvertisingData.From(bytes);

        advertisingData.Count.ShouldBe(1);
        advertisingData[0].Bytes.Length.ShouldBe(254);
    }

    [Fact]
    public void From_WithMoreThan255Bytes_ReturnsAllSections()
    {
        byte[] bytes =
        [
            0xC9,
            (byte)AdTypes.ManufacturerSpecificData,
            .. new byte[200],
            0x3B,
            (byte)AdTypes.ManufacturerSpecificData,
            .. new byte[58],
            0x02,
            (byte)AdTypes.TxPowerLevel,
            0x0A,
        ];

        AdvertisingData advertisingData = AdvertisingData.From(bytes);

        advertisingData
            .Select(x => x.Type)
            .ShouldBe([AdTypes.ManufacturerSpecificData, AdTypes.ManufacturerSpecificData, AdTypes.TxPowerLevel]);
        advertisingData[2].Bytes.ToArray().ShouldBe([0x0A]);
    }
}
