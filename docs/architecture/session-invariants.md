# Session invariants

Paragraphs moved out of CLAUDE.md that have no other owning document. Each is a rule that bites.

## Moved from CLAUDE.md, 2026-09-29

**Session failure surfacing (`ISession.FailureReason`):** when a run ends `SessionPhase.Failed`, the
session carries a plain-language, user-actionable reason (which device to check, what to do), surfaced
verbatim by the GUI notification feed, the hosted `/state` endpoint (`SessionStateDto.FailureReason`)
and the CLI. Throw `SessionFailedException(userMessage, inner)` for failures with a clear user
explanation (the inner exception carries the technical cause to the log); anything unhandled falls to
the generic catch ("Unexpected error: …"). Init device connects go through `ConnectOrFailAsync`
(`Session.Lifecycle.cs`), which names the device + telescope and is **deliberately fail-fast** -- a
device that cannot connect at init makes the night pointless (a flip-flat we cannot open leaves the OTA
blind), so fail there rather than discover it at dawn. The END-of-session flat block is the opposite:
best-effort, so a flats failure after a successful night never flips the session to Failed. Pinned by
`SessionFailureReasonTests`.

## Moved from CLAUDE.md, 2026-10-09

CLAUDE.md keeps these as one-line rules; this is the full text, verbatim.

`Session` (`TianWen.Lib/Sequencing/Session.cs`) is the central orchestrator. **Single-mount /
multi-OTA invariant**: `Setup.Telescopes` is plural for dual-/triple-saddle rigs, but there is exactly
one `Setup.Mount`. All OTAs share pointing and the current target. Multi-OTA buys parallel capture
(per-OTA camera/filter wheel/focuser) and per-OTA focus/filter/baseline state. Any future "branch"
or "re-order" logic must operate on the OTA set as a single unit.

`RunAsync` workflow: `InitialisationAsync` → wait for twilight → `CoolCamerasToSetpointAsync` →
`InitialRoughFocusAsync` → `AutoFocusAllTelescopesAsync` → `CalibrateGuiderAsync` → `ObservationLoopAsync`.
See the class XML doc + the relevant `docs/plans/*.md` for details on each phase.

**Guider calibration pier-side invariant:** `CalibrateGuiderAsync` (`Session.Lifecycle.cs`) slews to
HA **−0.5h** (30 min *east* of the meridian, target still approaching transit) before calibrating, NOT
west. `HA = LST − RA`, so HA < 0 = east = *before* crossing. East keeps the GEM on its pre-flip pier
side for the whole calibration, so the learned Dec guide sense matches the side rising targets are
imaged on. Calibrating west (HA > 0) is past the flip boundary on the opposite pier side → inverted Dec
sense + ambiguous flip-edge → Dec runaway. Hemisphere-independent (only apparent left/right mirrors in
the south); pinned by a both-hemisphere `[Theory]` in `SessionLifecycleTests`.

`ObservationLoopAsync` waits until `ScheduledObservation.Start - ScheduledStartLeadTime` (default 3 min,
covering slew + center + guider settle) before slewing to each target, via `WaitForScheduledStartAsync`
(`Session.Timing.cs`), so the scheduler's altitude-optimised slot times are honored, on the same mount
clock (`GetMountUtcNowAsync`) as the loop condition. Same-Start / past-Start schedules (the hosted API
stamping `Start = now`, legacy callers, existing tests) short-circuit the wait and advance linearly.
Late starts proceed unclamped (the full `Duration` still runs); a lead-adjusted start beyond session end
skips the observation cleanly.

**Meridian-flip oscillation invariant:** `MeridianFlipDecision.DecideFlipAction` must be gated so the
imaging loop can never re-issue a flip it already performed. Two backstops, in order: `if (hasFlipped)
return Continue` (a per-observation flag set after a successful flip in `Session.Imaging.cs`), then
`if (pierSideChanged) return AlreadyFlipped`. The HA-zone switch only reaches `CommandFlip` when
`!alreadyOnCorrectSide`, where `alreadyOnCorrectSide` compares the current pier side against
`DestinationSideOfPierAsync(target)`. **Load-bearing on SkyWatcher**, whose pier side is the Dec encoder
(the MECHANICAL state, which tracking never changes), so an unflipped GEM tracking west keeps reporting
the state it was slewed in and a naive "flip when HA > 0" is trivially true forever -> stuck `Slewing`,
zero exposures. **Never re-introduce an HA-only flip check**; gate on the *destination* side + the
`hasFlipped` memory. Pinned by `MeridianFlipDecisionTests` + a `mountPort:"SkyWatcher"` loop test.

