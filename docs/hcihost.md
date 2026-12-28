# HciHost setup

`Darp.Ble.HciHost` runs the Bluetooth host in your process and talks HCI to a controller over a serial port (H4).
Use an nRF52840 dongle with the [ZephyrH4HciTransport](https://github.com/rosslight/ZephyrH4HciTransport) firmware.

A dongle with the firmware it is shipped with has other USB ids, so `AddSerialHciHost()` does not find it. The ids are all it checks: other firmware that keeps Zephyr's USB ids is listed, and opening it fails because it does not speak HCI.

## Find the controller

`builder.AddSerialHciHost()` lists the USB serial ports and adds an adapter for every port whose vendor and product id are in `SerialHciHostOptions.DeviceNameMapping`.
By default that holds `2FE3:0004`, so the dongle shows up as `nrf52840 dongle (/dev/ttyACM0)`. Other controllers are added to the mapping:

```csharp
var manager = new BleManager(builder =>
    builder.AddSerialHciHost(options => options.DeviceNameMapping[(0x1234, 0x5678)] = "My controller"));
```

`builder.AddSerialHciHost("/dev/ttyACM0")` (or `"COM3"`) adds the controller on that port without looking at its USB ids.
Listing ports works on Windows, Linux and macOS; elsewhere `EnumerateAdaptersAsync` throws a `NotSupportedException`, so pass the port.

The port opens with the defaults of .NET's `SerialPort` (9600 baud, no flow control) and the library sets nothing else. A USB serial port like the dongle's ignores these settings.
A controller on a physical UART, e.g. `hci_uart` on a development kit at 1 Mbit/s with RTS/CTS, needs a port you open yourself, see below.

## A connection of your own

`builder.AddHciHost(openStream)` takes a function that connects to the controller and returns the open `Stream`. The bytes on it are H4, the UART format of HCI. Every opening of the adapter calls the function again, so an adapter that was closed or lost its controller can be opened again. A virtual controller over TCP:

```csharp
var manager = new BleManager(builder =>
    builder.AddHciHost(cancellationToken => ConnectAsync("127.0.0.1", 6402, cancellationToken)));

static async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
{
    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
    try
    {
        await socket.ConnectAsync(host, port, cancellationToken);
        return new NetworkStream(socket, ownsSocket: true);
    }
    catch
    {
        socket.Dispose();
        throw;
    }
}
```

The adapter owns the stream it gets. Disposing the stream has to end its pending reads and writes, or closing the adapter hangs, and has to release the connection; a `NetworkStream` does that only with `ownsSocket: true`. The documentation of `AddHciHost` lists everything the adapter expects.

Any exception of the function fails the opening as `NotAvailable`. To say more, e.g. whether another try makes sense, throw a `BleOpenException`; it reaches the caller as it is.

## The controller has to be clean

The library reads a connection from its first byte as packets, and the first command it sends is a reset. It assumes that nothing from an earlier session is left. Closing the adapter and plugging in a dongle give such a start.

When the process ends abruptly, a dongle does not notice. It may still hold packets for the old session, or wait for the rest of one. Then:

- Opening may fail, also several times. Open again, or replug the dongle. Not every such failure has `IsTransient` set.
- Opening may also succeed on an old answer to a reset, while the controller keeps its old state. If a clean start matters, replug the dongle before opening.

A stream of your own has to start clean too, e.g. discard the old input of a serial port before returning it.

## Linux

- Listing ports reads each port's USB ids with `udevadm info`, so `udevadm` must be on the `PATH`. A port it cannot read is skipped.
- The user needs read and write access to the port, usually through the group that owns it (`ls -l /dev/ttyACM0`), e.g. `sudo usermod -aG dialout $USER` and logging in again.
  Without it, opening throws a `BleOpenException` with `Kind` `MissingPermission`.

## Windows

The dongle is a COM port. Windows opens a serial port for one process only, so opening fails with `NotAvailable` while another program, e.g. a serial terminal, holds it.
