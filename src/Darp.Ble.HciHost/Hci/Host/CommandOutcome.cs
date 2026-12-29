using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;

namespace Darp.Ble.Hci.Host;

/// <summary> What became of a command </summary>
internal enum CommandResult
{
    /// <summary> The controller accepted it </summary>
    Accepted,

    /// <summary> The controller refused it. What it was to replace may be gone all the same, e.g. the earlier advertising data </summary>
    Refused,

    /// <summary> Not sent: its caller cancelled it first </summary>
    Cancelled,

    /// <summary> Not sent: its link went down first </summary>
    LinkDown,

    /// <summary> Not sent: the session was over </summary>
    SessionOver,

    /// <summary> On its way when the session ended. What the controller did is unknown, and does not matter any more </summary>
    Unanswered,
}

/// <summary> What became of a command, as a value: nothing on the way to the driver's edge throws because of it </summary>
/// <param name="OpCode"> The command </param>
/// <param name="Result"> What became of it </param>
/// <param name="Status"> What the controller answered; only of a command that was accepted or refused </param>
/// <param name="Cause"> Why the session ended </param>
internal readonly record struct CommandOutcome(
    HciOpCode OpCode,
    CommandResult Result,
    HciCommandStatus Status = HciCommandStatus.Success,
    Exception? Cause = null
)
{
    /// <summary> Whether the controller accepted the command </summary>
    public bool IsAccepted => Result is CommandResult.Accepted;

    /// <summary> Whether the controller refused the command with the status </summary>
    public bool IsRefusedWith(HciCommandStatus status) => Result is CommandResult.Refused && Status == status;

    /// <summary> Whether the session was over before an answer: the controller is lost, with everything it did </summary>
    public bool IsControllerLost => Result is CommandResult.SessionOver or CommandResult.Unanswered;

    /// <summary> The failure in the terms of the HCI layer; not for a command that was accepted </summary>
    /// <param name="cancellationToken"> The token of the caller </param>
    public Exception ToException(CancellationToken cancellationToken) =>
        Result switch
        {
            CommandResult.Refused => new HciException($"The controller rejected {OpCode}: {Status}"),
            CommandResult.Cancelled => new OperationCanceledException($"{OpCode} was not sent", cancellationToken),
            CommandResult.LinkDown => new HciException($"{OpCode} was not sent, as its link is down"),
            CommandResult.SessionOver => new HciException(
                $"{OpCode} was not sent, as the HCI transport is gone",
                Cause
            ),
            // The cause is shared by everything that ended with the session, so it is not thrown itself
            CommandResult.Unanswered when Cause is TimeoutException => new TimeoutException(Cause.Message, Cause),
            CommandResult.Unanswered => new HciException($"The HCI transport failed while waiting for {OpCode}", Cause),
            _ => throw new InvalidOperationException($"{OpCode} did not fail"),
        };
}
