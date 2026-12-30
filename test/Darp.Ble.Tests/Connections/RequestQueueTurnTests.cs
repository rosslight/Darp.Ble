using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary>
/// The turns of the queue alone, below the public calls. A turn that is lost stops the connection, which the other tests
/// notice; one that is given twice lets requests overlap and writes overtake for the rest of the connection, silently
/// </summary>
public sealed class RequestQueueTurnTests
{
    private static readonly GattOperation Read = GattOperation.Read(BleUuid.FromUInt16(0x2A19));
    private static readonly GattOperation Write = GattOperation.WriteWithoutResponse(BleUuid.FromUInt16(0x2A19));

    // Long enough for an operation that must wait to show up when it does not
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(50);

    private readonly RequestQueue _queue = CreateQueue();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("answered")]
    [InlineData("failed before it was sent")]
    [InlineData("failed after it was sent")]
    [InlineData("abandoned")]
    [InlineData("write accepted at once")]
    [InlineData("write accepted later")]
    [InlineData("write failed")]
    public async Task AfterAnyEnd_RequestsRunOneAtATime_AndNothingOvertakes(string end)
    {
        await EndOneAsync(end);

        (await RunThreeRequestsAsync()).ShouldBe(1);
        (await DoesAWriteOvertakeAsync()).ShouldBeFalse();
    }

    private async Task EndOneAsync(string end)
    {
        using var cancellation = new CancellationTokenSource();
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task ending = end switch
        {
            "write accepted at once" => WriteAsync(() => ValueTask.CompletedTask),
            "write accepted later" => WriteAsync(async () => await Task.Yield()),
            "write failed" => WriteAsync(() => throw new IOException("Refused")),
            _ => _queue.RunAsync(
                Read,
                request =>
                {
                    if (end is not "failed before it was sent")
                        request.OnTransactionSent();
                    return answer.Task;
                },
                cancellation.Token
            ),
        };
        if (end is "abandoned")
            await cancellation.CancelAsync();
        else if (end.StartsWith("failed", StringComparison.Ordinal))
            answer.SetException(new IOException("Failed"));
        else
            answer.SetResult(1);
        await ((Task)ending.WithWatchdog()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // The answer the driver still waits for after the caller gave up
        answer.TrySetResult(1);
        await _queue.RunAsync(Read, _ => Task.FromResult(1), Token).WithWatchdog();
    }

    /// <returns> How many of them the driver had at the same time. Each is sent, so only the slot keeps the next one back </returns>
    private async Task<int> RunThreeRequestsAsync()
    {
        var running = 0;
        var most = 0;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>[] requests = [.. Enumerable.Range(0, 3).Select(_ => _queue.RunAsync(Read, HoldAsync, Token))];
        await Task.Delay(Moment, Token);
        hold.SetResult();
        await Task.WhenAll(requests).WithWatchdog();
        return most;

        async Task<int> HoldAsync(GattRequest request)
        {
            int now = Interlocked.Increment(ref running);
            most = Math.Max(most, now);
            request.OnTransactionSent();
            await hold.Task;
            Interlocked.Decrement(ref running);
            return now;
        }
    }

    /// <returns> Whether a write reached the driver while the request before it still held the send order </returns>
    private async Task<bool> DoesAWriteOvertakeAsync()
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> unsent = _queue.RunAsync(Read, _ => answer.Task, Token);
        Task write = WriteAsync(() => ValueTask.CompletedTask);
        await Task.Delay(Moment, Token);
        bool hasOvertaken = write.IsCompleted;
        answer.SetResult(1);
        await Task.WhenAll(unsent, write).WithWatchdog();
        return hasOvertaken;
    }

    [Fact]
    public async Task CancellingARequestThatWaitsForTheSlot_LeavesTheSlotWithTheOneThatRuns()
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> running = _queue.RunAsync(Read, request => SendAsync(request, answer.Task), Token);
        using var cancellation = new CancellationTokenSource();
        Task<int> waiting = _queue.RunAsync(Read, _ => Task.FromResult(2), cancellation.Token);

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(waiting.WithWatchdog());
        Task<int> next = _queue.RunAsync(Read, _ => Task.FromResult(3), Token);
        await Task.Delay(Moment, Token);

        next.IsCompleted.ShouldBeFalse();
        answer.SetResult(1);
        (await running.WithWatchdog()).ShouldBe(1);
        (await next.WithWatchdog()).ShouldBe(3);
    }

    /// <summary> The turn came first, so the wait for it succeeds; only a look at the token afterwards tells </summary>
    [Fact]
    public async Task AWriteCancelledJustAsItsTurnComes_NeverReachesTheDriver_AndGivesTheTurnBack()
    {
        var running = new TaskCompletionSource<GattRequest>();
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> first = _queue.RunAsync(
            Read,
            request =>
            {
                running.SetResult(request);
                return answer.Task;
            },
            Token
        );
        using var cancellation = new CancellationTokenSource();
        var writes = 0;
        Task write = WriteCancelledOnceItGoesOnAsync(() => writes++, cancellation);

        // Hands the send order to the write
        (await running.Task).OnTransactionSent();

        (await Should.ThrowAsync<OperationCanceledException>(write.WithWatchdog())).CancellationToken.ShouldBe(
            cancellation.Token
        );
        writes.ShouldBe(0);
        answer.SetResult(1);
        await first.WithWatchdog();
        (await _queue.RunAsync(Read, _ => Task.FromResult(2), Token).WithWatchdog()).ShouldBe(2);
    }

    /// <summary> Cancels on the thread that goes on with the waiting write, when it takes over the write's context and before any of its code runs </summary>
    private async Task WriteCancelledOnceItGoesOnAsync(Action onWrite, CancellationTokenSource cancellation)
    {
        var context = new AsyncLocal<bool>(change =>
        {
            if (change is { ThreadContextChanged: true, CurrentValue: true })
                cancellation.Cancel();
        });
        context.Value = true;
        await WriteAsync(
            () =>
            {
                onWrite();
                return ValueTask.CompletedTask;
            },
            cancellation.Token
        );
    }

    /// <summary> <see cref="SemaphoreSlim"/> hands a turn over inside its release, so nobody can take it in between. It does not promise that </summary>
    [Fact]
    public async Task AWriteCalledWhileATurnIsHandedOver_StaysBehindThoseThatWait()
    {
        for (var round = 0; round < 2_000; round++)
        {
            RequestQueue queue = CreateQueue();
            var order = new List<int>();
            var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> first = queue.RunAsync(Read, _ => answer.Task, Token);
            Task[] waiting = [AddAsync(1), AddAsync(2)];

            answer.SetResult(0);
            Thread.SpinWait(round % 200);
            Task last = AddAsync(3);

            await Task.WhenAll([first, .. waiting, last]).WithWatchdog();
            order.ShouldBe([1, 2, 3], $"round {round}");

            Task AddAsync(int id) =>
                WriteAsync(
                    queue,
                    () =>
                    {
                        lock (order)
                            order.Add(id);
                        return ValueTask.CompletedTask;
                    },
                    Token
                );
        }
    }

    /// <summary> The link is still going down, so the driver would be there </summary>
    [Fact]
    public async Task AWriteCalledAfterTheEnd_NeverReachesTheDriver_WhileARequestStillRuns()
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> running = _queue.RunAsync(Read, request => SendAsync(request, answer.Task), Token);
        Close(_queue);
        var writes = 0;

        Task write = WriteAsync(() =>
        {
            writes++;
            return ValueTask.CompletedTask;
        });

        await Should.ThrowAsync<BleDisconnectedException>(write.WithWatchdog());
        writes.ShouldBe(0);
        answer.SetResult(1);
        await Should.ThrowAsync<BleDisconnectedException>(running.WithWatchdog());
    }

    /// <summary> The app disconnects in the moment the time is up: whoever's request fails learns the reason the link ends for </summary>
    [Fact]
    public async Task ATimeoutThatComesAsTheLinkEndsForAnotherReason_IsNotToldToAnyone()
    {
        var time = new FakeTimeProvider();
        Task<int>? meanwhile = null;
        RequestQueue queue = CreateQueue(time, beforeTimeout: closing =>
        {
            meanwhile = closing.RunAsync(Read, _ => Task.FromResult(3), Token);
            Close(closing, DisconnectReason.LocalRequest);
        });
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> running = queue.RunAsync(Read, request => SendAsync(request, answer.Task), Token);
        Task<int> waiting = queue.RunAsync(Read, _ => Task.FromResult(2), Token);

        time.Advance(TimeSpan.FromSeconds(30));
        answer.SetResult(1);

        meanwhile.ShouldNotBeNull();
        foreach (Task<int> request in new[] { running, waiting, meanwhile })
        {
            (await Should.ThrowAsync<BleDisconnectedException>(request.WithWatchdog())).Info.Reason.ShouldBe(
                DisconnectReason.LocalRequest
            );
        }
    }

    [Fact]
    public async Task AnAnswerThatComesWithTheAttTimeout_IsTooLate_AndNothingFollowsIt()
    {
        var time = new FakeTimeProvider();
        RequestQueue queue = CreateQueue(time);
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> timingOut = queue.RunAsync(Read, request => SendAsync(request, answer.Task), Token);
        var isHandedOver = false;
        Task<int> waiting = queue.RunAsync(
            Read,
            _ =>
            {
                isHandedOver = true;
                return Task.FromResult(2);
            },
            Token
        );

        time.Advance(TimeSpan.FromSeconds(30));
        answer.SetResult(1);

        foreach (Task<int> request in new[] { timingOut, waiting })
        {
            (await Should.ThrowAsync<BleDisconnectedException>(request.WithWatchdog())).Info.Reason.ShouldBe(
                DisconnectReason.AttTimeout
            );
        }
        isHandedOver.ShouldBeFalse();
    }

    /// <summary> Reads and writes without response that are cancelled, fail and end in any mix, from several threads </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RandomOperations_KeepTheirOrder_OneRequestAtATime_AndAllEnd(bool endsMeanwhile)
    {
        for (var seed = 0; seed < 400; seed++)
            await RunRandomAsync(seed, endsMeanwhile);
    }

    private static async Task RunRandomAsync(int seed, bool endsMeanwhile)
    {
        const int count = 60;
        var random = new Random(seed);
        RequestQueue queue = CreateQueue();
        var driver = new RandomDriver(seed);
        CancellationTokenSource[] callers = [.. Enumerable.Range(0, count).Select(_ => new CancellationTokenSource())];
        CancellationTokenSource[] givingUp = [.. callers.Where(_ => random.Next(3) == 0)];
        random.Shuffle(givingUp);
        Task cancelling = Task.Run(
            () =>
            {
                foreach (CancellationTokenSource caller in givingUp)
                {
                    Thread.SpinWait(200);
                    caller.Cancel();
                }
            },
            Token
        );
        var operations = new Task[count];
        for (var i = 0; i < count; i++)
        {
            int id = i;
            CancellationToken token = callers[i].Token;
            operations[i] =
                random.Next(2) == 0
                    ? queue.RunAsync(Read, request => driver.RunAsync(id, request), token)
                    : WriteAsync(queue, () => driver.WriteAsync(id, token), token);
        }
        if (endsMeanwhile)
        {
            Thread.SpinWait(random.Next(10_000));
            Close(queue);
            await queue.WhenHandOffsEnded.WithWatchdog();
            driver.IsReleased = true;
        }
        await ((Task)Task.WhenAll(operations).WithWatchdog()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        operations.ShouldAllBe(operation => operation.IsCompleted, $"seed {seed}");
        driver.Errors.ShouldBeEmpty($"seed {seed}");
        await cancelling;
        if (!endsMeanwhile)
            Close(queue);
        await queue.DrainAsync().WithWatchdog();
        foreach (CancellationTokenSource caller in callers)
            caller.Dispose();
    }

    private static Task<int> SendAsync(GattRequest request, Task<int> answer)
    {
        request.OnTransactionSent();
        return answer;
    }

    private Task WriteAsync(Func<ValueTask> write, CancellationToken cancellationToken = default) =>
        WriteAsync(_queue, write, cancellationToken);

    private static Task WriteAsync(RequestQueue queue, Func<ValueTask> write, CancellationToken cancellationToken) =>
        queue.RunCommandAsync(Write, new WritingDriver(write), ReadOnlyMemory<byte>.Empty, cancellationToken).AsTask();

    /// <summary> Creates a queue whose link ends as the real one: it decides under the lock it shares with the queue </summary>
    /// <param name="time"> The clock </param>
    /// <param name="beforeTimeout"> Runs when the time of a request is up, before the link decides </param>
    private static RequestQueue CreateQueue(TimeProvider? time = null, Action<RequestQueue>? beforeTimeout = null)
    {
        var linkLock = new Lock();
        RequestQueue? queue = null;
        queue = new RequestQueue(
            BleAddress.NotAvailable,
            "test",
            new DiagnosticsSettings(false),
            time ?? TimeProvider.System,
            TryEnd,
            linkLock,
            NullLogger.Instance
        );
        return queue;

        bool TryEnd(DisconnectInfo info, Func<bool> isDue)
        {
            queue.ShouldNotBeNull();
            beforeTimeout?.Invoke(queue);
            lock (linkLock)
            {
                if (!isDue())
                    return false;
                queue.CloseAdmission(info);
            }
            queue.Close();
            return true;
        }
    }

    private static void Close(RequestQueue queue, DisconnectReason reason = DisconnectReason.LinkLost)
    {
        queue.CloseAdmission(new DisconnectInfo(reason));
        queue.Close();
    }

    /// <summary> A characteristic that can only be written without response </summary>
    private sealed class WritingDriver(Func<ValueTask> write) : IRemoteCharacteristicDriver
    {
        private readonly Func<ValueTask> _write = write;

        public BleUuid Uuid => BleUuid.FromUInt16(0x2A19);

        public GattProperty Properties => GattProperty.WriteWithoutResponse;

        public bool NotificationsMayBeOff => false;

        public ValueTask WriteWithoutResponseAsync(
            ReadOnlyMemory<byte> value,
            CancellationToken cancellationToken,
            CancellationToken connectionClosed
        ) => _write();

        public Task<byte[]> ReadAsync(GattRequest request) => throw new NotSupportedException();

        public Task WriteAsync(ReadOnlyMemory<byte> value, GattRequest request) => throw new NotSupportedException();

        public Task<IReadOnlyList<IRemoteDescriptorDriver>> DiscoverDescriptorsAsync(GattRequest request) =>
            throw new NotSupportedException();

        public Task SetNotificationsAsync(bool enabled, GattRequest request) => throw new NotSupportedException();
    }

    /// <summary> Accepts, delays and fails operations at random, and records what breaks a rule of the queue </summary>
    private sealed class RandomDriver(int seed)
    {
        private readonly Lock _lock = new();
        private readonly Random _random = new(seed);
        private int _last = -1;
        private int _requests;
        private int _notOnTheirWay;

        public List<string> Errors { get; } = [];

        public bool IsReleased { get; set; }

        public async Task<int> RunAsync(int id, GattRequest request)
        {
            int behaviour = Enter(id, isRequest: true);
            var isSent = false;
            try
            {
                if (behaviour == 0)
                    throw new IOException("Refused at once");
                if (behaviour <= 2)
                    await Task.Yield();
                if (behaviour == 1)
                    throw new IOException("Refused later");
                if (behaviour == 3)
                    await Task.Delay(TimeSpan.FromMilliseconds(1), request.HandOffToken).ConfigureAwait(false);
                isSent = true;
                OnItsWay();
                request.OnTransactionSent();
                if (behaviour != 4)
                    await Task.Yield();
                request.OnTransactionAnswered();
                if (behaviour != 5)
                    return id;
                // Another transaction does not give the send order up again
                request.OnTransactionSent();
                await Task.Yield();
                request.OnTransactionAnswered();
                throw new IOException("Failed after it was sent");
            }
            finally
            {
                if (!isSent)
                    OnItsWay();
                lock (_lock)
                    _requests--;
            }
        }

        public ValueTask WriteAsync(int id, CancellationToken cancellationToken)
        {
            int behaviour = Enter(id, isRequest: false);
            if (behaviour > 2)
                return AcceptLaterAsync(behaviour, cancellationToken);
            OnItsWay();
            return behaviour == 2 ? throw new IOException("Refused at once") : ValueTask.CompletedTask;
        }

        private async ValueTask AcceptLaterAsync(int behaviour, CancellationToken cancellationToken)
        {
            try
            {
                if (behaviour == 3)
                    await Task.Delay(TimeSpan.FromMilliseconds(1), cancellationToken).ConfigureAwait(false);
                else
                    await Task.Yield();
                if (behaviour == 4)
                    throw new IOException("Refused later");
            }
            finally
            {
                OnItsWay();
            }
        }

        private int Enter(int id, bool isRequest)
        {
            lock (_lock)
            {
                if (IsReleased)
                    Errors.Add($"{id} came after the driver was released");
                if (id < _last)
                    Errors.Add($"{id} came after {_last}");
                if (_notOnTheirWay > 0)
                    Errors.Add($"{id} came before the one ahead was on its way");
                if (isRequest && _requests > 0)
                    Errors.Add($"{id} came while a request ran");
                _last = id;
                _notOnTheirWay++;
                if (isRequest)
                    _requests++;
                return _random.Next(6);
            }
        }

        private void OnItsWay()
        {
            lock (_lock)
                _notOnTheirWay--;
        }
    }
}
