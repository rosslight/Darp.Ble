using System.Collections.Concurrent;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> A change of settings that is refused leaves what ran before as it was, and the app sees what the controller does </summary>
public sealed class RefusedSettingsTests
{
    private const int NotPutBackWarning = 2135;

    private static readonly AdvertisingData Earlier = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x06 });
    private static readonly AdvertisingData Later = AdvertisingData.From(new byte[] { 0x02, 0x01, 0x04 });
    private static readonly AdvertisingData TooLong = AdvertisingData.Empty.WithCompleteLocalName("Too long");

    private static readonly HciMessage ParametersAccepted = HciMessage.CommandCompleteEventToHost("0136200000");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(10, typeof(ArgumentOutOfRangeException))] // Below the 20 ms of the specification: never sent
    [InlineData(50, typeof(BleException))] // Refused by the controller
    public async Task ParametersTheControllerDoesNotTake_LeaveTheSetAdvertisingAsBefore(int intervalMs, Type exception)
    {
        await using var controller = new FakeController();
        // 100 ms
        var sets = new FakeAdvertisingSets(controller) { ShortestInterval = 160 };
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        AdvertisingParameters parameters = set.Parameters;
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();
        TimeSpan interval = TimeSpan.FromMilliseconds(intervalMs);

        Exception thrown = await Should.ThrowAsync<Exception>(() =>
            set.SetAdvertisingParametersAndRestartAsync(
                parameters with
                {
                    MinPrimaryAdvertisingInterval = interval,
                    MaxPrimaryAdvertisingInterval = interval,
                },
                Token
            )
        );

        thrown.ShouldBeOfType(exception);
        set.Parameters.ShouldBe(parameters);
        sets.Sent(0).ShouldBe(sent);
    }

    /// <summary> The controller takes the parameters, but refuses to start: scannable extended advertising needs a scan response </summary>
    [Fact]
    public async Task ParametersTheControllerDoesNotStartWith_LeaveTheSetAdvertisingAsBefore()
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        AdvertisingParameters parameters = set.Parameters;
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();

        await Should.ThrowAsync<BleException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(
                new AdvertisingParameters { Type = BleEventType.Scannable },
                Token
            )
        );

        set.Parameters.ShouldBe(parameters);
        sets.Sent(0).ShouldBe(sent);
    }

    [Theory]
    [InlineData(false, new byte[] { 0x02, 0x01, 0x04 })]
    [InlineData(true, new byte[] { 0x02, 0x01, 0x04 })]
    [InlineData(false, new byte[] { 0x00, 0x00, 0x00 })] // Bytes, but no section
    [InlineData(true, new byte[] { 0x00, 0x00, 0x00 })]
    public async Task DataTheControllerDoesNotTake_LeaveTheEarlierOnAir(bool isScanResponse, byte[] bytes)
    {
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller) { LongestData = 5 };
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvScanInd);
        // The latest data the controller took, not those the set was created with
        AdvertisingData latest = AdvertisingData.From(bytes);
        await ChangeAsync(set, isScanResponse, latest);
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();

        await Should.ThrowAsync<BleException>(() => ChangeAsync(set, isScanResponse, TooLong));

        (isScanResponse ? set.ScanResponseData : set.Data).ShouldBe(latest);
        sets.Sent(0).ShouldBe(sent);
    }

    /// <summary> The controller ran the command, but the app has to take the change as failed </summary>
    [Theory]
    [InlineData(FakeAdvertisingSets.SetParameters)]
    [InlineData(FakeAdvertisingSets.SetAddress)]
    [InlineData(FakeAdvertisingSets.SetData)]
    [InlineData(FakeAdvertisingSets.SetScanResponse)]
    internal async Task AChangeWithoutAnAnswer_IsUndone(HciOpCode opCode)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        // Without data, which the change would add
        await using AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            BleEventType.AdvScanInd,
            cancellationToken: Token
        );
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();
        await set.StopAsync(Token);
        sets.LoseNextAnswer(opCode);

        Task changing = ChangeAsync(set, opCode);
        await HciAdapter.TimeOutAsync(changing, time);
        await Should.ThrowAsync<BleException>(changing);
        await StartAsync(set, time);

        sets.Sent(0).ShouldBe(sent);
    }

    /// <summary> The controller took the change, its answer is lost, and it then refuses the earlier setting </summary>
    [Theory]
    [InlineData(FakeAdvertisingSets.SetParameters)]
    [InlineData(FakeAdvertisingSets.SetAddress)]
    [InlineData(FakeAdvertisingSets.SetData)]
    [InlineData(FakeAdvertisingSets.SetScanResponse)]
    internal async Task ASetWithAnUnknownSetting_DoesNotStart_UntilTheControllerTakesTheEarlierOne(HciOpCode opCode)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvScanInd);
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();
        await set.StopAsync(Token);
        controller.StartRecording();
        sets.LoseNextAnswer(opCode);
        Task changing = ChangeAsync(set, opCode);
        await controller.WaitForCommandAsync(opCode);
        sets.Refuse(opCode, HciCommandStatus.UnspecifiedError);
        await HciAdapter.TimeOutAsync(changing, time);
        await Should.ThrowAsync<BleException>(changing);

        await Should.ThrowAsync<BleException>(() => StartAsync(set, time));
        sets.OnAir.ShouldBeEmpty();

        sets.Accept();
        await StartAsync(set, time);
        sets.Sent(0).ShouldBe(sent);
    }

    [Fact]
    public async Task ParametersWithoutAnAnswer_ThatCannotBePutBack_LeaveTheSetOffAir()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        controller.StartRecording();
        sets.LoseNextAnswer(FakeAdvertisingSets.SetParameters);
        Task changing = set.SetAdvertisingParametersAndRestartAsync(Slower(set), Token);
        await controller.WaitForCommandAsync(FakeAdvertisingSets.SetParameters);
        sets.Refuse(FakeAdvertisingSets.SetParameters, HciCommandStatus.UnspecifiedError);
        await HciAdapter.TimeOutAsync(changing, time);

        await Should.ThrowAsync<BleException>(changing);

        sets.OnAir.ShouldBeEmpty();
    }

    /// <summary> The start of the change gets no answer, and the controller reports a central while the set stops again </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACentralThatConnectsWhileAChangeIsUndone_StopsTheSet(bool autoRestart)
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartConnectableAsync(adapter, autoRestart);
        var enables = new RecordedEnables(controller, number =>
            number switch
            {
                2 => [FakeController.CommandStatus(HciOpCode.None)],
                3 =>
                [
                    HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral),
                    HciAdapter.SetTerminated(0, 1),
                    RecordedEnables.Accepted,
                ],
                _ => [RecordedEnables.Accepted],
            }
        );

        Task changing = set.SetAdvertisingParametersAndRestartAsync(Slower(set), Token);
        // Not longer, so the stop that undoes the change does not time out while the host handles the connection
        await Watchdog.UntilAsync(
            () => enables.Sent.Length == 3,
            step: () => time.Advance(TimeSpan.FromMilliseconds(20))
        );

        await Should.ThrowAsync<BleException>(changing.WithWatchdog());
        enables.Sent.ShouldBe([false, true, false]);
        await DisconnectAsync(adapter, controller);
        await enables.ShouldEndWithAsync(set, autoRestart ? [false, true, false, true] : [false, true, false]);
    }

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

    /// <summary> The link comes up while the set stops, and the controller reports the end of the set only while the next start puts a setting back </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACentralThatIsReportedWhileASettingIsPutBack_LeavesTheSetStoppable(
        bool isChange,
        bool autoRestart
    )
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartConnectableAsync(adapter, autoRestart);
        var enables = new RecordedEnables(controller, number =>
            number is 1
                ? [HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral), RecordedEnables.Accepted]
                : [RecordedEnables.Accepted]
        );
        // The parameters get no answer, or the data are refused; then the earlier ones are put back
        AnswerInTurn(
            controller,
            isChange ? FakeAdvertisingSets.SetParameters : FakeAdvertisingSets.SetData,
            [isChange ? FakeController.CommandStatus(HciOpCode.None) : DataAnswer("45")],
            [HciAdapter.SetTerminated(0, 1), isChange ? ParametersAccepted : DataAnswer("00")],
            [isChange ? ParametersAccepted : DataAnswer("00")]
        );

        if (isChange)
        {
            // Puts the parameters back as part of the change
            Task changing = set.SetAdvertisingParametersAndRestartAsync(Slower(set), Token);
            await HciAdapter.TimeOutAsync(changing, time);
            await Should.ThrowAsync<BleException>(changing);
        }
        else
        {
            await set.StopAsync(Token);
            await Should.ThrowAsync<BleException>(() => set.SetAdvertisingDataAsync(Later, Token));
            await StartAsync(set, time);
        }

        enables.Sent.ShouldBe([false, true]);
        await DisconnectAsync(adapter, controller);
        await enables.ShouldEndWithAsync(set, autoRestart ? [false, true, false, true] : [false, true]);
        // Whatever is on air, stopping the set ends it
        await set.StopAsync(Token);
        enables.Sent[^1].ShouldBeFalse();
    }

    [Fact]
    public async Task AStopWithoutAnAnswer_StillLeavesTheSetAdvertisingAsBefore()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        FakeAdvertisingSets.Transmission? sent = sets.Sent(0).ShouldNotBeNull();
        sets.LoseNextAnswer(FakeAdvertisingSets.Enable);

        Task changing = set.SetAdvertisingParametersAndRestartAsync(new AdvertisingParameters(), Token);
        await HciAdapter.TimeOutAsync(changing, time);

        await Should.ThrowAsync<BleException>(changing);
        sets.Sent(0).ShouldBe(sent);
    }

    [Fact]
    public async Task DataThatCannotBePutBack_AreLogged()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        var sets = new FakeAdvertisingSets(controller);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: loggerFactory);
        await using AdvertisingSet set = await StartAsync(adapter, BleEventType.AdvNonConnInd);
        sets.Refuse(FakeAdvertisingSets.SetData, HciCommandStatus.UnspecifiedError);

        await Should.ThrowAsync<BleException>(() => set.SetAdvertisingDataAsync(Later, Token));

        loggerFactory.Entries.Count(entry => entry.EventId.Id == NotPutBackWarning).ShouldBe(1);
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

    [Theory]
    [InlineData(41, typeof(ArgumentOutOfRangeException))] // Above the 40.96 s of the specification: never sent
    [InlineData(20, typeof(BleException))] // Refused by the controller
    public async Task ScanSettingsTheControllerDoesNotTake_LeaveTheScansAsTheyWere(int intervalSeconds, Type exception)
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
        await using IAsyncEnumerator<IGapAdvertisement> running = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        await HearAsync(running, controller, 1);

        Exception thrown = await Should.ThrowAsync<Exception>(() =>
            adapter.Observer.ConfigureAsync(
                new BleScanParameters { ScanInterval = TimeSpan.FromSeconds(intervalSeconds) },
                Token
            )
        );

        thrown.ShouldBeOfType(exception);
        adapter.Observer.Parameters.ShouldBe(parameters);
        await HearAsync(running, controller, 2);
        await running.DisposeAsync();
        await using IAsyncEnumerator<IGapAdvertisement> later = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        await HearAsync(later, controller, 3);
    }

    /// <summary> Reports advertisements with this number until the scan delivers one; those of an earlier call do not count </summary>
    private static async Task HearAsync(
        IAsyncEnumerator<IGapAdvertisement> scan,
        FakeController controller,
        byte number
    )
    {
        Task hearing = ReadUntilAsync(scan, number);
        // Again and again, as a scan that is starting does not listen yet
        await Watchdog.UntilAsync(() => hearing.IsCompleted, step: () => _ = controller.PushAsync(Report(number)));
        await hearing;
    }

    private static async Task ReadUntilAsync(IAsyncEnumerator<IGapAdvertisement> scan, byte number)
    {
        do (await scan.MoveNextAsync()).ShouldBeTrue();
        while (scan.Current.Data.ToByteArray()[^1] != number);
    }

    /// <summary> One legacy report; the number is the last byte of its data </summary>
    private static HciMessage Report(byte number) =>
        HciMessage.LeEventToHost($"0D0110000115C4911966EE0100FF7FB40000FF0000000000000807FF4C00120200{number:X2}");

    private static BleAddress AddressOf(FakeAdvertisingSets.Transmission? sent)
    {
        byte[] bytes = Convert.FromHexString(sent.ShouldNotBeNull().Address);
        return BleAddress.CreateRandomAddress((UInt48)BitConverter.ToUInt64([.. bytes, 0, 0]));
    }

    private static Task ChangeAsync(AdvertisingSet set, HciOpCode opCode) =>
        opCode switch
        {
            FakeAdvertisingSets.SetParameters => set.SetAdvertisingParametersAsync(Slower(set), Token),
            FakeAdvertisingSets.SetAddress => set.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token),
            _ => ChangeAsync(set, opCode is FakeAdvertisingSets.SetScanResponse, Later),
        };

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

    /// <summary> Answers each command with the next answer; the last one stays </summary>
    private static void AnswerInTurn(FakeController controller, HciOpCode opCode, params HciMessage[][] answers)
    {
        var number = 0;
        controller.Answer(opCode, _ => answers[Math.Min(number++, answers.Length - 1)]);
    }

    private static HciMessage DataAnswer(string status) => HciMessage.CommandCompleteEventToHost($"013720{status}");

    /// <summary> Starts the set while the clock runs: a command may wait for the lost answer to an earlier one </summary>
    private static async Task StartAsync(AdvertisingSet set, FakeTimeProvider time)
    {
        Task starting = set.StartAsync(Token);
        await HciAdapter.TimeOutAsync(starting, time);
        await starting.WithWatchdog();
    }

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
