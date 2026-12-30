using System.Runtime.CompilerServices;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;
using Darp.Ble.Hci.Payload.Event;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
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
