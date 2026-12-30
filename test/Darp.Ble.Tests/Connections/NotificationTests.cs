using System.Buffers;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Mock;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> Notifications from a mock peripheral through the public API </summary>
public sealed class NotificationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private static readonly BleUuid ServiceUuid = BleUuid.FromUInt16(0x180D);
    private static readonly BleUuid MeasurementUuid = BleUuid.FromUInt16(0x2A37);

    private readonly FakeTimeProvider _time = new();
    private readonly TaskCompletionSource<(BleAdapter Peripheral, AdvertisingSet Set)> _peripheral = new();
    private LocalGattCharacteristic? _measurement;

    [Fact]
    public async Task AStreamSubscribedBeforeEnabling_GetsWhatThePeripheralNotifiesAfterwards()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();

        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 1);

        (await stream.FirstAsync(Token)).ShouldBe([1]);
    }

    [Fact]
    public async Task ANotificationLongerThanTheCentralTakes_IsRejected_AndTheLongestOneArrivesWhole()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);
        // A notification carries what a write can: the MTU less the header
        int max = adapter.Central.Connections.Single().MaxWritePayloadLength;
        byte[] value = [.. Enumerable.Range(0, max + 1).Select(i => (byte)i)];

        central.MaxNotificationLength.ShouldBe(max);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await NotifyAsync(central, value));
        await NotifyAsync(central, value[..max]);

        (await stream.FirstAsync(Token)).ShouldBe(value[..max]);
    }

    [Fact]
    public async Task EnumeratingAStream_WithoutEnablingNotifications_Throws()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, _) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();

        await Should.ThrowAsync<InvalidOperationException>(() => stream.FirstAsync(Token).AsTask());
    }

    [Fact]
    public async Task TwoStreams_EachGetEveryNotification_AsTheirOwnCopy()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> first = measurement.Subscribe();
        using NotificationStream<byte[]> second = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);

        await NotifyAsync(central, 1);
        await NotifyAsync(central, 2);

        byte[][] fromFirst = await first.Take(2).ToArrayAsync(Token);
        fromFirst[0][0] = 99;
        (await second.Take(2).ToArrayAsync(Token)).ShouldBe([
            [1],
            [2],
        ]);
    }

    [Fact]
    public async Task EnumerationsOneAfterAnother_ContinueOnTheSameQueue_AndConcurrentOnesThrow()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 1);
        await NotifyAsync(central, 2);

        (await stream.FirstAsync(Token)).ShouldBe([1]);
        await using IAsyncEnumerator<byte[]> enumerator = stream.GetAsyncEnumerator(Token);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.ShouldBe([2]);

        await Should.ThrowAsync<InvalidOperationException>(() => stream.FirstAsync(Token).AsTask());
    }

    [Fact]
    public async Task CancellingAnEnumeration_LosesNoQueuedValue_AndTheNextOneContinuesWithIt()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 1);
        await NotifyAsync(central, 2);
        await NotifyAsync(central, 3);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using (IAsyncEnumerator<byte[]> enumerator = stream.GetAsyncEnumerator(cancel.Token))
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            enumerator.Current.ShouldBe([1]);
            await cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        }

        (await stream.FirstAsync(Token)).ShouldBe([2]);
    }

    [Fact]
    public async Task DisablingNotifications_EndsTheStreamsAfterTheirQueuedValues_AndEnablingAgainDoesNotReviveThem()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 1);

        await measurement.DisableNotificationsAsync(Token);
        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 2);

        await using IAsyncEnumerator<byte[]> enumerator = stream.GetAsyncEnumerator(Token);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.ShouldBe([1]);
        await Should.ThrowAsync<InvalidOperationException>(() => enumerator.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamsEndWithTheirConnection_NormallyAfterALocalEnd_WithTheDisconnectionOtherwise(bool remoteEnd)
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> stream = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 1);

        if (remoteEnd)
            await central.DisconnectAsync(Token);
        else
            await adapter.Central.Connections.Single().DisposeAsync();

        await using IAsyncEnumerator<byte[]> enumerator = stream.GetAsyncEnumerator(Token);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.ShouldBe([1]);
        if (remoteEnd)
        {
            BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(() =>
                enumerator.MoveNextAsync().AsTask()
            );
            exception.Info.Reason.ShouldBe(DisconnectReason.RemoteRequest);
        }
        else
        {
            (await enumerator.MoveNextAsync()).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task AFullQueue_EndsOnlyThatStream_AfterItsQueuedValues()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> small = measurement.Subscribe(new QueueOptions(1, QueueFullMode.Fail));
        using NotificationStream<byte[]> other = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);

        await NotifyAsync(central, 1);
        await NotifyAsync(central, 2);

        await using IAsyncEnumerator<byte[]> enumerator = small.GetAsyncEnumerator(Token);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        await Should.ThrowAsync<BleQueueOverflowException>(() => enumerator.MoveNextAsync().AsTask());
        (await other.Take(2).ToArrayAsync(Token)).ShouldBe([
            [1],
            [2],
        ]);
    }

    [Fact]
    public async Task AStreamThatNobodyReads_Keeps1000Values_AndEndsWithTheNextOne()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> full = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);

        for (var i = 0; i < 1000; i++)
            await NotifyAsync(central, (byte)i);
        using NotificationStream<byte[]> later = measurement.Subscribe();
        await NotifyAsync(central, 42);

        await using IAsyncEnumerator<byte[]> enumerator = full.GetAsyncEnumerator(Token);
        for (var i = 0; i < 1000; i++)
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            enumerator.Current.ShouldBe([(byte)i]);
        }
        BleQueueOverflowException exception = await Should.ThrowAsync<BleQueueOverflowException>(() =>
            enumerator.MoveNextAsync().AsTask()
        );
        exception.Capacity.ShouldBe(1000);
        (await later.FirstAsync(Token)).ShouldBe([42]);
    }

    [Fact]
    public async Task AConfiguredQueue_IsUsedByStreamsThatDoNotBringTheirOwn()
    {
        await using BleAdapter adapter = await OpenAsync(queues =>
            queues.Notifications = new QueueOptions(2, QueueFullMode.DropOldest)
        );
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        using NotificationStream<byte[]> configured = measurement.Subscribe();
        using NotificationStream<byte[]> own = measurement.Subscribe(new QueueOptions(3, QueueFullMode.DropNewest));
        await measurement.EnableNotificationsAsync(Token);

        for (byte value = 1; value <= 4; value++)
            await NotifyAsync(central, value);

        // Ends the streams after what they kept
        await measurement.DisableNotificationsAsync(Token);
        (await KeptAsync(configured)).ShouldBe([3, 4]);
        (await KeptAsync(own)).ShouldBe([1, 2, 3]);

        static async Task<List<byte>> KeptAsync(NotificationStream<byte[]> stream)
        {
            List<byte> kept = [];
            await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                await foreach (byte[] value in stream.WithCancellation(Token))
                    kept.Add(value[0]);
            });
            return kept;
        }
    }

    [Fact]
    public async Task ATypedStream_DecodesTheValues()
    {
        await using BleAdapter adapter = await OpenAsync();
        (_, ConnectedCentral central) = await ConnectAsync(adapter);
        RemoteGattService service = await adapter.Central.Connections.Single().DiscoverServiceAsync(ServiceUuid, Token);
        TypedRemoteCharacteristic<byte, Properties.Notify> measurement = await service.DiscoverCharacteristicAsync(
            CharacteristicDeclaration.Create<byte, Properties.Notify>(MeasurementUuid),
            Token
        );
        using NotificationStream<byte> stream = measurement.Subscribe();

        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, 7);

        (await stream.FirstAsync(Token)).ShouldBe((byte)7);
    }

    [Fact]
    public async Task AValueTheDeclarationCannotDecode_FailsThatEnumerationAsInvalidValue_AndTheNextOneContinues()
    {
        await using BleAdapter adapter = await OpenAsync();
        (_, ConnectedCentral central) = await ConnectAsync(adapter);
        RemoteGattService service = await adapter.Central.Connections.Single().DiscoverServiceAsync(ServiceUuid, Token);
        TypedRemoteCharacteristic<ushort, Properties.Notify> measurement = await service.DiscoverCharacteristicAsync(
            CharacteristicDeclaration.Create<ushort, Properties.Notify>(MeasurementUuid),
            Token
        );
        using NotificationStream<ushort> stream = measurement.Subscribe();
        await measurement.EnableNotificationsAsync(Token);
        await NotifyAsync(central, [1, 0]);
        await NotifyAsync(central, [2]);
        await NotifyAsync(central, [3, 0]);

        await using (IAsyncEnumerator<ushort> enumerator = stream.GetAsyncEnumerator(Token))
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            enumerator.Current.ShouldBe((ushort)1);
            GattException exception = await Should.ThrowAsync<GattException>(() => enumerator.MoveNextAsync().AsTask());
            exception.Kind.ShouldBe(GattErrorKind.InvalidValue);
            exception.AttStatus.ShouldBeNull();
        }
        (await stream.FirstAsync(Token)).ShouldBe((ushort)3);
    }

    [Fact]
    public async Task AValueFromBeforeNotificationsWereOff_IsNotInTheNewStream_AlsoWhenItWasAlreadyWithTheMock()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic measurement, ConnectedCentral central) = await ConnectAsync(adapter);
        await measurement.EnableNotificationsAsync(Token);
        NotificationStream<byte[]>? renewed = null;
        // The mock reads the value once it has the notification
        using var old = new HookedValue(() => Task.Run(RenewAsync, Token).GetAwaiter().GetResult());

        await (_measurement ?? throw new InvalidOperationException("Not hosted")).NotifyAsync(
            central,
            old.Memory,
            Token
        );
        await NotifyAsync(central, 2);

        using NotificationStream<byte[]> stream = renewed.ShouldNotBeNull();
        (await stream.FirstAsync(Token)).ShouldBe([2]);

        async Task RenewAsync()
        {
            await measurement.DisableNotificationsAsync(Token);
            renewed = measurement.Subscribe();
            await measurement.EnableNotificationsAsync(Token);
        }
    }

    private ValueTask NotifyAsync(ConnectedCentral central, byte value) => NotifyAsync(central, [value]);

    private ValueTask NotifyAsync(ConnectedCentral central, byte[] value) =>
        (_measurement ?? throw new InvalidOperationException("Not hosted")).NotifyAsync(central, value, Token);

    private async Task<(RemoteGattCharacteristic Measurement, ConnectedCentral Central)> ConnectAsync(
        BleAdapter adapter
    )
    {
        (BleAdapter peripheral, AdvertisingSet set) = await _peripheral.Task;
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            set.RandomAddress,
            cancellationToken: Token
        );
        RemoteGattService service = await connection.DiscoverServiceAsync(ServiceUuid, Token);
        IReadOnlyList<RemoteGattCharacteristic> characteristics = await service.DiscoverCharacteristicsAsync(Token);
        return (characteristics.Single(), peripheral.Peripheral.ConnectedCentrals.Single());
    }

    /// <summary> Opens the mock adapter with one peripheral that hosts a notifying characteristic and advertises </summary>
    private async Task<BleAdapter> OpenAsync(Action<BleQueueDefaults>? configureQueues = null)
    {
        var manager = new BleManager(
            builder =>
            {
                if (configureQueues is not null)
                    builder.ConfigureQueues(configureQueues);
                builder.AddMock(options =>
                    options.AddPeripheral(
                        async (peripheral, _) =>
                        {
                            var service = new LocalGattServiceBuilder(ServiceUuid);
                            _measurement = service.AddCharacteristic(MeasurementUuid, GattProperty.Notify);
                            await peripheral.Peripheral.AddServiceAsync(service);
                            AdvertisingSet set = await peripheral.Broadcaster.StartAdvertisingAsync(
                                AdvertisingData.Empty,
                                Interval
                            );
                            _peripheral.SetResult((peripheral, set));
                        }
                    )
                );
            },
            timeProvider: _time
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }

    /// <summary> One byte that runs an action whenever it is read </summary>
    private sealed class HookedValue(Action onRead) : MemoryManager<byte>
    {
        private readonly Action _onRead = onRead;
        private readonly byte[] _bytes = [1];

        public override Span<byte> GetSpan()
        {
            _onRead();
            return _bytes;
        }

        public override Memory<byte> Memory => CreateMemory(_bytes.Length);

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }
}
