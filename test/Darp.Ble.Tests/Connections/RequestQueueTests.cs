using Darp.Ble.Connections;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> In which order a connection's operations reach the backend, and how they end, time out and fail </summary>
public sealed class RequestQueueTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> Several wait at once, so a turn that goes to anyone but the longest waiting shows </summary>
    [Fact]
    public async Task EveryOperationThatWaits_GetsItsTurnInCallOrder()
    {
        await using TestLink link = await TestLink.OpenAsync();
        Task<byte[]> running = link.Characteristic.ReadAsync(Token);
        PendingRequest sent = await link.Driver.NextRequestAsync();
        sent.Send();
        // A write without response has no answer to wait for, so it may follow a request that waits for its own
        Task command = WriteAsync(link);
        (await link.Driver.NextRequestAsync()).Accept();
        await command.WithWatchdog();

        string[] calls = ["read", "command", "read", "command", "command", "read"];
        Task[] operations =
        [
            .. calls.Select(kind => kind is "read" ? link.Characteristic.ReadAsync(Token) : WriteAsync(link)),
        ];
        sent.Answer(new byte[] { 0 });
        await running.WithWatchdog();

        for (var i = 0; i < calls.Length; i++)
        {
            PendingRequest next = await link.Driver.NextRequestAsync();
            next.Kind.ShouldBe(calls[i]);
            if (next.Kind is "command")
            {
                next.Accept();
            }
            else
            {
                next.Send();
                next.Answer(new[] { (byte)i });
            }
            await operations[i].WithWatchdog();
            if (operations[i] is Task<byte[]> read)
                (await read).ShouldBe([(byte)i]);
        }
    }

    [Fact]
    public async Task ACancelledRequestThatStillWaits_NeverReachesTheBackend_AndLetsTheOnesBehindItGo()
    {
        await using TestLink link = await TestLink.OpenAsync();
        Task<byte[]> running = link.Characteristic.ReadAsync(Token);
        PendingRequest sent = await link.Driver.NextRequestAsync();
        sent.Send();
        using var cancellation = new CancellationTokenSource();
        Task<byte[]> waiting = link.Characteristic.ReadAsync(cancellation.Token);
        Task command = WriteAsync(link);
        Task<byte[]> behind = link.Characteristic.ReadAsync(Token);

        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(waiting.WithWatchdog());
        PendingRequest next = await link.Driver.NextRequestAsync();
        next.Kind.ShouldBe("command");
        next.Accept();
        await command.WithWatchdog();
        sent.Answer(new byte[] { 1 });
        (await running.WithWatchdog()).ShouldBe([1]);
        PendingRequest last = await link.Driver.NextRequestAsync();
        last.Send();
        last.Answer(new byte[] { 3 });
        (await behind.WithWatchdog()).ShouldBe([3]);
    }

    /// <summary> Whoever cancels does not wait for what the app does next, e.g. when it blocks there </summary>
    [Fact]
    public async Task ACallerWhoseSentRequestIsCancelled_GoesOnOutsideTheCancellation()
    {
        await using TestLink link = await TestLink.OpenAsync();
        using var cancellation = new CancellationTokenSource();
        using var isCancelling = new ThreadLocal<bool>();
        Task<byte[]> read = link.Characteristic.ReadAsync(cancellation.Token);
        Task<bool> goesOnInside = GoesOnInsideAsync();
        (await link.Driver.NextRequestAsync()).Send();

        isCancelling.Value = true;
        // Not CancelAsync, which cancels on another thread
        cancellation.Cancel();
        isCancelling.Value = false;

        (await goesOnInside.WithWatchdog()).ShouldBeFalse();
        read.IsCanceled.ShouldBeTrue();

        async Task<bool> GoesOnInsideAsync()
        {
            await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return isCancelling.Value;
        }
    }

    /// <summary> A long read or a discovery takes several transactions, and may take longer than 30 s in all </summary>
    [Fact]
    public async Task EachTransactionOfARequest_HasItsOwnAttTimeout()
    {
        await using TestLink link = await TestLink.OpenAsync();
        Task<byte[]> read = link.Characteristic.ReadAsync(Token);
        PendingRequest request = await link.Driver.NextRequestAsync();

        request.Send();
        link.Time.Advance(TimeSpan.FromSeconds(29));
        request.AnswerPart();
        request.Send();
        link.Time.Advance(TimeSpan.FromSeconds(29));
        link.Connection.Disconnected.IsCompleted.ShouldBeFalse();
        link.Time.Advance(TimeSpan.FromSeconds(1));

        BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(read.WithWatchdog());
        exception.Info.Reason.ShouldBe(DisconnectReason.AttTimeout);
        (await link.Connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.AttTimeout);
    }

    [Fact]
    public async Task ALostLink_FailsEverythingWithItsReason_AndTheConnectionIsGoneByThen()
    {
        await using TestLink link = await TestLink.OpenAsync();
        Task<byte[]> sent = link.Characteristic.ReadAsync(Token);
        (await link.Driver.NextRequestAsync()).Send();
        Task command = WriteAsync(link);
        (await link.Driver.NextRequestAsync()).Kind.ShouldBe("command");
        Task<byte[]> queued = link.Characteristic.ReadAsync(Token);
        Task queuedCommand = WriteAsync(link);
        // The backend still cleans up while the app learns of the loss
        link.Driver.HoldDispose = new TaskCompletionSource();
        var loss = new DisconnectInfo(DisconnectReason.TransportLost, NativeCode: 0x08);

        link.Driver.Sink.OnDisconnected(loss);

        foreach (Task operation in new[] { sent, command, queued, queuedCommand })
        {
            BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(
                operation.WithWatchdog()
            );
            exception.Info.ShouldBe(loss);
            link.Connection.Disconnected.IsCompleted.ShouldBeTrue();
            link.Adapter.Central.Connections.ShouldBeEmpty();
        }
        // The first reason stays
        link.Driver.Sink.OnDisconnected(new DisconnectInfo(DisconnectReason.RemoteRequest));
        (await link.Connection.Disconnected).ShouldBe(loss);
        foreach (Task late in new[] { link.Characteristic.ReadAsync(Token), WriteAsync(link) })
            (await Should.ThrowAsync<BleDisconnectedException>(late.WithWatchdog())).Info.ShouldBe(loss);
    }

    /// <summary> As on Windows, where a request that started is never cancelled </summary>
    [Fact]
    public async Task ARequestThePlatformAlreadyHas_HoldsUpClosingUntilItEnds_ButNotTheRequestsBehindIt()
    {
        await using TestLink link = await TestLink.OpenAsync();
        link.Driver.KeepsRunning = true;
        Task<byte[]> running = link.Characteristic.ReadAsync(Token);
        PendingRequest request = await link.Driver.NextRequestAsync();
        request.Send();
        Task<byte[]> queued = link.Characteristic.ReadAsync(Token);

        Task closing = link.Adapter.DisposeAsync().AsTask();

        await Should.ThrowAsync<BleDisconnectedException>(queued.WithWatchdog());
        await Watchdog.UntilAsync(() => link.Driver.DisposeCount is 1);
        running.IsCompleted.ShouldBeFalse();
        link.Connection.Disconnected.IsCompleted.ShouldBeFalse();
        closing.IsCompleted.ShouldBeFalse();
        request.Answer(new byte[] { 1 });
        // The answer comes too late to count
        await Should.ThrowAsync<BleDisconnectedException>(running.WithWatchdog());
        await closing.WithWatchdog();
        link.Connection.Disconnected.IsCompleted.ShouldBeTrue();
    }

    private static Task WriteAsync(TestLink link) =>
        link.Characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token).AsTask();
}
