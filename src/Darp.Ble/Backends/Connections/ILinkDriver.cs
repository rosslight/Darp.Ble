using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Connections;

namespace Darp.Ble.Backends;

/// <summary> A link to a peer, in either role </summary>
[Experimental(Experiments.Backends)]
public interface ILinkDriver
{
    /// <summary> Ends this app's connection. No operation of the link starts any more </summary>
    /// <remarks>
    /// Operations that wait inside the driver end now. One that is already with the platform may end later, but it has to end:
    /// the connection of a peripheral waits for its requests, and closing the adapter waits for notifications too. The core
    /// ignores what a request returns by then. An operation that was on its way to the driver may arrive after this call.
    /// Called once, and never when the link is down already. Completing it says that the link is down; the driver may report
    /// the end to its sink too. A driver that cannot take the link down reports the loss of its adapter; when it throws, the
    /// core only logs that and counts the link as down.
    /// Where a platform shares the link between apps, it counts as down once this app let go of it, at the latest in the
    /// disposal that follows
    /// </remarks>
    /// <returns> A task that completes once the link is down </returns>
    Task DisconnectAsync();
}
