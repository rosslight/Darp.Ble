using Darp.BinaryObjects;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Exceptions;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Att;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.Hci.Transport;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Darp.Utils.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> What the end of the session does to everyone it had something for </summary>
public sealed class SessionEndTests
{
    private const HciOpCode Address = HciOpCode.HCI_LE_Set_Random_Address;
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;
    private static readonly TimeSpan Timeout = HciSettings.Default.CommandTimeout;

    private readonly FakeTimeProvider _time = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ATransportThatDoesNotTakeACommand_EndsTheSession()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();

        // The fake controller throws for a command it does not know
        CommandOutcome outcome = await device
            .Host.SendCommandAsync(new UnknownCommand(), link: null, read: null, onAnswered: null, Token)
            .WithWatchdog();

        outcome.Result.ShouldBe(CommandResult.Unanswered);
        (await link.Ended.WithWatchdog()).Failure.ShouldBeOfType<InvalidOperationException>();
        (await HciDevices.SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    [Fact]
    public async Task AnAnswerThatCannotBeRead_EndsTheSession()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        controller.AnswerCommandComplete(Address, "010520");

        (await HciDevices.SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        (await HciDevices.SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    /// <summary> The end that comes while a link is announced waits for the announcement </summary>
    [Fact]
    public async Task AFailureWhileALinkIsAnnounced_EndsItAfterwards()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        var order = new List<string>();
        using IDisposable subscription = device.Host.Subscribe(
            new UpListener(evt =>
            {
                device.TryGetConnection(evt.ConnectionHandle, out AclConnection? link).ShouldBeTrue();
                Task.Run(() => controller.Fail(new IOException("gone")), Token).Wait(Token);
                link.OnEnded = _ => order.Add("end");
                order.Add("up");
            })
        );

        await controller.PushAsync(HciAdapter.ConnectionComplete(1));

        order.ShouldBe(["up", "end"]);
    }

    /// <summary> The buffers of the link that ends first must not let data of the other one out </summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task AnEndOfTheSession_LetsNoWaitingDataOut(ushort full, ushort waits)
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciAdapter.ConnectionComplete(2));
        device.TryGetConnection(full, out AclConnection? first).ShouldBeTrue();
        device.TryGetConnection(waits, out AclConnection? second).ShouldBeTrue();
        controller.CompletePacketsAutomatically = false;
        var write = new AttWriteCmd { Handle = 0x0003, Value = new byte[1] };
        for (var i = 0; i < 3; i++)
            await first.SendGattPacketAsync(write, onHandOff: null, Token);
        Task waiting = second.SendGattPacketAsync(write, onHandOff: null, Token).AsTask();
        waiting.IsCompleted.ShouldBeFalse();

        // The transport itself still takes packets
        await controller.PushAsync(HciMessage.EventToHost(HciEventCode.HCI_Hardware_Error, [0x01]));

        await Should.ThrowAsync<HciException>(waiting.WithWatchdog());
        controller.AclPackets.Count.ShouldBe(3);
    }

