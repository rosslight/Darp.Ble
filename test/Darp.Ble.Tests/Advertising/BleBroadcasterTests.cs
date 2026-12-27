using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Microsoft.Extensions.Logging;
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

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenItCannotGoOnAsBeforeEither_LeavesTheSetStopped()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory: loggerFactory);
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        _driver.Failing.Add("start");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Fast, Token)
        );
        _driver.Failing.Clear();
        await set.StartAsync(Token);

        // Starting with the earlier parameters fails too
        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "parameters", "stop", "parameters", "stop", "start"]);
        set.Parameters.MinPrimaryAdvertisingInterval.ShouldBe(TimeSpan.FromSeconds(1));
        loggerFactory.Entries.Count(entry => entry.EventId.Id == 1205).ShouldBe(1);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenACentralConnectsBeforeTheStartFails_LeavesTheSetStopped()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        AdvertisingParameters earlier = set.Parameters;
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        _driver.Failing.Add("start");
        driver.OnStarting = () =>
        {
            driver.Sink.OnStoppedByConnection(
                new Connections.TestCentralConnection(BleAddress.NewRandomStaticAddress())
            );
            // Starting it again would work, but the connection stopped the set
            driver.OnStarting = () => _driver.Failing.Clear();
        };

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Fast, Token)
        );

        driver.Calls.ShouldBe(["start", "stop", "parameters", "stop", "parameters"]);
        set.Parameters.ShouldBe(earlier);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenACentralConnectsWhileTheChangeIsUndone_LeavesTheSetStopped()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        _driver.Failing.Add("start");
        // The stop after the start that failed
        driver.OnStarting = () =>
            driver.OnStopping = () =>
            {
                driver.Sink.OnStoppedByConnection(
                    new Connections.TestCentralConnection(BleAddress.NewRandomStaticAddress())
                );
                driver.OnStarting = null;
                _driver.Failing.Clear();
            };

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Fast, Token)
        );

        driver.Calls.Count(call => call is "start").ShouldBe(1);
    }

    /// <summary> The central connected through the run the change stopped, but the backend reports it only while the next one starts </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenTheEndOfTheEarlierRunIsReportedDuringTheStart_StopsTheSet(
        bool isError
    )
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        IAdvertisingSetSink earlierRun = driver.Sink;
        driver.OnStarting = () => End(earlierRun, isError);

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        driver.Calls.ShouldBe(["start", "stop", "parameters", "start", "stop"]);
        set.Parameters.ShouldBe(Fast);
    }

    /// <summary> A set does not start again after an error, whatever ended the run before </summary>
    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenTheNewRunFailsAfterTheEarlierOneEnded_LeavesTheSetStopped()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            autoRestart: true,
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        IAdvertisingSetSink earlierRun = driver.Sink;
        driver.OnStarting = () =>
        {
            // Its central is gone already, so only the change keeps the set from starting again
            End(earlierRun, isError: false);
            End(driver.Sink, isError: true);
        };

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);
        // Runs after a restart would have
        await set.SetAdvertisingDataAsync(AdvertisingData.Empty, Token);

        driver.Calls.ShouldBe(["start", "stop", "parameters", "start", "data"]);
    }

    /// <summary> The end of the earlier run was reported during the start, so the change stops the set again and is cancelled there </summary>
    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenCancelledWhileItStopsTheSetAgain_IsUndone()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        AdvertisingParameters before = set.Parameters;
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        IAdvertisingSetSink earlierRun = driver.Sink;
        using var cancellation = new CancellationTokenSource();
        driver.OnStarting = () =>
        {
            End(earlierRun, isError: false);
            driver.OnStopping = cancellation.Cancel;
        };

        await Should.ThrowAsync<OperationCanceledException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Fast, cancellation.Token)
        );

        set.Parameters.ShouldBe(before);
        driver.Calls.ShouldBe(["start", "stop", "parameters", "start", "stop", "parameters"]);
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenTheNewRunEndsDuringTheStartToo_DoesNotLogItAsStarted()
    {
        var loggerFactory = new RecordingLoggerFactory();
        await using BleAdapter adapter = await OpenAsync(loggerFactory: loggerFactory);
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        IAdvertisingSetSink earlierRun = driver.Sink;
        driver.OnStarting = () =>
        {
            End(earlierRun, isError: false);
            End(driver.Sink, isError: false);
        };

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        // The first start and the stop for the change
        loggerFactory
            .Entries.Where(entry => entry.EventId.Id is 1200 or 1201)
            .Select(entry => entry.EventId.Id)
            .ShouldBe([1200, 1201]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheEndOfAnEarlierRun_DoesNotEndTheRunTheAppStartedSince(bool isError, bool isDuringTheStart)
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            autoRestart: true,
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = _driver.Sets[0];
        IAdvertisingSetSink earlierRun = driver.Sink;
        await set.StopAsync(Token);
        if (isDuringTheStart)
            driver.OnStarting = () => End(earlierRun, isError);
        await set.StartAsync(Token);
        if (!isDuringTheStart)
            End(earlierRun, isError);

        await set.StopAsync(Token);

        driver.Calls.ShouldBe(["start", "stop", "start", "stop"]);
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
        // Advertising as before, which does not end either
        changing.IsCompleted.ShouldBeFalse();

        await (closesAdapter ? adapter.DisposeAsync() : set.DisposeAsync()).AsTask().WithWatchdog();

        await Should.ThrowAsync<OperationCanceledException>(changing.WithWatchdog());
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
        using var cancellation = new CancellationTokenSource();
        Task app = Task.Run(ChangeAndCloseAsync, Token);
        await Watchdog.UntilAsync(() => Volatile.Read(ref starts) is 1);
        await cancellation.CancelAsync();
        // Advertising as before, which does not end either
        await Watchdog.UntilAsync(() => Volatile.Read(ref starts) is 2);

        await Task.Run(CloseAsync, Token).WithWatchdog();

        await app.WithWatchdog();
        _driver.Sets[0].Calls[^2..].ShouldBe(["stop", "dispose"]);

        Task CloseAsync() => closesAdapter ? adapter.DisposeAsync().AsTask() : set.DisposeAsync().AsTask();

        async Task ChangeAndCloseAsync()
        {
            try
            {
                await set.SetAdvertisingParametersAndRestartAsync(Fast, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            await CloseAsync().ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task SetAdvertisingParametersAndRestartAsync_WhenTheEarlierParametersAreRefusedToo_ShowsTheNewOnes()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            cancellationToken: Token
        );
        _driver.Failing.Add("start");
        _driver.Sets[0].OnStarting = () => _driver.Failing.Add("parameters");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            set.SetAdvertisingParametersAndRestartAsync(Fast, Token)
        );

        set.Parameters.ShouldBe(Fast);
        _driver.Failing.Clear();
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
    public async Task SetAdvertisingParametersAndRestartAsync_AfterAFailedStop_StillStartsTheSetAgain()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await CreateWithFailedStopAsync(adapter);

        await set.SetAdvertisingParametersAndRestartAsync(Fast, Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "stop", "parameters", "start"]);
    }

    [Fact]
    public async Task StartAsync_WhenTheBackendReportedTheEndAfterAFailedStop_NeedsNoStop()
    {
        await using BleAdapter adapter = await OpenAsync();
        AdvertisingSet set = await CreateWithFailedStopAsync(adapter);

        _driver.Sets[0].Sink.OnFailed(new BleException("The radio turned off"));
        await set.StartAsync(Token);

        _driver.Sets[0].Calls.ShouldBe(["start", "start"]);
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

        driver.Calls.ShouldBe(["start", "start"]);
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

    private static void End(IAdvertisingSetSink run, bool isError)
    {
        if (isError)
            run.OnFailed(new BleException("The radio turned off"));
        else
            run.OnStoppedByConnection(new Connections.TestCentralConnection(BleAddress.NewRandomStaticAddress()));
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
        ILoggerFactory? loggerFactory = null
    ) => (await OpenWithDriverAsync(features, observer, loggerFactory)).Adapter;

    private async Task<(BleAdapter Adapter, TestAdapterDriver Driver)> OpenWithDriverAsync(
        Capabilities features = Capabilities.None,
        Scanning.TestObserverDriver? observer = null,
        ILoggerFactory? loggerFactory = null
    )
    {
        var adapterDriver = new TestAdapterDriver
        {
            Features = features,
            Broadcaster = _driver,
            Observer = observer,
        };
        var manager = new BleManager(builder => builder.AddBackend(new TestBackend(adapterDriver)), loggerFactory);
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);
        return (await adapters[0].OpenAsync(Token), adapterDriver);
    }
}
