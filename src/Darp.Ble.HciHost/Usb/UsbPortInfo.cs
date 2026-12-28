namespace Darp.Ble.HciHost.Usb;

/// <summary> A struct providing info about a USB port </summary>
/// <param name="VendorId"> The VendorId of the USB device </param>
/// <param name="ProductId"> The ProductId of the USB device </param>
/// <param name="Port"> The PortName of the device </param>
internal readonly record struct UsbPortInfo(ushort VendorId, ushort ProductId, string Port);
