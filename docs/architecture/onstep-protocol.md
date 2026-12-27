# OnStep / OnStepX: serial and WiFi protocol

Reference for TianWen's native `OnStepMountDriver<TDevice>` (`IMountDriver`), which drives mounts running
OnStep or OnStepX, the open-source telescope controller firmware (OnStepX being the active fork,
`hjd1964/OnStepX`, per the code's own comment), over USB serial or over WiFi / Ethernet. OnStep speaks an
extended Meade LX200 command set, so the driver derives from `MeadeLX200ProtocolMountDriverBase<TDevice>` and
inherits every command it does not override: init (`:GVP#`, `:GVN#`, `:U#`), coordinates, site and time,
alignment (`:GW#`), goto (`:Sr`, `:Sd`, `:MS#`), abort (`:Q#`), sync (`:CM#`) and pulse guiding (`:Mg`). Those
are documented in [`lx200-protocol.md`](lx200-protocol.md); this document covers only what OnStep adds or
overrides. The driver is generic over `TDevice` so `FakeOnStepMountDriver` runs the same code over
`FakeDevice` while production uses `OnStepDevice`. Code: `src/TianWen.Lib/Devices/OnStep/`.

> **Derived from the code, not from firmware.** The driver shipped on 2026-04-15 with no design doc. Its
> wire differences were checked at the time against the OnStepX sources and the OnCue ASCOM driver, but the
> repo quotes neither, and the only real-controller evidence it records is discovery against a Teeseek mount
> (`docs/plans/serial-probe.md`, the cold-start row). So every command, reply and parse below is what the code
> sends and expects. Where it relies on firmware behaviour, the text says what the code **assumes**; those
> assumptions stay unverified until a real controller is exercised through the driver.

## Transports

`OnStepDevice.ConnectSerialDeviceAsync` picks the transport from the URI: a non-empty `host` query key means
TCP; otherwise it defers to `DeviceBase.ConnectSerialDeviceAsync` and the serial `port`.

| | Serial | WiFi / Ethernet |
|---|---|---|
| URI | `Mount://OnStepDevice/<id>?port=COM5#<name>` | `Mount://OnStepDevice/<id>?host=192.168.1.42&tcp=9999#<name>` |
| Endpoint | `port` (`COMx`, `serial:COMx`, `/dev/tty*`) | `host`: an IP literal, or a name resolved by `Dns.GetHostAddressesAsync` (first address). `tcp`: default `OnStepDevice.DefaultTcpPort` = 9999, the ESP32 SmartHand Controller default per the code's comment |
| Rate | 9600 baud; `?baud=` overrides it for the driver, the probe is fixed at 9600 | n/a |
| Line settings | .NET `SerialPort` defaults (8 data bits, no parity, 1 stop bit, no handshake); the code sets none | `NoDelay = true` |
| DTR / RTS | not asserted: neither the probe nor the driver asks for `assertControlLines` | n/a |
| Connect bound | `SerialPort.Open` | 3 s (`TcpSerialConnection.DefaultConnectTimeout`), then `TimeoutException` |
| Encoding | Latin1 on the driver's connection (the base's `_encoding`); ASCII in both probes | same |
| I/O bounds | writes 2 s (`SerialConnection.WriteTimeout`, held by Serial.Lib); reads have no timeout of their own and end on the caller's token (#810) | `ReadTimeout` / `WriteTimeout` = 2000 ms are set on the `NetworkStream`, but the driver reads through `ReadAsync`, which those properties do not bound per the .NET documentation, so reads end on the caller's token here too |

The Equipment tab edits the transport in place through `OnStepDevice.Settings`: `port` shows only while `host`
is empty, `host` always, `tcp` only while `host` is set. Filling in a host flips the mount to TCP on its next
connect; clearing it reverts to the serial port (`OnStepDeviceExposesEditableTransportSettings`).

**`TcpSerialConnection`** (`src/TianWen.Lib/Connections/`) is the reusable half: an `ISerialConnection` over a
TCP byte stream, so the LX200 base runs over WiFi unchanged. TCP has no message boundaries, so it buffers
(256 bytes, grown on demand) and scans for a terminator, or counts bytes for an exact read. `CreateAsync`
connects cooperatively, so no pool thread blocks on the handshake. `DiscardInBuffer` drops the buffered bytes
plus whatever `TcpClient.Available` reports, up to 4 KiB, logging them when verbose. An `IOException`,
`SocketException` or `ObjectDisposedException` on a read or write, and a peer close, set `IsOpen = false` and
return `null` / `false`. A cancelled read is not caught, so it surfaces as the runtime's
`OperationCanceledException` where the serial helpers return `null`. OnStep is its only user;
`OnStepWifiTransportTests` drives the real driver through it against an in-process TCP responder.

