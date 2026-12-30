using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.Testing;

/// <summary> The log events listed in docs/telemetry.md. Apps filter by them, so none may change or disappear unnoticed </summary>
internal static class LogCatalog
{
    /// <summary> Compares the events of an assembly with the listed ones whose ids are in its range of a thousand </summary>
    public static void ShouldListTheEventsOf(Type typeOfAssembly, int thousands)
    {
        LoggerMessageAttribute[] events =
        [
            .. typeOfAssembly
                .Assembly.GetTypes()
                .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Select(method => method.GetCustomAttribute<LoggerMessageAttribute>())
                .OfType<LoggerMessageAttribute>(),
        ];
        // Any row in the range, however it is written, so an odd one does not go unnoticed
        string[] listed =
        [
            .. File.ReadLines(Find())
                .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
                .Where(cells =>
                    cells.Length > 2
                    && int.TryParse(cells[1], CultureInfo.InvariantCulture, out int id)
                    && id / 1000 == thousands
                )
                .Select(cells => $"{cells[1]} {cells[2]}"),
        ];

        events.ShouldNotBeEmpty();
        events.Select(e => e.EventId).ShouldBeUnique();
        events.Select(e => e.EventName).ShouldBeUnique();
        listed.ShouldBe(events.Select(e => $"{e.EventId} {e.EventName}"), ignoreOrder: true);
    }

    private static string Find()
    {
        for (
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            directory is not null;
            directory = directory.Parent
        )
        {
            string candidate = Path.Combine(directory.FullName, "docs", "telemetry.md");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException("docs/telemetry.md not found above the test binaries");
    }
}
