using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> How a connection's requests reach the driver, end and time out, through the public calls </summary>
public sealed class RequestQueueTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly BleUuid ServiceUuid = BleUuid.FromUInt16(0x180D);

    private readonly FakeTimeProvider _time = new();
    private readonly TestCentralDriver _central = new();

    [Fact]
    public async Task CancellingAQueuedRequest_DropsIt_BeforeItReachesTheDriver()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task<IReadOnlyList<RemoteGattService>> running = connection.DiscoverServicesAsync(Token);
        PendingRequest runningRequest = await driver.NextRequestAsync(Token);
        using var cancellation = new CancellationTokenSource();
        Task<IReadOnlyList<RemoteGattService>> queued = connection.DiscoverServicesAsync(cancellation.Token);

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => queued);
        runningRequest.Complete();
        await running;
        Task<IReadOnlyList<RemoteGattService>> next = connection.DiscoverServicesAsync(Token);
        (await driver.NextRequestAsync(Token)).Complete(ServiceUuid);
        (await next).ShouldHaveSingleItem();
        driver.HandedOverCount.ShouldBe(2);
    }

    [Fact]
    public async Task APeerThatStopsAnswering_EndsTheConnectionAfterTheAttTimeoutOfItsTransaction()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        PendingRequest request = await driver.NextRequestAsync(Token);

        // Each transaction gets its own 30 s: the first page is answered in time, the second one never
        request.Request.OnTransactionSent();
        _time.Advance(TimeSpan.FromSeconds(29));
        request.Request.OnTransactionAnswered();
        request.Request.OnTransactionSent();
        _time.Advance(TimeSpan.FromSeconds(29));
        connection.Disconnected.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromSeconds(1));

        (await connection.Disconnected).Reason.ShouldBe(DisconnectReason.AttTimeout);
        BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(() => discovery);
        exception.Info.Reason.ShouldBe(DisconnectReason.AttTimeout);
        driver.DisposeCount.ShouldBe(1);
        adapter.Central.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALostLink_FailsRunningAndQueuedRequests_WithTheFirstReasonOnly()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task<IReadOnlyList<RemoteGattService>> running = connection.DiscoverServicesAsync(Token);
        await driver.NextRequestAsync(Token);
        Task<IReadOnlyList<RemoteGattService>> queued = connection.DiscoverServicesAsync(Token);

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.TransportLost, NativeCode: 0x08));
        await connection.DisposeAsync();
        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.RemoteRequest));

        var expected = new DisconnectInfo(DisconnectReason.TransportLost, NativeCode: 0x08);
        (await connection.Disconnected).ShouldBe(expected);
        (await Should.ThrowAsync<BleDisconnectedException>(() => running)).Info.ShouldBe(expected);
        (await Should.ThrowAsync<BleDisconnectedException>(() => queued)).Info.ShouldBe(expected);
        (
            await Should.ThrowAsync<BleDisconnectedException>(() => connection.DiscoverServicesAsync(Token))
        ).Info.ShouldBe(expected);
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task ARequestThatFailsBecauseTheLinkWasLost_SeesTheConnectionEndedAndGone()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        ConnectedPeripheral connection = adapter.Central.Connections.Single();
        Task<(bool Disconnected, IReadOnlyList<ConnectedPeripheral> Open)> failed = ReadUntilDisconnectedAsync();
        await driver.NextRequestAsync(Token);
        // The driver's cleanup still runs when the read fails
        driver.HoldDispose = new TaskCompletionSource();

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        (bool disconnected, IReadOnlyList<ConnectedPeripheral> open) = await ReleasedAfter(failed, driver);
        disconnected.ShouldBeTrue();
        open.ShouldBeEmpty();

        async Task<(bool, IReadOnlyList<ConnectedPeripheral>)> ReadUntilDisconnectedAsync()
        {
            try
            {
                await characteristic.ReadAsync(Token);
            }
            catch (BleDisconnectedException)
            {
                return (connection.Disconnected.IsCompleted, adapter.Central.Connections);
            }
            throw new InvalidOperationException("The read did not fail");
        }
    }

    [Fact]
    public async Task AStreamThatEndsBecauseTheLinkWasLost_SeesTheConnectionEndedAndGone()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        ConnectedPeripheral connection = adapter.Central.Connections.Single();
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        Task enable = characteristic.EnableNotificationsAsync(Token);
        PendingRequest cccd = await driver.NextRequestAsync(Token);
        cccd.Send();
        cccd.Answer();
        await enable;
        Task<(bool Disconnected, IReadOnlyList<ConnectedPeripheral> Open)> ended = EnumerateUntilDisconnectedAsync();
        // The driver's cleanup still runs when the stream ends
        driver.HoldDispose = new TaskCompletionSource();

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        (bool disconnected, IReadOnlyList<ConnectedPeripheral> open) = await ReleasedAfter(ended, driver);
        disconnected.ShouldBeTrue();
        open.ShouldBeEmpty();

        async Task<(bool, IReadOnlyList<ConnectedPeripheral>)> EnumerateUntilDisconnectedAsync()
        {
            try
            {
                await foreach (byte[] _ in stream.WithCancellation(Token)) { }
            }
            catch (BleDisconnectedException)
            {
                return (connection.Disconnected.IsCompleted, adapter.Central.Connections);
            }
            throw new InvalidOperationException("The stream did not fail");
        }
    }

    [Fact]
    public async Task AWriteWithoutResponse_BehindASentRequest_GoesOutBeforeTheRequestIsAnswered()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task<byte[]> read = characteristic.ReadAsync(Token);
        PendingRequest sentRead = await driver.NextRequestAsync(Token);
        sentRead.Send();

        ValueTask write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        PendingRequest command = await driver.NextRequestAsync(Token);

        command.Kind.ShouldBe("command");
        command.Accept();
        await write;
        sentRead.Answer(new byte[] { 5 });
        (await read).ShouldBe([5]);
    }

    [Fact]
    public async Task AWriteWithoutResponse_NeverOvertakesAnEarlierRequestThatWaitsForTheAttSlot()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task<byte[]> first = characteristic.ReadAsync(Token);
        PendingRequest firstRead = await driver.NextRequestAsync(Token);
        firstRead.Send();
        Task<byte[]> second = characteristic.ReadAsync(Token);
        ValueTask write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);

        firstRead.Answer(new byte[] { 1 });
        await first;
        PendingRequest secondRead = await driver.NextRequestAsync(Token);
        secondRead.Kind.ShouldBe("read");
        secondRead.Send();
        PendingRequest command = await driver.NextRequestAsync(Token);

        command.Kind.ShouldBe("command");
        command.Accept();
        await write;
        secondRead.Answer(new byte[] { 2 });
        (await second).ShouldBe([2]);
    }

    /// <summary> Several wait at once, so a turn that goes to anyone but the longest waiting shows </summary>
    [Fact]
    public async Task EveryOperationThatWaits_GetsItsTurnInCallOrder()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task<byte[]> running = characteristic.ReadAsync(Token);
        PendingRequest runningRead = await driver.NextRequestAsync(Token);
        runningRead.Send();
        string[] calls = ["read", "command", "read", "command", "command", "read"];
        Task[] operations =
        [
            .. calls.Select(kind =>
                kind is "read"
                    ? characteristic.ReadAsync(Token)
                    : characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask()
            ),
        ];
        runningRead.Answer(new byte[] { 0 });
        await running;

        for (var i = 0; i < calls.Length; i++)
        {
            PendingRequest next = await driver.NextRequestAsync(Token);
            next.Kind.ShouldBe(calls[i]);
            if (next.Kind is "command")
            {
                next.Accept();
                await operations[i].WithWatchdog();
                continue;
            }
            next.Send();
            next.Answer(new[] { (byte)i });
            (await ((Task<byte[]>)operations[i]).WithWatchdog()).ShouldBe([(byte)i]);
        }
    }

    [Fact]
    public async Task CancellingARequestThatWaitsForTheAttSlot_LetsTheWriteWithoutResponseBehindItGo()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task<byte[]> sent = characteristic.ReadAsync(Token);
        PendingRequest sentRead = await driver.NextRequestAsync(Token);
        sentRead.Send();
        using var cancellation = new CancellationTokenSource();
        Task<byte[]> waiting = characteristic.ReadAsync(cancellation.Token);
        ValueTask write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        PendingRequest command = await driver.NextRequestAsync(Token);
        command.Kind.ShouldBe("command");
        command.Accept();
        await write;
        sentRead.Answer(new byte[] { 1 });
        await sent;
    }

    [Fact]
    public async Task ALostLink_FailsTheSentRequest_TheWriteWithoutResponse_AndTheQueuedRequest()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task<byte[]> sent = characteristic.ReadAsync(Token);
        (await driver.NextRequestAsync(Token)).Send();
        Task write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask();
        (await driver.NextRequestAsync(Token)).Kind.ShouldBe("command");
        Task<byte[]> queued = characteristic.ReadAsync(Token);

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.TransportLost));

        foreach (Task operation in new Task[] { sent, write, queued })
        {
            BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(() => operation);
            exception.Info.Reason.ShouldBe(DisconnectReason.TransportLost);
        }
    }

    /// <summary> A driver may be slow to end its request, e.g. in a call into the operating system </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostLink_FailsAllThatWaits_WhileTheDriverStillRunsARequest(bool isSent)
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        driver.KeepsRunning = true;
        Task<byte[]> running = characteristic.ReadAsync(Token);
        PendingRequest runningRead = await driver.NextRequestAsync(Token);
        // Once it is sent, the first waits for the ATT slot and the others for the first; before, all wait behind it
        if (isSent)
            runningRead.Send();
        Task[] waiting =
        [
            characteristic.ReadAsync(Token),
            characteristic.ReadAsync(Token),
            characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask(),
            characteristic.ReadAsync(Token),
            characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask(),
        ];

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        try
        {
            runningRead.Request.HandOffToken.IsCancellationRequested.ShouldBeTrue();
            foreach (Task operation in waiting)
                await Should.ThrowAsync<BleDisconnectedException>(() => operation.WithWatchdog());
            running.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            runningRead.Fail(new IOException("The link is down"));
        }
        await Should.ThrowAsync<BleDisconnectedException>(() => running);
    }

    [Fact]
    public async Task AWriteWithoutResponse_AfterALostLink_FailsWithoutReachingTheDriver()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        int handedOver = driver.HandedOverCount;
        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        await Should.ThrowAsync<BleDisconnectedException>(() =>
            characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask().WithWatchdog()
        );

        driver.HandedOverCount.ShouldBe(handedOver);
    }

    [Fact]
    public async Task ANotificationWhileEnabling_ReachesTheStreams()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        Task enable = characteristic.EnableNotificationsAsync(Token);
        PendingRequest cccd = await driver.NextRequestAsync(Token);
        cccd.Send();

        // Some devices send a value right after the CCCD write, before its answer
        driver.Sink.OnNotification(driver.Characteristic, [7]);
        cccd.Answer();
        await enable;

        (await stream.FirstAsync(Token)).ShouldBe([7]);
    }

    [Fact]
    public async Task AStreamIsReadOnlyOnceNotificationsAreOn_AndHasWhatCameMeanwhile()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        Task enable = characteristic.EnableNotificationsAsync(Token);
        PendingRequest cccd = await driver.NextRequestAsync(Token);
        cccd.Send();

        Task<byte[]> tooEarly = stream.FirstAsync(Token).AsTask();
        driver.Sink.OnNotification(driver.Characteristic, [7]);
        cccd.Answer();
        await enable;

        await Should.ThrowAsync<InvalidOperationException>(() => tooEarly.WithWatchdog());
        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([7]);
    }

    [Fact]
    public async Task AnEnableThatFails_EndsTheStreamsOfAll_AlsoWhileAnotherOneWaits()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> ofFirst = characteristic.Subscribe();
        using NotificationStream<byte[]> ofSecond = characteristic.Subscribe();
        Task first = characteristic.EnableNotificationsAsync(Token);
        Task second = characteristic.EnableNotificationsAsync(Token);
        PendingRequest failing = await driver.NextRequestAsync(Token);
        failing.Send();
        var refusal = new GattException(GattErrorKind.NotFound, "The characteristic is gone");

        failing.Fail(refusal);
        await AnswerNextAsync(driver);

        await Should.ThrowAsync<GattException>(() => first);
        await second;
        foreach (NotificationStream<byte[]> stream in new[] { ofFirst, ofSecond })
        {
            InvalidOperationException error = await Should.ThrowAsync<InvalidOperationException>(() =>
                stream.FirstAsync(Token).AsTask().WithWatchdog()
            );
            error.InnerException.ShouldBeSameAs(refusal);
        }
        // Those that come afterwards are not concerned
        using NotificationStream<byte[]> later = characteristic.Subscribe();
        driver.Sink.OnNotification(driver.Characteristic, [7]);
        (await later.FirstAsync(Token)).ShouldBe([7]);
    }

    private static async Task AnswerNextAsync(TestConnectionDriver driver, object? result = null)
    {
        PendingRequest request = await driver.NextRequestAsync(Token);
        request.Send();
        request.Answer(result);
    }

    /// <summary> Waits for what the app saw while the driver's disposal is held, then lets the disposal go, also on a failure </summary>
    private static async Task<T> ReleasedAfter<T>(Task<T> seen, TestConnectionDriver driver)
    {
        try
        {
            return await seen.WithWatchdog();
        }
        finally
        {
            driver.HoldDispose?.TrySetResult();
        }
    }

    private async Task<(RemoteGattCharacteristic Characteristic, TestConnectionDriver Driver)> DiscoverAsync(
        BleAdapter adapter
    )
    {
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        (await driver.NextRequestAsync(Token)).Complete(ServiceUuid);
        RemoteGattService service = (await discovery).Single();
        return ((await service.DiscoverCharacteristicsAsync(Token)).Single(), driver);
    }

    private async Task<(ConnectedPeripheral Connection, TestConnectionDriver Driver)> ConnectAsync(BleAdapter adapter)
    {
        ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
            BleAddress.NewRandomStaticAddress(),
            cancellationToken: Token
        );
        return (connection, await _central.Connection);
    }

    private async Task<BleAdapter> OpenAsync()
    {
        var manager = new BleManager(
            builder =>
                builder.AddBackend(
                    new TestBackend(
                        new TestAdapterDriver
                        {
                            // A central can always scan too
                            Observer = new TestObserverDriver(),
                            Central = _central,
                        }
                    )
                ),
            timeProvider: _time
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return await adapters[0].OpenAsync(Token);
    }
}
