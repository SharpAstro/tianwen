# Skywatcher motor controller: serial and WiFi protocol

Reference for TianWen's native `SkywatcherMountDriver` (`IMountDriver`), which drives SkyWatcher (Synta)
mounts (EQ6-R, HEQ5, AZ-EQ6, EQ8, Star Adventurer GTi, AZ-GTi and the rest of `SkywatcherMountModel`) by
speaking the motor controller's own axis protocol, the one EQMOD and GSServer speak. Every behaviour lives
in `SkywatcherMountDriverBase<TDevice>`; `SkywatcherMountDriver` adds nothing, and
`FakeSkywatcherMountDriver` subclasses the same base, so tests run the real protocol code against
`FakeSkywatcherSerialDevice`. The pure codec is `SkywatcherProtocol`, the guide-rate set
`SkywatcherGuideRate`, addressing `SkywatcherDevice`, discovery `SkywatcherSerialProbeBase` and
`SkywatcherDeviceSource`, the WiFi transport `SkywatcherUdpConnection`, all under
`src/TianWen.Lib/Devices/Skywatcher/`. There is no ASCOM dependency.

> **Derived from the code and from GSServer**, the reference Synta driver. GSS's own wire output is pinned
> by `SkywatcherGssOracleTests` from transcripts that `tools/GssOracle` recorded
> (`src/TianWen.Lib.Tests/Data/gss-oracle-transcripts.json`; recorded from a stale GSS tree, see the
> "Related" note in [`gss-parity-audit.md`](../plans/gss-parity-audit.md)). **Nothing here is
> bench-validated.** The SkyWatcher bench queue is #635 to #644 plus #658; where the code relies on
> firmware behaviour, the text says what it assumes.

## Transports

**Serial.** `SkywatcherDevice.ConnectSerialDeviceAsync` opens the URI's `port` through
`IExternal.OpenSerialDeviceAsync`, whose `External` implementation keeps one connection per port name
and hands it back while it is open.

| Parameter | Value |
|-----------|-------|
| Baud rate | the URI's `baud`: 9600 (`DEFAULT_LEGACY_BAUD`, a legacy mount on an external serial adapter, and the default) or 115200 (`DEFAULT_USB_BAUD`, a board with integrated USB such as the EQ6-R or AZ-EQ6) |
| Data / parity / stop | 8-N-1, the .NET `SerialPort` defaults, which `SerialConnection` does not change |
| Handshake | none; DTR and RTS are not asserted |
| Encoding | ASCII |
| Write timeout | 2000 ms, at the port and at the task (`SerialConnection.WriteTimeout`, held by Serial.Lib) |
| Read timeout | `ReplyTimeout`, which the driver sets before each exchange on either transport: 500 ms for the first try (`FirstTryReplyTimeout`), since an axis runs on until a lost stop is noticed, and 2 s for each after it (`BoardReplyTimeout`). The default of a connection is 5 s, and three tries last about as long as one did under it. INDI waits 200 ms, ten times, and GSServer 1 s, eleven times. Every read passes it to Serial.Lib, so a silent board fails the read instead of holding it and the port lock. The port's own `ReadTimeout` stays infinite and bounds nothing |

**WiFi.** When `port` parses as an IP address (`IPAddress.TryParse`), the same method returns a
`SkywatcherUdpConnection` to UDP port 11880 (`SkywatcherProtocol.WIFI_PORT`) and ignores `baud`. It
sends one datagram per command and takes one datagram per reply, cut at the first `\r`; the socket is
`Connect`ed to the mount, so only its datagrams are received. A read ends at `ReplyTimeout`, as on serial, so
a lost datagram reads as "no reply". So do a `SocketException` and a cancellation.

**On both transports the read helpers return `null` for no reply, a timeout, a dead port and the caller's
own cancellation alike** (`SerialConnection.TryReadTerminatedRawAsync`, the UDP `catch` blocks). The
driver cannot tell them apart, which is fact 1 of #810.

**A reply that comes too late is told from the next** (`ExchangeAsync`, `GetInStepAsync`). Nothing in a reply names the
command it answers, so one that came after its read had given up was taken for the answer to the next command, and every
reply after it was one behind: where RA stands was read as where Dec does. Each exchange empties the input before it writes,
as GSServer and INDI do. That does not reach a reply that is still on its way, so the driver counts those that are owed
(`_repliesOwed`): the read ran out, or was cancelled.

- **Another command than the last waits until they are sorted out.** The driver asks `:g1`, and throws away what comes before
  the answer: the high-speed ratio is the one thing answered with exactly two digits. (Where `:g1` itself is owed, in a
  connect, it asks `:f1`, with its three.) No wait has to be guessed, so a line slower than the first try is read right,
  though each answer takes two exchanges. What has not come in 2 s is taken to be lost.
- **The same command sent again waits for nothing.** The answer to the try before is as good as its own.
- **A stop (`:K`, `:L`) goes out at once**, and again once the replies are sorted out, since whose answer the first one got
  nobody can tell.
- **What does not begin with `=` or `!`** is noise, or the rest of a reply that was cut short, and is passed over. A bare `=`
  is no answer to a question, which is asked again then.

This takes the replies to come in the order of their commands. A datagram that overtakes another is still taken for the
wrong one.

## Framing

- **Command:** `:` + command letter + axis + optional data + `\r` (`SkywatcherProtocol.BuildCommand`). The
  axis is `1` (RA, primary) or `2` (Dec, secondary). `3` (both) is never sent: a real AZ-GTi (firmware 3.40)
  answers `:F3` with `!0`, unknown command, and GSServer never addresses both axes (#1953).
- **Reply:** `=` + data + `\r` when the board took the command, `!` + code + `\r` when it refused. Read
  `\r`-terminated with the terminator stripped, 128 bytes at most (`MaxTerminatedResponseBytes`).
  `TryParseResponse` accepts only a leading `=` and returns the rest as data.
- **Error codes:** the driver classifies an exchange three ways only (`SkywatcherAck`): accepted (`=`),
  refused (anything else), or no answer (`null`, a timeout, which is a different fact from a refusal).
  Sky-Watcher's [motor controller command set](https://inter-static.skywatcher.com/downloads/skywatcher_motor_controller_command_set.pdf)
  lists the codes: 0 unknown command, 1 command length, 2 motor not stopped, 3 invalid character, 4 not initialised,
  5 driver sleeping, 7 PEC training running, 8 no valid PEC data. `!2` is the one the design turns on: "Motor must be full
  stopped" stands beside `:G`, `:E` and `:S` there, so every path that sends `:G` or `:E` first stops the axis and waits (the
  fake refuses both on a running axis). No code is parsed beyond the first character.
- **Numbers:** a 24-bit value is six uppercase hex digits in **little-endian byte order**
  (`EncodeUInt24` / `DecodeUInt24`: 0x800000 is `000080`). Positions are offset by 0x800000
  (`POSITION_OFFSET`), so home is step 0 and `DecodePosition` spans -0x800000 to 0x7FFFFF. Exceptions:
  the `:f` and `:q` replies are read nibble by nibble in wire order, `:g` is two hex digits, the `:G`
  payload is two decimal digits, `:P` and `:O` one digit. `DecodeUInt24` uses `byte.Parse`, so an `=`
  reply holding a non-hex digit throws `FormatException`; `ParseHexNibble` instead maps one to 0.
