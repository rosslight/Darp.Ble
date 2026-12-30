using Darp.Ble.Gap;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A change of settings that is refused throws and is not undone, and the app sees what the controller does </summary>
public sealed class RefusedSettingsTests
{
    private static readonly AdvertisingData Earlier = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });

    // One byte more than legacy advertising carries
    private static readonly AdvertisingData LongerThanLegacy = AdvertisingData.From(
        (byte[])[0x1F, 0xFF, .. new byte[30]]
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataLongerThanLegacyAdvertisingCarries_AreNotSent(bool isScanResponse)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvScanInd);
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => ChangeAsync(set, isScanResponse, LongerThanLegacy));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(
                set.Parameters,
                isScanResponse ? null : LongerThanLegacy,
                isScanResponse ? LongerThanLegacy : null,
                Token
            )
        );

        controller.Commands.ShouldBeEmpty();
        sets.Sent(0).ShouldBe(sent);
    }

    [Theory]
    [InlineData(19.9, 1000)]
    [InlineData(1000, 10485760)]
    public async Task AdvertisingIntervalsOutsideTheRange_AreNotSent_AndTheSetStaysOnAir(
        double shortest,
        double longest
    )
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        AdvertisingParameters outside = set.Parameters with
        {
            MinPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(shortest),
            MaxPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(longest),
        };
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(outside, Token)
        );

        controller.Commands.ShouldBeEmpty();
        sets.OnAir.ShouldBe([0]);
    }

    [Theory]
    [InlineData(20, 0x000020)]
    [InlineData(10485759.375, 0xFFFFFF)]
    public async Task TheShortestAndTheLongestAdvertisingInterval_AreSent(double milliseconds, int sent)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        TimeSpan interval = TimeSpan.FromMilliseconds(milliseconds);
        AdvertisingParameters parameters = set.Parameters with
        {
            MinPrimaryAdvertisingInterval = interval,
            MaxPrimaryAdvertisingInterval = interval,
        };

        await set.SetAdvertisingParametersAndRestartAsync(parameters, Token);

        sets.Sent(0).ShouldNotBeNull().Interval.ShouldBe(sent);
    }

    [Theory]
    [InlineData(2.4, 100)]
    [InlineData(100, 40960)]
    public async Task ScanTimingsOutsideTheRange_AreNotSent_AndTheScansGoOn(double window, double interval)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using IAsyncEnumerator<IGapAdvertisement> running = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        await HearAsync(running, controller);
        controller.StartRecording();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            adapter.Observer.ConfigureAsync(
                new BleScanParameters
                {
                    ScanWindow = TimeSpan.FromMilliseconds(window),
                    ScanInterval = TimeSpan.FromMilliseconds(interval),
                },
                Token
            )
        );

        controller.Commands.ShouldBeEmpty();
    }

    /// <summary> Reports advertisements until the scan delivers one </summary>
    private static async Task HearAsync(IAsyncEnumerator<IGapAdvertisement> scan, FakeController controller)
    {
        Task<bool> hearing = scan.MoveNextAsync().AsTask();
        // Again and again, as a scan that is starting does not listen yet
        await Watchdog.UntilAsync(() => hearing.IsCompleted, step: () => _ = controller.PushAsync(Report));
        (await hearing).ShouldBeTrue();
    }

    private static readonly HciMessage Report = HciMessage.LeEventToHost(
        "0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000"
    );

    private static Task ChangeAsync(AdvertisingSet set, bool isScanResponse, AdvertisingData data) =>
        isScanResponse ? set.SetScanResponseDataAsync(data, Token) : set.SetAdvertisingDataAsync(data, Token);

    private static Task<AdvertisingSet> StartAsync(BleAdapter adapter, BleEventType type) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            Earlier,
            TimeSpan.FromSeconds(1),
            type,
            scanResponseData: type.HasFlag(BleEventType.Scannable) ? Earlier : null,
            cancellationToken: Token
        );
}
