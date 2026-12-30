using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> How long closing an adapter takes when peers or the controller do not answer </summary>
public sealed class ClosingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> A link to a peer that is out of range ends only after its supervision timeout </summary>
    [Fact]
    public async Task ClosingAnAdapter_EndsTheConnectionsOfBothRolesAtOnce()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await ConnectBothRolesAsync(adapter, controller);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 4).WithWatchdog();

        closing.IsCompleted.ShouldBeFalse();
        foreach (ushort handle in (ushort[])[1, 2, 3, 4])
        {
            await controller.PushAsync(
                HciMessages.HciDisconnectionCompleteEvent(handle, HciCommandStatus.ConnectionTerminatedByLocalHost)
            );
        }
        await closing.WithWatchdog();
    }

    [Fact]
    public async Task ClosingAnAdapter_EndsItsLinksWithoutWaitingForAConnectThatStillRuns()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await HciAdapter.ConnectAsync(adapter, controller, handle: 1);
        controller.StartRecording();
        Task connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        await controller.PushAsync(HciAdapter.ConnectionComplete(2));
        // The link is up, and its peripheral does not answer the MTU exchange
        await controller.ReadAclAsync(Token);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 2).WithWatchdog();

        foreach (ushort handle in (ushort[])[1, 2])
        {
            await controller.PushAsync(
                HciMessages.HciDisconnectionCompleteEvent(handle, HciCommandStatus.ConnectionTerminatedByLocalHost)
            );
        }
        await closing.WithWatchdog();
        await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingAnAdapterWhoseControllerFellSilent_TakesNoLongerForMoreSetsAndConnections(
        bool isConnecting
    )
    {
        var time = new FakeTimeProvider();
        // Long compared with the steps of the time, so a busy machine does not count as another timeout
        TimeSpan timeout = TimeSpan.FromSeconds(20);
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, options => options.CommandTimeout = timeout);
        await ConnectBothRolesAsync(adapter, controller);
        for (var i = 0; i < 3; i++)
        {
            await adapter.Broadcaster.StartAdvertisingAsync(
                AdvertisingData.Empty,
                TimeSpan.FromMilliseconds(100),
                cancellationToken: Token
            );
        }
        Task connecting = Task.CompletedTask;
        if (isConnecting)
        {
            controller.StartRecording();
            connecting = adapter.Central.ConnectAsync(HciAdapter.Peer, cancellationToken: Token);
            await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Extended_Create_Connection_V1);
        }
        controller.Hold(HciOpCode.HCI_LE_SET_EXTENDED_ADVERTISING_ENABLE);
        controller.Hold(HciOpCode.HCI_LE_Create_Connection_Cancel);
        controller.Hold(HciOpCode.HCI_Disconnect);

        DateTimeOffset started = time.GetUtcNow();
        Task closing = adapter.DisposeAsync().AsTask();
        await HciAdapter.TimeOutAsync(closing, time);
        await closing.WithWatchdog();

        // Three for all sets and connections together: stopping the sets, removing them, and the driver's last attempt
        ((time.GetUtcNow() - started) / timeout).ShouldBeLessThan(4);
        controller.IsClosed.ShouldBeTrue();
        if (isConnecting)
            await Should.ThrowAsync<ObjectDisposedException>(connecting.WithWatchdog());
    }

    /// <summary> The app ended the connections already, but the controller refused to take their links down </summary>
    [Fact]
    public async Task ClosingAnAdapter_TriesOnceMoreToEndTheLinksThatStayedUp()
    {
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        await ConnectBothRolesAsync(adapter, controller);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [Refused]);
        await FailToDisconnectAllAsync(adapter);
        controller.StartRecording();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [FakeController.CommandStatus(HciOpCode.HCI_Disconnect)]);

        Task closing = adapter.DisposeAsync().AsTask();
        await controller.WaitForCommandAsync(HciOpCode.HCI_Disconnect, occurrence: 4).WithWatchdog();

        controller.IsClosed.ShouldBeFalse();
        foreach (ushort handle in (ushort[])[1, 2, 3, 4])
        {
            await controller.PushAsync(
                HciMessages.HciDisconnectionCompleteEvent(handle, HciCommandStatus.ConnectionTerminatedByLocalHost)
            );
        }
        await closing.WithWatchdog();
        controller.Commands.Count(opCode => opCode is HciOpCode.HCI_Disconnect).ShouldBe(4);
    }

    [Fact]
    public async Task ClosingAnAdapter_GivesUpALinkItCannotEndAfterOneMoreTry()
    {
        await using var controller = new FakeController();
        using var logs = new RecordingLoggerFactory();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, loggerFactory: logs);
        await ConnectBothRolesAsync(adapter, controller);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [Refused]);
        await FailToDisconnectAllAsync(adapter);
        controller.StartRecording();

        await adapter.DisposeAsync().AsTask().WithWatchdog();

        controller.Commands.Count(opCode => opCode is HciOpCode.HCI_Disconnect).ShouldBe(4);
        // The app got the exceptions; that log is for a link the app does not know
        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "UnownedLinkStaysUp");
    }

    private static HciMessage Refused =>
        FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed);

    private static async Task FailToDisconnectAllAsync(BleAdapter adapter)
    {
        foreach (ConnectedPeripheral connection in adapter.Central.Connections)
            await Should.ThrowAsync<BleException>(connection.DisconnectAsync(Token).WithWatchdog());
        foreach (ConnectedCentral central in adapter.Peripheral.ConnectedCentrals)
            await Should.ThrowAsync<BleException>(central.DisconnectAsync(Token).WithWatchdog());
    }

    /// <summary> Closing releases the controller while the handler still runs, so the request must not end its link later </summary>
    [Fact]
    public async Task ARequestThatOutlivesItsAdapter_LeavesNoUnobservedException()
    {
        var time = new FakeTimeProvider();
        await using var controller = new FakeController();
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new LocalGattServiceBuilder(0x180F);
        service.AddCharacteristic(0x2A19, GattProperty.Read, onRead: async (_, _) =>
        {
            started.SetResult();
            return await release.Task;
        });
        await adapter.Peripheral.AddServiceAsync(service, Token);
        var central = new FakeCentral(controller, 1);
        await central.ConnectAsync();
        // The service follows the GAP and GATT services, so its value has the handle 14
        await central.SendAsync(0x0A, 0x0E, 0x00);
        await started.Task.WithWatchdog();
        // The controller does not take the link down
        controller.Hold(HciOpCode.HCI_Disconnect);
        Task closing = adapter.DisposeAsync().AsTask();
        await Watchdog.UntilAsync(() => controller.IsClosed, step: () => time.Advance(TimeSpan.FromSeconds(1)));

        IReadOnlyList<Exception> unobserved = await UnobservedExceptions.FindAsync(
            async () =>
            {
                // The ATT timeout of the request
                time.Advance(TimeSpan.FromSeconds(30));
                closing.IsCompleted.ShouldBeFalse();
                // The answer that comes after the controller was released
                release.SetResult([1]);
                await closing.WithWatchdog();
            },
            exception => exception is ObjectDisposedException
        );

        unobserved.ShouldBeEmpty();
    }

    /// <summary> Connects to two peripherals and lets two centrals connect, on the handles 1 to 4 </summary>
    private static async Task ConnectBothRolesAsync(BleAdapter adapter, FakeController controller)
    {
        await HciAdapter.ConnectAsync(adapter, controller, handle: 1);
        controller.StartRecording();
        await HciAdapter.ConnectAsync(adapter, controller, handle: 2);
        await new FakeCentral(controller, 3).ConnectAsync();
        await new FakeCentral(controller, 4).ConnectAsync();
        controller.StartRecording();
    }
}
