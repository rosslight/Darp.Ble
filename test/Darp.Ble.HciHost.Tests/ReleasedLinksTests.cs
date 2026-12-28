using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Connections;
using Darp.Ble.HciHost.Gap;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> An adapter that stays open for long keeps nothing of the links that ended </summary>
public sealed class ReleasedLinksTests
{
    private const ushort Handle = 0x0001;

    // The asynchronous methods of a test keep their locals; what must be collected is only used in methods of its own
    private static readonly AsyncLocal<object?> CallerState = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(HciLeConnectionRole.Central)]
    [InlineData(HciLeConnectionRole.Peripheral)]
    internal async Task AConnectionThatEnded_IsNotKept(HciLeConnectionRole role)
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        controller.Answer(HciOpCode.HCI_Disconnect, _ =>
            [
                FakeController.CommandStatus(HciOpCode.HCI_Disconnect),
                HciMessages.HciDisconnectionCompleteEvent(Handle, HciCommandStatus.ConnectionTerminatedByLocalHost),
            ]
        );

        WeakReference connection = await ConnectAndDisconnectAsync(adapter, controller, role);

        await ShouldBeCollectedAsync(connection);
    }

    /// <summary> The link stays up, so its driver goes on to wait for the end </summary>
    [Fact]
    public async Task DisconnectsThatFailed_KeepNothingOfTheirCallers()
    {
        await using var controller = new FakeController();
        await using BleAdapter adapter = await HciAdapter.OpenAsync(controller);
        ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [Refused]);

        WeakReference first = await FailToDisconnectAsync(connection);
        WeakReference second = await FailToDisconnectAsync(connection);

        await ShouldBeCollectedAsync(first);
        await ShouldBeCollectedAsync(second);
    }

    /// <summary> The driver keeps a link nobody waited for while it stays up, for another try when the adapter closes </summary>
    [Fact]
    public async Task ALateLinkThatWentDownAfterItsDisconnectFailed_IsNotKept()
    {
        const ushort nextHandle = 0x0002;
        await using var controller = new FakeController();
        controller.Answer(HciOpCode.HCI_Disconnect, _ => [Refused]);
        using var stayedUp = new SemaphoreSlim(0);
        using var logger = new RecordingLoggerFactory(onLog: entry =>
        {
            if (entry.EventId.Name is "UnownedLinkStaysUp")
                stayedUp.Release();
        });
        await using var device = new HciDevice(
            controller,
            HciAdapter.Address.Value,
            HciSettings.Default,
            TimeProvider.System,
            null
        );
        await device.InitializeAsync(Token);
        using var observer = new HciHostObserverDriver(device);
        await using var central = new HciHostCentralDriver(
            device,
            observer,
            logger.CreateLogger<HciHostCentralDriver>()
        );
        await controller.PushAsync(HciAdapter.ConnectionComplete(Handle));
        WeakReference link = LinkOf(device);
        await stayedUp.WaitAsync(Token).WithWatchdog();
        await controller.PushAsync(HciMessages.HciDisconnectionCompleteEvent(Handle));

        await controller.PushAsync(HciAdapter.ConnectionComplete(nextHandle));
        await stayedUp.WaitAsync(Token).WithWatchdog();

        await ShouldBeCollectedAsync(link);
    }

    private static HciMessage Refused =>
        FakeController.CommandStatus(HciOpCode.HCI_Disconnect, HciCommandStatus.CommandDisallowed);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ConnectAndDisconnectAsync(
        BleAdapter adapter,
        FakeController controller,
        HciLeConnectionRole role
    )
    {
        if (role is HciLeConnectionRole.Central)
        {
            ConnectedPeripheral connection = await HciAdapter.ConnectAsync(adapter, controller, Handle);
            await connection.DisconnectAsync(Token).WithWatchdog();
            return new WeakReference(connection);
        }
        await new FakeCentral(controller, Handle).ConnectAsync();
        await Watchdog.UntilAsync(() => adapter.Peripheral.ConnectedCentrals.Count == 1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals[0];
        await central.DisconnectAsync(Token).WithWatchdog();
        return new WeakReference(central);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> FailToDisconnectAsync(ConnectedPeripheral connection)
    {
        var state = new object();
        // Flows into everything the disconnect starts, and ends with this method for the test
        CallerState.Value = state;
        await Should.ThrowAsync<BleException>(connection.DisconnectAsync(Token).WithWatchdog());
        return new WeakReference(state);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LinkOf(HciDevice device)
    {
        device.TryGetConnection(Handle, out AclConnection? link).ShouldBeTrue();
        return new WeakReference(link);
    }

    private static Task ShouldBeCollectedAsync(WeakReference reference) =>
        // Other threads may still be leaving the code that used it
        Watchdog.UntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !reference.IsAlive;
        });
}
