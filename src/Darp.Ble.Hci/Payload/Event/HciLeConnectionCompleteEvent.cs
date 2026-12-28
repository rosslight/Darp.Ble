using System.Runtime.InteropServices;
using Darp.BinaryObjects;
using Darp.Ble.Hci.Payload.Command;

namespace Darp.Ble.Hci.Payload.Event;

/// <summary> The HCI_LE_Connection_Complete event reports a new connection when the controller does not have, or may not send, the enhanced event </summary>
/// <seealso href="https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/Core-60/out/en/host-controller-interface/host-controller-interface-functional-specification.html"/>
[BinaryObject]
[StructLayout(LayoutKind.Auto)]
internal readonly partial record struct HciLeConnectionCompleteEvent : IHciLeMetaEvent<HciLeConnectionCompleteEvent>
{
    /// <inheritdoc />
    public static HciLeMetaSubEventType SubEventType => HciLeMetaSubEventType.HCI_LE_Connection_Complete;

    /// <inheritdoc />
    public required HciLeMetaSubEventType SubEventCode { get; init; }

    /// <summary> The Status </summary>
    public required HciCommandStatus Status { get; init; }

    /// <summary> Connection_Handle </summary>
    /// <remarks> Range: 0x0000 to 0x0EFF </remarks>
    public required ushort ConnectionHandle { get; init; }

    /// <summary> The Role </summary>
    public required HciLeConnectionRole Role { get; init; }

    /// <summary> The Peer_Address_Type </summary>
    public required byte PeerAddressType { get; init; }

    /// <summary> The Peer_Address </summary>
    public required UInt48 PeerAddress { get; init; }

    /// <summary> The Connection_Interval </summary>
    public required ushort ConnectionInterval { get; init; }

    /// <summary> The Peripheral_Latency </summary>
    public required ushort PeripheralLatency { get; init; }

    /// <summary> The Supervision_Timeout </summary>
    public required ushort SupervisionTimeout { get; init; }

    /// <summary> The Central_Clock_Accuracy </summary>
    public required byte CentralClockAccuracy { get; init; }

    /// <summary> The same report as the enhanced event, which adds the resolvable private addresses; here they are not known </summary>
    public HciLeEnhancedConnectionCompleteV1Event ToEnhanced() =>
        new()
        {
            SubEventCode = SubEventCode,
            Status = Status,
            ConnectionHandle = ConnectionHandle,
            Role = Role,
            PeerAddressType = PeerAddressType,
            PeerAddress = PeerAddress,
            LocalResolvablePrivateAddress = default,
            PeerResolvablePrivateAddress = default,
            ConnectionInterval = ConnectionInterval,
            PeripheralLatency = PeripheralLatency,
            SupervisionTimeout = SupervisionTimeout,
            CentralClockAccuracy = CentralClockAccuracy,
        };
}
