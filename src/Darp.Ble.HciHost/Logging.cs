using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost;

internal static partial class Logging
{
    [LoggerMessage(
        EventId = 2104,
        EventName = "AttemptNotTakenBack",
        Level = LogLevel.Warning,
        Message = "An attempt to connect failed and could not be taken back; the controller may go on with it"
    )]
    public static partial void LogAttemptNotTakenBack(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2110,
        EventName = "AdvertisingSetCleanupFailed",
        Level = LogLevel.Warning,
        Message = "Advertising set {AdvertisingHandle} could not be created, and removing it from the controller failed too"
    )]
    public static partial void LogAdvertisingSetCleanupFailed(
        this ILogger logger,
        byte advertisingHandle,
        Exception exception
    );

    [LoggerMessage(
        EventId = 2111,
        EventName = "ControllerCleanupFailed",
        Level = LogLevel.Warning,
        Message = "HCI controller {ControllerName} could not be set up, and closing its transport failed too"
    )]
    public static partial void LogControllerCleanupFailed(
        this ILogger logger,
        string? controllerName,
        Exception exception
    );

    [LoggerMessage(
        EventId = 2120,
        EventName = "StalledLink",
        Level = LogLevel.Warning,
        Message = "The link 0x{ConnectionHandle:X3} accepts no data while another link waits for its buffers in the controller; taking it down"
    )]
    public static partial void LogStalledLink(this ILogger logger, ushort connectionHandle);

    [LoggerMessage(
        EventId = 2121,
        EventName = "StalledLinkStaysUp",
        Level = LogLevel.Warning,
        Message = "The stalled link 0x{ConnectionHandle:X3} could not be taken down and still holds buffers in the controller"
    )]
    public static partial void LogStalledLinkStaysUp(this ILogger logger, ushort connectionHandle, Exception exception);
}
