using Darp.BinaryObjects;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.Hci.Payload.Result;

/// <summary> Response to <see cref="HciLeSetAdvertisingSetRandomAddressCommand"/> </summary>
[BinaryObject]
internal readonly partial record struct HciLeSetAdvertisingSetRandomAddressResult : ICommandStatusResult
{
    /// <inheritdoc />
    public required HciCommandStatus Status { get; init; }
}