**What keeps exposures from starting is `holdExposures`, never leaving a pass early.** Exposures start at the top of the imaging loop's pass, so
a `continue` at its foot only skips the looks. The pause before the meridian (`MeridianFlipObstructionZoneMinutesBefore`, "Pause before the
meridian") was such a `continue`: the log said on every tick that exposures were paused, and each went on starting. A configured pause now holds
them from there to the flip; a frame under way is fetched and saved, and the status line says what the run waits for. With none, the default, the
run images on up to the flip. The mount tracks on through the pause: what stops it is its limits. A camera held back is asked for no picture
(`NothingToFetch`; each tick logged a failed fetch) and is shown as idle, not as downloading its last frame. Pinned by
`SessionObservationLoopTests.GivenAPauseBeforeTheMeridianThenNoExposureStartsFromThereToTheFlip`.

**A started exposure's frame is pending until it is fetched, saved or lost (#2706):** `ImagingLoopAsync` starts an exposure on a camera
that reads `Idle`, and fetches when the tick countdown runs out. The ticker drops the ticks a late pass missed, so after a hold-up (a
settle, a guider recovery) a shutter can have closed with the countdown still running, and `StartExposureAsync` clears the picture in the
camera. `framePending` keeps the next exposure back until the fetch, and the flip saves a pending frame like one about to close. Every
fetch of the imaging loop's frames goes through `FetchFrameAsync` (the focus, flat and obstruction captures fetch their own). A camera
reads `Download` until its picture is in place, so it is asked until then (a fifth of a tick in the loop, which asks again on the next
tick; 30 s before a flip, which cannot), and the state is read BEFORE the picture, or a readout that ends in between is given up as an
idle camera with nothing. A camera idle with a ready picture it cannot give loses that frame after `MaxFailedFetches` (3) fetches in a
row, so a bad frame costs one frame and not the night. Pinned by `GivenALoopHeldPastAShutterClose...`, `GivenASlowReadout...` and
`GivenAPictureThatCannotBeFetched...` (`SessionImagingTests`) and `GivenAClosedFrameNotYetFetched...` (`SessionObservationLoopTests`);
the fake camera's `ReadingOut` holds a readout open.

**No-astro-dark night-window fallback:** `SessionEndTimeAsync` (`Session.Timing.cs`) derives the dark
window via `ObservationScheduler.CalculateNightWindow`, which has a fallback chain (astronomical −18° →
amateur-astro −15° → nautical −12° → polar-night 24h). It must **never** demand `EventTimes(...).Count == 1`
for astronomical twilight: at high-summer mid-latitudes (e.g. 50.9°N at solstice the sun bottoms ~−15.7°)
the sun never reaches −18°, and the old strict read threw, killing the session at a site that simply has
no astro-dark. Pinned by a no-dark German-solstice test in `SessionLifecycleTests`.

## Cloud while imaging (#1977)

N.I.N.A. once refocused the owner's rig because the stars looked bad, and they looked bad because of cloud. A refocus, a
plate solve or a focus trend fed by a cloudy frame wastes time at best and moves focus or the pointing the wrong way at
worst, so the session asks of every light, as it lands, whether it was shot through cloud.

**One judge, the viewer's.** `LiveCloudJudge` (`TianWen.Lib.Imaging.Grading`) grades each light on the stars the imaging loop
already found on it (`LightGrading.Grade`) and answers through `LightGrading.Verdict`, the one place the viewer's file list
and Grade section judge a frame too, so the session and the viewer cannot disagree. One judge per OTA per observation (a new
target starts with none; one whose loop starts again, after a guider that would not restart, say, goes on with its own and with its clearest
light, `Session.SkyOfAsync`). It is handed the rig's clear nights the viewer recorded (`LightGradeReferenceStore`,
`Viewer/clear-sky.json`, #1976), so a target cloudy from its first light is judged against another night rather than being
its own clear baseline; with none on file the run's own frames decide, exactly as before. A light with no grade (no usable score) is
NOT JUDGED, which leaves the state as it was: never read it as clear. On by default,
`SessionConfiguration.DetectCloudWhileImaging`; `false` images through cloud as before #1977.

**A light that lost its stars is cloud** (`LightGrading.StarsLostVerdict`): up to 3 stars, where at least 3 of this run's lights of its
group and rig showed 20 or more. It has nothing to be graded by, so an overcast that closed within one exposure was not judged for as
long as it lasted: its lights were saved under their normal names and the run never paused. A field that shows no stars under a clear sky
has lost nothing, and twilight is not asked.

**What a cloud light changes, and what a clear one gives back.** Every verdict lands through ONE method,
`Session.RecordLatestLightCloud`, which keeps, per OTA, when the run of cloud began (null while the latest judged light was
clear). While an OTA's latest light is cloud:

- the light is written `MAYBE_CLOUD_frame_...fits` (`CaptureRejection.SuspectedCloudPrefix`, `QueuedImageWrite.SuspectedCloud`),
  the nearly-done frame kept before a flip included;
- it adds no sample to the focus-drift window (`_frameMetricsHistory`) and runs no drift check, no baseline and no star-count
  test of its own: its HFD and star count describe the sky, not the focus. A light with next to no stars is kept out of the window and
  the baseline whatever it was judged;
- a meridian flip skips its recentre and its field-rotation check (`CompleteMeridianFlipAsync`): the verdict is
  `FlipEvidence.Inconclusive` and the mount's own report is believed. Pinned, with a clear-again positive control, by
  `MeridianFlipVerificationSessionTests.AFlipUnderCloudRunsNoPlateSolveAndOnceClearTheSolvesResume`.

The next clear light resumes all three. **What it does not give back**: a flip made under cloud is not recentred once the sky
clears, so the target stays where the flip's goto left it for the rest of that observation (the next observation centres as
usual). Accepted, since the issue asks only that the solve be skipped; a recentre on the first clear light would be its own change.

