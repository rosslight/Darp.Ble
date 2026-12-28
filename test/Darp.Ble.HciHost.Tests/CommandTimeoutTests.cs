using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> How long a command waits for its answer </summary>
public sealed class CommandTimeoutTests : IAsyncDisposable
{
    private const HciOpCode Address = HciOpCode.HCI_LE_Set_Random_Address;
    private const string Answer = "01052000";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Allowance = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(1);

    private readonly HandTimeProvider _time = new();
    private readonly FakeController _controller = new();
    private readonly HciSession _session;
    private readonly CommandChannel _commands;

    public CommandTimeoutTests()
    {
        _session = new HciSession(EndCommands);
        _commands = new CommandChannel(_controller, _time, Timeout, _session);
        _controller.Hold(Address);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private void EndCommands(Exception failure) => _commands.End(failure);

    private async Task<Task<CommandOutcome>> SendAsync()
    {
        Task<CommandOutcome> sent = SendAsync(_commands);
        await _controller.WaitForCommandAsync(Address);
        return sent;
    }

    private static Task<CommandOutcome> SendAsync(CommandChannel commands) =>
        commands.SendAsync(
            new HciCommandPacket<HciLeSetRandomAddressCommand>(new HciLeSetRandomAddressCommand(1)),
            link: null,
            read: null,
            onAnswered: null,
            log: _ => { },
            Token
        );

    [Fact]
    public async Task WithoutAPause_ItIsExactlyTheTimeout()
    {
        Task<CommandOutcome> sent = await SendAsync();
        _time.DueIn.ShouldBe(Timeout);

        _time.WakeAt(Timeout);

        (await sent.WithWatchdog()).Cause.ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task TheTimeUntilTheTransportTookTheCommand_DoesNotCount()
    {
        _controller.Answer(Address, _ =>
        {
            _time.Pass(Timeout / 2);
            return [];
        });
        Task<CommandOutcome> sent = await SendAsync();

        _time.Pass(Timeout - Moment);
        _time.Wake();
        _time.DueIn.ShouldBe(Moment);
        AnswerCommand();

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
    }

    [Fact]
    public async Task AnAnswerThatIsFasterThanTheTransport_LeavesNoTimeRunning()
    {
        _controller.Answer(Address, _ =>
        {
            AnswerCommand();
            return [];
        });

        Task<CommandOutcome> sent = await SendAsync();

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
        _time.DueIn.ShouldBe(System.Threading.Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public async Task ACommandAfterTheDisposal_LeavesTheTimerAlone()
    {
        _session.Fail(new IOException("gone"));
        _session.Settle();
        _commands.Dispose();
        _time.StartRecording();

        (await SendAsync(_commands).WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);

        _time.Changes.ShouldBe(0);
    }

    [Fact]
    public async Task ATimerThatWakesEarly_WaitsForTheRest()
    {
        Task<CommandOutcome> sent = await SendAsync();

        _time.WakeAt(Timeout - TimeSpan.FromMilliseconds(20));
        _time.DueIn.ShouldBe(TimeSpan.FromMilliseconds(20));
        // Less than a timer can count
        _time.WakeAt(Timeout - TimeSpan.FromMicroseconds(300));
        _time.DueIn.ShouldBe(TimeSpan.FromMilliseconds(1));
        _session.Failure.ShouldBeNull();
        _time.WakeAt(Timeout);

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task ATimerThatWakesLate_LeavesTimeForTheAnswer_Once()
    {
        Task<CommandOutcome> sent = await SendAsync();
        TimeSpan late = TimeSpan.FromMinutes(10);

        _time.WakeAt(late);
        _time.DueIn.ShouldBe(Allowance);
        _session.Failure.ShouldBeNull();
        // Late again, which allows nothing more
        _time.WakeAt(late + TimeSpan.FromMinutes(10));

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task APacketInHandAtTheDeadline_LeavesTimeForTheAnswer_Once()
    {
        Task<CommandOutcome> sent = await SendAsync();
        _session.TryStartReceiving().ShouldBeTrue();

        _time.WakeAt(Timeout);
        _time.DueIn.ShouldBe(Allowance);
        _session.StopReceiving();
        _session.TryStartReceiving().ShouldBeTrue();
        _time.WakeAt(Timeout + Allowance);
        _session.Failure.ShouldBeOfType<TimeoutException>();
        // The end waits for the packet
        sent.IsCompleted.ShouldBeFalse();
        _session.StopReceiving();

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
    }

    [Fact]
    public async Task AnAnswerWithinTheAllowance_Counts_AndTheNextCommandHasItsOwn()
    {
        Task<CommandOutcome> sent = await SendAsync();
        _time.WakeAt(Timeout + TimeSpan.FromSeconds(1));
        _time.Pass(Allowance - Moment);
        AnswerCommand();
        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
        _time.DueIn.ShouldBe(System.Threading.Timeout.InfiniteTimeSpan);

        _controller.StartRecording();
        Task<CommandOutcome> next = await SendAsync();
        _time.DueIn.ShouldBe(Timeout);
        _time.Pass(Timeout + TimeSpan.FromSeconds(1));
        _time.Wake();
        _time.DueIn.ShouldBe(Allowance);
        AnswerCommand();

        (await next.WithWatchdog()).Result.ShouldBe(CommandResult.Accepted);
    }

    [Fact]
    public async Task ATimeoutOfOneMillisecond_IsNotLost()
    {
        CommandChannel? channel = null;
        var session = new HciSession(failure => channel?.End(failure));
        using var commands = new CommandChannel(_controller, TimeProvider.System, Moment, session);
        channel = commands;

        Task<CommandOutcome> sent = SendAsync(commands);

        (await sent.WithWatchdog()).Cause.ShouldBeOfType<TimeoutException>();
    }

    private void AnswerCommand() =>
        _commands.OnAnswer(Address, 1, status: null, [(byte)HciCommandStatus.Success]).ShouldBeTrue();

    public async ValueTask DisposeAsync()
    {
        _commands.Dispose();
        await ((IAsyncDisposable)_controller).DisposeAsync();
    }

    /// <summary> A clock and one timer that wakes when the test says so, on time or not </summary>
    private sealed class HandTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _clock = new();
        private HandTimer? _timer;

        public TimeSpan DueIn => _timer.ShouldNotBeNull().DueIn;

        /// <summary> How often the timer was set since <see cref="StartRecording"/> </summary>
        public int Changes => _timer.ShouldNotBeNull().Changes;

        public void StartRecording() => _timer.ShouldNotBeNull().Changes = 0;

        public override long TimestampFrequency => _clock.TimestampFrequency;

        public override long GetTimestamp() => _clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new HandTimer(callback, state, dueTime);

        public void Pass(TimeSpan time) => _clock.Advance(time);

        public void Wake() => _timer.ShouldNotBeNull().Wake();

        /// <summary> Wakes the timer at this time after the start of the test </summary>
        public void WakeAt(TimeSpan time)
        {
            Pass(_clock.Start + time - _clock.GetUtcNow());
            Wake();
        }
    }

    private sealed class HandTimer(TimerCallback callback, object? state, TimeSpan dueIn) : ITimer
    {
        private readonly TimerCallback _callback = callback;
        private readonly object? _state = state;

        public TimeSpan DueIn { get; private set; } = dueIn;

        public int Changes { get; set; }

        public void Wake() => _callback(_state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueIn = dueTime;
            Changes++;
            return true;
        }

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
