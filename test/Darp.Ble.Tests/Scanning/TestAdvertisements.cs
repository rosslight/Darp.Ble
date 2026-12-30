using System.Collections.Concurrent;
using Darp.Ble.Data;
using Darp.Ble.Gap;

namespace Darp.Ble.Tests.Scanning;

/// <summary> Advertisements for tests at the observer driver boundary </summary>
internal static class TestAdvertisements
{
    private static readonly ConcurrentDictionary<byte, IGapAdvertisement> Advertisements = new();

    /// <summary> One advertisement per number, the same instance each time, so assertions can compare references </summary>
    public static IGapAdvertisement Get(byte number) => Advertisements.GetOrAdd(number, address => Create(address));

    public static GapAdvertisement Create(
        byte address,
        BleEventType eventType = BleEventType.AdvNonConnInd,
        AdvertisingData? data = null
    ) =>
        GapAdvertisement.Create(
            DateTimeOffset.UnixEpoch,
            eventType,
            new BleAddress(BleAddressType.Public, (UInt48)address),
            Physical.Le1M,
            Physical.NotAvailable,
            AdvertisingSId.NoAdIProvided,
            TxPowerLevel.NotAvailable,
            (Rssi)(-50),
            PeriodicAdvertisingInterval.NoPeriodicAdvertising,
            BleAddress.NotAvailable,
            data ?? AdvertisingData.Empty
        );
}
