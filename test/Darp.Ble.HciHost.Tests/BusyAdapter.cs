using Darp.Ble.Connections;
using Darp.Ble.Gap;
using Darp.Ble.Hci.Package;
using Darp.Ble.HciHost.Tests.Fakes;
using Darp.Ble.Testing;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Darp.Ble.HciHost.Tests;

/// <summary> An adapter with all that its end has to end too: a link of each role, a scan and an advertising set </summary>
/// <param name="Adapter"> The adapter; the test closes it </param>
/// <param name="Peripheral"> The peripheral it connected to, on the handle 1 </param>
/// <param name="Central"> The central that connected to it, on the handle 2 </param>
/// <param name="Set"> A set that advertises </param>
/// <param name="Scan"> Completes when a running scan ends normally, and fails with it </param>
internal sealed record BusyAdapter(
    BleAdapter Adapter,
    ConnectedPeripheral Peripheral,
    ConnectedCentral Central,
    AdvertisingSet Set,
    Task Scan
)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary> Opens the adapter; the controller then records from here on </summary>
    public static async Task<BusyAdapter> OpenAsync(
        FakeController controller,
        TimeProvider? time = null,
        ILoggerFactory? logs = null
    )
    {
        BleAdapter adapter = await HciAdapter.OpenAsync(controller, time, loggerFactory: logs);
        ConnectedPeripheral peripheral = await HciAdapter.ConnectAsync(adapter, controller, handle: 1);
        await new FakeCentral(controller, 2).ConnectAsync();
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.ShouldHaveSingleItem();
        AdvertisingSet set = await AdvertiseAsync(adapter);
        Task scan = ScanAsync(adapter);
        await controller.WaitForCommandAsync(HciOpCode.HCI_LE_Set_Extended_Scan_Enable);
        // Gets its turn once the scan has started
        await adapter.SetRandomAddressAsync(HciAdapter.Address, Token);
        controller.StartRecording();
        return new BusyAdapter(adapter, peripheral, central, set, scan);
    }

    public static Task<AdvertisingSet> AdvertiseAsync(BleAdapter adapter) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: Token
        );

    /// <summary> Scans until the scan ends by itself, or the token is cancelled </summary>
    public static async Task ScanAsync(BleAdapter adapter, CancellationToken? cancellationToken = null)
    {
        await foreach (IGapAdvertisement _ in adapter.Observer.ScanAsync(cancellationToken ?? Token)) { }
    }
}
