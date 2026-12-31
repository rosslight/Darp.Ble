using System.Buffers.Binary;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Scanning on an HCI adapter </summary>
public sealed class ObserverTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // One legacy report: random address EE661991C415, RSSI -76, manufacturer data of Apple
    private static readonly HciMessage Report = HciMessage.LeEventToHost(
        "0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000"
    );

    [Fact]
    public async Task AScan_RunsTheControllersScan_AndDeliversItsReports()
    {
        await using var controller = new FakeController();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);

        IAsyncEnumerator<IGapAdvertisement> scan = await ScanAsync(controller, adapter);
        IGapAdvertisement advertisement = scan.Current;
        await scan.DisposeAsync();

        advertisement.Address.ShouldBe(new BleAddress(BleAddressType.Random, (UInt48)0xEE661991C415));
        advertisement.Rssi.ShouldBe((Rssi)(-76));
        advertisement.Timestamp.ShouldBe(time.GetUtcNow());
        advertisement.Data.ToByteArray().ShouldBe(Convert.FromHexString("07FF4C0012020000"));
        await Verifier.Verify(controller.Messages);
    }

    // In units of 0.625 ms, rounded; after the type active, the interval and the window
    [Theory]
    [InlineData(1000, 30.2, "4006" + "3000")]
    [InlineData(2.5, 2.5, "0400" + "0400")]
    [InlineData(40959.375, 40959.375, "FFFF" + "FFFF")]
    public async Task ScanTimings_AreSentInTheControllersUnit(double interval, double window, string sent)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await adapter.Observer.ConfigureAsync(Timings(interval, window), Token);

        await using IAsyncEnumerator<IGapAdvertisement> scan = await ScanAsync(controller, adapter);

        Convert.ToHexString(controller.Messages[0].PduBytes).ShouldBe("412008" + "010001" + "01" + sent);
    }

    [Theory]
    [InlineData(100, 2.4)]
    [InlineData(40960, 100)]
    public async Task ScanTimingsTheControllerCannotDo_AreRejected_AndTheScanGoesOn(double interval, double window)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using IAsyncEnumerator<IGapAdvertisement> scan = await ScanAsync(controller, adapter);
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            adapter.Observer.ConfigureAsync(Timings(interval, window), Token)
        );
        await controller.PushAsync(Report);

        (await scan.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        controller.Commands.ShouldBeEmpty();
    }

    // Event type bits of extended reports: the scan response flag, and the data status in bits 5 and 6
    private const ushort ScanResponse = 0b01000;
    private const ushort MoreDataToCome = 0b01 << 5;
    private const ushort Truncated = 0b10 << 5;

    // Ten manufacturer data sections of 31 bytes each, so 310 bytes; a controller has to split them
    private static readonly byte[] LongData =
    [
        .. Enumerable.Range(0, 10).SelectMany(i => (byte[])[0x1E, 0xFF, .. Enumerable.Repeat((byte)i, 29)]),
    ];

    /// <summary> One extended report from a random address, with advertising SID 1 </summary>
    private static HciMessage ExtendedReport(ushort eventType, ulong address, ReadOnlySpan<byte> data)
    {
        byte[] parameters = new byte[2 + 24 + data.Length];
        parameters[0] = 0x0D;
        parameters[1] = 1;
        Span<byte> report = parameters.AsSpan(2);
        BinaryPrimitives.WriteUInt16LittleEndian(report, eventType);
        report[2] = 0x01;
        BinaryPrimitives.WriteUInt64LittleEndian(report[3..11], address);
        report[9] = 0x01;
        report[10] = 0x02;
        report[11] = 0x01;
        report[12] = 0x7F;
        report[13] = 0xB4;
        report[16] = 0xFF;
        report[23] = (byte)data.Length;
        data.CopyTo(report[24..]);
        return HciMessage.LeEventToHost(parameters);
    }

    [Fact]
    public async Task AnAdvertisementInSeveralReports_ArrivesAsOne_ApartFromWhatIsReportedInBetween()
    {
        IReadOnlyList<IGapAdvertisement> heard = await HearAsync(
            3,
            ExtendedReport(MoreDataToCome, 0xC0FFEE, LongData.AsSpan(0, 200)),
            ExtendedReport(0, 0xBEEF, [0x02, 0x01, 0x06]),
            ExtendedReport(ScanResponse, 0xC0FFEE, [0x02, 0x01, 0x05]),
            ExtendedReport(0, 0xC0FFEE, LongData.AsSpan(200))
        );

        heard
            .Select(advertisement => ((ulong)advertisement.Address.Value, advertisement.EventType))
            .ShouldBe([
                (0xBEEF, BleEventType.None),
                (0xC0FFEE, BleEventType.ScanResponse),
                (0xC0FFEE, BleEventType.None),
            ]);
        heard[0].Data.ToByteArray().ShouldBe([0x02, 0x01, 0x06]);
        heard[1].Data.ToByteArray().ShouldBe([0x02, 0x01, 0x05]);
        heard[2].Data.ToByteArray().ShouldBe(LongData);
        heard[2].Data.Count.ShouldBe(10);
    }

    [Fact]
    public async Task AnAdvertisementTheControllerCutOff_ArrivesMarked_WithTheSectionsThatAreWhole()
    {
        IReadOnlyList<IGapAdvertisement> heard = await HearAsync(
            2,
            ExtendedReport(MoreDataToCome, 0xC0FFEE, LongData.AsSpan(0, 200)),
            ExtendedReport(Truncated, 0xC0FFEE, LongData.AsSpan(200, 20)),
            ExtendedReport(0, 0xC0FFEE, [0x02, 0x01, 0x06])
        );

        heard[0].IsDataTruncated.ShouldBeTrue();
        heard[0].EventType.ShouldBe(BleEventType.None);
        heard[0].Data.Count.ShouldBe(7);
        heard[0].Data.ToByteArray().ShouldBe(LongData[..220]);
        heard[1].IsDataTruncated.ShouldBeFalse();
        heard[1].Data.ToByteArray().ShouldBe([0x02, 0x01, 0x06]);
    }

    [Fact]
    public async Task AnAdvertisementLongerThanAnyCanBe_IsDroppedWithAllItsParts()
    {
        HciMessage[] tooLong =
        [
            .. Enumerable.Range(0, 9).Select(_ => ExtendedReport(MoreDataToCome, 0xC0FFEE, new byte[200])),
            ExtendedReport(0, 0xC0FFEE, [0x02, 0x01, 0x06]),
        ];

        IReadOnlyList<IGapAdvertisement> heard = await HearAsync(
            1,
            [.. tooLong, ExtendedReport(0, 0xBEEF, [0x02, 0x01, 0x06])]
        );

        heard[0].Address.Value.ShouldBe((UInt48)0xBEEF);
    }

    private static BleScanParameters Timings(double interval, double window) =>
        new()
        {
            ScanType = ScanType.Active,
            ScanInterval = TimeSpan.FromMilliseconds(interval),
            ScanWindow = TimeSpan.FromMilliseconds(window),
        };

    /// <summary> Starts a scan, which heard one report </summary>
    private static async Task<IAsyncEnumerator<IGapAdvertisement>> ScanAsync(
        FakeController controller,
        BleAdapter adapter
    )
    {
        IAsyncEnumerator<IGapAdvertisement> scan = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token);
        ValueTask<bool> next = scan.MoveNextAsync();
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        await controller.PushAsync(Report);
        (await next.AsTask().WithWatchdog()).ShouldBeTrue();
        return scan;
    }

    /// <summary> The first advertisements a scan delivers of the reports </summary>
    private static async Task<IReadOnlyList<IGapAdvertisement>> HearAsync(int count, params HciMessage[] reports)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using IAsyncEnumerator<IGapAdvertisement> scan = await ScanAsync(controller, adapter);
        foreach (HciMessage report in reports)
            await controller.PushAsync(report);
        List<IGapAdvertisement> heard = [];
        while (heard.Count < count && await scan.MoveNextAsync().AsTask().WithWatchdog())
            heard.Add(scan.Current);
        return heard;
    }
}
