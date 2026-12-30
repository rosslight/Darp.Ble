using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;

namespace Darp.Ble.Tests.Advertising;

/// <summary> An advertising set that records its calls; its broadcaster decides which ones fail </summary>
internal sealed class TestAdvertisingSetDriver(TestBroadcasterDriver broadcaster, IAdvertisingSetSink sink)
    : IAdvertisingSetDriver
{
    private readonly TestBroadcasterDriver _broadcaster = broadcaster;

    /// <summary> Where the set reports what the backend did on its own </summary>
    public IAdvertisingSetSink Sink { get; } = sink;

    public List<string> Calls { get; } = [];

    public BleAddress RandomAddress { get; private set; } = new(BleAddressType.Random, (UInt48)0xC0FFEE);

    /// <summary> Runs while the set starts, also when that fails </summary>
    public Action? OnStarting { get; set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        OnStarting?.Invoke();
        return Record("start");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Record("stop");

    public Task SetParametersAsync(AdvertisingParameters parameters, CancellationToken cancellationToken) =>
        Record("parameters");

    public Task SetDataAsync(AdvertisingData data, CancellationToken cancellationToken) => Record("data");

    public Task SetScanResponseDataAsync(AdvertisingData data, CancellationToken cancellationToken) =>
        Record("scan response");

    public Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken)
    {
        RandomAddress = address;
        return Record("address");
    }

    public ValueTask DisposeAsync() => new(Record("dispose"));

    private Task Record(string operation)
    {
        if (_broadcaster.Failing.Contains(operation))
            return Task.FromException(_broadcaster.Failure);
        Calls.Add(operation);
        return Task.CompletedTask;
    }
}
