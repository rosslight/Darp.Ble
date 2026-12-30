using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Darp.Ble.Connections;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the logs and spans of the HCI layer hold, and what they leave out </summary>
public sealed class HciTelemetryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> Apps filter by the events, so none may change or disappear </summary>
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
        events.Select(e => e.EventName).ShouldBeUnique();
        listed.ShouldBe(events.Select(e => $"{e.EventId} {e.EventName}"), ignoreOrder: true);
    }

    [Fact]
    public async Task AtTrace_EveryPacketIsLoggedWithItsContentAndBytes()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);

        // Encryption Change and LE Read Remote Features Complete, which the host does not know, so the log has their numbers
        await controller.PushAsync(HciMessage.EventToHost((HciEventCode)0x08, [0x00, 0x01, 0x00, 0x01]));
        await controller.PushAsync(HciMessage.LeEventToHost("0400010000000000000000"));

        ShouldHaveLogged("Host to Controller: HCI_RESET_COMMAND", "030C00").ShouldBeOfType<HciResetCommand>();
        ShouldHaveLogged("Controller to Host: HCI_COMMAND_COMPLETE_EVENT", "01030C00")
            .ShouldBeOfType<HciCommandCompleteEvent>();
        ShouldHaveLogged(
                "Controller to Host: HCI_LE_ENHANCED_CONNECTION_COMPLETE_V1_EVENT",
                Convert.ToHexString(HciAdapter.ConnectionComplete(1).PduBytes[2..])
            )
            .ShouldBeOfType<HciLeEnhancedConnectionCompleteV1Event>();
        ShouldHaveLogged("Controller to Host: 8_EVENT", "00010001").ShouldBeOfType<HciPacketEvent>();
        ShouldHaveLogged("Controller to Host: 4_EVENT", "0400010000000000000000").ShouldBeOfType<HciLeMetaEvent>();
        ShouldHaveLogged("Controller to Host: [0x001]: ATT_EXCHANGE_MTU_RSP", "034100")
            .ShouldBeOfType<AttExchangeMtuRsp>();
        // What the host sends on a link has its fields in the log one by one
        ShouldHaveLogged("Host to Controller: [0x001]: ATT_EXCHANGE_MTU_REQ", "020502");

        // The first entry with the message has the bytes; returns its packet
        object? ShouldHaveLogged(string message, string bytes)
        {
            IReadOnlyDictionary<string, object?> properties = logs
                .Entries.First(entry => string.Equals(entry.Message, message, StringComparison.Ordinal))
                .ScopeProperties;
            Convert.ToHexString(properties["PacketPayload"].ShouldBeOfType<byte[]>()).ShouldBe(bytes);
            return properties.GetValueOrDefault("@Packet");
        }
    }

    /// <summary>
    /// With addresses left out, packets are too, wherever they would be shown: many of them contain a peer's address, and so
    /// may bytes that are no packet and the exception that has them
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APeersAddress_AndTheBytesItMayBeIn_AreOnlyShownWithAddresses(bool includeAddresses)
    {
        using var logs = new RecordingLoggerFactory();
        var spans = new ConcurrentQueue<Activity>();
        // Tells the spans of this test from those of others that run at the same time
        using Activity root = new Activity("Test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Darp.Ble", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                if (span.TraceId == root.TraceId)
                    spans.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var stream = new ControllerStream { Closing = Task.FromException(new IOException("Does not close")) };
        var manager = new BleManager(
            builder =>
                builder
                    .ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
                    .AddHciHost(
                        _ => ValueTask.FromResult<Stream>(stream),
                        options => options.RandomAddress = HciAdapter.Address
                    ),
            logs
        );
        BleAdapterInfo info = (await manager.EnumerateAdaptersAsync(Token)).ShouldHaveSingleItem();
        await using BleAdapter adapter = await info.OpenAsync(Token);
        await BusyAdapter.AdvertiseAsync(adapter);
        Task scan = BusyAdapter.ScanAsync(adapter);
        await Watchdog.UntilAsync(() => logs.Entries.Any(entry => entry.EventId.Name is "ScanStarted"));

        stream.Push(HciAdapter.ConnectionComplete(1, role: HciLeConnectionRole.Peripheral));
        stream.Push(HciMessages.AttToHost(1, [(byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00]));
        // LE Data Length Change
        stream.Push(HciMessage.LeEventToHost("070100FB004808FB004808"));
        // What the host cannot use: an ACL packet that continues nothing, one with an unknown flag, a signalling frame
        // shorter than its header says, and at last an advertising report of the peer behind a byte too many. All have its address
        stream.Push(HciMessage.AclToHost(Convert.FromHexString("01100600665544332211")));
        stream.Push(HciMessage.AclToHost(Convert.FromHexString("01300600665544332211")));
        stream.Push(HciMessage.AclToHost(Convert.FromHexString("01200A0006000500665544332211")));
        stream.Push(
            Convert.FromHexString("FF043E220D011000016655443322110100FF7FB40000FF0000000000000807FF4C00ABCD9137")
        );
        await Should.ThrowAsync<BleException>(scan.WithWatchdog());
        BleException? loss = await adapter.Closed.WithWatchdog();

        // Dropped frame, unknown flag, malformed signalling, data length, the loss, the unknown packet and the failed close
        int[] events = [2010, 2011, 2013, 2091, 2107, 2001, 2003, 2014];
        await Watchdog.UntilAsync(() => events.All(id => logs.Entries.Any(entry => entry.EventId.Id == id)));
        Texts(logs.Entries).Any(IsRevealing).ShouldBe(includeAddresses);
        spans.SelectMany(Texts).Any(IsRevealing).ShouldBe(includeAddresses);
        logs.Entries.Where(entry => entry.EventId.Id is 2010 or 2011 or 2013 or 2091)
            .ShouldAllBe(entry => entry.Message.Contains("<hidden>", StringComparison.Ordinal) != includeAddresses);
        logs.Entries.Any(entry => entry.ScopeProperties.ContainsKey("PacketPayload")).ShouldBe(includeAddresses);
        logs.Entries.Any(entry => entry.Exception is not null).ShouldBe(includeAddresses);
        spans.Any(span => span.Events.Any()).ShouldBe(includeAddresses);
        // The fields and bytes of requests and responses
        spans
            .SelectMany(span => span.TagObjects)
            .Any(tag =>
                tag.Key.StartsWith("Request.", StringComparison.Ordinal) && tag.Key is not "Request.OpCode"
                || tag.Key.StartsWith("Response.", StringComparison.Ordinal) && tag.Key is not "Response.Status"
            )
            .ShouldBe(includeAddresses);
        // The adapter's own address is no peer's
        spans.ShouldContain(span => Equals(span.GetTagItem("DeviceAddress"), "E0C5AA968B6E"));
        // The app gets the cause either way
        loss.ShouldNotBeNull().GetBaseException().ShouldBeOfType<InvalidH4PacketTypeException>();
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

    private static IEnumerable<string> Texts(IEnumerable<RecordingLoggerFactory.Entry> entries) =>
        entries.SelectMany(entry =>
            (IEnumerable<string>)[entry.Message, $"{entry.Exception}", .. entry.ScopeProperties.Values.Select(Text)]
        );

    private static IEnumerable<string> Texts(Activity span) =>
        [
            $"{span.StatusDescription}",
            .. span.TagObjects.Select(tag => Text(tag.Value)),
            .. span.Events.SelectMany(e => e.Tags).Select(tag => Text(tag.Value)),
        ];

    private static string Text(object? value) => value is byte[] bytes ? Convert.ToHexString(bytes) : $"{value}";

    /// <summary> Whether the text has the address of <see cref="HciAdapter.Peer"/>, as an app, a packet or a number shows it </summary>
    private static bool IsRevealing(string text)
    {
        string[] forms = ["11:22:33:44:55:66", "112233445566", "665544332211", $"{HciAdapter.Peer.Value.ToUInt64()}"];
        return forms.Any(form => text.Contains(form, StringComparison.OrdinalIgnoreCase));
    }
}
