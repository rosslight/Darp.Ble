using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Tests.Scanning;
using Shouldly;

namespace Darp.Ble.Tests.Gap;

/// <summary> What an app does with the advertisements of a scan: filter them, give them data of its own, compare them </summary>
public sealed class AdvertisementStreamTests
{
    private static readonly AdvertisingData HeartRate = AdvertisingData.Empty.WithCompleteListOfServiceUuids(0x180D);
    private static readonly IGapAdvertisement Sensor = TestAdvertisements.Create(1, BleEventType.AdvInd, HeartRate);
    private static readonly IGapAdvertisement Beacon = TestAdvertisements.Create(2, BleEventType.AdvNonConnInd);
    private static readonly IGapAdvertisement ScanResponse = TestAdvertisements.Create(
        1,
        BleEventType.AdvInd | BleEventType.ScanResponse
    );

    [Fact]
    public async Task WhereService_KeepsAdvertisementsListingTheService_InWhateverWidth()
    {
        (await KeptAsync(all => all.WhereService((ushort)0x180D))).ShouldBe([Sensor]);
        (await KeptAsync(all => all.WhereService(BleUuid.FromGuid(((BleUuid)0x180D).Value)))).ShouldBe([Sensor]);
    }

    [Fact]
    public async Task WhereAddress_ComparesTheType_UnlessTheAddressHasNone()
    {
        // An address parsed from text does not tell its type
        BleAddress parsed = BleAddress.Parse("00:00:00:00:00:01", provider: null);

        (await KeptAsync(all => all.WhereAddress(parsed))).ShouldBe([Sensor, ScanResponse]);
        (await KeptAsync(all => all.WhereAddress(0x01UL))).ShouldBe([Sensor, ScanResponse]);
        (await KeptAsync(all => all.WhereAddress(Sensor.Address))).ShouldBe([Sensor, ScanResponse]);
        (await KeptAsync(all => all.WhereAddress(BleAddress.CreateRandomAddress(parsed.Value)))).ShouldBeEmpty();
    }

    [Fact]
    public async Task EventFilters_KeepTheirEventType()
    {
        (await KeptAsync(all => all.WhereConnectable())).ShouldBe([Sensor, ScanResponse]);
        (await KeptAsync(all => all.WhereScanResponse())).ShouldBe([ScanResponse]);
        (await KeptAsync(all => all.WhereType(BleEventType.AdvNonConnInd))).ShouldBe([Beacon]);
    }

    [Fact]
    public async Task OfUserData_KeepsTheAdvertisementsWhoseDataIsOfTheType()
    {
        IGapAdvertisement<Animal> typed = Beacon.WithUserData<Animal>(new Dog());
        IGapAdvertisement[] all =
        [
            Beacon,
            Beacon.WithUserData("text"),
            Beacon.WithUserData<string?>(null),
            Sensor.WithUserData<object>(42),
            Beacon.WithUserData(43),
            Beacon.WithUserData(new Dog()),
            Beacon.WithUserData(new Animal()),
            typed,
        ];

        IGapAdvertisement<int>[] numbers = await all.ToAsyncEnumerable().OfUserData<int>().ToArrayAsync(Token);
        IGapAdvertisement<Animal>[] animals = await all.ToAsyncEnumerable().OfUserData<Animal>().ToArrayAsync(Token);

        numbers.Select(number => number.UserData).ShouldBe([42, 43]);
        (numbers[0].Address, numbers[0].EventType, numbers[0].Data).ShouldBe(
            (Sensor.Address, Sensor.EventType, Sensor.Data)
        );
        animals.Select(animal => animal.UserData.GetType()).ShouldBe([typeof(Dog), typeof(Animal), typeof(Dog)]);
        animals[2].ShouldBeSameAs(typed);
        (await all.ToAsyncEnumerable().OfUserData<ICreature>().CountAsync(Token)).ShouldBe(2);
        (await all.ToAsyncEnumerable().OfUserData<string>().CountAsync(Token)).ShouldBe(1);
        (await all.ToAsyncEnumerable().OfUserData<int?>().CountAsync(Token)).ShouldBe(2);
    }

    [Fact]
    public async Task CastUserData_ThrowsAtTheFirstAdvertisementWhoseDataIsNotOfTheType()
    {
        foreach (
            IGapAdvertisement other in new[] { Beacon, Beacon.WithUserData("text"), Beacon.WithUserData<int?>(null) }
        )
        {
            await using IAsyncEnumerator<IGapAdvertisement<int>> numbers = new[]
            {
                Beacon.WithUserData<object>(42),
                other,
            }
                .ToAsyncEnumerable()
                .CastUserData<int>()
                .GetAsyncEnumerator(Token);

            (await numbers.MoveNextAsync()).ShouldBeTrue();
            numbers.Current.UserData.ShouldBe(42);
            await Should.ThrowAsync<InvalidCastException>(async () => await numbers.MoveNextAsync());
        }
    }

    [Fact]
    public void EqualAdvertisements_AreOneInASet()
    {
        HashSet<IGapAdvertisement> seen = [TestAdvertisements.Create(1, data: HeartRate)];

        seen.ShouldContain(TestAdvertisements.Create(1, data: HeartRate));
        seen.ShouldNotContain(TestAdvertisements.Create(1));
        seen.ShouldNotContain(TestAdvertisements.Create(2, data: HeartRate));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<IGapAdvertisement[]> KeptAsync(
        Func<IAsyncEnumerable<IGapAdvertisement>, IAsyncEnumerable<IGapAdvertisement>> filter
    )
    {
        IGapAdvertisement[] all = [Sensor, Beacon, ScanResponse];
        return await filter(all.ToAsyncEnumerable()).ToArrayAsync(Token);
    }

    private interface ICreature;

    private class Animal;

    private sealed class Dog : Animal, ICreature;
}
