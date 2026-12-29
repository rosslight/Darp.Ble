using Darp.Ble.Backends;
using Darp.Ble.Connections;
using Darp.Ble.Data;
using Darp.Ble.Mock.Gap;

namespace Darp.Ble.Mock.Connections;

/// <summary> Connects to sets that advertise connectable in the air; anything else is unreachable at once </summary>
internal sealed class MockCentralDriver(MockAir air, MockAdapterDriver adapter) : ICentralDriver
{
    private readonly MockAir _air = air;
    private readonly MockAdapterDriver _adapter = adapter;

    /// <summary> The address peripherals see the central connect from </summary>
    public BleAddress Address => _adapter.RandomAddress;

    public async Task<IConnectionDriver> ConnectAsync(
        BleAddress address,
        BleConnectionParameters parameters,
        IConnectionSink sink,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        MockAdvertisingSetDriver? set = _air.FindConnectable(_adapter, address);
        MockLink? link = set is null ? null : await set.ConnectAsync(this, sink).ConfigureAwait(false);
        if (set is null || link is null)
        {
            throw new BleConnectException(
                BleConnectErrorKind.Unreachable,
                $"No mock peripheral in range advertises connectable as {address}"
            );
        }
        // Added first, then checked: either a Leave finds the link, or this check finds a device that left
        _air.Add(link);
        if (!_adapter.IsInRange || !set.Adapter.IsInRange)
            link.Lose(DisconnectReason.LinkLost);
        return link.Central;
    }
}
