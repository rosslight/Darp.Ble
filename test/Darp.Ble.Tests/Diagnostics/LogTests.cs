using System.Diagnostics;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Mock;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Advertising;
using Darp.Ble.Tests.Connections;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Darp.Ble.Tests.Diagnostics;

/// <summary> The log events of docs/telemetry.md, and what they and the spans tell of a peer </summary>
[Collection(TelemetryCollection.Name)]
public sealed class LogTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(typeof(BleManager), 1)]
    [InlineData(typeof(MockBle), 4)]
    public void TheLogEvents_AreTheOnesTheCatalogLists(Type typeOfAssembly, int thousands) =>
        LogCatalog.ShouldListTheEventsOf(typeOfAssembly, thousands);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePeersAddress_IsInLogsAndSpans_UnlessItIsLeftOut(bool includeAddresses)
    {
        using var spans = new RecordedSpans();
        using var logs = new RecordingLoggerFactory();
        await using MockHost host = await MockHost.OpenAsync(
            _ => { },
            loggerFactory: logs,
            configure: builder => builder.ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
        );
        BleAddress unreachable = BleAddress.NewRandomStaticAddress();

        await host.ConnectAsync();
        BleConnectException failure = await Should.ThrowAsync<BleConnectException>(() =>
            host.Adapter.Central.ConnectAsync(unreachable, cancellationToken: Token)
        );

        string peer = includeAddresses ? $"{host.Advertising.RandomAddress}" : "<hidden>";
        logs.Entries.First(entry => entry.EventId.Id == 1300).Message.ShouldBe($"Connecting to {peer}");
        // The simulated peripheral follows the manager's options
        string central = includeAddresses ? $"{host.Adapter.RandomAddress}" : "<hidden>";
        logs.Entries.Single(entry => entry.EventId.Id == 1400).Message.ShouldBe($"Central {central} connected");
        // A failure's message may name the peer too
        logs.Entries.Single(entry => entry.EventId.Id == 1302)
            .Exception.ShouldBeSameAs(includeAddresses ? failure : null);
        Activity[] connects = spans.Of("Connect");
        connects
            .Select(span => span.GetTagItem("darp.ble.address"))
            .ShouldBe([peer, includeAddresses ? $"{unreachable}" : "<hidden>"]);
        connects[1].StatusDescription.ShouldBe(includeAddresses ? failure.Message : nameof(BleConnectException));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAHandlerThrows_AndWhomItAnswered_ReachLogsAndSpansOnlyWithAddresses(bool includeAddresses)
    {
        using var spans = new RecordedSpans();
        using var logs = new RecordingLoggerFactory();
        BleAddress third = BleAddress.NewRandomStaticAddress();
        await using MockHost host = await MockHost.OpenAsync(
            service =>
                service.AddCharacteristic(0x2A19, GattProperty.Read, onRead: (_, _) =>
                    throw new InvalidOperationException($"Nothing from {third}")
                ),
            loggerFactory: logs,
            configure: builder => builder.ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses)
        );
        ConnectedPeripheral connection = await host.ConnectAsync();
        RemoteGattCharacteristic level = (await MockHost.DiscoverAsync(connection))[0];

        await Should.ThrowAsync<GattException>(() => level.ReadAsync(Token));
        await connection.DisconnectAsync(Token);
        await host.DisposeAsync();

        string[] addresses = [$"{third}", $"{host.Advertising.RandomAddress}", $"{host.Adapter.RandomAddress}"];
        // An adapter may log its own address; what concerns a connection has the ids from 1300
        string[] logged =
        [
            .. logs
                .Entries.Where(entry => entry.EventId.Id is >= 1300 and < 1500)
                .Select(entry => $"{entry.EventId.Name}: {entry.Message} {entry.Exception}"),
        ];
        string[] traced =
        [
            .. spans.All.Select(span =>
                $"{span.DisplayName}: {span.StatusDescription} {string.Join(' ', span.TagObjects)}"
            ),
        ];
        logged.ShouldContain(text => text.StartsWith("HandlerFailed", StringComparison.Ordinal));
        foreach (string[] texts in new[] { logged, traced })
            texts.Any(text => addresses.Any(text.Contains)).ShouldBe(includeAddresses, string.Join('\n', texts));
    }

    /// <summary> What a backend throws may name a peer or hold what one sent, so with addresses left out it is too </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureOfTheBackend_ReachesLogsAndSpansOnlyWithAddresses(bool includeAddresses)
    {
        using var spans = new RecordedSpans();
        using var logs = new RecordingLoggerFactory();
        var failure = new BleOpenException(BleOpenErrorKind.NotAvailable, "11:22:33:44:55:66 did it");
        var observer = new TestObserverDriver();
        var broadcaster = new TestBroadcasterDriver { Failure = failure };
        var peripheral = new TestPeripheralDriver();
        var driver = new TestAdapterDriver
        {
            Observer = observer,
            Broadcaster = broadcaster,
            Peripheral = peripheral,
            DisposalFailure = failure,
        };
        var manager = new BleManager(
            builder =>
                builder
                    .AddBackend(
                        new TestBackend(() =>
                            [new TestAdapterSource(driver) { OpenFailure = failure }, new TestAdapterSource(driver)]
                        )
                    )
                    .ConfigureDiagnostics(options => options.IncludeAddresses = includeAddresses),
            logs,
            new FakeTimeProvider()
        );
        IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(Token);

        await Should.ThrowAsync<BleOpenException>(() => adapters[0].OpenAsync(Token));
        BleAdapter adapter = await adapters[1].OpenAsync(Token);
        await FailScansAsync(adapter, observer, failure);
        await FailAdvertisingAsync(adapter, broadcaster, peripheral, failure, logs);
        await adapter.DisposeAsync();

        RecordingLoggerFactory.Entry[] warnings = [.. logs.Entries.Where(entry => entry.Level > LogLevel.Information)];
        warnings
            .Select(entry => entry.EventId.Name)
            .ShouldBe([
                "AdapterOpenFailed",
                "ScanFailed",
                "ScanStopFailed",
                "AdvertisingFailed",
                "AdvertisingRestartFailed",
                "AdvertisingCleanupFailed",
                "AdapterCleanupFailed",
            ]);
        warnings.ShouldAllBe(entry => ReferenceEquals(entry.Exception, includeAddresses ? failure : null));
        // Opening the adapter and both scans
        string description = includeAddresses ? failure.Message : nameof(BleOpenException);
        spans
            .All.Where(span => span.Status is ActivityStatusCode.Error)
            .Select(span => span.StatusDescription)
            .ShouldBe([description, description, description]);
    }

    /// <summary> The radio fails during a scan, and does not stop after another one </summary>
    private static async Task FailScansAsync(BleAdapter adapter, TestObserverDriver observer, BleException failure)
    {
        IGapAdvertisement warmUp = TestAdvertisements.Get(0);
        ScanSession failing = await ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), observer, warmUp);
        observer.Fail(failure);
        await Should.ThrowAsync<BleException>(failing.MoveNextAsync);
        await failing.DisposeAsync();

        ScanSession scan = await ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), observer, warmUp);
        observer.StopFailure = failure;
        await scan.DisposeAsync();
        observer.StopFailure = null;
    }

    /// <summary> A set fails while it advertises, then does not come back after a central left, then does not stop </summary>
    private static async Task FailAdvertisingAsync(
        BleAdapter adapter,
        TestBroadcasterDriver broadcaster,
        TestPeripheralDriver peripheral,
        BleException failure,
        RecordingLoggerFactory logs
    )
    {
        AdvertisingSet set = await adapter.Broadcaster.StartAdvertisingAsync(
            AdvertisingData.Empty,
            TimeSpan.FromMilliseconds(100),
            autoRestart: true,
            cancellationToken: Token
        );
        TestAdvertisingSetDriver driver = broadcaster.Sets.ShouldHaveSingleItem();
        driver.Sink.OnFailed(failure);

        await set.StartAsync(Token);
        var central = new TestCentralConnection(peripheral, BleAddress.NewRandomStaticAddress());
        peripheral.Sink.OnCentralConnected(central);
        driver.Sink.OnStoppedByConnection();
        broadcaster.Failing.Add("start");
        peripheral.Sink.OnCentralDisconnected(central, new DisconnectInfo(DisconnectReason.RemoteRequest));
        await Watchdog.UntilAsync(() => logs.Entries.Any(entry => entry.EventId.Name is "AdvertisingRestartFailed"));

        broadcaster.Failing.Add("stop");
        await set.DisposeAsync();
    }
}
