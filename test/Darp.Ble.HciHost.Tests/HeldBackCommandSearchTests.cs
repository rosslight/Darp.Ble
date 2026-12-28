using System.Collections.Concurrent;
using Darp.BinaryObjects;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// Goes through the timings of a command that is held back because the answer to an earlier one of its kind is lost.
/// Times are in steps of 0.1 s after the start of the earlier command; the command timeout is 5 s. The clock only moves on
/// once the host has nothing left to do, so a timing always gives the same result. For that no other test may run meanwhile
/// </summary>
[Collection(nameof(RunsAlone))]
public sealed class HeldBackCommandSearchTests
{
    private const HciOpCode Lost = HciOpCode.HCI_LE_Set_Random_Address;
    private const HciOpCode Other = HciOpCode.HCI_Set_Event_Mask;
    private const int Never = -1;

    // Every unrelated command ends long before, 5 s after its start; one that does not counts as not answered
    private const int LastStep = 200;
    private static readonly int[] LostSentAt = [0, 40];
    private static readonly int[] LateAnswer = [Never, 54, 64];
    private static readonly bool[] HasLateAnswerRoom = [true, false];
    private static readonly int[] HeldBackAt = [11, 31, 51, 71];
    private static readonly int[] RoomAgainAt = [Never, 66, 96];
    private static readonly int[] OtherAnswer = [1, 33, Never];
    private static readonly int[] UnrelatedAt = [57, 67, 87];

    /// <summary>
    /// The held back command gets no answer either, only room for the next command, so just its waiting can cost the
    /// unrelated command its turn
    /// </summary>
    [Fact]
    public async Task AnUnrelatedCommand_IsAnswered_WheneverItIsWithoutTheHeldBackCommand()
    {
        List<Timing> timings =
        [
            .. from lostSentAt in LostSentAt
            from lateAnswer in LateAnswer
            from hasLateAnswerRoom in HasLateAnswerRoom
            where hasLateAnswerRoom || lateAnswer is not Never
            from heldBackAt in HeldBackAt
            from roomAgainAt in RoomAgainAt
            from otherAnswer in OtherAnswer
            from unrelatedAt in UnrelatedAt
            select new Timing(
                lostSentAt,
                lateAnswer,
                hasLateAnswerRoom,
                heldBackAt,
                roomAgainAt,
                otherAnswer,
                unrelatedAt
            ),
        ];

        HashSet<Timing> answeredAlone =
        [
            .. await AnsweredAsync(timings.Select(timing => timing with { HeldBackAt = Never }).Distinct()),
        ];
        List<Timing> compared =
        [
            .. timings.Where(timing => answeredAlone.Contains(timing with { HeldBackAt = Never })),
        ];
        compared.Count.ShouldBeGreaterThan(timings.Count / 2);

        compared.Except(await AnsweredAsync(compared)).ShouldBeEmpty();
    }

    /// <summary> Runs all timings side by side </summary>
    /// <returns> Those whose unrelated command was answered </returns>
    private static async Task<List<Timing>> AnsweredAsync(IEnumerable<Timing> timings)
    {
        List<Run> runs = [.. timings.Select(timing => new Run(timing))];
        foreach (Run run in runs)
            await run.OpenAsync();
        for (var step = 0; step < LastStep && !runs.TrueForAll(run => run.IsUnrelatedCompleted); step++)
        {
            foreach (Run run in runs)
                run.PushEvents(step);
            await SettleAsync();
            foreach (Run run in runs)
                run.SendCommands(step);
            await SettleAsync();
            foreach (Run run in runs)
                run.Advance();
            await SettleAsync();
        }
        List<Timing> answered = [.. runs.Where(run => run.IsUnrelatedAnswered).Select(run => run.Timing)];
        Task closing = Task.WhenAll(runs.Select(run => run.DisposeAsync().AsTask()));
        await Watchdog.UntilAsync(() => closing.IsCompleted, step: () => runs.ForEach(run => run.Advance()));
        await closing;
        return answered;
    }

