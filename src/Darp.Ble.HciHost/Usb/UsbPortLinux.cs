using System.Diagnostics;
using System.IO.Ports;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Darp.Ble.HciHost.Usb;

internal static class UsbPortLinux
{
    [SupportedOSPlatform("linux")]
    public static IEnumerable<UsbPortInfo> GetPortInfos()
    {
        foreach (string strPortName in SerialPort.GetPortNames())
        {
            ushort vendorId;
            ushort productId;
            try
            {
                string output = CallUdevAdm(strPortName);
                vendorId = Convert.ToUInt16(GetPropertyValue(PropertyVendorId, output), 16);
                productId = Convert.ToUInt16(GetPropertyValue(PropertyModelId, output), 16);
            }
            catch
            {
                continue;
            }

            yield return new UsbPortInfo(vendorId, productId, strPortName);
        }
    }

    private const string PropertyVendorId = "ID_VENDOR_ID";
    private const string PropertyModelId = "ID_MODEL_ID";

    private static string CallUdevAdm(string strDeviceName)
    {
        // Output looks like:
        // ID_MODEL_ID=0004
        // ID_VENDOR_ID=2fe3

        using var process = new Process();
        process.StartInfo.FileName = "udevadm";
        process.StartInfo.ArgumentList.Add("info");
        process.StartInfo.ArgumentList.Add(strDeviceName);
        process.StartInfo.ArgumentList.Add("--query=property");
        process.StartInfo.ArgumentList.Add("--property=" + PropertyVendorId + "," + PropertyModelId);
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.Start();
        string strOutput = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return strOutput;
    }

    private static string? GetPropertyValue(string strProperty, string str)
    {
        var regex = new Regex(
            "^" + strProperty + "=(?<value>.+)$",
            RegexOptions.Multiline,
            TimeSpan.FromMilliseconds(100)
        );
        Match m = regex.Match(str);
        return m.Success ? m.Groups["value"].Value : null;
    }
}
