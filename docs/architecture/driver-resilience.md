# Driver Resilience

Architecture reference for the driver-reconnect + retry layer shipped on branch
`driver-resilience` as PRs B1-B6. Designed in
[`driver-resilience.md`](../plans/driver-resilience.md).

**Goal:** a single USB bump, COM glitch, or TCP drop must not end the session.
Previously, every driver call in the imaging hot path was a naked `await`; the
first exception bubbled to `Session.RunAsync`'s outer catch, `SessionPhase.Failed`
was set, and finalise ran. Now transient faults retry silently, a device whose
connection is gone is opened again, and only a truly dead device escalates to a clean
session exit.

## Top-level session workflow

```mermaid
flowchart TD
    Start([RunAsync]) --> Init[InitialisationAsync]
    Init --> WaitDusk[WaitUntilTenMinutesBeforeAmateurAstroTwilightEnds]
    WaitDusk --> Cool[CoolCamerasToSetpointAsync]
    Cool --> Rough[InitialRoughFocusAsync<br/>slew to zenith, count stars]
    Rough --> AF[AutoFocusAllTelescopesAsync<br/>V-curve + hyperbola fit]
    AF --> Calib[CalibrateGuiderAsync]
    Calib --> Obs[ObservationLoopAsync]

    Obs --> Slew[BeginSlewToTargetAsync<br/>NonIdempotent]
    Slew -->|TargetBelowHorizon + rising| Wait1[Wait for rise]
    Wait1 --> Slew
    Slew -->|SlewNotPossible| Spare{Spare target?}
    Spare -->|yes| Slew
    Spare -->|no| Advance[AdvanceObservation]
    Slew -->|Slewing| WaitSlew[WaitWhileSlewingAsync<br/>IdempotentRead]
    WaitSlew --> Center[CenterOnTarget: plate-solve + sync + reslew]
    Center --> Scout[RunObstructionScoutAsync ✦<br/>scout + nudge + clear-time]
    Scout -->|Proceed| Guide[StartGuidingLoop<br/>NonIdempotent]
    Scout -->|Advance| Advance
    Guide --> Imaging[ImagingLoopAsync<br/>expose, dither, check conditions,<br/>meridian flip if needed]

    Imaging -->|AdvanceToNextObservation| Advance
    Imaging -->|RepeatCurrentObservation| Slew
    Imaging -->|BreakObservationLoop| Finalize
    Imaging -->|DeviceUnrecoverable ✱| Finalize

    Advance -->|more obs| Slew
    Advance -->|done| Finalize

    Finalize[Finalise: warm cameras,<br/>disconnect guider] --> End([Session Complete / Failed])

    classDef new fill:#ffe4b5,stroke:#b8860b;
    class Imaging new;
```

✱ = new escalation exit added by PR-B4. All driver calls along the highlighted
arrows are wrapped via `ResilientInvokeAsync`.

✦ = predictive FOV obstruction probe added on branch `fov-obstruction-detection`.
Detail in [`fov-obstruction.md`](fov-obstruction.md).

## ResilientCall.InvokeAsync

