namespace Darp.Ble.Connections;

/// <summary> Why a connection ended </summary>
public enum DisconnectReason
{
    /// <summary> This app ended it: <c>DisconnectAsync</c>, disposing the connection or its adapter </summary>
    LocalRequest,

    /// <summary> The other device ended it </summary>
    RemoteRequest,

    /// <summary> The link was lost, or ended for a reason that does not say a device asked for it: mostly the other device stopped answering (supervision timeout), or a controller gave the link up after an error. Connecting again may work </summary>
    LinkLost,

    /// <summary> A GATT request was not answered within 30 s: by the other device, or by a hosted handler of this app </summary>
    AttTimeout,

    /// <summary> The adapter was lost: its controller did not answer a command in time or reported a hardware error, or the transport to it failed, e.g. the dongle was unplugged. Closing the adapter and opening it again sets it up anew </summary>
    TransportLost,

    /// <summary> The other device accepted no data for 10 s, or longer on a connection with long intervals or a long supervision timeout, while another connection needed the adapter's send buffers, which all connections share, so the adapter ended this one </summary>
    Stalled,
}
