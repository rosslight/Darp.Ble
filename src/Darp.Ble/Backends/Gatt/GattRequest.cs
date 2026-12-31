using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Connections;

namespace Darp.Ble.Backends;

/// <summary> One request on a connection, as its driver sees it. The core hands a connection's operations to the driver in call order </summary>
/// <remarks>
/// A request takes one or more ATT transactions, e.g. discovery page by page, and reports each one, so the core can time out
/// a peer that stops answering. A write without response has no transaction and gets its tokens directly
/// </remarks>
[Experimental(Experiments.Backends)]
public sealed class GattRequest
{
    private readonly RequestQueue _queue;
    private readonly CancellationToken _callerToken;

    internal GattRequest(
        RequestQueue queue,
        long startedAt,
        CancellationToken handOffToken,
        CancellationToken callerToken
    )
    {
        _queue = queue;
        StartedAt = startedAt;
        HandOffToken = handOffToken;
        _callerToken = callerToken;
    }

    /// <summary> Cancelled when the caller gives up or the connection ends, at any time until the driver's task ends </summary>
    /// <remarks>
    /// Pass it to waits before the first or a further transaction is sent, e.g. for buffer space. Never pass it to a transaction
    /// the backend accepted, nor to the wait for its answer: the next request starts once the driver's task ends, and could get
    /// the late answer. A transaction that was sent runs until its answer, or until the link is down.
    /// <para/>
    /// Do not pass it either to the wait before a transaction that has to follow although the caller gave up, such as the one
    /// that cancels a prepared write: the token is cancelled by then, so that transaction would never leave
    /// </remarks>
    public CancellationToken HandOffToken { get; }

    /// <summary> Whether the caller gave up, before or after the first transaction was sent </summary>
    /// <remarks> The result reaches nobody then. A request with several transactions checks it before each further one </remarks>
    public bool IsAbandoned => _callerToken.IsCancellationRequested;

    /// <summary> Changes under the link's lock </summary>
    internal GattRequestPhase Phase { get; set; }

    internal long StartedAt { get; }

    /// <summary> The backend accepted a transaction of the request; the ATT timeout runs until its answer </summary>
    public void OnTransactionSent() => _queue.OnTransactionSent(this);

    /// <summary> The answer of the transaction sent last arrived </summary>
    public void OnTransactionAnswered() => _queue.OnTransactionAnswered(this);
}