- **Motion mode (`:G <func><dir>`, `EncodeMotionMode`):** func 0 high-speed goto, 1 low-speed slew
  (tracking, guiding, `MoveAxisAsync` up to 2x sidereal), 2 low-speed goto, 3 high-speed slew; the speed
  bit inverts between goto and slew (`SkywatcherMotionFunc`). Dir bit 0 = reverse, bit 1 = southern
  hemisphere, set on every `:G` from the site latitude (`IsSouthernHemisphere`; an unset latitude is taken
  as north, with one warning).
- **Step period (`:I`, `ComputeT1Preset`):** T1 = timer frequency x 360 / speed (deg/s) / CPR, multiplied
  by the high-speed ratio when the func is a high-speed one (`IsHighSpeed`). It is no longer than 24 bits hold, which is as
  slow as a board turns. Until 2026-12-26 a longer one lost its upper bits on the way and turned the axis at any rate: the
  thousandth of sidereal that is to hold RA still, below, on a board whose timer is fast for its steps per turn.

## Commands

| Cmd | Axis | Data | Reply, as parsed | Used by |
|-----|------|------|------------------|---------|
| `:e` | 1 | none | 24-bit: byte 0 major, byte 1 minor, byte 2 the mount code (`SkywatcherMountModel`), as GSServer and INDI read it; `VersionString` = `major.minor`, `IntVersion` = `major << 16 \| minor << 8 \| code` (`TryParseFirmwareResponse`). A real AZ-GTi (EQ mode, USB) answers `=0328A5`: firmware 3.40, code 0xA5. The order before 2026-10-31 read that as an EQ3 on firmware 165.40 | `InitDeviceAsync`, both discovery paths |
| `:q` | 1 | `010000` | six flag nibbles in order (`ParseCapabilities`) | `InitDeviceAsync`; kept in `_capabilities`, read nowhere |
| `:a` | 1, 2 | none | counts per revolution; RA forced to 78848 on 80GT/114GT (`OverrideGearRatio`) | `InitDeviceAsync` |
| `:b` | 1 | none | timer frequency, used for both axes | `InitDeviceAsync` |
| `:s` | 1, 2 | none | steps per worm revolution | `InitDeviceAsync`, `GetWormPeriodStepsAsync` |
| `:g` | 1 | none | high-speed ratio, one hex byte (16, 32 or 64); 16 on a board that refuses the question | `InitDeviceAsync`, `GetInStepAsync` |
| `:j` | 1, 2 | none | position, 24-bit minus 0x800000 | every position read, the slew pass |
| `:f` | 1, 2 | none | three nibbles: n0 bit 0 constant-speed (not goto), bit 1 reverse, bit 2 high speed; n1 bit 0 running; n2 bit 0 init done. Tracking = running and constant-speed | `QueryAxisStatusAsync` |
| `:i` | 1 | none | step period, as `:I` set it. In the command set and in GSServer ("last slew speed"); no real board was asked | a guide pulse whose `:I1` was not acknowledged; a rate 0 with no RA move to end |
| `:E` | 1, 2 | position + 0x800000 | `=`; `!2` on a running axis | `SyncRaDecAsync`, `RestorePositionAsync` |
| `:F` | 1, 2 | none | `=` | `InitDeviceAsync` (initialise an axis whose `:f` init bit is clear) |
| `:P` | 1, 2 | one digit, the `SkywatcherGuideRate` index | `=` | `InitDeviceAsync`, the guide-rate setters (ST-4 port rate) |
| `:G` | 1, 2 | `<func><dir>` | `=`; `!2` on a running axis | every motion |
| `:H` | 1, 2 | step count, unsigned and relative (direction from `:G`) | `=` | `SlewAxisToAsync`, the Dec micro-goto |
| `:M` | 1, 2 | break-point steps: 3500 high-speed, 0 low-speed | `=` | same |
| `:I` | 1, 2 | T1 step period | `=` | tracking, `MoveAxisAsync`, pulses |
| `:J` | 1, 2 | none | `=` | start motion |
| `:K` | 1, 2 | none | `=` | decelerating stop; it only STARTS the deceleration |
| `:L` | 1, 2 | none | `=` | instant stop (`AbortSlewAsync`) |
| `:O` | 1 | `1` / `0` | `=` | `CameraSnapAsync` (snap port on / off) |

The driver never sends `:S` (absolute goto target), `:d`, `:D`, `:W` or the advanced `:X` set. Reads go
through `SendAndReceiveAsync`, actions through `SendCommandVerifiedAsync` (below).

## A command that is lost

**Verified** means `SendCommandVerifiedAsync`: up to three attempts, each accepted only on `=`, then
`SkywatcherDriverException`, which names the command and what it means for the mount. Every action goes out that way, as in
GSServer and INDI: a caller is never told that a mount stopped, moves or knows its position where the board did not say so.
Sending one twice is harmless, since each sets something or stops an axis. The rest of the rule:

- **What has an axis move is not repeated blindly** (`SendUntilTakenAsync`): the `:J` of a move and of a goto, and the `:I1` of
  a pulse on a tracking mount. Where the board does not say that it took it, the driver looks whether it did (`:f`, for a goto
  the position too, for the `:I1` the rate by `:i1`), and sends it again only where it did not.
  - *A goto* (`StartGotoAsync`: `:G`, `:H`, `:M`, `:J`): "the motor controller returns to 'Speed Mode' when the motor stops
    automatically", says the command set, so a second `:J` behind one whose reply was lost could find a short goto done and
    run the axis on for good.
  - *A pulse* is timed from the start that was taken. One whose reply is lost would otherwise run on while the driver finds
    out, and then for its whole length.
- **A start that nobody can say anything of is stopped** (`StartAtRateAsync`: `:G`, `:I`, `:J`), and the caller hears that the
  move failed. The mode and the rate are acknowledged before the `:J`, so an axis never runs at those of its last move. A jog
  over tracking that fails goes back to tracking.
- **A goto that is not taken** is thrown by its first pass, and by a park as it is asked for, which some do who do not look
  again. A later pass is logged: the poll that finds the mount short of its target sends the goto again. The first was logged
  too until 2026-12-26, the polls gave up after three, and a mount that had not moved was said to have arrived. **One that
  throws leaves nothing behind**: its target is disarmed, or the next poll would send it after all, and both axes are stopped.
- **A stop that is waited for** (`StopAxisAndWaitAsync`) sends its `:K` best-effort: it looks at the axis, and sends `:K` again
  every fifth look. One that times out is only logged, and the `:G` or `:E` behind it is then refused and thrown.
- **A stop that the board refuses** is no fault where the axis stands (`SendStopAsync`). An abort tells both axes, whatever
  became of the first.
- **A refusal is only logged** for `:P`, the ST-4 port's speed, by which no pulse of the driver goes, and for `:F`, after which
  the init bit is read.
- **A question** is asked up to three times as well, and throws an `IOException` where it is not answered. One that is refused
  (`!`) is answered.

`ResilientCall.IsTransient` does not accept `SkywatcherDriverException` (it derives from `Exception`), so the resilience layer
never sends a command a fourth time. `SkywatcherLinkFaultTests` loses each exchange of every operation in turn,
`SkywatcherLostCommandTests` loses one command for good.

