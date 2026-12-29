using System.Runtime.CompilerServices;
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
    public async Task Requests_ReachTheDriverOneAtATime_InCallOrder()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);

        Task<IReadOnlyList<RemoteGattService>> first = connection.DiscoverServicesAsync(Token);
        Task<IReadOnlyList<RemoteGattService>> second = connection.DiscoverServicesAsync(Token);
        PendingRequest firstRequest = await driver.NextRequestAsync(Token);

        driver.HandedOverCount.ShouldBe(1);
        firstRequest.Complete(ServiceUuid);
        (await first).ShouldHaveSingleItem().Uuid.ShouldBe(ServiceUuid);
        (await driver.NextRequestAsync(Token)).Complete();
        (await second).ShouldBeEmpty();
    }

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
    public async Task CancellingBeforeTheRequestIsSent_CancelsTheHandOff()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        using var cancellation = new CancellationTokenSource();
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(cancellation.Token);
        PendingRequest request = await driver.NextRequestAsync(Token);

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => discovery);
        request.Request.HandOffToken.IsCancellationRequested.ShouldBeTrue();
        request.Request.IsAbandoned.ShouldBeFalse();
    }

    [Fact]
    public async Task ARequestCancelledBeforeItsTurn_NeverReachesTheDriver()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);

        await Should.ThrowAsync<OperationCanceledException>(() =>
            connection.DiscoverServicesAsync(new CancellationToken(canceled: true))
        );

        driver.HandedOverCount.ShouldBe(0);
    }

    [Fact]
    public async Task CancellingAfterTheRequestIsSent_AbandonsIt_AndTheNextRequestWaitsForItsAnswer()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        using var cancellation = new CancellationTokenSource();
        Task<IReadOnlyList<RemoteGattService>> abandoned = connection.DiscoverServicesAsync(cancellation.Token);
        PendingRequest sent = await driver.NextRequestAsync(Token);
        sent.Request.OnTransactionSent();

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => abandoned);
        sent.Request.IsAbandoned.ShouldBeTrue();
        sent.Request.HandOffToken.IsCancellationRequested.ShouldBeFalse();
        Task<IReadOnlyList<RemoteGattService>> next = connection.DiscoverServicesAsync(Token);
        driver.HandedOverCount.ShouldBe(1);
        sent.Complete();
        (await driver.NextRequestAsync(Token)).Complete(ServiceUuid);
        (await next).ShouldHaveSingleItem();
    }

    /// <summary> The driver may stop halfway once the caller gave up, so what it still returns must not reach the caller </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARequestCancelledWhileItIsHandedOver_IsCancelled_AlsoWhenTheDriverEndsBeforeItIsAwaited(
        bool isSent,
        bool fails
    )
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using var cancellation = new CancellationTokenSource();
        // All of it while the core still calls the driver, so the driver's task is complete when the core gets it
        driver.OnHandOver = pending =>
        {
            if (isSent)
                pending.Send();
            cancellation.Cancel();
            // A driver that looked at its token just before still sends
            if (!isSent)
                pending.Send();
            if (fails)
                pending.Fail(new GattException(GattErrorKind.NotFound, "The characteristic is gone"));
            else
                pending.Answer(new byte[] { 1 });
        };

        OperationCanceledException error = await Should.ThrowAsync<OperationCanceledException>(() =>
            characteristic.ReadAsync(cancellation.Token)
        );

        error.CancellationToken.ShouldBe(cancellation.Token);
        driver.OnHandOver = null;
        // The cancelled one is still there
        await driver.NextRequestAsync(Token);
        Task<byte[]> next = characteristic.ReadAsync(Token);
        await AnswerNextAsync(driver, new byte[] { 2 });
        (await next.WithWatchdog()).ShouldBe([2]);
    }

    [Fact]
    public async Task ARequestThatFailsAfterItsCallerGaveUp_LeavesNoUnobservedException()
    {
        var failure = new IOException("The link is down");

        IReadOnlyList<Exception> unobserved = await UnobservedExceptions.FindAsync(RunAsync, e =>
            ReferenceEquals(e, failure)
        );

        unobserved.ShouldBeEmpty();

        async Task RunAsync()
        {
            await using BleAdapter adapter = await OpenAsync();
            (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
            using var cancellation = new CancellationTokenSource();
            Task discovery = connection.DiscoverServicesAsync(cancellation.Token);
            PendingRequest request = await driver.NextRequestAsync(Token);
            request.Send();
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(discovery);
            request.Fail(failure);
        }
    }

    [Fact]
    public async Task QueuedRequestsCancelledWhileTheLinkGoesDown_LeaveNoUnobservedException()
    {
        // No other test uses this code
        var info = new DisconnectInfo(DisconnectReason.TransportLost, NativeCode: 0x7A11);

        IReadOnlyList<Exception> unobserved = await UnobservedExceptions.FindAsync(
            async () =>
            {
                // A cancel and the end have to meet at one request, which takes a few connections
                for (var i = 0; i < 30; i++)
                    await new RequestQueueTests().CancelQueuedRequestsWhileTheLinkGoesDownAsync(info);
            },
            e => e is BleDisconnectedException disconnected && disconnected.Info == info
        );

        unobserved.ShouldBeEmpty();
    }

    private async Task CancelQueuedRequestsWhileTheLinkGoesDownAsync(DisconnectInfo info)
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task running = connection.DiscoverServicesAsync(Token);
        await driver.NextRequestAsync(Token);
        using var cancellation = new CancellationTokenSource();
        Task[] queued = [.. Enumerable.Range(0, 100).Select(_ => connection.DiscoverServicesAsync(cancellation.Token))];

        Task cancelling = Task.Run(cancellation.Cancel, Token);
        Task ending = Task.Run(() => driver.Sink.OnDisconnected(info), Token);
        await Task.WhenAll(cancelling, ending).WithWatchdog();

        await Should.ThrowAsync<BleDisconnectedException>(running);
        // Each one ended by the cancel or by the link
        foreach (Task request in queued)
            await Should.ThrowAsync<Exception>(request);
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
    public async Task ADriverThatLearnsOfTheLostLinkFromAFailedRequest_ReportsItFirst_AndTheCallerGetsADisconnect()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);
        PendingRequest request = await driver.NextRequestAsync(Token);
        var info = new DisconnectInfo(DisconnectReason.LinkLost);
        var failure = new BleException("The device cannot be reached");
        driver.LostLinkOfFailedDiscovery = info;

        request.Fail(failure);

        BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(() => discovery);
        exception.Info.ShouldBe(info);
        exception.InnerException.ShouldBe(failure);
        (await connection.Disconnected).ShouldBe(info);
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
    public async Task AfterALostLink_DisposingTheConnectionAndItsAdapter_WaitForTheDriversCleanup()
    {
        BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        driver.HoldDispose = new TaskCompletionSource();
        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));

        Task disposingConnection = connection.DisposeAsync().AsTask();
        Task disposingAdapter = adapter.DisposeAsync().AsTask();

        // Taken while the driver's cleanup still runs; asserted once it ended, so a failure cannot hang the test
        bool connectionWaited = !disposingConnection.IsCompleted;
        bool adapterWaited = !disposingAdapter.IsCompleted;
        driver.HoldDispose.SetResult();
        await disposingConnection.WithWatchdog();
        await disposingAdapter.WithWatchdog();
        connectionWaited.ShouldBeTrue();
        adapterWaited.ShouldBeTrue();
        driver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task AnAttErrorDuringDiscovery_ReachesTheCaller_AndTheConnectionStays()
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        Task<IReadOnlyList<RemoteGattService>> discovery = connection.DiscoverServicesAsync(Token);

        (await driver.NextRequestAsync(Token)).Fail(
            new GattException(GattProtocolStatus.InsufficientAuthentication, "Authentication required")
        );

        GattException exception = await Should.ThrowAsync<GattException>(() => discovery);
        exception.Kind.ShouldBe(GattErrorKind.AttError);
        exception.AttStatus.ShouldBe(GattProtocolStatus.InsufficientAuthentication);
        connection.Disconnected.IsCompleted.ShouldBeFalse();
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
    public async Task CancellingAWriteWithoutResponse_WhileItWaitsForBufferSpace_EndsIt_AndTheNextOperationGoes()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using var cancellation = new CancellationTokenSource();
        ValueTask write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, cancellation.Token);
        (await driver.NextRequestAsync(Token)).Kind.ShouldBe("command");

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => write.AsTask());
        Task<byte[]> read = characteristic.ReadAsync(Token);
        PendingRequest next = await driver.NextRequestAsync(Token);
        next.Kind.ShouldBe("read");
        next.Send();
        next.Answer(new byte[] { 3 });
        (await read).ShouldBe([3]);
    }

    [Fact]
    public async Task AWriteWithoutResponse_LeavesTheAttTimeoutOfASentRequestRunning()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        ConnectedPeripheral connection = adapter.Central.Connections.Single();
        Task<byte[]> read = characteristic.ReadAsync(Token);
        (await driver.NextRequestAsync(Token)).Send();
        _time.Advance(TimeSpan.FromSeconds(20));

        ValueTask write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        (await driver.NextRequestAsync(Token)).Accept();
        await write;
        _time.Advance(TimeSpan.FromSeconds(10));

        (await connection.Disconnected).Reason.ShouldBe(DisconnectReason.AttTimeout);
        await Should.ThrowAsync<BleDisconnectedException>(() => read);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostLink_KeepsTheDriver_UntilAnOperationWasHandedOver(bool isRequest)
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        ConnectedPeripheral connection = adapter.Central.Connections.Single();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        var disposedMeanwhile = 0;
        driver.OnHandOver = _ =>
        {
            entered.SetResult();
            proceed.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            disposedMeanwhile = driver.DisposeCount;
        };
        Task operation = Task.Run(
            () =>
                isRequest
                    ? characteristic.ReadAsync(Token)
                    : characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask(),
            Token
        );
        await entered.Task.WithWatchdog();

        driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.LinkLost));
        await connection.Disconnected.WithWatchdog();
        // Time for a disposal that does not wait
        await Task.Delay(TimeSpan.FromMilliseconds(100), Token);
        proceed.Set();

        await Should.ThrowAsync<BleDisconnectedException>(() => operation.WithWatchdog());
        disposedMeanwhile.ShouldBe(0);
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
    public async Task AWriteWithoutResponseCancelledBeforehand_NeverReachesTheDriver()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        int handedOver = driver.HandedOverCount;

        await Should.ThrowAsync<OperationCanceledException>(() =>
            characteristic
                .WriteWithoutResponseAsync(new byte[] { 1 }, new CancellationToken(canceled: true))
                .AsTask()
                .WithWatchdog()
        );

        driver.HandedOverCount.ShouldBe(handedOver);
    }

    [Fact]
    public async Task AWriteWithoutResponseTheDriverRefusesAtOnce_LetsTheNextOperationGo()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        driver.OnHandOver = _ => throw new IOException("The backend refused the packet");
        await Should.ThrowAsync<IOException>(() =>
            characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask().WithWatchdog()
        );
        await driver.NextRequestAsync(Token);
        driver.OnHandOver = null;

        Task<byte[]> read = characteristic.ReadAsync(Token);
        PendingRequest next = await driver.NextRequestAsync(Token).AsTask().WithWatchdog();
        next.Send();
        next.Answer(new byte[] { 3 });

        (await read).ShouldBe([3]);
    }

    [Fact]
    public async Task AWriteWithoutResponseTheDriverRefusesLater_KeepsTheStackOfTheDriver()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task write = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask();
        IOException refusal = RefuseInTheDriver();
        (await driver.NextRequestAsync(Token)).Fail(refusal);

        IOException exception = await Should.ThrowAsync<IOException>(() => write.WithWatchdog());

        exception.ShouldBeSameAs(refusal);
        exception.StackTrace.ShouldNotBeNull().ShouldContain(nameof(RefuseInTheDriver));
    }

    /// <summary> A failure that was thrown, so it has a stack </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IOException RefuseInTheDriver()
    {
        try
        {
            throw new IOException("The backend refused the packet");
        }
        catch (IOException e)
        {
            return e;
        }
    }

    [Fact]
    public async Task AnEnableTheCallerGaveUpOn_StillTurnsNotificationsOn_WhenThePeerAccepts()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        using var cancellation = new CancellationTokenSource();
        Task enable = characteristic.EnableNotificationsAsync(cancellation.Token);
        PendingRequest cccd = await driver.NextRequestAsync(Token);
        cccd.Send();

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => enable);
        cccd.Answer();
        // The next request only goes out once the CCCD write ended
        Task<byte[]> read = characteristic.ReadAsync(Token);
        (await driver.NextRequestAsync(Token)).Answer(new byte[] { 0 });
        await read;

        driver.Sink.OnNotification(driver.Characteristic, [9]);
        (await stream.FirstAsync(Token)).ShouldBe([9]);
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

    [Theory]
    // While it waits for an earlier request, before the driver sent it, or after
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GivingUpEnabling_LeavesTheStreamOfAnotherUserOpen(bool isHandedOver, bool isSent)
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> other = characteristic.Subscribe();
        Task<byte[]> earlier = characteristic.ReadAsync(Token);
        PendingRequest read = await driver.NextRequestAsync(Token);
        read.Send();
        using var givesUp = new CancellationTokenSource();
        Task abandoned = characteristic.EnableNotificationsAsync(givesUp.Token);
        PendingRequest? cccd = null;
        if (isHandedOver)
        {
            read.Answer(Array.Empty<byte>());
            cccd = await driver.NextRequestAsync(Token);
        }
        if (isSent)
            cccd?.Send();

        await givesUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => abandoned);
        // How a driver ends a request that wrote nothing
        cccd?.Fail(new OperationCanceledException());
        if (!isHandedOver)
            read.Answer(Array.Empty<byte>());
        await earlier;
        // Handed over once the abandoned request ended
        Task<byte[]> later = characteristic.ReadAsync(Token);
        await AnswerNextAsync(driver, Array.Empty<byte>());
        await later;
        Task enable = characteristic.EnableNotificationsAsync(Token);
        await AnswerNextAsync(driver);
        await enable;
        driver.Sink.OnNotification(driver.Characteristic, [7]);

        (await other.FirstAsync(Token)).ShouldBe([7]);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnablingAgain_ReachesTheDriver_OnlyWhenNotificationsMayBeOff(bool mayBeOff)
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        Task first = characteristic.EnableNotificationsAsync(Token);
        await AnswerNextAsync(driver);
        await first;
        int handedOver = driver.HandedOverCount;
        driver.Characteristic.NotificationsMayBeOff = mayBeOff;

        Task again = characteristic.EnableNotificationsAsync(Token);
        if (mayBeOff)
            await AnswerNextAsync(driver);
        await again.WithWatchdog();

        driver.HandedOverCount.ShouldBe(handedOver + (mayBeOff ? 1 : 0));
    }

    [Fact]
    public async Task EnablingAgainThatFails_EndsTheStreams()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        Task first = characteristic.EnableNotificationsAsync(Token);
        await AnswerNextAsync(driver);
        await first;
        Task<byte[]> reading = stream.FirstAsync(Token).AsTask();
        driver.Characteristic.NotificationsMayBeOff = true;

        Task again = characteristic.EnableNotificationsAsync(Token);
        PendingRequest request = await driver.NextRequestAsync(Token);
        request.Send();
        request.Fail(new GattException(GattErrorKind.NotFound, "The characteristic is gone"));

        await Should.ThrowAsync<GattException>(() => again);
        await Should.ThrowAsync<InvalidOperationException>(() => reading.WithWatchdog());
        // Whether the peripheral still sends is unknown, so a new stream takes another enable
        using NotificationStream<byte[]> later = characteristic.Subscribe();
        await Should.ThrowAsync<InvalidOperationException>(() => later.FirstAsync(Token).AsTask().WithWatchdog());
    }

    [Fact]
    public async Task ADisableThatFails_LeavesTheStreamsOpen()
    {
        await using BleAdapter adapter = await OpenAsync();
        (RemoteGattCharacteristic characteristic, TestConnectionDriver driver) = await DiscoverAsync(adapter);
        using NotificationStream<byte[]> stream = characteristic.Subscribe();
        Task enabling = characteristic.EnableNotificationsAsync(Token);
        await AnswerNextAsync(driver);
        await enabling;

        Task disabling = characteristic.DisableNotificationsAsync(Token);
        PendingRequest request = await driver.NextRequestAsync(Token);
        request.Send();
        request.Fail(new GattException(GattErrorKind.NotFound, "The characteristic is gone"));

        await Should.ThrowAsync<GattException>(() => disabling);
        driver.Sink.OnNotification(driver.Characteristic, [7]);
        (await stream.FirstAsync(Token).AsTask().WithWatchdog()).ShouldBe([7]);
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

    // At 517 the MTU has room for 514 bytes, but an attribute value has at most 512
    [Theory]
    [InlineData(300, 297)]
    [InlineData(517, 512)]
    public async Task ALargerMtuTheDriverReportsLater_LetsWritesCarryMore_AndASmallerOneIsIgnored(int mtu, int expected)
    {
        await using BleAdapter adapter = await OpenAsync();
        (ConnectedPeripheral connection, TestConnectionDriver driver) = await ConnectAsync(adapter);
        // The exchange agreed on 247
        connection.MaxWritePayloadLength.ShouldBe(244);

        // Windows exchanges the MTU itself, often after the connection was handed out
        driver.Sink.OnMtuChanged(mtu);
        driver.Sink.OnMtuChanged(23);

        connection.MaxWritePayloadLength.ShouldBe(expected);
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
