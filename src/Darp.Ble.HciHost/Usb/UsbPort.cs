using System.Runtime.InteropServices;

namespace Darp.Ble.HciHost.Usb;

/// <summary> Helpers when working with USB ports </summary>
internal static class UsbPort
{
    /// <summary>
    /// Enumerates serial USB ports
    /// </summary>
    /// <returns>An enumerable with information about connected usb ports</returns>
    /// <exception cref="NotSupportedException">This code was executed on an operating system which is not supported</exception>
    public static IEnumerable<UsbPortInfo> GetPortInfos()
    {
        if (OperatingSystem.IsWindows())
            return UsbPortWin.GetPortInfos();
        if (OperatingSystem.IsLinux())
            return UsbPortLinux.GetPortInfos();
        if (OperatingSystem.IsMacOS())
            return UsbPortMac.GetPortInfos();
        throw new NotSupportedException($"Invalid operating system {RuntimeInformation.OSDescription}");
    }
}
