# Telemetry

Darp.Ble's logs, spans and metrics are part of its API. The names, event ids, tag keys and units below change only additively; renames and removals are breaking changes and go into the release notes. The wording of messages is not part of the contract.

Subscribe with the names in `BleTelemetry`, e.g. with OpenTelemetry:

```csharp
tracing.AddSource(BleTelemetry.SourceName);   // "Darp.Ble"
metrics.AddMeter(BleTelemetry.MeterName);     // "Darp.Ble"
```

`BleManagerBuilder.ConfigureDiagnostics(options => options.IncludeAddresses = false)` replaces peer addresses with `<hidden>` in logs and spans. Addresses are never metric dimensions.

The backends add their own sources and event ids when they are ported to v2 (HciHost, WinRT and the mock below; Android has none of its own); their spans nest inside the core's.

## Spans (source `Darp.Ble`)

Span names are message templates; values are only in tags. A cancelled operation has status Unset and outcome `cancelled`; any other failure has status Error.

| Span | Kind | From – to | Tags |
| --- | --- | --- | --- |
| `Open adapter {Backend}` | Internal | the backend opens the adapter – the adapter is ready or opening failed | backend, outcome |
| `Scan` | Consumer | one enumeration of `ScanAsync`, from its start to its end; never one per advertisement | backend, outcome |
| `Connect` | Client | `ConnectAsync`, incl. pausing scans, the link and the MTU exchange | backend, address, outcome |
| `Exchange MTU`, `Discover services`, `Discover characteristics {Uuid}`, `Discover descriptors {Uuid}`, `Read {Uuid}`, `Write {Uuid}`, `Write without response {Uuid}`, `Read descriptor {Uuid}`, `Write descriptor {Uuid}`, `Enable notifications {Uuid}`, `Disable notifications {Uuid}` | Client | a GATT operation, from being queued to its end, also after its caller gave up; a child of the caller's activity | backend, operation, uuid, address, outcome |
| `Handle {Operation} {Uuid}` | Server | one run of a hosted read or write handler | operation, uuid, address, outcome |

| Tag | Meaning |
| --- | --- |
| `darp.ble.backend` | the backend, e.g. `Darp.Ble.Mock` (`BleBackends`) |
| `darp.ble.operation` | `exchange_mtu`, `discover_services`, `discover_characteristics`, `discover_descriptors`, `read`, `write`, `write_without_response`, `read_descriptor`, `write_descriptor`, `enable_notifications`, `disable_notifications`; hosted: `read`, `write`, `write_command` |
| `darp.ble.uuid` | the service, characteristic or descriptor the operation is about |
| `darp.ble.address` | the peer's address, or `<hidden>` |
| `darp.ble.outcome` | `success`, `cancelled`, `att_error`, `disconnected`, `error` |
| `darp.ble.queue` | `advertisements`, `notifications`, `write_commands` (writes without response to hosted attributes) |
| `darp.ble.role` | `central` (this app connected to a peripheral), `peripheral` (a central connected to this app) |

## Metrics (meter `Darp.Ble`)

| Instrument | Type | Unit | Dimensions |
| --- | --- | --- | --- |
| `darp.ble.gatt.client.request.duration` | histogram | s | backend, operation, outcome |
| `darp.ble.queue.dropped` | counter | {item} | backend, queue |
| `darp.ble.connection.count` | up-down counter | {connection} | backend, role |

A connection counts until its link is down and its backend released it, or it was given up as its adapter closed. One that could not be disconnected still counts, and its end (1303, 1401) is logged only then.

## Log events (category `Darp.Ble`)