    [Fact]
    public async Task NoDataGoesOutDuringTheEndOfTheSession()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        controller.Hold(Address);
        controller.CompletePacketsAutomatically = false;
        Task? write = null;
        device.Host.TransportFailed += (_, _) =>
        {
            // Like a sender that comes before the link is told
            var packet = new AttWriteCmd { Handle = 3, Value = new byte[1] };
            write = link.SendGattPacketAsync(packet, onHandOff: null, Token).AsTask();
        };
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address).WithWatchdog();

        _time.Run(Timeout);

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        await Should.ThrowAsync<HciException>(write.ShouldNotBeNull().WithWatchdog());
        controller.AclPackets.ShouldBeEmpty();
        link.Ended.IsCompleted.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoggerThatThrowsAtTheEndOfTheSession_StopsNothing(bool includeAddresses)
    {
        await using var controller = new FakeController();
        var isThrowing = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (isThrowing && entry.EventId.Name is "AdvertisingFailed" or "TransportFailureNotHandled")
                throw new InvalidOperationException(entry.EventId.Name);
        });
        BleAdapter adapter = await HciAdapter.OpenAsync(
            controller,
            _time,
            loggerFactory: logger,
            includeAddresses: includeAddresses
        );
        await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: Token
        );
        controller.Hold(Address);
        Task sent = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(Address).WithWatchdog();

        isThrowing = true;
        _time.Run(Timeout);

        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        await Watchdog.UntilAsync(() =>
            logger.Entries.Any(entry => entry.EventId.Name is "TransportFailureNotHandled")
        );
        logger
            .Entries.Where(entry => entry.EventId.Name is "TransportFailureNotHandled")
            .ShouldAllBe(entry => entry.Exception != null == includeAddresses);
        isThrowing = false;
        await adapter.DisposeAsync().AsTask().WithWatchdog();
    }

    /// <summary> The packet that ends the session is handled like any other: state, then owners, then the log </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APacketThatEndsTheSession_IsLoggedOnceEveryoneIsTold(bool isHardwareError)
    {
        await using var controller = new FakeController();
        var order = new List<string>();
        var isEnding = false;
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (isEnding)
                order.Add("log");
        });
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time, logger);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        device.Host.TransportFailed += (_, _) => order.Add("driver");
        link.OnEnded = _ => order.Add("link");
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        isEnding = true;

        await controller.PushAsync(
            isHardwareError
                ? HciMessage.EventToHost(HciEventCode.HCI_Hardware_Error, [0x01])
                : HciMessage.CommandCompleteEventToHost("010520")
        );

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        order.Take(3).ShouldBe(["driver", "link", "log"]);
        order.Skip(2).ShouldAllBe(step => step == "log");
    }

    [Fact]
    public async Task ASessionThatIsOver_ForgetsItsLinks()
    {
        await using var controller = new FakeController();
        await using HciDevice device = await HciDevices.OpenAsync(controller, _time);
        await controller.PushAsync(HciAdapter.ConnectionComplete(1));
        await controller.PushAsync(HciAdapter.ConnectionComplete(2));
        device.TryGetConnection(1, out AclConnection? link).ShouldBeTrue();
        var ends = 0;
        link.OnEnded = _ => ends++;

        controller.Fail(new IOException("gone"));
        await device.Host.Over.WithWatchdog();

        device.Connections.ShouldBeEmpty();
        ends.ShouldBe(1);
        link.DisconnectToken.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary> An app that does not watch <see cref="BleAdapter.Closed"/> finds the reason in its log </summary>
    [Fact]
    public async Task ALostController_IsLoggedOnceWithTheReason()
    {
        await using var controller = new FakeController();
        using var logs = new RecordingLoggerFactory();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: logs);
        controller.Hold(Address);
        Task sent = adapter.SetRandomAddressAsync(BleAddress.NewRandomStaticAddress(), Token);
        await controller.WaitForCommandAsync(Address).WithWatchdog();

        _time.Run(Timeout);
        await Should.ThrowAsync<BleException>(sent.WithWatchdog());
        await adapter.DisposeAsync().AsTask().WithWatchdog();
        // The log comes last, after everyone was told
        await Watchdog.UntilAsync(() => logs.Entries.Any(entry => entry.EventId.Name is "ControllerLost"));

        logs.Entries.Where(entry => entry.EventId.Name is "ControllerLost")
            .ShouldHaveSingleItem()
            .Exception.ShouldBeOfType<TimeoutException>();
    }

    /// <summary> The caller of the opening gets the reason </summary>
    [Fact]
    public async Task AControllerThatIsSilentDuringTheSetup_IsNotLoggedAsLost()
    {
        await using var controller = new FakeController();
        controller.Hold(HciOpCode.HCI_Reset);
        using var logs = new RecordingLoggerFactory();
        Task<BleAdapter> opening = HciAdapter.OpenAsync(controller, _time, loggerFactory: logs);
        await controller.WaitForCommandAsync(HciOpCode.HCI_Reset).WithWatchdog();

        await HciAdapter.TimeOutAsync(opening, _time);

        await Should.ThrowAsync<BleOpenException>(opening.WithWatchdog());
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "ControllerLost");
    }

    [Fact]
    public async Task AnAdapterTheAppClosed_IsNotLoggedAsLost()
    {
        await using var controller = new FakeController();
        using var logs = new RecordingLoggerFactory();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time, loggerFactory: logs);
        await HciAdapter.ConnectAsync(adapter, controller);

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "ControllerLost");
    }

    [Fact]
    public async Task DisposingTheDevice_EndsTheCommandInFlight_AndTheOneThatWaits()
    {
        await using var controller = new FakeController();
        HciDevice device = await HciDevices.OpenAsync(controller, _time);
        controller.Hold(Address);
        Task<CommandOutcome> sent = HciDevices.SetAddressAsync(device);
        await controller.WaitForCommandAsync(Address);
        Task<CommandOutcome> waiting = HciDevices.SetAddressAsync(device);

        await device.DisposeAsync().AsTask().WithWatchdog();

        (await sent.WithWatchdog()).Result.ShouldBe(CommandResult.Unanswered);
        (await waiting.WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
        controller.Commands.ShouldBe([Address]);
        controller.IsClosed.ShouldBeTrue();
    }

    /// <summary> The device is gone, which is an outcome like any other and no exception on the way to the drivers </summary>
    [Fact]
    public async Task DisconnectingALinkOfADisposedDevice_FindsItDown()
    {
        await using var controller = new FakeController();
        var device = new HciDevice(controller, 0, HciSettings.Default, _time, loggerFactory: null);
        device.TakeLinks();
        await device.InitializeAsync(Token);
        await controller.PushAsync(HciAdapter.ConnectionComplete(0x0001));
        device.TryGetConnection(0x0001, out AclConnection? link).ShouldBeTrue();

        await device.DisposeAsync();

        await link.DisconnectAsync().WithWatchdog();
        (await HciDevices.SetAddressAsync(device).WithWatchdog()).Result.ShouldBe(CommandResult.SessionOver);
    }

    [Fact]
    public async Task ClosingTheAdapterDuringAConnect_EndsWhatWaitsAndTheLinksOfBothRoles()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller, _time);
        ConnectedPeripheral link = await HciAdapter.ConnectAsync(adapter, controller);
        var peer = new FakeCentral(controller, 15);
        await peer.ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        controller.StartRecording();
        controller.Hold(Connect);
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Address, cancellationToken: Token);
        await controller.WaitForCommandAsync(Connect).WithWatchdog();
        Task advertising = adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: Token
        );
        Task local = central.DisconnectAsync(Token);

        Task closing = adapter.DisposeAsync().AsTask();
        await peer.DisconnectAsync();
        await controller.PushAsync(FakeController.CommandStatus(Connect));

        await Task.WhenAll(local, closing, link.Disconnected, central.Disconnected).WithWatchdog();
        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
        await Should.ThrowAsync<ObjectDisposedException>(advertising.WithWatchdog());
        controller.IsClosed.ShouldBeTrue();
    }

    private readonly struct UnknownCommand : IHciCommand
    {
        public static HciOpCode OpCode => (HciOpCode)0xFC01;

        public int GetByteCount() => 0;

        public bool TryWriteLittleEndian(Span<byte> destination) => true;

        public bool TryWriteLittleEndian(Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            return true;
        }

        public bool TryWriteBigEndian(Span<byte> destination) => throw new NotSupportedException();

        public bool TryWriteBigEndian(Span<byte> destination, out int bytesWritten) =>
            throw new NotSupportedException();
    }
}
