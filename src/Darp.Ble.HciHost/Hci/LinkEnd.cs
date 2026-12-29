using Darp.Ble.Hci.Payload;

namespace Darp.Ble.Hci;

/// <summary> Why a link ended </summary>
/// <param name="Reason"> What the controller reported; null when the session ended and the link with it </param>
/// <param name="Failure"> Why the session ended </param>
/// <param name="IsStalled"> Whether this host took it down because it blocked other links </param>
internal sealed record LinkEnd(HciCommandStatus? Reason, Exception? Failure = null, bool IsStalled = false);
