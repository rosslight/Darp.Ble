using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Connections;

namespace Darp.Ble.Backends;

/// <summary> A link to a peer, in either role </summary>
[Experimental(Experiments.Backends)]
public interface ILinkDriver
{
    /// <summary> Ends this app's connection. No operation of the link starts any more, whether or not the link goes down </summary>
    /// <remarks>
    /// Operations that wait inside the driver end now. One that is already with the platform may end later, but it has to end:
    /// the connection of a peripheral waits for its requests, and closing the adapter waits for notifications too. The core
    /// ignores what a request returns by then. An operation that was on its way to the driver may arrive after this call.
    /// The core calls it again after it failed, when the app disconnects again or the adapter closes. It never does so while
    /// a call runs, or once the link is down. Completing it says that the link is down; the driver may report the end to its
    /// sink too. Where a platform shares the link between apps, it counts as down once this app let go of it, at the latest
    /// in the disposal that follows. After a failure the link may still go down by itself, which the driver has to report
    /// </remarks>
    /// <returns> A task that completes once the link is down; it fails when the link could not be taken down, which e.g. <see cref="ConnectedPeripheral.DisconnectAsync"/> reports to the app </returns>
    Task DisconnectAsync();
}