*Until 2026-12-26 only what ends a guide pulse was verified* (finding 3 of [`gss-parity-audit.md`](../plans/gss-parity-audit.md)).
Everything else was sent once and a loss only logged, being held to fail forward. A safety limit whose `:K1` was lost took a
turning mount for one that stood; a jog whose `:G` was lost ran at a sixteenth of its rate; and a sync of a tracking mount,
which a board is to refuse, was taken for done.

## Connect / init sequence

`InitDeviceAsync`, after the transport opens. **It is all or nothing**: where a question is not answered the connect fails and
says which. What a mount can be driven without does not fail it: `:q`, `:s` (the worm period, 0 then), and a refused `:g` (16),
`:P` or `:F`. A lost `:a` or `:b` used to leave a mount connected that would neither slew nor track.

1. `:e1`.
2. `:q1010000`, `:a1`, `:a2`, `:b1`, `:s1`, `:s2`, `:g1`, then `:f1` / `:f2`: an axis still running a GOTO is stopped
   and waited for (`StopAxisAndWaitAsync`) before `:j1`, `:j2`, so a reconnect never reads positions off a moving mount
   or has its next `:G` refused `!2`. The goto is not gone on with: its target is forgotten, and whoever sent it sends it
   again. A connect moves no mount, since it can be the next evening. A tracking or constant-speed axis keeps running (#1955; GSServer's
   `AxesStopValidate` stops both).