## Framing

- **Command:** `:` + body + `#`, built by the base's private `SendAsync` (`GU` goes out as `:GU#`).
- **Terminated reply:** read up to `#` or NUL (the base's `Terminators`), terminator stripped. Used for
  `:GU#`, `:Gm#`, `:GW#` (`AlignmentReplyIsTerminated`: a Meade sends its three bytes bare, and a `#` left in the
  stream made every later reply the previous command's), `:GX42#`, `:GX43#` and the discovery reads.
- **One-byte reply:** exactly one byte, no terminator: `:Te#`, `:Td#`, `:hP#`, `:hR#`, `:hQ#`, and a site-name
  set during discovery. The code assumes a bare `1` or `0`; a trailing `#` would stay in the stream and be
  read as the start of the next reply.
- **No reply read:** `:TQ#`, `:TL#`, `:TS#`, `:TK#`. The code assumes the firmware answers nothing.
- **Cold-start quirk:** the first `:GVP#` after a cold boot may answer a bare `0` with no `#` (INDI's
  `lx200_OnStep.cpp`, as `OnStepQuirkProbeTests` models it). Discovery absorbs it (see **Discovery**); the
  driver's own init `:GVP#` has no such handling, and a bare `0` there would leave the read waiting for a `#`
  until the caller's token ends it.

## The `:GU#` status word

One round trip carries every state the driver reads (`GetStatusAsync`, decoded by the private `OnStepStatus`
struct). The reply is treated as a bag of single-character flags, tested with ordinal, **case-sensitive**
`Contains`, because OnStep uses case for opposite states.

| Letter | The code reads it as | Used by |
|---|---|---|
| `n` | not tracking | `IsTracking` is its ABSENCE: `IsTrackingAsync` |
| `N` | no goto in progress | `IsGotoInProgress` is its ABSENCE: `IsSlewingAsync` |
| `P` | parked | `IsParked`: `AtParkAsync` and both park waits |
| `I` | parking in progress | `IsParking`: decoded, read by nothing |
| `F` | park failed | `IsParkFailed`: both park waits throw |
| `p` | not parked | never tested; "not parked" is the absence of `P` |

Not decoded: the tracking-rate symbols the code's comment lists (`(` lunar, `O` solar, `k` king, none for
sidereal), any pulse-guide or pier-side letter, and whatever else the word carries. The code assumes none of
the five letters above appears in the word with another meaning.

**Tracking and slewing are inferred from letters that are ABSENT.** A reply that is empty, truncated or
garbage therefore decodes as tracking, slewing, not parked and not failed. The only reply `GetStatusAsync`
rejects is none at all (`null`, thrown as `InvalidOperationException`); there is no length or alphabet check
(#810, row 8).

## Commands OnStep adds or overrides

| Command | Reply | Parse | Member | What it replaces in the LX200 base |
|---|---|---|---|---|
| `:GU#` | `#`-terminated flags | letter tests above | `IsTrackingAsync`, `IsSlewingAsync`, `AtParkAsync`, the park waits | `:GW#`'s tracking letter (alignment still uses `:GW#`); `:D#`; a constant "not parked" |
| `:Gm#` | `#`-terminated, one char | `E` to `Normal`, `W` to `ThroughThePole`, anything else (the code's `N`: none, parked or unaligned) to `Unknown` | `GetSideOfPierAsync` | the side derived from the hour angle |
| `:Te#` / `:Td#` | 1 byte | `1` is success, anything else throws | `SetTrackingAsync` | `:AP#` / `:AL#`, which read no reply |
| `:hP#` | 1 byte | `1` accepted, then polls `:GU#` | `ParkAsync` | the same `:hP#`, but no reply read and no wait |
| `:hR#` | 1 byte | `1` accepted, then polls `:GU#` | `UnparkAsync` | nothing: the base throws |
| `:hQ#` | 1 byte | `1` accepted | `SetParkAsync` (`IMountDriver`, `CanSetPark`) | nothing |
| `:TQ#` `:TL#` `:TS#` `:TK#` | none read | | `SetTrackingSpeedAsync`: sidereal, lunar, solar, King | the base sends `:TQ#` for solar and has no King |
| `#` (bare) | none | | first command of a connect | clears a half-sent command a discovery probe of another family left in OnStep's buffer, which would otherwise read `:GVP#` as its tail and swallow it |
| `:GG#`, then `:SGsHH[:MM]#` if it differs, then `:SC` `MM/dd/yy#` and `:SL` `HH:mm:ss#` | 1 byte each: `1` valid, `0` invalid | `1` is success, else throws | `SetUTCDateAsync`, on every connect (a failure is logged, the connect goes on) | the base's `:SL` / `:SG`. The offset is the SITE's civil one at that instant, daylight saving included (`Transform.TryGetUtcOffset` from the mount's `:Gt#` / `:Gg#`), in Meade's sense (hours ADDED to local to give UTC, so Melbourne's summer is `:SG-11#`), sent only when the mount's `:GG#` differs, and before `:SC`, so the local time sent after it means the right UTC; a zone that cannot be resolved, or an offset `:SG` cannot hold (whole hours, :30 and :45 only), keeps the mount's. The local time is UTC minus that offset; `:SC` is followed by Meade's "Updating Planetary Data" lines, which are discarded before `:SL`. The TeeSeek's clock sat 11 hours off, then kept +10 h through Melbourne's summer, its local clock an hour behind the wall's |
| `:Mn#` `:Ms#` `:Me#` `:Mw#` / `:Qn#` `:Qs#` `:Qe#` `:Qw#` | none read | | `MoveAxisAsync` | the base's step-rate jog; a start never sends a `:Q` first (a `:Qw#` just before `:Me#` left the TeeSeek's axis standing), a rate of 0 sends the `:Q`. A move that was let go of before it was out is not sent ([`lx200-protocol.md`](lx200-protocol.md), "Two orders at once") |
| `:RAd.dddddddd#` / `:REd.dddddddd#` | none read | | `MoveAxisAsync` | the axis's rate in degrees a second, exactly as asked (the ASCOM OnStep driver's way); `:R0#` to `:R9#` did not move the TeeSeek's 4.24 |
| `:GXE6#` then `:GX92#` | `#`-terminated number each | `1000000 / :GX92# / :GXE6# / 240`, degrees a second | `AxisRates` top, read once on connect (2 s bound each: a firmware that does not know them never answers, which is not a lost reply) | a fixed 48x sidereal when either is missing. 1.88 deg/s on the TeeSeek |
| `:hC#`, then `:GU#` | none, then flags | polls until `H` (at home), `F` or 240 s | `FindHomeAsync` | nothing: the base has no home. Refused with "is parked" on a parked mount, and so is the node's goto at the pole: nothing unparks a mount by itself. Refused as well while a slew is still ongoing. Tracking is stopped once home |
| `:MS#` refusal | one digit, no `#` and no message | `1` below the horizon limit, `2` above the overhead limit, `3` standby, `4` parked, `5` goto in progress, `6` outside the limits, `7` hardware fault, `8` already moving | the goto's refusal in words | Meade sends the digit then a `#`-terminated message; waiting for it held the port's lock for good and the mount read "busy" until the node restarted |
| `:GW#`, then `:GX42#` / `:GX43#` | `#`-terminated decimal degrees, six places | `double.TryParse` (invariant), else `null`; alt-az (`A`) answers `null` | `GetAxisAngleAsync`, axis 1 / axis 2; the tertiary axis answers `null` with no query | the interface default `null`. See "The axis angle" below |

### `:Sd` and `:St` need their sign

The base sends both unchanged, but OnStepX is stricter than a Meade about them, which is why the base always
signs them. It parses `:Sd` and `:St` with `signPresent = true`
([Goto.command.cpp#L366-L368](https://github.com/hjd1964/OnStepX/blob/65a751825677a03a0b12b15546780b614a206435/src/telescope/mount/goto/Goto.command.cpp#L366-L368),
[Site.command.cpp#L220-L222](https://github.com/hjd1964/OnStepX/blob/65a751825677a03a0b12b15546780b614a206435/src/telescope/mount/site/Site.command.cpp#L220-L222)),
and `Convert::dmsToDouble` refuses a value whose first character is not `+` or `-`, taking exactly six
characters (`sDD*MM`) in low precision
([Convert.cpp#L142-L151](https://github.com/hjd1964/OnStepX/blob/65a751825677a03a0b12b15546780b614a206435/src/lib/convert/Convert.cpp#L142-L151)).
An unsigned value is answered `0`: until the #837 review the driver sent a positive declination and latitude
unsigned, so every goto or sync to a northern target, and a northern site's `:St`, failed on OnStep. `:Sg` is
the exception: OnStepX strips an optional sign and reads three digits in -180 to 360
([Site.command.cpp#L173-L177](https://github.com/hjd1964/OnStepX/blob/65a751825677a03a0b12b15546780b614a206435/src/telescope/mount/site/Site.command.cpp#L173-L177)).
Read from the firmware sources, not yet from a controller.

### The axis angle

`:GX42#` / `:GX43#` are OnStep's "absolute Axis1/Axis2 angle in degrees" (`Command.ino`, its `getEnc` in
`Goto.ino`): the axis's step count plus its index (what syncs and alignment shift), over steps per degree. Not an
encoder, whatever the name: a count of what the motor was told to do. `:GX40#` / `:GX41#` are the same two angles as
`sDDD*MM:SS`. There is no `:GX44#` / `:GX45#` in OnStep 4.x (the handler answers an unknown command, and the bench
TeeSeek's 4.24s timed out on both); the driver once read them as raw counts for the guider, through a
`GetAxisPositionAsync` that was never reachable through `IMountDriver`, and it is gone.

OnStep's frame (`src/lib/Coord.h`, `Globals.h`, `Astro.ino`): a German mount's home is axis 1 = 90 and axis 2 = +90
north, -90 south. On its pier side East axis 1 is the instrument HA in degrees and axis 2 the Dec; on West axis 1 is
HA + 180 and axis 2 is 180 - Dec (north) or -180 - Dec (south), and |axis 2| > 90 is how OnStep tells West. So:

- **Primary** = axis 1 - 90, folded into (-180, 180], on either side: 0 at home, growing with tracking in both
  hemispheres (axis 1 is HA-like; OnStep turns the motor the hemisphere's way itself).
- **Secondary** = axis 2's home less axis 2 (90 - axis 2 north, -90 - axis 2 south). That is the SkyWatcher
  driver's number for the same pose, which in the south is NEGATIVE on OnStep's East: the SkyWatcher driver names
  that half through the pole there, while `GetSideOfPierAsync` reads OnStep's East as Normal. A mechanical angle is
  one number whichever driver reads it; the pier-side names are each driver's own.

Measured on the TeeSeek 11 (4.24s, Melbourne) on 2026-11-02: powered on at home, axis 1 rose 15.2 degrees an hour from
90.0 and axis 2 read -89.99986, while `:GR#` rose with `:GS#` and the hour angle held at 11.975 h for 55 minutes. At
home the tube lies along the polar axis, so RA and Dec cannot see the RA axis turn; and the 12 h is refraction:
OnStep reports the unrefracted place, about 79 arcsec below the pole at 38 degrees altitude, which is HA 12 h. This
is what the meridian limit reads there, and within `MountGoto.PoleToleranceDegrees` of a pole `GetHourAngleAsync`
takes the axis's too, as the SkyWatcher driver always does: axis 1 / 15 on East, (axis 1 - 180) / 15 on West, so 6 h
at home and rising with tracking. Every hour angle names the same pointing there; off the pole it stays the sky's,
sidereal time less `:GR#`. Not yet seen on a mount: the northern sign, and an axis off home
(#1962).

## Park and unpark

1. Send `:hP#` and read one byte. Anything but `1`, no byte included, throws `InvalidOperationException`
   ("OnStep refused park request").
2. The code assumes the ack means "park started", and that `:GU#` then shows `I` and finally `P` or `F`.
3. `WaitForParkStateAsync(parkedExpected: true)` polls `:GU#` every 250 ms (`ParkPollInterval`, slept through
   `ITimeProvider.SleepAsync`, so fake time drives it in tests). `F` throws `InvalidOperationException`; `P`
   logs and returns; past 240 s (`ParkTimeout`, as long as for the way home; 60 s until 12.0, less than a slow mount needs for a quarter
   turn) it throws `TimeoutException` naming the last raw flags. An unpark, which moves nothing, has 60 s (`UnparkTimeout`).
   An abort ends the wait by throwing: a mount whose park was aborted says `p`, "not parked" (`MoveTo.ino`, 4.24), and nothing of a failure, so the driver goes
   by its own record of the abort. It waited out the 240 s before. The way home ends so as well.
4. `UnparkAsync` is the same with `:hR#` and `parkedExpected: false`: it returns at the first reply lacking `P`.
5. `SetParkAsync` sends `:hQ#`, checks for `1`, and does not poll.

`ParkAsync` therefore returns only once the mount reports parked; the base returns straight after sending.
The `F` test runs first in BOTH directions, so the code assumes the firmware clears `F` once an unpark
starts; if it does not, an unpark after a failed park throws.

**During a guide pulse firmware 4.24 refuses a park with `0` and a goto with `8`** (`validateGoto` in `Goto.ino`, which `park()` asks as
well); OnStepX ends the pulse first (`Goto::validate`). The driver itself refuses a goto and a change of the tracking then. So a guider's stop
waits until the mount has carried out its last pulse (`PulseGuideTargetExtensions`): a run that ended in one left the mount tracking, not parked.

**While the mount moves, firmware 4.24 refuses a park with `0`** (`park()` in `Park.ino`), on a goto as on the way to the park; OnStepX refuses it on a goto
(`Park::request`). For `:GU#` the way to the park is a goto: `N` is missing until the mount is there. So a run ends a goto that is under way before it stops
and parks the mount, and one whose park command failed is asked whether it moves before that counts as a refusal (`driver-resilience.md`). `:Te#` and `:Td#`
get a `0` as well, and `:hC#`, which answers nothing, is not taken without a word (`goHome` in `Home.ino`): the driver looks for the missing `N` before it
sends that, since it would wait 240 s for a mount that never sets out.

One trap sits in the base: its `SendAsync` calls `AtParkAsync` before every command unless `CanUnpark` or
`CanSetPark` is true. OnStep's `AtParkAsync` is itself a command, sent under the port lock, so the two
`true` overrides are load-bearing: with both `false`, the first command would wait on the non-reentrant
port lock its own caller holds.

## Identity across transports

One mount keeps one device id over USB and over WiFi, because the id carries a UUID stored in the mount's own
memory, in an LX200 site-name slot. `OnStepDeviceSource.TryGetMountInfo`, shared by the serial and the WiFi
probe and run under the connection lock:

1. `:GVP#`, the product name. A reply trimming to one character or less ends the exchange, which is what makes
   the cold-start `0` a non-match.
2. `:GVN#`, the product number (the firmware version).
3. The four site names, slot 4 down to slot 1: `:GP#`, `:GO#`, `:GN#`, `:GM#`.
   - A name exactly 15 characters long starting `TW@` is a UUID; the first one found wins.
   - A name reading `<AN UNUSED SITE>`, while no UUID has been seen, gets a fresh one: 9 random bytes as
     base64url (12 characters), written as `:S<slot>TW@<12 chars>#`, kept when the one-byte reply is `1`.
   - Any other name is a real site, kept for the fallback id.

The id is `Lx200DeviceId`'s, one shape for serial and WiFi (#2040): `<product>_<uuid>`, each part through `SafeName`
(`_`, `/` and `:` become `-`), and with no UUID `<product>_<port or host>`, which differ by transport (on serial the
port's own key, a USB bridge serial or socket, replaces the COM name where discovery has one). The `:GVN#` number is
never in the id: it rides in `?firmware=`, evidence for matching, so a firmware update keeps the device, and the site
names are out of it, so renaming a site does too. With a stable id, `IDeviceDiscovery.ReconcileUri` adopts whatever transport
discovery found (a new COM port, a serial profile now reached over WiFi) and keeps the stored URI's
non-transport keys (`DeviceDiscoveryExtensionsTests`).

Caveats. The code assumes an unused OnStep slot reads `<AN UNUSED SITE>` (Meade's text) and that a site set
answers one byte; if either is wrong, no UUID is written and the id falls back. The write happens during
DISCOVERY, and usually not by this code: Meade is registered before OnStep in all three hosts and both
probes are `HashTerminated`, so on the shared 9600-baud handle `MeadeDeviceSource.TryGetMountInfo`, a copy of
this method, runs first and writes the same `TW@` UUID before its product regex rejects `On-Step`. The two
copies must stay identical.

## Discovery

**Serial.** `OnStepSerialProbe` runs inside the central `ISerialProbeService`: 9600 baud, ASCII,
`HashTerminated`, `Shared` (one open handle for the 9600-baud group with Meade, QHYCFW3 and QFOC), an 800 ms
budget, one attempt (the service's second pass doubles the budget for a slow cold start), and
`MatchesDeviceHosts = OnStepDevice`. It runs `TryGetMountInfo` and matches when the product name and number
are both present and the name matches `^On[-]?Step`, case-insensitive (the code's comment says OnStepX answers
`On-Step`). It publishes `Mount://OnStepDevice/<id>?port=<port>#<product> (<number>) on <port>`, and
`OnStepDeviceSource.DiscoverAsync` materialises `probeService.ResultsFor("OnStep")`.

The cold-start `0` is absorbed by ORDER, not by code: Meade's `:GVP#` meets it, finds no `#`, times out, and
leaves a clean stream for OnStep's own `:GVP#`; `SerialProbeService`'s post-probe `DiscardInBuffer` catches a
`0` that arrives late (`OnStepQuirkProbeTests`).

**WiFi.** Inside `OnStepDeviceSource.DiscoverAsync`, which runs only after the serial pass because the source
declares `ConsumesSerialProbe`:

1. `ScanTelescopeMdnsAsync` binds UDP 5353 with `ReuseAddress`, joins 224.0.0.251, sends one PTR query for
   `_telescope._tcp.local` (QU bit set) and collects replies for 2 s. If the bind fails it returns nothing.
2. `ParseMdnsResponse` takes the PTR instance name and one A record per packet (the last seen); SRV records
   are not read. Addresses are de-duplicated.
3. `QueryWifiHostAsync` opens a `TcpSerialConnection` to each address on port 9999, always, and runs
   `TryGetMountInfo` with the same regex, the whole exchange bounded at 2 s. A match becomes
   `Mount://OnStepDevice/<id>?host=<ip>&tcp=9999#<product> (<number>) [<instance> @ <ip>]`.

Every failure in the WiFi leg is logged at debug level and swallowed.

## Mapping to `IMountDriver`

Only the members OnStep overrides. The rule from #810 (and `driver-resilience.md`) is that a CONNECTED read
with no valid reply throws a transient exception. `ResilientCall.IsTransient`
(`src/TianWen.Lib/Sequencing/ResilientCall.cs`) accepts I/O, socket, disposed-object, timeout and COM
exceptions but **not `InvalidOperationException`**, so every OnStep throw below except the park timeout gets
no retry, no reconnect and no fault count. **X** marks a violation of #810.

| Member | Wire | Not connected | Connected: reply missing or timed out | Connected: reply does not parse |
|---|---|---|---|---|
| `CanSetPark`, `CanUnpark` | `true`, `true` (base: `false`) | | | |
| `TrackingSpeeds` | sidereal, lunar, solar, King | | | |
| `SetTrackingSpeedAsync` | `:TQ#` `:TL#` `:TS#` `:TK#` | `InvalidOperationException` | no reply is read, so a lost command is invisible | n/a; any other speed throws `ArgumentException` |
| `SetTrackingAsync` | `:GU#` check, then `:Te#` / `:Td#` | `InvalidOperationException` | `InvalidOperationException` (**X**, wrong type) | `InvalidOperationException`, for a `0` refusal and garbage alike |
| `IsTrackingAsync` | `:GU#` | `InvalidOperationException` | `InvalidOperationException` (**X**, wrong type) | `true`, tracking (**X**: hides a tracking stop) |
| `IsSlewingAsync` | `:GU#` | `InvalidOperationException` | `InvalidOperationException` (**X**, wrong type) | `true`, slewing (**X**) |
| `AtParkAsync` | `:GU#` | `InvalidOperationException` | `InvalidOperationException` (**X**, wrong type) | `false`, not parked (**X**) |
| `PointingStateSource` | `Measured` | | | |
| `GetSideOfPierAsync` | `:Gm#` | `Unknown` | `Unknown` (**X**) | `Unknown` (**X**) |
| `ParkAsync` | `:hP#`, then the `:GU#` poll | `InvalidOperationException` | `InvalidOperationException`, for the ack or a poll (**X**, wrong type) | ack: `InvalidOperationException`; poll: keeps polling, then `TimeoutException` at 240 s; an abort: `InvalidOperationException` |
| `UnparkAsync` | `:hR#`, then the `:GU#` poll | `InvalidOperationException` | as `ParkAsync` (**X**, wrong type) | ack: `InvalidOperationException`; poll: returns at once, "unparked" (**X**) |
| `GetAxisAngleAsync` | `:GW#`, `:GX42#` / `:GX43#` | `InvalidOperationException` | `InvalidOperationException` | `null`, no angle (the limit falls back to the hour angle) |
| `SetUTCDateAsync` | `:GG#`, `:Gt#`, `:Gg#`, maybe `:SG`, `:SC`, `:SL`, then the clock read back | `InvalidOperationException` | `InvalidOperationException` | refused: `InvalidOperationException` naming the digit; read back more than a minute out: a warning |
| `CanMoveAxis`, `AxisRates` | none (from the connect's `:GXE6#` / `:GX92#`) | | | primary and secondary only; a quarter of sidereal to the mount's top |
| `MoveAxisAsync` | `:RAd#` / `:REd#`, then `:Mx#`; `:Qx#` to stop | `InvalidOperationException` | a lost reply is recovered with the bare `#` | n/a |
| `CanFindHome`, `FindHomeAsync` | `:hC#`, then the `:GU#` poll for `H` | `InvalidOperationException` | `InvalidOperationException` | `TimeoutException` at 240 s; `F` and an abort throw |
| `SetParkAsync` | `:hQ#` | `InvalidOperationException` | `InvalidOperationException` | refused: `InvalidOperationException` |

"Not connected" departs from #810 too: the `:GU#` reads throw where #810 keeps a neutral value (the base's
helpers return `null` from a closed port, which `GetStatusAsync` throws on, and the base's `SendAsync` throws
on an open port whose driver is not `Connected`). Over WiFi a read that a caller's bound cancels answers `null`
as a serial port does (`TcpSerialConnection`, `TcpSerialConnectionTests`), so a lost reply is recovered the same way
on both transports; only the caller's own token escapes as `OperationCanceledException`.

**Everything else is the LX200 base, unchanged.** Five inherited members behave in ways worth knowing on OnStep:

- `IsPulseGuidingAsync` is the base's local end-of-pulse timer (not virtual); no `:GU#` letter is read for it.
  `StartPulseGuideAsync` asks `IsTrackingAsync` first, so every pulse costs a `:GU#`.
- `GetTrackingSpeedAsync` is the base's `:GT#` band (59.9 to 60.1 Hz sidereal, 57.3 to 58.9 lunar, else
  `None`), so solar and King can be set but never read back as themselves.
- `DestinationSideOfPierAsync` stays hour-angle derived, so the flip decision compares a MEASURED current side
  with a COMPUTED destination.
- `SyncRaDecAsync` sends `:CM#` (nothing sends `:CS#`), refuses when `GetSideOfPierAsync` is `Unknown`, which
  is every `:Gm#` reply but `E` or `W`, and takes any non-empty reply as success.
- `GetAxisPositionAsync` and `GetWormPeriodStepsAsync` keep the interface defaults, `null` and `0`, so the guider's
  periodic-error path is off on OnStep. The class re-declares `IMountDriver` so its `GetAxisAngleAsync` is the
  interface's: a public method on a class that does not list the interface is never called through it.

## The fake

`FakeDevice` with `port=OnStep` builds `FakeOnStepMountDriver` (an empty subclass of
`OnStepMountDriver<FakeDevice>`, so every override runs unchanged) over `FakeOnStepSerialDevice`, which extends
`FakeMeadeLX200SerialDevice` through its `TryHandleExtensionCommand` hook:

- `:GU#` emits only `n` (not tracking), `N` (on no goto, nor to the park or home), `H` (at home) and one of `p` / `I` / `P` / `F`, then `#`.
- While a guide pulse runs, a direction is held, or it is on a goto, to the park or on its way home, it takes no second slew, as firmware 4.24
  (`validateGoto`): `:hP#` answers `0`, `:MS#` `8`, or `5` on its way, and `:hC#` nothing, which also ends a direction that is held (`Command.ino`).
- `:hP#` else answers `1` and enters Parking; a timer on the injected `ITimeProvider` makes it
  Parked 300 ms later, with tracking off, so the 250 ms poll sees at least one `I`. The axes do not move.
- `:hR#` answers `1` and unparks at once; `:hQ#` answers `1` and stores nothing; `:Te#` / `:Td#` answer
  `1`, and `0` on its way, `:Te#` also when parked.
- `:Mx#` is recorded, not modelled (`Moving`), and not taken on its way or parked: the other direction of an axis takes the place of the first, and either
  `:Q` of an axis stops it, as `startGuideAxis1` and `stopGuideAxis1` of 4.24 do. `:Q#` ends that, a goto, a park and the way home, and leaves the tracking
  alone.
- `:TS#` / `:TK#` set the base fake's tenths-of-a-hertz rate to 600 / 601, which the `:GT#` band reads back
  as sidereal.
- `:Gm#` answers `N` while parking or parked, `W` when the Dec axis is past the pole, else `E`.
- `:GX42#` / `:GX43#` answer the LX200 fake's axis angles in OnStep's frame and six-decimal form (HA hours x 15
  for axis 1, home 90; the Dec axis, home +/-90 by hemisphere). Through the pole the fake keeps HA - 12 h where
  OnStep keeps HA + 180 degrees, one turn apart, which the fold removes.
- `:SGsHH[:MM]#` sets what `:GG#` answers, with `1`, and refuses minutes other than :00, :30 and :45 with `0`, as
  OnStep's handler does.
- `:Sd` and `:St` answer `0` to a value without its `+` or `-` (`RequiresExplicitSign`), as OnStepX does. It is
  the one place the OnStep fake is STRICTER than the LX200 fake, and it must stay as strict as the firmware:
  with no controller on the bench, the fake is the only thing standing in for one.

Simpler than real firmware: a park it took never fails (the `Failed` state is unreachable, so the `F` branch and the
60 s timeout have no test), there is no lost-reply knob (#810 asks for one), and `:GVP#`
is the LX200 fake's `Fake LX200 Mount`, so the fake would fail the product regex and is reached only through
`FakeDevice`, never through discovery. `OnStepMountTests` pins connect and alignment, tracking via `:Te#` and
`n`, slewing via the absence of `N`, park `p` to `I` to `P`, unpark, the axis counts and the capabilities, and
the signed `:Sd` bytes of a northern, an equatorial and a southern target with the declination the fake parsed,
the `:St` / `:Sg` bytes of a northern and a southern site, the clock's `:SG` in Melbourne's summer and winter, and
the axis angle at home, after an hour of tracking and synced off home, in both hemispheres.

## Deliberately not replicated, and out of scope

- **No guide-rate control.** `CanSetGuideRates` is `false`, from the base; OnStep's `:Rn#` / `:GX90#` guide
  rates are #542. The jog (`:Mx#` with `:RAd.d#` / `:REd.d#`) is mapped above.
- **No local sync check.** Sync sends `:CM#` and trusts the mount's reply, with no "target too far" test or
  prompt; a park is polled to completion rather than assumed. (A comparison with the OnCue ASCOM driver that
  motivated both lives outside the repo and is not restated here.)
- **The ASCOM OnStep driver is not hidden** when a native mount is found (`NativeDriverBlacklist` leaves mount
  drivers out on purpose), so a machine with it installed can list the mount twice.

## Known issues and open follow-ups

- **#810, reads that invent a value** (the Mapping table): an unvalidated `:GU#` reads garbage as "tracking,
  slewing", which hides the stop `Session.DetectDriverEnforcedStop` exists to see and ends an unpark wait
  early; `:Gm#` returns a neutral value while connected; every missing reply throws
  `InvalidOperationException`, which the session never retries.
- **#542**, the rest: guide rates; an mDNS fallback to an ephemeral port
  when Bonjour or Avahi owns 5353 (today WiFi discovery then silently finds nothing, common on macOS); SRV
  parsing for a non-default port; an "add unseen device" dialog for a WiFi mount that does not advertise
  mDNS (general form: #674); tests for `EquipmentActions.ReconcileAllProfilesAsync`.
- **No periodic-error phase.** OnStep's raw counts would be `:GX42#` / `:GX43#` times `:GXE4#` / `:GXE5#` (steps
  per degree), and its worm period `:GXE7#`; a harmonic drive like the TeeSeek has no worm, so nothing asks yet.
- **A dead TCP link leaves the driver `Connected`.** `TcpSerialConnection` sets `IsOpen = false` on a fault and
  every later read returns `null`, but nothing clears `DeviceDriverBase.Connected`, and `ResilientCall`
  reconnects only when it is clear.
- **Nothing discards a late reply.** A read abandoned on the caller's token leaves its reply in the stream, to
  be read as the answer to the next command.
- **WiFi discovery waits for the serial pass**; splitting them is open in `docs/plans/soft-discovery.md`.
- **Test stub drift:** `OnStepQuirkProbeTests`' stub answers `:GL#` (LX200's local-time query) instead of the
  slot-4 `:GP#` the probe sends; the test passes only because that unanswered read ends on the probe budget.
- **Bench validation is outstanding** for every "the code assumes" above, above all the one-byte replies, the
  `:GU#` alphabet and the unused-site text.
