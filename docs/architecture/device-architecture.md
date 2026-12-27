# Device Architecture

> Device model deep-dive (moved out of the top-level README to keep it focused). See also [`docs/plans/`](../plans/) and CLAUDE.md.

Devices are URI-addressed records that act as factories for their corresponding drivers via `NewInstanceFromDevice`. The hierarchy is rooted at `DeviceBase`:

```mermaid
graph LR
    subgraph Abstract
        DeviceBase
        GuiderDeviceBase
    end

    subgraph "ASCOM (Windows)"
        AscomDevice
        AscomCameraDriver
        AscomCoverCalibratorDriver
        AscomFilterWheelDriver
        AscomFocuserDriver
        AscomSwitchDriver
        AscomTelescopeDriver
    end

    subgraph "Alpaca (HTTP)"
        AlpacaDevice
        AlpacaCameraDriver
        AlpacaCoverCalibratorDriver
        AlpacaFilterWheelDriver
        AlpacaFocuserDriver
        AlpacaSwitchDriver
        AlpacaTelescopeDriver
    end

    subgraph ZWO
        ZWODevice
        ZWOCameraDriver
        ZWOFilterWheelDriver
        ZWOFocuserDriver
    end

    subgraph QHYCCD
        QHYDevice
        QHYCameraDriver
        QHYCameraControlledFilterWheelDriver
        QHYSerialControlledFilterWheelDriver
        QHYFocuserDriver
    end

    subgraph "Player One"
        PlayerOneDevice
        PlayerOneCameraDriver
    end

    subgraph "ToupTek (+ rebadged)"
        ToupTekDevice
        ToupTekCameraDriver
    end

    subgraph Gemini
        GeminiDevice
        GeminiFlatPanelDriver
        GeminiFocuserDevice
        GeminiFocuserDriver
    end

    subgraph Meade
        MeadeDevice
        MeadeLX200ProtocolMountDriver
    end

    subgraph iOptron
        IOptronDevice
        SgpMountDriver
    end

    subgraph OnStep
        OnStepDevice
        OnStepMountDriver
    end

    subgraph Skywatcher
        SkywatcherDevice
        SkywatcherMountDriver
    end

    subgraph Guiders
        BuiltInGuiderDevice
        BuiltInGuiderDriver
        OpenPHD2GuiderDevice
        OpenPHD2GuiderDriver
    end

    subgraph Fake
        FakeDevice
        FakeCameraDriver
        FakeFilterWheelDriver
        FakeFocuserDriver
        FakeGuider
        FakeMountDriver
        FakeMeadeLX200ProtocolMountDriver
        FakeSgpMountDriver
    end

    subgraph Sentinel
        NoneDevice
        Profile
    end

    DeviceBase --> AscomDevice
    DeviceBase --> AlpacaDevice
    DeviceBase --> ZWODevice
    DeviceBase --> QHYDevice
    DeviceBase --> PlayerOneDevice
    DeviceBase --> ToupTekDevice
    DeviceBase --> GeminiDevice
    DeviceBase --> GeminiFocuserDevice
    DeviceBase --> MeadeDevice
    DeviceBase --> IOptronDevice
    DeviceBase --> OnStepDevice
    DeviceBase --> SkywatcherDevice
    DeviceBase --> FakeDevice
    DeviceBase --> NoneDevice
    DeviceBase --> Profile
    DeviceBase --> GuiderDeviceBase
    GuiderDeviceBase --> BuiltInGuiderDevice
    GuiderDeviceBase --> OpenPHD2GuiderDevice

    AscomDevice -.-> AscomCameraDriver
    AscomDevice -.-> AscomCoverCalibratorDriver
    AscomDevice -.-> AscomFilterWheelDriver
    AscomDevice -.-> AscomFocuserDriver
    AscomDevice -.-> AscomSwitchDriver
    AscomDevice -.-> AscomTelescopeDriver

    AlpacaDevice -.-> AlpacaCameraDriver
    AlpacaDevice -.-> AlpacaCoverCalibratorDriver
    AlpacaDevice -.-> AlpacaFilterWheelDriver
    AlpacaDevice -.-> AlpacaFocuserDriver
    AlpacaDevice -.-> AlpacaSwitchDriver
    AlpacaDevice -.-> AlpacaTelescopeDriver

    ZWODevice -.-> ZWOCameraDriver
    ZWODevice -.-> ZWOFilterWheelDriver
    ZWODevice -.-> ZWOFocuserDriver

    QHYDevice -.-> QHYCameraDriver
    QHYDevice -.-> QHYCameraControlledFilterWheelDriver
    QHYDevice -.-> QHYSerialControlledFilterWheelDriver
    QHYDevice -.-> QHYFocuserDriver

    PlayerOneDevice -.-> PlayerOneCameraDriver
    ToupTekDevice -.-> ToupTekCameraDriver

    GeminiDevice -.-> GeminiFlatPanelDriver
    GeminiFocuserDevice -.-> GeminiFocuserDriver

    MeadeDevice -.-> MeadeLX200ProtocolMountDriver
    IOptronDevice -.-> SgpMountDriver
    OnStepDevice -.-> OnStepMountDriver
    SkywatcherDevice -.-> SkywatcherMountDriver

    BuiltInGuiderDevice -.-> BuiltInGuiderDriver
    OpenPHD2GuiderDevice -.-> OpenPHD2GuiderDriver

    FakeDevice -.-> FakeCameraDriver
    FakeDevice -.-> FakeFilterWheelDriver
    FakeDevice -.-> FakeFocuserDriver
    FakeDevice -.-> FakeGuider
    FakeDevice -.-> FakeMountDriver
    FakeDevice -.-> FakeMeadeLX200ProtocolMountDriver
    FakeDevice -.-> FakeSgpMountDriver
```

> Solid arrows = inheritance, dashed arrows = instantiates driver via `NewInstanceFromDevice`.

## Native serial protocols

The drivers TianWen speaks a device's own wire protocol to, with no ASCOM, Alpaca or vendor SDK in
between. Each has one architecture document: the framing, the commands, the connect handshake,
discovery, the fake, and a mapping from every driver member to the wire, including what the member
does when the device is connected and does not answer.