3. `:f1`, `:f2` again, read BEFORE any `:F` sets the init bits, against the last known position written down for this
   mount: a board that reads home (an axis not initialised, or both encoders at exactly 0) where the mount last knew itself
   away from home lost its power, and the connect succeeds POSITION LOST (#1954, [Position lost](#position-lost)). What an
   attempt that was then cut short found stands, since its `:F` has wiped the trace.
4. Per axis, `:f`, and `:F1` / `:F2` only where the init bit is clear (GSServer's `InitializeAxes`); an axis the
   handset, the app or an earlier connect initialised is left alone. Then `:P1` and `:P2` with the default rate,
   0.5x sidereal (index 2). The firmware, model and `:q` capabilities are logged once (#1953).
5. Nothing is written to the encoders (a restore after a power loss is the operator's, never the connect's). Home is encoder zero, read as hour angle 6 h at the pole of the site's
   hemisphere (counterweight down), whichever site arrives and whenever. A sync to (LST, +90 or -90) used to run
   here and on every site set; it declared hour angle 0 where the axis stands at 6 h, wrote the RA encoder a
   quarter turn off, and sent every later goto 90 degrees too far (an AZ-GTi in Melbourne, 2026-10-31: 164
   degrees of RA for a target 1.1 h east of the meridian, finishing counterweight-up).

No time is ever sent: `TimeIsSetByUs` is true, `TryGetUTCDateFromMountAsync` answers the `TimeProvider`'s
clock, `SetUTCDateAsync` is a no-op, and LST comes from that clock and the site longitude (0 while unset).

## Position lost

A Synta board keeps its encoders and init bits in RAM: switched off and on, it reads home (step 0 on both axes) with
neither axis initialised, wherever the mount stands, and an unpowered mount does not move by itself. GSServer calls it
`MountLostPower` and drops the link (hibernate resume, upstream #140); this driver connects and ALERTS (#1954):

- **Written down:** the driver writes the encoders' steps, their CPR, whether the mount was moving and the time to
  `Mounts/<deviceId>.last-position.json` in the app data folder (`MountPositionMemory`): at the end of a connect, a goto,
  Home, park and sync, as the link goes, and from the RA and Dec reads, paced (every 5 s while moving, every minute while
  still or tracking, at once on a change between the two). Never while the position is lost. Before each write two `:f`
  ask whether the board is still initialised: one that lost power while connected answers no, and is lost from the
  position last written down, which a write would otherwise overwrite with the home it reads. A jump to exactly 0, 0
  asks at once, past the pacing.
- **Detected:** at connect (step 3 of the sequence), at every write (above), by every poll that asks whether the mount slews
  or tracks (each `:f` carries the init bit, `NoticePowerLossAsync`), and before every move: a goto, Home, park,
  a flip, a held move and tracking each send `:f1` `:f2` first. Not lost: nothing written down, a position written down at
  home, or one in another CPR (another mount).
- **While lost** (`IMountDriver.PositionLoss`, worded once by `MountPositionLoss.Describe`): a goto, Home, park, a flip,
  a held move and tracking throw `InvalidOperationException` naming the restore; stop and tracking off stay allowed.
  `GetAxisAngleAsync` answers null, so the safety limits fall back to the hour angle; `GetSideOfPierAsync` answers the
  half the mount last knew; `AtHomeAsync` answers false. `MountGoto`, the node's Home, park and move-axis routes refuse
  before any job (409), and the device state carries the words (`MountDeviceStateDto.PositionLost`).
- **Restored**, the operator's choice: `RestorePositionAsync(LastKnown)` stops both axes, initialises each with `:F`
  where needed (a board that lost power while connected was never initialised again), writes the last known steps
  with `:E1` / `:E2` and reads them back; `AtHome` keeps the home the encoders read; a sync to a plate solve
  (`SyncRaDecAsync`) restores it too, in the Dec half the mount LAST KNEW, never the counterweight-down guess from the
  home it reads, and writes it as a restore does (stop, `:F`, `:E`, read back): a sync sent no `:F`, so on a board that
  lost power while connected the write-down after it declared the loss again. It asks whether the power is gone before it
  works anything out, since it may be the first to find it. Node route: `POST /api/v1/devices/mount/restore-position`
  (`MountRestorePositionRequestDto`).
- **In a run** (`Session.PositionLoss.cs`): the poll finds it and asks once ("Sync from last known position" / "End the
  run", physical presence); a yes restores and points the current target again, nobody to ask is the unattended
  answer, and a decline ends the run with the loss as `FailureReason`. A lost mount is never read as a limit stop.
  **A restore stands only once a plate solve has SYNCED the mount** (the centring after the repoint; a solve that synced
  confirms it even where the centring then missed its threshold, since the sync is what corrects the last known position).
  With none, tracking stops and the run fails with its reason: no end-of-night flats, and `Finalise` does not park a mount
  whose position is lost or unconfirmed (`ConfirmRestoredPositionAsync`, the owner, 2026-11-02).

## How a slew is done

`BeginSlewRaDecAsync` refuses alt-az and a zero CPR, then chooses the axis solution from
`DestinationSideOfPierAsync` (hour angle >= 0: `Normal`, else `ThroughThePole`). The choice is made **once
per goto** (`_gotoPointingState`) and arms the refinement (`_gotoTargetRa` / `_gotoTargetDec`) before the
first pass. One pass is `SlewToRaDecCoreAsync`:

1. `StopAxisAndWaitAsync` on both axes: `:K`, then `:f` every 25 ms, `:K` again every fifth poll, giving up
   after 3.5 s with a warning and returning as if stopped (the `:G` that follows is refused then).
2. `:j1` and `:j2`, so the delta is never taken from a stale cache (a zero delta skips the axis).
3. `SkyToSteps` for the chosen solution, and `_slewCommandedAtTicks` stamped **before the first write**.
4. Per axis (RA, then Dec), `SlewAxisToAsync`: beyond 640 sidereal-seconds of steps a high-speed goto
   (`:G` func 0, `:M` 3500), else low-speed (func 2, `:M` 0); `:G`, `:H |delta|`, `:M`, `:J`.

**Completion is polled; the protocol has no arrival callback.** `IsSlewingAsync` reads `:f1` and `:f2` and
reports slewing while an axis is running in goto mode, unless that is a guide pulse: one is in flight, and no goto, park
or going home is on its way (below). Then, in order:

- **Start grace.** A goto commanded under 2 s ago (`SlewStartGrace`) and not yet seen running reports
  slewing, because a controller can answer "not running" just after `:J`
  ([`gss-parity-audit.md`](../plans/gss-parity-audit.md) finding 2; bench #640).
- **Refinement.** The target steps encode the hour angle at command time, so a long slew lands late by
  its own duration. With a goto pending, a residual above 30 arcsec re-runs the pass with the same
  solution, up to twice (`MaxGotoRefineAttempts`), one poller at a time ("Two orders at once", below);
  it reports slewing meanwhile (bench #639). **No poll does so before the goto's first pass is out**
  (`FirstGotoPassAsync`): it stop-waits both axes and reads both encoders before the progress flag goes up, and a
  poller in that window found the goto armed and the axes idle and started a pass beside it (an AZ-GTi, 2026-11-02:
  the second `:G1` answered `!2`, then 20 s of unanswered `:H`/`:M`). `SkywatcherGotoStartRaceTests` holds the window
  open on the fake.
- **Arrival.** The target is disarmed and tracking is started, as GSS does after a goto, best-effort. Both are done though
  the caller of that poll gives up on it, since no other poll comes back to it. **Assumed, not
  verified:** the board may also resume sidereal tracking on its own; the fake does (bench #638), and the setter then only
  re-times `:I1`.

`AbortSlewAsync` disarms the refinement first, then sends `:L1` and `:L2`. Nothing of a slew that is still being sent goes out behind them ("Two orders at once", below).

**A sync stops both axes first** (`SyncRaDecAsync`), as GSServer's does, since "motor must be full stopped" for `:E`, and has
the mount track again where it did, also after one that failed. Whether it did is settled by its first look at RA and what is
known of that axis right behind it: the look may be what finds the power gone, which ends a move and the tracking under it. The
steps are worked out from the encoders as they were read
when it was asked, and moved on by what the axes turned until they stood, so it is right however long the stop takes.
**From the command set, not measured:** that a real board refuses the `:E` of a running axis as it does the `:G` (bench #642).

## How tracking and pulse guiding work

**Tracking is the RA axis run as a low-speed slew at sidereal** (`SetTrackingAsync(true)`): `:f1`; an axis
already running constant-speed in the tracking direction gets `:I1` alone (a `:G` would be refused `!2`);
otherwise stop-wait if running, `:G1` (func 1, forward in the north, reverse in the south), `:I1`, `:J1`.
`SetTrackingAsync(false)` sends `:K1`, verified, without waiting for the axis to stand. Only sidereal is native. `IsTrackingAsync` is `:f1`
running and constant-speed, masked while an RA pulse runs on a stopped axis (`_raPulsesOnStoppedAxis`), until something newer has RA.
**The `:I1`-alone path is taken only in the LOW-speed func** (`:f1` nibble 0 bit 2, `AxisStatus.IsHighSpeed`): a
high-speed run reads the same `:I` at the high-speed ratio, so a sidereal period there tracked 16x too fast while
every status said tracking (found 2026-10-20, a held button at the fast slew).

**An RA move on a tracking mount rides on tracking** (`MoveRaOverTrackingAsync`, the owner, 2026-10-20: the
handset's slow speeds behave like guide pulses). The move's rate is ADDED to sidereal, positive along the motor's
forward, so West (the held button's, `MountJog.AxisRateFor`) is faster than tracking in either hemisphere. A combined
rate the tracking way below GSServer's `LowSpeedMargin` (128x, `OverTrackingLowSpeedMarginSidereal`) on an axis
already running low-speed that way gets `:I1` alone, as an RA pulse does; East at exactly 1x creeps at a thousandth
of sidereal, as an East pulse at 1x does: the mount stands still against the ground, so the field drifts at sidereal,
which IS the East move at 1x. One that reverses the axis (East faster than sidereal) or passes the margin
stop-waits and `:G1` `:I1` `:J1`. Rate 0 restores sidereal (`ReturnRaToTrackingAsync`): `:I1` on a low-speed axis the tracking way,
else `:K1`, and RA is started as `SetTrackingAsync(true)` does. The stop goes out before the mount is asked whether it may track:
one that may not, since its power went, or does not say, had RA run on at the rate of the move. A mount NOT tracking moves at the rate as given, and its
stop is `:K`. The held-button speeds come from `MountJog.SiderealMultiples`, which the axis rates take
too, so the node's exact rate check cannot disagree on a double.

**The board says the same of tracking and of either move** (`:f1`: running at a constant speed), so the driver remembers which move it began (`RaMove`). Its stop ends it,
and so do tracking turned on or off while the button is held, an abort, a goto, also where it arrives only then, a flip, a park, going home and the loss of the mount's power. A sync stops both axes,
a move with them, and starts tracking again only where the mount tracked. A lost connection ends no move, as the axis turns on without one; a connect that finds RA standing forgets it.

**A rate 0 with no RA move to end leaves tracking alone.** The node sends one to both axes whichever button is let go of (`DeviceOperations.StopAxesAsync`), so RA gets it after
every move in Dec; it is also the second of two, or that of a button whose move a goto took the place of. An RA axis that turns at sidereal (`:f1`, `:i1`) is not
told, nor one that something else sees to (`_raIsSeenTo`), which turns otherwise or stands for a moment and tracks after that: during a guide pulse or a sync, while tracking
is being turned on, and in the poll that ends a goto. Any other is sent `:K1`, and so is one of which the board does not say how it turns. So is one that still goes by the
button's own command (`_presses`, `StopWhatItStartedAsync`): what ended its move may have failed before the board heard of it, and at the rate of tracking the move looks like
tracking.

**An axis that was told to stop says until it stands what it said before**, that it tracks, where it did: `:K` only starts its deceleration. A new `:I1` does not keep
it going, so RA is started again then, however it reads (`RaIsStopping`: from a `:K1` or `:L1` until an `:f1` says that it stands, or for the 3.5 s that an axis is waited for).

*Until 12.0 such a rate 0 was a `:K1`, so every release of a button in TianWen's own window ended the tracking.* And only a move on a tracking mount was remembered, which a park did
not end: a button that was held as a safety limit parked the mount, and let go of after that, set it tracking again, out of the park. On a mount that did not track,
a second speed was taken for one on a tracking mount, so the release started tracking.

**A guide pulse is two methods** (the repo [`CLAUDE.md`](../../CLAUDE.md), "A guide pulse is TWO
methods"). `StartPulseGuideAsync` returns once the board is COMMANDED; the hold runs in the background
(`RunPulseAsync`), because Synta boards have no "pulse for N ms". The in-flight counter
(`_pulseGuideInFlight`) rises before the first write and falls when the hold ends, so an overlapping RA +
Dec pair (`CanPulseGuideSimultaneously` is true) clears only when both finish. Pulses under 20 ms are
ignored. The rate is `SkywatcherGuideRate`, five firmware indices at most 1.0x, snapped by `Nearest`.

**The mount takes no guide pulse while it slews**: on a goto or a flip, to its park, or home. `StartPulseGuideAsync` throws
`InvalidOperationException` then, as ASCOM has it. Where one of them is pending it takes a poll to find out, since the axes
may have arrived with nobody looking. *Until 12.0 a pulse in Dec stopped the axis on its way.* Each one cost the goto a
correction, and after a few of them it was taken to have arrived, 54 degrees from its target on the fake. One in RA was refused
by the board. GSServer has such a check commented out.

**A goto, park or going home that is given during a pulse ends the pulse**, and slews though the pulse is in flight until its time is up.
*Until 12.0 a poll took the axes for the pulse's all that time:* a goto that was given during a pulse of more than 3 s was
taken to have arrived while it slewed, and stopped 12 degrees from its target. Nor does the pulse say anything to RA any more
(its `:I1`, on a mount that tracks). From the command set, not measured: a board supports no new step period while it slews at
high speed, and INDI's EQMod driver sends none during a goto.

**A pulse does nothing in an axis in which a button is held** (`_raMove`, `GoesByAButton`), whichever of the two came first, and says
nothing of it, since a guider counts a pulse that failed. The finger on the button counts, and letting go of it has the mount
track again. *Until 12.0 a pulse in RA left the axis at the rate of tracking, or at 16 times that under a fast button, and one in
Dec stopped it.* GSServer does not keep the two apart.

**The hold's timer is armed before the caller is told the pulse is commanded** (`PulseHold.RunAsync`, #2330). The
driver used to tell first and sleep second. The caller, released, began its own wait on the same clock, and where
the driver's thread had lost the processor in between, the pulse was held from wherever the clock had got to. On
the machine's clock that is the time a thread waits for a processor. On a clock a test advances it is whatever
the test advanced meanwhile: a calibration's 750 ms Dec pulse ran for several times its length, the star moved
7 px where 1 px was meant, and it left the frame (`GuiderCalibrationOnFakeGuideCameraTests`, once on CI;
reproduced on demand by holding the driver's thread 40 ms in that gap, and gone with the same hold in place once
the order was turned round).

**The end of a hold is the test clock's to answer, not the driver's.** The stop is sent by the code that runs after
the timer, so a thread held up there sends it late. On a real mount that is the delay itself, a few milliseconds, as
with any pulse a computer times. On a pumped clock a 40 ms delay was several pulse lengths, because the caller's own
wait for the pulse (a poll every 50 ms) is something parked and the pump went on for it. The owner's decision
(2026-12-17): the driver and a real guide loop's timing stay as they are, and the tests' clock stands still while a
pulse has a command to send (`clockHeld`, `docs/architecture/session-test-harness.md`, "A guide pulse on a pumped
clock").

| Pulse | Start | Hold, then end |
|-------|-------|----------------|
| RA, mount tracking (a fresh `:f1`) | `:I1` at (1 + f) x sidereal West, (1 - f) x sidereal East; East at 1.0x commands sidereal / 1000 (`EastPulseHaltsTheAxis`) | `:I1` back to sidereal, unless something else has RA by then (above) |
| RA, mount stopped | `:G1`, `:I1` at the combined rate, `:J1` | `:K1` |
| Dec | stop-wait if running, `:G2` func 1 (North forward, South reverse), `:I2` at f x sidereal, `:J2` | `:K2` |
| Dec, `decPulseGoto=true` | steps = duration x rate (zero skips), stop-wait, `:j2`, `:G2` func 2, `:H2`, `:M2 000000`, `:J2` | `:f2` polled every 25 ms until stopped, 3.5 s cap |

All of them are verified ("A command that is lost", above), and the hold is counted from the start that was taken. Where the
command that ends a pulse is lost, the axis runs on until that is noticed, 500 ms: 4 arcsec at half of sidereal. A board that
does not answer `:i1` is taken to have the pulse's rate: a correction that was not made is made after the next frame, and one
made twice costs that frame. What ends a pulse runs in a
`finally` under `CancellationToken.None`, so a cancelled pulse still restores, and so does one whose own rate was not
acknowledged. **It ends what it started though something newer has ended it**, unless the board goes by somebody else's command
for that axis by then (`StopWhatItStartedAsync`, `_goesBy`). What ends a pulse in Dec does so with a command for RA, and may fail
before it comes to Dec, or be given up on. *Until 12.0 Dec turned on at the rate of the pulse then*, and so did RA where the
board had not heard that command. On a mount that tracks the question is whose rate RA has (`EndOfItsRate`, `_raRateOf`): a pulse
may set its own between the `:I1` of tracking that is being turned on and the `:J1` that has RA turn at it. A fault after
"commanded" has no caller,
so it is parked in `_pendingPulseFault` and re-thrown by the next `StartPulseGuideAsync` **and by `IsPulseGuidingAsync`**,
inside the guide frame that caused it; a cancellation is logged, never parked. It reaches the session as a
`GuidingErrorEvent` from `BuiltInGuiderDriver`.

## Pier side and axis angle

**The pier side is the Dec encoder half, a MECHANICAL state that tracking never changes.**
`GetSideOfPierAsync` reads `:j2` fresh: a folded Dec axis angle below 0 is `ThroughThePole`, anything
else `Normal`, home included (`IsThroughThePole`). `PointingStateSource` is `Measured` (`None` in alt-az,
which reports `Unknown`). It changes only when the Dec axis moves (a goto, in practice) or a sync rewrites
it; the meridian-flip invariant in [`CLAUDE.md`](../../CLAUDE.md) rests on that. A goto CHOOSES the half
(above); a sync keeps the half the Dec encoder is in, so a plate-solve sync never moves the model across
the pier. `SetSideOfPierAsync` is GSS's forced flip: the current sky position re-reached through the
other solution in one goto pass (bench #636).

The conversions (`StepsToRa`, `StepsToDec`, `SkyToSteps`): home, step 0, is hour angle 6 h at the pole.
North, HA = 6 + steps / CPR x 24 and Dec = 90 - |fold(steps / CPR x 360)|; south, HA = 6 - steps / CPR x 24
and Dec = -90 + |fold(...)|; through the pole, HA is 12 h less and the Dec axis the same angle negated.
The derivation is in [`mount-safety-limits.md`](../plans/mount-safety-limits.md) ("As ported").

`GetAxisAngleAsync` is the mechanical tier `MountLimits.Evaluate` prefers over the hour angle: one `:j`,
the primary angle folded into (-180, 180] and negated in the south, the secondary the folded Dec angle;
`null` in alt-az or before CPR is known. Contract and consumer: "P1b as built" in the same plan, bench #637.

## Two orders at once

What a mount is told takes several commands, up to a dozen exchanges and the time an axis takes to stand. Meanwhile somebody else lets go of a button, turns tracking
off, aborts, or presses the next button, and a safety limit parks.

**The mount ends up as if each order had been given once the one before it was out.** Six rules see to that:

- **A stop waits for nobody** (`StopAsync`): an abort, tracking turned off, a button let go of. All of it goes out, also where its caller has given up on it.
- **A start takes its turn** (`QueueStart`, `WaitForTurnAsync`): a move, tracking turned on, a goto, a flip, a park, going home, the poll that sends one of these on, and a
  sync, which needs both axes to stand. It queues before its first question to the board, and waits until the starts before it are out. So none meets the commands of
  another, which the board would refuse or take for its own. It waits for the stops as well: one that is lost is sent again, and would end what had started meanwhile. That
  takes a few seconds at most; after ten a start goes out beside the others. A guide pulse waits too, and nobody for it; where it has waited for a slew, it is refused. Of the moves of one axis that wait, the newest goes
  first: the axis does not go through every speed of a button whose speed changes quickly.
- **A start ends what is older with its first command**, not before (`Order.BeginsWith`), and writes down with it what it leaves for later. Until then the board may not
  answer what it asks first, or its caller give up on it, and what it had ended would have nothing in its place: a goto whose client was gone by then stopped the mount, and a
  parked mount was not parked any more.
- **An order looks before each of its commands whether something newer has ended it** (`Order`), with the port in its hand. Orders are numbered, and what stops an axis writes
  its number down before its own first command. So nothing goes out behind it, a start that was lost and is due to be sent again included. A start has the number of its turn
  (`StartTurn`), so it ends nothing that was given while it waited for that.
- **What a start goes by has to hold until its first command.** Between its turn and that it asks the board how the axes turn, and what takes no turn goes on meanwhile: the
  release of a button, or a guide pulse that was past its wait as the start queued. Where one of them sent the axis something behind the look, the start looks again
  (`StartByLookAsync`, `AxisStatus.AsOf`): tracking turned on only set a new rate then, on an axis that had just been told to stop. And its first command ends what is left of
  such a release too, though that is the newer of the two (`TakeRaMove`, `RaReleaseOrder`): what RA goes back to is up to the start from there on. The release went on to start RA
  beside a sync, a goto or a park that had just stopped it, and the board refused these.
- **Who stops an axis for an order that was ended goes by whose command the axis goes by** (`StopWhatItStartedAsync`, `_goesBy`): the end of a guide pulse, and the release of
  a button whose move something newer has ended. That may have failed before it came to the axis, and nobody else would stop it. While it is still at it, nobody can say:
  its command may have got there, and the answer be on its way or lost. So such a stop, and only that, waits until the newer order has come through or is over. A `:K1` behind
  the `:I1` that had an axis go on as tracking left RA standing, and the mount said that it tracked.

| Given | Ends what is older of |
|-------|-----------------------|
| an abort | everything that starts an axis, a guide pulse included |
| tracking turned off | tracking being started (also at the end of a goto or a sync), a move in RA, a guide pulse in RA |
| the stop of a move | that move, and a guide pulse in Dec, or in RA on a mount that does not track |
| a goto, a flip, a park, going home (`TakeBothAxes`) | what was left to go on with: the corrections of a goto, a park, going home, what RA goes back to after a move, and any guide pulse |
| a sync | with its first command what RA goes back to after a move, and guide pulses in either axis |
| tracking turned on | a park on its way and going home (below), what RA goes back to after a move, and a guide pulse in RA on a mount that did not track, whose end would stop RA (that also at the end of a goto) |
| a move of an axis | a goto, a flip, a park on its way and going home (below), the move of that axis before it, and any guide pulse in it |

**A button ends a slew** (`EndSlewAsync`), also where it is only tapped: whoever presses one has taken the mount in hand. Both axes are told to stop, in the turn of the press,
which takes them over for that as the next goto would (`TakeBothAxes`), so nothing goes on with the slew. After a goto or a flip the mount tracks from where it is, as at the end of
any, and as GSServer has it. On its way to its park or home it stands, and is not parked. From its first command on that is seen through, whoever gives up on it. Where the board
does not answer by then, both axes are told to stop again and the press fails, as a goto does that fails. *Until 12.0 the next correction of a goto took the axis back from under the
finger, and the mount ended up at the target all the same. A park and going home ended, and the axis without a button went on to home.*

**Tracking that is turned on ends a park and going home** in the same way, and unparking ends a park that is on its way. A goto goes on when tracking is turned on, since the mount
tracks at its end anyway.

The node refuses a button while a slew of its own is under way, so all this is for Alpaca and the ninaAPI. An OnStep takes no direction while it is on its way, and says nothing of
that (`startGuideAxis1`, firmware 4.24).

A goto, flip, park or going home that was ended throws `InvalidOperationException` ("... was aborted"), since its caller would wait for it and take the mount to be there.
A move, tracking on and a pulse return. A guide pulse that comes while a button is held in its axis does nothing ("How tracking and pulse guiding work", above).

**What an order leaves for later goes with the numbers, under one lock** (`_orders`): the target of a goto that the polls correct, a park on its way, a going home, and what RA
goes back to after a move. One that was ended does not write these down any more (`NoteDown`), or it would take them from its successor.

*Until 12.0 only a move that waited for a poll looked whether it had been stopped, and only once.* The rest of a jog went out behind the release of its button, and the axis
ran on with nobody holding one. Tracking turned on and off again was on, and a sync that was aborted had the mount track after the abort. An abort waited up to ten
seconds for a slew that was being sent, and stopped it a second time. A mount that was going home took the axis back from under the finger.
`SkywatcherOrderTests` gives each of 16 orders before each exchange of an older one, and compares the mount with one that was given the two one after the other. The older
ones are those of `OlderOrders`, some with a command of theirs lost; a poll, going home and a guide pulse as the older one have tests of their own, against what can end them.
And it has the caller of a start give up on it while it waits, and at each of the questions that the start asks first: the mount is as if that had never been given.
In all of these the two go on in one way from where the newer one is given. `WhoeverHasThePortNextTheyEndUpAsOneAfterTheOther` has them take turns at the port instead, in every way
that has up to three, for the pairs that this matters to. `WhatIsGivenBeforeTheAnswerIsThereComesOutTheSame` gives the newer one while a command of the older one is out and not
answered yet, or its answer is lost, or it never gets to the board. `AButtonEndsASlew` presses or taps a button at each step of a goto, a park and a going home. And
`AStartThatHasWaitedEndsNothingNewer` has a third one given while the second still waits for its turn.

## Park / home

`ParkAsync` disarms the refinement, and has its turn until both gotos are out ("Two orders at once", above), so no poll ends anything beside it. It
stop-waits both axes, reads both positions (`:j1`, `:j2`), so a park given again counts from where the axes got to, and
sends each to step 0 with `SlewAxisToAsync`. It throws `SkywatcherDriverException` at the first of `:G`, `:H`, `:M` or `:J`
that the board does not take ("A command that is lost", above), stops both axes as a goto does that fails, and leaves the
mount not parked. *Until 12.0 RA went home alone where Dec did not take its start*, while the log said of a mount at its
safety limit that it was stopped and did not park.
A mount that stands there already is parked at once.

**It returns with both gotos under way, and the mount is parked once it stands there.** Until then it slews and is not
parked, as ASCOM has it. Nothing on the wire says that a goto has ended, so a poll finds that, as it does for a goto to the
sky: `IsSlewingAsync`, which `AtParkAsync` asks of a mount on its way (`ParkProgress`). The poll that finds both axes at the
end of their gotos stops them, reads them, and slews what is left (`GoOnToParkAsync`). There is something left on a board
that tracks on from the end of a goto (#638), and where an axis was stopped half way, by tracking switched off or by the end
of a guide pulse. A short way, up to 2 s, is waited for within that poll: by the next one, 5 s later for the limit watcher,
such a board would have left again. After three slews (`MaxSlewsHome`) the mount is not parked, which the log says. It says
that it is parked before it says that it no longer slews.

**What ends a park:** any other move, one that is done too; an abort, a lost position and a new connection while it is on
its way (a connect stops a goto it finds running). Both axes stop then, also where only one is moved ("Two orders at once",
above). The release of a button that was held as the park began does not: its `:K1` stops RA half way, and the next poll
slews what is left. `UnparkAsync` sends a parked mount nothing, and stops one that is on its way. `AtParkAsync` of a parked mount reads both
encoders, so one that its handset has moved is not parked. `AtHomeAsync` compares the cached steps with 0, and
`CanSetPark` is false.

**A move waits out the poll that is going on with a park**: that poll has its turn over its stop, its slew and its short wait,
and its next stop would undo a jog or the tracking that had just been accepted. Where somebody waits (`IsWaitedFor`), it does
not slew the mount again, and leaves the rest of the way to the next poll. A move that was ended meanwhile by a park that is
newer is not sent, and leaves that park alone.

**Going home has a turn for each of its slews**, and none while the mount is on its way, which can take minutes. What ends a park ends it too, and it says so by throwing. It
looks before each slew, since a mount that an abort stopped on its way reads as one whose slew is over. `IsSlewingAsync` says that the mount slews until it is over (`_goingHome`), also
where both axes stand between two of its slews. Where it fails, or its caller gives up on it, both axes are told to stop: nobody else knows of that slew. That has a turn, too, since
something newer may be setting out by then, which ends the slew as well. A mount whose power went on its way reads home, so it asks the board for that before it says that it is there.

*Until 12.0 it said "parked" as both gotos set out, up to a minute early.* A run let go of the mount on that word, and its
driver had last seen it on its way. The next evening it read home, which is how a board looks that lost its power, so the run
asked where the mount points, or ended with nobody there. A board that tracks on turned away from its park position all day,
since nobody looked any more. `SkywatcherParkTests` and `ParkAtTheEndOfARunTests` hold both.

## Mapping to `IMountDriver`

The last column is what the member does when CONNECTED and the reply is missing, late or unparseable.
A read of a mount that is NOT connected keeps the cached or neutral value; an action on a closed port, or one whose
write fails, throws `InvalidOperationException`, which `ResilientCall.IsTransient` does not accept. Where the connection is
gone every one of them throws an `IOException`, and a connect opens the mount again
([`driver-resilience.md`](driver-resilience.md#a-connection-that-is-gone)).

| Member | Wire | Connected, no valid reply |
|--------|------|---------------------------|
| `IsSlewingAsync` | `:f1`, `:f2`; may send a refinement pass and the tracking start | throws `IOException` (#1956): `QueryAxisStatusAsync` faults a connected axis whose `:f` gives no valid reply, as GSServer's `SlewFault` does. It used to answer "stopped, not tracking", which ended a slew-wait mid-slew |
| `IsTrackingAsync` | `:f1` | throws `IOException`, as above. It used to answer `false`, and an RA pulse then took the stopped-axis branch and its verified `:K1` stopped tracking |
| `SetTrackingAsync(true)` | `:f1`, then `:I1`, or `:G1` `:I1` `:J1` | a lost `:f1` throws `IOException`; a command not taken `SkywatcherDriverException`, and RA stands |
| `SetTrackingAsync(false)`, `AbortSlewAsync` | `:K1`; `:L1` `:L2` | `SkywatcherDriverException`: the axis may still run |
| `SyncRaDecAsync` | `:f1`, `:j1` `:j2`, stop-waits, `:j1` `:j2`, `:E1` `:E2`, then as `SetTrackingAsync(true)` where it tracked; of a mount that lost its position as `RestorePositionAsync` | throws: `IOException` for a question, `SkywatcherDriverException` for an `:E`; it tracks on. It used to send `:E` alone, to a running axis, and update the cache as though it took |
| `CameraSnapAsync` | `:O1` `1`, then `0`, also when cancelled | `SkywatcherDriverException` |
| guide-rate setters | `:P1` (`:P2` for Dec) | `SkywatcherDriverException`; a refusal is logged |
| `GetRightAscensionAsync`, `GetDeclinationAsync`, `GetTargetRightAscensionAsync`, `GetTargetDeclinationAsync`, `GetHourAngleAsync` | `:j1` / `:j2` (the target getters read the current position) | throws `IOException` (`ReadStepsAsync`, since 12.0). They answered with the steps of the last good read, converted at the current LST, so a stale RA drifted, and a goto was counted from them. A non-hex `=` reply throws `FormatException`, not transient |
| `GetAxisPositionAsync` | `:j` | throws `IOException`, as above. `null` is "no encoder data", for a mount that is not connected |
| `GetAxisAngleAsync` | `:j` | throws `IOException`, as above; `null` stays the answer of an alt-az mount, one with CPR 0 and one that lost its position. It was `null` here too, so the limit fell back to the hour angle |
| `GetSideOfPierAsync` | `:j2` | throws `IOException`, as above. It read `PointingState.Normal`, a definite and MEASURED answer that the flip decision and the verified-pointing latch trust |
| `SetSideOfPierAsync` | `:j2`, `:j1`, `:j2`, one goto pass | throws `IOException`, as above |
| `BeginSlewRaDecAsync`, `ParkAsync`, `MoveAxisAsync` | stop-waits, `:j`, `:G` `:H` `:M` `:J`; `MoveAxisAsync` `:G` `:I` `:J` (rate 0: `:K`, for RA with no move to end after `:f1` `:i1`; an RA move on a tracking mount `:I1` alone or the same, its rate 0 a verified `:I1`, above) | a lost `:f` or `:j` throws `IOException`, a command not taken `SkywatcherDriverException`; the goto is over then, and both axes are stopped |
| `StartPulseGuideAsync` | as tabled above; with a goto, park or going home pending what `IsSlewingAsync` sends, first | `InvalidOperationException` while the mount slews; a command not taken throws `SkywatcherDriverException`; a lost `:f1` throws `IOException` |
| `IsPulseGuidingAsync` | none | the in-flight counter; re-throws a parked fault |
| `AtParkAsync` | of a mount on its way to its park what `IsSlewingAsync` sends, the rest of the way included; of a parked one `:j1`, `:j2`; else none | on its way or parked: throws `IOException` for no answer; else the driver's own state |
| `DestinationSideOfPierAsync`, `GetSiderealTimeAsync`, `GetWormPeriodStepsAsync`, guide-rate getters, site, time, `AtHomeAsync` | none | host clock and cached values; `GetWormPeriodStepsAsync` is 0 when `:s` went unanswered at connect |
| `Get/SetRightAscensionRateAsync`, `Get/SetDeclinationRateAsync` | none | getters 0; setters throw `InvalidOperationException` |

`TrackingSpeeds` lists Sidereal, Lunar and Solar, but `SetTrackingSpeedAsync` throws `ArgumentException`
for anything but Sidereal and `GetTrackingSpeedAsync` always answers Sidereal. In alt-az (`?alignment=AltAz`,
report-only, [`altaz-mount-support.md`](../plans/altaz-mount-support.md)) an RA/Dec slew, starting
tracking, a sync and `SetSideOfPierAsync` throw `NotSupportedException`.

## Discovery

**Serial:** two `ISerialProbe`s with one handshake (`SkywatcherSerialProbeBase`): `SkywatcherSerialProbeUsb`
at 115200 and `SkywatcherSerialProbeLegacy` at 9600, `Shared`, `CarriageReturnTerminated`, a 300 ms budget
and one attempt. Each writes `:e1` and matches any reply `TryParseFirmwareResponse` accepts, then publishes
`Mount://SkywatcherDevice/Skywatcher_<model>_<port>?port=<port>&baud=<baud>&firmware=<fw>#Skywatcher <model> (FW <fw>)`
(firmware is evidence in the query, never in the id, #2040; over WiFi `Skywatcher_<model>_<host>`).
`SerialProbeService` runs the 9600 group before the 115200 one (`BaudSortOrder`), on its own connection
with synchronous reads. **WiFi:** `SkywatcherDeviceSource.DiscoverWiFiAsync` broadcasts `:e1\r` to
255.255.255.255:11880 and collects replies for 2 s; each responder becomes a device whose `port` is its IP
address. `AddSkywatcher()` registers the source (which `ConsumesSerialProbe`) and both probes. The Synta
handshake names the model and the firmware and nothing else, so the port (or IP address) is the identity, and on
serial discovery swaps the COM name for the port's own key where it has one (the USB bridge's serial, else its socket;
docs/architecture/device-architecture.md, "Step 3").

## The fake

`FakeDevice` builds `FakeSkywatcherMountDriver` over a fresh `FakeSkywatcherSerialDevice` for a fake mount
URI with `port=SkyWatcher` (`SessionTestHelper` `mountPort: "SkyWatcher"`). The serial fake:

- answers as an EQ6 (model 0x00), firmware 3.39, CPR 9,024,000 on both axes, timer 1,500,000, high-speed
  ratio 16, worm 50,133 steps, `:q` `060000`; also `:S`, `:d`, `:D` and `:W`, which GSS sends and the
  driver does not. An unknown letter fails the WRITE, which the driver turns into `InvalidOperationException`;
- integrates motion on a 50 ms timer and again at the head of every command, so a sub-tick pulse still
  moves; gotos run at 3 deg/s; an RA goto that arrives **resumes sidereal tracking** in the direction of
  the `:G` hemisphere bit (the assumption in bench #638), a Dec goto stops;
- refuses `:G` and `:E` on a running axis with `!2`, so every test enforces stop-then-`:G` and stop-then-`:E`;
- delays "running" after `:J` by `slewStartLatencyMs` (the grace test);
- takes `InjectCommandFault(cmd, axis, occurrences, response, skipFirstMatches)`: the next matching
  commands answer `response`, or nothing when it is `null`, and do not reach the state machine. With
  `null` it is the per-command lost-reply knob #810 asks for; note an empty buffer reads `null` at once,
  where hardware would wait on the transport. `IsUnplugged` takes the mount away under its driver, until the next connect;
- records the last 4096 commands (`CommandLogSnapshot`) for wire assertions;
- persists per `FakeDevice` instance and clock, so a reconnect finds the same board (a goto still running, #1955), and
  `PowerCycle()` cuts its power as a plug pulled: motors stop, encoders read home, init bits clear (#1954). Only a board
  connected to before in this process recalls a last known position (`OpenedBefore`): a fresh one is a mount just
  switched on at home, in a test or a demo, whatever an earlier process wrote down.

`FakeSkywatcherMountDriver` leaves the wire untouched. Its believed pointing is the base driver's; the TRUE
pointing the fake camera renders (`GetTruePointingNativeAsync`) adds polar misalignment and the disturbance
terms of [`fake-disturbance-model.md`](fake-disturbance-model.md), and it overrides `SyncRaDecAsync` and
`BeginSlewRaDecAsync` only to re-anchor that model. Because the fake executes whatever step targets it is
given and reports the driver's own model back, it cannot catch an error in the axis convention itself.
Tests: `SkywatcherProtocolTests`, `SkywatcherAxisStatusTests`, `SkywatcherParkTests`, `SkywatcherPositionLossTests` (and
`SessionPositionLossTests`, `NodeMountPositionLossTests`), `SkywatcherGssOracleTests`, `SkywatcherPulseRestoreTests`,
`SkywatcherGuideRateTests`, `SkywatcherSerialProbeTests`, `FakeSkywatcherMountDriverTests`.

`SkywatcherLinkFaultTests` runs the operations that change what the mount does or knows with the link failing at every
exchange in turn (`LossySkywatcherLink`: the command lost, its reply lost or late, or the power cut before it), and asks that
each is done all the same, and with the power cut that somebody hears of it; a guide pulse is judged by how far its axis
travelled. It runs them over a line slower than the first try, too. It finds the
commands by watching a run without faults, so one added to a sequence is tested from that day on. Without a row of their
own: the status reads, `UnparkAsync` (sends a parked mount nothing), disconnect, `SetTrackingSpeedAsync` (tracking on), the RA guide
rate setter (the Dec one sends its `:P1` and then `:P2`), and a restore to `AtHome` (the commands of `LastKnown`).
`SkywatcherLostCommandTests` loses a command for good, and `SkywatcherUdpTransportTests` has an answer come late over a real
socket.

## Known issues

- **Nothing pairs a reply with its command.** Over UDP, one that another overtakes, or that comes more than 2 s late, is taken
  for the next command's answer.
- **Two stop-waits time out silently**: `StopAxisAndWaitAsync` and the Dec micro-goto wait log after 3.5 s
  and return as though stopped (left deliberately, finding 3 of the audit). Behind the first a board refuses what comes
  next, and that is thrown.
- **`CanSetSideOfPier` is false although `SetSideOfPierAsync` is implemented**, so a caller that honours
  the capability never uses it (#636).
- **Home** (`FindHomeAsync`, equatorial only) is the power-on position, step 0: a Synta board has no home sensor. It stops
  both axes, reads the encoders, slews both to 0 and waits for the slew to end, up to three passes (a board that resumes
  tracking after a goto has moved RA off 0 by then), and returns only with both reading 0; a goto to the site's pole is
  this move.
- **A park that got there while its connection was gone** comes back as a lost position: it reads home and was last seen
  elsewhere, which is how a board looks that lost its power and was initialised by its handset. The driver cannot tell the two
  apart, and asks.
- **Axis convention:** step 0 is hour angle 6 h at the pole, counterweight down. The pole sync that declared hour angle 0
  there was wrong and is gone (an AZ-GTi in Melbourne, 2026-10-31, turned 90 degrees too far after it). The east and west
  gotos that would verify the axis-solution choice on hardware are still #635's to run.
- **Parsed and unused:** `_capabilities` (`:q`) and `_supportsAdvancedCommands`; the `:X` set, pPEC and
  home sensors were not audited ([`gss-parity-audit.md`](../plans/gss-parity-audit.md), "Not audited").
- **24-bit wrap:** a position crossing +/-0x800000 decodes as a jump of 16,777,216 steps, as in GSS; the
  safety limits are what keep an axis away from it (the audit's verdict on GSServer's own rollover
  commit, `6e6dba9`).
- **The device id embeds the firmware version**, so a firmware update gives the mount a new id; and
  `NativeDriverBlacklist` has no Synta entry, so an EQMOD or GSS ASCOM driver for the same mount stays
  listed beside the native one.
