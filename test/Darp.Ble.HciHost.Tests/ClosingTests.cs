using Darp.Ble.Gatt;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Verify;
using Darp.Ble.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> How long closing an adapter takes when peers or the controller do not answer </summary>
public sealed class ClosingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
            () =>
            {
                // The ATT timeout of the request
                time.Advance(TimeSpan.FromSeconds(30));
                return Task.CompletedTask;
            },
            exception => exception is ObjectDisposedException
        );

        unobserved.ShouldBeEmpty();
        closing.IsCompleted.ShouldBeFalse();
        release.SetResult([1]);
        await closing.WithWatchdog();
    }
}
