namespace Darp.Ble.Hci.Payload.Event;

/// <summary> The role of the hci connection </summary>
internal enum HciLeConnectionRole : byte
{
    /// <summary> The connection is in central role </summary>
    Central = 0x00,

    /// <summary> The connection is in peripheral role </summary>
    Peripheral = 0x01,
}
