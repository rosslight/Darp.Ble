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
    public static partial void LogUnownedLinkStaysUp(this ILogger logger, Exception exception, ushort connectionHandle);
}
