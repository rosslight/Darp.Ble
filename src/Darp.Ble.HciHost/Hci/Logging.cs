using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.L2Cap;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci;

using HciHost = Darp.Ble.Hci.Host.HciHost;

[SuppressMessage("ReSharper", "ExplicitCallerInfoArgument")]
internal static partial class Logging
{
    private static readonly ActivitySource HciActivity = new(HciLoggingStrings.ActivityName);
    private static readonly ActivitySource HciTracingActivity = new(HciLoggingStrings.TracingActivityName);

    public static Activity? StartInitializeHciHostActivity()
    {
        return HciActivity.StartActivity("Initialize HciHost");
    }

    public static Activity? StartCommandResponseActivity<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TCommand
    >(TCommand command, ulong deviceAddress, HciSettings settings)
        where TCommand : IHciCommand
    {
        Activity? activity = HciActivity.StartActivity("Query command {Name}");
        if (activity is null)
            return activity;

        string commandName = TCommand.OpCode.ToString().ToUpperInvariant();
        activity.SetTag("Name", commandName);
        activity.SetTag("DeviceAddress", $"{deviceAddress:X12}");

        activity.SetDeconstructedTags("Request", command, settings);
        activity.SetTag("Request.OpCode", $"{commandName}_COMMAND");
        return activity;
    }

    public static Activity? StartEnqueueCommandActivity(HciOpCode commandOpCode, ulong deviceAddress)
    {
        Activity? activity = HciTracingActivity.StartActivity("Enqueue command {Name}");
        activity?.SetTag("Name", commandOpCode.ToString().ToUpperInvariant());
        activity?.SetTag("DeviceAddress", $"{deviceAddress:X12}");
        return activity;
    }

    /// <summary> Marks the span as failed, with the exception if the settings allow it </summary>
    public static void SetFailure(this Activity activity, Exception exception, HciSettings settings)
    {
        if (settings.IncludeAddresses)
            activity.AddException(exception);
        activity.SetStatus(ActivityStatusCode.Error, settings.Describe(exception));
    }

    [LoggerMessage(
        EventId = 2000,
        EventName = "H4TransportDisconnected",
        Level = LogLevel.Trace,
        Message = "H4Transport: {Direction} disconnected"
    )]
    public static partial void LogH4TransportDisconnected(this ILogger logger, string direction);

    [LoggerMessage(
        EventId = 2001,
        EventName = "H4TransportWithError",
        Level = LogLevel.Critical,
        Message = "H4Transport: {Direction} died due to exception {Message}. This error is not recoverable!"
    )]
    public static partial void LogH4TransportWithError(
        this ILogger logger,
        Exception? ex,
        string direction,
        string message
    );

    [LoggerMessage(
        EventId = 2002,
        EventName = "PacketSendingErrorEncoding",
        Level = LogLevel.Warning,
        Message = "H4Transport: Could not send packet {@Packet} due to error while encoding"
    )]
    public static partial void LogPacketSendingErrorEncoding(this ILogger logger, object packet);

    [LoggerMessage(
        EventId = 2003,
        EventName = "PacketReceivingUnknownPacket",
        Level = LogLevel.Critical,
        Message = "H4Transport: Received unknown hci packet of type 0x{Type:X2}. Remaining buffer: {Remaining}. This Error is not recoverable!"
    )]
    public static partial void LogPacketReceivingUnknownPacket(this ILogger logger, byte type, object remaining);

    [LoggerMessage(
        EventId = 2004,
        EventName = "H4TransportDisposed",
        Level = LogLevel.Trace,
        Message = "H4Transport: Disposed"
    )]
    public static partial void LogH4TransportDisposed(this ILogger logger);

    [LoggerMessage(
        EventId = 2014,
        EventName = "H4StreamCloseFailed",
        Level = LogLevel.Warning,
        Message = "H4Transport: Closing the stream failed"
    )]
    public static partial void LogH4StreamCloseFailed(this ILogger logger, Exception? exception);

    [LoggerMessage(
        EventId = 2005,
        EventName = "PacketTransmission",
        Level = LogLevel.Trace,
        Message = "{Source} to {Destination}: {PacketName}"
    )]
    public static partial void LogPacketTransmission(
        this ILogger logger,
        string source,
        string destination,
        string packetName
    );

