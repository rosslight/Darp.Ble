namespace Darp.Ble.Hci.Host;

/// <summary>
/// The time from the first packet to the first failure, after which nothing the controller says counts any more. The end
/// never runs at the same time as the handling of a packet: it waits for that and follows on the read loop
/// </summary>
/// <param name="settle"> Tells everyone that the session is over; called once, never while a packet is handled </param>
internal sealed class HciSession(Action<Exception> settle)
{
    private readonly Action<Exception> _settle = settle;
    private bool _isSettled;
    private Exception? _failure;

    /// <summary> Guards the state of the session and of its commands, and whether a link is down. Nothing foreign runs under it </summary>
    public Lock Lock { get; } = new();

    /// <summary> Why the session is over; the first failure counts </summary>
    public Exception? Failure
    {
        get
        {
            lock (Lock)
                return _failure;
        }
    }

    /// <summary> Whether the read loop handles a packet; read under the lock </summary>
    public bool IsReceiving { get; private set; }

    /// <summary> Starts to handle a packet </summary>
    /// <returns> False once the session is over: the packet does not count </returns>
    public bool TryStartReceiving()
    {
        lock (Lock)
        {
            IsReceiving = _failure is null;
            return IsReceiving;
        }
    }

    /// <summary> The packet is handled; ends the session if it failed meanwhile </summary>
    public void StopReceiving()
    {
        lock (Lock)
            IsReceiving = false;
        Settle();
    }

    /// <summary> The session is over from here on; <see cref="Settle"/> has to follow </summary>
    public void Fail(Exception failure)
    {
        lock (Lock)
            _failure ??= failure;
    }

    /// <summary> Tells everyone once that the session is over, unless it is not or a packet is being handled: then that does it </summary>
    public void Settle()
    {
        Exception failure;
        lock (Lock)
        {
            if (_failure is null || IsReceiving || _isSettled)
                return;
            _isSettled = true;
            failure = _failure;
        }
        _settle(failure);
    }
}
