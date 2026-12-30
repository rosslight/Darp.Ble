using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost;

internal static partial class Logging
{
    [LoggerMessage(
        EventId = 2110,
        EventName = "AdvertisingSetCleanupFailed",
        Level = LogLevel.Warning,
        Message = "Advertising set {AdvertisingHandle} could not be created, and removing it from the controller failed too"
    )]
    public static partial void LogAdvertisingSetCleanupFailed(
        this ILogger logger,
        byte advertisingHandle,
        Exception? exception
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
        Exception? exception
    );

    [LoggerMessage(
        EventId = 2120,
        EventName = "StalledLink",
        Level = LogLevel.Warning,
        Message = "The link 0x{ConnectionHandle:X3} accepts no data while another link waits for its buffers in the controller; taking it down"
    )]
    public static partial void LogStalledLink(this ILogger logger, ushort connectionHandle);
}
