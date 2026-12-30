using System.IO.Ports;
using Microsoft.Win32.SafeHandles;

namespace Darp.Ble.HciHost;

/// <summary> Opens serial ports of HCI controllers </summary>
internal static class SerialHciPort
{
    /// <summary> Opens the port with the defaults of <see cref="SerialPort"/> </summary>
    /// <param name="portName"> The serial port, e.g. COM3 or /dev/ttyACM0 </param>
    /// <returns>
    /// The bytes of the port. Closing them closes the port, without the flush of <see cref="SerialPort.Close"/>, which on
    /// Linux waits without a limit for a device that takes no data
    /// </returns>
    /// <exception cref="BleOpenException"> The user may not open the port </exception>
    public static Stream Open(string portName)
    {
#pragma warning disable CA2000 // Holds nothing but its stream, which the caller closes
        var port = new SerialPort(portName);
#pragma warning restore CA2000
        try
        {
            port.Open();
        }
        catch (UnauthorizedAccessException) when (FindDenial(portName) is { } denial)
        {
            throw new BleOpenException(
                BleOpenErrorKind.MissingPermission,
                $"The user may not open the serial port '{portName}'; on Linux, the user needs to be in the group that "
                    + "owns the port, e.g. dialout",
                isTransient: false,
                nativeCode: denial.InnerException?.HResult,
                innerException: denial
            );
        }
        return port.BaseStream;
    }

    /// <summary>
    /// Why the serial port could not be opened, when the user may not open it. Outside Windows every failure to open a
    /// serial port is an <see cref="UnauthorizedAccessException"/>, also for a port that is not there, and on Linux the
    /// error number in it is wrong on the first open of a process. Opening the port as a file tells the cause; it did not
    /// open just now, so this does not touch the device. Windows opens a serial port exclusively and denies it while
    /// another process uses it; its error does not tell that apart from an access rule, the rarer cause
    /// </summary>
    /// <returns> The denial, with the platform's error number in its inner exception; null when the cause is another </returns>
    private static UnauthorizedAccessException? FindDenial(string portName)
    {
        if (OperatingSystem.IsWindows())
            return null;
        try
        {
            using SafeFileHandle handle = File.OpenHandle(
                portName,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite
            );
            return null;
        }
        catch (UnauthorizedAccessException denial)
        {
            return denial;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
