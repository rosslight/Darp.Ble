using Darp.Ble.Hci.Payload;

namespace Darp.Ble.Hci.Exceptions;

/// <summary> Represents an error caused by an ACL connection being disconnected while an operation was in-flight </summary>
internal sealed class HciConnectionDisconnectedException : HciException
{
    /// <summary> Initialize a new <see cref="HciConnectionDisconnectedException"/> </summary>
    /// <param name="connectionHandle"> The disconnected connection handle </param>
    /// <param name="operation"> The operation that was interrupted </param>
    /// <param name="disconnectReason"> The reported disconnect reason, if known </param>
    public HciConnectionDisconnectedException(
        ushort connectionHandle,
        string operation,
        HciCommandStatus? disconnectReason
    )
        : base(GetMessage(connectionHandle, operation, disconnectReason)) { }

    private static string GetMessage(ushort connectionHandle, string operation, HciCommandStatus? disconnectReason)
    {
        string message = $"Connection 0x{connectionHandle:X} was disconnected while performing {operation}";
        if (disconnectReason is { } reason)
            message += $" ({reason})";
        return message + ".";
    }
}