    [LoggerMessage(
        EventId = 2006,
        EventName = "PacketTransmissionWarning",
        Level = LogLevel.Warning,
        Message = "{Source} to {Destination}: {PacketName} {Message}"
    )]
    public static partial void LogPacketTransmissionWarning(
        this ILogger logger,
        string source,
        string destination,
        string packetName,
        string message
    );

    [LoggerMessage(
        EventId = 2007,
        EventName = "AttPacketTransmission",
        Level = LogLevel.Trace,
        Message = "{Source} to {Destination}: [0x{ConnectionHandle:X3}]: {PacketName}"
    )]
    public static partial void LogAttPacketTransmission(
        this ILogger logger,
        string source,
        string destination,
        ushort connectionHandle,
        string packetName
    );

    [LoggerMessage(
        EventId = 2008,
        EventName = "ReceivedUnknownAttPacket",
        Level = LogLevel.Warning,
        Message = "{Source} to {Destination}: [0x{ConnectionHandle:X3}]: {OpCode}"
    )]
    public static partial void LogReceivedUnknownAttPacket(
        this ILogger logger,
        string source,
        string destination,
        ushort connectionHandle,
        AttOpCode opCode
    );

    [LoggerMessage(
        EventId = 2010,
        EventName = "L2CapFrameDropped",
        Level = LogLevel.Warning,
        Message = "Connection [0x{ConnectionHandle:X3}]: Dropped an L2CAP frame because {Reason}: {AssembledLength} bytes before packet {@Packet}"
    )]
    public static partial void LogL2CapFrameDropped(
        this ILogger logger,
        ushort connectionHandle,
        string reason,
        int assembledLength,
        object packet
    );

    [LoggerMessage(
        EventId = 2011,
        EventName = "UnsupportedPacketBoundaryFlag",
        Level = LogLevel.Warning,
        Message = "Connection [0x{ConnectionHandle:X3}]: Got unsupported packet boundary flag for packet {@Packet}"
    )]
    public static partial void LogUnsupportedPacketBoundaryFlag(
        this ILogger logger,
        ushort connectionHandle,
        object packet
    );

    [LoggerMessage(
        EventId = 2012,
        EventName = "SignalingPacketTransmission",
        Level = LogLevel.Trace,
        Message = "{Source} to {Destination}: [0x{ConnectionHandle:X3}]: {Code} with identifier {Identifier}"
    )]
    public static partial void LogSignalingPacketTransmission(
        this ILogger logger,
        string source,
        string destination,
        ushort connectionHandle,
        L2CapSignalingCode code,
        byte identifier
    );

    [LoggerMessage(
        EventId = 2013,
        EventName = "MalformedSignalingFrameDropped",
        Level = LogLevel.Warning,
        Message = "Connection [0x{ConnectionHandle:X3}]: Dropped a malformed signalling frame of {Length} bytes: {Start}"
    )]
    public static partial void LogMalformedSignalingFrameDropped(
        this ILogger logger,
        ushort connectionHandle,
        int length,
        object start
    );

    [LoggerMessage(
        EventId = 2090,
        EventName = "ConnectionDisconnected",
        Level = LogLevel.Debug,
        Message = "AclConnection: Received disconnection event for connection 0x{ConnectionHandle:X}. Reason: {Reason}"
    )]
    public static partial void LogConnectionDisconnected(
        this ILogger logger,
        ushort connectionHandle,
        HciCommandStatus reason
    );

    [LoggerMessage(
        EventId = 2091,
        EventName = "DataLengthChanged",
        Level = LogLevel.Debug,
        Message = "Connection [0x{ConnectionHandle:X3}]: Received le datachange event: {@PacketData}"
    )]
    public static partial void LogDataLengthChanged(this ILogger logger, ushort connectionHandle, object packetData);

    [LoggerMessage(
        EventId = 2092,
        EventName = "AclPacketWithoutConnection",
        Level = LogLevel.Warning,
        Message = "Received acl packet for {ConnectionHandle} without an associated connection"
    )]
    public static partial void LogAclPacketWithoutConnection(this ILogger logger, ushort connectionHandle);

    [LoggerMessage(
        EventId = 2093,
        EventName = "UnknownPacketType",
        Level = LogLevel.Warning,
        Message = "Unknown packet type {PacketType}"
    )]
    public static partial void LogUnknownPacketType(this ILogger logger, HciPacketType packetType);

