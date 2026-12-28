using Darp.BinaryObjects;
using Darp.Ble.Hci.Package;
using Microsoft.Extensions.Logging;

namespace Darp.Ble.Hci.Host;

/// <summary>
/// Keeps ACL data that arrived before the event that reports its link. Over USB, and with some firmware, data and events take
/// separate ways to the host, so either can overtake the other by a little
/// </summary>
/// <remarks>
/// For the same reason the last data of a link may arrive after its end was reported. It cannot be told from the first data of
/// the next link on the handle, so for as long as data is kept, none is taken for a handle whose link ended. A request that
/// overtakes the report of its link so soon after the link before is lost. Data of the old link that arrives only once the
/// next one is up is not noticed.
/// Not safe for several threads; only the one that handles the received packets uses it
/// </remarks>
/// <param name="timeProvider"> The clock </param>
/// <param name="logger"> Learns of the data that is dropped </param>
internal sealed class EarlyAclData(TimeProvider timeProvider, ILogger? logger)
{
    // Far longer than one can overtake the other, also when the host is busy, and far shorter than the 30 s a peer waits for
    // the answer to a request
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(1);

    // Packets of all handles together. A peer sends little before its first request is answered
    private const int MaxCount = 32;

    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger? _logger = logger;

    // In the order they arrived
    private readonly Queue<(HciAclPacket Packet, long ReceivedAt)> _packets = [];

    // Reach no link, and are not logged yet
    private readonly Queue<HciAclPacket> _dropped = [];

    // When the last link on a handle ended
    private readonly Dictionary<ushort, long> _linkEnds = [];

    /// <summary> Keeps a packet for a handle without a link, or drops it when it may be of an ended link or there is no room </summary>
    public void Add(HciAclPacket packet)
    {
        if (
            _packets.Count >= MaxCount
            || (_linkEnds.TryGetValue(packet.ConnectionHandle, out long endedAt) && !IsOver(endedAt))
        )
        {
            Drop(packet);
            return;
        }
        // Before the log, as the app's logger takes time that would not count
        _packets.Enqueue((packet, _timeProvider.GetTimestamp()));
        _logger?.LogAclPacketBeforeConnection(packet.ConnectionHandle);
    }

    /// <summary> Drops a packet, which <see cref="LogDropped"/> logs </summary>
    public void Drop(HciAclPacket packet) => _dropped.Enqueue(packet);

    /// <summary> Drops all packets, as their links are gone </summary>
    public void DropAll()
    {
        while (_packets.TryDequeue(out (HciAclPacket Packet, long ReceivedAt) next))
            Drop(next.Packet);
    }

    /// <summary> Drops the packets whose link did not come up in time; called with every packet, so without a timer </summary>
    public void DropExpired()
    {
        while (_packets.TryPeek(out (HciAclPacket Packet, long ReceivedAt) oldest) && IsOver(oldest.ReceivedAt))
        {
            _packets.Dequeue();
            Drop(oldest.Packet);
        }
    }

    /// <summary> Takes the packets of a link that came up, in the order they arrived </summary>
    public IReadOnlyList<HciAclPacket> Take(ushort connectionHandle)
    {
        List<HciAclPacket> taken = [];
        // Each packet once; the ones of other handles keep their order
        for (int left = _packets.Count; left > 0; left--)
        {
            (HciAclPacket Packet, long ReceivedAt) next = _packets.Dequeue();
            if (next.Packet.ConnectionHandle == connectionHandle)
                taken.Add(next.Packet);
            else
                _packets.Enqueue(next);
        }
        return taken;
    }

    /// <summary> The link on a handle ended, so the data that came for it does not belong to the next one </summary>
    public void OnLinkEnded(ushort connectionHandle)
    {
        _linkEnds[connectionHandle] = _timeProvider.GetTimestamp();
        foreach (HciAclPacket packet in Take(connectionHandle))
            Drop(packet);
    }

    /// <summary>
    /// Logs the packets that were dropped. Comes once a received packet was handled: the app's logger takes time, in which
    /// a command may go that the received packet would have held back
    /// </summary>
    public void LogDropped()
    {
        while (_dropped.TryDequeue(out HciAclPacket packet))
        {
            if (_logger?.IsEnabled(LogLevel.Warning) is not true)
                continue;
            using (_logger.BeginPayloadScope(LogLevel.Warning, packet.ToArrayLittleEndian()))
            {
                _logger.LogAclPacketWithoutConnection(packet.ConnectionHandle);
            }
        }
    }

    private bool IsOver(long since) => _timeProvider.GetElapsedTime(since) >= MaxAge;
}
