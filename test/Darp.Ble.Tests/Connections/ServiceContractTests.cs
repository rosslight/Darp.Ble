using Darp.Ble.Connections;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gatt;
using Darp.Ble.Gatt.Services;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> The service contracts of the library, hosted and used through the Mock </summary>
public sealed class ServiceContractTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheGapService_IsServedWithDefaults_AndChangesReachCentrals()
    {
        await using MockHost mock = await MockHost.OpenAsync(_ => { });
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteGapService gap = await connection.DiscoverGapServiceAsync(Token);

        (await gap.DeviceName.ReadAsync(Token)).ShouldBe("Mock peripheral");
        (await gap.Appearance.ReadAsync(Token)).ShouldBe(AppearanceValues.Unknown);
        mock.Host.Peripheral.DeviceName = "Sensor";
        mock.Host.Peripheral.Appearance = AppearanceValues.Computer;

        mock.Host.Peripheral.DeviceName.ShouldBe("Sensor");
        (await gap.DeviceName.ReadAsync(Token)).ShouldBe("Sensor");
        (await gap.Appearance.ReadAsync(Token)).ShouldBe(AppearanceValues.Computer);
    }

    [Fact]
    public async Task TheBatteryService_AnswersReadsWithTheLatestLevel_AndNotifiesChanges()
    {
        LocalBatteryService? hosted = null;
        await using MockHost mock = await MockHost.HostAsync(async host =>
            hosted = await host.Peripheral.AddBatteryServiceAsync(initialBatteryLevel: 80)
        );
        LocalBatteryService local = hosted ?? throw new InvalidOperationException("Not hosted");
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteBatteryService battery = await connection.DiscoverBatteryServiceAsync(Token);
        TypedRemoteCharacteristic<byte, Properties.Notify> notifying = battery.NotifyingBatteryLevel.ShouldNotBeNull();
        using NotificationStream<byte> levels = notifying.Subscribe();
        await notifying.EnableNotificationsAsync(Token);

        (await battery.BatteryLevel.ReadAsync(Token)).ShouldBe((byte)80);
        await local.SetBatteryLevelAsync(42, Token);

        (await levels.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe((byte)42);
        (await battery.BatteryLevel.ReadAsync(Token)).ShouldBe((byte)42);
        IReadOnlyList<RemoteDescriptor> descriptors =
            await battery.BatteryLevel.Characteristic.DiscoverDescriptorsAsync(Token);
        (await descriptors.Single().ReadAsync(Token)).ShouldBe("main"u8.ToArray());
    }

    /// <summary> As on many devices: Notify is optional in the Battery Service </summary>
    [Fact]
    public async Task ABatteryLevelWithoutNotify_IsDiscoveredForReading()
    {
        await using MockHost mock = await MockHost.HostAsync(host =>
        {
            var service = new LocalGattServiceBuilder(BatteryServiceContract.BatteryService);
            service.AddCharacteristic(0x2A19, GattProperty.Read, onRead: (_, _) => ValueTask.FromResult<byte[]>([30]));
            return host.Peripheral.AddServiceAsync(service, Token);
        });
        ConnectedPeripheral connection = await mock.ConnectAsync();

        RemoteBatteryService battery = await connection.DiscoverBatteryServiceAsync(Token);

        (await battery.BatteryLevel.ReadAsync(Token)).ShouldBe((byte)30);
        battery.NotifyingBatteryLevel.ShouldBeNull();
    }

    [Fact]
    public async Task TheHeartRateService_NotifiesMeasurements_AndResetsTheEnergyThroughItsControlPoint()
    {
        LocalHeartRateService? hosted = null;
        var resets = 0;
        await using MockHost mock = await MockHost.HostAsync(async host =>
            hosted = await host.Peripheral.AddHeartRateServiceAsync(
                HeartRateBodySensorLocation.Wrist,
                onResetExpendedEnergy: () => resets++
            )
        );
        LocalHeartRateService local = hosted ?? throw new InvalidOperationException("Not hosted");
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteHeartRateService heartRate = await connection.DiscoverHeartRateServiceAsync(Token);
        using NotificationStream<HeartRateMeasurement> measurements = heartRate.HeartRateMeasurement.Subscribe();
        await heartRate.HeartRateMeasurement.EnableNotificationsAsync(Token);

        await local.HeartRateMeasurement.NotifyAsync(
            mock.Central,
            new HeartRateMeasurement(300)
            {
                EnergyExpended = 12,
                IsSensorContactDetected = true,
                RrIntervals = new ushort[] { 1024, 980 },
            },
            Token
        );

        HeartRateMeasurement received = await measurements.FirstAsync(Token).AsTask().WithWatchdog();
        received.Value.ShouldBe((ushort)300);
        received.EnergyExpended.ShouldBe((ushort)12);
        received.IsSensorContactDetected.ShouldBe(true);
        received.RrIntervals.ToArray().ShouldBe([1024, 980]);
        (await heartRate.BodySensorLocation.ShouldNotBeNull().ReadAsync(Token)).ShouldBe(
            HeartRateBodySensorLocation.Wrist
        );
        RemoteCharacteristic<Properties.Write> controlPoint = heartRate.HeartRateControlPoint.ShouldNotBeNull();
        await controlPoint.WriteAsync(new byte[] { 0x01 }, Token);
        GattException unknown = await Should.ThrowAsync<GattException>(() =>
            controlPoint.WriteAsync(new byte[] { 0x02 }, Token)
        );
        resets.ShouldBe(1);
        // Control Point Not Supported, an error of this service
        unknown.AttStatus.ShouldBe((GattProtocolStatus)0x80);
    }

    [Fact]
    public async Task TheDeviceInformationService_HasOnlyTheFieldsTheHostSet()
    {
        var systemId = new SystemId(0x12_3456_789A, 0xABCDEF);
        byte[] pnpId = [0x01, 0x34, 0x12, 0x78, 0x56, 0x00, 0x01];
        await using MockHost mock = await MockHost.HostAsync(host =>
            host.Peripheral.AddDeviceInformationServiceAsync(
                manufacturerName: "Darp",
                serialNumber: "1234",
                systemId: systemId,
                pnpId: pnpId
            )
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();

        RemoteDeviceInformationService information = await connection.DiscoverDeviceInformationServiceAsync(Token);

        (await information.ManufacturerName.ShouldNotBeNull().ReadAsync(Token)).ShouldBe("Darp");
        (await information.SerialNumber.ShouldNotBeNull().ReadAsync(Token)).ShouldBe("1234");
        (await information.SystemId.ShouldNotBeNull().ReadAsync(Token)).ShouldBe(systemId);
        (await information.PnPId.ShouldNotBeNull().ReadAsync(Token)).ShouldBe(pnpId);
        information.ModelNumber.ShouldBeNull();
    }

    /// <summary> A late reply to the query that got none could be taken for the reply to the next one </summary>
    [Fact]
    public async Task AnEchoQuery_GetsItsReply_AndAfterOneThatTimedOutTheNextIsRefused()
    {
        var unansweredArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MockHost mock = await MockHost.HostAsync(host =>
            host.Peripheral.AddEchoServiceAsync(0xFD4C, 0xFF71, 0xFF72, async (_, request, ct) =>
            {
                if (request.Length is 1)
                {
                    unansweredArrived.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return [.. request.ToArray().Reverse()];
            })
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteEchoService echo = await connection.DiscoverEchoServiceAsync(0xFD4C, 0xFF71, 0xFF72, Token);
        RemoteEchoService sameService = await connection.DiscoverEchoServiceAsync(0xFD4C, 0xFF71, 0xFF72, Token);

        (await echo.QueryOneAsync(new byte[] { 1, 2, 3 }, cancellationToken: Token)).ShouldBe([3, 2, 1]);
        Task<byte[]> unanswered = echo.QueryOneAsync(new byte[] { 4 }, TimeSpan.FromSeconds(5), Token);
        await unansweredArrived.Task.WithWatchdog();
        mock.Time.Advance(TimeSpan.FromSeconds(5));

        await Should.ThrowAsync<TimeoutException>(unanswered.WithWatchdog());
        await Should.ThrowAsync<InvalidOperationException>(() =>
            sameService.QueryOneAsync(new byte[] { 5, 6 }, cancellationToken: Token)
        );
    }
}
