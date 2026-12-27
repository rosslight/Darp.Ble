using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Gap;

namespace Darp.Ble.Tests.Advertising;

/// <summary> An advertising set that records its calls; its broadcaster decides which ones fail </summary>
internal sealed class TestAdvertisingSetDriver(TestBroadcasterDriver broadcaster) : IAdvertisingSetDriver
{
    private readonly TestBroadcasterDriver _broadcaster = broadcaster;

    private IAdvertisingSetSink? _sink;

    /// <summary> Where the current or the last run reports what the backend did on its own </summary>
    public IAdvertisingSetSink Sink => _sink ?? throw new InvalidOperationException("The set never started");

    public List<string> Calls { get; } = [];

    /// <summary> When set, disposal waits until the test completes it </summary>
    public TaskCompletionSource? HoldDisposal { get; set; }

    public BleAddress RandomAddress { get; private set; } = new(BleAddressType.Random, (UInt48)0xC0FFEE);

    /// <summary> Runs while the set starts, also when that fails </summary>
    public Action? OnStarting { get; set; }

    /// <summary> Runs while the set stops </summary>
    public Action? OnStopping { get; set; }

    /// <summary> Whether starting never completes, unless it is cancelled </summary>
    /// <remarks> Cancelling it runs the code that awaits it at once, on the thread that cancels </remarks>
    public bool StartHangs { get; set; }

    public Task StartAsync(IAdvertisingSetSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        OnStarting?.Invoke();
        return StartHangs ? new TaskCompletionSource().Task.WaitAsync(cancellationToken) : Record("start");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        OnStopping?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        return Record("stop");
    }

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

    public async ValueTask DisposeAsync()
    {
        if (HoldDisposal is not null)
            await HoldDisposal.Task.ConfigureAwait(false);
        await Record("dispose").ConfigureAwait(false);
    }

    private Task Record(string operation)
    {
        if (_broadcaster.Failing.Contains(operation))
            return Task.FromException(new InvalidOperationException($"The controller rejected {operation}"));
        Calls.Add(operation);
        return Task.CompletedTask;
    }
}
