using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Mock;

/// <summary> A simulated peripheral that leaves range loses its links as on a supervision timeout, and is heard again once it enters </summary>
public sealed class MockRangeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private static readonly AdvertisingData SensorData = AdvertisingData.Empty.WithCompleteLocalName("Sensor");

    private readonly FakeTimeProvider _time = new();
    private readonly TaskCompletionSource<(BleAdapter Device, AdvertisingSet Set)> _sensor = new();

    [Fact]
    public async Task Leave_EndsTheAppsConnectionToThePeripheral_WithLinkLostOnBothSides()
    {
        var range = new MockRange();
        await using BleAdapter adapter = await OpenAsync(range);
        (BleAdapter sensor, AdvertisingSet set) = await _sensor.Task;
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            set.RandomAddress,
            cancellationToken: Token
        );
        ConnectedCentral central = sensor.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        range.Leave();

        range.IsInRange.ShouldBeFalse();
        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
    }

    /// <summary> The simulated peripheral answers without a link, so nothing but the connection refuses the read. The many streams make its end take long </summary>
    [Fact]
    public async Task WhoeverSawThePeripheralLeave_CannotReadFromItAnyMore()
    {
        for (var round = 0; round < 10; round++)
        {
            var range = new MockRange();
            var level = new LocalGattServiceBuilder(BleUuid.FromUInt16(0x180F));
            level.AddCharacteristic(BleUuid.FromUInt16(0x2A19), GattProperty.Notify);
            var sensor = new TaskCompletionSource<AdvertisingSet>();
            var manager = new BleManager(
                builder =>
                    builder.AddMock(options =>
                        options.AddPeripheral(
                            async (device, _) =>
                            {
                                await device.Peripheral.AddServiceAsync(level, Token);
                                sensor.SetResult(await device.Broadcaster.StartAdvertisingAsync(SensorData, Interval));
                            },
                            "Sensor",
                            range: range
                        )
                    ),
                timeProvider: _time
            );
            await using BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
            ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
                (await sensor.Task).RandomAddress,
                cancellationToken: Token
            );
            RemoteGattCharacteristic name = await FindAsync(connection, 0x1800, 0x2A00);
            RemoteGattCharacteristic notifying = await FindAsync(connection, 0x180F, 0x2A19);
            NotificationStream<byte[]>[] streams = [.. Enumerable.Range(0, 2_000).Select(_ => notifying.Subscribe())];
            Task<byte[]> later = ReadOnceLostAsync(connection, name);

            range.Leave();

            (await Should.ThrowAsync<BleDisconnectedException>(later.WithWatchdog())).Info.Reason.ShouldBe(
                DisconnectReason.LinkLost
            );
            foreach (NotificationStream<byte[]> stream in streams)
                stream.Dispose();
        }
    }

    private static async Task<byte[]> ReadOnceLostAsync(
        ConnectedPeripheral connection,
        RemoteGattCharacteristic characteristic
    )
    {
        await connection.Disconnected.ConfigureAwait(false);
        return await characteristic.ReadAsync(Token);
    }

    private static async Task<RemoteGattCharacteristic> FindAsync(
        ConnectedPeripheral connection,
        ushort service,
        ushort characteristic
    )
    {
        RemoteGattService found = await connection.DiscoverServiceAsync(BleUuid.FromUInt16(service), Token);
        IReadOnlyList<RemoteGattCharacteristic> all = await found.DiscoverCharacteristicsAsync(Token);
        return all.Single(candidate => candidate.Uuid == BleUuid.FromUInt16(characteristic));
    }

    [Fact]
    public async Task Leave_KeepsTheConnectionToAnotherPeripheral()
    {
        var range = new MockRange();
        var other = new TaskCompletionSource<AdvertisingSet>();
        var manager = new BleManager(
            builder =>
                builder.AddMock(options =>
                    options
                        .AddPeripheral(
                            async (device, _) =>
                                _sensor.SetResult(
                                    (device, await device.Broadcaster.StartAdvertisingAsync(SensorData, Interval))
                                ),
                            range: range
                        )
                        .AddPeripheral(
                            async (device, _) =>
                                other.SetResult(await device.Broadcaster.StartAdvertisingAsync(SensorData, Interval))
                        )
                ),
            timeProvider: _time
        );
        await using BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
        ConnectedPeripheral leaving = await adapter.Central.ConnectAsync(
            (await _sensor.Task).Set.RandomAddress,
            cancellationToken: Token
        );
        ConnectedPeripheral staying = await adapter.Central.ConnectAsync(
            (await other.Task).RandomAddress,
            cancellationToken: Token
        );

        range.Leave();

        (await leaving.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        staying.Disconnected.IsCompleted.ShouldBeFalse();
        // The link itself is up too
        (await staying.DiscoverServicesAsync(Token)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task AnAddressParsedFromText_ConnectsToThePeripheralWithThatValue()
    {
        await using BleAdapter adapter = await OpenAsync(new MockRange());
        (_, AdvertisingSet set) = await _sensor.Task;
        BleAddress parsed = BleAddress.Parse(set.RandomAddress.ToString(), provider: null);

        await using ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            parsed,
            cancellationToken: Token
        );

        connection.Address.Value.ShouldBe(set.RandomAddress.Value);
    }

    [Fact]
    public async Task APeripheralOutOfRange_IsNeitherHeardNorReachable_UntilItEnters()
    {
        var range = new MockRange();
        // Out of range before the mock adapter opens, so it opens out of range
        range.Leave();
        await using BleAdapter adapter = await OpenAsync(range, options =>
            options.AddPeripheral(
                (other, _) =>
                    other.Broadcaster.StartAdvertisingAsync(
                        AdvertisingData.Empty.WithCompleteLocalName("Other"),
                        Interval * 2
                    ),
                "Other"
            )
        );
        (_, AdvertisingSet set) = await _sensor.Task;
        await using IAsyncEnumerator<IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(QueueOptions.Unbounded, Token)
            .GetAsyncEnumerator(Token);

        ValueTask<bool> first = scan.MoveNextAsync();
        // The sensor's events are due before the other's first one, so a scan that heard them would report them first
        _time.Advance(Interval * 2);

        (await first.AsTask().WithWatchdog()).ShouldBeTrue();
        scan.Current.Address.ShouldNotBe(set.RandomAddress);
        BleConnectException unreachable = await Should.ThrowAsync<BleConnectException>(() =>
            adapter.Central.ConnectAsync(set.RandomAddress, cancellationToken: Token)
        );
        unreachable.Kind.ShouldBe(BleConnectErrorKind.Unreachable);

        range.Enter();
        ValueTask<bool> next = scan.MoveNextAsync();
        // Only the sensor's next event is due
        _time.Advance(Interval);

        (await next.AsTask().WithWatchdog()).ShouldBeTrue();
        scan.Current.Address.ShouldBe(set.RandomAddress);
        await using ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            set.RandomAddress,
            cancellationToken: Token
        );
        adapter.Central.Connections.ShouldBe([connection]);
    }

    [Fact]
    public async Task Leave_EndsTheConnectionOfASimulatedCentral_WithLinkLostOnBothSides()
    {
        var range = new MockRange();
        await using BleAdapter adapter = await OpenAsync(range);
        (BleAdapter device, _) = await _sensor.Task;
        await using AdvertisingSet hosting = await adapter.Broadcaster.StartAdvertisingAsync(
            SensorData,
            Interval,
            cancellationToken: Token
        );
        ConnectedPeripheral connection = await device.Central.ConnectAsync(
            hosting.RandomAddress,
            cancellationToken: Token
        );
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        range.Leave();

        (await central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
        (await connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LinkLost);
    }

    [Fact]
    public async Task ASimulatedCentralThatLeavesWhileItsConnectionIsAccepted_LosesThatConnection()
    {
        var range = new MockRange();
        // Leaves the moment the app's peripheral admits the central, before its connect returned
        var logs = new RecordingLoggerFactory(onLog: entry =>
        {
            if (string.Equals(entry.EventId.Name, "CentralConnected", StringComparison.Ordinal))
                range.Leave();
        });
        await using BleAdapter adapter = await OpenAsync(range, loggerFactory: logs);
        (BleAdapter device, _) = await _sensor.Task;
        await using AdvertisingSet hosting = await adapter.Broadcaster.StartAdvertisingAsync(
            SensorData,
            Interval,
            cancellationToken: Token
        );

        BleConnectException failed = await Should.ThrowAsync<BleConnectException>(() =>
            device.Central.ConnectAsync(hosting.RandomAddress, cancellationToken: Token).WithWatchdog()
        );

        failed.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        failed
            .InnerException.ShouldBeOfType<BleDisconnectedException>()
            .Info.Reason.ShouldBe(DisconnectReason.LinkLost);
        device.Central.Connections.ShouldBeEmpty();
        await Watchdog.UntilAsync(() => adapter.Peripheral.ConnectedCentrals.Count == 0);
    }

    /// <summary> Opens the mock adapter with a sensor in the range that advertises connectable </summary>
    private async Task<BleAdapter> OpenAsync(
        MockRange range,
        Action<MockBackendOptions>? configure = null,
        ILoggerFactory? loggerFactory = null
    )
    {
        var manager = new BleManager(
            builder =>
                builder.AddMock(options =>
                {
                    options.AddPeripheral(
                        async (sensor, _) =>
                            _sensor.SetResult(
                                (sensor, await sensor.Broadcaster.StartAdvertisingAsync(SensorData, Interval))
                            ),
                        "Sensor",
                        range: range
                    );
                    configure?.Invoke(options);
                }),
            loggerFactory,
            _time
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
