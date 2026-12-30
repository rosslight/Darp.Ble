using System.Diagnostics;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Gap;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;
using Darp.Ble.Tests.Lifecycle;
using Darp.Ble.Tests.Scanning;
using Shouldly;

namespace Darp.Ble.Tests.Diagnostics;

/// <summary> The core's spans of docs/telemetry.md </summary>
[Collection(TelemetryCollection.Name)]
public sealed class SpanTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpeningConnectingAndReading_AreSpans_WithTheirOutcome_AndRequestsBelongToTheirCaller()
    {
        using var spans = new RecordedSpans();
        await using MockHost host = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(0x2A19, GattProperty.Read, (_, _) => ValueTask.FromResult<byte[]>([50]))
        );
        RemoteGattCharacteristic level = await ConnectAsync(host);
        using var callerSource = new ActivitySource("Darp.Ble.Tests.Caller");
        using var callerListener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, callerSource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(callerListener);

        Activity caller = callerSource.StartActivity("read").ShouldNotBeNull();
        await level.ReadAsync(Token);
        caller.Stop();

        // The mock adapter and its simulated peripheral both open
        spans.Of("Open adapter {Backend}").Select(Outcome).ShouldBe(["success", "success"]);
        spans.Of("Open adapter {Backend}")[0].GetTagItem("darp.ble.backend").ShouldBe(BleBackends.Mock);
        Activity connect = spans.Of("Connect").ShouldHaveSingleItem();
        Outcome(connect).ShouldBe("success");
        // The MTU exchange is the connection's first request, part of connecting
        spans.Of("Exchange MTU").ShouldHaveSingleItem().ParentSpanId.ShouldBe(connect.SpanId);
        Activity read = spans.Of("Read {Uuid}").ShouldHaveSingleItem();
        read.ParentSpanId.ShouldBe(caller.SpanId);
        read.GetTagItem("darp.ble.uuid").ShouldBe("2A19");
        Outcome(read).ShouldBe("success");
        read.Status.ShouldBe(ActivityStatusCode.Unset);
    }

    [Fact]
    public async Task AnAttError_FailsTheRequestSpan_AndACancelledRequestIsNoError()
    {
        using var spans = new RecordedSpans();
        await using MockHost host = await MockHost.OpenAsync(service =>
            service.AddCharacteristic(0x2A19, GattProperty.Read, (_, _) =>
                throw new GattException(GattProtocolStatus.InsufficientAuthentication, "Pair first")
            )
        );
        RemoteGattCharacteristic level = await ConnectAsync(host);

        await Should.ThrowAsync<GattException>(() => level.ReadAsync(Token));
        await Should.ThrowAsync<OperationCanceledException>(() => level.ReadAsync(new CancellationToken(true)));

        spans
            .Of("Read {Uuid}")
            .Select(span => (span.Status, Outcome(span)))
            .ShouldBe([(ActivityStatusCode.Error, "att_error"), (ActivityStatusCode.Unset, "cancelled")]);
        // The peripheral's handler run is a span of its own
        Activity handle = spans.Of("Handle {Operation} {Uuid}").ShouldHaveSingleItem();
        handle.GetTagItem("darp.ble.operation").ShouldBe("read");
        Outcome(handle).ShouldBe("att_error");
    }

    [Fact]
    public async Task AScan_IsOneSpanForItsWholeEnumeration_WithTheFailureOfTheRadio()
    {
        using var spans = new RecordedSpans();
        var observer = new TestObserverDriver();
        var manager = new BleManager(builder =>
            builder.AddBackend(new TestBackend(new TestAdapterDriver { Observer = observer }))
        );
        await using BleAdapter adapter = await (await manager.EnumerateAdaptersAsync(Token))[0].OpenAsync(Token);
        IGapAdvertisement report = TestAdvertisements.Get(0);
        ScanSession scan = await ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), observer, report);
        observer.Report(report, report);
        await scan.TakeAsync(2);
        await scan.DisposeAsync();
        ScanSession failing = await ScanSession.StartAsync(adapter.Observer.ScanAsync(Token), observer, report);

        observer.Fail(new BleException("The radio failed"));

        await Should.ThrowAsync<BleException>(failing.MoveNextAsync);
        await failing.DisposeAsync();
        spans
            .Of("Scan")
            .Select(span => (span.Status, Outcome(span)))
            .ShouldBe([(ActivityStatusCode.Unset, "success"), (ActivityStatusCode.Error, "error")]);
    }

    private static string? Outcome(Activity span) => (string?)span.GetTagItem("darp.ble.outcome");

    private static async Task<RemoteGattCharacteristic> ConnectAsync(MockHost host) =>
        (await MockHost.DiscoverAsync(await host.ConnectAsync())).ShouldHaveSingleItem();
}
