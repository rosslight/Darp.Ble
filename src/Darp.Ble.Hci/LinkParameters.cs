namespace Darp.Ble.Hci;

/// <summary> The timing of a link, as last agreed with the peer </summary>
/// <param name="Interval"> The time between two connection events </param>
/// <param name="PeripheralLatency"> The connection events in a row the peripheral may skip </param>
/// <param name="SupervisionTimeout"> How long the link lasts without a packet from the peer </param>
internal sealed record LinkParameters(TimeSpan Interval, int PeripheralLatency, TimeSpan SupervisionTimeout)
{
    /// <summary> Converts the controller's units: 1.25 ms for the interval and 10 ms for the supervision timeout </summary>
    public static LinkParameters FromUnits(ushort interval, ushort peripheralLatency, ushort supervisionTimeout) =>
        new(
            TimeSpan.FromMicroseconds(interval * 1250L),
            peripheralLatency,
            TimeSpan.FromMilliseconds(supervisionTimeout * 10L)
        );
}
