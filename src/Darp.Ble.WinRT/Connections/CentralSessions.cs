using System.Runtime.CompilerServices;

namespace Darp.Ble.WinRT.Connections;

/// <summary>
/// One central per device for as long as its connection lasts, across the GATT sessions Windows hands out. A connection
/// ends when one of its sessions closed, as they all close with the link, or when this app ended it; the device's next
/// activity is a new connection, and late callbacks of the old sessions are ignored. Not thread-safe: its owner calls it
/// under its own lock.
/// Generic over the session and central types so the bookkeeping builds and is tested without Windows
/// </summary>
internal sealed class CentralSessions<TSession, TCentral>
    where TSession : class
    where TCentral : class
{
    private readonly Dictionary<string, Connection> _byDevice = new(StringComparer.Ordinal);

    // Weak: Windows hands out a new session with almost every request, and each one that is kept costs handles in Windows'
    // Bluetooth service. Outlives the connection, so late callbacks do not bring it back: once the device connects again,
    // its old sessions say they are active too
    private readonly ConditionalWeakTable<TSession, Connection> _bySession = [];

    /// <summary>
    /// The central of the session's device; null for a session whose connection ended. Says whether the connection is
    /// new, so its central is announced and this session watched: it is the one that is kept until the connection ends
    /// </summary>
    public (TCentral? Central, bool IsNew) Resolve(string deviceId, TSession session, Func<TCentral> create)
    {
        if (_bySession.TryGetValue(session, out Connection? connection))
            return (connection.HasEnded ? null : connection.Central, false);
        bool isNew = !_byDevice.TryGetValue(deviceId, out connection);
        if (connection is null)
        {
            connection = new Connection(deviceId, create(), session);
            _byDevice[deviceId] = connection;
        }
        _bySession.Add(session, connection);
        return (connection.Central, isNew);
    }

    /// <summary> The central of a session; null once its connection ended </summary>
    public TCentral? Find(TSession session) =>
        _bySession.TryGetValue(session, out Connection? connection) && !connection.HasEnded ? connection.Central : null;

    /// <summary> A session closed, so its link is down; returns the central when that ended its connection </summary>
    public TCentral? Close(TSession session)
    {
        if (Find(session) is not { } central)
            return null;
        End(central);
        return central;
    }

    /// <summary> The central's connection ended; returns false when it had ended already </summary>
    public bool End(TCentral central)
    {
        Connection? connection = _byDevice.Values.FirstOrDefault(c => ReferenceEquals(c.Central, central));
        if (connection is null)
            return false;
        connection.End();
        _byDevice.Remove(connection.DeviceId);
        return true;
    }

    private sealed class Connection(string deviceId, TCentral central, TSession watched)
    {
        public string DeviceId { get; } = deviceId;
        public TCentral Central { get; } = central;

        // Kept because Windows raises no events of a session nobody holds; null once the connection ended
        private TSession? _watched = watched;

        public bool HasEnded => _watched is null;

        public void End() => _watched = null;
    }
}