The wrapper every hot-path driver call goes through. For a run it has a device opened again
whose connection is gone (`Session.OpenAgainAsync`, [below](#a-connection-that-is-gone)) before every
attempt, retries idempotent ops with exponential backoff, rethrows immediately on
caller cancellation or non-transient exceptions.

```mermaid
stateDiagram-v2
    [*] --> OpenAgain
    OpenAgain --> RunOp: the device is there, or is still gone (the call then fails)
    OpenAgain --> NotToBeUsed: it is back and not as it was

    RunOp --> Return: op returns
    RunOp --> Cancelled: OperationCanceledException (caller ct)
    RunOp --> NonTransient: ArgumentException / InvalidOp / NotSupported / ...
    RunOp --> Transient: IOException / SocketException / ObjectDisposed /<br/>TimeoutException / COMException / HttpRequestException /<br/>AlpacaException(driver failed) / AggregateException(all transient),<br/>or anything while the connection is gone

    Return --> [*]
    Cancelled --> [*]: rethrow
    NonTransient --> [*]: rethrow
    NotToBeUsed --> [*]: throw, the call is not made

    Transient --> CheckRetry
    CheckRetry --> Exhausted: attempt ≥ MaxAttempts
    CheckRetry --> NonIdem: !IsIdempotent
    CheckRetry --> Backoff: retry allowed

    Exhausted --> [*]: rethrow last
    NonIdem --> [*]: rethrow

    Backoff --> OpenAgain: sleep(InitialBackoff · mul^attempt)
```

### Presets

| Preset | Attempts | Backoff | Use case |
|--------|---------:|---------|----------|
| `IdempotentRead` | 3 | 250 ms × 3.0 | A run's status and position reads, its wait for a slew; and those of everybody else, through `driver.ReadStatusAsync(driver.XAsync, ct)`: a job of the node, a preview, the limit watcher, a device helper |
| `PolledRead` | 1 | none | One ask of a loop that asks again within the second whatever the answer: a picture that is waited for (`TryGetImageAsync`) |
| `NonIdempotentAction` | 1 | none | Slew issue, exposure start, dither, guider start (retry would double-issue) |
| `AbsoluteMove` | 2 | 500 ms × 1.0 | Focuser / filter-wheel moves: target is an absolute coordinate, retry lands on the same position |

**Only a run connects a device again.** It holds the device's lease, so nobody else can have disconnected it on purpose. For
everybody else a disconnect may be one somebody asked for, and a device connected anew has lost what the caller had set on it.
So nobody else hands `openAgain` in: a driver found not connected between two attempts throws its last failure, and one whose
connection is gone is not asked a second time.

### Transient exception filter

Conservative by design. False positives (treating a config error as transient)
just log noise and spin through `MaxAttempts`; false negatives (not retrying a
cable bump) defeat the whole helper.

- `IOException`: serial / TCP / pipe
- `SocketException`: TCP disconnect
- `ObjectDisposedException`: driver transport recreated its handle
- `TimeoutException` / `TaskCanceledException` wrapping `TimeoutException`; driver's own timeout, not ours
- `COMException`: ASCOM hub disconnects surface here via `AscomDeviceDriverBase.SafeTask`
- `HttpRequestException`: an Alpaca server that cannot be reached, or broke off
- `AlpacaException` with a number of 0x4FF or more: the Alpaca driver itself failed. The numbers below are refusals of the
  contract (not implemented, invalid value, parked), which it would give again
- `AggregateException` where every inner is transient

Anything else rethrows immediately.

**A read the device did not answer must THROW, never return a value.** Every layer in this document
reacts to an exception, so a driver that turns a missing or unparseable reply into `false`,
`int.MinValue` or `NaN` hands all of them a value. For a poll that decides something is FINISHED
that is the wrong answer rather than no answer: the Gemini focuser's `:01#` read "not moving" on a
lost reply, so a compensated move-wait stopped polling while the focuser travelled on (#781). Not
connected is a different case and keeps its neutral value; connected with no valid reply is an
`IOException`, which the filter above already treats as transient.

### What counts as an answer, by driver family

The hard part is a member the device does not have: it fails as a lost reply does, and must not fault every poll. Each family
finds that out once, when it connects.

**ASCOM** (`AscomDeviceDriverBase.ReadOrFaultAsync`, `Answers`). Until 12.0 every read went through `SafeGet`, which answered any
failure with a value: a focuser that did not answer read "not moving", a mount "not slewing", "not parked" and "not tracking".

- **A member the ASCOM contract makes mandatory faults** while the device is connected: the mount's `AtHome`, `AtPark`, `Tracking`,
  `TrackingRate`, position, rates and `SiderealTime`; the focuser's `IsMoving`, and `Position` of an absolute one; the filter wheel's
  `Position`; the cover's two states; the camera's `ImageReady` and `CameraState`.
- **A member behind a capability is asked for where the driver has it** (`CanGetCoolerPower`, `CanPulseGuide`, `TempCompAvailable`), and faults there.
- **An optional member is asked for once, at connect** (`Answers`): the mount's `SideOfPier`, `AlignmentMode`, guide rates, site and `UTCDate`, its
  `Slewing` where it can slew neither way, the focuser's `Temperature`, the cover's `Brightness`. The camera's connect tries its gain, offset, readout
  modes, temperatures and cooler itself (#1901). One that fails there, for whatever reason, counts as missing until the next connect and keeps its
  neutral value; one that answered faults from then on. Setting the site or the clock makes it one the mount has: a mount may refuse to tell what
  nobody has set yet. The warning the connect logs is worth reading: from March to December 2026 no ASCOM mount's clock could be
  read, since a COM date is not a number (`DispatchObject.GetDateTime`), and it passed for a mount without one.
- **A driver that says it has no such member has answered**, whenever it says so: `DISP_E_UNKNOWNNAME`, `DISP_E_MEMBERNOTFOUND`, ASCOM's
  0x80040400 and `E_NOTIMPL` give the neutral value. Any other failure is the `IOException`: the driver's own words are in its message and the
  driver's error code is on the inner exception. The call through `IDispatch` used to replace both by "Exception occurred" (#1900).
- **Left as they were**: `DestinationSideOfPier` (#1899), and what is a property of the driver and not a task, such as the pixel size and the binning,
  which cannot fault a task.

**Alpaca** (`AlpacaDeviceDriverBase.AskAsync`, `ReadOrAsync`). The server's error number tells the two apart, so most reads threw already. The
focuser's temperature is asked for at connect like ASCOM's; the mount's clock is null only where the mount has none or it is not set; `athome` and
`atpark` of a mount that does not implement them read false. A camera's heat sink and its pulse state are asked for where the connect found them. A
mount's guide rates and its offsets from the tracking rate are asked of it each time; a mount without guide rates gives NaN, as an ASCOM one does.

**A request that gets no answer fails an Alpaca connect, whatever it asked for** (`AskAsync`, `GotNoAnswer`; `AlpacaConnectTests`). An Alpaca device is
asked once, when it connects, for all it can do, up to thirty requests over a network. Until 12.0 a lost reply to an optional one was taken for a refusal:
the mount "could not slew" and the camera "could not cool" until somebody connected it anew, and nothing in the log said so. A connect is all or
nothing (#806), so it fails now and the next one asks again.

- **No answer**: the server cannot be reached or broke off, the time ran out, or the device says that it is not connected (0x407).
- **An answer, and the device does without it**: every other error number, an HTTP status, a reply that cannot be read. Which number a driver gives for a
  member it does not have is its own choice, so none of them may fail a connect.
- An ASCOM driver's connect takes any failure for a missing member (above): the driver runs on the same computer and answers from memory.

**A connect that fails says why** (`DeviceDriverBase.ConnectFailure`). The message of an ASCOM and an Alpaca driver ends with what the driver or the
network said, such as a port that another program holds. It named the device alone, and the reason was in the log. One that its caller ended throws the
cancellation and is no failure of the device.

**TianWen's own Alpaca plane** (`AlpacaEndpoints`) answers a device's fault with its words. A device whose time budget ran out faults with a cancellation
that the client never asked for, so the handlers ask the client's token, not the exception's type: it was a 500 with an empty body.

**Native cameras** (`DALCameraDriver.ReadControlAsync`): gain, offset, sensor temperature and cooler state fault with the SDK's own code. A camera
that is closed, or being closed, keeps the neutral value.

**ZWO's focuser and filter wheel** (`ZWODriverException.ForRefused`) fault with the SDK's own code as an `IOException`. Until 12.0 it was a type of their
own, which no resilient call knew, so one refused read ended what asked. A value out of range and a call the device does not know stay refusals. One code is
an answer: a general error to the focuser's temperature says that it has none to give.

**QHY's focuser and filter wheel on a serial port** fault on every read ([`qhy-serial-protocols.md`](qhy-serial-protocols.md)). Left as it was: a wheel on a
camera's cable, whose binding answers -1 both for a wheel that turns and for a question the SDK refused (the last section there says why).

**Native serial drivers**: each protocol document says which of its reads break the rule; #810 has the list. An LX200 that does not say whether it slews
has not stopped, and a SkyWatcher's board that does not say where an axis stands is not where it was last seen: both fault since 12.0. The steps the axis was
last seen at used to go on being the position, and a goto counted from them.

**PHD2** (`OpenPHD2GuiderDriver`, `JsonRpcClient`; `OpenPHD2GuiderConnectionTests` against `FakePhd2`, which follows PHD2's public source, and
`Phd2SimulatorTests` against [the real one](../plans/device-simulator-ci.md#structure)). It says unasked what it does, and answers one request after
another on the thread of its window.

- **A PHD2 that was closed, or leaves a request unanswered, is not connected.** The socket does not tell: it goes on saying that it is connected after the
  other side closed it in good order, and "Guiding" stands as the last word of a PHD2 that hangs. The driver goes by its reader (`HasEnded`), and gives a
  connection up over a request that got no answer within 30 s (`ReplyTimeout`), or two minutes for connecting the equipment (`EquipmentTimeout`). Until 12.0
  no request had a limit: whoever asked a PHD2 that hung waited for as long as it did, the end of a run with its parking and its covers included.
- **A PHD2 that falls silent is asked what it does** (`AskWhereSilentAsync`). It speaks at every exposure while it guides, calibrates or settles, and nobody
  asks it anything then. One that hung after it had taken a start was waited for by its last word, 1,000 times ten seconds, before it was asked again. That
  word is good for 30 s now, which also finds the "Stopped" that PHD2 sometimes fails to send.
- **Requests go to it one after another**, so that the time limit runs from when PHD2 has the request. One that would wait behind the connecting of the
  equipment is not taken for lost.
- **The lock on what PHD2 said last is never held across a request.** PHD2 may speak before it answers: a `guide` while it loops chooses a star and says so
  first. The reader waited for the lock, the lock for the answer, and the answer for the reader.
- **A guide picture is a file of this computer** (#2995; `Phd2SavedImage`, `PhdSavedPictureTests`). `save_image` answers with
  the name of a file PHD2 wrote, so it is taken only from a PHD2 whose address is this computer's, only as a local absolute path
  in PHD2's data folder, and only with the name PHD2 makes there (`savXXXX.tmp` on Windows, `save_image_XXXXXX` elsewhere, from
  PHD2's `event_server.cpp` and wxWidgets' `CreateTempFileName`), never a link. That file is read and deleted, and no other is
  touched. A PHD2 on another computer is not asked, the log says so, and the guider gives no picture.
- **A connect is one that answered.** The system takes a connection for a PHD2 that hangs, too. A driver whose equipment was connected connects it again: a
  PHD2 that was started afresh has neither camera nor mount and refuses to guide. Where that fails, the new connection is closed again.
- **A new connection knows nothing of the last one.** A PHD2 that was closed while it settled never says that it is done, and every later start was refused
  with "cannot guide while settling". A start or a dither that failed or was cancelled takes its settling back for the same reason.
- **PHD2 does not always say that a start is over.** A calibration that fails is said once (`CalibrationFailed`): PHD2 goes on looping, and refuses every
  start until it was stopped. Without a star it lost while it calibrates it goes on for good. Both were waited for by the hour, with the tries after it
  refused, and a lost star passed for one that guides. The driver ends such a start itself, with PHD2's reason, or after five minutes without a step
  forward (`StartPatience`). Each try but the first stops PHD2 before it, and the reason is told as the guider's error.
- **PHD2 answers `null` for a pixel scale it does not know**, where nobody entered the guide scope's focal length or the camera's pixel size. That is
  `double.NaN` and no fault: PHD2 guides without it, and there is no guide graph. The log says at each start what to enter.
- What fails is a `GuiderException`, which no resilient call asks again: starting to guide and dithering have tries of their own, and a cancel is a cancel.

### A failed read is an unknown, and the caller says what to do with it

A caller must not take it for the state it is waiting for, nor for one that stops something. What each does:

| Who asks | A read that failed on every try |
|---|---|
| A slew's wait (`WaitForSlewCompleteAsync`) | Fails the wait; it is never the end of the slew. A `WaitForSlewCompleteAsync` that is cancelled aborts the slew; a run's own wait (`WaitWhileSlewingAsync`) sends nothing, and the run's end stops the goto or lets a limit's park run on |
| A goto or home, "is it parked?" (`MountGoto.IsParkedAsync`) | Refuses, and says that the mount does not say. A mount that can neither park nor unpark is not asked |
| The start of a run, "is it parked?" | Ends the run with those words; a mount that can neither park nor unpark counts as not parked |
| The run's clock (`GetMountUtcNowAsync`) | Goes on by this computer's clock and the last difference to the mount's, said once |
| Imaging: "does it still track?", "has the exposure ended?" | Goes on, and asks again at the next pass; the pier side latches nothing |
| Autofocus | Costs the autofocus, not the run: the focuser goes back to where it stood |
| Rough focus, a picture an idle camera does not give | Takes the picture again 10 s after its exposure ended (`RoughFocusPicturePatience`) |
| A filter change (`FilterChange.WaitForSlotAsync`) | Asks on until `ArrivalTimeout` (2 min) |
| A cover's move, a flat panel's light, in a run | Asks on for `MaxCoverSilence` (1 min) |
| A light that is to go out (`TurnOffCalibratorAndWaitAsync`) | Tells it to all the same, and asks on until 20 asks in a row got no answer |
| A cooling step (`CoolToSetpointAsync`) | Costs its step; after `MaxRefusedSetpoints` (3) in a row the camera is given up |
| A guide pulse's end (`StillPulsingAsync`) | Counts as still pulsing, within a wait that is bounded |
| The worm's phase (`GuideLoop.ReadWormPhaseAsync`) | Costs the frame its phase, not the guiding |
| The end of a run | The park is waited for over failed reads; a cooler that does not say whether it is on is switched off |
| `MountLimitWatcher` | The last verdict and its latch stand, and so does "it tracks" |
| The node's device readings (`DeviceHubReadingExtensions`) | A cooler counts as on, the pier side as unknown |

**An answer that never changes needs an end as well.** A focuser that something holds, or whose driver has lost sight of it, says for ever that it moves. The
autofocus, a filter change and a move by hand each waited for it without a limit, a run over a tracking mount included. They share one wait now
(`FocuserMotion.WaitUntilItStandsAsync`): a focuser that has stood in one place for five minutes (`MaxStandstill`) is halted, and the move has failed. The
limit is on standing still and never on the whole move, which may be long; it is as long as it is because a driver may give its old position until the
move is over. A run looks after its devices, and with them the mount's limits, for as long as the focuser moves (`WhileItMovesAsync`).

## Per-driver fault counter

Each `IDeviceDriver` has a session-scoped fault counter. A connection that is lost counts one, however many tries it takes to
open the device again (`OpenGoneAsync`), and so does a connected device that does not answer three polls in a row. Sustained
healthy frames decay the counter; crossing the threshold trips escalation: a cable that keeps falling out.

```mermaid
stateDiagram-v2
    [*] --> Healthy: count = 0
    Healthy --> Faulting: a connection is lost → count++
    Faulting --> Faulting: and again → count++
    Faulting --> Healthy: DeviceFaultDecayFrames (10) successful<br/>frames in a row → count − 1
    Faulting --> Escalated: count ≥ DeviceFaultEscalationThreshold (5)
    Escalated --> [*]: ImagingLoop returns<br/>ImageLoopNextAction.DeviceUnrecoverable
```

`DeviceFaultEscalationThreshold` and `DeviceFaultDecayFrames` are on
`SessionConfiguration` (defaults 5 and 10). Counter state lives in
`Session._driverFaultCounts` (`ConcurrentDictionary<IDeviceDriver, int>`).
`DeviceUnrecoverable` is a new variant on `ImageLoopNextAction`; the imaging
loop drains pending FITS writes and bails out; `ObservationLoopAsync` logs and
breaks cleanly into `Finalise`.

## PollDriverReadAsync: telemetry proactive reconnect

`PollDeviceStatesAsync` polls focuser position / temperature / moving and mount
RA / Dec / HA / pier / slewing / tracking every imaging tick. Plain `CatchAsync`
would swallow failures forever; `PollDriverReadAsync` counts them, and has a device opened
again whose connection is gone before it asks it (`OpenAgainAsync`), so by the time the next exposure
starts it is there. A connected device that does not answer is told to connect once, at
the threshold: Gemini's focuser and flat panel look at their connection then, and every other driver does nothing.

```mermaid
stateDiagram-v2
    [*] --> Poll: op()
    Poll --> Reset: success → consecutive = 0, return value
    Poll --> Failing: throw → consecutive++, return fallback
    Reset --> [*]

    Failing --> Poll: consecutive < 3
    Failing --> Threshold: consecutive == 3
    Threshold --> Reconnect: OnDriverReconnect(driver) +<br/>ConnectAsync(ct) (swallow errors)
    Reconnect --> Poll: next tick

    Poll --> Success: op() returns
    Success --> [*]: consecutive reset to 0

    note right of Threshold: Fires ONCE per threshold-crossing.<br/>Further failures keep counter climbing<br/>but don't re-fire reconnect until one<br/>poll succeeds, resetting the state.
```

`PROACTIVE_RECONNECT_THRESHOLD = 3`. The reconnect happens inline (no
fire-and-forget `Task.Run`); blocking budget is one `ConnectAsync` call, typically
sub-second. Subsequent failures in the same burst keep the counter climbing but
don't re-fire reconnect; the counter only resets on a successful poll.

PR-B6 also routed the three `Session.Cooling.cs` ramp polls (CCD temp, setpoint,
cooler power) through `PollDriverReadAsyncIf`, the capability-gated variant,
so a USB drop during a 30-minute cooldown no longer silently freezes the live
cooling graph.

`PollDriverReadOrNullAsync` is the same poll for a caller that has to know that no answer came: it gives null, not a fallback.

## A device that is gone and still says it is connected

The fault counter above never catches it: one that is away counts one fault and no more, while five are needed. Until 12.0 that did not show, since the
failed reads were answered with values; once they fault, a run would poll such a mount until dawn. A device whose connection is gone is opened again while
it is waited for ([below](#a-connection-that-is-gone)); one that is only silent has nothing to open.

- **One read says whether a device is there at all: its sign of life** (`PollSignOfLifeAsync`), the status no driver has without asking the
  device. It is whether the mount tracks, what a camera does or whether it has a picture, where a cover or its light stands. Every other read may be
  answered by the driver alone, a member it found missing or an axis angle it has no model of, and proves nothing: counted as a success, one such
  answer in every round of polls would begin the failures anew and count another fault, and five of those ended the night within half a minute.
- **Five minutes and at least ten polls without one** (`MaxDeviceSilence`) and the mount or the camera is given up (`TryFindSilentDriver`): the
  imaging loop returns `DeviceUnrecoverable`, rough focus ends the run and names the device. The first sign of life begins it all anew. Ten polls,
  because a loop that comes by only every few minutes would otherwise give a device up over two lost replies.
- **Before a target the mount is waited for as long** (`EnsureMountTracksAsync`). A mount that is gone stops the guiding within seconds, since its
  pulses fail, and that brings the run back to where it asks whether the mount tracks. One that does answer, and does not take the tracking, ends the
  observing at once, in its own words. The five minutes there count from the first ask that failed, as for a guider (#2958).
- **A night that ended this way is told as one.** The flats are still taken, and then the run ends as failed with the device for its reason
  (`_observingEndedBy`), where it read as complete. So does one whose driver used up its reconnects, and one whose mount lost its position, be it only during
  the flats (`FailIfPositionLost`): the mount is not parked then, and somebody has to know.
- **The last word is the finaliser's, a night's and that of flats asked for by hand alike.** A mount that drops during a flat exposure is asked nothing before.
  It is opened once more there and stopped (`StopTrackingAtEndAsync`), and parked where it is back and points where it did (`ParkAtEndAsync`). One that was not
  seen to stop gets both once more when a night's cameras are warm. A run that leaves its mount otherwise did not complete, and says so beside whatever else ended
  it, an abort by hand included (`NoteHowTheMountIsLeft`, `EndIn`): it was neither stopped nor parked and may track on into its pier, or it was not seen parked
  for want of an answer, or it points somewhere else, or lost its power, which a SkyWatcher's driver finds as it is opened or told to park. Nobody is asked any
  more whether to restore that. Nothing is said of a mount that is there and has neither a switch for its tracking nor a park, since it tracks on after every
  run, nor of one that is slow on its way to its park.
- **A goto that is under way as the run ends is ended first** (`MountLimitAction.EndGotoAsync`, in `StopTrackingAtEndAsync`): a run that is cancelled on the way
  leaves one. An OnStep takes neither a stop nor a park until it is over, went on to its target and tracked on from there. The way to a park that a limit sent the
  mount on is let be.
- **A park command that fails is no refusal yet** (`SendToParkAsync`). It is lost with its reply or with the connection, which some drivers find out only then,
  and OnStep's waits for the park, so it fails over a reply that is lost on the way. So the mount is asked whether it is parked, or moves, and is waited for. One
  that says that it stands and is not parked is told once more, and so is one that a new connection stopped on its way. One that refuses twice is left standing,
  as the log says. A SkyWatcher's park throws at the first command of its gotos that the board does not take, and counts its
  gotos from where the axes stand as it is given again.
- **Parked is a mount that says so and no longer slews.** ASCOM has a driver say the first before the second, and there are drivers that say it as the mount sets
  out, as TianWen's own for the SkyWatcher did until 12.0: a run that lets go on that word lets go of a mount on its way. A run asks for both in `SendToParkAsync`;
  everybody else parks through `MountPark.ParkAsync` (the node's job, the end of a polar alignment), which gives up a mount that has stood for ten seconds without
  saying that it is parked, since somebody stopped it, or it never says so (an LX200). A run says the same after the same ten seconds, but only of a mount whose
  driver can say "parked" (`CanSayItIsParked`, false for the LX200 command set), and asks such a mount every time whether it moves: a SkyWatcher's driver gives a
  park up after its third slew. An LX200 is left as it was, since a parked one may answer nothing any more.
- **"Not parked" counts once the mount itself has answered since it was told.** A SkyWatcher's driver says it from memory where its park was cut short, and an LX200's always, so a mount that
  gave no answer read as one that refused, or was on its way, and nobody was told. Whether it moves, every driver of a mount that slews asks the mount. One that
  gives no answer is given up after `MaxDeviceSilence`: counted in looks alone that took hours, where each look ran into its driver's timeout.
- **So is it on the way there, and before the first target.** The slew to where the run focuses and the one to where the guider calibrates
  (`GotoForStageAsync`) wait for a mount that goes silent under way like the one before a target, and are told again, three times at most. They ended
  the night at the mount's first silence. A mount that goes silent while it flips fails the flip, and the target is repeated: that waits for the mount,
  and points it at the target from the side it is on by then.
- **A wheel or a camera that fails to do its part for the next light holds its own telescope back** (`StartsAsync` in the imaging loop): that one takes no
  light and is tried again at every tick, the others go on, and after the same five minutes of trying the run ends (`StartFailure`): the time between two
  failures counts, a minute of it at most, so one failure before the lights are held back for a flip or a dither is no five minutes of silence. The first
  such failure ended the night at once, as an "Unexpected error". One that no second try mends, such as a slot the wheel has not, still does.
- A focuser is not watched like this: the autofocus that needs it fails by itself, and a filter change does without its offset.

## A connection that is gone

A device that drops out (a cable that a slew pulls at, a hub without power, a server that was started again) is often back a minute later. Its driver never
found out: `DeviceDriverBase` left `Connected` only through a disconnect or a connect that failed, and `ConnectAsync` returned at once while it was `Connected`,
so a resilient call's reconnect and the poll's opened nothing for nearly every device, and the log said "Reconnect succeeded". The run ended after five
minutes with the device back on its bus. **Since 12.0 a driver says that its connection is gone (`IDeviceDriver.ConnectionLost`), and a connect opens the device
again.** That a run does so on its own, and only where the connection is really gone and not after one lost answer, is the owner's decision of 2026-12-24.
It was left open in #1224, whose own subject is telling a person that a device dropped off. That is done for one that leaves USB (#1745,
[what comes and goes on the node's USB](hosting-api.md#what-comes-and-goes-on-the-nodes-usb)).

**What a driver says while it is gone.** It stays `Connected`, and fails what it is asked. Not connected, it would answer that nothing moves and nothing is
parked, a run takes that for the device's word, and every `{ Connected: true }` leaves the device out. So `ThrowIfConnectionLost` stands in front of every
answer from memory and every neutral value. A try to open it that fails changes nothing about either.

**A connect moves nothing.** SkyWatcher's driver keeps the target of a goto to refine it, and forgets it as it connects. It would go on with it by itself, a
second later or, where a person connects it, the next evening. The run finds that the mount does not stand where it was sent (`StandsWhereItWasSentAsync`) and
sends it again, the goto to the sky flats once. A park that was cut short is not taken for one either.

**What counts as gone, and what does not.** A device that does not answer in time says nothing about its connection, and closing it under what it does can do
harm: it stops a goto, or resets a controller.

| Family | Its connection is gone where |
|---|---|
| A serial port (`SerialConnection.IsLost`) | An exchange failed with anything but a timeout, a reply that was refused or a cancel, a write was never completed (`HasAbandonedIo`), or the port went down by itself. A reply takes the first back |
| A network link (`TcpSerialConnection`) | The far end hung up, or a read or a write failed. UDP has no connection to lose |
| A native camera (`Heard`) | Its SDK answers any call with "removed", "closed" or "no such camera". A refusal with another reason asks for the exposure's status as well, where ToupTek's library alone says it. After a reset it did not come back from |
| ZWO's focuser and wheel (`ZWODriverException.SaysGone`) | The same three |
| Alpaca (`OnErrorAnswered`) | The device says that it is not connected (0x407), as after its server was started again. A server that cannot be reached has said nothing |
| ASCOM (`AskWhetherStillConnected`) | A call failed, and the driver, asked then, says that it is not connected; or its program has ended. Which code a driver gives is its own choice, so none is taken for either |
| Gemini's focuser and panel | Their port is lost, or their own rebuilding of the connection failed |

**A connect of such a driver opens the device again** (`DeviceDriverBase.ConnectAsync`). What is left of the connection is closed first: a port keeps its name
for as long, and an SDK hands out one handle per device. The initialisation is told (`IsReopening`): a native camera keeps the window and the binning that
were set on it, a SkyGuider Pro the place it points to, which only its driver knows. An ASCOM driver's COM object is made anew where its program
has ended (`RenewableDispatchTransport`), which starts it. A stored serial port is looked for where it is plugged in now (#784). A person's Connect and an
Alpaca client's do the same through the hub, but not under a run (`DeviceHub.ConnectAsync`).

**A run does it in one place, `Session.OpenAgainAsync`**, which every resilient call and every poll goes through: at once, and then every ten seconds
(`OpenAgainInterval`), counted from the end of the last try, since a try can take half a minute. Every loss is one fault. As the run ends the mount is tried
once more whenever the last try was (`TryAtOnce`), and again after the cameras are warm: one that nobody stops tracks on into its pier.

**What a run looks at before it goes on.** A device that is back is not always as the run left it:

| Device | What is looked at |
|---|---|
| The mount (`LookWhereTheMountPointsAsync`) | A controller that was started again takes the place it stands at for its home, and a goto from there takes the telescope anywhere, the pier included. So it has to point where it stood when it last said so, or where it was last sent, or still be on its way (`MountPlace.CanBe`: one degree, and in right ascension the time that has gone by, for a mount that stood still). Else its tracking is stopped and the run ends, and it is sent nowhere and not parked. A SkyWatcher's driver finds a lost position out itself (#1954), and a mount without goto is sent nowhere. One the run told to park that says it is parked is where it was sent |
| The mount, tracking | One that points where it did and does not track any more is pointed at its target again; that is no limit of its own |
| A goto under way | Counts as arrived only where the mount points where it was sent (`StandsWhereItWasSentAsync`): a driver may stop a goto it finds under way |
| A focuser (`LookWhatTheFocuserCountsAsync`) | Has to count as it did: between where it last stood still and where it was sent since. Else it is sent nowhere that was reckoned before, the way back of an autofocus that failed included: from a counter that begins at zero that would be the end stop. The next autofocus or filter change asks it where it stands and reckons from there (`ReckonFromWhereItSaysItStands`) |
| A camera | The profile's readout mode at once; the run's gain, offset and cooling as its next exposure starts (`KeepAsync`, `KeepCooledAsync`). An exposure that was under way is lost |
| A filter wheel | Is turned to the plan's slot before the next light, or to the one it held where the plan names none: a QHYCFW3 starts at its first slot |
| The guide camera, and the mount | Are opened before the guider starts (`OpenWhatItGuidesWithAsync`): the guider built in here opens neither. PHD2 has connections of its own |

A device that does not answer what it is asked here is looked at again ten seconds later, and nothing else is asked of it before.

**A caller that waits for a port's lock is woken when the port closes** (`ExchangeLock`, #2322). The close disposed the semaphore, which wakes nobody: a poll
that waited for a port as it was closed never came back. A driver closes its port through `CloseAfterExchangeAsync`: after the exchange under way, and at
once where the connection is gone.

**What it does not do.**

- A QHY camera's SDK gives one error for everything, so its driver does not find out. After the five minutes the run ends, as before.
- A QHY camera and the wheel on its cable share one handle, which closes when both let go of it.
- A Canon body has a connection of its own (`CanonCameraDriver`), which does not say when the body is gone.
- A mount that is back and points somewhere else is not put right by a plate solve and a sync, which would save the night. It ends it.
- A device that drops off without leaving USB (one on the network, one behind ASCOM or Alpaca, one whose own power is gone while its adapter stays) is told of
  only by the log and the run's end: #1224.

Tests: `LostConnectionTests` (every family), `SessionLostConnectionTests` (what a run looks at), `SessionImagingTests.LostConnection.cs` (in the imaging
loop), `SerialConnectionTests`, `DeviceDriverConnectionTests`. Every fake driver can be unplugged and plugged in again (`FakeDeviceDriverBase.Unplug`,
`PlugIn`, `OpenedAgain` for what it forgot). In a pumped test it is plugged in again so long after the run first tried to open it, never after it went: the
clock goes on while a busy machine is late with the run, for which the device had then never been away.

## A guider that is gone

PHD2 is a program of its own, on another computer perhaps. A person closes it, it crashes or hangs, the network goes, and its driver knows (above). Each
command a run gave it then was thrown out of the run and ended the night with "Unexpected error", though somebody who starts PHD2 again puts all of it
right. **So a run gives the guider no command but through `Session.Guiding.cs`:**

| Who asks | A guider that does not answer |
|---|---|
| Before the slew to a target, and before the guider calibrates (`EnsureGuidingStoppedAsync`) | Is connected again as soon as it is there, and waited for up to five minutes (`MaxDeviceSilence`), counted from the first ask that failed (#2958), with the mount's limits kept meanwhile. Then the run ends: "The guider is gone and did not come back", or "The guider did not stop, so the mount could not be moved", with what it said |
| A start (`StartGuidingAsync`) | Connects it first. On a target one that was lost as it started repeats the target, three times at most, where a start that failed for another reason passes on to the next: that says something of the target, a lost guider does not. At the calibration the same three times, and then the run ends with what the guider said went wrong, or with what to check. The mount's limits are kept all the while |
| A stop for a refocus or a meridian flip (`StopGuidingAsync`) | Is noted and nothing waits: the focus is put right and the mount goes over all the same |
| A dither, the pause for cloud and its end (`TryGuiderAsync`) | Is noted. The imaging loop's next pass asks whether it guides and starts it, as after any loss of the star |

- **A guider that owes a stop is stopped before it starts** (`_guiderOwesAStop`). Where only the connection was lost, PHD2 guides on while the mount goes
  over the meridian, and says "Guiding" when it is asked again: a start that takes that for done guides on with the calibration of the other side.
- `EnsureGuidingStoppedAsync` connects by itself and not through a resilient call, which counts a fault for each connect: five of them end the night as
  "unrecoverable" within half a minute.
- **A guider that cannot be had at the start of a run ends it in the guider's own words**, "Start PHD2, and check that "Enable Server" in its Tools menu is
  ticked", and not with whether it is plugged in and powered (`ConnectOrFailAsync`).
- The run listens to the guider's errors from its start to its end, and no longer: the node keeps the driver for the next run, and the driver kept every
  run that had listened to it.

`SessionGuiderLossTests` takes the guider away at each of these (`FakeGuider.IsGoneWhenAskedTo`), and brings it back two minutes later or not at all.

## Composite operations: layering retry on top of `ResilientCall`

`ResilientCall` retries individual driver primitives. Composite operations made
of several primitives (take a scout exposure: `StartExposureAsync` → `SleepAsync` →
`GetImageReadyAsync` → `GetImageAsync` → `FindStarsAsync`) sometimes need a *second*
retry layer at the operation level. Two distinct failure classes call for it:

1. **Exception escapes Layer 1.** `NonIdempotentAction` has a 1-attempt budget by
   design; a transient on `StartExposureAsync` throws straight through. If the
   composite's caller treats the throw as "abort the whole flow", a single USB
   bump can derail a multi-step operation that had a perfectly cheap retry path.
2. **Successful primitive returns a degraded result.** Drivers don't throw on a
   cosmic-ray-spike-as-a-star, a brief cloud puff that drops star count, or a
   sensor glitch that produces an unusable image. `ResilientCall` only sees
   exceptions, not results.

The pattern that handles both:

```text
Caller (ObservationLoop, etc.)
    └─► Layer 3: try/catch around the composite
        - swallow → safe default (e.g. ScoutOutcome.Proceed)
        - imaging-loop deterioration check is the safety net for real issues

  Composite operation (TakeScoutFrameAsync)
      └─► Layer 2: per-result retry loop (typically 2 attempts)
          - retry on exception (Layer 1 exhausted)
          - retry on invalid result (degraded output)
          - first valid result wins

    Driver primitive (StartExposureAsync, GetImageAsync, ...)
        └─► Layer 1: ResilientCall.InvokeAsync
            - IdempotentRead: 3 attempts, backoff + reconnect
            - NonIdempotentAction: 1 attempt, pre-reconnect only
            - rethrows on hard errors / non-transient
```

Cost of Layer 2: one extra exposure / read per affected attempt. Benefit: a
single bad frame or a single transient that escapes Layer 1 doesn't propagate
to the operation outcome. Cost of Layer 3: nothing (only fires on uncaught
exception). Benefit: a composite that's gone fully sideways doesn't end the
session.

**When to add Layer 2 / Layer 3 to a new composite:**

- Layer 2 is appropriate when the composite is **idempotent at the operation
  level** (running it twice has the same effect as running it once, the second
  result supersedes the first). Scout exposures, telemetry probes, plate solves
  all qualify. Slewing a target does NOT; re-issuing while in motion is at best
  redundant and at worst misbehaves on some mounts.
- Layer 3 is appropriate when the composite has a **safe default outcome**
  (the operation can be skipped without ending the broader flow). Optional
  pre-flight checks, telemetry decorations, predictive probes all qualify.
  Critical path operations (slew to target, start exposure for the actual
  imaging frame) do NOT; silent failure there means lost frames or wrong
  pointing.

**Test seam pattern.** Composite-level retry needs scriptable transient injection
to be testable. The convention is an `internal int Transient<X>Failures` counter
on the fake driver: `Interlocked.Decrement` on each call, throw `IOException`
(classified as transient by Layer 1) when the result is `>= 0`, clamp to 0
afterwards. Set the counter to N to script "next N calls fail." See
`FakeCameraDriver.TransientStartExposureFailures` and the
`GivenFirstScoutAttemptThrowsThenSecondSucceedsWhenScoutAndProbeThenHealthy`
test for the canonical example. New fake-driver test seams should follow the
same pattern.

The first concrete user of all three layers is the FOV obstruction scout; see
[`fov-obstruction.md`](fov-obstruction.md) "Resilience layering" for
the worked example with its specific failure-class table.

## CatchAsync vs ResilientInvokeAsync vs PollDriverReadAsync

| Kind of call | Helper | Behaviour on throw |
|---|---|---|
| Hot-path driver call (slew, expose, get image, position read, dither, guide start) | `ResilientInvokeAsync` → `ResilientCall` | Classify → retry idempotent ones with backoff, open a device again whose connection is gone, count the loss, escalate at threshold |
| Telemetry poll (`PollDeviceStatesAsync`, cooling ramp) | `PollDriverReadAsync` / `PollDriverReadAsyncIf` | Return fallback + count consecutive failures; open the device again whose connection is gone |
| The same, where the caller decides by the answer | `PollDriverReadOrNullAsync`; for a device's sign of life `PollSignOfLifeAsync` | Null, and the caller goes on as before |
| A picture that is waited for | `TryGetImageAsync` | Null, as with no picture yet. Logged as a warning once until the camera gives a picture again, then as debug: the loops ask every 100 ms |
| A status outside a run (a job of the node, a preview, a device helper) | `driver.ReadStatusAsync` | Three tries, no reconnect, then what the driver threw |
| Best-effort / decision input / metadata read | `CatchAsync` (unchanged) | Log + return fallback, move on |
| Finaliser (warm, disconnect, close covers, park) | `CatchAsync` (unchanged) | Swallow: every step runs regardless of prior failures |

`CatchAsync` is deliberately kept for FITS header metadata reads, where a missing
value is annoying but a retry storm is worse, and for all finaliser steps. For a
decision its default has to be the answer that is safe when nothing is known, and
that is seldom `default`: "not slewing" sends a mount off that is still on its way,
"not tracking" ends a target, "not parked" moves a parked mount, and
`default(PointingState)` is `Normal`, the flipped state. It also swallows a
cancellation.

## A lost exposure: the driver's own rung, below all of the above

Everything above reacts to a driver call that THROWS. A camera that stops delivering frames does not
throw: every call succeeds and the exposure simply never finishes. Before the rung below, a DAL
camera in that state reported `Exposing` for ever, and since the imaging loop only starts an
exposure on an `Idle` camera, the night stopped taking frames without an error anywhere.

`DALCameraDriver` (`DALCameraDriver.Recovery.cs`) therefore owns two steps of its own, for every
DAL vendor:

1. **Deadline.** An exposure still working at `duration + 15 s + duration / 10`
   (`LostExposureGrace`), or one the SDK reports `Failed`, is LOST: the driver stops it on the device
   and returns to `Idle` with no image, so the loop logs a failed fetch and starts the next frame. It
   is counted once however often the state is polled.
2. **Reset.** Two lost exposures in a row (`ResetAfterConsecutiveLostExposures`) on a body with
   `INativeDeviceInfo.CanResetDevice` reset it before the NEXT exposure, never inside a state poll:
   `ResetDevice()`, re-find it by the same identity `DoConnectDeviceAsync` uses (up to 20 s), re-run
   `InitCamera`, and restore the driver's settings (ROI, binning, bit depth, fast readout) plus gain,
   offset, white balance, cooler target and cooler on, read from the wedged device before the reset.
   A camera that does not come back is gone for its driver ([above](#a-connection-that-is-gone)), which
   throws: a run goes on trying to open it, every ten seconds. A frame that arrives clears the count.

Measured on a ToupTek G3M678M 2026-09-23, the one body that can reset from software today: 1 lost
trigger in 600 with no SDK event at all (only the deadline sees it; the next trigger worked), and video
stalls that survived close and reopen and cleared only with the reset. The hardware check of the
reset path is `ToupTekResetRecoveryProbe` (`TIANWEN_TOUPTEK_PROBE=1`): back in 1.4 s, gain and offset
restored, the next frame taken binned. The binding's half (arming the SDK's no-packet and no-frame
timeouts so a stalled transfer fails the exposure at once) is in ToupTek.SDK 1.1.

**A stop asks the camera first.** `StopExposureInternal` (an abort, a stop, a window change before a
start) reads the exposure's status from the device before it stops anything, and an exposure that has
ended is left alone with its picture to read. What the driver remembers is only as fresh as the last
poll: a consumer that stopped between a frame's arrival and its next poll aborted an exposure that had
already ended, and the camera was sent a cancel with nothing under way. Measured on a G3M678M
2026-11-30 (`ToupTekHandBackProbe`, `TIANWEN_TOUPTEK_RATE_PROBE=1`, ToupTek.SDK 1.5.201, exposures of
100 ms, each aborted and the next started at once): after about six such cancels the camera stopped
answering its trigger, and every later exposure was lost until it was reconnected.

| What came before each exposure | Hand-backs | Pictures lost |
|---|---|---|
| Nothing aborted | 150 | 0 |
| An abort 20 ms into the exposure before | 150 | 0 |
| An abort 130 ms in, that exposure ended and unread | 9 (stopped) | every one from the 7th |
| The same abort, that picture read first | 150 | 0 |
| A sweep of abort times, 0 to 140 ms, twice | 142 | 81, every one from the 62nd (its 6th or 7th past the end) |

One such cancel alone cost nothing in the 173 exposures after it. With the status read first the sweep
lost none of 142 and the four arms none of 150 each. A frame that arrives between that read and the stop
is still cancelled late, and the window is the two calls; the binding's own half (no `Trigger(0)` unless
an exposure is under way) is ToupTek.SDK's (SharpAstro/ToupTek.SDK#13). No hand-back got a picture early: a picture read as the next
exposure's was the fake camera's fault alone (`docs/architecture/session-test-harness.md`).

## A lost exposure on a Canon body

The same rung for a body whose frame arrives as an event (`CanonCameraDriver`, over WPD or USB), found on an EOS 6D on
2026-09-30. A release that produced no picture threw nothing, and the waits on it had no end.

1. **Deadline.** `duration * 1.1 + 30 s` (`LostExposureGrace`), checked where the imaging loop polls
   (`GetImageReadyAsync`, no timer, so a fake clock sees it). Past it the exposure is abandoned: no raw is owed any more, a
   picture that arrives later is released rather than taken for the next exposure's (`_exposureGeneration`), and
   `GetImageReadyAsync` throws a message that names the body and says to look at its LCD for a blinking Err (or, when the
   body sent only a JPEG, to set its image quality to RAW).
2. **Every failure reaches the waiting job.** A download that throws or is refused, and a CR2 that does not decode, were
   logged and then waited on for ever; the release's own answer (`TakePictureAsync` returns an `EdsError`) was ignored, and is
   checked now, as is a bulb start's.
3. **`DeviceBusy` is answered.** A body still busy with its last write refuses the next with `DeviceBusy` and does not make it.
   The shutter speed and ISO writes are retried (`CanonBusyRetry`: six tries, 500 ms apart) and refused loudly when the body
   stays busy. Before, the exposure ran at the previous setting with nothing said (seven times in one session).
4. **A preview's wait is bounded and abortable, for every driver, and so is a dark run's.** `PreviewCapture.CaptureAsync`
   gives up at `exposure + ReadyGrace` (2 min), and when cancelled (the node's Stop, a quit) it aborts the exposure; so does
   `DarkFrameRun` (`DarkFrameRunCancelTests`). A wait that only stops watching left the camera `Exposing`: its next exposure,
   or the disconnect after a cancelled run, was refused for that.
5. **The quit ends a running preview first** (`PictureJobs.StopPreviewsAsync`, used by `RigShutdown` and the preview's Stop
   button), because the node refuses to disconnect a device a job holds. The window used to sit on "Quitting... please
   wait" behind it, saying nothing.

### What stopped the body, and why it would not come back (established 2026-09-30)

The body went silent after a handful of frames, then answered `DeviceBusy` to everything, blinked Err, and needed its battery
out. That was four faults of the driver's and one of FC.SDK's, each found in a CLI burst on a power-cycled 6D over WPD and
each measured before and after:

- **Every shot is two objects, and one was never released.** The body was set to RAW+JPEG, and a host-destination frame
  stays in the body's RAM until it is told `TransferComplete`. The driver took the first handle a shot announced and dropped
  any other, so every JPEG was held: FC.SDK counted 8 frames still held after 8 downloads, and the 9th release got no picture.
  A late raw (after its exposure was given up) was dropped the same way. Every announced object now goes through one queue
  with one reader (`PumpAnnouncedObjectsAsync`) that downloads the raw an exposure is owed and releases everything else:
  28 announced, 28 released, 14 downloaded, nothing held at close. The 6D answers `GetObjectInfo` with `InternalError` over
  WPD, so an object cannot be told by its name; a name-less one is downloaded when a raw is owed and judged by its bytes (a
  JPEG's SOI marker), and released as a JPEG if it is one. That queue's reader must be able to COUNT: a single-reader
  unbounded channel's `Count` threw after the first object and left every later one unread.
- **Mirror lockup armed on the body means no picture.** The connect armed the body's own mirror lockup setting; on a 6D in
  a single-shot drive an armed release only RAISES the mirror, the body waits for a second press and drops the mirror again
  30 s later. A power-cycled body armed at connect took no picture at all, twice (18:04 and 18:20; the drive read back as
  single shot). The connect now disarms it, and each exposure up to 30 s is taken with lockup through FC.SDK's
  `TakePictureWithMirrorLockupAsync` (the body's 2 s self-timer raises, settles and exposes on its own: 14 frames of 14). The
  drive that capture changes is put back once the frame is released, since the body refuses writes while it holds one, and
  before every release; a body found on a self-timer drive at connect is set back to single shot. The device's **Mirror
  lockup** setting (on by default) turns it off. An earlier session's 25 good frames with lockup "enabled" were a write the
  body acknowledged and did not keep: the user found it off in the menu.
- **A shutter speed the body does not offer is answered busy.** The driver asked for 10 s as the half-stop code 0x1C; the
  6D is in third-stop steps (0x1D) and answered `DeviceBusy`, for nine seconds of retries. Its hand-kept table also had four
  durations wrong (0x24 is 6 s, not 5; 0x24 was the `Tv=36 failed: DeviceBusy` before the first wedge). There is no table
  now: the body announces its allowed Tv codes, a code is its own duration (APEX in eighths of a stop above 0x38, `TvDuration`),
  and the frame's EXIF says what it was taken at (a 7 s request exposes 6 s, and EXPTIME says 6).
- **A half press left held keeps the body busy, and closing the session does not let go of it.** A bulb start refused with
  the mode dial off B (`NotSupported`) returned with FC.SDK's half press still held, and so did a release whose transport failed
  mid-press (17:03, `InternalError`): every write after it was refused busy, across reconnects, until a power cycle. Measured
  directly: ISO refused busy, one `ReleaseShutterAsync`, ISO taken. FC.SDK now lets go of every press it made whatever
  answered after it (`ShutterPresses`), and the connect lets go of a half press an earlier session left held.
- **A shot given up is still being taken.** A Tv exposure cannot be stopped once released, so after a cancel the body goes
  on exposing and answers busy to every write until it is done: a 30 s dark cancelled 14 s in made the next run's ISO write
  fail. The driver knows until when (`_bodyBusyUntilTicks`, cleared by the shot's first object) and waits for it, up to the
  shot's deadline, before an ISO or shutter write, and before a disconnect closes the session, so the frame is released and
  the drive put back rather than left on the self-timer.

A dark carried a further fault of its own: black-subtracted, half of its read noise is negative, and a 16-bit FITS file writes
each of those as 0, so every Canon dark and bias read back with a median of 0. The frame keeps the body's black level (2048)
as a camera's offset (`CanonWhitePoint.ClampRow`'s offset): medians are 2048 in every colour.

The sweep that validated it (CLI, `tianwen darks`, one power-cycled 6D over WPD): 14 x 0.1 s at ISO 320, 4 x 1 s at ISO 8000,
10 s, 7 s (taken at 6 s), 5 s, 30 s, a bulb refused with its own message and a burst straight after, and a 30 s dark cancelled
mid-exposure with a burst straight after. Pinned by `CanonCaptureTests`, `CanonPreviewRobustnessTests`, `DarkFrameRunCancelTests`
and FC.SDK's `ShutterPressesTests`.

## Files

### New
- `src/TianWen.Lib/Sequencing/ResilientCall.cs`: static wrapper + options
- `src/TianWen.Lib/Sequencing/ResilientCallOptions.cs`: preset configurations
- `src/TianWen.Lib.Tests/ResilientCallTests.cs`: 11 tests
- `src/TianWen.Lib.Tests/SessionFaultCounterTests.cs`: 11 tests (PR-B4 + PR-B5 + PR-B6)

### Edited
- `src/TianWen.Lib/Sequencing/Session.cs`: fault counter dict, poll failure dict, `PollDeviceStatesAsync`
- `src/TianWen.Lib/Sequencing/Session.ErrorHandling.cs`: `ResilientInvokeAsync` (4 overloads), `OnDriverReconnect`, `DecayFaultCountersOnFrameSuccess`, `TryFindEscalatedDriver`, `PollDriverReadAsync`, `PollDriverReadAsyncIf`
- `src/TianWen.Lib/Sequencing/Session.Imaging.cs`: hot-path driver calls wrapped + `DeviceUnrecoverable` short-circuit + decay hook on successful frame
- `src/TianWen.Lib/Sequencing/Session.Focus.cs`: hot-path driver calls wrapped
- `src/TianWen.Lib/Sequencing/Session.Cooling.cs`: ramp-loop polls routed through `PollDriverReadAsync(If)`
- `src/TianWen.Lib/Sequencing/SessionConfiguration.cs`: `DeviceFaultEscalationThreshold`, `DeviceFaultDecayFrames`
- `src/TianWen.Lib/Sequencing/ImagingLoopResult.cs`: `DeviceUnrecoverable` variant

## Guard rails for future work

- **Never introduce a raw `await driver.X(...)` on the Session hot path.** The
  hot path is anything reachable from `ObservationLoopAsync`, `ImagingLoopAsync`,
  `PerformMeridianFlipAsync`, `RoughFocusAsync`, `AutoFocusAsync`,
  `CenterOnTargetAsync`, `CoolCamerasToSetpointAsync`. Wrap via
  `ResilientInvokeAsync`.
- **A run opens a device again through `Session.OpenAgainAsync` alone.** `ResilientInvokeAsync` hands it to
  `ResilientCall.InvokeAsync`, so call that and not the latter. Outside a run a status is read through
  `driver.ReadStatusAsync`, which never connects the device.
- **A driver answers from memory, or with a neutral value, only after `ThrowIfConnectionLost`**, and takes a missing reply for a lost
  connection never: only its transport, its SDK or its server says that.
- **Pick the preset deliberately.** Most reads are `IdempotentRead`. Anything
  effectful (slew issue, exposure start, dither, guide start) is
  `NonIdempotentAction`. Absolute-target moves (focuser, filter wheel) are
  `AbsoluteMove` (2 attempts, safe to re-issue).
- **Keep `CatchAsync` for the right cases.** See the table above; the finaliser and
  metadata reads legitimately want swallow-and-default semantics.
- **A new read of a status says what a failed one means for it** (the table under
  "A failed read is an unknown"), and has a test over a device that loses replies:
  `UnansweredReads` and `AnswersNothing` on every fake driver
  (`FakeDeviceDriverBase`), `ScriptedAscomObject` for a COM driver.

## Not shipped in this branch

- **Lost-frame re-issue flow.** PR-B3 plan called for detecting "GetImageAsync
  empty after reconnect fired mid-exposure → don't count towards
  TotalFramesRequired, re-issue StartExposureAsync, two consecutive lost frames
  trip `DeviceUnrecoverable`." The mechanical wiring is in place (reconnects are
  counted via `OnDriverReconnect`, two-consecutive-lost-counted-as-faults would
  trip escalation) but the explicit "empty after reconnect" detector is not
  implemented. Candidate for a follow-up PR.
- **AbortSlew-first on reconnect.** Risk mitigation from the PLAN. A mount that is back and still slews goes on
  with its goto (`LookWhereTheMountPointsAsync`), and one that stands is asked whether it got there.

## Commits

- `1ce1d56` PR-B1: ResilientCall helper + options + 11 tests
- `be911f4` PR-B2: wrap idempotent mount/focuser/FW reads
- `b1f02ba` PR-B3: wrap non-idempotent slew/exposure/dither + absolute moves
- `db7ba83` PR-B4: fault counter + `DeviceUnrecoverable` escalation + 5 tests
- `1374cbb` PR-B5: proactive reconnect in `PollDeviceStatesAsync` + 4 tests
- `20394c3` PR-B6: cooling ramp polls via `PollDriverReadAsyncIf` + 2 tests

All on branch `driver-resilience`. 1672 unit + 78 functional session tests pass.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Driver Resilience on the Hot Path (from CLAUDE.md)

All driver calls reachable from the session hot path go through `Session.ResilientInvokeAsync(...)`
(preset table, the escalation state machine, and `CatchAsync` vs `ResilientInvokeAsync` vs
`PollDriverReadAsync`): this document.

- **Never introduce a raw `await driver.X(...)` on the session hot path.** Grep PRs for regressions.
- **A frame the camera never delivers throws nothing, so none of the above sees it.** The imaging
  loop only starts an exposure on an `Idle` camera, and a lost frame used to leave a DAL camera
  `Exposing` for ever: no frames, no error. `DALCameraDriver` gives a lost exposure up at
  `duration + 15 s + 10%` (and on an SDK `Failed`), and resets a `CanResetDevice` body before the
  next exposure after two in a row, restoring its settings. Measured cause and the hardware probe:
  the lost-exposure section of this document.

*Revised 2026-12-26: every command of the Skywatcher driver is verified now, since the ones that were held to fail forward did
not ([`skywatcher-protocol.md`](skywatcher-protocol.md), "A command that is lost"). What a new driver has to ask of each
of its commands stays: what does the mount do, and what is the caller told, where this one is lost?*

**A command that fails BACKWARD (returns hardware to a state the driver believes it already reached,
e.g. Skywatcher's `:I1` sidereal-rate restore and `:K1`/`:K2` pulse stop) needs verified retry, not
best-effort.** `SendCommandVerifiedAsync` classifies the ack (accepted / refused / **null = timeout, a
different fact from a refusal**) and retries three times before throwing `SkywatcherDriverException`,
because before this a timeout surfaced nowhere and an unrestored `:I1` tracked RA at up to 2x sidereal
for the rest of the night. **Do not widen this to every command** -- only ask which of a new serial
driver's commands fail backward. Rationale + every finding: `docs/plans/gss-parity-audit.md` Finding 3.
