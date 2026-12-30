using Darp.BinaryObjects;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Transport;

namespace Darp.Ble.Hci.Host;

/// <summary>
/// The way of every command to the controller and of its answer back. Owns the turn, the room the controller reported and
/// the one command that waits for its answer
/// </summary>
/// <remarks>
/// The controller owes an answer to the command it got, and room for the next one. When either is late, the host does not
/// know any more what the controller does, so the session ends
/// </remarks>
internal sealed class CommandChannel : IDisposable
{
    // How late the timer may wake before the host counts as having stood still
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(100);

    // What the read loop gets once to hand over an answer that may have arrived
    private static readonly TimeSpan Allowance = TimeSpan.FromMilliseconds(500);

    private readonly ITransportLayer _transport;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private readonly HciSession _session;
    private readonly ITimer _timer;

    // Commands go one at a time. Without its wait handle the semaphore holds nothing to dispose
#pragma warning disable CA2213
    private readonly SemaphoreSlim _turn = new(1, 1);
#pragma warning restore CA2213

    // The fields below change under the lock of the session

    // Whether the controller has room for a command; there is room for one after a reset (Core Vol 4 Part E 4.4)
    private bool _hasRoom = true;

    // Completes with the next report of room
    private TaskCompletionSource _roomReported = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The command that is with the transport or the controller
    private PendingCommand? _pending;

    // Whether the controller owes an answer or room, since when, and how long it has for it
    private bool _isOwed;
    private long _owedSince;
    private TimeSpan _limit;
    private bool _hadAllowance;

