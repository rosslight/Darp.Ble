using System.Collections.Concurrent;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A change of settings that is refused throws and is not undone, and the app sees what the controller does </summary>
public sealed class RefusedSettingsTests
{
    private static readonly AdvertisingData Earlier = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });
    private static readonly AdvertisingData Later = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x04 });

    // One byte more than legacy advertising carries
    private static readonly AdvertisingData LongerThanLegacy = AdvertisingData.From(
        (byte[])[0x1F, 0xFF, .. new byte[30]]
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ParametersTheControllerRefuses_LeaveTheSetOff_UntilItIsStarted()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        AdvertisingParameters earlier = set.Parameters;
        sets.Refuse(FakeAdvertisingSets.SetParameters, HciCommandStatus.UnsupportedFeatureOrParameterValue);

        BleException refusal = await Should.ThrowAsync<BleException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Slower(set), Token)
        );

        refusal.NativeCode.ShouldBe((int)HciCommandStatus.UnsupportedFeatureOrParameterValue);
        set.Parameters.ShouldBe(earlier);
        sets.OnAir.ShouldBeEmpty();
        sets.Accept();
        await set.SetAdvertisingParametersAndRestartAsync(Slower(set), Token);
        sets.OnAir.ShouldBeEmpty();
        await set.StartAsync(Token);
        sets.OnAir.ShouldBe([0]);
    }

    [Theory]
    [InlineData(FakeAdvertisingSets.SetData)]
    [InlineData(FakeAdvertisingSets.SetScanResponse)]
    internal async Task DataTheControllerRefuses_AreSentOnce_AndTheSetStaysOnAir(HciOpCode opCode)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvScanInd);
        bool isScanResponse = opCode is FakeAdvertisingSets.SetScanResponse;
        sets.Refuse(opCode, HciCommandStatus.UnspecifiedError);
        controller.StartRecording();

        await Should.ThrowAsync<BleException>(() => ChangeAsync(set, isScanResponse, Later));

        controller.Commands.ShouldBe([opCode]);
        sets.OnAir.ShouldBe([0]);
        (isScanResponse ? set.ScanResponseData : set.Data).ShouldBe(Earlier);
    }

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

    /// <summary> How much a set takes follows the type the controller took last </summary>
    [Fact]
    public async Task ASetThatIsNoLongerLegacy_TakesLongerData()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        AdvertisingParameters extended = set.Parameters with { Type = BleEventType.None };
        sets.Refuse(FakeAdvertisingSets.SetParameters, HciCommandStatus.UnsupportedFeatureOrParameterValue);
        await Should.ThrowAsync<BleException>(() => set.SetAdvertisingParametersAndRestartAsync(extended, Token));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            set.SetAdvertisingDataAsync(LongerThanLegacy, Token)
        );
        sets.Accept();

        await set.SetAdvertisingParametersAsync(extended, Token);

        await set.SetAdvertisingDataAsync(LongerThanLegacy, Token);
        set.Data.ShouldBe(LongerThanLegacy);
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

    [Fact]
    public async Task ScanSettingsTheControllerRefuses_EndTheScans()
    {
        await using var controller = new FakeController();
        // The interval follows the opcode, the length, address type, filter policy, PHYs and scan type
        controller.Answer(HciOpCode.HCI_LE_Set_Extended_Scan_Parameters, command =>
            [
                HciMessage.CommandCompleteEventToHost(
                    BitConverter.ToUInt16(command.PduBytes, 7) > 16000 ? "01412012" : "01412000"
                ),
            ]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        BleScanParameters parameters = adapter.Observer.Parameters;
        // Disposed only at the end, which fails while a read of it runs
        IAsyncEnumerator<IGapAdvertisement> running = adapter.Observer.ScanAsync(Token).GetAsyncEnumerator(Token);
        await HearAsync(running, controller);

        BleException refusal = await Should.ThrowAsync<BleException>(() =>
            adapter.Observer.ConfigureAsync(new BleScanParameters { ScanInterval = TimeSpan.FromSeconds(20) }, Token)
        );

        (await Should.ThrowAsync<BleException>(() => EndAsync(running).WithWatchdog())).ShouldBeSameAs(refusal);
        await running.DisposeAsync();
        adapter.Observer.Parameters.ShouldBe(parameters);
        await using IAsyncEnumerator<IGapAdvertisement> later = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        await HearAsync(later, controller);
    }

    /// <summary> Reports advertisements until the scan delivers one </summary>
    private static async Task HearAsync(IAsyncEnumerator<IGapAdvertisement> scan, FakeController controller)
    {
        Task<bool> hearing = scan.MoveNextAsync().AsTask();
        // Again and again, as a scan that is starting does not listen yet
        await Watchdog.UntilAsync(() => hearing.IsCompleted, step: () => _ = controller.PushAsync(Report));
        (await hearing).ShouldBeTrue();
    }

    private static async Task EndAsync(IAsyncEnumerator<IGapAdvertisement> scan)
    {
        while (await scan.MoveNextAsync()) { }
    }

    private static readonly HciMessage Report = HciMessage.LeEventToHost(
        "0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C0012020000"
    );

    /// <summary> The link comes up while the set stops, and the controller reports the end of the set only afterwards </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACentralThatConnectsBetweenTheStopAndTheStartOfAChange_StopsTheSet(
        bool isRefused,
        bool autoRestart
    )
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartConnectableAsync(adapter, autoRestart);
        var enables = new RecordedEnables(controller, number =>
            number is 1
                ? [HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral), RecordedEnables.Accepted]
                : [RecordedEnables.Accepted]
        );
        controller.Answer(FakeAdvertisingSets.SetParameters, _ =>
            [
                HciAdapter.SetTerminated(0, 1),
                HciMessage.CommandCompleteEventToHost(isRefused ? "0136201100" : "0136200000"),
            ]
        );

        Task changing = set.SetAdvertisingParametersAndRestartAsync(Slower(set), Token);

        if (isRefused)
            await Should.ThrowAsync<BleException>(changing);
        else
            await changing;
        enables.Sent.ShouldBe([false]);
        await DisconnectAsync(adapter, controller);
        await enables.ShouldEndWithAsync(set, autoRestart ? [false, true] : [false]);
    }

    [Theory]
    [InlineData(BleEventType.AdvNonConnInd)] // The controller takes the address, but keeps sending the earlier one
    [InlineData(BleEventType.AdvInd)] // The controller refuses it
    public async Task TheAddressASetShows_IsTheOneItAdvertisesWith(BleEventType type)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, type);
        BleAddress address = BleAddress.NewRandomStaticAddress();

        await Should.ThrowAsync<InvalidOperationException>(() => set.SetRandomAddressAsync(address, Token));

        AddressOf(sets.Sent(0)).ShouldBe(set.RandomAddress);
        await set.StopAsync(Token);
        await set.SetRandomAddressAsync(address, Token);
        await set.StartAsync(Token);
        set.RandomAddress.ShouldBe(address);
        AddressOf(sets.Sent(0)).ShouldBe(address);
    }

    private static BleAddress AddressOf(FakeAdvertisingSets.Transmission? sent)
    {
        byte[] bytes = Convert.FromHexString(sent.ShouldNotBeNull().Address);
        return BleAddress.CreateRandomAddress((UInt48)BitConverter.ToUInt64([.. bytes, 0, 0]));
    }

    private static AdvertisingParameters Slower(AdvertisingSet set) =>
        set.Parameters with
        {
            MinPrimaryAdvertisingInterval = TimeSpan.FromSeconds(2),
            MaxPrimaryAdvertisingInterval = TimeSpan.FromSeconds(3),
        };

    private static Task<AdvertisingSet> StartConnectableAsync(BleAdapter adapter, bool autoRestart) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            Earlier,
            TimeSpan.FromSeconds(1),
            BleEventType.AdvInd,
            autoRestart: autoRestart,
            cancellationToken: Token
        );

    /// <summary> The one central leaves </summary>
    private static async Task DisconnectAsync(BleAdapter adapter, FakeController controller)
    {
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        await controller.PushAsync(
            HciMessages.HciDisconnectionCompleteEvent(1, HciCommandStatus.RemoteUserTerminatedConnection)
        );
        await central.Disconnected.WithWatchdog();
    }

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

    /// <summary> Whether each enable command since its creation starts or stops the set, with an answer by its number </summary>
    private sealed class RecordedEnables
    {
        public static readonly HciMessage Accepted = HciMessage.CommandCompleteEventToHost("01392000");

        private readonly ConcurrentQueue<bool> _sent = [];

        public RecordedEnables(FakeController controller, Func<int, HciMessage[]> answer)
        {
            controller.Answer(FakeAdvertisingSets.Enable, command =>
            {
                _sent.Enqueue(command.PduBytes[3] is 0x01);
                return answer(_sent.Count);
            });
        }

        public bool[] Sent => [.. _sent];

        /// <summary> Waits for the last command, or for an operation of the set that runs after a restart would have </summary>
        public async Task ShouldEndWithAsync(AdvertisingSet set, bool[] expected)
        {
            await Watchdog.UntilAsync(() => Sent.Length >= expected.Length);
            await set.SetAdvertisingDataAsync(Later, Token);
            Sent.ShouldBe(expected);
        }
    }
}
