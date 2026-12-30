using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Lifecycle;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> Hosting services: how handlers run per central, their state, and whom notifications reach </summary>
public sealed class HostingTests
{
    private const ushort ValueUuid = 0xFFF1;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HandlersOfOneCentral_RunOneAtATime_InTheOrderOfItsWrites()
    {
        var events = new List<string>();
        var firstRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(
                ValueUuid,
                GattProperty.Write | GattProperty.WriteWithoutResponse,
                onWrite: async (_, value, ct) =>
                {
                    byte write = value.Span[0];
                    events.Add($"{write} entered");
                    if (write is 0)
                    {
                        firstRuns.SetResult();
                        await release.Task.WaitAsync(ct);
                    }
                    events.Add($"{write} returned");
                    return GattProtocolStatus.Success;
                }
            )
        );
        RemoteGattCharacteristic characteristic = await mock.ConnectToCharacteristicAsync();

        for (byte write = 0; write < 20; write++)
            await characteristic.WriteWithoutResponseAsync(new[] { write }, Token);
        await firstRuns.Task.WithWatchdog();
        Task request = characteristic.WriteAsync(new byte[] { 20 }, Token);
        Task command = characteristic.WriteWithoutResponseAsync(new byte[] { 21 }, Token).AsTask();
        // Its answer says that every write before it was handled
        Task last = characteristic.WriteAsync(new byte[] { 22 }, Token);
        release.SetResult();
        await Task.WhenAll(request, command, last).WithWatchdog();