    [LoggerMessage(
        EventId = 2100,
        EventName = "HardwareError",
        Level = LogLevel.Critical,
        Message = "The controller reported the hardware error 0x{HardwareCode:X2}. It lost its links and works again once the adapter is closed and opened"
    )]
    public static partial void LogHardwareError(this ILogger logger, byte hardwareCode);

    [LoggerMessage(
        EventId = 2101,
        EventName = "UnownedLink",
        Level = LogLevel.Debug,
        Message = "The link 0x{ConnectionHandle:X3} came up, but nobody waits for it; taking it down"
    )]
    public static partial void LogUnownedLink(this ILogger logger, ushort connectionHandle);

    [LoggerMessage(
        EventId = 2103,
        EventName = "UnexpectedCommandAnswer",
        Level = LogLevel.Warning,
        Message = "The controller answered {OpCode}, but no such command waits for an answer; the answer is ignored"
    )]
    public static partial void LogUnexpectedCommandAnswer(this ILogger logger, HciOpCode opCode);

    [LoggerMessage(
        EventId = 2105,
        EventName = "UnknownLink",
        Level = LogLevel.Warning,
        Message = "The controller does not know the link 0x{ConnectionHandle:X3} it should take down, and has not reported its end; the link counts as down"
    )]
    public static partial void LogUnknownLink(this ILogger logger, ushort connectionHandle);

    [LoggerMessage(
        EventId = 2106,
        EventName = "LinkEndMissed",
        Level = LogLevel.Warning,
        Message = "The controller gave the handle 0x{ConnectionHandle:X3} to a new link, but has not reported the end of the one before; that link counts as down"
    )]
    public static partial void LogLinkEndMissed(this ILogger logger, ushort connectionHandle);

    [LoggerMessage(
        EventId = 2107,
        EventName = "ControllerLost",
        Level = LogLevel.Critical,
        Message = "The controller is lost, and every connection, scan and advertising set with it. It works again once the adapter is closed and opened"
    )]
    public static partial void LogControllerLost(this ILogger logger, Exception? exception);

    [LoggerMessage(
        EventId = 2122,
        EventName = "TransportFailureNotHandled",
        Level = LogLevel.Error,
        Message = "A part of the host threw when it learned that the transport failed"
    )]
    public static partial void LogTransportFailureNotHandled(this ILogger logger, Exception? exception);

    /// <summary> Adds the packet and its bytes to the logs of the scope, if the settings allow it. Check the level first, as both are allocated </summary>
    public static IDisposable? BeginPacketScope<T>(
        this ILogger logger,
        T packet,
        byte[] payload,
        HciSettings settings
    ) =>
        settings.IncludeAddresses
            ? logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["@Packet"] = packet,
                    ["PacketPayload"] = payload,
                }
            )
            : null;

    /// <summary> Adds the bytes of a packet to the logs of the scope, unless they are off or the settings leave them out </summary>
    /// <param name="logger"> The logger </param>
    /// <param name="level"> The level of the event that is logged within the scope </param>
    /// <param name="payload"> The bytes, only copied when the level is on </param>
    /// <param name="settings"> What logs may contain </param>
    public static IDisposable? BeginPayloadScope(
        this ILogger logger,
        LogLevel level,
        ReadOnlySpan<byte> payload,
        HciSettings settings
    ) =>
        settings.IncludeAddresses && logger.IsEnabled(level)
            ? logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["PacketPayload"] = payload.ToArray() }
            )
            : null;

    public static Activity? StartHandleAttRequestActivity<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TAttPdu
    >(TAttPdu request, AclConnection connection)
        where TAttPdu : IAttPdu, IBinaryWritable
    {
        Activity? activity = HciActivity.StartActivity("Handle ATT request {Name}");
        if (activity is null)
            return activity;

        string requestName = request.OpCode.ToString().ToUpperInvariant();
        activity.SetTag("Name", requestName);
        activity.SetTag("DeviceAddress", connection.Address);
        activity.SetTag("Connection.Handle", $"{connection.ConnectionHandle:X4}");
        activity.SetTag("Connection.ServerAddress", connection.Address);
        activity.SetTag("Connection.ClientAddress", connection.Device.Settings.Shown(connection.PeerAddress));
        activity.SetTag("Connection.Role", "Server");

        activity.SetDeconstructedTags("Request", request, connection.Device.Settings);
        activity.SetTag("Request.OpCode", requestName);
        return activity;
    }
}
