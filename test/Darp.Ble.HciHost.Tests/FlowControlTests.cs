using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Sharing the controller's 3 ACL buffers of 251 bytes between links </summary>
public sealed class FlowControlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(
        BleAdapter Adapter,
        RemoteGattCharacteristic Characteristic,
        FakePeripheral Peripheral
    )> ConnectAsync(
        FakeController controller,
        BleAdapter? adapter = null,
        ushort handle = 0x0001,
        TimeProvider? time = null
    )
    {
        adapter ??= await HciAdapter.OpenAsync(controller, time);
        var peripheral = new FakePeripheral(controller, handle) { Mtu = 517 }.AddService(0x180F, service =>
            service.AddCharacteristic(0xFF01, GattProperty.WriteWithoutResponse | GattProperty.Read)
        );
        _ = FakePeripheral.ServeAsync(controller, peripheral);
        Task<ConnectedPeripheral> connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        // The n-th link is the n-th connection attempt
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1, occurrence: handle);
        await controller.PushAsync(HciAdapter.ConnectionComplete(handle));
        ConnectedPeripheral connection = await connecting;
        RemoteGattCharacteristic characteristic = (
            await (await connection.DiscoverServiceAsync(0x180F, Token)).DiscoverCharacteristicsAsync(Token)
        )[0];
        return (adapter, characteristic, peripheral);
    }

    [Fact]
    public async Task AWriteWithoutResponse_CompletesOnceTheControllerHasABufferForIt()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;

        for (byte i = 0; i < 3; i++)
            characteristic.WriteWithoutResponseAsync(new[] { i }, Token).IsCompletedSuccessfully.ShouldBeTrue();
        ValueTask fourth = characteristic.WriteWithoutResponseAsync(new byte[] { 3 }, Token);
        fourth.IsCompleted.ShouldBeFalse();
        await controller.CompletePacketsAsync(0x0001);

        await fourth;
    }

    [Fact]
    public async Task AWriteCancelledWhileWaitingForABuffer_IsNeverSent()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) = await ConnectAsync(
            controller
        );
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        ValueTask cancelled = characteristic.WriteWithoutResponseAsync(new byte[] { 0xCC }, cancel.Token);

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled.AsTask());
        await controller.CompletePacketsAsync(0x0001, 3);
        controller.CompletePacketsAutomatically = true;
        await characteristic.WriteWithoutResponseAsync(new byte[] { 0xDD }, Token);
        await characteristic.ReadAsync(Token);

        byte[][] commands = [.. peripheral.Received.Where(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_CMD)];
        commands.Select(pdu => pdu[3]).ShouldBe([0, 1, 2, 0xDD]);
    }

    [Theory]
    // A value, an answer that cannot be read, and an error for a read
    [InlineData("0BEE")]
    [InlineData("010A")]
    [InlineData("010A030002")]
    public async Task AnAnswerThatArrivesBeforeItsRequestGotABuffer_IsNotItsAnswer(string answer)
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);
        Task<byte[]> read = characteristic.ReadAsync(Token);

        await controller.PushAsync(HciMessages.AttToHost(0x0001, Convert.FromHexString(answer)));
        await controller.CompletePacketsAsync(0x0001);

        // What the writes left there
        (await read.WithWatchdog()).ShouldBe([2]);
    }

    [Fact]
    public async Task CancellingARequestJustAsItGetsABuffer_NeverBlocks()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);

        for (var i = 0; i < 200; i++)
        {
            int readsBefore = Reads(controller);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            // Waits for a buffer
            Task<byte[]> read = characteristic.ReadAsync(cancel.Token);
            Task cancelling = Task.Run(() => cancel.CancelAsync(), Token);
            Task freeing = Task.Run(() => controller.CompletePacketsAsync(0x0001), Token);
            await Task.WhenAll(cancelling, freeing).WaitAsync(TimeSpan.FromSeconds(5), Token);
            await read.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(5), Token);
            // A read that stayed queued left the freed buffer; a write takes it, so the next read waits again
            if (Reads(controller) == readsBefore)
                await characteristic.WriteWithoutResponseAsync(new byte[] { 0 }, Token);
        }
    }

    private static int Reads(FakeController controller) =>
        controller.AclPackets.Count(packet => packet.Packet[8] == (byte)AttOpCode.ATT_READ_REQ);

    [Fact]
    public async Task AWriteWaitingForABuffer_DoesNotHoldUpTheEndOfItsConnection()
    {
        await using var controller = new FakeController();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller, time: time);
        await using BleAdapter owned = adapter;
        using var unplug = new Unplug(controller);
        ConnectedPeripheral connection = adapter.Central.Connections.Single();
        controller.CompletePacketsAutomatically = false;
        controller.Hold(HciOpCode.HCI_Disconnect);
        for (byte i = 0; i < 3; i++)
            await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);
        ValueTask waiting = characteristic.WriteWithoutResponseAsync(new byte[] { 4 }, Token);

        Task disposing = connection.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect);
        time.Run(TimeSpan.FromSeconds(6));

        await Should.ThrowAsync<BleDisconnectedException>(waiting.AsTask().WithWatchdog());
        await disposing.WithWatchdog();
    }

    [Fact]
    public async Task ALongWrite_IsSentInFragments_AndTheCallerMayReuseItsBufferOnceItCompleted()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) = await ConnectAsync(
            controller
        );
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        // One buffer left for the first fragment
        await characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        await characteristic.WriteWithoutResponseAsync(new byte[] { 2 }, Token);
        byte[] value = [.. Enumerable.Range(0, 300).Select(i => (byte)i)];
        byte[] expected = [.. value];

        await characteristic.WriteWithoutResponseAsync(value, Token);
        Array.Clear(value);
        controller.CompletePacketsAutomatically = true;
        await controller.CompletePacketsAsync(0x0001, 3);
        await characteristic.ReadAsync(Token);

        byte[] write = peripheral.Received.Single(pdu => pdu[0] == (byte)AttOpCode.ATT_WRITE_CMD && pdu.Length > 4);
        write[3..].ShouldBe(expected);
        controller.AclPackets.Count(packet => packet.Packet.Length > 100).ShouldBe(1);
    }

    [Theory]
    [InlineData("01022000000000")]
    // Either value of zero means that there are no buffers for LE alone
    [InlineData("01022000FB0000")]
    [InlineData("01022000000003")]
    public async Task AControllerWithoutLeBuffers_GetsPacketsAsItsSharedBuffersAllow(string leBufferSize)
    {
        await using var controller = new FakeController();
        controller.AnswerCommandComplete(HciOpCode.HCI_LE_Read_Buffer_Size_V1, leBufferSize);
        // 64 bytes per ACL packet, 2 packets in the controller; 255 bytes and 8 packets for synchronous data
        controller.AnswerCommandComplete(HciOpCode.HCI_Read_Buffer_Size, "010510004000FF02000800");
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller)
            .WaitAsync(TimeSpan.FromSeconds(5), Token);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        controller.StartRecording();

        // 100 bytes with 7 bytes of L2CAP and ATT headers take both buffers
        await characteristic.WriteWithoutResponseAsync(new byte[100], Token);
        ValueTask waiting = characteristic.WriteWithoutResponseAsync(new byte[] { 1 }, Token);
        waiting.IsCompleted.ShouldBeFalse();
        await controller.CompletePacketsAsync(0x0001);
        await waiting;

        // Each with an ACL header of 4 bytes
        controller.AclPackets.Select(packet => packet.Packet.Length).ShouldBe([4 + 64, 4 + 43, 4 + 8]);
    }

    [Fact]
    public async Task TwoLinks_TakeTurnsAtTheBuffers()
    {
        // Through the HCI layer, so both links have their frames queued when the buffers free up
        await using var controller = new FakeController();
        await using var device = new HciDevice(
            controller,
            0xE0C5AA968B6E,
            HciSettings.Default,
            TimeProvider.System,
            null
        );
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0002));
        device.TryGetConnection(0x0001, out AclConnection? first).ShouldBeTrue();
        device.TryGetConnection(0x0002, out AclConnection? second).ShouldBeTrue();
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await first.SendGattPacketAsync(Command(i), onHandOff: null, Token);
        controller.StartRecording();
        List<Task> sends = [];
        for (byte i = 0; i < 3; i++)
        {
            sends.Add(first.SendGattPacketAsync(Command(i), onHandOff: null, Token).AsTask());
            sends.Add(second.SendGattPacketAsync(Command(i), onHandOff: null, Token).AsTask());
        }

        // The controller frees its buffers in the order it got the packets: first the 3 of the first link
        for (var i = 0; i < 6; i++)
            await controller.CompletePacketsAsync(i < 3 ? (ushort)0x0001 : controller.AclPackets[i - 3].Handle);
        await Task.WhenAll(sends);

        controller.AclPackets.Select(packet => packet.Handle).ShouldBe([1, 2, 1, 2, 1, 2]);
    }

    [Fact]
    public async Task ATransportThatRefusesAWrite_FailsOnce_AlsoWhenASubscriberThrows()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        device.TryGetConnection(0x0001, out AclConnection? link).ShouldBeTrue();
        var failures = 0;
        device.Host.TransportFailed += (_, _) =>
        {
            failures++;
            throw new InvalidOperationException("The subscriber has a bug");
        };
        controller.AclFailure = new IOException("The port is gone");

        // Whether it left is not known; what its sender expects from the peer fails with the link
        await link.SendGattPacketAsync(Command(1), onHandOff: null, Token);

        // Fails instead of waiting for the first write
        await Should.ThrowAsync<HciException>(() =>
            link.SendGattPacketAsync(Command(2), onHandOff: null, Token)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), Token)
        );
        failures.ShouldBe(1);
    }

    /// <summary> The request would not know that an answer to it may come, so its packet does not go out </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHandOffThatFails_FailsItsSend_AndEndsTheTransportsUse(bool isQueued)
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(controller, 0, HciSettings.Default, TimeProvider.System, null);
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        device.TryGetConnection(0x0001, out AclConnection? link).ShouldBeTrue();
        List<Exception> failures = [];
        device.Host.TransportFailed += (_, args) => failures.Add(args.Exception);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; isQueued && i < 3; i++)
            await link.SendGattPacketAsync(Command(i), onHandOff: null, Token);
        int sentBefore = controller.AclPackets.Count;
        var cause = new InvalidOperationException("The app's clock failed");

        Task failing = SendAsync(Command(4), () => throw cause);
        if (isQueued)
            await controller.CompletePacketsAsync(0x0001);

        (await Should.ThrowAsync<HciException>(() => failing.WithWatchdog())).InnerException.ShouldBeSameAs(cause);
        // Fails instead of waiting for the first one
        await Should.ThrowAsync<HciException>(() => SendAsync(Command(5), onHandOff: null).WithWatchdog());
        failures.ShouldBe([cause]);
        controller.AclPackets.Count.ShouldBe(sentBefore);

        async Task SendAsync(AttWriteCmd command, Action? onHandOff) =>
            await link.SendGattPacketAsync(command, onHandOff, Token);
    }

    private static AttWriteCmd Command(byte value) => new() { Handle = 0x0003, Value = new[] { value } };

    [Fact]
    public async Task AnAnswerToThePeripheral_GoesBeforeWaitingWrites()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic characteristic, _) = await ConnectAsync(controller);
        await using BleAdapter owned = adapter;
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);
        ValueTask waiting = characteristic.WriteWithoutResponseAsync(new byte[] { 4 }, Token);
        await controller.PushAsync(HciMessages.AttToHost(0x0001, new AttExchangeMtuReq { ClientRxMtu = 100 }));
        controller.StartRecording();

        await controller.CompletePacketsAsync(0x0001);
        await controller.CompletePacketsAsync(0x0001);
        await waiting;

        controller
            .AclPackets.Select(packet => packet.Packet[8])
            .ShouldBe([(byte)AttOpCode.ATT_EXCHANGE_MTU_RSP, (byte)AttOpCode.ATT_WRITE_CMD]);
    }

    [Fact]
    public async Task ALinkThatGoesDown_FailsItsWaitingWrite_AndReturnsItsBuffers()
    {
        await using var controller = new FakeController();
        (BleAdapter adapter, RemoteGattCharacteristic first, FakePeripheral peripheral) = await ConnectAsync(
            controller,
            handle: 0x0001
        );
        await using BleAdapter owned = adapter;
        (_, RemoteGattCharacteristic second, _) = await ConnectAsync(controller, adapter, handle: 0x0002);
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await first.WriteWithoutResponseAsync(new[] { i }, Token);
        ValueTask waiting = first.WriteWithoutResponseAsync(new byte[] { 4 }, Token);

        await peripheral.DisconnectAsync();

        await Should.ThrowAsync<BleDisconnectedException>(waiting.AsTask());
        // The controller freed the buffers of the link that went down
        second.WriteWithoutResponseAsync(new byte[] { 5 }, Token).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task ARequestWaitingForABuffer_LeavesNoUnobservedException_WhenItsLinkGoesDown()
    {
        (await FindUnobservedAsync(RunAsync)).ShouldBeEmpty();

        static async Task RunAsync(HciCommandStatus reason)
        {
            await using var controller = new FakeController();
            (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) =
                await ConnectAsync(controller);
            await using BleAdapter owned = adapter;
            controller.CompletePacketsAutomatically = false;
            for (byte i = 0; i < 3; i++)
                await characteristic.WriteWithoutResponseAsync(new[] { i }, Token);
            Task<byte[]> read = characteristic.ReadAsync(Token);
            // Long enough for the request to wait for a buffer
            await Task.Delay(50, Token);

            await peripheral.DisconnectAsync(reason);

            await Should.ThrowAsync<BleDisconnectedException>(read);
        }
    }

    [Fact]
    public async Task ARequestCancelledAfterItWasSent_LeavesNoUnobservedException_WhenItsLinkGoesDown()
    {
        (await FindUnobservedAsync(RunAsync)).ShouldBeEmpty();

        static async Task RunAsync(HciCommandStatus reason)
        {
            await using var controller = new FakeController();
            (BleAdapter adapter, RemoteGattCharacteristic characteristic, FakePeripheral peripheral) =
                await ConnectAsync(controller);
            await using BleAdapter owned = adapter;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            peripheral.HoldAnswers = true;
            Task<byte[]> read = characteristic.ReadAsync(cancel.Token);
            await peripheral.WaitForReceivedAsync(received => received[^1][0] == (byte)AttOpCode.ATT_READ_REQ);
            await cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(read);

            await peripheral.DisconnectAsync(reason);
        }
    }

    /// <summary> Finds what an action that ends its link with the given reason leaves behind </summary>
    private static Task<IReadOnlyList<Exception>> FindUnobservedAsync(Func<HciCommandStatus, Task> action)
    {
        // No other test uses this reason
        const HciCommandStatus reason = HciCommandStatus.RemoteDeviceTerminatedConnectionDueToLowResources;
        return UnobservedExceptions.FindAsync(
            () => action(reason),
            e => e.ToString().Contains(reason.ToString(), StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task ATransportThatFails_FailsAWaitingSend_WithAnHciException()
    {
        await using var controller = new FakeController();
        await using var device = new HciDevice(
            controller,
            0xE0C5AA968B6E,
            HciSettings.Default,
            TimeProvider.System,
            null
        );
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        device.TryGetConnection(0x0001, out AclConnection? connection).ShouldBeTrue();
        controller.CompletePacketsAutomatically = false;
        for (byte i = 0; i < 3; i++)
            await connection.SendGattPacketAsync(Command(i), onHandOff: null, Token);
        Task waiting = connection.SendGattPacketAsync(Command(3), onHandOff: null, Token).AsTask();
        var reason = new IOException("The serial port is gone");

        controller.Fail(reason);

        (await Should.ThrowAsync<HciException>(waiting)).InnerException.ShouldBe(reason);
    }

    [Fact]
    public async Task ANotificationWhileTheMtuIsAnswered_StillFitsTheOldMtu()
    {
        await using var controller = new FakeController();
        // The host logs a PDU right before it sends it, so an app's thread can get in between there
        var logs = new LogCallback();
        await using var device = new HciDevice(
            controller,
            0xE0C5AA968B6E,
            HciSettings.Default,
            TimeProvider.System,
            logs
        );
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001, role: HciLeConnectionRole.Peripheral));
        device.TryGetConnection(0x0001, out AclConnection? connection).ShouldBeTrue();
        controller.StartRecording();
        logs.OnLog = message =>
        {
            if (!message.Contains("ATT_EXCHANGE_MTU_RSP", StringComparison.Ordinal))
                return;
            var longest = new AttHandleValueNtf { Handle = 0x0003, Value = new byte[connection.AttMtu - 3] };
            connection.SendGattPacketAsync(longest, onHandOff: null, Token).IsCompletedSuccessfully.ShouldBeTrue();
        };

        await controller.PushAsync(HciMessages.AttToHost(0x0001, new AttExchangeMtuReq { ClientRxMtu = 100 }));

        connection.AttMtu.ShouldBe((ushort)100);
        // ACL and L2CAP headers of 4 bytes each go before the PDU
        controller
            .AclPackets.Select(packet => ((AttOpCode)packet.Packet[8], packet.Packet.Length - 8))
            .ShouldBe([(AttOpCode.ATT_HANDLE_VALUE_NTF, 23), (AttOpCode.ATT_EXCHANGE_MTU_RSP, 3)]);
    }

    /// <summary> Runs a callback for each message, on the thread that logs it </summary>
    private sealed class LogCallback : ILoggerFactory, ILogger
    {
        public Action<string>? OnLog { get; set; }

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => OnLog?.Invoke(formatter(state, exception));

        public void Dispose() { }
    }
}
