using System.Diagnostics.CodeAnalysis;

namespace Darp.Ble.Hci.Payload.L2Cap;

/// <summary> The codes of the commands on the L2CAP signalling channels </summary>
/// <seealso href="https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/Core-60/out/en/host/logical-link-control-and-adaptation-protocol-specification.html"/>
[SuppressMessage("ReSharper", "InconsistentNaming")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores")]
internal enum L2CapSignalingCode : byte
{
    /// <summary> Invalid code </summary>
    None,

    /// <summary> Rejects a command that is unknown or cannot be answered with its own response </summary>
    L2CAP_COMMAND_REJECT_RSP = 0x01,

    /// <summary> Answers a request for a connection-oriented channel </summary>
    L2CAP_CONNECTION_RSP = 0x03,

    /// <summary> Answers a request to configure a channel </summary>
    L2CAP_CONFIGURATION_RSP = 0x05,

    /// <summary> Asks to close a channel </summary>
    L2CAP_DISCONNECTION_REQ = 0x06,

    /// <summary> Answers a request to close a channel </summary>
    L2CAP_DISCONNECTION_RSP = 0x07,

    /// <summary> Answers an echo request </summary>
    L2CAP_ECHO_RSP = 0x09,

    /// <summary> Answers a request for information about the host </summary>
    L2CAP_INFORMATION_RSP = 0x0B,

    /// <summary> A peripheral asks its central for other connection parameters </summary>
    L2CAP_CONNECTION_PARAMETER_UPDATE_REQ = 0x12,

    /// <summary> Answers a request for other connection parameters </summary>
    L2CAP_CONNECTION_PARAMETER_UPDATE_RSP = 0x13,

    /// <summary> Asks for an LE credit-based channel </summary>
    L2CAP_LE_CREDIT_BASED_CONNECTION_REQ = 0x14,

    /// <summary> Answers a request for an LE credit-based channel </summary>
    L2CAP_LE_CREDIT_BASED_CONNECTION_RSP = 0x15,

    /// <summary> Gives credits for a credit-based channel </summary>
    L2CAP_FLOW_CONTROL_CREDIT_IND = 0x16,

    /// <summary> Asks for up to five credit-based channels </summary>
    L2CAP_CREDIT_BASED_CONNECTION_REQ = 0x17,

    /// <summary> Answers a request for up to five credit-based channels </summary>
    L2CAP_CREDIT_BASED_CONNECTION_RSP = 0x18,

    /// <summary> Asks to reconfigure credit-based channels </summary>
    L2CAP_CREDIT_BASED_RECONFIGURE_REQ = 0x19,

    /// <summary> Answers a request to reconfigure credit-based channels </summary>
    L2CAP_CREDIT_BASED_RECONFIGURE_RSP = 0x1A,
}
