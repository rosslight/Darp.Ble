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

- Opening may fail, also several times. Open again, or replug the dongle. Not every such failure has `IsTransient` set. A device that is no HCI controller can be reported as transient too, so limit the number of tries.
- Opening may also succeed on an old answer to a reset, while the controller keeps its old state. If a clean start matters, replug the dongle before opening.
- What the controller sends before it answers the reset is not told apart from the rest: old data, events of links and answers are dropped with a warning (events 2092, 2006 and 2103), and a hardware error of the old session fails the opening. Vendor events and answers that only report room for commands appear in the trace log alone.

A stream of your own has to start clean too, e.g. discard the old input of a serial port before returning it.

## When the controller does not answer

The adapter is lost, with every connection, scan and advertising set, when

- the controller does not answer a command within `CommandTimeout` (2 s by default), or has no room for one that waits that long,
- its answer cannot be read, or it reports a hardware error,
- it does not report the end of a connection within the supervision timeout of the link and `CommandTimeout` after a disconnect,
- or the connection to it fails, e.g. because the dongle was unplugged.

`BleAdapter.Closed` completes with the reason. Dispose the adapter then and open it again. An adapter that sends no commands does not notice that its controller stopped working, unless the port reports it.

The time runs from when the transport takes the command until the library reads the answer. It becomes up to 500 ms longer, once, when the process woke up late or is handling a packet at the end of it. So a healthy adapter can be lost when the process stands still while a command or a disconnect waits, e.g. at a breakpoint, in a suspended virtual machine or behind a logger that blocks. Raise the timeout for debugging or for a slow controller; 30 days is the most:

```csharp
builder.AddSerialHciHost(options => options.CommandTimeout = TimeSpan.FromMinutes(10));
```

A disconnect waits for the end of the link also when the controller refuses it, as the other device may be ending the link at the same moment. It is not sent again. When the end does not come, the connection you disconnected ends with `LocalRequest` and the others with `TransportLost`.

## When the controller refuses a change

The call throws a `BleException` with the controller's status as `NativeCode`. The library assumes that an app that gets an exception decides itself what comes next, so it does not put earlier settings back or try again:

| Refused | Afterwards |
| --- | --- |
| Parameters of an advertising set that advertises, or its start with them | The set is off until `StartAsync`; with `autoRestart` it also starts once the next central has left. `SetAdvertisingParametersAndRestartAsync` does not start a set that is off |
| Advertising data or scan response data | The set stays on air. The controller may have discarded the earlier data too, so it may send none until you set data again |
| Scan settings while scans run | Every running scan ends with the error, also those of other parts of the app. The next one runs with the earlier settings |
| Scan settings that were set without a radio scan, also while `ConnectAsync` has paused the scans | `ConfigureAsync` has completed, and the scans end with the error once the radio is to scan. The new settings stay, so every scan fails until you set others |

Intervals and scan windows outside the range of the specification, and data longer than 31 bytes on a legacy type of advertising, e.g. `AdvInd`, are not sent at all: the call throws an `ArgumentOutOfRangeException` and nothing changes.

## What the library expects of the controller

It follows the Bluetooth Core Specification, and these points matter most:

| The controller | If not |
| --- | --- |
| Answers every command within `CommandTimeout` | The adapter is lost |
| Reports a connection as up once, before any of its data | Reported again, the connection ends for the app. A central appears as a new connection; a link this adapter opened is taken down, so connect again. Data before the report is dropped |
| Reports the end of a connection once, and nothing of it afterwards | A missing end is noticed when the handle is used again, or at the next disconnect: a controller that does not know the link any more ends it, otherwise the adapter is lost. Later data can count for the next connection on the handle |
| Gets what was sent to a connection before it gives its handle to another one | A disconnect or data meant for the old connection reaches the new one |
| Completes a packet of a connection at least every 20 s while it holds any | The connection ends as `Stalled` once another one needs the buffers, which all share, although it may still work |
| Accepts the command to stop an advertising set that is off | After a central connected through it, or a start that failed, the set does not start again. Dispose it and create another one |
| Stops and removes an advertising set when asked | Disposing the set logs a warning. The set may stay on air, and creating another one then fails with the controller's status, until the adapter is opened again |
| Ends every advertisement it splits over several reports, also one it cuts off | The parts are kept until the next report from the same sender, which is then joined to them, or until the scan starts again. Of more than 64 such advertisements the one that waits longest is dropped. If it goes on after all, its rest arrives as an advertisement of its own, without `IsDataTruncated` |
| Leaves the scan off when it refuses to start it | The next start is refused, so the scan throws |
| Reports the end of a cancelled attempt to connect | `ConnectAsync` waits for `CommandTimeout` longer and says so in its exception. The attempt is not cancelled again, so the next one may fail as `Busy` until the controller ended it. A link that comes up later is taken down |
| Answers the command to connect before it reports what became of it | That report counts for an earlier attempt, so a link is taken down, and `ConnectAsync` waits until its token is cancelled |

## Linux

- Listing ports reads each port's USB ids with `udevadm info`, so `udevadm` must be on the `PATH`. A port it cannot read is skipped.
- The user needs read and write access to the port, usually through the group that owns it (`ls -l /dev/ttyACM0`), e.g. `sudo usermod -aG dialout $USER` and logging in again.
  Without it, opening throws a `BleOpenException` with `Kind` `MissingPermission`.

## Windows

The dongle is a COM port. Windows opens a serial port for one process only, so opening fails with `NotAvailable` while another program, e.g. a serial terminal, holds it.