| Device | Document | Driver code | Transports |
|---|---|---|---|
| Meade LX200 (the base OnStep extends) | [`lx200-protocol.md`](lx200-protocol.md) | `Devices/MeadeLX200ProtocolMountDriverBase.cs`, `Devices/Meade/` | serial |
| OnStep / OnStepX | [`onstep-protocol.md`](onstep-protocol.md) | `Devices/OnStep/` | serial, TCP over WiFi (`Connections/TcpSerialConnection.cs`) |
| Skywatcher motor controller | [`skywatcher-protocol.md`](skywatcher-protocol.md) | `Devices/Skywatcher/` | serial, UDP over WiFi (`SkywatcherUdpConnection`) |
| iOptron SkyGuider Pro | [`sgp-protocol.md`](sgp-protocol.md) | `Devices/IOptron/` | serial |
| Gemini Focuser Pro | [`gemini-focuser-pro-protocol.md`](gemini-focuser-pro-protocol.md) | `Devices/Gemini/GeminiFocuser*.cs` | USB serial |
| Gemini FlatPanel Lite | [`gemini-flatpanel-lite-protocol.md`](gemini-flatpanel-lite-protocol.md) | `Devices/Gemini/GeminiFlatPanel*.cs` | USB serial |
| Gemini Power&Data Hub Advanced 3 | [`gemini-powerbox-adv3-protocol.md`](gemini-powerbox-adv3-protocol.md) | `Devices/Gemini/GeminiPowerBox*.cs` | USB serial |
| QHY Q-Focuser (QFOC) | [`qhy-serial-protocols.md`](qhy-serial-protocols.md#the-focuser-qfoc) | `QHYCCD/QHYFocuserDriver.cs`, `Qfoc*.cs` in `TianWen.Devices.Native` | USB serial |
| QHY QHYCFW3 filter wheel | [`qhy-serial-protocols.md`](qhy-serial-protocols.md#the-filter-wheel-qhycfw3) | `QHYCCD/QHYSerialControlledFilterWheelDriver.cs`, `QhyCfw3*.cs` in `TianWen.Devices.Native` | USB serial |

All of them share the transport in `Connections/` (`ISerialConnection`, and `SerialConnection` for COM ports,
an adapter over the Serial.Lib sibling, docs/plans/serial-lib.md) and one rule from [`driver-resilience.md`](driver-resilience.md):
**a read the device did not answer throws a transient exception, never a value**, because the
session's retry and reconnect layer only ever sees exceptions (the ASCOM, Alpaca and native camera drivers keep it too: "What
counts as an answer, by driver family" there). Where a driver still breaks that rule,
its document says so and #810 tracks the fix. A new native driver gets its document with its first
commit, not after.

## ToupTek: one binding for eleven libraries

`ToupTekDevice` covers ToupTek and the ten brands that ship the same SDK under their own library and
function prefix (Altair, Bresser, MallinCam, Nn, OGMAVision, Omegon, Orion, Teleskop Service, SVBONY's
ToupTek line, Meade). `ToupTek.SDK` resolves each brand's entry points at run time from its own library
handle, so a rebadged camera works wherever its library sits beside the app; only ToupTek's natives ship
in the package, and only a ToupTek body (G3M678M) has been verified. A camera enumerated by two brand
libraries is listed once, keyed by serial: the SDK's own id is a USB device PATH and names a port. The
device source shows a rebadged body under its brand name. ToupTek's own ASCOM driver
(`ASCOM.ToupTek.Camera1..3`) is hidden by `NativeDriverBlacklist` when the native camera is found,
because both opening one body fails the second with `E_BUSY`.

The binding's design notes (why the DAL struct keys into a session registry, the software-trigger
capture, the left-aligned 12-bit pixels, the Windows upside-down default, the frame-rate table and the
video-mode stall that `INativeDeviceInfo.ResetDevice` recovers) are in the ToupTek.SDK README.

## Device management rules (moved from CLAUDE.md, 2026-09-29)

URI-addressed: `DeviceBase` (URI identity), `IDeviceSource<T>` (driver backends),
`IDeviceDiscovery` (aggregates the sources; what is present now), `IDeviceHub` (URI → instance, connections, leases).
Each subclass reads query keys (`?key=value`) defined in `DeviceQueryKey`. See class XML doc comments
for supported keys. Full driver hierarchy (ASCOM / Alpaca / ZWO / QHY / native-serial subgraphs):
`docs/architecture/device-architecture.md`.

**Every native serial protocol has ONE architecture document** (LX200, OnStep, Skywatcher, SGP and
both Gemini devices, indexed under "Native serial protocols" in that file), and a new native driver
ships with its document in its first commit: OnStep went without one for five months and its wire
notes survived only in a commit message. Each maps every driver member to the wire, including what
it does when the device is connected and does not answer, which must be a transient THROW (#810).

**A node holds ONE driver per device, and a driver's connect is all or nothing (#806).** `DeviceHub` runs one
connect, adoption or disconnect of a device at a time (a gate per device key), so two at once (a session's
initialisation and an Alpaca `Connected=true`) leave one driver and hand both callers it. A driver the hub holds
that went down is RECONNECTED, the same instance, while its URI is unchanged, since a run still holds it and its
resilient calls reconnect it; only a changed URI under the same key builds a new one, and never while a run leases
the device (session end mirrors `focuserBacklashIn`/`Out` into a focuser's query). A changed URI under the same key
only ever happens for a family whose key survives a re-plug (see "Device keys by family" below).
`DeviceDriverBase` runs one connect or disconnect at a time per driver, and a connect whose transport will not
open, or whose `InitDeviceAsync` returns `false` or throws, closes what it opened and throws, leaving the driver
not connected: it used to read `Connected` after a refused init, so the retry skipped init and the disconnect had
no connection id to close. Pinned by `DeviceDriverConnectionTests` and `DeviceHubAdoptionTests`.

**A vendor's native binaries reach an app through the REFERENCE GRAPH, and nothing downstream can
filter them out.** The ZWO and QHYCCD drivers therefore live in `TianWen.Devices.Native`, not in
`TianWen.Lib`: an SDK project marks its natives `CopyToOutputDirectory` deliberately (a
`runtimes/<rid>/native` layout is a NuGet mechanism a `ProjectReference` does not honour), MSBuild
propagates that to every transitive consumer, and trimming cannot undo it because it reasons about
MANAGED reachability while a native library is an opaque blob a `DllImport` may resolve by name at run
time. Not calling `AddZWO()` changes nothing; only not referencing does. The viewer shipped 8.2 MB of
camera, focuser and filter-wheel drivers to the Store this way. **Namespaces stayed
`TianWen.Lib.Devices.*` / `TianWen.Lib.Extensions` on purpose** (a deployment split, not an API
redesign), so the assembly name and the namespace root differ; the drivers stay `internal` and see
Lib's internals through `InternalsVisibleTo` rather than the DAL abstraction being promoted to public
API. Only the process that drives hardware references the project, and since P6 (#936) that is `tianwen-server`
alone: the GUI, the CLI (the TUI with it) and `tianwen-fits` must NOT, and neither must a new consumer, which reaches
the rig through the node.

**A profile scan never probes a COM port, and a port that will not TAKE bytes is given up, not retried.**
`DiscoverOnlyDeviceType(type)` runs the serial probe pass only when a source for that type consumes it (it
used to run for `Profile` -- at GUI start-up on the main thread and from `MountLimitWatcher` every 5 s).
Serial.Lib (the sibling `SerialConnection` adapts to `ISerialConnection`) bounds every write twice (port
`WriteTimeout` + task deadline) and the close, because a Windows Bluetooth SPP listener port (`bthmodem.sys`, created for any paired
device advertising SPP) accepts an open and then never completes a write, and `SerialStream` ignores its
token. Only a write the driver never completed raises `ISerialConnection.HasAbandonedIo`, on which the pass
drops the port for the rest of the discovery; a READ timeout never does -- a device at the wrong baud or
awaiting another protocol completes the write and stays silent, and still gets every probe and baud. Found
and measured live 2026-08-30: `docs/plans/mount-safety-limits.md`,
"Live verification".

**Serial I/O is the Serial.Lib sibling's, and closing a connection is asynchronous.** `SerialConnection` only
adapts it to `ISerialConnection`: the library's typed failures become the `Try*` null / -1 / false, and reads are
bounded by the caller's token alone (`Timeout.InfiniteTimeSpan`), as they always were. `ISerialConnection` is
`IAsyncDisposable` and closes through `TryCloseAsync`; a synchronous `Dispose` that cannot await starts the close
with `CloseInBackground` and never waits on it. A new transport guarantee goes into Serial.Lib with a test there,
never into the adapter: `docs/plans/serial-lib.md`.

**A search for devices ends** (#2995). One scan has `IDeviceDiscovery.ScanBudget`, one minute: each source is told to stop
2 s before its end, so that it publishes what it found, and one still going at its end is left behind and named
(`WentWithout`, which a run's start says; a start waits no longer than the minute for the node's first scan). A source
has 15 s of it to say whether it is supported (`DeviceDiscovery.SupportBudget`, all asked at once), so one that never answers
leaves the others to be searched. Scans that ask a source at the same time share one question, and no lock is held meanwhile,
so another scan or a listing of profiles waits for its own sources only. A source the end cut off is named in `WentWithout`
too, and so is the pass over the serial ports when it used up the time; a source that fails is logged by name and sinks neither the scan nor the others. Anybody on the
network may answer a search, so each source looks into at most 64 answers (`MdnsPacket.MostFound`), one that cannot be
read is skipped with a line in the log, and an Alpaca server has 5 s and 1 MB to say its devices, all servers asked at once.
Listing this computer's own profile files is no search: neither budget ends it, for a listing publishes all or nothing, and a
whole scan runs it beside the search.
Pinned by `DiscoveryDeadlineTests`.

### Device keys by family

A device's key is `Uri.DeviceKey` (`DeviceUriExtensions`): scheme, host and path, compared with
`DeviceKeyComparer` (ordinal, case-insensitive). It is the ONE definition, and `DeviceKeyHasOneDefinitionTests` fails
on a second `GetLeftPart(UriPartial.Path)` anywhere in `src/`. `DeviceBase.DeviceId` (the path alone) is a NAME for a
device's files and secrets, never a comparison of two devices; the whole URI, query included, is the device as
configured.

"Identity lives in the path, transport in the query" is the design intent, and it is **not true for every family**.
The rule is identity first: a key names the hardware, and a serial port or USB path goes into it only where the device
offers nothing else. The Skywatcher handshake names the model and the firmware and nothing else, the SkyGuider Pro has
no serial number, and an LX200/OnStep mount has none when its spare site slot cannot take a UUID. The path is whatever
the device source writes, and these families write the port or the USB path into it:

| Family | Path id | Survives a re-plug on another port? |
|---|---|---|
| ZWO, QHY, Player One, ToupTek, SVBONY | serial number, else custom id, else the model name | yes (no port involved), except on the model-name fallback |
| Canon, raw USB (LibUsbDotNet; needs a WinUSB driver on Windows) | the USB descriptor's serial number, else the device path, else `VID:PID` | yes with a serial; **no** on the device-path fallback |
| Canon over WiFi | the PTP/IP responder GUID, else the IP address | yes with the GUID; **no** on the IP fallback |
| Canon, Windows' stock driver (WPD; the same USB cable) | the body's own DeviceInfo serial (32 hex digits), read once per path with no PTP session; the WPD path (the USB device instance, which on a body with no USB serial, an EOS 6D, is the hub and the hub port) rides in the `wpd=` query as transport state that `ReconcileUri` refreshes; a body that reports no serial, or does not answer a 3 s read, keeps the path as its key | yes with a serial: replugged into another port it is the same key (#1097); **no** on the path fallback |
| Alpaca | `uniqueId`; host, port and device number are query | yes |
| Meade, OnStep **with a UUID** (the probe writes one into a spare site slot) | product (`:GVP#`) and UUID (`Lx200DeviceId`) | yes, and the same across USB and WiFi and across a firmware update |
| Meade, OnStep **without a UUID** | product **and the port** (or the host over WiFi) | **no**: the key changes with the port |
| Skywatcher | `Skywatcher_<model>_<port>` (`SkywatcherSerialProbe`; `_<host>` over WiFi) | **no** |
| iOptron SkyGuider Pro | `SkyGuider-Pro_<port>` (`IOptronSerialProbe`) | **no** |
| Gemini Focuser Pro, FlatPanel Lite, Power&Data Hub Advanced 3 (CH340, no USB serial, no board id) | `GeminiFocuser_<port>`, `Gemini_<port>`, `GeminiPowerBox_<port>` | **no** |
| QHY CFW3 and QFOC over serial | `QHYCFW3_<port>`, `QFOC_<port>` | **no** |

"No" in the last column is for a bare COM port. Discovery swaps a port ending for the port's own key where it has one (#1090
step 2, #2040; below): the USB bridge's serial, the same in any socket, or the USB socket, the same whatever COM number. The
firmware is never in an id (#2040): every family that reads it carries it as `?firmware=`.

So wherever the key carries the port or a USB path, a re-plug is a NEW device: a lease does not follow it,
`ReconcileUri` does not match it (it compares by `SameDevice`, which compares the path the port is in), and the hub's
"a changed URI under the same key is rebuilt" rule (#806) never applies to it.

**A profile follows such a device to its new port by its MODEL, when that is unambiguous** (#1744). Windows numbers a
CH340's COM port by the USB socket, so the same unit is `GeminiFocuser_COM3` in one socket and `GeminiFocuser_COM4` in the
next. `Uri.ModelKey` is the key with the trailing `_<port>` taken out (null for a key that does not end in its port), and
`ReconcileProfileData` runs a second pass after the identity match (`FollowMovedPort`): a slot whose device was not
discovered takes the ONE discovered device of its model that no other slot has, keeping the user's query keys; none or
several leaves the slot as stored, never guessed. A focuser's backlash history, filed under its device ID, moves with it
(`BacklashHistoryPersistence.FollowMovedFocusersAsync`, run by `NodeProfiles.ReconcileAllAsync`). Two identical units on
swapped sockets stay unresolved until #783's board fingerprint. Pinned by `DeviceDiscoveryExtensionsTests` and
`BacklashHistoryPersistenceTests` over stub discovery; **not yet seen with a real device moved** (bench check #1746).

#### A serial port's own identity: discovery notes whether the port is stable (design, #1090)

**Whether a serial device survives a re-plug depends on the cable as much as the family.** The table above classifies by
family, but on the bench of 2026-11-05 one SkyGuider Pro answered through two cables with opposite answers: its own USB
socket (a Prolific PL2303, no USB serial number) came back as COM12, COM13 and COM14 as it moved between power-box
sockets, while the owner's HBX cable (an FTDI FT232R) carries the serial `A10MOSEFA` and is the same device in any socket.
Serial.Lib already classifies every port this way, per port, from what the chip and the OS report
(`SerialPortInfo.Identity`, `SerialPortInfo.IdentityKey`):

| `SerialIdentityKind` | When | Stable? | Seen on the bench |
|---|---|---|---|
| `Device`: `usb:VID:PID:SERIAL` | the chip reports a USB serial number (FTDI, most CDC-ACM) | yes, in any socket | FTDI HBX cable, `usb:0403:6001:A10MOSEFA` |
| `Socket`: `socket:<location path>` | no serial number, but a USB location path | only in the same socket; it does survive COM renumbering | the SGP's own Prolific; the Gemini hub's CH340 |
| `PortName`: `name:COM14` | nothing better (a motherboard port, a virtual one) | no | |

**Discovery notes it on every serial device's URI, in one place:**
- `External.EnumerateAvailableSerialPorts` records each port's kind and key as it already records the probe exclusion
  (`SerialProbeExclusion`), and `IExternal` answers them for a port name (null where the host has no serial ports). It also
  records whether another port of the same enumeration reports the same key (`SerialPortIdentity.SharedWithAnotherPort`,
  judged over the whole list, the ports a driver holds included).
- `SerialProbeService.WithPortIdentity` (once per probe attempt, just before `PublishMatch`) adds two query keys to every match it publishes, so every serial family gets them with
  no change to any probe: `portIdentity=device|socket|name` and `portKey=<IdentityKey>`.
- Both are TRANSPORT keys (`DeviceQueryKey.IsTransport`): a re-discovery refreshes them, as it does `port` and `baud`, and
  a stale profile never keeps an old value (`MergeDiscoveredIntoStored`).

**What uses it:**
- The id (step 2, below): a device on a `device` port, and since step 3 on a `socket` port, is keyed on that port, so
  `ReconcileUri` finds it again by identity on a new COM number, even with several of its model about (#783's case, for a
  cable that has a serial). A stored device on a `name` port, or on a serial two ports share, keeps the model rule.
- A connect (#784, "A connect opens the port that has the key" below).
- A client can say so: a serial device on a `socket` or `name` port is one that a re-plug elsewhere may lose ("keep it in
  the same USB socket, or use an adapter with a serial number"). A follow-up, not part of the first step.

**Step 2: on a `device` port the id ends in the cable.** The same place (`SerialProbeService.WithPortIdentity`, applied before
the pinned-port check so it compares the id a profile was saved with) swaps the port ending of an id that ends in its port
(`Uri.ModelKey`) for the cable's key made path-safe (`SerialPortIdentity.IdSuffix`): `SkyGuider-Pro_COM14` on the
FTDI cable is `SkyGuider-Pro_usb-0403-6001-A10MOSEFA`, the same device on any socket and COM number, its port in the
query where a re-discovery refreshes it; `ReconcileUri` then matches it by identity, with no model guess. `ModelKey` strips the
cable ending as it strips a port, so the model rule still recognises the family. A `name` port keeps its port id, a `socket`
port is keyed on its socket since #2040 (step 3), and an id that names the hardware itself (a UUID, a serial) is never touched.
**A key that two listed ports report is not put into an id** (`SerialPortIdentity.IdSuffix` is null, so
`NamesTheDeviceInItsId` is false): the hub's URI to driver map is keyed on the id, so two units given one id would be one
device and one of them lost. Their ids keep the COM port, as before the key existed, and the key stays in the notes. It is
judged over one enumeration: a unit plugged in alone is keyed on its cable, and when a second with the same serial appears
both fall back to their port ids. A slot saved with the cable id then has two candidates of its model, and stays unresolved
unless the firmware tells them apart (step 3).
So for every port-keyed family in the table above, "survives a re-plug" becomes **yes on a serial-numbered cable** (FTDI, most
CDC-ACM), and stays no on a CH340, a Prolific or a plain port. **No migration** (the owner, 2026-11-05: profiles start fresh):
a profile saved with a port id on such a cable finds the device once by the model rule and is then saved with the cable id.

**A USB serial names its bridge chip, and where that chip sits decides what it names.** Serial.Lib reads the serial off the
Windows instance path (`USB\VID_067B&PID_23D3\DRDEN10CD20`: no `&` in the last segment means the device reported a unique id,
`CM_DEVCAP_UNIQUEID`), and nothing tells a chip inside the device from one in a cable:

| Where the bridge is | What its serial names | Seen |
|---|---|---|
| inside the device | the device itself: stable across sockets, ports and cables, until its board is replaced | EQ6-R Pro's own USB socket, a PL2303GL, `usb:067b:23d3:DRDEN10CD20` (the owner's laptop, 2026-11-06) |
| in an adapter cable | the cable: right only while that cable stays on that device | the FTDI HBX cable on the SGP; an AZ-GTi's USB cable, which carries its controller |

So a cable moved from one mount to another carries its key with it, and the same mount reached by two paths (an EQ6-R's own
socket, and EQDIR or the hand controller) is two keys. A serial number is also only as unique as the vendor made it: a clone
adapter that ships one serial on every unit (`A50285BI` on cheap FT232 copies) gives two of them one key. Those two are never
told apart by it: both keep their port ids and stay two devices (see above).

#### A connect opens the port that has the key, not the name on the URI (#784)

The port on a stored URI is where a discovery last found the device, and between two discoveries that name can become another
device's. Linux gives `ttyUSB0`, `ttyUSB1` out in the order devices are plugged in, so two Gemini focusers plugged into their
own sockets again in the other order have swapped names; and while a driver still holds a port that dropped off the bus, the
device comes back under a new name, which a reconnect by the old one never finds. So every `ConnectSerialDeviceAsync` opens what
`DeviceBase.SerialPortToOpen` answers, and never reads `port` for itself (`StoredSerialPortTests` looks for one that does). It
lists the ports (`IExternal.ListSerialPorts`, 0.1 to 0.2 ms on the owner's laptop, no port opened) and looks for the stored key
(`StoredSerialPort`):

| The id | One port has the key | None has it, or several and the stored name is not among them |
|---|---|---|
| names the hardware itself (an OnStep UUID) | that port | the stored name |
| ends in the port's key (`GeminiFocuser_socket-1a2b3c4d`) | that port | the stored name; **refused** (`SerialPortTakenException`) where it is a Linux `ttyUSBn` or `ttyACMn` that has another key now |
| ends in the port's name (no key, or one two ports shared) | the stored name | the stored name |

- **Refused, because nothing on the wire tells two of these devices apart**: the other focuser would answer, and be moved. The
  message says what to do and reaches the user as it is, so a driver that turns a failed open into "could not connect" lets
  this one through (`when (ex is not SerialPortTakenException)`).
- **Not refused where the id names the hardware.** A mount in another socket is still that mount, and may well have its old name
  again. No connect compares the UUID, so another LX200 or OnStep mount that has the name by then is opened in its place.
- **Never refused for a COM name.** Windows keeps a COM number with the socket or with the bridge's serial, so there the stored
  name is still evidence when the location path has changed (another dock, a BIOS update).
- **A Discover follows as well**: a connected device's match moves to the port it is open on before "is this port in use" is
  asked of it, and a profile's device is verified on the port that has its key now. A match whose connect would be refused is
  dropped: another device has its old name open. No profile device is looked for on a port that has another one's key.
- **A port typed by a person wins** (the OnStep's "Serial Port" setting, `profile set-mount-port`): `DeviceSettingHelper.WithQueryParam`
  marks a changed port as typed (`portTyped`, a transport key), and it is opened as typed until a Discover finds the device again.
  The two notes stay: an id that ends in the key is recognised by them alone (`Uri.ModelKey`), so without them no Discover would
  follow the device to its new socket.
- **What it cannot tell**: two identical devices without a serial number swapped between their sockets, and clone adapters that
  share one serial.
- **A `/dev/serial/by-path/` name cannot be typed as a port** (still #784): a connect takes a bare name only when it is a `COM` or
  a `tty` one. Nobody needs to type one for a device that a Discover found, since its key says where it is.

Pinned by `StoredSerialPortTests` over a fake host that names its ports in plug order; **not yet seen on a Linux computer**.

#### Which USB device it is, for what USB does to it (#1745)

"Its USB hub reset 2 s earlier" stands beside a device's fault (`hosting-api.md`, "What comes and goes on the node's USB"), so the
node has to know which of the computer's USB devices that device is. No camera maker's SDK says it. `UsbDeviceMatch` goes by
the evidence, and says nothing where there is none:

- **A serial device by its port**: the one a connect would open (above), and the USB device in that port's socket
  (`ListedSerialPort.UsbLocation`, written as USB.Lib writes a socket). The port goes when the device does, so one that is away
  keeps the port it had until another device has that name or that socket.
- **Any other by its maker's ids** (`DeviceBase.CanBeUsbDevice`, which a family overrides), and among several of that maker's by
  the nearest name: "ZWO ASI294MC Pro" is the "ASI294MC Pro" and not the "ASI294MC". One whose name has another model number is
  not it, though it be the only one attached: a guide camera "ASI120MM-S" is no "ZWO ASI294MC Pro". A QHY camera puts the date of
  its firmware behind its USB name ("QHYminiCam8-20250408"), which is no part of either.
- **Where it can still be one of several** (two alike, or two that USB has no name for), only what is true of all of them is said
  of it. One that is away already counts among them, if the device was in use when it left: with the main camera gone, the
  guide camera is the only one of its maker's attached, and what happens to it is not the main camera's.
- **Nothing is said of a device that nothing ties to USB**: one driven through ASCOM or Alpaca, one on the network, PHD2's
  camera. Its faults read as they always did.

**A new device family with a USB cable of its own overrides `CanBeUsbDevice`**, with the ids of its maker's own udev rules; one
with a serial port needs nothing. Pinned by `UsbDeviceMatchTests`, with the ids and the USB names of real devices.

#### Step 3: match on the evidence, and say what was followed

Tracked by #2040 (done but for the MAC, below); validated on hardware by #2041 (one card per mount and connection path, milestone `hardware-verification`). **The identity ladder**, the most stable name a device offers first:

| Rung | What names the device | Who |
|---|---|---|
| 1 | its own serial from its API | ZWO, QHY, Player One, ToupTek, SVBONY; Canon's USB serial, body serial or PTP/IP GUID; Alpaca `uniqueId`; ASCOM ProgID |
| 2 | an id we wrote into it | ZWO custom id (USB3 cameras); the `TW@` UUID in a spare LX200/OnStep site slot |
| 3 | its USB bridge chip's serial (`portIdentity=device`) | the device when the chip is built in (EQ6-R Pro), the cable when it is in an adapter (FTDI HBX, AZ-GTi) |
| 4 | its USB socket (`portIdentity=socket`) | CH340, older Prolific |
| 5 | its COM name (`portIdentity=name`), or over the network its host address | a motherboard or virtual port; Skywatcher over WiFi (`Skywatcher_<model>_<ip>`), and LX200/OnStep without a UUID |
| 6 | model plus firmware: EVIDENCE in matching, never in the id; the selected profile's alone | every port-keyed family |
| 7 | model alone: the selected profile's device when it is the one candidate | every port-keyed family |

**Over WiFi the host address is the weakest rung, and the mode decides how weak.** In access-point mode the unit hosts its
own network at a fixed address (a Sky-Watcher dongle is usually 192.168.4.1, whatever the mount), so the address names
nothing; in station mode it joins the home network and takes whatever DHCP hands it, unique but free to change. One mount is
therefore a different id per mode, and in station mode can change id by itself. What is the same in both is the radio's MAC
address, which the host reads from its own ARP table for the address it reached (no help from the mount): the network twin
of the USB bridge serial (rung 3), naming the mount where its WiFi is built in (AZ-GTi, an OnStep controller) and the dongle
where it is not (the EQ6-R's HBX dongle). Keying a network device on its MAC, the address in the query as `port` is, is the
part of step 3 still to do (#2040).

The firmware a handshake reports is not identity (an update changes it) but it is evidence, useful exactly where a device has
no serial of its own (the SGP), so it left the id for the query (`SkyGuider-Pro_170518_COM14` became
`SkyGuider-Pro_COM14?firmware=170518`), and a serial-less port's socket key (`socket:<location path>`) took the place of its
COM name, as `socket-` and eight hex digits of the path's SHA-256 (`SerialPortIdentity.IdSuffix`: a Windows location path is long
and full of `#`, which a URI path cannot carry). Where firmware was before step 3 (swept 2026-11-06), and where it is now:

| Family | Before | Now |
|---|---|---|
| Skywatcher (serial and WiFi), SkyGuider Pro | in the id | `?firmware=` |
| Meade, OnStep | in the id as `:GVN#`, **even beside a UUID**, so an update lost a UUID-identified mount; the UUID-less id also carried the site names, so a renamed site lost it too | one id for serial and WiFi, `Lx200DeviceId`: `<product>_<uuid>`, else `<product>_<port or host>`; `:GVN#` in `?firmware=` |
| Gemini focuser, flat panel, power box | probe metadata only | `?firmware=` too |
| QFOC | display name only | `?firmware=` too |
| QHY CFW3, SDK cameras and focusers, Canon, Alpaca, ASCOM | not read, or not in the id | unchanged |

A stored device is then matched against what discovery found on all of it, strongest first (and `DeviceIdentityLadderTests`,
one table-driven theory over stub discovery, has a row per line, so a change to the order fails a row):

| What matches | Most likely | What happens |
|---|---|---|
| id (serial, written UUID, bridge serial or socket), model and firmware | the same device | follow |
| id and model, firmware changed, the one candidate | the firmware was updated | follow, the profile takes the new firmware |
| bridge serial, a DIFFERENT model | the cable moved to another device | do not follow: a new device |
| model only, the one unclaimed candidate (the selected profile) | probably the same unit, re-plugged | follow |
| several of the model, exactly one with the stored firmware (the selected profile) | that one | follow |
| several candidates otherwise | cannot tell | do not guess: the slot stays unresolved |
| (a profile not selected) the id the selected profile just followed | the same unit | follow, to that unit; nothing else below the id |

In the code: an id match is `ReconcileUri` (the firmware, being transport, refreshes there), and the rest is
`FollowMovedPort`, whose candidates are only the devices of the stored one's model (`ModelKey`), so a bridge that reports another
model is never one of them and needs no rule of its own.

**No dialogue: a follow connects, and says so** (the owner, 2026-11-06). Every follow other than an exact match adds a
notification to the node's feed (`HostedSession.AddNotification` and a broadcast, raised from `NodeProfiles.ReconcileAllAsync`,
where the follow happens), worded once by `DeviceFollowNotes` and naming the profile, the device and what changed ("Bench: Gemini
Focuser Pro: followed to COM4 (was COM3)", "Skywatcher AZ-GTi (FW 3.40): firmware 3.39 to 3.40"), so a wrong follow is visible in
the Notifications tab instead of silent (`NodeProfilesFollowTests`). A port that moved under the same id says nothing: that is
transport, as it always was. Neither does an id re-keyed where the device sits (a serial-less port's COM id becoming its socket
id on the same COM number), but only while the port's own key is the stored one: another cable or socket that Windows handed the
same COM number is another unit, and that follow is said by its ids ("followed to Skywatcher_AZ-GTi_usb-0403-6001-BBB on COM5
(was ..._AAA)"), since its port reads the same.

**The last fallback is the device the selected profile names, and some churn is accepted** (the owner, 2026-11-06). One node
drives one rig today, so a laptop carried between rigs compares what it finds with the PROFILE selected, not with every rig it
has seen. The node reconciles every stored profile, but only the SELECTED one takes rungs 6 and 7 (`ProfileFollow.ForSelected`),
and it goes first; with none made active, a node holding one profile has that one selected (the owner, 2026-11-07). **Every other
profile follows only the unit the selected one followed** (`ProfileFollow.ForAnother`, the owner, 2026-11-07): one holding the
same id is moved to the same unit, with its own line in the feed, as a pointer would be, and neither the model nor the firmware
moves it by itself, since the hardware found may not be its rig's. Step 4's registry makes that a real pointer.
In the selected profile: a unit of the same model and firmware on the configured cable IS that profile's device, whether or not it is
physically the same one, since everything a session does with it is the same. The one thing that knows the difference is
anything learned per unit (a trained guider model, backlash history), which a physical swap carries over to the wrong unit;
accepted. So nothing tries to tell two such units apart: neither a Skywatcher's axis counters (they restart at `0x800000` on
power-up, so they would only ever tell units apart within one power-on) nor anything else.

**No migration from the ids before step 3** (the owner, 2026-11-07; today's unversioned profiles are v0, and nothing migrates
from v0). A profile slot stored under an old id is matched only by the rules above, so a profile holding two serial-less devices
of one model (two Gemini focusers stored as `GeminiFocuser_COM3` and `GeminiFocuser_COM4`) has both slots unmatched on its
first discovery after the upgrade (two candidates, and no stored firmware to choose by), and they are re-assigned by hand
once. From then on the probe's firmware is stored, so two units with different firmware are told apart by the tie-break.

#### Step 4 (planned): a machine-wide device registry, and a profile that refers to it

Tracked by #2047, after #2040. **A physical device has several identities, one per path** (the SGP's own USB and its FTDI
cable; the EQ6-R's USB and its WiFi in either mode; the AZ-GTi's cable and WiFi), while a profile slot holds ONE URI, a copy
per profile, which reconcile rewrites in every profile on every move. So one layer of indirection is added (the owner,
2026-11-06):

| Layer | Today | With the registry |
|---|---|---|
| `IDeviceSource<T>` | hardware into `DeviceBase`, concrete URI | unchanged; the evidence (`portKey`, firmware, MAC) in the query |
| `IDeviceDiscovery` | what is present NOW (`RegisteredDevices`) | unchanged; no memory |
| `IDeviceRegistry` (new) | | machine-wide, persistent: an entry is one physical device (own id, model, firmware, the identities it is known by, its last concrete URI). After each discovery it runs step 3's ladder ONCE, updates entries, creates new ones, raises the follow notifications |
| profiles | a URI per slot; `ReconcileProfileData` / `FollowMovedPort` rewrite every profile | a typed `DeviceRef` (registry id plus per-rig settings); discovery no longer writes a profile |
| `IDeviceHub` | instances, connections and leases on the concrete URI's `DeviceKey` | unchanged, except that a lease holds the registry ENTRY: a second path to a leased device is refused, naming the holder (`IDeviceRegistry.EntryOf(uri)`) |
| consumers | read a URI from the profile | `IDeviceRegistry.Resolve(DeviceRef)` where a profile becomes a setup, then today's code |

- **The reference is a type, never a `registry://` URI**: everything downstream builds a driver from a `Uri`, and a URI that is
  not an address would type-check everywhere and fail wherever a path forgot to resolve it. The compiler finds every consumer,
  and the cut is one wave.
- **The query's two halves part**: the profile keeps what was chosen per rig (site, gain, filter names, backlash overrides),
  the entry what discovery owns (port, baud, `portIdentity`, `portKey`, firmware); `DeviceQueryKey.IsTransport` already draws
  that line. `Resolve` merges them into the present path's concrete URI.
- **Per-device files key on the registry id** (backlash history, the credential store), so they stop splitting by path.
- **Every slot is a ref**: a device with no identity to resolve (the built-in guider, weather, manual filter and cover) is an
  entry with a constant id.
- **No snapshot and no merge across machines**: a profile is node-local, and a remote rig's node resolves its own devices
  (a mirror only shows the rig's profile). A ref the local registry does not know is an unassigned slot naming what it was
  ("AZ-GTi (EQ), not known here"), which is the fresh-start path; an export bundling entries can come if copying profiles
  between machines ever becomes a workflow. No migration (profiles start fresh).
- The registry is ONE machine-wide file under AppData written by one writer (as `NodeProfiles` writes profiles), atomic, read
  by clients over a read endpoint; it joins the runtime-data tree.

Canon through WPD is keyed by the body's serial, because that is readable (`CanonDeviceSource.DiscoverWpdAsync`): a bare PTP `GetDeviceInfo`, no `OpenSession`, measured on an EOS 6D at 7 ms to open the device and 21 ms to read, and it changes nothing on the camera. It is not free of interference, though. While another program streamed live view, 2 of 11 such reads coincided with a live view frame answering `InternalError` (one frame, the next was fine; the error was stamped to the millisecond a read finished), so it is made once per path and remembered (`CanonBodyRegistry`), never for a camera a driver of this process holds: the driver records the serial its session reports, so discovery is told without opening the device. WPD wants the path as Windows wrote it, which is `CanonDevice.WpdDeviceId` (the `wpd=` value, else the URI path unescaped), never `DeviceId`, which is percent-escaped and which WPD rejects (#1096). Enumeration alone (`EnumerateWpdCameras`) opens nothing and caused no interference, but returns only the port-shaped path, which is why the serial needs the read. The Skywatcher, SkyGuider Pro, UUID-less LX200/OnStep, Gemini and QHY serial rows have no such option, and rely on the model match above.

### Known limitations of device keys

- **Same key, two devices.** ZWO, QHY, Player One and ToupTek fall back to the model name when a camera has no serial
  or custom id, so two same-model cameras without a serial share a key. ToupTek discovery skips the second one
  outright, and the Player One source already says the name is not unique.
- **The manual filter holder and the manual cover have a constant path (`manual`)** and keep the filter in the query.
  Two holders with different filters share one key (`filterwheel://manualfilterwheeldevice/manual`), and the hub
  hands the second the first's driver, which reads its filter from its own device: on a rig with manual holders on
  two OTAs, the second reports the first's filter. The owner has accepted this for now (review of #1089).
- **The port-qualified ids above** (Skywatcher, SkyGuider Pro, UUID-less LX200/OnStep) cannot be improved by reading more
  from the hardware, which offers no identity. A serial-numbered USB bridge names them (step 2), and the rest is matching
  on the evidence (step 3, #2040), never a profile migration.

### Every call into a vendor SDK passes the gate

Tracked by #1758. A native call made on a device its SDK has closed is a use-after-free inside the vendor's library: an
access violation no .NET handler catches, which ends the whole node with any camera's cooler left as it was (a QHY178M
faulted that way on 2026-10-22, there on a handle never initialised). Telemetry reads, exposure polls and downloads run
outside the connect/disconnect transition, so a poll or a download could be inside the SDK when a disconnect, a forced
disconnect at shutdown or the driver's own reset closed it.

So `DALDeviceDriverBase` keeps a gate in front of the SDK, with no lock: **every call into it through `_deviceInfo` goes
inside `using var sdk = EnterSdk();` and makes no call when `sdk.Entered` is false**, answering as a closed device does
(a refused read is NaN or false, a refused command throws `NotConnectedException`). A caller counts itself in and then
looks at the gate; a closer shuts the gate and then waits for the count to drain (`CloseSdkGateAsync`), both full
fences, so either the caller backs out or the closer waits for it. A camera aborts an exposure going on before the wait
(`OnSdkClosing`), so a download blocked on it comes back. **A close that is not drained within `SdkDrainTimeout` (30 s)
does not close**: the disconnect fails and is tried again, a leaked handle being better than a dead node. The reset and
the reopen are closers too, holding the SDK themselves while the gate is shut (`HoldSdk`), so a disconnect arriving
meanwhile waits for them, and the gate opens again only when the last closer ends (`EndSdkClose`).

Exempt, deliberately: calls made inside the connect transition (`InitDeviceAsync`, `InitCamera`), which no close can run
beside; and values a binding caches at open (size, Bayer pattern, name). A video stream is not exempt (#2574): each
segment is counted in the gate for its whole life, and ends itself within one frame wait once a closer has shut it,
stopping the body's stream inside its own count, so a disconnect, a reset or any other close waits for it and closes
under nothing. A disconnect stops the stream first and waits for its task, which `CaptureVideoAsync` publishes before
the stream runs: published after it had started, a disconnect from the segment's own setup found no stream, shut the
gate under the segment instead, and the stream failed as one closed from outside (#2620).
A segment closed from outside ends the stream with a plain reason and climbs no recovery rung; the
stream's own rungs (reopen, reset and reopen) run between segments, outside any count. The planetary capture loop
reaches the DAL only through `IVideoCameraDriver.CaptureVideoAsync`, so the same count covers it. The `RoiConstraints`
getter, polled from outside the stream (a live reframe, the hub's readings), enters the gate too, and a refusal answers
the sensor's own bounds as a disconnected camera does. An `InitDeviceAsync` that fails does not close the device
itself: the connect closes what it opened (`ReleaseFailedConnectionAsync`), through the gate, and closing in both places
closed it twice. The ZWO wheel and focuser call ZWO's functions by id rather than through `_deviceInfo`, and ZWO answers
a closed id with an error, not a fault. Each binding owes the same guarantee inside itself (#1759, #1760). Pinned by
`DALCameraSdkGateTests`.

A handle found again after a reset or a reopen (`FindAgainAndRestoreAsync`) is a fresh open, so the vendor's own SDK step
(`InitSdkAsync`) runs on it before anything is read or set, as a connect's does; a QHY or ZWO body is otherwise used on a
handle never initialised. A refusal leaves the driver in Error with the handle open for the disconnect to close, and
nothing is set on it meanwhile (the video stream's clean-up runs inside `EnterSdk()` and skips what the shut SDK gate refuses; it does not key on the public Error state, which a failed single-exposure start also leaves on an open camera). Pinned by
`DALCameraRecoveryTests` and `DALCameraVideoTests`.

The device info that handle was found with is published whole (#1598): `DeviceDriverBase` keeps it in a heap cell, and a
connect, a reopen or a reset replaces it by one reference write of a new cell (`PublishDeviceInfo`), never by assigning the
struct in place, so a poller on another thread reads one whole open and never a struct torn between two. `_deviceInfo` is a
protected **ref** property into the published cell (never `ref readonly`, never a copy), because the QHY and Player One
structs mutate themselves (`_handle` at open and close, `_readDirectly` and `_exposureStartTicks` at an exposure start) and a
copy would drop those writes silently. For the same reason `_deviceInfo = x` compiles and writes in place, which is the bug:
publish instead. A method that needs several reads to agree takes `ref var info = ref _deviceInfo;` once. Pinned by
`DALCameraRecoveryPublicationTests` (a stream reopen, a stream reset and the lost-exposure reset, read from another thread at
each point inside the recovery).

The DAL camera's settings are published the same way (#1598): `_settingsHolder` is a reference to a private immutable holder of
`CameraSettings`, read through one `Settings` accessor (`Volatile.Read`; a method that reads more than one field takes one
snapshot first) and replaced by a compare-and-swap in the setters (`UpdateSettings`, the new holder built before the exchange,
no lock) or by one publish on a connect or a readout-mode change. `ReadSensorGeometry` returns the full-frame bin-1 settings
instead of publishing them, and a recovery (`InitCamera(publishSettings: false)`) never publishes them, so a reader during a
reopen or a reset sees the settings the camera had, never the power-on defaults, and a setter that lands during the recovery is
kept (`HighSpeedMode` is restored from the settings published at that point). Pinned by `DALCameraRecoveryPublicationTests`.

### A camera's readout mode decides its geometry

Some bodies read out in more than one mode, by the vendor's own names (`ICameraDriver.ReadoutModes`; TianWen.DAL 4.1's
`ICMOSNativeInterface.ReadoutModes` / `TrySetReadoutMode`). A mode is not a control like gain: it can change the frame,
the photosite and the converter's depth. A QHY294PROC reads out 4212 x 2850 at 4.63 um in "11M MODE" and 8432 x 5648 at
2.315 um in "47M MODE", measured 2026-10-25. So the rules:

- **The camera URI carries the mode (`readoutMode`, `DeviceQueryKey.ReadoutMode`), and the DAL driver sets it on
  connect BEFORE it reads the geometry** (`InitCamera`), so a reconnect or the next night starts in it. A session sets it
  again after its connects (`ConnectTelescopeAsync`), since a dark run or a client may have switched an already connected
  camera. A name the body does not have is logged and the body's own mode kept, so a profile never fails a connect.
- **A camera a run holds keeps its mode.** The node's camera settings ask the hub lease like every actuation (409 naming
  the run), the driver refuses during an exposure or a stream, and the Equipment tab's chooser is disabled while either
  holds. A dark run sets the mode itself, as the lease's holder.
- **A switch on a connected camera reads the geometry again** (`ReadSensorGeometry`) and puts the frame back to the
  whole sensor at bin 1; gain, offset and the cooler stay. It is refused during an exposure or a stream. On QHY a
  switch is `SetQHYCCDReadMode` and a second `InitQHYCCD`, which keeps gain, offset, USB traffic, the white balance and
  the cooler's target.
- **Every frame of a camera with a choice says which** (`ImageMeta.ReadoutMode`, FITS `READOUTM`, N.I.N.A.'s card).
  A single-mode camera writes none.
- **The Equipment tab switches it** (Camera Control pane, from the node's device state) through the node's camera
  settings (`CameraSettingsRequestDto.ReadoutMode`, applied before the bin and the frame), then keeps it on the URI;
  `tianwen darks --readout-mode` sets, verifies and names it (`DarkFrameRunOptions.ReadoutMode`).

- **A calibration frame serves only lights of its mode** (`MasterGroupKey.ReadoutMode`, a hard gate in
  `CalibrationResolver.DimensionCompatible`, for the bake and `tianwen stack` alike): some modes keep the frame's size and
  change what the gain means, so the size alone cannot keep them apart. An unknown mode on either side is a wildcard, as an
  unknown gain is, and a master's slug names its mode only when it has one.

Pinned by `DALCameraReadoutModeTests` and `CalibrationReadoutModeTests`.

### What an ASCOM or Alpaca camera may do without

The ASCOM contract lets a camera do without a gain, an offset, a full well, electrons per ADU, a cooler and its temperatures,
and one with a fast readout has to refuse its readout modes: the driver throws for each. So:

- **What the connect found missing is not asked again** (`AscomCameraDriver`: gain, offset, both temperatures, the cooler, its
  power, the readout modes). The poll asked each of them every two seconds, and each refusal was a warning with its stack trace in
  the log (#1901).
- **It reads as unknown, never as a number**: NaN for a temperature, a full well and electrons per ADU, `short.MinValue` for a gain,
  `int.MinValue` for an offset. A camera whose read fails is unknown too, where it used to stand at gain 0.
- **It never costs the camera its connect or its pictures.** An Alpaca camera without a full well could not be connected, and an
  ASCOM one had no bit depth for want of it, so not one of its pictures was read. `ExposureResolution`, which the contract
  demands, is still asked outright.
- **A gain, an offset and a readout mode can go by names**, as a DSLR's ISO speeds do. The driver then gives a list and no lowest
  and highest value, and what is set is the place in the list. A gain with neither a range nor names is none. The lists are read
  once, at the connect: over COM each name is a call of its own, and a poll asks for all three lists. **ASCOM declares them as an
  `ArrayList`, which comes over COM as an object** with a `Count` and an `Item`, and not as the array a filter wheel's names are
  (`DispatchObject.GetStringArray` reads both). Until 12.0 each of them read as empty, so such a camera had no gain to choose and
  refused every one it was sent. The Session tab takes the names from the listing of the devices, which has a Canon's, else from
  the camera once it is connected (`CameraSettingsForm`).
- **A native camera takes a number for its gain and its offset, where it lists the controls** (`DALCameraDriver.InitCamera`). ZWO,
  QHY, Player One, ToupTek and SVBony cameras said that they took no gain at all, and an offset out of a list they do not have: the
  Preview offered no gain, and the rough focus never raised it.

Pinned by `AscomCameraMembersTests` (a transport that stands in for the driver, `DispatchTransportStandIn`), `AscomListOfNamesTests` (a
COM object), `CameraGainTests` and `OurOwnDriverConnectsToACameraWithoutAFullWellAGainOrAnOffset` (`AlpacaServerRoundTripTests`).

### A focuser's travel: MinStep to MaxStep

A focuser's position lies in `[IFocuserDriver.MinStep, IFocuserDriver.MaxStep]` (#1763). **`MinStep` is the FLOOR of
that range, the lowest absolute position the focuser accepts, not the smallest move it can make** (a move can always be a
single step, and `MaxIncrement` bounds a move from the other side). It defaults to 0, so every focuser that counts from
0, which is every ASCOM and Alpaca one by ASCOM's own definition, is unchanged. A focuser whose counter is legitimately
negative declares its floor: a QHY QFOC keeps a SIGNED counter in non-volatile memory (it read -559 on connect, ran
through zero on a move and kept its value across a full power-down on the 2026-10-22 bench), so `QHYFocuserDriver`
declares -1,000,000, the counter's range mirrored, not the drawtube's travel. A `MaxStep` of 0 or less is no upper
bound, as callers always read it.

**Check or clamp a position with `FocuserTravelExtensions` (`IsWithinTravel`, `ClampToTravel`, `TravelInWords` for a
refusal), never against a literal 0.** Each of the session's autofocus sweep and best-focus move, the backlash
overshoot, the node's focuser move route and a filter change's focus offset did, and so drove a QFOC at -559 to 0 or
refused it. The fake focuser takes its floor from `focuserMinStep` on its URI.

**"No focus position" is `FocuserPositions.None` (`int.MinValue`), never -1** (#1764): -1 is a position a QFOC can be
at. It is the one marker wherever a focus position is an `int` (`ICameraDriver.FocusPosition`, `ImageMeta.FocusPos`,
`CameraExposureState.FocusPosition`, `FocuserReading.Position`): a camera with no focuser, a focuser read that failed, a
camera before its first frame (`CameraExposureState.Unset`, which the session publishes in place of `default`, whose 0 is
a position). A frame writes `FOCUSPOS` for every position and none for the marker, and a file without the card reads
back as it. The wire never carries the number: `FocuserPositions.ForWire` sends null and `FromWire` reads it back
(`OtaCameraStateDto.FocusPosition`, `FocuserDeviceStateDto.Position`, nullable and not `required`, which is why
`NodeWire.Version` went to 4), and a label shows "--" through `LiveSessionActions.FocusPositionLabel`.
`FocusPositionMarkerTests` fails on an `ImageMeta` built with a literal -1 for its focus position.

## Alpaca camera image transfer

`AddAlpaca()` is a **fully functional** device source (camera, telescope, focuser, filter wheel,
switch, cover-calibrator) over the ASCOM Alpaca REST API; wired into CLI / Server / GUI alongside
`AddAscom()`. It is the primary cross-platform path for a headless Linux / Raspberry Pi host, where
the Windows-only native ASCOM COM bridge is unavailable.

**Camera image transfer goes through the binary `application/imagebytes` protocol, NOT the legacy
JSON `imagearray`.** JSON encodes every pixel as a decimal-ASCII integer (an order of magnitude
slower for full frames); ImageBytes sends a 44-byte little-endian `ArrayMetadataV1` header followed
by raw pixels. `AlpacaImageBytes.DecodeChannel` is the pure decoder;
`AlpacaClient.GetImageArrayBytesAsync` negotiates it via `Accept: application/imagebytes,
application/json` and verifies the response `Content-Type`. **Wire-order gotcha:** ImageBytes is laid
out `[Dimension1 = Width(X), Dimension2 = Height(Y)]` row-major, i.e. column-major in image terms, so
the flat index of `(x, y)` is `y + x*Height`; `DecodeChannel` transposes that into `Channel`'s `[y, x]`
layout. `AlpacaCameraDriver` downloads + decodes **once** when the server first reports `imageready`,
populating `ImageData` / `ChannelBuffer`, and `StartExposureAsync` clears them so the next frame
re-downloads. **The HTTP round-trip is validated against a live OmniSim** by
`AlpacaSimulatorTests.Camera_ExposesAndDownloadsViaImageBytes`; the decoder stays separately byte-pinned
by `AlpacaImageBytesTests`.

## Serial probing rules in full (moved from CLAUDE.md, 2026-10-09)

CLAUDE.md keeps one line per rule; this is its serial-probe rule's full text as it stood, moved verbatim (the Bluetooth exclusion is newer than the 2026-09-29 move above).

- **A profile scan never probes a COM port, and a port that will not TAKE bytes is given up, not retried.**
  `DiscoverOnlyDeviceType(type)` runs the serial probe pass only when a source for that type consumes it.
  Serial.Lib bounds every write twice and the close (a Windows Bluetooth SPP port accepts an open and never
  completes a write); only a write the driver never completed raises `ISerialConnection.HasAbandonedIo`, on
  which the pass drops the port for the rest of the discovery; a READ timeout never does (a device at the wrong
  baud completes the write and stays silent). `docs/plans/mount-safety-limits.md`, "Live verification".
  **A Bluetooth port whose far end can never be an instrument is not probed at all** (`SerialProbeExclusion`, from
  Serial.Lib's `SerialPortInfo.Bluetooth`): Windows' incoming port, and a paired headset, phone, computer, keyboard,
  wearable. A pair of headphones took every write and answered none for 31 s of each discovery; an HC-05 on a mount is
  uncategorised and is probed, and a pinned port is verified whatever it is.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Device Management (from CLAUDE.md)

- **One driver per device; a driver's connect is all or nothing** (#806).
- **Every read on an `ISerialConnection` ends at its `ReplyTimeout`** (5 s unless a driver raises it; serial, TCP and UDP
  alike): a device that stops answering fails the read instead of holding the port lock for ever, which wedged a disconnect
  and its node for 14 minutes (an AZ-GTi power-cycled while connected). A reply that waits on motion raises it (the QHY
  serial wheel's arrival, 30 s, awaited beside the callers); never make it infinite.

### Device Secrets (Credential Store) (from CLAUDE.md)

Secrets (API keys) are **not** stored on the device URI or in the profile JSON. `ICredentialStore`
(from `SharpAstro.AppShell` 1.8, not TianWen.Lib) holds them keyed `{deviceId}/{settingKey}` (e.g. `openweathermap/apiKey`);
keyed by **device, not URI**, so the secret survives the URI being replaced on a provider switch /
re-discovery (the bug it fixes: OWM's `?apiKey=` used to be wiped on every re-assign) and is shared
across profiles (enter once).

- **Windows**: AppShell's `WindowsCredentialStore("TianWen")`; the prefix keeps the `TianWen/<key>` vault entries. Credential Manager (Generic credentials) via
  `LibraryImport` (source-gen marshalling, AOT-clean; visible in Control Panel → Credential Manager).
  The `CREDENTIAL` struct keeps string fields as `IntPtr` (hand-marshalled) so it stays blittable.
- **Non-Windows**: AppShell's `FileCredentialStore(<AppData>/Secrets)`; owner-only (`0600`) file per secret, named as `IExternal.GetSafeFileName(key) + ".cred"`, so files written by the earlier TianWen store are still read.
  A libsecret / macOS-Keychain backend can drop in later behind the same interface.
- OS-selected in `AddExternal`, **and the file store on any OS under `TIANWEN_DATA_ROOT`**
  (`TianWenDataRoot.IsOverridden`): a data tree kept apart from the user's (a test's node) must not write the user's
  vault. A node composed without `AddExternal` falls back to the file store under its own data folder. Tests exercise
  `FileCredentialStore` over a temp dir (the Windows vault is not unit-tested; it would write to the real per-user store).

A masked `DeviceSettingDescriptor` (`Mask: true`) routes its edit to the store, never the URI, by ONE rule for the GUI
and the node (`DeviceSettingHelper.Commit`; the GUI through `AppSignalHandler`'s `StringSettingInput.OnCommit`, which
re-fetches weather afterwards, the node through `PUT /api/v1/devices/setting`, socket only, which never answers the
value back). A leftover
`?apiKey=` on a URI is ignored; the driver only reads the store. **Deferred:** a per-profile
override of the shared per-device key (would need an active-profile-id provider at driver-creation
time, since `NewInstanceFromDevice(sp)` has no profile context).
