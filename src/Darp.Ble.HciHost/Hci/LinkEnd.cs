using Darp.Ble.Hci.Payload;

namespace Darp.Ble.Hci;

/// <summary> Why a link ended </summary>
/// <param name="Reason"> What the controller reported; null when the session ended and the link with it </param>
/// <param name="Failure"> Why the session ended </param>
/// <param name="IsStalled"> Whether this host took it down because it blocked other links </param>
internal sealed record LinkEnd(HciCommandStatus? Reason, Exception? Failure = null, bool IsStalled = false);

/// <summary> What became of taking a link down </summary>
internal enum DisconnectResult
{
    /// <summary> The link is down </summary>
    Down,

    /// <summary> The controller could not take it down; it stays up </summary>
    Refused,

    /// <summary> The controller accepted, but did not report the end in time; the link may be up </summary>
    NotReported,
}

/// <summary> What became of taking a link down, and the status of a refusal </summary>
internal readonly record struct DisconnectOutcome(
    DisconnectResult Result,
    HciCommandStatus Status = HciCommandStatus.Success
);
