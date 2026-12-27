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

    // The queues of the streams being read. A stream is only read while notifications are on or being enabled
    private readonly HashSet<ItemQueue<byte[]>> _reading = [];

    // The peripheral's CCCD as the last write left it; off when enabling failed
    private bool _isOn;

    // Enables still running
    private int _enabling;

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

    /// <summary> Throws unless notifications are on or being enabled; a stream that already ended can always be read to its end </summary>
    public void StartReading(ItemQueue<byte[]> queue)
    {
        lock (_lock)
        {
            if (_isOn || _enabling > 0 || queue.IsCompleted)
            {
                _reading.Add(queue);
                return;
            }
        }
        throw new InvalidOperationException(
            "Notifications are not enabled; call EnableNotificationsAsync before enumerating the stream"
        );
    }

    /// <summary> The stream is not read anymore, for now or for good </summary>
    public void StopReading(ItemQueue<byte[]> queue)
    {
        lock (_lock)
            _reading.Remove(queue);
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

    private async Task SetAsync(ConnectedPeripheral connection, bool enabled, CancellationToken cancellationToken)
    {
        var attempt = new Attempt();
        if (enabled)
        {
            lock (_lock)
                _enabling++;
        }
        try
        {
            await connection
                .RunAsync(
                    GattOperation.SetNotifications(_driver.Uuid, enabled),
                    request => WriteCccdAsync(enabled, attempt, request),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            // A request that never reached the driver still has to give up its part in enabling
            if (enabled && !attempt.Started)
                EndEnabling(error: null);
        }
    }

    private async Task WriteCccdAsync(bool enabled, Attempt attempt, GattRequest request)
    {
        attempt.Started = true;
        Exception? error = null;
        try
        {
            bool isOn;
            lock (_lock)
                isOn = _isOn;
            if (isOn != enabled || (enabled && _driver.NotificationsMayBeOff))
                await _driver.SetNotificationsAsync(enabled, request).ConfigureAwait(false);
            // The device's actual state, also when the caller gave up meanwhile
            lock (_lock)
                _isOn = enabled;
        }
        catch (Exception e)
        {
            error = e;
            // Notifications that were on before may be off by now, which is why the driver was asked again
            if (enabled && e is not OperationCanceledException)
            {
                lock (_lock)
                    _isOn = false;
            }
            throw;
        }
        finally
        {
            if (enabled)
                EndEnabling(error);
            else if (error is null)
                EndStreams(new InvalidOperationException("Notifications were disabled"));
        }
    }

    /// <summary>
    /// One enable ended. When it was the last one and notifications are off, a stream being read would wait for nothing, so it
    /// ends. The others end only when enabling failed: a caller that gave up says nothing about the streams of other users,
    /// who may still enable notifications themselves
    /// </summary>
    private void EndEnabling(Exception? error)
    {
        bool gaveUp = error is null or OperationCanceledException;
        ItemQueue<byte[]>[] ending;
        lock (_lock)
        {
            _enabling--;
            if (_isOn || _enabling > 0)
                return;
            ending = gaveUp ? [.. _queues.Where(_reading.Contains)] : _queues;
            _queues = gaveUp ? [.. _queues.Except(ending)] : [];
        }
        string message = gaveUp ? "Enabling notifications was cancelled" : "Enabling notifications failed";
        Complete(ending, new InvalidOperationException(message, error));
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

    /// <summary> Whether a CCCD request reached the driver </summary>
    private sealed class Attempt
    {
        public bool Started { get; set; }
    }
}
