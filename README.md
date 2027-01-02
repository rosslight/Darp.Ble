# Darp.Ble

[![.NET](https://github.com/rosslight/Darp.Ble/actions/workflows/release-please.yml/badge.svg)](https://github.com/rosslight/Darp.Ble/actions/workflows/release-please.yml)
[![NuGet](https://img.shields.io/nuget/v/Darp.Ble.svg)](https://www.nuget.org/packages/Darp.Ble)
[![Downloads](https://img.shields.io/nuget/dt/Darp.Ble)](https://www.nuget.org/packages/Darp.Ble)
![License](https://img.shields.io/badge/license-AGPL--3.0%20or%20COMMERCIAL-blue)

Darp.Ble is an abstraction layer which aims to provide a simple, reactive way of using BLE with .Net while maintaining granular configuration options.

## Disclaimer

This package is under heavy development. Huge changes to the API are to be expected!

## Implementations

| Implementation   | Observer | Central | Broadcaster | Peripheral | Nuget                                                                                                                        |
|------------------|----------|---------|-------------|------------|------------------------------------------------------------------------------------------------------------------------------|
| Darp.Ble.WinRT   | X        | X       | X           | X          | [![Darp.Ble.WinRT](https://img.shields.io/nuget/v/Darp.Ble.WinRT.svg)](https://www.nuget.org/packages/Darp.Ble.WinRT/)       |
| Darp.Ble.Android | X        |         |             |            | [![Darp.Ble.Android](https://img.shields.io/nuget/v/Darp.Ble.Android.svg)](https://www.nuget.org/packages/Darp.Ble.Android/) |
| Darp.Ble.HciHost | X        | X       | X           | X          | [![Darp.Ble.HciHost](https://img.shields.io/nuget/v/Darp.Ble.HciHost.svg)](https://www.nuget.org/packages/Darp.Ble.HciHost/) |
| Darp.Ble.iOS     |          |         |             |            | planned                                                                                                                      |
| Darp.Ble.Mac     |          |         |             |            | planned                                                                                                                      |
| Darp.Ble.BlueZ   |          |         |             |            | planned                                                                                                                      |
| Darp.Ble.Mock    | X        | X       | X           | X          | [![Darp.Ble.Mock](https://img.shields.io/nuget/v/Darp.Ble.Mock.svg)](https://www.nuget.org/packages/Darp.Ble.Mock/)          |

## Install

Add the package of each backend you use; each brings the core package `Darp.Ble`.

```sh
dotnet add package Darp.Ble.HciHost   # an HCI controller on a serial port, e.g. an nRF52840 dongle (Windows, Linux, macOS)
dotnet add package Darp.Ble.WinRT     # Windows' Bluetooth adapter
dotnet add package Darp.Ble.Android   # Android's Bluetooth adapter
dotnet add package Darp.Ble.Mock      # an in-process backend with simulated peripherals, for tests and trying things out
```

A first scan on hardware, which handles finding no adapter:

```csharp
using Darp.Ble;
using Darp.Ble.Gap;
using Darp.Ble.HciHost;

var manager = new BleManager(builder => builder.AddSerialHciHost());
IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync();
BleAdapterInfo? info = adapters.FirstOrDefault();
if (info is null)
{
    Console.Error.WriteLine("No adapter found");
    return 1;
}

await using BleAdapter adapter = await info.OpenAsync();
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
try
{
    await foreach (IGapAdvertisement advertisement in adapter.Observer.ScanAsync(stop.Token))
        Console.WriteLine($"{advertisement.Address} {advertisement.Rssi} dBm");
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
return 0;
```

With WinRT it is `builder.AddWinRT()` (namespace `Darp.Ble.WinRT`), and the app targets `net10.0-windows10.0.19041.0`; a file-based app says so with `#:property TargetFramework=net10.0-windows10.0.19041.0`.

## Features

### Open an adapter

A `BleManager` lists the adapters of the backends you register. Opening one returns a ready `BleAdapter`, or throws a `BleOpenException` whose `Kind` says why (`NotAvailable`, `Disabled`, `MissingPermission`).
You own the adapter: disposing it closes it. That never throws for a failure of the backend, e.g. a controller that does not answer; what could not be ended or released is logged as a warning.
Disposing it also waits until the read and write handlers of your hosted services returned. A handler may dispose the adapter itself, e.g. for a "shut down" command: that call waits for everything but the handlers and the states of the connected centrals.

```csharp
var bleManager = new BleManager(builder => builder.AddMock());

IReadOnlyList<BleAdapterInfo> adapters = await bleManager.EnumerateAdaptersAsync();
await using BleAdapter adapter = await adapters[0].OpenAsync();
```

An open adapter can be lost, e.g. when its dongle is unplugged or does not answer any more. All its connections, scans and advertising sets end then, and further calls throw. `Closed` tells once that is done, and why; dispose the lost adapter and open it again:

```csharp
BleAdapter adapter = await adapters[0].OpenAsync();
// Completes with null when you dispose the adapter yourself
if (await adapter.Closed is { } loss)
{
    Console.WriteLine(loss.Message);
    await adapter.DisposeAsync();
    // Throws while the dongle is still unplugged
    adapter = await adapters[0].OpenAsync();
}
```

Only the HciHost backend can tell a loss so far; on the others `Closed` completes when the adapter is disposed.

`builder.AddSerialHciHost()` adds an adapter for every HCI controller on a USB serial port whose USB ids are in `DeviceNameMapping`; by default those of an nRF52840 dongle with the [ZephyrH4HciTransport](https://github.com/rosslight/ZephyrH4HciTransport) firmware. A dongle with other USB ids, e.g. with the firmware it is shipped with, is not found; a port that matches still needs HCI firmware to open. `builder.AddSerialHciHost("COM3")` adds the one on that port.
[docs/hcihost.md](https://github.com/rosslight/Darp.Ble/blob/main/docs/hcihost.md) says which firmware to flash, how to add other controllers and what Linux needs, e.g. access to the port through the `dialout` group.
`builder.AddWinRT()` adds Windows' Bluetooth adapter and `builder.AddAndroid()` Android's; see [Backends](#backends) for what each one supports.
With dependency injection, `services.AddBleManager(builder => builder.AddMock())` registers the same manager and uses the container's `ILoggerFactory` and `TimeProvider`.
Open each adapter once and share the open `BleAdapter`: the mock throws an `InvalidOperationException` when it is opened again while it is open, and Windows opens a serial port for one process only.
In an app with dependency injection, one service owns the adapter and the others get it from there:

```csharp
services.AddSingleton<AdapterOwner>();
services.AddHostedService(provider => provider.GetRequiredService<AdapterOwner>());

// Opens the adapter when the app starts and closes it when the container is disposed
sealed class AdapterOwner(BleManager manager) : IHostedService, IAsyncDisposable
{
    private readonly BleManager _manager = manager;
    private readonly TaskCompletionSource<BleAdapter> _adapter = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<BleAdapter> Adapter => _adapter.Task;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<BleAdapterInfo> adapters = await _manager.EnumerateAdaptersAsync(cancellationToken);
        BleAdapterInfo info = adapters.FirstOrDefault() ?? throw new InvalidOperationException("No adapter found");
        _adapter.SetResult(await info.OpenAsync(cancellationToken));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_adapter.Task.IsCompletedSuccessfully)
            await _adapter.Task.Result.DisposeAsync();
    }
}
```

The [examples](https://github.com/rosslight/Darp.Ble/tree/main/examples) are single-file programs for one task each, e.g. `dotnet run examples/list-adapters.cs`.

### Scan

`adapter.Observer.ScanAsync()` scans while you enumerate it. Every call has its own queue, so a slow loop only delays itself, and all scans of an adapter share one radio scan.
Ending the loop, cancelling the token, or disposing the adapter ends the scan; a radio that cannot stop is only logged. The radio settings belong to the observer and apply to every scan. Settings the radio does not take while it scans throw and end every scan; the next one runs with the earlier settings. While a connect has paused the scans, the change completes at once; if the radio refuses it afterwards, the scans end with that error and the new settings stay.

```csharp
await adapter.Observer.ConfigureAsync(new BleScanParameters { ScanType = ScanType.Active });

await foreach (IGapAdvertisement advertisement in adapter.Observer.ScanAsync(cancellationToken).WhereService(0x180D))
    Console.WriteLine($"{advertisement.Address} {advertisement.Rssi}");
```

When `IsDataTruncated` is set, the controller reported that the end of the data is missing, so a section you look for may be missing; Windows does not tell.

A queue holds 10,000 advertisements and drops the oldest when full. `ScanAsync(new QueueOptions(capacity, QueueFullMode.Fail), cancellationToken)` changes it for one scan, `builder.ConfigureQueues(...)` for all of them.

### Advertise

`adapter.Broadcaster.StartAdvertisingAsync(data, interval)` starts an advertising set right away; `CreateAdvertisingSetAsync(parameters, data)` creates one to start later. Disposing the set stops advertising and only logs when that fails; `StopAsync` throws.
The data can change while the set advertises. `SetAdvertisingParametersAndRestartAsync` restarts it with other parameters; stop the set to change its address.
A change that is refused throws, and nothing is put back: after refused parameters the set is off until `StartAsync`, and after refused data it may advertise without any.

```csharp
await using AdvertisingSet advertising = await adapter.Broadcaster.StartAdvertisingAsync(
    AdvertisingData.Empty.WithCompleteLocalName("Sensor"),
    interval: TimeSpan.FromMilliseconds(100));
```

### Connect

`adapter.Central.ConnectAsync(address)` returns a `ConnectedPeripheral` once the link is up and the MTU is agreed, or throws a `BleConnectException` whose `Kind` says why (`Unreachable`, `TimedOut`, `Rejected`, `Busy`).
It has no time limit of its own: HciHost and WinRT keep trying until the token is cancelled, so pass one that times out.
You own the connection: disposing it disconnects. `Disconnected` completes once with the reason when the link is down, also when the peripheral disconnects first. `DisconnectAsync` only throws when its token is cancelled. On HciHost it takes as long as the link's supervision timeout when the peripheral is out of range; when the controller does not report the end after that, [the adapter is lost](https://github.com/rosslight/Darp.Ble/blob/main/docs/hcihost.md#when-the-controller-does-not-answer).
The adapter's scans pause while it connects and continue afterwards.

```csharp
using var connecting = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await using ConnectedPeripheral connection = await adapter.Central.ConnectAsync(
    advertisement.Address,
    cancellationToken: connecting.Token);

RemoteGattService service = await connection.DiscoverServiceAsync(0x180D);
foreach (RemoteGattCharacteristic characteristic in await service.DiscoverCharacteristicsAsync())
    Console.WriteLine($"{characteristic.Uuid} {characteristic.Properties}");
```

Requests of a connection run one at a time, in call order. A request whose peer does not answer within 30 seconds ends the connection with `DisconnectReason.AttTimeout` and disconnects, and requests of an ended connection throw a `BleDisconnectedException` with the same `DisconnectInfo`.
All connections of an HciHost adapter share the send buffers of its controller. A device that accepts no data for 20 seconds while another connection needs them is disconnected with `DisconnectReason.Stalled`. This can also end a connection that works if its device listens less often than about every 1.7 seconds. A pause of your process, such as in a debugger or in standby, counts as one second.

### Read, write and notifications

A characteristic declaration describes what a characteristic supports; `DiscoverCharacteristicAsync(declaration)` returns a characteristic that only offers those operations, typed when the declaration has a value type.
`WriteWithoutResponseAsync` completes once the backend accepted the packet, so a loop of awaited writes is paced to what the radio can send.
Writes without response keep their call order with one another, but have no order with requests such as reads and writes with response: await a request before you send data that depends on it, and the other way round.

```csharp
var setpoint = CharacteristicDeclaration.Create<ushort, Properties.Read, Properties.Write>(0xFFF1);
var remote = await service.DiscoverCharacteristicAsync(setpoint);
await remote.WriteAsync((ushort)22);
ushort value = await remote.ReadAsync();
```

`Subscribe()` starts a stream without any I/O, so it can exist before notifications are on; `EnableNotificationsAsync()` turns them on once per connection.
Turn notifications on and off with `EnableNotificationsAsync()` and `DisableNotificationsAsync()`, not by writing the client characteristic configuration descriptor (0x2902) yourself: the library keeps its own view of it, so a later call may do nothing although the peripheral has the opposite setting.
Read a stream only after `EnableNotificationsAsync()` completed. Until then its values are queued, and reading it throws an `InvalidOperationException`. When enabling fails, every open stream of the characteristic ends with an `InvalidOperationException` too, also one of another part of the app that enables at the same time.
A stream ends with its connection: normally when you disconnected, with a `BleDisconnectedException` when the link was lost.

```csharp
using NotificationStream<byte[]> stream = measurement.Subscribe();
await measurement.EnableNotificationsAsync();
await foreach (byte[] value in stream)
    Console.WriteLine(Convert.ToHexString(value));
```

Each stream has its own queue of 1,000 values. A stream that falls further behind, also one that is subscribed but not read yet, ends with a `BleQueueOverflowException` after the queued values.
For a high-rate characteristic, pass a queue that fits, e.g. one that drops the oldest values: `measurement.Subscribe(new QueueOptions(10_000, QueueFullMode.DropOldest))`; `builder.ConfigureQueues(queues => queues.Notifications = ...)` changes the default.

### Host a service

`adapter.Peripheral.AddServiceAsync(builder)` adds a complete service. `ConnectedCentrals` lists the centrals that are connected; `WatchCentralsAsync()` yields them, then each central that connects. A central's `Disconnected` completes once its link is down.
Read and write handlers get the `ConnectedCentral` that asked and a token that is cancelled when its connection ends.
Declarations work on this side too: a typed declaration decodes what centrals write and encodes what handlers return. `NotifyAsync(central, value)` notifies one central, `NotifyAllAsync(value)` every central that turned notifications on.
`central.MaxNotificationLength` tells how long a notification to a central can be: 20 bytes until it asks for a larger MTU, and never more than 512. `NotifyAsync` throws for a longer value; `NotifyAllAsync` logs and skips the centrals it does not fit, and throws for one over 512 bytes, which fits none.
`central.GetOrAddState(() => new Session())` keeps state for one connection and disposes it once the connection ended and its handlers returned.
A connection stops the advertising set it came through; `StartAdvertisingAsync(..., autoRestart: true)` starts it again once no central is connected any more. A restart that fails is logged and tried again every 5 seconds.

```csharp
var service = new LocalGattServiceBuilder(0x180D);
LocalGattCharacteristic measurement = service.AddCharacteristic(0x2A37, GattProperty.Notify);
service.AddCharacteristic(0x2A39, GattProperty.Write, onWrite: (central, value, ct) => ValueTask.FromResult(GattProtocolStatus.Success));
await adapter.Peripheral.AddServiceAsync(service);

await using AdvertisingSet advertising = await adapter.Broadcaster.StartAdvertisingAsync(
    AdvertisingData.Empty.WithCompleteLocalName("Sensor"),
    interval: TimeSpan.FromMilliseconds(100),
    autoRestart: true);
```

`adapter.Peripheral.DeviceName` and `Appearance` set what centrals read from the GAP service, which the backend serves itself, on adapters with `Capabilities.SetGapIdentity`.
HciHost and the mock also serve the GATT service: Service Changed tells centrals that turned it on when a service was added, and Database Hash changes with the services. A central that turns Service Changed off and on again may still be told of an earlier service, which costs it one discovery. `IncludeGattService = false` in their options leaves it out, e.g. to simulate a device without it.
The library brings contracts for the battery, heart rate, device information and echo services, e.g. `AddBatteryServiceAsync()` on the peripheral side and `DiscoverBatteryServiceAsync()` on the central side; `RemoteEchoService.QueryOneAsync(request)` writes a request and returns the reply.

### Threads

Hosted read and write handlers run on thread-pool threads: one at a time for each central, in the order the backend reports its requests, and at the same time for different centrals.
State that several centrals share needs a lock; state of one central belongs in `central.GetOrAddState(...)`.
A central waits at most 30 seconds for the answer to a read or write with response, including the time the handler waits for its turn. HciHost then ends the connection with `DisconnectReason.AttTimeout` and sends no late answer.
Writes without response wait for a slow handler, up to 1,000 per central. The library drops further ones, logs that once per connection and counts them in `darp.ble.queue.dropped`; a central whose writes must all arrive writes with response.
GATT handlers never run on a backend's read loop, so a handler may block without stalling the backend.
Logging providers, metric and trace listeners and your `TimeProvider` may run on it. They must not throw and must return promptly: never wait for adapter work there, and keep the logger factory alive until the adapter is disposed.
What they throw surfaces at the call that reported to them, which may have taken effect all the same, ends the adapter with all its links when that was the read loop, or goes unnoticed when the library reported from the background. While the adapter closes, the steps left are skipped: the driver is still released, and `DisposeAsync` throws. Blocking can stall every link, delay the report of a failure and keep the adapter from closing.
Awaited calls and `await foreach` loops over scans and notification streams resume like any `await`: on the caller's context, e.g. a UI thread, unless the caller used `ConfigureAwait(false)`.

### Test with the mock

`await MockBle.OpenAdapterAsync()` opens a mock adapter in one line. `AddMock(mock => mock.AddPeripheral(...))` adds simulated peripherals; each is a full adapter of its own, which advertises into the mock adapter's scans, hosts services, and can also connect as a central to the services the app hosts.
A peripheral is set up when the mock adapter opens, so a test gets hold of it through a `TaskCompletionSource` the test owns.
A `MockRange` takes the peripheral out of range: `Leave()` ends its links with `DisconnectReason.LinkLost` on both sides and makes it unreachable until `Enter()`, so a test can check how the app handles a lost link and connects again.

```csharp
var range = new MockRange();
var sensor = new TaskCompletionSource<AdvertisingSet>();
var manager = new BleManager(builder => builder.AddMock(mock => mock.AddPeripheral(
    async (simulated, _) => sensor.SetResult(await simulated.Broadcaster.StartAdvertisingAsync(
        AdvertisingData.Empty.WithCompleteLocalName("Sensor"),
        interval: TimeSpan.FromMilliseconds(100),
        autoRestart: true)),
    "Sensor",
    range: range)));
IReadOnlyList<BleAdapterInfo> adapters = await manager.EnumerateAdaptersAsync(ct);
await using BleAdapter adapter = await adapters[0].OpenAsync(ct);
AdvertisingSet set = await sensor.Task;

await using ConnectedPeripheral connection = await adapter.Central.ConnectAsync(set.RandomAddress, cancellationToken: ct);
range.Leave();
DisconnectInfo lost = await connection.Disconnected;   // LinkLost; connecting now fails as Unreachable
range.Enter();
// Connect once it is heard again: autoRestart starts its advertising after the lost link has ended on its side too
await adapter.Observer.ScanAsync(ct).Where(advertisement => advertisement.Address == set.RandomAddress).FirstAsync(ct);
await using ConnectedPeripheral again = await adapter.Central.ConnectAsync(set.RandomAddress, cancellationToken: ct);
```

The mock fails a connection to an unreachable peripheral at once; on hardware, `ConnectAsync` keeps trying until its token is cancelled (see [Connect](#connect)).

### Diagnostics

The library logs through the `ILoggerFactory` you pass to `BleManager`, traces on the `Darp.Ble` activity source and measures on the `Darp.Ble` meter. [docs/telemetry.md](https://github.com/rosslight/Darp.Ble/blob/main/docs/telemetry.md) lists every span, tag, metric and event id; those names only change additively.

```csharp
tracing.AddSource(BleTelemetry.SourceName);
metrics.AddMeter(BleTelemetry.MeterName);
var manager = new BleManager(builder => builder.AddMock().ConfigureDiagnostics(options => options.IncludeAddresses = false));
```

With SerilogTracing, `Instrument.With<DarpBleActivityInstrumentor>()` from `Darp.Ble.SerilogTracing` renders each span with its template, e.g. `Read "2A19"`.

## Backends

The roles behave the same on every backend; where a platform decides something itself, the backend says so in its docs.

- **HciHost** drives an HCI controller over a serial port, e.g. an nRF52840 dongle with the [ZephyrH4HciTransport](https://github.com/rosslight/ZephyrH4HciTransport) firmware ([setup](https://github.com/rosslight/Darp.Ble/blob/main/docs/hcihost.md)), and supports all four roles.
- **WinRT** needs Windows 10 2004 or later, and an app that targets `net10.0-windows10.0.19041.0`; on other platforms it offers no adapter.
  Windows chooses the advertising addresses and intervals, sends no scan response data of the app's own, and keeps advertising when a central connects.
  It serves a hosted service only while it advertises it, so added services are live while a connectable advertising set runs, and such a set takes no data of the app's own.
  When requests arrive in quick succession, Windows regularly reports a write without response only after the read or write right behind it, and nothing it reports tells which came first. A central whose writes to a hosted characteristic depend on their order should write with response, or number its values.
  Windows can accept notifications faster than the link carries them, so `NotifyAsync` can complete seconds before the central receives the value. Notifications still waiting when the link ends are lost.
  A request counts as sent once its Windows call started, and disposing a connection ends it for this app while Windows may keep the link for others.
  A request the peripheral does not answer keeps the link up until Windows gives the request up, 30 s after it was sent. `DisconnectAsync` and closing the adapter wait for that.
  When a peripheral changes its services, Windows closes what it returned for them before. Then discover the services, characteristics and descriptors again and enable notifications again; the objects the app already had go on after that, with the `Properties` they were found with. Until then, calls on them fail with a `GattException` (`NotFound`), and a running notification stream is silent without an error.
  A notification sent right after a central subscribed can go to nobody, without an error.
  When the Bluetooth radio turns off, scans end with a transient `BleException` and non-connectable advertising sets stop until they are started again; connectable sets advertise again once the radio is back. Starting a scan or a connectable set while the radio is off throws a transient `BleException`.
- **Android** scans, on Android 12 or later; the other roles are not ported to 2.0 yet. Android chooses the scan type and timing itself, and the backend reports legacy advertisements only.
  The app needs the `BLUETOOTH_SCAN` permission granted, and either location access with location services on, or `android:usesPermissionFlags="neverForLocation"` on that permission in its manifest; with `neverForLocation`, Android leaves out some beacon advertisements. A scan that needs location services while they are off fails.
- **Mock** runs in-process for tests, with simulated peripherals added through `AddMock(...)`.

The driver layer that backends implement, `Darp.Ble.Backends`, is experimental: using it reports `DARPBLE0001`, and it may change in a minor release.

## Further Documentation

Additional documentation exists in form of the unit tests and the [examples](https://github.com/rosslight/Darp.Ble/tree/main/examples).

## Why use this library?

When deciding to write this library, we were unable to find a library meeting all of our requirements:
- C# language support
- Cross-platform including the ability to communicate with BLE dongles
- Granular configuration options if the platform supports it
- (Reactive interface)

## Setup Android development

You can install JDK and AndroidSDK using the [InstallAndroidDependencies](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/dependencies#using-installandroiddependencies-target) target.
Optionally, you can set the environment variables to avoid having to set the directories in each build.

Note: The path `C:/work/...` is just an example

After that, restore the dotnet workloads to install the required android workload.

```powershell
dotnet build -t:InstallAndroidDependencies -f net10.0-android -p:AndroidSdkDirectory=c:\work\android-sdk -p:JavaSdkDirectory=c:\work\jdk -p:AcceptAndroidSdkLicenses=True
setx JAVA_HOME C:\work\jdk\
setx ANDROID_HOME C:\work\android-sdk\

# Install the android workload
dotnet workload install android
```

Running the tests of this repository needs the .NET 10 runtime next to the SDK that `global.json` names.

## About

Darp.Ble is a project by [rosslight GmbH](https://engineering.rosslight.de/), see also [darp.ble Product Page](https://engineering.rosslight.de/ble-suite)