**Cloud that lasts is a condition deterioration.** Cloud on an OTA for longer than `SessionConfiguration.CloudWaitTimeout`
(null is `DefaultCloudWaitTimeout`, 15 minutes) takes the one path there is for a sky that has gone
(`PauseForConditionRecoveryAsync`, shared with the star-count test): the lights still in the write queue are saved, guiding is paused,
and the run waits up to `ConditionRecoveryTimeout` (null is 10 minutes) for the starlight to come back; then imaging resumes, or the
observation is given up. A target with no clear light to compare the sky with is given up at once. Parking stays with the safety
and weather paths. **A sudden cloud-over is imaged through for up to 15 minutes**, every frame saved `MAYBE_CLOUD_`, before that
pause. Long enough that a passing cloud does not abandon the target, short enough that an overcast hour does not burn the observation
into suspect files. `SessionImagingTests.GivenCloudsRollingInWhenStarCountDropsThenConditionDetected` keeps the star-count path covered
by turning the judge off; `SessionCloudTests` covers the cloud path.

**The pause ends on starlight, never on a count of stars** (`WaitForConditionRecoveryAsync`). Once a minute the telescope that asked for
the pause takes a short frame, and the light of its brightest stars is compared with that of a light it took of the same target
(`Starlight.ShareOf`): `ConditionDeteriorationThreshold` (0.5) of it, second for second, is a clear sky.
- A count says little about the sky. 5 s of nine real skies showed between 3 and 97 % of the stars of their light while it was clear, and
  between 1 and 100 % under a magnitude of cloud; the light of thirty stars told clear from cloud on all nine
  (`docs/measurements/cloud-recovery-2026-12.md`). By the count a clear sky read as cloudy on five of them, so the run gave the target up.
- The light it is held against is the one through the CLEAREST sky, by filter and gain (`ClearSky`), never the newest: fog or dew that thickens
  from light to light would take the newest along with it. Where the filter in place has seen no clear sky, the wheel goes to one that has.
