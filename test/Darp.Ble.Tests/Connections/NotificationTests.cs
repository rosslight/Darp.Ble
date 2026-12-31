using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> The notification streams of a central: what they yield, and when and how they end </summary>
public sealed class NotificationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EnumeratingAStream_WithoutEnablingNotifications_Throws()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> stream = host.Level.Subscribe();

        await Should.ThrowAsync<InvalidOperationException>(() => NextAsync(stream));
    }

    [Fact]
    public async Task TwoStreams_EachGetEveryNotification_AsTheirOwnCopy()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> first = host.Level.Subscribe();
        using NotificationStream<byte[]> second = host.Level.Subscribe();
        await host.Level.EnableNotificationsAsync(Token);

        await host.NotifyAsync(1);
        await host.NotifyAsync(2);

        (await NextAsync(first))[0] = 99;
        (await NextAsync(second)).ShouldBe([1]);
        (await NextAsync(first)).ShouldBe([2]);
        (await NextAsync(second)).ShouldBe([2]);
    }

    [Fact]
    public async Task ACancelledEnumeration_LosesNoQueuedValue_AndTheNextOneContinues_ButTwoAtOnceThrow()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> stream = host.Level.Subscribe();
        await host.Level.EnableNotificationsAsync(Token);
        for (byte value = 1; value <= 3; value++)
            await host.NotifyAsync(value);
        using var cancellation = new CancellationTokenSource();

        await using (IAsyncEnumerator<byte[]> enumerator = stream.GetAsyncEnumerator(cancellation.Token))
        {
            (await enumerator.MoveNextAsync()).ShouldBeTrue();
            enumerator.Current.ShouldBe([1]);
            await Should.ThrowAsync<InvalidOperationException>(() => NextAsync(stream));
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        }

        (await NextAsync(stream)).ShouldBe([2]);
    }

    [Fact]
    public async Task AStreamThatNobodyReads_Keeps1000Values_AndEndsWithTheNextOne()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> full = host.Level.Subscribe();
        await host.Level.EnableNotificationsAsync(Token);

        for (var i = 0; i < 1001; i++)
            await host.NotifyAsync((byte)i);

        (byte[] values, Exception? end) = await ReadToEndAsync(full);
        values.ShouldBe(Enumerable.Range(0, 1000).Select(i => (byte)i));
        end.ShouldBeOfType<BleQueueOverflowException>().Capacity.ShouldBe(1000);
    }

    [Fact]
    public async Task DisablingNotifications_EndsTheStreamsAfterTheirQueuedValues_AndEnablingAgainDoesNotReviveThem()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> stream = host.Level.Subscribe();
        await host.Level.EnableNotificationsAsync(Token);
        await host.NotifyAsync(1);

        await host.Level.DisableNotificationsAsync(Token);
        await host.Level.EnableNotificationsAsync(Token);
        await host.NotifyAsync(2);

        (byte[] values, Exception? end) = await ReadToEndAsync(stream);
        values.ShouldBe([1]);
        end.ShouldBeOfType<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamsEndWithTheirConnection_NormallyAfterALocalEnd_WithTheDisconnectionOtherwise(bool remoteEnd)
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> stream = host.Level.Subscribe();
        await host.Level.EnableNotificationsAsync(Token);
        await host.NotifyAsync(1);

        if (remoteEnd)
            await host.Mock.Central.DisconnectAsync(Token);
        else
            await host.Mock.Adapter.Central.Connections[0].DisposeAsync();

        (byte[] values, Exception? end) = await ReadToEndAsync(stream);
        values.ShouldBe([1]);
        if (remoteEnd)
            end.ShouldBeOfType<BleDisconnectedException>().Info.Reason.ShouldBe(DisconnectReason.RemoteRequest);
        else
            end.ShouldBeNull();
    }

    [Fact]
    public async Task AFullQueue_EndsOnlyThatStream_AfterItsQueuedValues()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        using NotificationStream<byte[]> small = host.Level.Subscribe(new QueueOptions(1, QueueFullMode.Fail));
        using NotificationStream<byte[]> other = host.Level.Subscribe();
        await host.Level.EnableNotificationsAsync(Token);

        await host.NotifyAsync(1);
        await host.NotifyAsync(2);

        (byte[] values, Exception? end) = await ReadToEndAsync(small);
        values.ShouldBe([1]);
        end.ShouldBeOfType<BleQueueOverflowException>();
        (await NextAsync(other)).ShouldBe([1]);
        (await NextAsync(other)).ShouldBe([2]);
    }

    [Fact]
    public async Task AConfiguredQueue_IsUsedByStreamsThatDoNotBringTheirOwn()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync(queues =>
            queues.Notifications = new QueueOptions(2, QueueFullMode.DropOldest)
        );
        using NotificationStream<byte[]> configured = host.Level.Subscribe();
        using NotificationStream<byte[]> own = host.Level.Subscribe(new QueueOptions(3, QueueFullMode.DropNewest));
        await host.Level.EnableNotificationsAsync(Token);

        for (byte value = 1; value <= 4; value++)
            await host.NotifyAsync(value);
        // Ends the streams after what they kept
        await host.Level.DisableNotificationsAsync(Token);

        (await ReadToEndAsync(configured)).Values.ShouldBe([3, 4]);
        (await ReadToEndAsync(own)).Values.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task AValueTheDeclarationCannotDecode_FailsThatEnumeration_AndTheNextOneContinuesAfterIt()
    {
        await using NotifyingHost host = await NotifyingHost.OpenAsync();
        RemoteGattService service = await host
            .Mock.Adapter.Central.Connections[0]
            .DiscoverServiceAsync(MockHost.ServiceUuid, Token);
        TypedRemoteCharacteristic<ushort, Properties.Notify> level = await service.DiscoverCharacteristicAsync(
            CharacteristicDeclaration.Create<ushort, Properties.Notify>(NotifyingHost.LevelUuid),
            Token
        );
        using NotificationStream<ushort> stream = level.Subscribe();
        await level.EnableNotificationsAsync(Token);
        await host.NotifyAsync(2);
        await host.NotifyAsync(3, 0);

        GattException exception = await Should.ThrowAsync<GattException>(() => NextAsync(stream));

        exception.Kind.ShouldBe(GattErrorKind.InvalidValue);
        (await NextAsync(stream)).ShouldBe((ushort)3);
    }

    /// <summary> Some devices send a value right after the CCCD write, before its answer </summary>
    [Fact]
    public async Task AValueThatComesWhileNotificationsAreTurnedOn_IsReadOnceTheyAreOn()
    {
        await using TestLink link = await TestLink.OpenAsync();
        using NotificationStream<byte[]> stream = link.Characteristic.Subscribe();
        Task enabling = link.Characteristic.EnableNotificationsAsync(Token);
        PendingRequest enable = await link.Driver.NextRequestAsync();
        enable.Send();

        link.Driver.Sink.OnNotification(link.Driver.Characteristic, [7]);
        await Should.ThrowAsync<InvalidOperationException>(() => NextAsync(stream));
        enable.Answer();
        await enabling.WithWatchdog();

        (await NextAsync(stream)).ShouldBe([7]);
    }

    [Fact]
    public async Task AnEnableThatFails_EndsTheStreamsWithItsError_AndALaterOneWorks()
    {
        await using TestLink link = await TestLink.OpenAsync();
        using NotificationStream<byte[]> stream = link.Characteristic.Subscribe();
        var refusal = new GattException(GattProtocolStatus.InsufficientAuthentication, "Pair first");
        Task failing = link.Characteristic.EnableNotificationsAsync(Token);
        (await link.Driver.NextRequestAsync()).Fail(refusal);
        await Should.ThrowAsync<GattException>(failing.WithWatchdog());

        Task enabling = link.Characteristic.EnableNotificationsAsync(Token);
        PendingRequest enable = await link.Driver.NextRequestAsync();
        enable.Send();
        enable.Answer();
        await enabling.WithWatchdog();
        using NotificationStream<byte[]> later = link.Characteristic.Subscribe();
        link.Driver.Sink.OnNotification(link.Driver.Characteristic, [7]);

        (byte[] values, Exception? end) = await ReadToEndAsync(stream);
        values.ShouldBeEmpty();
        end.ShouldBeOfType<InvalidOperationException>().InnerException.ShouldBeSameAs(refusal);
        (await NextAsync(later)).ShouldBe([7]);
    }

    private static Task<T> NextAsync<T>(NotificationStream<T> stream) =>
        stream.FirstAsync(Token).AsTask().WithWatchdog();

    /// <summary> Reads the values of one byte until the stream ends, and what it ends with </summary>
    private static async Task<(byte[] Values, Exception? End)> ReadToEndAsync(NotificationStream<byte[]> stream)
    {
        List<byte> values = [];
        Exception? end = await Record.ExceptionAsync(() => ReadAsync().WithWatchdog());
        return ([.. values], end);

        async Task ReadAsync()
        {
            await foreach (byte[] value in stream.WithCancellation(Token))
                values.Add(value.Single());
        }
    }

    /// <summary> A mock peripheral with a notifying characteristic, connected and discovered </summary>
    private sealed class NotifyingHost : IAsyncDisposable
    {
        public const ushort LevelUuid = 0x2A19;

        private readonly LocalGattCharacteristic _hosted;

        private NotifyingHost(MockHost mock, RemoteGattCharacteristic level, LocalGattCharacteristic hosted)
        {
            Mock = mock;
            Level = level;
            _hosted = hosted;
        }

        public MockHost Mock { get; }

        public RemoteGattCharacteristic Level { get; }

        public static async Task<NotifyingHost> OpenAsync(Action<BleQueueDefaults>? configureQueues = null)
        {
            LocalGattCharacteristic? hosted = null;
            MockHost mock = await MockHost.OpenAsync(
                service => hosted = service.AddCharacteristic(LevelUuid, GattProperty.Notify),
                configure: builder => builder.ConfigureQueues(configureQueues ?? (_ => { }))
            );
            RemoteGattCharacteristic level = await mock.ConnectToCharacteristicAsync();
            return new NotifyingHost(mock, level, hosted ?? throw new InvalidOperationException("Not hosted"));
        }

        public ValueTask NotifyAsync(params byte[] value) => _hosted.NotifyAsync(Mock.Central, value, Token);

        public ValueTask DisposeAsync() => Mock.DisposeAsync();
    }
}
