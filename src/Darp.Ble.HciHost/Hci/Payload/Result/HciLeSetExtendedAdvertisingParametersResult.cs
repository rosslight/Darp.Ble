using Darp.BinaryObjects;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.Hci.Payload.Result;

/// <summary> Response to <see cref="HciLeSetExtendedAdvertisingParametersV1Command"/> </summary>
[BinaryObject]
internal readonly partial record struct HciLeSetExtendedAdvertisingParametersResult
{
    /// <summary> Whether the controller accepted the command </summary>
    public required HciCommandStatus Status { get; init; }

    /// <summary> Selected_TX_Power </summary>
    public required sbyte SelectedTxPower { get; init; }
}
