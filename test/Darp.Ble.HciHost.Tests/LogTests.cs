using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The log events of the HCI layer and its backend </summary>
public sealed class LogTests
{
    [Fact]
    public void TheLogEvents_HaveUniqueIdsAndNames_AndAreTheOnesTheCatalogLists()
    {
        LoggerMessageAttribute[] events =
        [
            .. typeof(HciHostOptions)
                .Assembly.GetTypes()
                .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Select(method => method.GetCustomAttribute<LoggerMessageAttribute>())
                .OfType<LoggerMessageAttribute>(),
        ];
        // Any row in the range, however it is written, so an odd one does not go unnoticed
        string[] listed =
        [
            .. File.ReadLines(FindCatalog())
                .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
                .Where(cells =>
                    cells.Length > 2
                    && int.TryParse(cells[1], CultureInfo.InvariantCulture, out int id)
                    && id / 1000 is 2
                )
                .Select(cells => $"{cells[1]} {cells[2]}"),
        ];

        events.ShouldNotBeEmpty();
        events.Select(e => e.EventId).ShouldBeUnique();
        events.Select(e => e.EventName).Distinct(StringComparer.Ordinal).Count().ShouldBe(events.Length);
        // Apps filter by them, so an event may not disappear
        listed.ShouldBe(events.Select(e => $"{e.EventId} {e.EventName}"), ignoreOrder: true);
    }

    private static string FindCatalog()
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
