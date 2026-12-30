using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> The log of every packet: complete at its level, and free of cost below it </summary>
public sealed class PacketLogTests
{
    private const ushort Handle = 0x0001;

    // Encryption Change and LE Read Remote Features Complete, which the host does not know, so the log has their numbers
    private static readonly HciMessage UnreadEvent = HciMessage.EventToHost(
        (HciEventCode)0x08,
        [0x00, 0x01, 0x00, 0x01]
    );
    private static readonly HciMessage UnreadLeEvent = HciMessage.LeEventToHost("0400010000000000000000");

    private static readonly string[] TagsWithoutPackets =
    [
        "Name",
        "DeviceAddress",
        "Request.OpCode",
        "Response.Status",
        "Connection.Handle",
        "Connection.ServerAddress",
        "Connection.ClientAddress",
        "Connection.Role",
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ushort _level;

    [Fact]
    public async Task AtTrace_EveryPacketIsLoggedWithItsContentAndBytes()
    {
        using var logs = new ScopeRecorder(LogLevel.Trace);
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(
            adapter,
            controller,
            Battery(controller)
        );
        HciMessage notification = Notification(79);

        await controller.PushAsync(UnreadEvent);
        await controller.PushAsync(UnreadLeEvent);
        await controller.PushAsync(notification);

        logs.ShouldHaveLogged<HciResetCommand>("Host to Controller: HCI_RESET_COMMAND", "030C00");
        logs.ShouldHaveLogged<HciCommandCompleteEvent>("Controller to Host: HCI_COMMAND_COMPLETE_EVENT", "01030C00");
        logs.ShouldHaveLogged<HciLeEnhancedConnectionCompleteV1Event>(
            "Controller to Host: HCI_LE_ENHANCED_CONNECTION_COMPLETE_V1_EVENT",
            Convert.ToHexString(HciAdapter.ConnectionComplete(Handle).PduBytes[2..])
        );
        logs.ShouldHaveLogged<HciPacketEvent>(
            "Controller to Host: 8_EVENT",
            Convert.ToHexString(UnreadEvent.PduBytes[2..])
        );
        logs.ShouldHaveLogged<HciLeMetaEvent>(
            "Controller to Host: 4_EVENT",
            Convert.ToHexString(UnreadLeEvent.PduBytes[2..])
        );
        logs.ShouldHaveLogged<AttHandleValueNtf>(
            "Controller to Host: [0x001]: ATT_HANDLE_VALUE_NTF",
            Convert.ToHexString(notification.PduBytes[8..])
        );
        // The first PDU of a connection. What the host sends on a link has its fields in the log one by one
        logs.ShouldHaveLogged("Host to Controller: [0x001]: ATT_EXCHANGE_MTU_REQ", "020502");
    }

    /// <summary> Opening a scope means that its content was built, so none may be opened for an event that is off </summary>
    [Fact]
    public async Task BelowTrace_NothingIsPreparedForThePacketLog()
    {
        using var logs = new ScopeRecorder(LogLevel.Debug);
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(
            adapter,
            controller,
            Battery(controller)
        );

        await controller.PushAsync(UnreadEvent);
        await controller.PushAsync(UnreadLeEvent);
        await controller.PushAsync(Notification(79));

        logs.OpenedScopes.ShouldBe(0);
    }

    [Theory]
    [InlineData(LogLevel.Warning, 3)]
    [InlineData(LogLevel.None, 0)]
    public async Task APacketTheHostCannotUse_IsPreparedForTheLog_OnlyWhenWarningsAreOn(LogLevel minimum, int scopes)
    {
        using var logs = new ScopeRecorder(minimum);
        await using var controller = new FakeController();
        // An event of a link before the setup is over
        controller.Answer(HciOpCode.HCI_Reset, _ =>
            [HciMessages.HciNumberOfCompletedPacketsEvent(Handle), HciMessage.CommandCompleteEventToHost("01030C00")]
        );
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(
            adapter,
            controller,
            Battery(controller)
        );

        // An unknown ATT opcode and an unknown packet type
        await controller.PushAsync(HciMessages.AttToHost(Handle, [0x3F]));
        await controller.PushAsync(HciMessage.ToHost((HciPacketType)0x7F, [0x01]));

        logs.OpenedScopes.ShouldBe(scopes);
    }

    [Fact]
    public async Task APacketTheHostCannotUse_IsLoggedWithItsBytes()
    {
        using var logs = new ScopeRecorder(LogLevel.Warning);
        await using var controller = new FakeController();
        // An event of a link before the setup is over
        HciMessage early = HciMessages.HciNumberOfCompletedPacketsEvent(Handle);
        controller.Answer(HciOpCode.HCI_Reset, _ => [early, HciMessage.CommandCompleteEventToHost("01030C00")]);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(
            adapter,
            controller,
            Battery(controller)
        );

        await controller.PushAsync(HciMessages.AttToHost(Handle, [0x3F, 0x01]));
        await controller.PushAsync(HciMessage.ToHost((HciPacketType)0x7F, [0x02]));

        logs.ShouldHaveLogged(
            "Controller to Host: HCI_NUMBER_OF_COMPLETED_PACKETS_EVENT ignored because the host was not set up yet!",
            Convert.ToHexString(early.PduBytes[2..])
        );
        logs.ShouldHaveLogged("Controller to Host: [0x001]: 63", "3F01");
        logs.ShouldHaveLogged("Unknown packet type 127", "02");
    }

    /// <summary> With addresses left out, packets are too, wherever they would be shown: many of them contain a peer's address </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APeersAddress_AndThePacketsItMayBeIn_AreOnlyShownWithAddresses(bool includeAddresses)
    {
        using var logs = new ScopeRecorder(LogLevel.Trace);
        var tags = new ConcurrentQueue<KeyValuePair<string, object?>>();
        // Tells the spans of this test from those of others that run at the same time
        using Activity root = new Activity("Test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Darp.Ble.Hci", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                if (span.TraceId != root.TraceId)
                    return;
                foreach (KeyValuePair<string, object?> tag in span.TagObjects)
                    tags.Enqueue(tag);
            },
        };
        ActivitySource.AddActivityListener(listener);
        await using var controller = new FakeController();
        var manager = new BleManager(
            builder =>
                builder
                    .ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
                    .AddHciHost(controller, options => options.RandomAddress = HciAdapter.Address),
            logs
        );
        await using BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
        using var unplug = new Unplug(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller);
        await controller.PushAsync(HciAdapter.ConnectionComplete(2, role: HciLeConnectionRole.Peripheral));

        await controller.PushAsync(HciMessages.AttToHost(2, [(byte)AttOpCode.ATT_EXCHANGE_MTU_REQ, 0x64, 0x00]));
        await controller.PushAsync(Notification(79));
        await controller.PushAsync(HciMessage.LeEventToHost("070100FB004808FB004808"));
        // What the host cannot use: an ATT opcode, a packet type, an ACL packet that continues nothing, one with an unknown
        // flag, and a signalling frame without a header
        await controller.PushAsync(HciMessages.AttToHost(Handle, [0x3F, 0x01]));
        await controller.PushAsync(HciMessage.ToHost((HciPacketType)0x7F, [0x02]));
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("01100100AA")));
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("01300100AA")));
        await controller.PushAsync(HciMessage.AclToHost(Convert.FromHexString("0120050001000500AA")));

        int[] packetEvents = [2010, 2011, 2013, 2091];
        Dictionary<int, string> shown = logs.MessagesOf(packetEvents);
        shown.Keys.ShouldBe(packetEvents, ignoreOrder: true);
        shown.Values.ShouldAllBe(message => message.EndsWith("<hidden>", StringComparison.Ordinal) != includeAddresses);
        (logs.OpenedScopes > 0).ShouldBe(includeAddresses);
        tags.Select(tag => tag.Key).Except(TagsWithoutPackets, StringComparer.Ordinal).Any().ShouldBe(includeAddresses);
        object peer = includeAddresses ? HciAdapter.Peer.Value.ToUInt64() : "<hidden>";
        tags.Where(tag => tag.Key is "Connection.ClientAddress")
            .Select(tag => tag.Value?.ToString())
            .ShouldBe([peer.ToString()]);
        // The adapter's own address is no peer's
        tags.ShouldContain(tag => tag.Key == "DeviceAddress" && Equals(tag.Value, $"{HciAdapter.Address.Value:X12}"));
    }

    /// <summary>
    /// The two packets that come most often on a link. Parsing them and delivering the value takes 152 and 64 bytes,
    /// preparing their log another 328 and 488, copying the notification out of its packet once more another 56
    /// </summary>
    [Fact]
    public async Task AReceivedPacket_AllocatesNothingForThePacketLog_WhileNobodyLogs()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await using ConnectedPeripheral connection = await HciAdapter.ConnectAsync(
            adapter,
            controller,
            Battery(controller)
        );
        RemoteGattCharacteristic level = (
            await (await connection.DiscoverServiceAsync(0x180F, Token)).DiscoverCharacteristicsAsync(Token)
        )[0];
        // Full after the first notification, so the queue does not grow within the measurement
        using NotificationStream<byte[]> stream = level.Subscribe(new QueueOptions(1, QueueFullMode.DropNewest));
        await level.EnableNotificationsAsync(Token);
        // The events for the packets sent so far are handled
        await controller.PushAsync(UnreadEvent);
        HciMessage notification = Notification(new byte[20]);
        HciMessage completedPackets = HciMessages.HciNumberOfCompletedPacketsEvent(Handle);

        MeasureAllocations(controller, notification).ShouldBeLessThan(180);
        MeasureAllocations(controller, completedPackets).ShouldBeLessThan(150);
    }

    private FakePeripheral Battery(FakeController controller) =>
        new FakePeripheral(controller, Handle).AddService(0x180F, service =>
            _level = service.AddCharacteristic(0x2A19, GattProperty.Notify, [80])
        );

    private HciMessage Notification(params byte[] value) =>
        HciMessages.AttToHost(Handle, new AttHandleValueNtf { Handle = _level, Value = value });

    /// <summary> The bytes the host allocates on the thread that reads, for one message </summary>
    private static double MeasureAllocations(FakeController controller, HciMessage message)
    {
        const int count = 1_000;
        // A Debug build of the library runs unoptimized code, which boxes where optimized code does not
        bool optimized =
            typeof(HciDevice).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled is not true;
        Assert.SkipUnless(optimized, "Allocations are measured against an optimized build of the library");
        controller.Receive(message);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
            controller.Receive(message);
        return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)count;
    }

    /// <summary> Keeps what is logged from a level on with the properties of its scopes, and counts the scopes </summary>
    private sealed class ScopeRecorder(LogLevel minimum) : ILoggerFactory, ILogger
    {
        private readonly LogLevel _minimum = minimum;
        private readonly LoggerExternalScopeProvider _scopes = new();
        private readonly List<(int Id, string Message, Dictionary<string, object?> Properties)> _entries = [];
        private int _openedScopes;

        public int OpenedScopes => Volatile.Read(ref _openedScopes);

        /// <summary> The first entry with the message has the packet and its bytes </summary>
        public void ShouldHaveLogged<TPacket>(string message, string payload) =>
            ShouldHaveLogged(message, payload)["@Packet"].ShouldBeOfType<TPacket>();

        /// <summary> The first entry with the message has the bytes </summary>
        public Dictionary<string, object?> ShouldHaveLogged(string message, string payload)
        {
            Dictionary<string, object?> properties;
            lock (_entries)
                properties = _entries
                    .First(entry => string.Equals(entry.Message, message, StringComparison.Ordinal))
                    .Properties;
            Convert.ToHexString(properties["PacketPayload"].ShouldBeOfType<byte[]>()).ShouldBe(payload);
            return properties;
        }

        /// <summary> The last message of each of the events that was logged, by its id </summary>
        public Dictionary<int, string> MessagesOf(IEnumerable<int> ids)
        {
            var messages = new Dictionary<int, string>();
            lock (_entries)
            {
                foreach ((int id, string message, _) in _entries.Where(entry => ids.Contains(entry.Id)))
                    messages[id] = message;
            }
            return messages;
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _minimum && logLevel is not LogLevel.None;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            Interlocked.Increment(ref _openedScopes);
            return _scopes.Push(state);
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            _scopes.ForEachScope(
                static (scope, properties) =>
                {
                    if (scope is not IEnumerable<KeyValuePair<string, object?>> entries)
                        return;
                    foreach ((string name, object? value) in entries)
                        properties[name] = value;
                },
                properties
            );
            lock (_entries)
                _entries.Add((eventId.Id, formatter(state, exception), properties));
        }

        public void Dispose() { }
    }
}