| Id | Name | Level | Message |
| --- | --- | --- | --- |
| 1000 | AdapterOpened | Debug | Adapter {AdapterName} of backend {Backend} opened |
| 1001 | AdapterDisposed | Debug | Adapter {AdapterName} of backend {Backend} disposed |
| 1002 | AdapterOpenFailed | Warning | Adapter {AdapterName} of backend {Backend} could not be opened: {Kind} |
| 1003 | AdapterCleanupFailed | Warning | The driver of adapter {AdapterName} of backend {Backend} could not be released completely |
| 1100 | ScanStarted | Debug | Radio scan started ({ScanType}) |
| 1101 | ScanStopped | Debug | Radio scan stopped |
| 1102 | ScanReconfigured | Warning | Scan settings changed while scanning, from {Previous} to {Current}; the radio scan restarts |
| 1103 | ScanFailed | Warning | Scan failed |
| 1104 | ScanQueueOverflow | Warning | A scan ended because its queue of {Capacity} advertisements was full |
| 1105 | ScanStopFailed | Warning | The radio scan could not be stopped after its last scan ended; the radio may still scan |
| 1106 | ScanSettingsRefused | Warning | The scan settings could not change to {Refused}; the scans go on with {Current} |
| 1200 | AdvertisingStarted | Debug | Advertising set {Address} started |
| 1201 | AdvertisingStopped | Debug | Advertising set {Address} stopped |
| 1202 | AdvertisingRestartFailed | Warning | Advertising set {Address} could not start again on its own |
| 1203 | AdvertisingFailed | Warning | Advertising set {Address} stopped because of an error |
| 1204 | AdvertisingCleanupFailed | Warning | Stopping or removing the disposed advertising set {Address} failed |
| 1205 | AdvertisingNotResumed | Warning | The parameters of advertising set {Address} could not change, and the set could not go on with the earlier ones |
| 1300 | Connecting | Debug | Connecting to {Address} |
| 1301 | Connected | Debug | Connected to {Address} |
| 1302 | ConnectFailed | Warning | Connecting to {Address} failed: {Kind} |
| 1303 | Disconnected | Debug | Connection to {Address} ended: {Reason} |
| 1304 | RequestAbandoned | Debug | A request to {Address} was abandoned after sending; the next request waits for its answer |
| 1305 | AbandonedRequestCompleted | Debug | An abandoned request to {Address} ended after {Duration} |
| 1306 | AttTimeout | Warning | {Address} did not answer within the ATT timeout; ending the connection |
| 1307 | ConnectionCleanupFailed | Warning | Releasing the connection or the attempt to connect to {Address} failed |
| 1400 | CentralConnected | Debug | Central {Address} connected |
| 1401 | CentralDisconnected | Debug | Connection of central {Address} ended: {Reason} |
| 1402 | HandlerFailed | Warning | A handler for central {Address} failed; answering with UnlikelyError |
| 1403 | NotifyAllCentralFailed | Warning | A notification to central {Address} failed; the other centrals still get theirs |
| 1404 | StateDisposeFailed | Warning | Disposing a state of central {Address} failed |
| 1405 | SlowHandlers | Warning | Handlers of central {Address} still run {Delay} after its connection started ending; its cleanup waits for them |
| 1406 | WriteCommandsDropped | Warning | Writes without response of central {Address} are dropped while {Capacity} of them wait for their handlers |

Advertising events show the adapter's own advertising address, which `IncludeAddresses` does not hide.

## HCI backend (`Darp.Ble.HciHost`)

The HCI layer logs under categories that start with `Darp.Ble.Hci` and traces on the sources `Darp.Ble.Hci` (`Initialize HciHost`, `Query command {Name}`, `Handle ATT request {Name}`) and `Darp.Ble.Hci.Tracing` (`Enqueue command {Name}`). Its spans nest inside the core's. Their tags come from the packets' properties and are not part of the contract yet; explicit tags per packet type and an option to leave out payloads follow.