    public CommandChannel(ITransportLayer transport, TimeProvider timeProvider, TimeSpan timeout, HciSession session)
    {
        _transport = transport;
        _timeProvider = timeProvider;
        _timeout = timeout;
        _session = session;
        _timer = timeProvider.CreateTimer(
            static state => (state as CommandChannel)?.OnTimer(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
    }

    /// <summary> Whether a command would go at once </summary>
    public bool IsFree
    {
        get
        {
            lock (_session.Lock)
                return _turn.CurrentCount > 0 && _hasRoom;
        }
    }

    /// <summary> Sends a command once it is its turn, and waits for the answer </summary>
    /// <param name="packet"> The command </param>
    /// <param name="link"> The link the command is for; it is not sent once that is down, as the handle may belong to another one </param>
    /// <param name="read"> Reads the parameters of a Command Complete; null for a command that is answered with a Command Status </param>
    /// <param name="onAnswered">
    /// Called with the answer on the read loop, before anything the controller sent after it is handled. Not called for a
    /// command without an answer. Must not block
    /// </param>
    /// <param name="log"> Called when it is the command's turn; may throw, and the command is not sent then </param>
    /// <param name="cancellationToken"> Withdraws the command until it is sent; afterwards its outcome is told whatever the caller does </param>
    public async Task<CommandOutcome> SendAsync<TCommand>(
        HciCommandPacket<TCommand> packet,
        AclConnection? link,
        ReadAnswer? read,
        Action<CommandOutcome>? onAnswered,
        Action<HciCommandPacket<TCommand>> log,
        CancellationToken cancellationToken
    )
        where TCommand : IHciCommand
    {
        var command = new PendingCommand(TCommand.OpCode, read, onAnswered);
        try
        {
            await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CommandOutcome(TCommand.OpCode, CommandResult.Cancelled);
        }
        try
        {
            // The app's logger may throw. It runs while only the turn is taken, which goes back below
            log(packet);
            while (true)
            {
                if (TryTakeRoom(command, link, cancellationToken, out Task? room) is { } withdrawn)
                    return withdrawn;
                if (room is null)
                    return await HandOverAsync(packet, command).ConfigureAwait(false);
                // How the wait ended does not matter: the next look finds the room or the cancellation
                await room.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary> Takes the room for a command, unless it is not to be sent any more </summary>
    /// <param name="command"> The command </param>
    /// <param name="link"> The link it is for </param>
    /// <param name="cancellationToken"> The token of the caller </param>
    /// <param name="room"> Completes with the next report when there is no room; null when the command has it </param>
    /// <returns> Why the command is not sent; null when it goes or has to wait </returns>
    private CommandOutcome? TryTakeRoom(
        PendingCommand command,
        AclConnection? link,
        CancellationToken cancellationToken,
        out Task? room
    )
    {
        room = null;
        lock (_session.Lock)
        {
            CommandOutcome? withdrawn = null;
            if (_session.Failure is { } failure)
                withdrawn = command.End(CommandResult.SessionOver, failure);
            else if (cancellationToken.IsCancellationRequested)
                withdrawn = command.End(CommandResult.Cancelled);
            else if (link is { IsDown: true })
                withdrawn = command.End(CommandResult.LinkDown);
            if (withdrawn is not null)
            {
                Settle();
                return withdrawn;
            }
            // The reset always goes: until then, whatever reports the room is of an earlier session
            if (!_hasRoom && command.OpCode is not HciOpCode.HCI_Reset)
            {
                // The time for the room runs from the first look on
                if (!_isOwed)
                    Owe();
                room = _roomReported.Task;
                return null;
            }
            // Before the transport gets the command, so an answer that is faster than this thread finds it
            _hasRoom = false;
            _pending = command;
            return null;
        }
    }

    /// <summary> Hands the command over. A transport that does not take a packet has failed, so nothing has to be put back </summary>
    /// <remarks>
    /// The commands of this host fit their encoded size, whatever an app passes. One that does not is a defect, and ends the
    /// session too. With trace logging on, its log fails first: then it is not handed over, and the session goes on
    /// </remarks>
    private async Task<CommandOutcome> HandOverAsync<TCommand>(
        HciCommandPacket<TCommand> packet,
        PendingCommand command
    )
        where TCommand : IHciCommand
    {
        try
        {
            _transport.Enqueue(packet);
            // The controller owes the answer from here on, unless it came already or the session is over
            lock (_session.Lock)
            {
                if (_pending == command && _session.Failure is null)
                    Owe();
            }
        }
        catch (Exception e)
        {
            _session.Fail(e);
            _session.Settle();
        }
        return await command.Answered.ConfigureAwait(false);
    }

    /// <summary> The controller answered a command or reported its room; called on the read loop </summary>
    /// <param name="opCode"> The command it answers; 0x0000 for none </param>
    /// <param name="numberOfPackets"> How many commands the controller has room for </param>
    /// <param name="status"> The status of a Command Status; null for a Command Complete </param>
    /// <param name="parameters"> The return parameters of a Command Complete </param>
    /// <returns> Whether a command waited for it </returns>
    public bool OnAnswer(
        HciOpCode opCode,
        byte numberOfPackets,
        HciCommandStatus? status,
        ReadOnlySpan<byte> parameters
    )
    {
        PendingCommand? answered = null;
        CommandOutcome outcome = default;
        bool isExpected;
        lock (_session.Lock)
        {
            isExpected = _pending?.OpCode == opCode;
            if (_pending is { } pending && isExpected)
            {
                if (!pending.TryRead(status, parameters, out CommandOutcome? read))
                {
                    _session.Fail(new HciException($"The controller's answer to {opCode} could not be read"));
                    return true;
                }
                // Null: accepted with a Command Status, but its Command Complete is still to come
                if (read is not null)
                {
                    outcome = read.Value;
                    answered = pending;
                    _pending = null;
                    Settle();
                }
            }
            _hasRoom = numberOfPackets > 0;
            // The command that waited for it goes on with a timeout of its own
            if (_hasRoom && _pending is null)
                Settle();
            _roomReported.TrySetResult();
            _roomReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        answered?.Answer(outcome);
        return isExpected;
    }

    /// <summary> The session is over: what was sent stays unanswered, and what waits is not sent </summary>
    public void End(Exception failure)
    {
        PendingCommand? unanswered;
        lock (_session.Lock)
        {
            unanswered = _pending;
            _pending = null;
            Settle();
            _roomReported.TrySetResult();
        }
        unanswered?.EndUnanswered(failure);
    }

    private void Owe()
    {
        _isOwed = true;
        _owedSince = _timeProvider.GetTimestamp();
        _limit = _timeout;
        _hadAllowance = false;
        WakeAfter(_timeout);
    }

    private void Settle()
    {
        if (!_isOwed)
            return;
        _isOwed = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // Timers count whole milliseconds and drop the rest
    private void WakeAfter(TimeSpan time) =>
        _timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(time.TotalMilliseconds)), Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Ends the session once the time is up. When the host stood still or a packet is in hand, the answer may be there
    /// unread: the read loop then gets a short time to hand it over, once and as a best effort
    /// </summary>
    private void OnTimer()
    {
        lock (_session.Lock)
        {
            if (!_isOwed)
                return;
            TimeSpan elapsed = _timeProvider.GetElapsedTime(_owedSince);
            // Timers may wake early, and this one may have been set for an earlier command
            if (elapsed < _limit)
            {
                WakeAfter(_limit - elapsed);
                return;
            }
            if (!_hadAllowance && (elapsed - _limit > MaxDelay || _session.IsReceiving))
            {
                _hadAllowance = true;
                _limit = elapsed + Allowance;
                WakeAfter(Allowance);
                return;
            }
            string late = _pending is { } pending ? $"did not answer {pending.OpCode}" : "has no room for a command";
            _session.Fail(new TimeoutException($"The controller {late} in time (timeout {_timeout})"));
        }
        // Not on the timer: the owners and the app's logger run there
        _ = Task.Run(_session.Settle);
    }

    public void Dispose() => _timer.Dispose();
}

/// <summary> Reads the parameters of a Command Complete the controller accepted </summary>
/// <returns> Whether they could be read </returns>
internal delegate bool ReadAnswer(ReadOnlySpan<byte> parameters);

/// <summary> A command from the moment it takes the controller's room until its answer </summary>
internal sealed class PendingCommand(HciOpCode opCode, ReadAnswer? read, Action<CommandOutcome>? onAnswered)
{
    private readonly ReadAnswer? _read = read;
    private readonly Action<CommandOutcome>? _onAnswered = onAnswered;
    private readonly TaskCompletionSource<CommandOutcome> _answered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public HciOpCode OpCode { get; } = opCode;

    public Task<CommandOutcome> Answered => _answered.Task;

    public CommandOutcome End(CommandResult result, Exception? cause = null) => new(OpCode, result, Cause: cause);

    /// <summary> Whichever event refuses a command, it is refused: some controllers use the other one, and a refusal may carry the status alone </summary>
    /// <returns> Whether the answer could be read </returns>
    public bool TryRead(HciCommandStatus? status, ReadOnlySpan<byte> parameters, out CommandOutcome? outcome)
    {
        outcome = null;
        bool isComplete = status is null;
        HciCommandStatus? told = status ?? (parameters is [var first, ..] ? (HciCommandStatus)first : null);
        if (told is HciCommandStatus.Success && _read is not null)
        {
            if (!isComplete)
                return true;
            if (!_read(parameters))
                return false;
        }
        if (told is not { } answer)
            return false;
        CommandResult result = answer is HciCommandStatus.Success ? CommandResult.Accepted : CommandResult.Refused;
        outcome = new CommandOutcome(OpCode, result, answer);
        return true;
    }

    /// <summary> Lets the owner of the command act on the answer first, in the order of the read loop, then its caller </summary>
    public void Answer(CommandOutcome outcome)
    {
        try
        {
            _onAnswered?.Invoke(outcome);
        }
        finally
        {
            // The controller answered, whatever its owner makes of it
            _answered.TrySetResult(outcome);
        }
    }

    public void EndUnanswered(Exception failure) => _answered.TrySetResult(End(CommandResult.Unanswered, failure));
}
