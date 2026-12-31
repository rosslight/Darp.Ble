using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Lifecycle;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary>
/// A connection stops the advertising set it came through. With autoRestart the set starts again once no central is
/// connected any more, unless the app stopped or closed it or the backend reported an error
/// </summary>
/// <remarks>
/// A restart runs on its own, so a set that must not start is compared with a witness: a second set in the same state,
/// created later, whose restart the test can wait for
/// </remarks>
public sealed class AutoRestartTests : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new();
    private readonly TestBroadcasterDriver _broadcaster = new();
    private readonly TestPeripheralDriver _peripheral = new();
    private BleAdapter? _adapter;

    private BleAdapter Adapter => _adapter ?? throw new InvalidOperationException("Not opened");

    public async ValueTask InitializeAsync() =>
        _adapter = await TestBackend.OpenAsync(
            new TestAdapterDriver { Broadcaster = _broadcaster, Peripheral = _peripheral },
            _time
        );

    /// <summary> Ends the sets too, and fails when a restart never ends </summary>
    public async ValueTask DisposeAsync() => await Adapter.DisposeAsync().AsTask().WithWatchdog();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASet_IsHeardAgain_AfterEitherSideEndedTheConnection_WithWhatChangedMeanwhile(bool centralEndsIt)
    {
        await using MockHost mock = await MockHost.OpenAsync(_ => { }, autoRestart: true);
        ConnectedPeripheral connection = await mock.ConnectAsync();
        BleAddress address = BleAddress.NewRandomStaticAddress();

        // The set waits for the central, so neither change starts it
        await mock.Advertising.SetRandomAddressAsync(address, Token);
        await mock.Advertising.SetAdvertisingParametersAndRestartAsync(mock.Advertising.Parameters, Token);
        BleConnectException off = await Should.ThrowAsync<BleConnectException>(() => mock.ConnectAsync());
        off.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        await (centralEndsIt ? connection.DisconnectAsync(Token) : mock.Central.DisconnectAsync(Token));

        Task<IGapAdvertisement> heard = mock.Adapter.Observer.ScanAsync(Token).FirstAsync(Token).AsTask();
        await Watchdog.UntilAsync(
            () => heard.IsCompleted,
            step: () => mock.Time.Advance(TimeSpan.FromMilliseconds(100))
        );
        (await heard).Address.ShouldBe(address);
    }

    [Fact]
    public async Task ASet_StartsAgain_OnlyOnceNoCentralIsConnected()
    {
        RestartingSet set = await StartAsync();
        TestCentralConnection first = Connect(set);
        TestCentralConnection second = _peripheral.Connect(2);
        int? connectedAtRestart = null;
        set.OnRestarting = () => connectedAtRestart ??= Adapter.Peripheral.ConnectedCentrals.Count;
        // The witness is on another adapter, where no central stays. Its restarts come one after the other, which leaves
        // the set the time for one
        await using var other = new AutoRestartTests();
        await other.InitializeAsync();
        RestartingSet witness = await other.StartAsync();

        _peripheral.Leave(first);
        for (var restarts = 1; restarts <= 20; restarts++)
        {
            other._peripheral.Leave(other.Connect(witness));
            await Watchdog.UntilAsync(() => witness.Restarts == restarts);
        }
        set.Restarts.ShouldBe(0);
        _peripheral.Leave(second);

        await Watchdog.UntilAsync(() => set.Restarts is 1);
        connectedAtRestart.ShouldBe(0);
    }

    [Fact]
    public async Task ASetWithoutAutoRestart_StaysOff_UntilTheAppStartsIt()
    {
        RestartingSet set = await StartAsync(autoRestart: false);
        RestartingSet witness = await StartAsync();

        _peripheral.Leave(Connect(set, witness));

        await Watchdog.UntilAsync(() => witness.Restarts is 1);
        set.Restarts.ShouldBe(0);
        await set.Set.StartAsync(Token);
        set.Restarts.ShouldBe(1);
    }

    /// <summary> Both while a central is connected and while a restart that was refused waits for its next try </summary>
    [Theory]
    [InlineData("stop", false)]
    [InlineData("stop", true)]
    [InlineData("refused stop", false)]
    [InlineData("error", false)]
    [InlineData("error", true)]
    [InlineData("disposal", false)]
    [InlineData("disposal", true)]
    public async Task ASetThatWaitsForItsRestart_StaysOff_AfterAStopAnErrorOrItsDisposal(string end, bool wasRefused)
    {
        RestartingSet set = await StartAsync();
        RestartingSet witness = await StartAsync();
        TestCentralConnection central = Connect(set, witness);
        if (wasRefused)
        {
            set.IsRefused = witness.IsRefused = true;
            _peripheral.Leave(central);
            await Watchdog.UntilAsync(() => set.Restarts is 1 && witness.Restarts is 1);
        }

        switch (end)
        {
            case "stop":
                await set.Set.StopAsync(Token);
                break;
            case "refused stop":
                _broadcaster.Failing.Add("stop");
                await Should.ThrowAsync<InvalidOperationException>(() => set.Set.StopAsync(Token));
                _broadcaster.Failing.Remove("stop");
                break;
            case "error":
                set.Driver.Sink.OnFailed(new BleException("The radio is off"));
                break;
            default:
                await set.Set.DisposeAsync();
                break;
        }
        int before = set.Restarts;
        int next = witness.Restarts + 1;
        if (!wasRefused)
            _peripheral.Leave(central);

        await Watchdog.UntilAsync(() => witness.Restarts == next, step: () => _time.Advance(TimeSpan.FromSeconds(1)));
        set.Restarts.ShouldBe(before);
    }

    [Fact]
    public async Task ClosingTheAdapter_DisconnectsTheCentral_WithoutStartingTheSetAgain()
    {
        RestartingSet set = await StartAsync();
        Connect(set);

        await Adapter.DisposeAsync().AsTask().WithWatchdog();

        set.Restarts.ShouldBe(0);
        set.Driver.Calls.ShouldBe(["start", "stop", "dispose"]);
    }

    [Fact]
    public async Task ARefusedRestart_IsTriedAgainEvery5Seconds_UntilItSucceeds()
    {
        RestartingSet set = await StartAsync();
        var tries = new List<DateTimeOffset>();
        set.OnRestarting = () => tries.Add(_time.GetUtcNow());
        set.IsRefused = true;

        _peripheral.Leave(Connect(set));

        await PassUntilAsync(restarts: 3);
        set.IsRefused = false;
        await PassUntilAsync(restarts: 4);
        await set.Set.StopAsync(Token);
        set.Driver.Calls[^2..].ShouldBe(["start", "stop"]);
        // Never sooner; the clock may have moved on a little before the restart took its turn
        tries.Zip(tries.Skip(1), (one, next) => next - one).ShouldAllBe(pause => pause >= TimeSpan.FromSeconds(5));

        Task PassUntilAsync(int restarts) =>
            Watchdog.UntilAsync(
                () => set.Restarts == restarts,
                step: () => _time.Advance(TimeSpan.FromMilliseconds(100))
            );
    }

    /// <summary> Many controllers with one link refuse to advertise connectable while it is up </summary>
    [Fact]
    public async Task AStartOfTheApp_ThatIsRefusedWhileACentralIsConnected_IsTriedAgainOnceItLeft()
    {
        RestartingSet set = await StartAsync();
        TestCentralConnection central = Connect(set);
        await set.Set.StopAsync(Token);
        set.IsRefused = true;
        await Should.ThrowAsync<BleException>(() => set.Set.StartAsync(Token));
        set.IsRefused = false;

        _peripheral.Leave(central);

        await Watchdog.UntilAsync(() => set.Restarts is 2);
    }

    private async Task<RestartingSet> StartAsync(bool autoRestart = true)
    {
        AdvertisingSet set = await Adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromSeconds(1),
            autoRestart: autoRestart,
            cancellationToken: Token
        );
        return new RestartingSet(set, _broadcaster.Sets[^1]);
    }

    /// <summary> Connects a central, which stops the sets </summary>
    private TestCentralConnection Connect(params RestartingSet[] sets)
    {
        TestCentralConnection central = _peripheral.Connect(1);
        foreach (RestartingSet set in sets)
            set.Driver.Sink.OnStoppedByConnection();
        return central;
    }

    /// <summary> A set that was started, and how often it was tried to start since </summary>
    private sealed class RestartingSet
    {
        private int _restarts;

        public RestartingSet(AdvertisingSet set, TestAdvertisingSetDriver driver)
        {
            Set = set;
            Driver = driver;
            driver.OnStarting = OnStarting;
        }

        public AdvertisingSet Set { get; }

        public TestAdvertisingSetDriver Driver { get; }

        public int Restarts => Volatile.Read(ref _restarts);

        /// <summary> Whether the controller refuses to start the set </summary>
        public bool IsRefused { get; set; }

        public Action? OnRestarting { get; set; }

        private void OnStarting()
        {
            OnRestarting?.Invoke();
            // Read first: a test that sees the new count may change it at once
            bool isRefused = IsRefused;
            Interlocked.Increment(ref _restarts);
            if (isRefused)
                throw new BleException("The controller refused");
        }
    }
}
