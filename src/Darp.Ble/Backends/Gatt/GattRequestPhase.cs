namespace Darp.Ble.Backends;

/// <summary> How far a request got at its driver </summary>
internal enum GattRequestPhase
{
    /// <summary> The driver has it, and nothing was sent yet; no other operation may follow </summary>
    Unsent,

    /// <summary> Its first transaction was sent </summary>
    Sent,

    /// <summary> The driver's task ended </summary>
    Ended,
}
