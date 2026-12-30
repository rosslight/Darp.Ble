using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary>
/// A link ends just as data for it is sent, and the controller gives its handle to another peer. The host logs each ATT PDU
/// before it queues it, and the app's logger may take its time, so the tests let the new peer connect right there
/// </summary>
public sealed class OldLinkDataTests
{
    private const ushort Handle = 0x0001;
    private const ushort OtherHandle = 0x0002;

    // The GAP service's device name
    private const byte DeviceName = 0x03;

    // Service Changed's CCCD. The hosted service follows the GATT service: the value 14 with its CCCD 15
    private const byte ServiceChangedCccd = 0x09;
    private const byte Value = 0x0E;
    private const byte ValueCccd = 0x0F;

    // Read By Type of the value alone
    private static readonly byte[] ReadByType = [0x08, Value, 0x00, Value, 0x00, 0x19, 0x2A];

    // Find By Type Value of the value 50
    private static readonly byte[] FindByTypeValue = [0x06, Value, 0x00, Value, 0x00, 0x19, 0x2A, 0x50];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(AttOpCode.ATT_READ_RSP, false)]
    [InlineData(AttOpCode.ATT_READ_RSP, true)]
    [InlineData(AttOpCode.ATT_READ_BLOB_RSP, false)]
    [InlineData(AttOpCode.ATT_READ_BLOB_RSP, true)]
    [InlineData(AttOpCode.ATT_READ_BY_TYPE_RSP, false)]
    [InlineData(AttOpCode.ATT_READ_BY_TYPE_RSP, true)]
    [InlineData(AttOpCode.ATT_FIND_BY_TYPE_VALUE_RSP, false)]
    [InlineData(AttOpCode.ATT_FIND_BY_TYPE_VALUE_RSP, true)]
    [InlineData(AttOpCode.ATT_WRITE_RSP, false)]
    [InlineData(AttOpCode.ATT_WRITE_RSP, true)]
    [InlineData(AttOpCode.ATT_ERROR_RSP, false)]
    [InlineData(AttOpCode.ATT_ERROR_RSP, true)]
    internal async Task AnAnswerForACentralThatIsGone_IsNotSentToTheNextOneOnItsHandle(AttOpCode answer, bool isEndLost)
    {
        await using var controller = new FakeController();
        var takeover = new Takeover(controller, answer, isEndLost);
        using var logger = new RecordingLoggerFactory(onLog: takeover.OnLog);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Without asynchronous continuations: setting it returns once the answer is sent or dropped
        var proceed = new TaskCompletionSource();
        await HostAsync(adapter, async () =>
        {
            asked.SetResult();
            await proceed.Task;
        });
        var old = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await old.ConnectAsync();
        await old.SendAsync(
            answer switch
            {
                AttOpCode.ATT_READ_RSP => [0x0A, Value, 0x00],
                AttOpCode.ATT_READ_BLOB_RSP => [0x0C, Value, 0x00, 0x00, 0x00],
                AttOpCode.ATT_READ_BY_TYPE_RSP => ReadByType,
                AttOpCode.ATT_FIND_BY_TYPE_VALUE_RSP => FindByTypeValue,
                AttOpCode.ATT_WRITE_RSP => [0x12, Value, 0x00, 0x01],
                // The app refuses this value
                _ => [0x12, Value, 0x00, 0xFF],
            }
        );
        await asked.Task.WithWatchdog();

        takeover.Arm();
        // The host waits for the handler by now; otherwise a leak could go unnoticed, but no test would fail
        await Task.Delay(20, Token);
        await Task.Run(proceed.SetResult, Token);

        await takeover.ShouldHaveSentNothingOfTheOldLinkAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANotificationForACentralThatIsGone_IsNotSentToTheNextOneOnItsHandle(bool isEndLost)
    {
        await using var controller = new FakeController();
        var takeover = new Takeover(controller, AttOpCode.ATT_HANDLE_VALUE_NTF, isEndLost);
        using var logger = new RecordingLoggerFactory(onLog: takeover.OnLog);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        LocalGattCharacteristic characteristic = await HostAsync(adapter);
        var old = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await old.ConnectAsync();
        await old.RequestAsync(0x12, ValueCccd, 0x00, 0x01, 0x00);
        ConnectedCentral connected = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();

        takeover.Arm();
        ValueTask notifying = characteristic.NotifyAsync(connected, new byte[] { 0x50 }, Token);

        await Should.ThrowAsync<BleDisconnectedException>(() => notifying.AsTask().WithWatchdog());
        await takeover.ShouldHaveSentNothingOfTheOldLinkAsync();
    }

    /// <summary> The host knows that the old link is gone but still logs it and tells its owners, all of which takes time </summary>
    [Theory]
    [InlineData("HCI_LE_ENHANCED_CONNECTION_COMPLETE_V1_EVENT", true)]
    [InlineData("has not reported the end of the one before", true)]
    [InlineData("HCI_DISCONNECTION_COMPLETE_EVENT", false)]
    [InlineData("Received disconnection event", false)]
    public async Task ANotification_IsNotSent_WhileTheEndOfItsLinkIsHandled(string logged, bool isEndLost)
    {
        await using var controller = new FakeController();
        using var isEnding = new ManualResetEventSlim();
        using var hasTried = new ManualResetEventSlim();
        var isArmed = 0;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (
                !entry.Message.Contains(logged, StringComparison.OrdinalIgnoreCase)
                || Interlocked.Exchange(ref isArmed, 0) == 0
            )
            {
                return;
            }
            isEnding.Set();
            hasTried.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
        });
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        LocalGattCharacteristic characteristic = await HostAsync(adapter);
        var old = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await old.ConnectAsync();
        await old.RequestAsync(0x12, ValueCccd, 0x00, 0x01, 0x00);
        ConnectedCentral connected = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        controller.StartRecording();
        Volatile.Write(ref isArmed, 1);

        Task ending = isEndLost ? new FakeCentral(controller, Handle).ConnectAsync() : old.DisconnectAsync();
        isEnding.Wait(TimeSpan.FromSeconds(10), Token).ShouldBeTrue();
        Task notifying = characteristic.NotifyAsync(connected, new byte[] { 0x50 }, Token).AsTask();
        hasTried.Set();
        await ending.WithWatchdog();

        await Should.ThrowAsync<BleDisconnectedException>(() => notifying.WithWatchdog());
        controller.AclPackets.ShouldBeEmpty();
    }

    /// <summary> The transport may go on after the host threw, so what waits for the link must not wait for ever </summary>
    [Theory]
    [InlineData("HCI_DISCONNECTION_COMPLETE_EVENT", LinkEnd.Reported)]
    [InlineData("Received disconnection event", LinkEnd.Reported)]
    [InlineData("HCI_LE_ENHANCED_CONNECTION_COMPLETE_V1_EVENT", LinkEnd.Lost)]
    [InlineData("has not reported the end of the one before", LinkEnd.Lost)]
    [InlineData("does not know the link", LinkEnd.Refused)]
    public async Task WhatWaitsForALink_Fails_WhenTheLoggerThrowsAtItsEnd(string logged, LinkEnd end)
    {
        await using var controller = new FakeController();
        var isArmed = 0;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (
                entry.Message.Contains(logged, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref isArmed, 0) == 1
            )
            {
                throw new InvalidOperationException("The app's logger failed");
            }
        });
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, logger);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        Task waiting = await FillBuffersAsync(controller, old);
        // Set by the token's callback: the sends that wait fail only once the owners could learn the reason
        HciCommandStatus? reason = null;
        var wasWaiting = false;
        await using CancellationTokenRegistration _ = old.DisconnectToken.Register(() =>
        {
            reason = old.LastDisconnectionReason;
            wasWaiting = !waiting.IsCompleted;
        });
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier)]
        );
        Volatile.Write(ref isArmed, 1);

        Task ending = end switch
        {
            LinkEnd.Reported => controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle)),
            LinkEnd.Lost => controller.PushAsync(
                HciAdapter.ConnectionComplete(Handle, role: HciLeConnectionRole.Peripheral)
            ),
            _ => DisconnectAsync(device),
        };

        // Whether the exception reaches the caller depends on how the link ended
        await Record.ExceptionAsync(() => ending);
        await Should.ThrowAsync<HciException>(() => waiting.WithWatchdog());
        Volatile.Read(ref isArmed).ShouldBe(0);
        reason.ShouldBe(
            end is LinkEnd.Reported
                ? HciCommandStatus.RemoteUserTerminatedConnection
                : HciCommandStatus.UnknownConnectionIdentifier
        );
        wasWaiting.ShouldBeTrue();
    }

    /// <summary> The app's clock and whoever gets the host's events run other code too. The next link needs the buffers </summary>
    [Theory]
    [InlineData(LinkEnd.Reported, true)]
    [InlineData(LinkEnd.Reported, false)]
    [InlineData(LinkEnd.Refused, true)]
    [InlineData(LinkEnd.Refused, false)]
    public async Task ALinkIsRemoved_WhenTheClockOrASubscriberThrowsAtItsEnd(LinkEnd end, bool isClock)
    {
        await using var controller = new FakeController();
        var time = new HookedTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        await controller.PushAsync(HciAdapter.ConnectionComplete(OtherHandle));
        device.TryGetConnection(Handle, out AclConnection? ended).ShouldBeTrue();
        device.TryGetConnection(OtherHandle, out AclConnection? other).ShouldBeTrue();
        Task waiting = await FillBuffersAsync(controller, ended);
        Task waitingOnOther = NotifyAsync(other);
        HciMessage told = HciMessages.HciDisconnectionCompleteEvent(Handle);
        if (end is LinkEnd.Refused)
        {
            told = FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.UnknownConnectionIdentifier);
            controller.Hold(HciOpCode.HCI_Disconnect);
            // Nobody waits for it: a subscriber that throws may keep the answer from the command
            _ = DisconnectAsync(device);
            await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect).WithWatchdog();
        }
        using IDisposable? subscription = isClock ? null : device.Host.Subscribe(new ThrowingSink(end));
        if (isClock)
            time.OnNextTimestamp(() => throw new InvalidOperationException("The app's clock failed"));

        await Should.ThrowAsync<InvalidOperationException>(() => controller.PushAsync(told).WithWatchdog());

        await Should.ThrowAsync<HciException>(() => waiting.WithWatchdog());
        await waitingOnOther.WithWatchdog();
        device.TryGetConnection(Handle, out _).ShouldBeFalse();
    }

    /// <summary> The host asks the app's clock when a link ends, which may take its time like the app's logger </summary>
    [Fact]
    public async Task NothingIsSent_WhileTheHostNotesWhenTheLinkEnded()
    {
        await using var controller = new FakeController();
        var time = new HookedTimeProvider();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, time, loggerFactory: null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        device.TryGetConnection(Handle, out AclConnection? old).ShouldBeTrue();
        controller.StartRecording();
        Task? notifying = null;
        time.OnNextTimestamp(() => notifying = NotifyAsync(old));

        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));

        await Should.ThrowAsync<HciException>(() => notifying.ShouldNotBeNull().WithWatchdog());
        controller.AclPackets.ShouldBeEmpty();
    }

    /// <summary> Takes the controller's three buffers for the link </summary>
    /// <returns> One more send, which waits </returns>
    private static async Task<Task> FillBuffersAsync(FakeController controller, AclConnection connection)
    {
        controller.CompletePacketsAutomatically = false;
        for (var i = 0; i < 3; i++)
            await NotifyAsync(connection);
        return NotifyAsync(connection);
    }

    private static Task DisconnectAsync(HciDevice device) =>
        device.Host.QueryCommandStatusAsync(
            new HciDisconnectCommand
            {
                ConnectionHandle = Handle,
                Reason = HciCommandStatus.RemoteUserTerminatedConnection,
            },
            cancellationToken: Token
        );

    private static Task NotifyAsync(AclConnection connection) =>
        connection
            .SendGattPacketAsync(
                new AttHandleValueNtf { Handle = Value, Value = new byte[] { 0x50 } },
                onHandOff: null,
                CancellationToken.None
            )
            .AsTask();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServiceChangedForACentralThatIsGone_IsNotSentToTheNextOneOnItsHandle(bool isEndLost)
    {
        await using var controller = new FakeController();
        var takeover = new Takeover(controller, AttOpCode.ATT_HANDLE_VALUE_IND, isEndLost);
        using var logger = new RecordingLoggerFactory(onLog: takeover.OnLog);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        var old = new FakeCentral(controller, Handle, HciAdapter.Peer);
        await old.ConnectAsync();
        await old.RequestAsync(0x12, ServiceChangedCccd, 0x00, 0x02, 0x00);

        takeover.Arm();
        await adapter.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(0x180F), Token);

        await takeover.ShouldHaveSentNothingOfTheOldLinkAsync();
    }

    [Theory]
    [InlineData(AttOpCode.ATT_READ_REQ, false)]
    [InlineData(AttOpCode.ATT_READ_REQ, true)]
    [InlineData(AttOpCode.ATT_WRITE_REQ, false)]
    [InlineData(AttOpCode.ATT_WRITE_REQ, true)]
    [InlineData(AttOpCode.ATT_WRITE_CMD, false)]
    [InlineData(AttOpCode.ATT_WRITE_CMD, true)]
    [InlineData(AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ, false)]
    [InlineData(AttOpCode.ATT_READ_BY_GROUP_TYPE_REQ, true)]
    internal async Task WhatIsSentToAPeripheralThatIsGone_IsNotSentToTheNextPeerOnItsHandle(
        AttOpCode request,
        bool isEndLost
    )
    {
        await using var controller = new FakeController();
        FakePeripheral peripheral = new FakePeripheral(controller, Handle).AddService(0x180F, service =>
            service.AddCharacteristic(
                0x2A19,
                GattProperty.Read | GattProperty.Write | GattProperty.WriteWithoutResponse,
                [80]
            )
        );
        var takeover = new Takeover(controller, request, isEndLost);
        using var logger = new RecordingLoggerFactory(onLog: takeover.OnLog);
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logger);
        using var unplug = new Unplug(controller);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, peripheral);
        RemoteGattService service = await connection.DiscoverServiceAsync(0x180F, Token);
        RemoteGattCharacteristic characteristic = (await service.DiscoverCharacteristicsAsync(Token))[0];

        takeover.Arm();
        Task sending = request switch
        {
            AttOpCode.ATT_READ_REQ => characteristic.ReadAsync(Token),
            AttOpCode.ATT_WRITE_REQ => characteristic.WriteAsync(new byte[] { 0x50 }, Token),
            AttOpCode.ATT_WRITE_CMD => characteristic.WriteWithoutResponseAsync(new byte[] { 0x50 }, Token).AsTask(),
            _ => connection.DiscoverServicesAsync(Token),
        };

        await Should.ThrowAsync<BleDisconnectedException>(() => sending.WithWatchdog());
        await takeover.ShouldHaveSentNothingOfTheOldLinkAsync();
    }

    /// <summary> Hosts one characteristic that can be read, written and notified; it calls the app before it answers </summary>
    private static async Task<LocalGattCharacteristic> HostAsync(BleAdapter adapter, Func<Task>? onRequest = null)
    {
        var service = new LocalGattServiceBuilder(0x180F);
        LocalGattCharacteristic characteristic = service.AddCharacteristic(
            0x2A19,
            GattProperty.Read | GattProperty.Write | GattProperty.Notify,
            onRead: async (_, _) =>
            {
                await (onRequest?.Invoke() ?? Task.CompletedTask);
                return [0x50];
            },
            onWrite: async (_, value, _) =>
            {
                bool isRefused = value.Span[0] == 0xFF;
                await (onRequest?.Invoke() ?? Task.CompletedTask);
                return isRefused ? GattProtocolStatus.WriteRequestRejected : GattProtocolStatus.Success;
            }
        );
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return characteristic;
    }

    /// <summary> How the host learns that a link ended </summary>
    public enum LinkEnd
    {
        /// <summary> By its Disconnection Complete </summary>
        Reported,

        /// <summary> By another link on its handle </summary>
        Lost,

        /// <summary> By a disconnect the controller refused, as it has no such link </summary>
        Refused,
    }

    /// <summary> Throws when it gets the event that tells the host of the end </summary>
    private sealed class ThrowingSink(LinkEnd end)
        : IMessageSink<HciDisconnectionCompleteEvent>,
            IMessageSink<HciCommandStatusEvent>
    {
        private readonly LinkEnd _end = end;

        public void Publish(in HciDisconnectionCompleteEvent message) => ThrowAt(LinkEnd.Reported);

        public void Publish(in HciCommandStatusEvent message) => ThrowAt(LinkEnd.Refused);

        private void ThrowAt(LinkEnd end)
        {
            if (end == _end)
                throw new InvalidOperationException("The subscriber failed");
        }
    }

    /// <summary> Runs an action, once, when the host asks for the time </summary>
    private sealed class HookedTimeProvider : TimeProvider
    {
        private Action? _onTimestamp;

        public void OnNextTimestamp(Action action) => Volatile.Write(ref _onTimestamp, action);

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref _onTimestamp, null)?.Invoke();
            return base.GetTimestamp();
        }
    }

    /// <summary> Lets a new central connect on the handle at the moment the host sends the given PDU to the peer before </summary>
    private sealed class Takeover(FakeController controller, AttOpCode opCode, bool isEndLost)
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

        // The central asks for the type of the device name's handle
        private static readonly byte[] FindInformation = [0x04, DeviceName, 0x00, DeviceName, 0x00];
        private static readonly byte[] Information = [0x05, 0x01, DeviceName, 0x00, 0x00, 0x2A];

        private readonly FakeController _controller = controller;
        private readonly AttOpCode _opCode = opCode;
        private readonly bool _isEndLost = isEndLost;

        // Set once the host knows the new central
        private readonly TaskCompletionSource<FakeCentral> _connected = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _isArmed;

        public void Arm()
        {
            _controller.StartRecording();
            Volatile.Write(ref _isArmed, 1);
        }

        public void OnLog(RecordingLoggerFactory.Entry entry)
        {
            if (
                !entry.Message.StartsWith("Host to Controller", StringComparison.Ordinal)
                || !entry.Message.EndsWith($": {_opCode}", StringComparison.Ordinal)
                || Interlocked.Exchange(ref _isArmed, 0) == 0
            )
            {
                return;
            }
            if (!_isEndLost)
                _ = _controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));
            // Only now, as it takes the packets that are for the old peer until then
            var next = new FakeCentral(_controller, Handle);
            if (next.ConnectAsync().Wait(Limit, CancellationToken.None))
                _connected.SetResult(next);
        }

        /// <summary> Call once the old data is sent or dropped: the only packet on the handle is the answer to the new central </summary>
        public async Task ShouldHaveSentNothingOfTheOldLinkAsync()
        {
            FakeCentral next = await _connected.Task.WithWatchdog();
            await next.SendAsync(FindInformation);
            await Watchdog.UntilAsync(() => Sent().Any(pdu => pdu.SequenceEqual(Information)));
            Sent().Select(Convert.ToHexString).ShouldBe([Convert.ToHexString(Information)]);
        }

        // Behind the headers of the ACL packet and the L2CAP frame
        private IEnumerable<byte[]> Sent() => _controller.AclPackets.Select(packet => packet.Packet[8..]);
    }
}
