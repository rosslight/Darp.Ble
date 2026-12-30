using System.Diagnostics.CodeAnalysis;

namespace Darp.Ble.Hci.Exceptions;

/// <summary> The controller reported a hardware error; it works again only after a reset </summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors")]
internal sealed class HciHardwareErrorException : HciException
{
    internal HciHardwareErrorException(byte hardwareCode)
        : base($"The controller reported the hardware error 0x{hardwareCode:X2}")
    {
        HardwareCode = hardwareCode;
    }

    /// <summary> The code of the error, whose meaning is up to the manufacturer of the controller </summary>
    public byte HardwareCode { get; }
}
