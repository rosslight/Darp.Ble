using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Shouldly;

namespace Darp.Ble.HciHost.Tests.Hci;

/// <summary> The packets that are read by hand: a peer or a controller may send anything </summary>
public sealed class PduTests
{
    private const string FindInformation = "Find Information Response";
    private const string ReadByType = "Read By Type Response";
    private const string ReadByGroupType = "Read By Group Type Response";
    private const string AdvertisingReport = "Extended Advertising Report";

    [Theory]
    [InlineData(FindInformation, "")]
    // Another opcode, a format that does not exist, no entry, half an entry, and one and a half
    [InlineData(FindInformation, "0401190061FF")]
    [InlineData(FindInformation, "0503190061FF")]
    [InlineData(FindInformation, "0501")]
    [InlineData(FindInformation, "0501190061")]
    [InlineData(FindInformation, "0501190061FF00")]
    [InlineData(ReadByType, "")]
    // Another opcode, entries without a length or shorter than their handle, no entry, half an entry, and one and a half
    [InlineData(ReadByType, "0807180008190061FF")]
    [InlineData(ReadByType, "0900180008190061FF")]
    [InlineData(ReadByType, "0901180008190061FF")]
    [InlineData(ReadByType, "0907")]
    [InlineData(ReadByType, "0907180008190061")]
    [InlineData(ReadByType, "0907180008190061FF00")]
    [InlineData(ReadByGroupType, "")]
    [InlineData(ReadByGroupType, "100601000B000018")]
    [InlineData(ReadByGroupType, "110001000B000018")]
    [InlineData(ReadByGroupType, "1106")]
    [InlineData(ReadByGroupType, "110601000B0000")]
    [InlineData(ReadByGroupType, "110601000B00001800")]
    [InlineData(AdvertisingReport, "")]
    [InlineData(AdvertisingReport, "0D")]
    // One report is announced
    [InlineData(AdvertisingReport, "0D01")]
    public void AMalformedPacket_IsNotRead(string packet, string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        int decoded;

        bool isRead = packet switch
        {
            FindInformation => AttFindInformationRsp.TryReadLittleEndian(bytes, out _, out decoded),
            ReadByType => AttReadByTypeRsp.TryReadLittleEndian(bytes, out _, out decoded),
            ReadByGroupType => AttReadByGroupTypeRsp.TryReadLittleEndian(bytes, out _, out decoded),
            _ => HciLeExtendedAdvertisingReportEvent.TryReadLittleEndian(bytes, out _, out decoded),
        };

        isRead.ShouldBeFalse();
        decoded.ShouldBe(0);
    }

    [Fact]
    public void FindInformation_With128BitTypes_IsRead()
    {
        byte[] bytes = Convert.FromHexString("050219000000FFE000001000800000805F9B34FB");

        AttFindInformationRsp.TryReadLittleEndian(bytes, out AttFindInformationRsp value).ShouldBeTrue();

        AttFindInformationData entry = value.InformationData.ToArray().ShouldHaveSingleItem();
        entry.Handle.ShouldBe((ushort)0x0019);
        entry.Uuid.ToArray().ShouldBe(bytes[4..]);
    }

    [Fact]
    public void AConnectionUpdateOfAController_HasItsFieldsInOrder()
    {
        // Received from an nRF52840 controller: handle 15, interval 12 (15 ms), latency 0, timeout 960 (9.6 s)
        byte[] bytes = Convert.FromHexString("03000F000C000000C003");

        HciLeConnectionUpdateCompleteEvent.TryReadLittleEndian(bytes, out var value).ShouldBeTrue();

        value.ShouldBe(
            new HciLeConnectionUpdateCompleteEvent
            {
                SubEventCode = HciLeMetaSubEventType.HCI_LE_Connection_Update_Complete,
                Status = HciCommandStatus.Success,
                ConnectionHandle = 15,
                ConnectionInterval = 12,
                PeripheralLatency = 0,
                SupervisionTimeout = 960,
            }
        );
    }
}
