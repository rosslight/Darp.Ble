using Darp.Ble.Connections;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Diagnostics;

/// <summary> The core's metrics of docs/telemetry.md, through the Mock </summary>
[Collection(TelemetryCollection.Name)]
public sealed class MetricTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARequest_RecordsItsSecondsFromEnqueueToItsEnd_WithItsOperationAndOutcome()
    {
        var read = new HeldAnswer<byte[]>();
        var write = new HeldAnswer<GattProtocolStatus>();
        using var measurements = new RecordedMeasurements();
        await using MockHost host = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(
                0x2A19,
                GattProperty.Read | GattProperty.Write,
                onRead: (_, _) => read.WaitAsync(),
                onWrite: (_, _, _) => write.WaitAsync()
            )
        );
        RemoteGattCharacteristic level = await ConnectAsync(host);

        Task<byte[]> reading = level.ReadAsync(Token);
        await read.Asked.WithWatchdog();
        host.Time.Advance(TimeSpan.FromSeconds(2));
        // Both wait behind the read: the write runs after it, the second read is given up while it waits
        Task writing = level.WriteAsync(new byte[] { 1 }, Token);
        using var giveUp = new CancellationTokenSource();
        Task<byte[]> givenUp = level.ReadAsync(giveUp.Token);
        host.Time.Advance(TimeSpan.FromSeconds(1));
        await giveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(givenUp.WithWatchdog());
        host.Time.Advance(TimeSpan.FromSeconds(2));
        read.Answer([50]);
        await reading.WithWatchdog();
        await write.Asked.WithWatchdog();
        host.Time.Advance(TimeSpan.FromSeconds(4));
        write.Answer(GattProtocolStatus.WriteRequestRejected);
        await Should.ThrowAsync<GattException>(writing.WithWatchdog());

        Durations("read", "success").ShouldBe([5]);
        Durations("read", "cancelled").ShouldBe([1]);
        Durations("write", "att_error").ShouldBe([7]);
        Durations("exchange_mtu", "success").Count.ShouldBe(1);

        IReadOnlyList<double> Durations(string operation, string outcome) =>
            measurements.Of(
                "darp.ble.gatt.client.request.duration",
                ("darp.ble.backend", BleBackends.Mock),
                ("darp.ble.operation", operation),
                ("darp.ble.outcome", outcome)
            );
    }

    [Fact]
    public async Task DroppedItems_AreCounted_ForScansAndForNotifications()
    {
        using var measurements = new RecordedMeasurements();
        LocalGattCharacteristic? hosted = null;
        await using MockHost host = await MockHost.OpenAsync(service =>
            hosted = service.AddCharacteristic(0x2A19, GattProperty.Notify)
        );
        TimeSpan interval = host.Advertising.Parameters.MinPrimaryAdvertisingInterval;
        await using (
            IAsyncEnumerator<IGapAdvertisement> scan = host
                .Adapter.Observer.ScanAsync(new QueueOptions(1, QueueFullMode.DropNewest), Token)
                .GetAsyncEnumerator(Token)
        )
        {
            ValueTask<bool> first = scan.MoveNextAsync();
            host.Time.Advance(interval);
            (await first).ShouldBeTrue();
            // Three more reports while nobody reads: the queue keeps one and drops two
            for (var i = 0; i < 3; i++)
                host.Time.Advance(interval);
        }
        RemoteGattCharacteristic level = await ConnectAsync(host);
        using NotificationStream<byte[]> stream = level.Subscribe(new QueueOptions(1, QueueFullMode.Fail));
        await level.EnableNotificationsAsync(Token);
        await hosted.ShouldNotBeNull().NotifyAllAsync(new byte[] { 1 }, Token);
        await hosted.NotifyAllAsync(new byte[] { 2 }, Token);

        measurements.Of("darp.ble.queue.dropped", ("darp.ble.queue", "advertisements")).Sum().ShouldBe(2);
        measurements.Of("darp.ble.queue.dropped", ("darp.ble.queue", "notifications")).Sum().ShouldBe(1);
    }

    [Fact]
    public async Task WritesWithoutResponse_DroppedBehindASlowHandler_AreCounted_AndLoggedOncePerConnection()
    {
        var release = new TaskCompletionSource<GattProtocolStatus>();
        using var measurements = new RecordedMeasurements();
        using var logs = new RecordingLoggerFactory();
        await using MockHost host = await MockHost.OpenAsync(
            service =>
                service.AddCharacteristic(0x2A19, GattProperty.WriteWithoutResponse, onWrite: (_, _, _) =>
                    new ValueTask<GattProtocolStatus>(release.Task)
                ),
            loggerFactory: logs
        );
        RemoteGattCharacteristic level = await ConnectAsync(host);

        for (var write = 0; write < 1_003; write++)
            await level.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        release.SetResult(GattProtocolStatus.Success);

        measurements.Of("darp.ble.queue.dropped", ("darp.ble.queue", "write_commands")).Sum().ShouldBe(3);
        logs.Entries.Count(entry => entry.EventId.Id == 1406).ShouldBe(1);
    }

    [Fact]
    public async Task OpenConnections_AreCountedUpAndDown_OnBothSides()
    {
        using var measurements = new RecordedMeasurements();
        await using MockHost host = await MockHost.OpenAsync(_ => { });
        ConnectedPeripheral connection = await host.ConnectAsync();

        await connection.DisposeAsync();

        // Whoever waits for the end learns of it before it is measured
        await Watchdog.UntilAsync(() => Counts("peripheral").Count == 2);
        Counts("central").ShouldBe([1, -1]);
        Counts("peripheral").ShouldBe([1, -1]);

        IReadOnlyList<double> Counts(string role) =>
            measurements.Of("darp.ble.connection.count", ("darp.ble.role", role));
    }

    private static async Task<RemoteGattCharacteristic> ConnectAsync(MockHost host) =>
        (await MockHost.DiscoverAsync(await host.ConnectAsync())).ShouldHaveSingleItem();

    /// <summary> The answer of a handler, which the test gives once it was asked for </summary>
    private sealed class HeldAnswer<T>
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<T> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public ValueTask<T> WaitAsync()
        {
            _asked.SetResult();
            return new ValueTask<T>(_answer.Task);
        }

        public void Answer(T value) => _answer.SetResult(value);
    }
}
