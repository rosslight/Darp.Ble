namespace Darp.Ble.HciHost.Tests;

/// <summary> What the host logs when it learns that a link ended, and when it then ends the connection </summary>
public enum LinkEndLog
{
    /// <summary> The event that reports the end </summary>
    DisconnectionComplete,

    /// <summary> The event of another link on the handle, without that report </summary>
    ConnectionComplete,

    /// <summary> What the host makes of that </summary>
    LinkEndMissed,

    /// <summary> The controller's refusal to take down a link it does not know </summary>
    CommandStatus,

    /// <summary> What the host makes of that </summary>
    UnknownLink,

    /// <summary> The connection ends, whichever way the host learned of it </summary>
    ConnectionDisconnected,
}
