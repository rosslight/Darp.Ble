using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Advertising;

/// <summary> The lifecycle of advertising sets, at the driver boundary </summary>
public sealed class BleBroadcasterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly AdvertisingParameters Slow = new()
    {
        MinPrimaryAdvertisingInterval = TimeSpan.FromSeconds(1),
        MaxPrimaryAdvertisingInterval = TimeSpan.FromSeconds(1),
    };

    private static readonly AdvertisingParameters Fast = new()
    {
        MinPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(100),
        MaxPrimaryAdvertisingInterval = TimeSpan.FromMilliseconds(100),
    };

    private readonly TestBroadcasterDriver _driver = new();

    [Fact]
    public async Task CreateAdvertisingSetAsync_CreatesAStoppedSet()
    {
        await using BleAdapter adapter = await OpenAsync();

        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        _driver.Sets.ShouldHaveSingleItem().Calls.ShouldBeEmpty();
        set.Parameters.ShouldBe(Slow);
        set.Data.ShouldBe(AdvertisingData.Empty);
    }

    [Fact]
    public async Task StartAdvertisingAsync_WhenStartingFails_DisposesTheNewSet()
    {
        await using BleAdapter adapter = await OpenAsync();
        _driver.Failing.Add("start");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            adapter.Broadcaster.StartAdvertisingAsync(
                AdvertisingData.Empty,
                TimeSpan.FromSeconds(1),
                cancellationToken: Token
            )
        );

        _driver.Sets.ShouldHaveSingleItem().Calls.ShouldBe(["stop", "dispose"]);
    }

    [Fact]
    public async Task StartAdvertisingAsync_WhenRemovingTheSetFailsToo_ThrowsWhyItDidNotStart()
    {
        await using BleAdapter adapter = await OpenAsync();
        _driver.Failing.UnionWith(["start", "dispose"]);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            adapter.Broadcaster.StartAdvertisingAsync(
                AdvertisingData.Empty,
                TimeSpan.FromSeconds(1),
                cancellationToken: Token
            )
        );

        exception.Message.ShouldBe("The controller rejected start");
    }

    [Fact]
    public async Task SetAdvertisingParametersAsync_WhileAdvertising_Throws()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );

        await Should.ThrowAsync<InvalidOperationException>(() => set.SetAdvertisingParametersAsync(Fast, Token));

        _driver.Sets[0].Calls.ShouldBe(["start"]);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_RestartsASetThatAdvertised()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "parameters", "start"]);
        set.Parameters.ShouldBe(Fast);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_LeavesAStoppedSetStopped()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        _driver.Sets[0].Calls.ShouldBe(["parameters"]);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASetThatNeverStartsAgain_StillCloses(bool closesAdapter)
    {
        // Not disposed at the end, which would hang where this test fails
        BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        _driver.Sets[0].StartHangs = true;
        using var cancellation = new CancellationTokenSource();
        Task changing = set.SetAdvertisingParametersAndRestartAsync(Fast, cancellation.Token);
        await cancellation.CancelAsync();
        // The caller cannot end it once it began
        changing.IsCompleted.ShouldBeFalse();

        await (closesAdapter ? adapter.DisposeAsync() : set.DisposeAsync()).AsTask().WithWatchdog();

        await Should.ThrowAsync<ObjectDisposedException>(changing.WithWatchdog());
        _driver.Sets[0].Calls[^2..].ShouldBe(["stop", "dispose"]);
    }

    /// <summary> Closing ends the change; the app's code after it closes too, as <c>await using</c> does </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASetThatClosesDuringAChange_CanBeClosedByTheCodeAfterTheChangeToo(bool closesAdapter)
    {
        // Not disposed at the end, which would hang where this test fails
        BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        var starts = 0;
        _driver.Sets[0].OnStarting = () => Interlocked.Increment(ref starts);
        _driver.Sets[0].StartHangs = true;
        Task app = Task.Run(ChangeAndCloseAsync, Token);
        await Watchdog.UntilAsync(() => Volatile.Read(ref starts) is 1);

        await Task.Run(CloseAsync, Token).WithWatchdog();

        await app.WithWatchdog();
        _driver.Sets[0].Calls[^2..].ShouldBe(["stop", "dispose"]);

        Task CloseAsync() => closesAdapter ? adapter.DisposeAsync().AsTask() : set.DisposeAsync().AsTask();

        async Task ChangeAndCloseAsync()
        {
            try
            {
                await set.SetAdvertisingParametersAndRestartAsync(Fast, Token).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { }
            await CloseAsync().ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task SetAdvertisingParametersAsync_AfterAFailedStart_StopsTheSetFirst_ButOnlyOnce()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        _driver.Failing.Add("start");
        await Should.ThrowAsync<InvalidOperationException>(() => set.StartAsync(Token));

        await set.SetAdvertisingParametersAsync(Fast, Token);
        await set.SetAdvertisingParametersAsync(Slow, Token);

        _driver.Sets[0].Calls.ShouldBe(["stop", "parameters", "parameters"]);
    }

    [Fact]
    public async Task StartAsync_AfterAFailedStop_StopsTheSetFirst()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await CreateWithFailedStopAsync(adapter);

        await set.StartAsync(Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "start"]);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_AfterAFailedStop_LeavesTheSetStopped()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await CreateWithFailedStopAsync(adapter);

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "parameters"]);
    }

    [Fact]
    public async Task StartAsync_WhenTheBackendReportedTheEndAfterAFailedStop_StopsTheSetFirst()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await CreateWithFailedStopAsync(adapter);

        _driver.Sets[0].Sink.OnFailed(new BleException("The radio turned off"));
        await set.StartAsync(Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "start"]);
    }

    [Fact]
    public async Task StartAsync_AfterTheBackendStoppedTheSet_StartsItAgain()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = _driver.Sets.ShouldHaveSingleItem();

        driver.Sink.OnFailed(new BleException("The radio turned off"));
        await set.StartAsync(Token);

        driver.Calls.ShouldBe(["start", "stop", "start"]);
    }

    [Fact]
    public async Task AnErrorOfASetThatStoppedAfterAChange_IsNoFailureOfItsAdvertising()
    {
        var logs = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory: logs);
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        await set.StartAsync(Token);
        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);
        await set.StopAsync(Token);

        _driver.Sets.ShouldHaveSingleItem().Sink.OnFailed(new BleException("The radio turned off"));

        logs.Entries.ShouldNotContain(entry => entry.EventId.Name == "AdvertisingFailed");
    }

    [Fact]
    public async Task SetAdvertisingDataAsync_WhenTheDriverRejectsIt_KeepsTheOldData()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        _driver.Failing.Add("data");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingDataAsync(AdvertisingData.Empty.WithCompleteLocalName("New"), Token)
        );

        set.Data.ShouldBe(AdvertisingData.Empty);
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
    public async Task DisposingTheAdapter_StopsAndDisposesItsSets()
    {
        BleAdapter adapter = await OpenAsync();
        AdvertisingSet advertising = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        AdvertisingSet stopped = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        await adapter.DisposeAsync();
        await advertising.DisposeAsync();

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "dispose"]);
        _driver.Sets[1].Calls.ShouldBe(["dispose"]);
        await Should.ThrowAsync<ObjectDisposedException>(() => stopped.StartAsync(Token));
        await Should.ThrowAsync<ObjectDisposedException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token)
        );
    }

    [Fact]
    public async Task SetRandomAddressAsync_WithoutTheCapability_ThrowsNotSupportedException()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        var address = new BleAddress(BleAddressType.Random, (UInt48)0xC1_2233_4455);

        await Should.ThrowAsync<NotSupportedException>(() => adapter.SetRandomAddressAsync(address, Token));
        await Should.ThrowAsync<NotSupportedException>(() => set.SetRandomAddressAsync(address, Token));
    }

    [Fact]
    public async Task SetRandomAddressAsync_WithTheCapability_ChangesTheAddress()
    {
        await using BleAdapter adapter = await OpenAsync(Capabilities.SetRandomAddress);
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        var address = new BleAddress(BleAddressType.Random, (UInt48)0xC1_2233_4455);

        await adapter.SetRandomAddressAsync(address, Token);
        await set.SetRandomAddressAsync(address, Token);

        adapter.RandomAddress.ShouldBe(address);
        set.RandomAddress.ShouldBe(address);
    }

    [Fact]
    public async Task SetRandomAddressAsync_WhileAdvertising_Throws_AndTheSetKeepsItsAddress()
    {
        await using BleAdapter adapter = await OpenAsync(Capabilities.SetRandomAddress);
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        BleAddress earlier = set.RandomAddress;

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetRandomAddressAsync(new BleAddress(BleAddressType.Random, (UInt48)0xC1_2233_4455), Token)
        );

        set.RandomAddress.ShouldBe(earlier);
        _driver.Sets[0].Calls.ShouldBe(["start"]);
    }

    [Fact]
    public async Task DisposingTheAdapter_WaitsForAnAddressChangeInFlight()
    {
        var adapterDriver = new TestAdapterDriver
        {
            Features = Capabilities.SetRandomAddress,
            HoldAddressChange = new TaskCompletionSource(),
        };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(adapterDriver)));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        BleAdapter adapter = await adapters[0].OpenAsync(Token);
        Task changing = adapter.SetRandomAddressAsync(
            new BleAddress(BleAddressType.Random, (UInt48)0xC1_2233_4455),
            Token
        );

        Task disposing = adapter.DisposeAsync().AsTask();

        disposing.IsCompleted.ShouldBeFalse();
        adapterDriver.DisposeCount.ShouldBe(0);
        adapterDriver.HoldAddressChange?.SetResult();
        await Task.WhenAll(changing, disposing);
        adapterDriver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task Broadcaster_WhenTheAdapterCannotAdvertise_ThrowsNotSupportedException()
    {
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(new TestAdapterDriver())));
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        await using BleAdapter adapter = await adapters[0].OpenAsync(Token);

        Should.Throw<NotSupportedException>(() => adapter.Broadcaster);
    }

    [Fact]
    public async Task DisposingTheAdapter_WaitsForASetThatIsBeingCreated_AndDisposesIt()
    {
        (BleAdapter adapter, TestAdapterDriver adapterDriver) = await OpenWithDriverAsync();
        _driver.HoldCreation = new TaskCompletionSource();
        Task<AdvertisingSet> creating = adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);

        Task disposing = adapter.DisposeAsync().AsTask();

        disposing.IsCompleted.ShouldBeFalse();
        _driver.HoldCreation.SetResult();
        await Should.ThrowAsync<ObjectDisposedException>(() => creating);
        await disposing;
        _driver.Sets.ShouldHaveSingleItem().Calls.ShouldBe(["dispose"]);
        adapterDriver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task DisposingTheAdapter_WaitsForASetThatIsBeingDisposed()
    {
        (BleAdapter adapter, TestAdapterDriver adapterDriver) = await OpenWithDriverAsync();
        AdvertisingSet set = await adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token);
        TestAdvertisingSetDriver setDriver = _driver.Sets[0];
        setDriver.HoldDisposal = new TaskCompletionSource();
        Task disposingSet = set.DisposeAsync().AsTask();

        Task disposingAdapter = adapter.DisposeAsync().AsTask();

        disposingAdapter.IsCompleted.ShouldBeFalse();
        adapterDriver.DisposeCount.ShouldBe(0);
        setDriver.HoldDisposal.SetResult();
        await Task.WhenAll(disposingSet, disposingAdapter);
        adapterDriver.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task WhileTheAdapterShutsDown_NothingNewStarts()
    {
        var observer = new Scanning.TestObserverDriver { HoldStop = new TaskCompletionSource() };
        BleAdapter adapter = await OpenAsync(Capabilities.SetRandomAddress, observer);
        await using IAsyncEnumerator<Darp.Ble.Gap.IGapAdvertisement> scan = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        ValueTask<bool> scanning = scan.MoveNextAsync();

        Task disposing = adapter.DisposeAsync().AsTask();

        disposing.IsCompleted.ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(() =>
            adapter.Broadcaster.CreateAdvertisingSetAsync(Slow, cancellationToken: Token)
        );
        await Should.ThrowAsync<ObjectDisposedException>(() =>
            adapter.SetRandomAddressAsync(new BleAddress(BleAddressType.Random, (UInt48)0xC1_2233_4455), Token)
        );
        observer.HoldStop.SetResult();
        await disposing;
        (await scanning).ShouldBeFalse();
    }

    /// <summary> An app may create and dispose sets for as long as the adapter is open </summary>
    [Fact]
    public async Task ADisposedSet_IsForgotten()
    {
        await using BleAdapter adapter = await MockBle.OpenAdapterAsync(cancellationToken: Token);
        WeakReference set = await CreateAndDisposeAsync(adapter);

        for (var i = 0; i < 10 && set.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(TimeSpan.FromMilliseconds(10), Token);
        }

        set.IsAlive.ShouldBeFalse();
    }

    private static async Task<WeakReference> CreateAndDisposeAsync(BleAdapter adapter)
    {
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: Token
        );
        await set.DisposeAsync();
        return new WeakReference(set);
    }

    /// <summary> A set that advertised until a stop failed; the next stop works </summary>
    private async Task<AdvertisingSet> CreateWithFailedStopAsync(BleAdapter adapter)
    {
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        _driver.Failing.Add("stop");
        await Should.ThrowAsync<InvalidOperationException>(() => set.StopAsync(Token));
        _driver.Failing.Clear();
        return set;
    }

    private async Task<BleAdapter> OpenAsync(
        Capabilities features = Capabilities.None,
        Scanning.TestObserverDriver? observer = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null
    ) => (await OpenWithDriverAsync(features, observer, loggerFactory, timeProvider)).Adapter;

    private async Task<(BleAdapter Adapter, TestAdapterDriver Driver)> OpenWithDriverAsync(
        Capabilities features = Capabilities.None,
        Scanning.TestObserverDriver? observer = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null
    )
    {
        var adapterDriver = new TestAdapterDriver
        {
            Features = features,
            Broadcaster = _driver,
            Observer = observer,
        };
        var manager = new BleManager(
            builder => builder.AddBackend(new TestBackend(adapterDriver)),
            loggerFactory,
            timeProvider
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return (await adapters[0].OpenAsync(Token), adapterDriver);
    }
}
