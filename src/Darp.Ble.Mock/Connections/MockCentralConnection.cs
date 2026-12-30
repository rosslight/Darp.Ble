using Darp.Ble.Backends;
using Darp.Ble.Data;

namespace Darp.Ble.Mock.Connections;

/// <summary> The peripheral's side of a mock link </summary>
internal sealed class MockCentralConnection(MockLink link, BleAddress address) : ICentralConnectionDriver
{
    private readonly MockLink _link = link;

    public BleAddress Address { get; } = address;

    public int Mtu => _link.Mtu;

    public ValueTask NotifyAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    )
    {
        _link.Notify(characteristic, value.Span, cancellationToken);
        return ValueTask.CompletedTask;
    }

    public async Task DisconnectAsync()
    {
        await _link.SetStopped.ConfigureAwait(false);
        _link.DisconnectFromPeripheral();
    }
}
