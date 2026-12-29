using Darp.Ble.Backends;
using Darp.Ble.Diagnostics;
using Darp.Ble.Gatt;

namespace Darp.Ble.Connections;

/// <summary> The notifications of one characteristic on one connection: whether they are on, and the queues of its streams </summary>
/// <remarks> The connection owns it; the same channel serves every wrapper of the characteristic </remarks>
internal sealed class NotificationChannel(IRemoteCharacteristicDriver driver, string backend)
{
    private readonly IRemoteCharacteristicDriver _driver = driver;
    private readonly string _backend = backend;

    // Guards the fields below: the driver's thread delivers while the app subscribes and the connection's requests run
    private readonly Lock _lock = new();

    // Copy-on-write, so delivering a notification doesn't allocate beyond each stream's copy
    private ItemQueue<byte[]>[] _queues = [];

    // The peripheral's CCCD as the last write left it; off when enabling failed
    private bool _isOn;

    // Why the connection ended, once it did
    private DisconnectInfo? _end;

    /// <summary> Registers the queue of a new stream; a stream of an ended connection ends at once the same way </summary>
    public NotificationStream<T> Subscribe<T>(QueueOptions queue, Func<byte[], T> decode)
    {
        var items = new ItemQueue<byte[]>(queue, onDrop: CountDrop);
        DisconnectInfo? end;
        lock (_lock)
        {
            end = _end;
            if (end is null)
                _queues = [.. _queues, items];
        }
        if (end is not null)
            items.Complete(ErrorOf(end));
        return new NotificationStream<T>(this, items, decode);
    }

    /// <summary> Runs on the driver's thread; allocation-free with the fixed tags </summary>
    private void CountDrop() =>
        Telemetry.Dropped.Add(
            1,
            new System.Diagnostics.TagList
            {
                { Telemetry.BackendTag, _backend },
                { Telemetry.QueueTag, "notifications" },
            }
        );

    public void Remove(ItemQueue<byte[]> queue)
    {
        lock (_lock)
            _queues = Without(_queues, queue);
    }

    /// <summary> Throws unless notifications are on; a stream that already ended can always be read to its end </summary>
    public void EnsureReadable(ItemQueue<byte[]> queue)
    {
        lock (_lock)
        {
            if (_isOn || queue.IsCompleted)
                return;
        }
        throw new InvalidOperationException(
            "Notifications are not enabled; call EnableNotificationsAsync before enumerating the stream"
        );
    }

    /// <summary> A notification arrived; every stream gets its own copy. Called on the driver's thread </summary>
    public void Deliver(ReadOnlySpan<byte> value)
    {
        ItemQueue<byte[]>[] queues;
        lock (_lock)
            queues = _queues;
        foreach (ItemQueue<byte[]> queue in queues)
        {
            if (!queue.TryWrite(value.ToArray()))
                Remove(queue);
        }
    }

    /// <summary> Writes the CCCD to turn notifications on, unless they are surely on when the request's turn comes </summary>
    public Task EnableAsync(ConnectedPeripheral connection, CancellationToken cancellationToken) =>
        SetAsync(connection, enabled: true, cancellationToken);

    /// <summary> Writes the CCCD to turn notifications off; every open stream ends </summary>
    public Task DisableAsync(ConnectedPeripheral connection, CancellationToken cancellationToken) =>
        SetAsync(connection, enabled: false, cancellationToken);

    /// <summary> The connection ended: streams end normally after a local end, with the disconnection otherwise </summary>
    public void End(DisconnectInfo info)
    {
        ItemQueue<byte[]>[] queues;
        lock (_lock)
        {
            _end = info;
            queues = _queues;
            _queues = [];
        }
        Complete(queues, ErrorOf(info));
    }

    private static BleDisconnectedException? ErrorOf(DisconnectInfo info) =>
        info.Reason is DisconnectReason.LocalRequest ? null : new BleDisconnectedException(info);

    private Task SetAsync(ConnectedPeripheral connection, bool enabled, CancellationToken cancellationToken) =>
        connection.RunAsync(
            GattOperation.SetNotifications(_driver.Uuid, enabled),
            request => WriteCccdAsync(enabled, request),
            cancellationToken
        );

    private async Task WriteCccdAsync(bool enabled, GattRequest request)
    {
        bool isOn;
        lock (_lock)
            isOn = _isOn;
        try
        {
            if (isOn != enabled || (enabled && _driver.NotificationsMayBeOff))
                await _driver.SetNotificationsAsync(enabled, request).ConfigureAwait(false);
        }
        catch (Exception e) when (enabled && e is not OperationCanceledException)
        {
            // Notifications that were on before may be off by now, which is why the driver was asked again
            lock (_lock)
                _isOn = false;
            EndStreams(new InvalidOperationException("Enabling notifications failed", e));
            throw;
        }
        // The device's actual state, also when the caller gave up meanwhile
        lock (_lock)
            _isOn = enabled;
        if (!enabled)
            EndStreams(new InvalidOperationException("Notifications were disabled"));
    }

    private void EndStreams(Exception error)
    {
        ItemQueue<byte[]>[] queues;
        lock (_lock)
        {
            queues = _queues;
            _queues = [];
        }
        Complete(queues, error);
    }

    private static void Complete(ItemQueue<byte[]>[] queues, Exception? error)
    {
        foreach (ItemQueue<byte[]> queue in queues)
            queue.Complete(error);
    }

    private static ItemQueue<byte[]>[] Without(ItemQueue<byte[]>[] queues, ItemQueue<byte[]> queue) =>
        Array.IndexOf(queues, queue) < 0 ? queues : [.. queues.Where(q => !ReferenceEquals(q, queue))];
}