- The test frame is as long as the field needs (`Starlight.TestExposure`, 5 s to a minute) and is fetched however slowly the camera reads out
  (`SlowReadoutPatience`, a minute). A camera that needed over 2 s was never read at all, so its run never recovered.

**A star count that falls alone pauses nothing.** Under a rising Moon or towards dawn it falls with every star as bright as before. So a light
under the threshold by its count is asked for its starlight too, and pauses the run only where that is under it as well. Otherwise
the check above would find the sky clear, and each light after it would pause again.

**Each OTA's light is looked at when it lands, and what stops the guiding waits for the others.** The looks for cloud, focus and dither
were taken only on a tick on which every OTA landed a light, so two cameras out of step (a slower readout, another sub length) got none of
the three for as long as the target lasted. Now each OTA's newest light is looked at by itself. A pause, a refocus and a dither stop the
guiding, though, which would spoil a frame another OTA is exposing: each waits for the frames under way, and no exposure starts meanwhile
(`WaitsForFramesUnderWay`). A camera more than a minute late is waited for no longer. A dither is due once an OTA has landed
`DitherEveryNthFrame` lights (`DitherDecision`). Another OTA may then still be on its first light since the last dither. With a third of the light that
would start next or more to go, the OTA that landed starts that light and the dither waits; with less, or when the first light is only being read out,
no exposure starts until it has landed. Going by whether a light was still under way let one camera start another just before the other's landed, and
the late camera sat idle for that whole sub every cycle. It is the next light's sub that counts, as that is what the late camera would wait for: at a
ladder's step from 60 s to 300 s the landed one's says nothing. And the limit is not the half at which either choice idles a camera for as long: with
another light that time falls into a longer cycle with one dither in it. At a half, 120 s beside 180 s was held every time, as a light is noticed as
landed a few seconds after its shutter closed.

**A wait over a tracking mount watches the rig** (`SleepWatchingTheRigAsync`). The poll of the devices is what checks the mount's limits, and
neither the recovery wait nor the cloud gate polled, so the mount tracked on past a limit for as long as they lasted. Both now sleep through
this one, and end early when the poll finds something the run has to act on (`RunNeedsAttention`). A new wait of more than seconds owes the same.
A guider's start is such a wait, minutes for a calibration and more with its tries: it asks the same poll every ten seconds (`StartGuidingAsync`,
`IGuider.StartGuidingLoopAsync`'s `goOn`), and gives up early only for a mount that ends the run (`MountEndsTheRun`).

**A wait that looks at nothing rests the mount** (`WaitAtRestAsync`): the wait for dark, a gap before a target's scheduled start, a target that is still
rising. They last hours, slept through without a poll, and the node's `MountLimitWatcher` leaves a mount to the run that holds it: tracked on with the last
target, or left tracking before the run, a mount came to its limits and past them with nobody looking. The run found that at its next slew and ended there,
with the targets after the gap never taken. Now the guiding and the tracking stop first, and whoever waits switches the tracking on again
(`EnsureMountTracksAsync`; a goto at rest is refused by an ASCOM mount). The rig is polled every minute, so that what is shown of the mount stays true, and
because one mount tracks on all the same: one with no tracking-off, or one aimed by hand, which would lose what it is aimed at. That one ends the wait, and
the run, as it comes to its limit. The wait that a target needs to clear an obstruction is spent on the target and tracks on (`SleepWatchingTheRigAsync`).

**The cloud gate asks every OTA that can say something** (`Session.Imaging.SkyGauge.cs`): the ones with a gauge from rough focus, best first, and
one that sees the sky clear ends the hold. Only the first was asked, and one on a narrowband filter can never be gauged, so the night waited the
whole hold out.

**`MAYBE_CLOUD_` is a suspicion, never a reject.** `CaptureRejection.IsRejectedAtCapture` is false for it, so every `BAD_`
reader keeps its meaning. The stacker leaves such frames out by default and says how many (`StackingOptions.IncludeSuspectedCloud`,
`tianwen stack --include-maybe-cloud`). The viewer draws it with its own mark (`GradeMark.SuspectedCloud`: a sun behind cloud in
colour, the cloud mask at half ink in Night), inks neither thumb as its state, and its verdict settles it through the ordinary
background rename: Cloud confirms it as `BAD_CLOUD_`, Good drops the prefix (`CaptureRejection.MarkedPath` strips it in the
same rename). The Grade section counts the folder's suspected frames apart from the rejected and the unmarked
(`FolderMarkTally`, read off the listed names, no I/O).

