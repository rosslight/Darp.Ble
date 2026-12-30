using Darp.Ble.Backends;
using Darp.Ble.Data;
using Darp.Ble.Hci.Payload.Event;

namespace Darp.Ble.HciHost.Connections;

/// <summary> One attempt of this adapter to connect to a peripheral as a central. <see cref="HciHostCentralDriver"/> tells it how it ended </summary>
internal sealed class ConnectAttempt(IConnectionSink sink, BleAddress peer)
{
    private readonly BleAddress _peer = peer;
    private readonly TaskCompletionSource<HciHostConnectionDriver> _end = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary> Receives the events of the link </summary>
    public IConnectionSink Sink { get; } = sink;

    /// <summary> Whether the controller reported the end of the attempt, or is lost </summary>
    public bool HasEnded => _end.Task.IsCompleted;

    /// <summary> Whether the controller accepted to connect, so it reports the end of the attempt at some point </summary>
    public bool IsStarted { get; set; }

    /// <summary> Whether the controller may still connect </summary>
    public bool MayRun => IsStarted && !HasEnded;

    /// <summary> The link that came up; null once <see cref="TakeLinkAsync"/> returned it </summary>
    public HciHostConnectionDriver? UntakenLink { get; private set; }

    /// <summary> Whether a link the controller reports as up is the one this attempt waits for </summary>
    public bool WaitsFor(HciLeEnhancedConnectionCompleteV1Event hciEvent) =>
        !HasEnded
        && hciEvent.PeerAddress.ToUInt64() == _peer.Value.ToUInt64()
        && IsRandom(hciEvent.PeerAddressType) == IsRandom((byte)_peer.Type);

    // A peer the controller knows by its identity has the types 0x02 and 0x03 for public and random
    private static bool IsRandom(byte addressType) => (addressType & 0x01) != 0;

    public void Succeed(HciHostConnectionDriver link)
    {
        UntakenLink = link;
        _end.TrySetResult(link);
    }

    public void Fail(Exception exception)
    {
        _end.TrySetException(exception);
        // Nobody waits for the end when the command to connect failed too; looking at the exception here observes it
        _ = _end.Task.Exception;
    }

    /// <summary> Waits for the link; the caller owns it from then on </summary>
    /// <exception cref="Darp.Ble.Connections.BleConnectException"> The attempt ended without a link </exception>
    /// <exception cref="TimeoutException"> The controller did not report the end of the attempt in time </exception>
    public async Task<HciHostConnectionDriver> TakeLinkAsync(
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        HciHostConnectionDriver link = await _end
            .Task.WaitAsync(timeout, timeProvider, cancellationToken)
            .ConfigureAwait(false);
        UntakenLink = null;
        return link;
    }
}