    /// <summary>
    /// Waits until the thread pool, on which the hosts and the controllers run, has nothing left to do. Everything then
    /// waits for the test or for the clock
    /// </summary>
    private static Task SettleAsync() =>
        // On a thread of its own, which the pool does not count
        Task.Factory.StartNew(
            () =>
                SpinWait.SpinUntil(IsPoolIdle, TimeSpan.FromSeconds(30)).ShouldBeTrue("The thread pool is still busy"),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    private static bool IsPoolIdle()
    {
        // Nothing ran and nothing waited, and nothing started and ended in between
        long completed = ThreadPool.CompletedWorkItemCount;
        return !IsPoolRunning()
            && ThreadPool.PendingWorkItemCount == 0
            && !IsPoolRunning()
            && ThreadPool.CompletedWorkItemCount == completed;
    }

    private static bool IsPoolRunning()
    {
        ThreadPool.GetMaxThreads(out int max, out _);
        ThreadPool.GetAvailableThreads(out int available, out _);
        return available < max;
    }

    /// <summary> When the commands start and what the controller answers </summary>
    /// <param name="LostSentAt"> The controller has no room for the earlier command until then </param>
    /// <param name="LateAnswer"> The steps from sending the earlier command to its answer </param>
    /// <param name="HasLateAnswerRoom"> Whether that answer leaves room for another command </param>
    /// <param name="HeldBackAt"> The start of the next command of that kind </param>
    /// <param name="RoomAgainAt"> The controller reports no room at 5.6 s, and room again then </param>
    /// <param name="OtherAnswer"> The steps from sending a command of another kind, started at 5.2 s, to its answer </param>
    /// <param name="UnrelatedAt"> The start of the unrelated command, which is answered at once </param>
    private sealed record Timing(
        int LostSentAt,
        int LateAnswer,
        bool HasLateAnswerRoom,
        int HeldBackAt,
        int RoomAgainAt,
        int OtherAnswer,
        int UnrelatedAt
    );

    private sealed class Run(Timing timing) : IAsyncDisposable
    {
        private const int OtherAt = 52;
        private const int NoRoomAt = 56;
        private static readonly HciMessage Room = FakeController.CommandStatus(HciOpCode.None);
        private static readonly HciMessage NoRoom = HciMessage.CommandCompleteEventToHost("000000");

        private readonly LockingFakeTimeProvider _time = new();
        private readonly FakeController _controller = new();
        private readonly List<Task> _running = [];

        // What the controller sends later, with the step
        private readonly ConcurrentQueue<(int Step, string CommandComplete)> _later = [];
        private HciDevice? _device;
        private Task? _unrelated;
        private int _step;

        public Timing Timing { get; } = timing;
        public bool IsUnrelatedCompleted => _unrelated is { IsCompleted: true };
        public bool IsUnrelatedAnswered => _unrelated is { IsCompletedSuccessfully: true };

        public async Task OpenAsync()
        {
            _device = new HciDevice(_controller, 0, HciSettings.Default, _time, loggerFactory: null);
            await _device.Host.ResetAsync(TestContext.Current.CancellationToken);
            var isLostSent = false;
            _controller.Answer(Lost, _ =>
            {
                if (!isLostSent && Timing.LateAnswer is not Never)
                    _later.Enqueue((_step + Timing.LateAnswer, Timing.HasLateAnswerRoom ? "01052000" : "00052000"));
                isLostSent = true;
                return [Room];
            });
            _controller.Answer(Other, _ =>
            {
                if (Timing.OtherAnswer is not Never)
                    _later.Enqueue((_step + Timing.OtherAnswer, "01010C00"));
                return [];
            });
            if (Timing.LostSentAt > 0)
                await _controller.PushAsync(NoRoom);
        }

        public void PushEvents(int step)
        {
            _step = step;
            foreach ((_, string commandComplete) in _later.Where(later => later.Step == step))
                _ = _controller.PushAsync(HciMessage.CommandCompleteEventToHost(commandComplete));
            if (step == Timing.LostSentAt || step == Timing.RoomAgainAt)
                _ = _controller.PushAsync(Room);
            if (step is NoRoomAt && Timing.RoomAgainAt is not Never)
                _ = _controller.PushAsync(NoRoom);
        }

        public void SendCommands(int step)
        {
            if (_device is not { } device)
                throw new InvalidOperationException("Not opened");
            if (step is 0 || step == Timing.HeldBackAt)
                _ = Send<HciLeSetRandomAddressCommand, HciLeSetRandomAddressResult>(device);
            if (step is OtherAt)
                _ = Send<HciSetEventMaskCommand, HciSetEventMaskResult>(device);
            if (step == Timing.UnrelatedAt)
                _unrelated = Send<HciLeSetEventMaskCommand, HciLeSetEventMaskResult>(device);
        }

        public void Advance()
        {
            // What a timer lets go is sent in the next step
            _step++;
            _time.Advance(TimeSpan.FromSeconds(0.1));
        }

        public async ValueTask DisposeAsync()
        {
            if (_device is not null)
                await _device.DisposeAsync();
            await Task.WhenAll(_running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((IAsyncDisposable)_controller).DisposeAsync();
        }

        private Task Send<TCommand, TResult>(HciDevice device)
            where TCommand : unmanaged, IHciCommand
            where TResult : unmanaged, ICommandStatusResult, IBinaryReadable<TResult>
        {
            Task command = device.Host.QueryCommandCompletionAsync<TCommand, TResult>(
                TestContext.Current.CancellationToken
            );
            _running.Add(command);
            return command;
        }
    }
}