**The fake sky holds a floor.** `FakeCameraDriver.SkyMottle` (1 % by default, a fixed gain per 64 px block) gives the
simulated clear sky the fixed structure a real one carries. Without it a clear fake sky is shot noise alone, whose
patchiness is the ratio of two noise draws, and the judge called about one clear frame in five cloud: every fake-driven
session, the functional suites and an unattended GUI or TUI run alike, would write `MAYBE_CLOUD_` files and thin its focus
history at that rate. **Its cloud is on every frame it draws**, a colour camera's catalogue field included: that one alone stayed clear
under any cloud, so no test of a colour rig saw one. **The field must be smooth**: a block keeps its gain across its interior and eases to its
neighbour's over 8 px either side of the edge. A hard step there was found as faint "stars" on a starless overcast frame,
and the built-in guider re-acquired one every frame where it should have failed acquisition
(`FakeCameraMountCouplingTests.GivenCloudWhenGuidingRestartsWithReusedCalibrationThenAcquisitionFailsLoudly` hung).

## Rough focus under a cloudy sky

`InitialRoughFocusAsync` points near the zenith and takes longer and longer frames at a high gain until every telescope shows 15 stars. What it
does when they do not come:

- **It looks on until the night ends.** Every quarter of an hour it points near the zenith again and starts over with 1 s frames. It used to
  start none after the first quarter of an hour, so a run that began under cloud sat there for good, however clear the sky became, with its
  covers open under the day's sky. At the night's end (`SessionEndTimeAsync`) it fails and says how many telescopes saw no stars.
- **Each frame is read once.** A native driver hands a frame over once and has none after it; an ASCOM or Alpaca camera gives the same one again,
  each time as one more without stars. So a frame that has been read is not asked for again (`frameToCome`), and the fake camera now hands each
  over once too, as the native drivers do.
- **The gain is the camera's own again whatever ends the look**, a failure and a stop included. The high gain is three quarters of the way up
  the camera's range (`RoughFocusGain`); it was worked out from the lowest gain twice, which on a camera that starts at 0 was 0.

Pinned by `RoughFocusLooksOnUntilTheSkyHasCleared`, `RoughFocusGivesUpWhenTheNightIsOver` and
`RoughFocusLooksAtAHighGainAndGivesTheCameraItsOwnBack` (`SessionLifecycleTests`).

## One gain and one offset through the night

A light is calibrated with darks taken at its gain and its offset, so a run keeps each main camera at one of each, from its first frame to its
last. Nothing did. The Session tab showed a gain of 120 and an offset of 0 for every camera and sent neither, a target's own gain in the plan
went nowhere, and the first telescope's setpoint was sent for every camera of the rig. `Session.CameraSettings.cs` does it, in two places:

- **Settled where the run connects a camera** (`SettleCameraSettingsAsync`, on-demand flats included). What counts is, in this order: the
  observation's own `Gain` and `Offset`, for its own frames alone; the run's (`SessionConfiguration.CameraSettings`, one
  `TelescopeCameraSettings` for each telescope somebody stated anything of); the profile's, on the camera's address (`gain=` and `offset=`,
  which `tianwen profile set-camera-defaults` writes). **Where nobody asked, nothing is sent**: a new gain needs darks of its own, so a default
  nobody chose must not change a camera. What the camera stands at is then read once, and kept like a value somebody asked for.
