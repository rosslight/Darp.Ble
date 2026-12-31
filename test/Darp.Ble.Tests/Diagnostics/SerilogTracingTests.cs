using System.Collections.Concurrent;
using System.Globalization;
using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.SerilogTracing;
using Darp.Ble.Testing;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SerilogTracing;
using Shouldly;

namespace Darp.Ble.Tests.Diagnostics;

/// <summary> SerilogTracing renders the library's spans with their templates </summary>
[Collection(TelemetryCollection.Name)]
public sealed class SerilogTracingTests
{
    [Fact]
    public async Task ASpan_IsRenderedWithItsTemplate_FilledFromItsTags()
    {
        var sink = new CollectingSink();
        using Logger logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        using IDisposable listener = new ActivityListenerConfiguration()
            .Instrument.With<DarpBleActivityInstrumentor>()
            .TraceTo(logger);
        await using MockHost host = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(0x2A19, GattProperty.Read, (_, _) => ValueTask.FromResult<byte[]>([50]))
        );
        RemoteGattCharacteristic level = (await MockHost.DiscoverAsync(await host.ConnectAsync())).Single();

        await level.ReadAsync(TestContext.Current.CancellationToken);

        LogEvent read = sink.Events.Single(e =>
            string.Equals(e.MessageTemplate.Text, "Read {Uuid}", StringComparison.Ordinal)
        );
        // Serilog quotes strings unless the output template says :l, as {Message:lj} does
        read.RenderMessage(CultureInfo.InvariantCulture).ShouldBe("Read \"2A19\"");
    }

    [Theory]
    [InlineData("Darp.Ble.HciHost", true)]
    [InlineData("Darp.Bleeding", false)]
    public void TheSpansOfABackend_AreRenderedToo(string source, bool expected) =>
        new DarpBleActivityInstrumentor().ShouldSubscribeTo(source).ShouldBe(expected);

    private sealed class CollectingSink : ILogEventSink
    {
        private readonly ConcurrentQueue<LogEvent> _events = new();

        public IReadOnlyList<LogEvent> Events => [.. _events];

        public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);
    }
}
