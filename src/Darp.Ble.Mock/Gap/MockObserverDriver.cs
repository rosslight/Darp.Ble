using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;

namespace Darp.Ble.Mock.Gap;

internal sealed class MockObserverDriver(MockAir air, MockAdapterDriver adapter) : IObserverDriver
{
    private readonly MockAir _air = air;
    private readonly MockAdapterDriver _adapter = adapter;

    public Task StartScanAsync(BleScanParameters parameters, IScanSink sink, CancellationToken cancellationToken)
    {
        _air.StartListening(new MockScan(_adapter, sink, parameters));
        return Task.CompletedTask;
    }

    public Task StopScanAsync(CancellationToken cancellationToken)
    {
        _air.StopListening(_adapter);
        return Task.CompletedTask;
    }
}

/// <summary> A scan from its start until its stop </summary>
internal sealed record MockScan(MockAdapterDriver Adapter, IScanSink Sink, BleScanParameters Parameters)
{
    /// <summary> Receives one advertising event; an active scan also gets the scan response of a scannable set </summary>
    public void Receive(MockAdvertisingState advertising, DateTimeOffset timestamp, Rssi rssi)
    {
        AdvertisingParameters parameters = advertising.Parameters;
        Sink.OnReport(CreateReport(advertising, parameters.Type, advertising.Data, timestamp, rssi));
        if (
            Parameters.ScanType is ScanType.Active
            && parameters.Type.HasFlag(BleEventType.Scannable)
            && advertising.ScanResponseData is { } scanResponse
        )
        {
            Sink.OnReport(
                CreateReport(advertising, parameters.Type | BleEventType.ScanResponse, scanResponse, timestamp, rssi)
            );
        }
    }

    private static GapAdvertisement CreateReport(
        MockAdvertisingState advertising,
        BleEventType eventType,
        AdvertisingData data,
        DateTimeOffset timestamp,
        Rssi rssi
    )
    {
        AdvertisingParameters parameters = advertising.Parameters;
        bool isLegacy = eventType.HasFlag(BleEventType.Legacy);
        return GapAdvertisement.Create(
            timestamp,
            eventType,
            advertising.Address,
            parameters.PrimaryPhy,
            isLegacy ? Physical.NotAvailable : parameters.SecondaryPhy,
            isLegacy ? AdvertisingSId.NoAdIProvided : parameters.AdvertisingSId,
            parameters.AdvertisingTxPower,
            rssi,
            PeriodicAdvertisingInterval.NoPeriodicAdvertising,
            eventType.HasFlag(BleEventType.Directed)
                ? parameters.PeerAddress ?? BleAddress.NotAvailable
                : BleAddress.NotAvailable,
            data
        );
    }
}
