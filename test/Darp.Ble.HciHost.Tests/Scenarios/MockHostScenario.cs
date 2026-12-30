using Darp.Ble.Connections;
using Darp.Ble.Gatt;
using Darp.Ble.Testing;

namespace Darp.Ble.HciHost.Tests.Scenarios;

/// <summary> A simulated peripheral of the Mock backend hosting the service; the mock adapter is the central </summary>
internal sealed class MockHostScenario(
    MockHost mock,
    ConnectedPeripheral connection,
    RemoteGattCharacteristic characteristic
) : IHostScenario
{
    private readonly MockHost _mock = mock;
    private readonly ConnectedPeripheral _connection = connection;
    private readonly RemoteGattCharacteristic _characteristic = characteristic;
    private Task<byte[]>? _started;

    public static async Task<IHostScenario> StartAsync(Action<LocalGattServiceBuilder> build)
    {
        MockHost mock = await MockHost.OpenAsync(build);
        ConnectedPeripheral connection = await mock.ConnectAsync();
        RemoteGattCharacteristic characteristic = (await MockHost.DiscoverAsync(connection))[0];
        return new MockHostScenario(mock, connection, characteristic);
    }

    public BleAdapter Host => _mock.Host;

    public Task<byte[]> ReadAsync() => _characteristic.ReadAsync(TestContext.Current.CancellationToken);

    public Task StartReadAsync()
    {
        _started = _characteristic.ReadAsync(TestContext.Current.CancellationToken);
        return Task.CompletedTask;
    }

    public async Task<GattProtocolStatus> WriteAsync(byte[] value)
    {
        try
        {
            await _characteristic.WriteAsync(value, TestContext.Current.CancellationToken);
            return GattProtocolStatus.Success;
        }
        catch (GattException e) when (e.AttStatus is { } status)
        {
            return status;
        }
    }

    public Task DisconnectAsync() => _connection.DisconnectAsync(TestContext.Current.CancellationToken);

    public async Task<bool> GotAnswerAsync()
    {
        if (_started is null)
            return false;
        try
        {
            await _started.WithWatchdog();
            return true;
        }
        catch (GattException)
        {
            return true;
        }
        catch (BleDisconnectedException)
        {
            return false;
        }
    }

    public ValueTask DisposeAsync() => _mock.DisposeAsync();
}
