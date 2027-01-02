using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Tests.Lifecycle;
using Shouldly;

namespace Darp.Ble.Tests.Advertising;

/// <summary> The lifecycle of advertising sets, at the driver boundary </summary>
public sealed class AdvertisingSetTests
{
    private static readonly AdvertisingParameters Slow = new();

    private static readonly AdvertisingParameters Fast = new()
    {
        MinPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(100),
        MaxPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(100),
    };

    private static readonly BleAddress OtherAddress = BleAddress.CreateRandomAddress((UInt48)0xC1_2233_4455);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly TestBroadcasterDriver _driver = new();

    [Fact]
    public async Task StartAdvertisingAsync_WhenStartingFails_DisposesTheNewSet()
    {
        await using BleAdapter adapter = await OpenAsync();
        _driver.Failing.Add("start");

        await Should.ThrowAsync<InvalidOperationException>(() => StartAsync(adapter));

        _driver.Sets.ShouldHaveSingleItem().Calls.ShouldBe(["stop", "dispose"]);
    }

    [Fact]
    public async Task ParametersAndAddress_CannotChangeWhileTheSetAdvertises()
    {
        await using BleAdapter adapter = await OpenAsync(Capabilities.SetRandomAddress);
        AdvertisingSet set = await StartAsync(adapter);
        BleAddress earlier = set.RandomAddress;

        await Should.ThrowAsync<InvalidOperationException>(() => set.SetAdvertisingParametersAsync(Fast, Token));
        await Should.ThrowAsync<InvalidOperationException>(() => set.SetRandomAddressAsync(OtherAddress, Token));

        set.RandomAddress.ShouldBe(earlier);
        _driver.Sets[0].Calls.ShouldBe(["start"]);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_RestartsASet_OnlyIfItAdvertised()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet advertising = await StartAsync(adapter);
        AdvertisingSet stopped = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        await advertising.SetAdvertisingParametersAndRestartAsync(Fast, Token);
        await stopped.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "parameters", "start"]);
        _driver.Sets[1].Calls.ShouldBe(["parameters"]);
        advertising.Parameters.ShouldBe(Fast);
    }

    [Theory]
    [InlineData("parameters", false)]
    [InlineData("start", true)]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenItIsRefused_LeavesTheSetStoppedWithWhatTheBackendTook(
        string refused,
        bool hasNewParameters
    )
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        await set.StartAsync(Token);
        _driver.Failing.Add(refused);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Fast, Token)
        );

        _driver.Failing.Clear();
        set.Parameters.ShouldBe(hasNewParameters ? Fast : Slow);
        // Only starts a set again that advertised
        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);
        _driver.Sets[0].Calls.Count(call => call is "start").ShouldBe(1);
        await set.StartAsync(Token);
        _driver.Sets[0].Calls[^1].ShouldBe("start");
    }

    [Fact]
    public async Task ASetTheBackendStopped_CanStartAgain()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await StartAsync(adapter);

        _driver.Sets[0].Sink.OnFailed(new BleException("The radio turned off"));
        await set.StartAsync(Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "start"]);
    }

    [Fact]
    public async Task SetAdvertisingDataAsync_WhenTheDriverRejectsIt_KeepsTheOldData()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await StartAsync(adapter);
        AdvertisingData data = AdvertisingData.Empty.WithCompleteLocalName("New");
        await set.SetAdvertisingDataAsync(data, Token);
        _driver.Failing.Add("data");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingDataAsync(AdvertisingData.Empty, Token)
        );

        set.Data.ShouldBe(data);
    }

    [Fact]
    public async Task CreateAdvertisingSetAsync_WithAMaximumShorterThanTheMinimum_Throws()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingParameters parameters = Slow with { MaxPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(500) };

        await Should.ThrowAsync<ArgumentException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(parameters, cancellationToken: Token)
        );
    }

    [Fact]
    public async Task DataLongerThan31Bytes_AreRejectedForALegacyType_BeforeTheyReachTheBackend()
    {
        AdvertisingParameters extended = Slow with { Type = BleEventType.None };
        AdvertisingData longest = AdvertisingData.From(new byte[31]);
        AdvertisingData tooLong = AdvertisingData.From(new byte[32]);
        await using BleAdapter adapter = await OpenAsync();
        BleBroadcaster broadcaster = adapter.Broadcaster;

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            broadcaster.CreateAdvertisingSetAsync(Slow, tooLong, cancellationToken: Token)
        );
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            broadcaster.CreateAdvertisingSetAsync(Slow, longest, tooLong, Token)
        );
        AdvertisingSet legacySet = await broadcaster.CreateAdvertisingSetAsync(Slow, longest, longest, Token);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => legacySet.SetAdvertisingDataAsync(tooLong, Token));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => legacySet.SetScanResponseDataAsync(tooLong, Token));
        AdvertisingSet extendedSet = await broadcaster.CreateAdvertisingSetAsync(
            extended,
            tooLong,
            cancellationToken: Token
        );
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            extendedSet.SetAdvertisingParametersAsync(Slow, Token)
        );
        await extendedSet.StartAsync(Token);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            extendedSet.SetAdvertisingParametersAndRestartAsync(Slow, Token)
        );

        _driver.Sets.Count.ShouldBe(2);
        _driver.Sets[0].Calls.ShouldBeEmpty();
        // It stays on air
        _driver.Sets[1].Calls.ShouldBe(["start"]);
    }

    [Fact]
    public async Task SetRandomAddressAsync_NeedsTheCapability()
    {
        await using BleAdapter fixedAddress = await OpenAsync();
        AdvertisingSet fixedSet = await fixedAddress.Broadcaster.CreateAdvertisingSetAsync(
            Slow,
            cancellationToken: Token
        );
        await using BleAdapter adapter = await OpenAsync(Capabilities.SetRandomAddress);
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        await Should.ThrowAsync<NotSupportedException>(() => fixedAddress.SetRandomAddressAsync(OtherAddress, Token));
        await Should.ThrowAsync<NotSupportedException>(() => fixedSet.SetRandomAddressAsync(OtherAddress, Token));
        await adapter.SetRandomAddressAsync(OtherAddress, Token);
        await set.SetRandomAddressAsync(OtherAddress, Token);

        adapter.RandomAddress.ShouldBe(OtherAddress);
        set.RandomAddress.ShouldBe(OtherAddress);
    }

    [Fact]
    public async Task DisposingTheAdapter_StopsAndDisposesItsSets()
    {
        BleAdapter adapter = await OpenAsync();
        AdvertisingSet advertising = await StartAsync(adapter);
        AdvertisingSet stopped = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        await adapter.DisposeAsync();
        await advertising.DisposeAsync();

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "dispose"]);
        _driver.Sets[1].Calls.ShouldBe(["dispose"]);
        await Should.ThrowAsync<ObjectDisposedException>(() => stopped.StartAsync(Token));
        await Should.ThrowAsync<ObjectDisposedException>(() => StartAsync(adapter));
    }

    [Fact]
    public async Task DisposingTheAdapter_WaitsForASetThatIsBeingCreated_AndDisposesIt()
    {
        BleAdapter adapter = await OpenAsync();
        _driver.HoldCreation = new TaskCompletionSource();
        Task<AdvertisingSet> creating = StartAsync(adapter);

        Task disposing = adapter.DisposeAsync().AsTask();

        disposing.IsCompleted.ShouldBeFalse();
        _driver.HoldCreation.SetResult();
        await Should.ThrowAsync<ObjectDisposedException>(creating);
        await disposing;
        _driver.Sets.ShouldHaveSingleItem().Calls.ShouldBe(["dispose"]);
    }

    private static Task<AdvertisingSet> StartAsync(BleAdapter adapter) =>
        adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );

    private async Task<BleAdapter> OpenAsync(Capabilities features = Capabilities.None)
    {
        var driver = new TestAdapterDriver { Features = features, Broadcaster = _driver };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(driver)));
        return await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
    }
}
