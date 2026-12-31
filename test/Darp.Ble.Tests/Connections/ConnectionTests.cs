using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Shouldly;

namespace Darp.Ble.Tests.Connections;

/// <summary> How connections come up and end, and what both roles see of it </summary>
public sealed class ConnectionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConnectAsync_ToAnAddressNobodyAdvertises_FailsAsUnreachable()
    {
        await using MockHost mock = await MockHost.OpenAsync(_ => { });

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(() =>
            mock.Adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: Token)
        );

        exception.Kind.ShouldBe(BleConnectErrorKind.Unreachable);
        mock.Adapter.Central.Connections.ShouldBeEmpty();
    }

    /// <summary> So <c>when (e.CancellationToken == token)</c> finds it, whatever token the core waited with </summary>
    [Fact]
    public async Task ACancelledConnect_ThrowsWithTheCallersToken()
    {
        var central = new TestCentralDriver { HoldConnect = new TaskCompletionSource() };
        await using BleAdapter adapter = await OpenAsync(central, new TestObserverDriver());
        using var caller = new CancellationTokenSource();
        Task connecting = ConnectAsync(adapter, caller.Token);
        await central.Connecting.Task.WithWatchdog();

        await caller.CancelAsync();

        // Not Should.ThrowAsync, which replaces the exception of a cancelled task
        Exception? thrown = await Record.ExceptionAsync(() => connecting.WithWatchdog());
        thrown.ShouldBeAssignableTo<OperationCanceledException>()?.CancellationToken.ShouldBe(caller.Token);
    }

    [Fact]
    public async Task AConnect_PausesTheScans_AlsoOneThatStartsMeanwhile_UntilTheLinkIsUp()
    {
        var hold = new TaskCompletionSource();
        var central = new TestCentralDriver { HoldConnect = hold };
        var radio = new TestObserverDriver();
        await using BleAdapter adapter = await OpenAsync(central, radio);
        await using ScanSession running = await StartScanAsync(adapter, radio);

        Task connecting = ConnectAsync(adapter, Token);
        await central.Connecting.Task.WithWatchdog();
        radio.IsScanning.ShouldBeFalse();
        await using IAsyncEnumerator<IGapAdvertisement> started = adapter
            .Observer.ScanAsync(Token)
            .GetAsyncEnumerator(Token);
        ValueTask<bool> first = started.MoveNextAsync();
        radio.IsScanning.ShouldBeFalse();
        hold.SetResult();
        await connecting.WithWatchdog();

        radio.IsScanning.ShouldBeTrue();
        radio.Report(TestAdvertisements.Get(1));
        (await running.TakeAsync(1).WithWatchdog()).ShouldBe([TestAdvertisements.Get(1)]);
        (await first.AsTask().WithWatchdog()).ShouldBeTrue();
    }

    [Fact]
    public async Task ARadioThatDoesNotPauseForAConnect_FailsIt_AndEndsTheScans()
    {
        var radio = new TestObserverDriver();
        await using BleAdapter adapter = await OpenAsync(new TestCentralDriver(), radio);
        await using ScanSession scan = await StartScanAsync(adapter, radio);
        var failure = new BleException("The radio does not stop");
        radio.StopFailure = failure;

        BleConnectException exception = await Should.ThrowAsync<BleConnectException>(
            ConnectAsync(adapter, Token).WithWatchdog()
        );

        exception.InnerException.ShouldBeSameAs(failure);
        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task ARadioThatDoesNotScanAgainAfterAConnect_EndsTheScans_AndTheConnectionStays()
    {
        var hold = new TaskCompletionSource();
        var central = new TestCentralDriver { HoldConnect = hold };
        var radio = new TestObserverDriver();
        await using BleAdapter adapter = await OpenAsync(central, radio);
        await using ScanSession scan = await StartScanAsync(adapter, radio);
        Task<ConnectedPeripheral> connecting = ConnectAsync(adapter, Token);
        await central.Connecting.Task.WithWatchdog();
        var failure = new BleException("The radio does not start");
        radio.StartFailure = failure;

        hold.SetResult();

        ConnectedPeripheral connection = await connecting.WithWatchdog();
        (await Should.ThrowAsync<BleException>(scan.MoveNextAsync)).ShouldBeSameAs(failure);
        connection.Disconnected.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task WatchCentralsAsync_YieldsTheConnectedCentralsFirst_ThenNewOnes_UntilTheAdapterIsDisposed()
    {
        await using MockHost mock = await MockHost.OpenAsync(_ => { }, hasSecondCentral: true);
        await mock.ConnectAsync();
        ConnectedCentral connected = mock.Central;
        await using IAsyncEnumerator<ConnectedCentral> centrals = mock
            .Host.Peripheral.WatchCentralsAsync(Token)
            .GetAsyncEnumerator(Token);
        (await centrals.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        centrals.Current.ShouldBeSameAs(connected);

        // One that left again before the loop came to it is yielded all the same
        ConnectedPeripheral second = await mock.ConnectSecondAsync();
        await second.DisposeAsync();

        (await centrals.MoveNextAsync().AsTask().WithWatchdog()).ShouldBeTrue();
        centrals.Current.ShouldNotBeSameAs(connected);
        (await centrals.Current.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.RemoteRequest);
        Task<bool> next = centrals.MoveNextAsync().AsTask();
        await mock.Host.DisposeAsync();
        (await next.WithWatchdog()).ShouldBeFalse();
        await using IAsyncEnumerator<ConnectedCentral> late = mock
            .Host.Peripheral.WatchCentralsAsync(Token)
            .GetAsyncEnumerator(Token);
        await Should.ThrowAsync<ObjectDisposedException>(() => late.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task ADisconnect_RefusesNewCallsAtOnce_AndGoesOnWhenItsCallerStopsWaiting()
    {
        await using TestLink link = await TestLink.OpenAsync();
        var hold = new TaskCompletionSource();
        link.Driver.HoldDisconnect = hold;
        using var cancellation = new CancellationTokenSource();
        Task cancelled = link.Connection.DisconnectAsync(cancellation.Token);
        Task waiting = link.Connection.DisconnectAsync(Token);

        Task<byte[]> late = link.Characteristic.ReadAsync(Token);
        await cancellation.CancelAsync();

        BleDisconnectedException refusal = await Should.ThrowAsync<BleDisconnectedException>(late.WithWatchdog());
        refusal.Info.Reason.ShouldBe(DisconnectReason.LocalRequest);
        await Should.ThrowAsync<OperationCanceledException>(cancelled.WithWatchdog());
        // The link itself is still up
        link.Connection.Disconnected.IsCompleted.ShouldBeFalse();
        waiting.IsCompleted.ShouldBeFalse();
        hold.SetResult();
        await waiting.WithWatchdog();
        (await link.Connection.Disconnected.WithWatchdog()).Reason.ShouldBe(DisconnectReason.LocalRequest);
        link.Driver.DisconnectCount.ShouldBe(1);
    }

    private static Task<BleAdapter> OpenAsync(TestCentralDriver central, TestObserverDriver radio) =>
        TestBackend.OpenAsync(new TestAdapterDriver { Observer = radio, Central = central });

    private static Task<ScanSession> StartScanAsync(BleAdapter adapter, TestObserverDriver radio) =>
        ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), radio, TestAdvertisements.Get(0));

    private static Task<ConnectedPeripheral> ConnectAsync(BleAdapter adapter, CancellationToken cancellationToken) =>
        adapter.Central.ConnectAsync(BleAddress.NewRandomStaticAddress(), cancellationToken: cancellationToken);
}
