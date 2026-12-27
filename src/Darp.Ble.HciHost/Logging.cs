using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost;

internal static partial class Logging
{
    [LoggerMessage(
        EventId = 2101,
        EventName = "UnownedLink",
        Level = LogLevel.Debug,
        Message = "The link 0x{ConnectionHandle:X3} came up, but no attempt to connect waits for it; taking it down"
    )]
    public static partial void LogUnownedLink(this ILogger logger, ushort connectionHandle);

    [LoggerMessage(
        EventId = 2102,
        EventName = "UnownedLinkStaysUp",
        Level = LogLevel.Warning,
        Message = "The link 0x{ConnectionHandle:X3}, which no attempt to connect waits for, could not be taken down"
    )]
    public static partial void LogUnownedLinkStaysUp(this ILogger logger, ushort connectionHandle, Exception exception);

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
        EventId = 2112,
        EventName = "LeftoverAdvertisingSetStays",
        Level = LogLevel.Warning,
        Message = "Advertising set {AdvertisingHandle}, which the app is done with, could again not be removed from the controller; it may still advertise"
    )]
    public static partial void LogLeftoverAdvertisingSetStays(
        this ILogger logger,
        byte advertisingHandle,
        Exception exception
    );

    [LoggerMessage(
        EventId = 2135,
        EventName = "AdvertisingDataLost",
        Level = LogLevel.Warning,
        Message = "Advertising set {AdvertisingHandle} did not take new data, and its earlier data could not be put back; it may advertise without data"
    )]
    public static partial void LogAdvertisingDataLost(this ILogger logger, byte advertisingHandle, Exception exception);
}
