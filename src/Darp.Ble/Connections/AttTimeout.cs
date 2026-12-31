using Darp.Ble.Backends;
using Darp.Ble.Data;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Connections;

/// <summary> Ends the connection when the peer takes too long to answer a transaction. Each transaction has its own time </summary>
internal sealed class AttTimeout : IAsyncDisposable
{
    /// <summary> How long a peer may take to answer a transaction (Core spec Vol 3 Part F 3.3.3) </summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _timeProvider;
    private readonly Func<DisconnectInfo, Func<bool>, bool> _tryEnd;
    private readonly object _peer;
    private readonly ILogger _logger;
    private readonly ITimer _timer;

    // The link's lock, so an answer and the end of the link are one before the other. Guards the fields below
    private readonly Lock _lock;
    private bool _isStopped;

    // The transaction waiting for its answer, and when it was sent, as a monotonic timestamp of the time provider
    private GattRequest? _transaction;
    private long _sentAt;

    /// <summary> Creates the timeout of one connection </summary>
    /// <param name="timeProvider"> The clock </param>
    /// <param name="tryEnd"> Ends the connection: see <see cref="LinkLifetime.TryEnd"/> </param>
    /// <param name="linkLock"> The lock under which the link ends </param>
    /// <param name="peer"> The peer, as logs may show it </param>
    /// <param name="logger"> The logger </param>
    public AttTimeout(
        TimeProvider timeProvider,
        Func<DisconnectInfo, Func<bool>, bool> tryEnd,
        Lock linkLock,
        object peer,
        ILogger logger
    )
    {
        _timeProvider = timeProvider;
        _tryEnd = tryEnd;
        _lock = linkLock;
        _peer = peer;
        _logger = logger;
        _timer = timeProvider.CreateTimer(
            _ => OnTimer(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
    }

    /// <summary> A transaction of the request was sent; its time runs from now on </summary>
    public void Start(GattRequest request)
    {
        lock (_lock)
        {
            if (_isStopped)
                return;
            _transaction = request;
            _sentAt = _timeProvider.GetTimestamp();
            _timer.Change(Limit, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary> The request waits for no answer anymore; nothing when another one does by now </summary>
    public void Clear(GattRequest request)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_transaction, request))
                return;
            _transaction = null;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary> The connection ended; nothing times out anymore </summary>
    public void Stop()
    {
        lock (_lock)
        {
            _isStopped = true;
            _transaction = null;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public ValueTask DisposeAsync() => _timer.DisposeAsync();

    private void OnTimer()
    {
        // The link decides, so the operations and Disconnected name the same reason. First: this timer does not fire again,
        // so nothing else would end the link
        if (_tryEnd(new DisconnectInfo(DisconnectReason.AttTimeout), IsOverdue))
            _logger.LogAttTimeout(_peer);
    }

    /// <summary>
    /// Whether the peer took too long to answer. The link ends in the same step then: an answer that is late by a moment does
    /// not count, and nothing follows it. Called under the link's lock
    /// </summary>
    private bool IsOverdue()
    {
        if (_transaction is null)
            return false;
        TimeSpan remaining = Limit - _timeProvider.GetElapsedTime(_sentAt);
        if (remaining <= TimeSpan.Zero)
            return true;
        // A timer armed for an earlier transaction may fire before the one waiting now is due
        _timer.Change(remaining, Timeout.InfiniteTimeSpan);
        return false;
    }
}
