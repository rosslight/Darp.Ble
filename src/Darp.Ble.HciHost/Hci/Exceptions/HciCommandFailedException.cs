using System.Diagnostics.CodeAnalysis;
using Darp.Ble.Hci.Package;
using Darp.Ble.Hci.Payload;

namespace Darp.Ble.Hci.Exceptions;

/// <summary> The controller rejected a command </summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors")]
internal sealed class HciCommandFailedException : HciException
{
    internal HciCommandFailedException(HciOpCode opCode, HciCommandStatus status)
        : base($"The controller rejected {opCode}: {status}")
    {
        Status = status;
    }

    /// <summary> Why the controller rejected the command </summary>
    public HciCommandStatus Status { get; }
}