- **Held where the run starts an exposure** (`StartRunExposureAsync`: lights, scouts, focus and solving frames, flats). The camera is read
  first, and set back where it stands elsewhere. A native camera that drops out comes back at 40 % of its gain's range (`DALCameraDriver`), and
  the lights after it would need darks nobody has. The look is part of the resilient call, behind its reconnect, since that is what loses the
  settings. A driver therefore asks the camera each time and never answers from what it remembers setting, the Alpaca one included (Canon's is the
  exception: it reads the ISO off the body at connect and after that answers what we last set, so an ISO turned on the body is not seen): a gain
  changed on the server (the driver's own window, another client, a reconnect there) is otherwise kept for the rest of the night
  (`OurOwnDriverReadsTheGainAndTheOffsetTheCameraStandsAtNow`). The rough focus alone starts exposures of its own: it looks at a high gain and puts the camera's back.
- **A gain read the camera does not answer is never a value.** The ASCOM, the Alpaca and the native cameras' drivers throw
  (`driver-resilience.md`), and the run tries again. `short.MinValue` from a camera that has a gain says something else, that it cannot name the
  one it stands at: a native camera whose gain is outside the range its SDK gives, or that is just being opened again. After either the run
  compares frames by the gain it keeps the camera at (`Session.GainOfFramesAsync`), and a frame fetched meanwhile is kept without its GAIN and
  OFFSET cards.

**What the camera does not take ends the run at its start**, in words that say who asked ("The session's settings ask for gain 700 on telescope
'RC8', but ZWO ASI533MM Pro takes a gain between 0 and 570."): a value out of its range, one it refuses, and one it reads differently after it
was set, since a driver may drop a value without a word. The targets' and the spares' own values are checked then too, not when their turn comes at
three in the morning. Two things are a line in the log and no more: a setting for a camera that has none, which has one state to take its frames
in, and a camera that does not answer when it is looked at before an exposure, since a frame that says in its header what it was taken at is
worth more than none.

**Each telescope is cooled to its own setpoint** (`SessionConfiguration.SetpointOf`, `CoolCamerasForImagingAsync`), for the lights and for the
flats that have to match them, and that setpoint is recorded as its camera's cooler intent.

**What a camera may be asked is said once** (`CameraGainExtensions`): whether it has a gain, which values it takes, and what it reads. A gain is
a number out of a range (`UsesGainValue`), the place of a name in a list (`UsesGainMode`, a Canon's ISO), or there is none. **An unknown is never
a number**: it is `short.MinValue` for a gain and `int.MinValue` for an offset at the driver, and null above it. An ASCOM camera that failed to
answer read as gain 0, which is a real one.

**The forms say what the run will do** (`CameraSettingsForm`, one for the window and the terminal). A value nobody set is in brackets and is the
profile's, or the one the camera stands at now; with neither known it reads "Camera's own". **A setting belongs to its camera**: an edit of the
profile, a discovery and a saved file find it by the device, also where it moved to another telescope. They used to go by the place in the list
or by the whole address, so each of them put a camera back to its defaults. A run started from here on another rig is sent only what was set for a
camera that rig has.

Pinned by `SessionCameraSettingsTests` (the run), `CameraGainTests` and `AscomCameraMembersTests` (the drivers), `CameraSettingsFormTests`,
`SessionTabCameraSettingsTests`, `SessionPersistenceTests` and `TuiSessionTabTests` (the forms).

## A target is reached and centred before its first frame, whichever slew brought it

The observation loop waits for a slew and centres its target after the slew it began with, after the one that follows a wait for the target to
rise, and after a spare's. The last two went straight on: the scout and the guider started on a mount still on its way, and the target was never
centred. A new way to a target owes both. Pinned by `ATargetWaitedForToRiseIsReachedAndCentredBeforeItsFirstFrame` and
`ASpareIsReachedAndCentredBeforeItsFirstFrame` (`SessionCameraSettingsTests`).

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Session (from CLAUDE.md)

- **A mount that cannot goto (`MountPointsWithoutGoto`: the SkyGuider Pro) is pointed by ONE routine,
  `PointWithoutGotoAsync`** (`Session.SlewLess.cs`): RA by its own motor, timed and never trusted, Dec by the operator in a
  wait the session ends itself once a solve finds the target. Every slew the session makes asks first, so a new one owes the
  same question. `docs/plans/slew-less-mount.md`.
- **A goto or Home never unparks a mount** (the owner, 2026-10-30): on a parked mount it is REFUSED, naming the Unpark step
  (`MountGoto.IsParkedAsync`), since unattended unparking moves hardware nobody may be watching (a tiny dome). Unpark is the
  operator's own command. **A run is the one exception, behind `SessionConfiguration.UnparkMount` (on by default, as N.I.N.A.
  unparks on a sequence start)**: initialisation only CHECKS (and fails at once when the run may not unpark), and
  `Session.UnparkForRunAsync` unparks at the run's first move, after the wait for dark or before the dusk sky flats, never
  during the evening wait. **Going home is ONE routine, `DeviceOperations.GoHomeAsync`** (the Home button and a goto to the
  site's pole): it asks NO software horizon limit (home is not an observing position, and near the equator the pole sits under
  any limit) and stops tracking on arrival, where an ordinary goto starts it.
- **Whether a flip HAPPENED is read off the IMAGE wherever the pointing state is `Computed`** (LX200 base, SGP):
  `WCS.RotationDeg` against the recentre's own solve, `MeridianFlipVerification.FromSolves`, `Inconclusive` falls
  back to the mount. `FakeMountDriver`'s tube state only MOTION changes (**a sync must not touch it**).
  `docs/plans/meridian-flip-verification.md`.
- **Focus-drift refocus is a TREND** (`FocusDriftDetector.EstimateTrendHfd` over the last
  `SessionConfiguration.FocusDriftSampleSize` comparable frames, `FrameMetrics.IsComparableTo`, against
  `FocusDriftThreshold`): **the LSQ divisor is the INCLUDED-sample count**; **the window is cleared on a drift
  refocus and on target change**; **one baseline per ACQUISITION SETTING** (`AcquisitionSetting`, #820). Assert
  through `Session.DriftRefocusCount`. `docs/plans/focus-tolerance.md`.
- **A light judged CLOUD as it lands is a suspicion the session acts on, never a reject** (#1977, `LiveCloudJudge`, the
  viewer grade's own `LightGrading.Verdict`, with the rig's clear nights; on by `SessionConfiguration.DetectCloudWhileImaging`):
  written `MAYBE_CLOUD_`, no drift refocus, no focus-history sample, and while the OTA's latest light is cloud a flip runs no
  plate solve (`FlipEvidence.Inconclusive`, the mount believed); a clear light resumes all of it, and every verdict lands
  through ONE method, `Session.RecordLatestLightCloud`. Cloud past `CloudWaitTimeout` (15 min) takes the
  condition-deterioration path, so a sudden cloud-over now images on for up to 15 minutes instead of pausing at once.
  In full: this document, "Cloud while imaging".

**Mount safety limits are NOT the meridian flip.** `MountLimits.Evaluate` (`Sequencing/MountLimits.cs`, pure) is
the mechanical bound, where the TUBE meets the pier or the ground; a flip is a *scheduling* choice. Derivations,
the GSServer sweep, live verification: `docs/plans/mount-safety-limits.md`, `docs/plans/gss-parity-audit.md`.
What bites:

- **`IMountDriver.GetAxisAngleAsync` (MECHANICAL, SkyWatcher only) WINS when present** (`MountLimitVerdict.Basis`).
  **Only a MEASURED pointing state, or one the SESSION verified, may drive it** (`MountLimits.TrustedPointingState`;
  `Session._verifiedPointingState`; `MountLimitWatcher` keeps the two-argument form).
- **Warn and act are a threshold plus a non-negative EXTRA**; **`alreadyActed` is a latch that downgrades to
  `Warn`, never clears**.
- **The meridian limit is in MINUTES and is the ULTIMATE CLAMP on the flip** (inside `MeridianFlipDecision`);
  never derive the limit from the flip.
- **Config lives on `ProfileData.MountLimits`**, never `SessionConfiguration`; **enforcement is in
  `PollDeviceStatesAsync`** and routes to `ImageLoopNextAction.LimitReached`, NOT `DeviceUnrecoverable`;
  **parking is opt-in for both limits**.
- **A limit reached outside the imaging loop ends the run at the top of the observation loop** (`MountEndsTheRun`, which a
  lost position is as well), as while the guider started, in a gap between targets, or as the loop waited there for the mount or
  for the guider to stop. The look comes after all of these, right before the goto.
- **A run's mount is set going in one place, `Session.Goto.cs`**: every goto is sent by `GotoAsync`, and `EnsureMountTracksAsync` alone switches
  the tracking on. Both ask last thing whether the mount has ended the run and do nothing then, so no caller asks, and none can
  forget to. `OnePlaceSetsTheMountGoingTests` holds it. The plan, "One place sets a run's mount going".
- **A goto is judged on its way only where the RA axis is read, else where it lands** (`MountLimits.CanBeJudged`), and **a mount at rest past
  its limit is reported and left alone** (`MountDoesNotTrack`), as is the goto that takes it out. A limit stops a mount through
  `MountLimitAction.CarryOutAsync` alone, which ends the goto first; it latches once the mount has stopped. The plan, "A mount on its way, and
  one that stands past its limit".
- **A mount that stops tracking unasked is a LIMIT EVENT, not a fault** (`Session.DetectDriverEnforcedStop`;
  `_raPulsesOnStoppedAxis`).
- **Test traps:** `default(PointingState)` is `Normal`, SILENT for the meridian test, so place the mount by SYNC;
  **a run's site is `Session.Site`** (#798, `MountSiteExtensions`): a NaN altitude switches the HORIZON test off.
- **The verdict is telemetry** to the Home card's Flip column, on CLASS transitions only.
- **`MountLimitWatcher` (`Sequencing/`) is the enforcement half with no session running**: each 5 s it matches a
  connected mount against every discovered profile's `Mount` and skips one a session leases; a `BackgroundService`
  in `tianwen-server` only, since P6 (#936).

**A guide pulse is TWO methods, and picking the wrong one is silent.** `StartPulseGuideAsync` (`IMountDriver` /
`ICameraDriver` / `IPulseGuideTarget`) commands the hardware and RETURNS; `PulseGuideAsync`
(`PulseGuideTargetExtensions`) starts AND waits, which a caller almost always means. **Cancelled, it still returns only
once the pulse has ended** (bounded by the pulse's length and a second), so a guider that has stopped has a mount that can
be commanded: the mount goes on with a pulse whoever stopped waiting for it, and the LX200 and OnStep drivers refuse a goto
and a change of the tracking during one, OnStep's firmware the park too. The guide loop used to leave at the cancel. A change
of target that fell into a pulse was refused three times within one instant and the target given up, and an OnStep tracked on
after a run that ended in one. PHD2 waits for its own pulse before it says that it has stopped. **Every driver honours the
primitive**: **the in-flight count rises BEFORE the first write and falls only when the hold ends** (GSS #109),
and **a failed restore parks in `_pendingPulseFault`**, re-thrown from the next `StartPulseGuideAsync` *and*
`IsPulseGuidingAsync`. **A test for the non-blocking starter needs `ExternalTimePump` and a `[Fact(Timeout=…)]`**.
**A driver that times a pulse itself holds it through `PulseHold.RunAsync`**, which arms the pulse's timer before
it tells the caller the pulse is commanded (#2330; `docs/architecture/skywatcher-protocol.md`, and what a test's
clock owes such a pulse is in `docs/architecture/session-test-harness.md`). `docs/plans/gss-parity-audit.md`.

### Backlash Auto-Tuning (from CLAUDE.md)

Every successful AutoFocus opportunistically infers per-direction backlash from the verification
exposure (no separate measurement routine, based on the cloudynights "no need to measure backlash,
just overshoot enough" approach). The hyperbola fit predicts HFD at `bestPos`; the verification frame
measures actual HFD at the mechanical position the focuser landed on. Inverting the fit
(`Hyperbola.StepsToFocus`) gives the lag, and `B = currentOvershoot + lag`. Per-focuser EWMA (α=0.3)
sized to `B × 1.5`. State persists to `Profiles/BacklashHistory/<focuserDeviceId>.json` and rounded
values mirror back to the focuser URI's `focuserBacklashIn`/`focuserBacklashOut` query keys at
session-end. Wire-up: `BacklashEstimator`, `BacklashHistoryPersistence`, `Session.Focus`,
`EquipmentActions.SaveBacklashEstimatesIfChangedAsync`.