| Id | Name | Level | Message |
| --- | --- | --- | --- |
| 2000 | H4TransportDisconnected | Trace | H4Transport: {Direction} disconnected |
| 2001 | H4TransportWithError | Critical | H4Transport: {Direction} died due to exception {Message}. This error is not recoverable! |
| 2002 | PacketSendingErrorEncoding | Warning | H4Transport: Could not send packet {@Packet} due to error while encoding |
| 2003 | PacketReceivingUnknownPacket | Critical | H4Transport: Received unknown hci packet of type 0x{Type:X2}. Remaining buffer: {Remaining}. This Error is not recoverable! |
| 2004 | H4TransportDisposed | Trace | H4Transport: Disposed |
| 2005 | PacketTransmission | Trace | {Source} to {Destination}: {PacketName} |
| 2006 | PacketTransmissionWarning | Warning | {Source} to {Destination}: {PacketName} {Message} |
| 2007 | AttPacketTransmission | Trace | {Source} to {Destination}: [0x{ConnectionHandle:X3}]: {PacketName} |
| 2008 | ReceivedUnknownAttPacket | Warning | {Source} to {Destination}: [0x{ConnectionHandle:X3}]: {OpCode} |
| 2009 | AttPacketTransmissionWarning | Warning | {Source} to {Destination}: [0x{ConnectionHandle:X3}]: {PacketName} {Message} |
| 2010 | L2CapFrameDropped | Warning | Connection [0x{ConnectionHandle:X3}]: Dropped an L2CAP frame because {Reason}: {AssembledLength} bytes before packet {@Packet} |
| 2011 | UnsupportedPacketBoundaryFlag | Warning | Connection [0x{ConnectionHandle:X3}]: Got unsupported packet boundary flag for packet {@Packet} |
| 2012 | SignalingPacketTransmission | Trace | {Source} to {Destination}: [0x{ConnectionHandle:X3}]: {Code} with identifier {Identifier} |
| 2013 | MalformedSignalingFrameDropped | Warning | Connection [0x{ConnectionHandle:X3}]: Dropped a malformed signalling frame of {Length} bytes: {Start} |
| 2014 | H4StreamCloseFailed | Warning | H4Transport: Closing the stream failed |
| 2090 | ConnectionDisconnected | Debug | AclConnection: Received disconnection event for connection 0x{ConnectionHandle:X}. Reason: {Reason} |
| 2091 | DataLengthChanged | Debug | Connection [0x{ConnectionHandle:X3}]: Received le datachange event: {@PacketData} |
| 2092 | AclPacketWithoutConnection | Warning | Received acl packet for {ConnectionHandle} without an associated connection |
| 2093 | UnknownPacketType | Warning | Unknown packet type {PacketType} |
| 2094 | AclPacketBeforeConnection | Debug | Received acl packet for {ConnectionHandle} before its connection; keeping it for a moment |
| 2100 | HardwareError | Critical | The controller reported the hardware error 0x{HardwareCode:X2}. It lost its links and works again once the adapter is closed and opened |
| 2101 | UnownedLink | Debug | The link 0x{ConnectionHandle:X3} came up, but no attempt to connect waits for it; taking it down |
| 2102 | UnownedLinkStaysUp | Warning | The link 0x{ConnectionHandle:X3}, which no attempt to connect waits for, could not be taken down |
| 2103 | LateCommandAnswer | Warning | The controller answered {OpCode} only after the command had timed out; the answer is ignored |
| 2104 | AttemptNotTakenBack | Warning | An attempt to connect failed and could not be taken back; the controller may go on with it |
| 2105 | UnknownLink | Warning | The controller does not know the link 0x{ConnectionHandle:X3} it should take down, and has not reported its end; the link counts as down |
| 2106 | LinkEndMissed | Warning | The controller gave the handle 0x{ConnectionHandle:X3} to a new link, but has not reported the end of the one before; that link counts as down |
| 2107 | LinkReportedAgain | Warning | The controller reported the link 0x{ConnectionHandle:X3} to the same peer again without its end; the report is ignored |
| 2110 | AdvertisingSetCleanupFailed | Warning | Advertising set {AdvertisingHandle} could not be created, and removing it from the controller failed too |
| 2111 | ControllerCleanupFailed | Warning | HCI controller {ControllerName} could not be set up, and closing its transport failed too |
| 2112 | LeftoverAdvertisingSetStays | Warning | Advertising set {AdvertisingHandle}, which the app is done with, could again not be removed from the controller; it may still advertise |
| 2120 | StalledLink | Warning | The link 0x{ConnectionHandle:X3} accepts no data while another link waits for its buffers in the controller; taking it down |
| 2121 | StalledLinkStaysUp | Warning | The stalled link 0x{ConnectionHandle:X3} could not be taken down and still holds buffers in the controller |
| 2135 | AdvertisingSettingNotPutBack | Warning | Advertising set {AdvertisingHandle} did not take a new {Setting}, and the earlier one could not be put back; until it starts again, what it advertises with is unknown |

## WinRT backend (`Darp.Ble.WinRT`)

The WinRT backend logs under categories that start with `Darp.Ble.WinRT` and has no spans of its own.

| Id | Name | Level | Message |
| --- | --- | --- | --- |
| 3000 | NotOnWindows | Warning | The WinRT backend has no adapter: the app does not run on Windows 10 2004 or later, or was built without its Windows target |
| 3001 | ReservedSectionDropped | Warning | Windows sets advertising data section {AdType} itself; the app's section is left out |
| 3002 | HostedRequestFailed | Warning | A central's request to a hosted service could not be answered |

## Mock backend (`Darp.Ble.Mock`)

The mock backend logs under categories that start with `Darp.Ble.Mock` and has no spans of its own.

| Id | Name | Level | Message |
| --- | --- | --- | --- |
| 4000 | BackgroundWorkFailed | Error | Background work of a simulated peripheral failed |
