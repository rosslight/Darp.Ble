using Darp.Ble.Connections;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> Closing an adapter ends what it does, however slow the peers and the controller are </summary>
public sealed class ClosingTests
{
    private const HciOpCode Connect = HciOpCode.HCI_LE_Extended_Create_Connection_V1;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> A link to a peer that is out of range ends only after its supervision timeout </summary>
    [Fact]
    public async Task ClosingAnAdapter_EndsTheConnectionsOfBothRolesAtOnce()
    {
        using var logs = new RecordingLoggerFactory();
        await using var controller = new FakeController();
        BusyAdapter busy = await BusyAdapter.OpenAsync(controller, logs: logs);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        Task closing = busy.Adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 2);

        closing.IsCompleted.ShouldBeFalse();
        foreach (ushort handle in (ushort[])[1, 2])
        {
            await controller.PushAsync(
                HciMessages.HciDisconnectionCompleteEvent(handle, HciCommandStatus.ConnectionTerminatedByLocalHost)
            );
        }
        await closing.WithWatchdog();
        await busy.Scan.WithWatchdog();
        (await busy.Peripheral.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await busy.Central.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        (await busy.Adapter.Closed).ShouldBeNull();
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "ControllerLost");
    }

    /// <summary> The scan pauses while the adapter connects, and the peripheral that connected leaves the MTU exchange unanswered </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingAnAdapterDuringAConnect_DoesNotWaitForIt(bool isLinkUp)
    {
        await using var controller = new FakeController();
        BusyAdapter busy = await BusyAdapter.OpenAsync(controller);
        if (!isLinkUp)
            controller.Hold(Connect);
        Task connecting = busy.Adapter.Central.ConnectAsync(HciAdapter.Address, cancellationToken: Token);
        await controller.WaitForCommandAsync(Connect);
        if (isLinkUp)
        {
            await controller.PushAsync(HciAdapter.ConnectionComplete(3, peer: HciAdapter.Address));
            await Watchdog.UntilAsync(() => controller.AclPackets.Any(sent => sent.Handle is 3));
        }

        Task closing = busy.Adapter.DisposeAsync().AsTask();
        if (!isLinkUp)
            await controller.PushAsync(FakeController.CommandStatus(Connect));

        await closing.WithWatchdog();
        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
        await busy.Scan.WithWatchdog();
        await Task.WhenAll(busy.Peripheral.Disconnected, busy.Central.Disconnected).WithWatchdog();
        controller.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task ClosingAnAdapterWhoseControllerFellSilent_TakesNoLongerForMoreSetsAndConnections()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BusyAdapter busy = await BusyAdapter.OpenAsync(controller, time);
        await BusyAdapter.AdvertiseAsync(busy.Adapter);
        await BusyAdapter.AdvertiseAsync(busy.Adapter);
        controller.Hold(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        controller.Hold(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE);
        controller.Hold(HciOpCode.HCI_LE_Remove_Advertising_Set);
        controller.Hold(HciOpCode.HCI_Disconnect);
        controller.StartRecording();

        Task closing = busy.Adapter.DisposeAsync().AsTask();
        await HciAdapter.TimeOutAsync(closing, time);
        await closing.WithWatchdog();

        // The first command without an answer is the last one: nothing waits for another timeout
        controller.Commands.Count.ShouldBe(1);
        await busy.Scan.WithWatchdog();
        controller.IsClosed.ShouldBeTrue();
    }
}
