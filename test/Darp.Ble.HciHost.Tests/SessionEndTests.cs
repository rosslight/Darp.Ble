using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Host;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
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
