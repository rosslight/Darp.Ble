using Darp.Ble.Backends;

namespace Darp.Ble.Connections;

/// <summary> The sink of one connection. Holds back a disconnect that arrives before the connection object exists </summary>
internal sealed class ConnectionEvents : IConnectionSink
{
    private readonly Lock _lock = new();
    private ConnectedPeripheral? _connection;
    private DisconnectInfo? _earlyDisconnect;

    public void OnDisconnected(DisconnectInfo info)
    {
        ConnectedPeripheral? connection;
        lock (_lock)
        {
            connection = _connection;
            if (connection is null)
                _earlyDisconnect ??= info;
        }
        _ = connection?.End(info, takeLinkDown: false);
    }

    /// <summary> A notification before the connection object exists has no stream and is dropped </summary>
    public void OnNotification(IRemoteCharacteristicDriver characteristic, ReadOnlySpan<byte> value)
    {
        ConnectedPeripheral? connection;
        lock (_lock)
            connection = _connection;
        connection?.OnNotification(characteristic, value);
    }

    /// <summary> A change before the connection object exists is part of the exchange that follows </summary>
    public void OnMtuChanged(int mtu)
    {
        ConnectedPeripheral? connection;
        lock (_lock)
            connection = _connection;
        connection?.OnMtuChanged(mtu);
    }

    public void Attach(ConnectedPeripheral connection)
    {
        DisconnectInfo? earlyDisconnect;
        lock (_lock)
        {
            _connection = connection;
            earlyDisconnect = _earlyDisconnect;
        }
        if (earlyDisconnect is not null)
            _ = connection.End(earlyDisconnect, takeLinkDown: false);
    }
}
