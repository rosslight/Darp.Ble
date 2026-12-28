using Darp.Ble.Backends;
using Darp.Ble.Data;

namespace Darp.Ble.Tests.Connections;

internal sealed class TestCentralConnection(TestPeripheralDriver driver, BleAddress address) : ICentralConnectionDriver
{
    private readonly TestPeripheralDriver _driver = driver;

    public BleAddress Address { get; } = address;

    public int Mtu { get; set; } = 23;

    public ValueTask NotifyAsync(
        GattCharacteristicDefinition characteristic,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken
    ) => _driver.NotifyAsync(this, characteristic, value, cancellationToken);

    public Task DisconnectAsync() => _driver.DisconnectAsync(this);
}
