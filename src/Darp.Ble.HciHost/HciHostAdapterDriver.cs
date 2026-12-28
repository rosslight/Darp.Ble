using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Hci;
using Darp.Ble.Hci.Payload.Command;
using Darp.Ble.Hci.Payload.Result;
using Darp.Ble.HciHost.Connections;
using Darp.Ble.HciHost.Gap;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.HciHost;

/// <summary> An opened HCI controller; owns the device and its transport </summary>
internal sealed class HciHostAdapterDriver : IBleAdapterDriver
{
    private readonly HciDevice _device;

    private readonly HciHostObserverDriver _observer;
    private readonly HciHostBroadcasterDriver _broadcaster;
    private readonly HciHostCentralDriver _central;
    private readonly HciHostPeripheralDriver _peripheral;

    private HciHostAdapterDriver(
        HciDevice device,
        bool includeGattService,
        int maxAdvertisingDataLength,
        int numberOfAdvertisingSets,
        ILoggerFactory loggerFactory
    )
    {
        _device = device;
        Failed = FailedAsync(device);
        _observer = new HciHostObserverDriver(device);
        _central = new HciHostCentralDriver(device, _observer, loggerFactory.CreateLogger<HciHostCentralDriver>());
        _broadcaster = new HciHostBroadcasterDriver(
            device,
            maxAdvertisingDataLength,
            numberOfAdvertisingSets,
            () => RandomAddress,
            loggerFactory.CreateLogger<HciHostBroadcasterDriver>()
        );
        _peripheral = new HciHostPeripheralDriver(
            device,
            includeGattService,
            loggerFactory.CreateLogger<HciHostPeripheralDriver>()
        );
    }

    private static async Task<BleException> FailedAsync(HciDevice device) =>
        LossBy(await device.Host.Over.ConfigureAwait(false));

    private static BleException LossBy(Exception failure) =>
        new($"The connection to the HCI controller is lost: {failure.Message}", failure);

    /// <summary> Resets the controller, reads what it can do and sets the random address </summary>
    public static async Task<HciHostAdapterDriver> OpenAsync(
        HciDevice device,
        bool includeGattService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        await device.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await device.ChangeRandomAddressAsync(device.Address, cancellationToken).ConfigureAwait(false);
        HciLeReadMaximumAdvertisingDataLengthResult maxDataLength = await device
            .RunAsync<HciLeReadMaximumAdvertisingDataLengthCommand, HciLeReadMaximumAdvertisingDataLengthResult>(
                default,
                "read the maximum advertising data length",
                cancellationToken
            )
            .ConfigureAwait(false);
        HciLeReadNumberOfSupportedAdvertisingSetsResult sets = await device
            .RunAsync<
                HciLeReadNumberOfSupportedAdvertisingSetsCommand,
                HciLeReadNumberOfSupportedAdvertisingSetsResult
            >(default, "read the number of advertising sets", cancellationToken)
            .ConfigureAwait(false);
        // A command that was sent is awaited, so the caller may have given up meanwhile
        cancellationToken.ThrowIfCancellationRequested();
        return new HciHostAdapterDriver(
            device,
            includeGattService,
            maxDataLength.MaxAdvertisingDataLength,
            sets.NumSupportedAdvertisingSets,
            loggerFactory
        );
    }

    public Task<BleException>? Failed { get; }

    public BleException? Loss => _device.Host.Session.Failure is { } failure ? LossBy(failure) : null;

    public Capabilities Features => Capabilities.SetRandomAddress | Capabilities.SetGapIdentity;

    public IObserverDriver? Observer => _observer;

    public IBroadcasterDriver? Broadcaster => _broadcaster;

    public ICentralDriver? Central => _central;

    public IPeripheralDriver? Peripheral => _peripheral;

    public BleAddress RandomAddress => BleAddress.CreateRandomAddress((Data.UInt48)_device.Address);

    public Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken) =>
        _device.ChangeRandomAddressAsync(address.Value, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        // At the same time as the sets, so a silent controller delays closing once and not for both
        _central.RetryTakeDowns();
        try
        {
            // First, as it may still send commands
            await _broadcaster.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // Also when that failed, or links and the transport would stay open
            try
            {
                // After the sets are removed, so a link that comes up meanwhile is taken down too
                await _central.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _observer.Dispose();
                _peripheral.Dispose();
                await _device.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
