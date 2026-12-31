using Darp.Ble.Backends;
using Darp.Ble.Data;

namespace Darp.Ble.Tests.Lifecycle;

/// <summary> An adapter driver with the roles a test gives it </summary>
internal sealed class TestAdapterDriver : IBleAdapterDriver
{
    public Capabilities Features { get; init; }

    public IObserverDriver? Observer { get; init; }

    public IBroadcasterDriver? Broadcaster { get; init; }

    public ICentralDriver? Central { get; init; }

    public IPeripheralDriver? Peripheral { get; init; }

    /// <summary> What disposal throws; it succeeds when null </summary>
    public Exception? DisposalFailure { get; init; }

    public BleAddress RandomAddress { get; private set; } = BleAddress.NotAvailable;

    public int DisposeCount { get; private set; }

    public Task SetRandomAddressAsync(BleAddress address, CancellationToken cancellationToken)
    {
        RandomAddress = address;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        return DisposalFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(DisposalFailure);
    }
}
