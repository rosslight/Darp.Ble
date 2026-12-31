using Darp.Ble.Data;
using Darp.Ble.Data.AssignedNumbers;
using Darp.Ble.Gap;
using Shouldly;

namespace Darp.Ble.Tests.Gap;

public sealed class GapAdvertisementTests
{
    private static readonly AdvertisingData FlagsAndServices = AdvertisingData.From([
        (AdTypes.Flags, [0x1A]),
        (AdTypes.CompleteListOf16BitServiceOrServiceClassUuids, [0xBB, 0xAA]),
    ]);

    internal static GapAdvertisement Create(AdvertisingData data, DateTimeOffset? timestamp = null) =>
        GapAdvertisement.Create(
            timestamp ?? DateTimeOffset.UnixEpoch,
            BleEventType.AdvInd,
            new BleAddress(BleAddressType.Public, (UInt48)0xAABBCCDDEEFF),
            Physical.Le1M,
            Physical.NotAvailable,
            AdvertisingSId.NoAdIProvided,
            TxPowerLevel.NotAvailable,
            (Rssi)(-40),
            PeriodicAdvertisingInterval.NoPeriodicAdvertising,
            BleAddress.NotAvailable,
            data
        );

    [Fact]
    public void EqualAdvertisements_HaveTheSameHashCode()
    {
        HashSet<IGapAdvertisement> seen = [Create(FlagsAndServices)];

        seen.Contains(Create(FlagsAndServices)).ShouldBeTrue();
    }

    [Fact]
    public void AdvertisementsWithOtherData_AreNotEqual()
    {
        GapAdvertisement other = Create(AdvertisingData.From([(AdTypes.Flags, [0x06])]));

        Create(FlagsAndServices).Equals(other).ShouldBeFalse();
    }
}
