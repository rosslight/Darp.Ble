using System.Globalization;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Testing;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// A log event of the HCI backend for one case, e.g. for one link: the event's id, which docs/telemetry.md lists, and the
/// fields that tell the case. Not the wording of the message, which may change
/// </summary>
internal sealed record LogPoint(int EventId, params IReadOnlyList<(string Name, object Value)> Fields)
{
    /// <summary> The host is about to send a command </summary>
    public static LogPoint Command(HciOpCode opCode) => Packet("Host", $"{opCode}_COMMAND");

    /// <summary> The host got an event </summary>
    public static LogPoint Event(HciEventCode eventCode) => Packet("Controller", $"{eventCode}_EVENT");

    /// <inheritdoc cref="Event(HciEventCode)"/>
    public static LogPoint Event(HciLeMetaSubEventType eventCode) => Packet("Controller", $"{eventCode}_EVENT");

    /// <summary> The host is about to queue an ATT PDU for a link </summary>
    public static LogPoint Att(ushort handle, AttOpCode opCode) =>
        new(2007, ("Source", "Host"), ("ConnectionHandle", handle), ("PacketName", $"{opCode}".ToUpperInvariant()));

    /// <summary> The owner of a link learns that it is down </summary>
    public static LogPoint ConnectionDisconnected(ushort handle) => Link(2090, handle);

    /// <summary> Data without a link is dropped </summary>
    public static LogPoint AclPacketWithoutConnection(ushort handle) => Link(2092, handle);

    /// <summary> Data that came before its link is kept </summary>
    public static LogPoint AclPacketBeforeConnection(ushort handle) => Link(2094, handle);

    /// <summary> No attempt to connect waits for a link that came up </summary>
    public static LogPoint UnownedLink(ushort handle) => Link(2101, handle);

    /// <summary> Such a link could not be taken down </summary>
    public static LogPoint UnownedLinkStaysUp(ushort handle) => Link(2102, handle);

    /// <summary> The controller answered a command after it had timed out </summary>
    public static LogPoint LateCommandAnswer(HciOpCode opCode) => new(2103, ("OpCode", opCode));

    /// <summary> The controller refused to take a link down that it does not know </summary>
    public static LogPoint UnknownLink(ushort handle) => Link(2105, handle);

    /// <summary> The controller gave the handle of a link to a new one without reporting the end of the first </summary>
    public static LogPoint LinkEndMissed(ushort handle) => Link(2106, handle);

    /// <summary> A link accepts no data and is taken down </summary>
    public static LogPoint StalledLink(ushort handle) => Link(2120, handle);

    /// <summary> A stalled link could not be taken down </summary>
    public static LogPoint StalledLinkStaysUp(ushort handle) => Link(2121, handle);

    /// <summary> One of the events the host logs on the way when a link ends </summary>
    public static LogPoint LinkEnd(LinkEndLog log, ushort handle) =>
        log switch
        {
            LinkEndLog.DisconnectionComplete => Event(HciEventCode.HCI_Disconnection_Complete),
            LinkEndLog.ConnectionComplete => Event(HciLeMetaSubEventType.HCI_LE_Enhanced_Connection_Complete_V1),
            LinkEndLog.LinkEndMissed => LinkEndMissed(handle),
            LinkEndLog.CommandStatus => Event(HciEventCode.HCI_Command_Status),
            LinkEndLog.UnknownLink => UnknownLink(handle),
            LinkEndLog.ConnectionDisconnected => ConnectionDisconnected(handle),
            _ => throw new ArgumentOutOfRangeException(nameof(log), log, message: null),
        };

    /// <summary> Whether the entry is this event for this case </summary>
    public bool Matches(RecordingLoggerFactory.Entry entry) =>
        entry.EventId.Id == EventId
        && Fields.All(field =>
            entry.Fields.Any(logged =>
                string.Equals(logged.Key, field.Name, StringComparison.Ordinal) && Equals(logged.Value, field.Value)
            )
        );

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{EventId} ({string.Join(", ", Fields.Select(field => $"{field.Name} = {field.Value}"))})"
        );

    private static LogPoint Packet(string source, string name) =>
        new(2005, ("Source", source), ("PacketName", name.ToUpperInvariant()));

    private static LogPoint Link(int eventId, ushort handle) => new(eventId, ("ConnectionHandle", handle));
}