        events.ShouldBe(Enumerable.Range(0, 23).SelectMany(write => new[] { $"{write} entered", $"{write} returned" }));
    }

    [Fact]
    public async Task AHandlerThatWaits_DoesNotDelayAnotherCentral()
    {
        var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using MockHost mock = await MockHost.OpenAsync(
            service => service.AddCharacteristic(ValueUuid, GattProperty.Read, onRead: async (_, ct) =>
                {
                    if (calls++ > 0)
                        return [2];
                    waits.SetResult();
                    return await release.Task.WaitAsync(ct);
                }),
            hasSecondCentral: true
        );
        RemoteGattCharacteristic first = await mock.ConnectToCharacteristicAsync();
        RemoteGattCharacteristic second = (await MockHost.DiscoverAsync(await mock.ConnectSecondAsync()))[0];
        Task<byte[]> waiting = first.ReadAsync(Token);
        await waits.Task.WithWatchdog();

        (await second.ReadAsync(Token).WithWatchdog()).ShouldBe([2]);

        waiting.IsCompleted.ShouldBeFalse();
        release.SetResult([1]);
        (await waiting.WithWatchdog()).ShouldBe([1]);
    }

    [Fact]
    public async Task AHandler_CanDisconnectItsOwnCentral_AndClosingTheHostWaitsForItToReturn()
    {
        var disconnected = new TaskCompletionSource<DisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MockHost mock = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(ValueUuid, GattProperty.Read, onRead: async (central, _) =>
            {
                await central.DisconnectAsync(Token);
                disconnected.SetResult(await central.Disconnected);
                await release.Task;
                return [];
            })
        );
        RemoteGattCharacteristic characteristic = await mock.ConnectToCharacteristicAsync();

        Task<byte[]> read = characteristic.ReadAsync(Token);

        (await disconnected.Task.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        // The handler ignores its token and still runs, but the link is down for both sides
        await Should.ThrowAsync<BleDisconnectedException>(read.WithWatchdog());
        mock.Host.Peripheral.ConnectedCentrals.ShouldBeEmpty();
        Task closing = mock.Host.DisposeAsync().AsTask();
        closing.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await closing.WithWatchdog();
    }

    [Fact]
    public async Task AState_IsOnePerCentral_AndIsDisposedOnceItsRunningHandlerReturned()
    {
        var sessions = new List<Session>();
        var waits = new TaskCompletionSource<ConnectedCentral>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MockHost mock = await MockHost.OpenAsync(
            service => service.AddCharacteristic(ValueUuid, GattProperty.Write, onWrite: async (central, value, _) =>
                {
                    central.GetOrAddState(NewSession).Writes++;
                    if (value.Span[0] is 2)
                    {
                        waits.SetResult(central);
                        // Ignores its token: the state must outlive the connection until this returns
                        await release.Task;
                    }
                    return GattProtocolStatus.Success;
                }),
            hasSecondCentral: true
        );
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteGattCharacteristic first = (await MockHost.DiscoverAsync(connection))[0];
        RemoteGattCharacteristic second = (await MockHost.DiscoverAsync(await mock.ConnectSecondAsync()))[0];

        await first.WriteAsync(new byte[] { 1 }, Token);
        await second.WriteAsync(new byte[] { 1 }, Token);
        Task held = first.WriteAsync(new byte[] { 2 }, Token);
        ConnectedCentral central = await waits.Task.WithWatchdog();
        await connection.DisposeAsync();
        await Should.ThrowAsync<BleDisconnectedException>(held.WithWatchdog());
        await central.Disconnected.WithWatchdog();

        sessions.Select(session => session.Writes).ShouldBe([2, 1]);
        central.GetOrAddState(NewSession).ShouldBeSameAs(sessions[0]);
        sessions[0].Disposals.ShouldBe(0);
        release.SetResult();
        await mock.Host.DisposeAsync().AsTask().WithWatchdog();
        sessions.Select(session => session.Disposals).ShouldBe([1, 1]);
        Should.Throw<ObjectDisposedException>(() => central.GetOrAddState(NewSession));

        Session NewSession()
        {
            var session = new Session();
            sessions.Add(session);
            return session;
        }
    }

    [Fact]
    public async Task Notifications_ReachTheCentralsThatTurnedThemOn_AllOrTheOneNamed()
    {
        LocalGattCharacteristic? hosted = null;
        await using MockHost mock = await MockHost.OpenAsync(
            service => hosted = service.AddCharacteristic(ValueUuid, GattProperty.Notify),
            hasSecondCentral: true
        );
        LocalGattCharacteristic level = hosted ?? throw new InvalidOperationException("Not hosted");
        RemoteGattCharacteristic first = await mock.ConnectToCharacteristicAsync();
        ConnectedCentral firstCentral = mock.Central;
        RemoteGattCharacteristic second = (await MockHost.DiscoverAsync(await mock.ConnectSecondAsync()))[0];
        ConnectedCentral secondCentral = mock.Host.Peripheral.ConnectedCentrals.Single(c => c != firstCentral);
        using NotificationStream<byte[]> ofFirst = first.Subscribe();
        using NotificationStream<byte[]> ofSecond = second.Subscribe();

        await first.EnableNotificationsAsync(Token);
        await level.NotifyAllAsync(new byte[] { 1 }, Token);
        await second.EnableNotificationsAsync(Token);
        await level.NotifyAsync(firstCentral, new byte[] { 2 }, Token);
        await level.NotifyAsync(secondCentral, new byte[] { 3 }, Token);
        await level.NotifyAllAsync(new byte[] { 4 }, Token);

        byte[][] atFirst = await ofFirst.Take(3).ToArrayAsync(Token).AsTask().WithWatchdog();
        byte[][] atSecond = await ofSecond.Take(2).ToArrayAsync(Token).AsTask().WithWatchdog();
        atFirst.Select(value => value.Single()).ShouldBe(new byte[] { 1, 2, 4 });
        atSecond.Select(value => value.Single()).ShouldBe(new byte[] { 3, 4 });
        // Longer than an attribute value may be, so for no central
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => level.NotifyAllAsync(new byte[513], Token).AsTask());
    }

    [Fact]
    public async Task NotifyAllAsync_SkipsCentralsThatFailOrTakeLess_WaitsForSlowOnes_AndThrowsWhenItsCallerCancels()
    {
        var driver = new TestPeripheralDriver();
        (BleAdapter adapter, LocalGattCharacteristic level) = await HostNotifyingAsync(driver);
        await using BleAdapter owned = adapter;
        var value = new byte[21];
        TestCentralConnection slow = driver.ConnectSubscribed(1);
        TestCentralConnection failing = driver.ConnectSubscribed(2);
        TestCentralConnection small = driver.ConnectSubscribed(3);
        TestCentralConnection good = driver.ConnectSubscribed(4);
        // Three bytes are for the header
        slow.Mtu = failing.Mtu = good.Mtu = value.Length + 3;
        small.Mtu = value.Length + 2;
        driver.Failing.Add(failing);
        TaskCompletionSource release = driver.Hold(slow);

        Task notifying = level.NotifyAllAsync(value, Token).AsTask();
        await Watchdog.UntilAsync(() => driver.Accepted.Count is 1);

        driver.Accepted[0].Central.ShouldBe(good.Address);
        notifying.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await notifying.WithWatchdog();
        driver.Accepted.Select(accepted => accepted.Central).ShouldBe([good.Address, slow.Address]);
        driver.Accepted.ShouldAllBe(accepted => accepted.Value.Length == value.Length);

        driver.Hold(slow);
        using var cancellation = new CancellationTokenSource();
        Task cancelled = level.NotifyAllAsync(value, cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled.WithWatchdog());
    }

    [Fact]
    public async Task ANotificationThatWaits_FailsWithTheDisconnection_WhenItsCentralLeaves()
    {
        var driver = new TestPeripheralDriver();
        (BleAdapter adapter, LocalGattCharacteristic level) = await HostNotifyingAsync(driver);
        await using BleAdapter owned = adapter;
        TestCentralConnection peer = driver.ConnectSubscribed(1);
        ConnectedCentral central = adapter.Peripheral.ConnectedCentrals.Single();
        driver.Hold(peer);
        Task[] waiting =
        [
            level.NotifyAsync(central, new byte[] { 1 }, Token).AsTask(),
            level.NotifyAsync(central, new byte[] { 2 }, Token).AsTask(),
        ];

        driver.Leave(peer);

        foreach (Task notifying in waiting.Append(level.NotifyAsync(central, new byte[] { 3 }, Token).AsTask()))
        {
            BleDisconnectedException exception = await Should.ThrowAsync<BleDisconnectedException>(
                notifying.WithWatchdog()
            );
            exception.Info.Reason.ShouldBe(DisconnectReason.RemoteRequest);
        }
        driver.Accepted.ShouldBeEmpty();
    }

    public static TheoryData<BleUuid> ServicesOfTheBackend =>
        [BleUuid.FromUInt16(0x1800), BleUuid.FromGuid(BleUuid.FromUInt16(0x1800).Value), BleUuid.FromUInt16(0x1801)];

    [Theory]
    [MemberData(nameof(ServicesOfTheBackend), DisableDiscoveryEnumeration = true)]
    public async Task AddingAServiceTheBackendServesItself_Throws(BleUuid uuid)
    {
        await using MockHost mock = await MockHost.OpenAsync(_ => { });

        await Should.ThrowAsync<InvalidOperationException>(() =>
            mock.Host.Peripheral.AddServiceAsync(new LocalGattServiceBuilder(uuid), Token)
        );
    }

    [Fact]
    public async Task ABuilder_CannotChangeOrBeAddedAgain_OnceAdded()
    {
        await using MockHost mock = await MockHost.OpenAsync(_ => { });
        var builder = new LocalGattServiceBuilder(0xFFF0);
        LocalGattCharacteristic characteristic = builder.AddCharacteristic(ValueUuid, GattProperty.Read);

        await mock.Host.Peripheral.AddServiceAsync(builder, Token);

        Should.Throw<InvalidOperationException>(() => builder.AddCharacteristic(0xFFF2, GattProperty.Read));
        Should.Throw<InvalidOperationException>(() => characteristic.AddUserDescription("late"));
        await Should.ThrowAsync<InvalidOperationException>(() => mock.Host.Peripheral.AddServiceAsync(builder, Token));
    }

    /// <summary> Hosts a notifying characteristic whose centrals the test plays, for what the mock never does </summary>
    private static async Task<(BleAdapter Adapter, LocalGattCharacteristic Level)> HostNotifyingAsync(
        TestPeripheralDriver driver
    )
    {
        BleAdapter adapter = await TestBackend.OpenAsync(
            // A peripheral can always advertise too
            new TestAdapterDriver { Broadcaster = new TestBroadcasterDriver(), Peripheral = driver }
        );
        var service = new LocalGattServiceBuilder(0xFFF0);
        LocalGattCharacteristic level = service.AddCharacteristic(ValueUuid, GattProperty.Notify);
        await adapter.Peripheral.AddServiceAsync(service, Token);
        return (adapter, level);
    }

    /// <summary> A state that can be disposed both ways, of which the library uses one </summary>
    private sealed class Session : IAsyncDisposable, IDisposable
    {
        public int Writes { get; set; }

        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }

        public void Dispose() => Disposals++;
    }
}
