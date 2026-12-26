# Flat-frame acquisition (automation)

Automated flat capture so a fully unattended session no longer needs a manual flats step.
`FrameType.Flat`, the cover/calibrator device (`ICoverDriver`), and the stacking calibrator
(`MasterFrameBuilder`) already existed; what was missing was the *capture* routine.

## Architecture

| Piece | Location | Role |
|-------|----------|------|
| `FlatExposureSolver` (pure) | `TianWen.Lib/Imaging/Calibration/` | Panel auto-exposure convergence: linear-panel-model bracketing toward a target ADU fraction. `Capture` / `Adjust` / `Fail`. Side-effect-free, unit-tested. |
| `SkyFlatExposureSolver` (pure) | `TianWen.Lib/Imaging/Calibration/` | Twilight sky-flat per-frame decision. Wraps `FlatExposureSolver` and adds twilight-direction awareness: `Capture` (with a re-centred next exposure for the drifting sky) / `Adjust` / `Wait` (sky ramping toward target) / `Stop` (window closed). Side-effect-free, unit-tested. |
| `Session.TakeFlatsAsync` (+ helpers) | `TianWen.Lib/Sequencing/Session.Flats.cs` | End-of-session dispatcher (panel vs `TwilightSky` = dawn) + per-OTA panel orchestration. Reuses `MoveTelescopeCoversToStateAsync`, `SwitchFilterIfNeededAsync`, `CameraExposureActions.StampDenormAsync`, `ResilientInvokeAsync`, and the FITS writer. |
| `Session.TakeSkyFlatsAsync` | `TianWen.Lib/Sequencing/Session.SkyFlats.cs` | Twilight sky-flat orchestration (dawn + dusk). Opens covers, solar-altitude window gate, `BeginSlewToZenithAsync` anti-solar tilt, tracking off, per-OTA/filter re-metered capture. Reuses the panel path's shared helpers + FITS writer. |
| `Session.RunFlatsOnlyAsync` (+ `ConnectForFlatsAsync` / `FinaliseFlatsAsync`) | `TianWen.Lib/Sequencing/Session.FlatsOnDemand.cs` | **On-demand** entry point (`ISession.RunFlatsOnlyAsync`): self-contained connect -> cool -> capture -> finalise, skipping wait-for-dark / focus / guider / observation loop. Connects only the flat-relevant device subset (cameras / covers / filter wheels / focusers, plus the mount for sky-flats -- **never the guider**), then dispatches to the same `TakeFlatsAsync` / `TakeSkyFlatsAsync`. Shares the per-OTA connect (`ConnectTelescopeAsync`) + observable-state alloc (`AllocateObservableState`) with `RunAsync`; a focused finaliser avoids the full `Finalise`'s guider/park steps a flat run never used. |
| `FlatsSubCommand` (`tianwen flats`) | `TianWen.Cli/FlatsSubCommand.cs` | CLI surface: resolves the active profile, builds the flat config (site from `ProfileData`), `ISessionFactory.InitializeAsync` + `Create([])` + `RunFlatsOnlyAsync`, reports phases + written-frame count. `--source calibrator\|sky`, `--period dawn\|dusk`, `--count/--target/--tolerance/--min-exposure/--max-exposure/--initial-exposure/--brightness/--brackets`. |
| `POST /api/v1/session/flats` | `TianWen.Hosting/Api/SessionEndpoints.cs` + `Dto/FlatsRequestDto.cs` | API surface: mirrors `/session/start` (409 if running, `?profileId=` or active, background run, poll `/state`). Body = `FlatsRequestDto` (source / period / flat knobs; site falls back to the mount's own). AOT: `FlatsRequestDto` registered in `HostingJsonContext`. |
| `FlatRunParsing` | `TianWen.Lib/Sequencing/FlatRunParsing.cs` | Single source of truth mapping the `source` / `period` strings onto their enums (case-insensitive + aliases), shared by the CLI and the API endpoint so the accepted spellings never drift (mirrors `EnhanceOptions.TryParse`). |
| Config knobs | `SessionConfiguration` | Panel: `TakeFlatsOnSessionEnd`, `FlatTargetAduFraction` (0.5), `FlatAduTolerance` (0.05), `FlatMaxBrackets` (6), `FlatsPerFilter` (15), `FlatInitialExposure`/`FlatMinExposure`/`FlatMaxExposure`, `FlatCalibratorBrightnessPercent` (50). Sky: `FlatSource` (**Calibrator / TwilightSky**; a manual panel is a `ManualCoverDevice`, not a source), `TakeSkyFlatsAtDusk`, `FlatSkyMeridianTilt` (1 h), `FlatSkyMaxDuration` (25 min), `FlatSkySettleInterval` (20 s), `FlatSkySunAltitude{Bright,Dark}Deg` (-3 / -14). |
| `SessionPhase.Flats` | `SessionPhase` | Phase ("Taking Flats" UI label), reused for panel + sky (dawn + dusk) + on-demand blocks. |

## Capture flow (Phase 1 -- panel/calibrator flats)

Runs in `RunAsync` after `ObservationLoopAsync` on **normal completion only** (an abort/exception
skips straight to `Finalise`), and **before** `Finalise` warms the cameras -- so flats are taken at
the imaging setpoint temperature. Gated on `TakeFlatsOnSessionEnd`. The same `TakeFlatsAsync` is the
on-demand entry point a future CLI/API surface calls.

Per OTA:
1. Close the cover (`MoveTelescopeCoversToStateAsync(Closed)`; `NotPresent` covers are a no-op).
2. Gate on a controllable calibrator panel (`GetCalibratorStateAsync != NotPresent`); else **skip with a
   warning**. Turn the panel on at `FlatCalibratorBrightnessPercent` of `MaxBrightness` and poll until `Ready`.
3. For each installed filter (or a single no-filter pass): switch + settle, stamp denorm, then run the
   auto-exposure loop (metering frames are measured + discarded) until `FlatExposureSolver` returns
   `Capture`; shoot `FlatsPerFilter` frames at the converged exposure.
4. Turn the calibrator off (cover left closed for `Finalise`).

**Output contract:** frames carry `IMAGETYP/FRAMETYP=Flat` plus the same denormalised metadata as
lights (filter, `CCD-TEMP`, gain, offset, binning, dimensions, sensor), written under
`Flats/<date>/<filter>/Flat/`. The path is cosmetic -- `StackingPipeline.ScanDataRoot` discovers them
anywhere under `DataRoot` and `MasterFrameBuilder` groups by `MasterGroupKey` (filter included). No
extra stacker wiring.

**Supported hardware:** any OTA whose `ICoverDriver` exposes a calibrator -- a flip-flat (motorised
cover *with* built-in panel: close then illuminate) **or** a standalone lightbox / fixed panel (panel
on; the close step is a graceful no-op). A motorised cover with **no** panel, or an OTA with no flat
device, is skipped.

## Capture flow (Phase 2 -- twilight sky-flats)

`Session.TakeSkyFlatsAsync(TwilightPeriod)` (`Session.SkyFlats.cs`) is the sky-flat orchestration, run
from **two independently-gated hooks** so both windows can be captured in one night (dusk is insurance
against a clouded dawn):

- **Dawn** (`TwilightPeriod.Dawn`): the end-of-session block dispatches here when
  `FlatSource == TwilightSky` (same `TakeFlatsAsync` hook + `TakeFlatsOnSessionEnd` gate as panel flats).
  The sky brightens -> exposures shorten -> the window closes for a filter when it is too bright at the
  minimum exposure.
- **Dusk** (`TwilightPeriod.Dusk`): a **new** `RunAsync` hook at session start -- after the initial device
  poll, **before** the wait-for-dark (so the sky is still in twilight) -- gated on `TakeSkyFlatsAtDusk`.
  It cools to the imaging setpoint first (so dusk flats match the light-frame temperature). The sky
  darkens -> exposures lengthen -> the window closes for a filter when it is too dim at the maximum
  exposure. Dusk flats run at whatever focus the focuser is at (pre-AutoFocus): a known focus-match
  tradeoff accepted for the cloud-insurance value.

Flow:
1. Open covers (`MoveTelescopeCoversToStateAsync(Open)`) -- opposite of the panel path.
2. **Coarse solar-altitude gate:** `VSOP87a.Reduce(CatalogIndex.Sol, ...)` gives the topocentric solar
   altitude; skip the whole run if the window has already passed in the terminal direction (dawn: sun
   already above `FlatSkySunAltitudeBrightDeg`; dusk: sun already below `FlatSkySunAltitudeDarkDeg`).
3. Slew near the zenith tilted toward the anti-solar sky (`BeginSlewToZenithAsync(distMeridian)` at
   Dec = site latitude; **west** at dawn / **east** at dusk by `FlatSkyMeridianTilt`) to minimise the
   twilight gradient across the frame, then **tracking OFF** so the field drifts and stars average out of
   the flat master's rejection (no dither slews needed).
4. Per OTA / installed filter, **re-meter every frame** (the sky drifts, so there is no converge-once):
   `SkyFlatExposureSolver.Decide(period, ...)` returns `Capture` (keep the in-tolerance frame, re-centre
   the *next* exposure against the drift), `Adjust` (discard, re-meter), `Wait` (pinned at a bound but the
   sky is ramping toward the target -- sleep `FlatSkySettleInterval` and retry), or `Stop` (this filter's
   window has closed; move to the next filter). The exposure is carried across filters as a warm start.
   The whole run is bounded by `FlatSkyMaxDuration`.

**Output contract is identical to the panel path** (`IMAGETYP/FRAMETYP=Flat` + light-frame denorm
metadata under `Flats/<date>/<filter>/Flat/`), so the stacker consumes sky-flats with no extra wiring.

## Capture flow (Phase 3 -- on-demand + manual panel)

The end-of-session hooks are for a fully unattended night. Phase 3 adds an **on-demand** surface so the
same routines can be triggered outside a session (e.g. a dedicated flat-panel session in daylight, or
catching a twilight window without imaging), plus a **manual-panel device** (`ManualCoverDevice`) for a
dumb, hand-switched panel -- modelled as a degenerate `ICoverDriver` (like `ManualFilterWheelDevice`) so it
flows through the ordinary calibrator path with no session branching.

- **`ISession.RunFlatsOnlyAsync(TwilightPeriod, ct)`** (`Session.FlatsOnDemand.cs`) is the shared entry
  point behind both the CLI and the API. It runs a self-contained cycle -- `SetPhase(Initialising)` ->
  `ConnectForFlatsAsync` -> `SetPhase(Cooling)` cool-to-setpoint -> `SetPhase(Flats)` dispatch ->
  `finally` `FinaliseFlatsAsync` (`SetPhase(Finalising)` then the terminal phase) -- with the same
  try/catch/finally shape (and abort/exception -> `Aborted`/`Failed`) as `RunAsync`, but **none** of the
  wait-for-dark / focus / guider-calibration / observation-loop stages. Sky flats that the mount prevents (it is parked and
  may not be unparked, or it lost its position) end it `Failed` with that for its reason; it read "Flats complete".
  - **"Complete" is every filter of every telescope with flats** (12.0). What is missing is collected where it is given up
    (`MissingFlats`: the cause, what it was for, what a person can do), since the run goes on with the next filter or telescope.
    A run that took none is `Failed`: "No flats were taken. It is too late for evening sky flats. They are taken until the Sun
    is 14° below the horizon, and it is 20° below the horizon now." One that took some stays `Complete`, with the
    rest in `FailureReason` ("30 flats were taken. The sky was too dark already for Ha, OIII. Start them earlier."), which the
    notes show as a warning and `tianwen flats` answers with exit code 2. A filter that has some of its frames is not missing.
    A night that takes flats does not ask: they are no reason to fail it, and the log has them.
  - **`ConnectForFlatsAsync`** connects only the flat-relevant device subset: each OTA's camera / focuser
    / filter wheel / cover (via the shared `ConnectTelescopeAsync`, extracted from `InitialisationAsync`),
    **plus the mount only for sky-flats** (slew + tracking) and **never the guider**. Configured site
    drives the mount sync + denorm stamp; the mount's own site is the fallback when the profile has none.
  - **`FinaliseFlatsAsync`** is a focused counterpart to `Finalise`: abort exposures, close covers, warm
    cameras, stop and park the mount with the same two routines (`StopTrackingAtEndAsync`, `ParkAtEndAsync`; a
    mount without goto is left as it was aimed) and disconnect it when connected, disconnect the OTA devices. Because it never
    touches the guider, it avoids the full finaliser's spurious "partial shutdown" report for devices a
    flat run never used.
  - Dispatch: `TwilightSky` calls `TakeSkyFlatsAsync(period)` **directly** so the caller-chosen dawn/dusk
    is honoured (`TakeFlatsAsync` would default to Dawn); `Calibrator` flows through `TakeFlatsAsync`.
- **Manual panel = a device** (`ManualCoverDevice` + `ManualCoverDriver`, `TianWen.Lib/Devices/`): a dumb
  hand-switched panel (e.g. an analog LED pad with a physical brightness knob) modelled as a degenerate
  `ICoverDriver`, mirroring `ManualFilterWheelDevice`/`Driver`. It reports `GetCoverStateAsync => NotPresent`
  (no flap), `BeginOpen`/`BeginClose` no-op, and `BeginCalibratorOn` reports the panel `Ready` on demand
  (trusting the user switched it on) with no analog-brightness control -- so the exposure solver does the
  levelling and misconfigured light fails the solver gracefully. Assigned to an OTA's cover slot, it runs
  through the **same** `Calibrator` path -- there is no `ManualPanel` source and no session branching.
  Registered via `AddDeviceType(uri => new ManualCoverDevice(uri))` in `AddDevices()` so a stored
  `CoverCalibrator://ManualCoverDevice/manual` URI round-trips through `DeviceHub.TryGetDeviceFromUri` (the
  resolution path `SessionFactory` uses). `ManualFilterWheelDevice` had the same latent gap (no keyed
  factory) and is now registered too.
- **CLI** `tianwen flats` and **API** `POST /api/v1/session/flats` are thin adapters over
  `RunFlatsOnlyAsync`; source/period strings map through the shared `FlatRunParsing`. Output contract is
  unchanged (`Flats/<date>/<filter>/Flat/`).

## Phasing

| Phase | Scope | Status |
|-------|-------|--------|
| 1 | Panel/calibrator flats: `FlatExposureSolver` + `TakeFlatsAsync` + config + `SessionPhase.Flats` + end-of-session hook + tests | **DONE** |
| 2 | Twilight **sky-flats** (dawn + dusk): `SkyFlatExposureSolver` + `TakeSkyFlatsAsync` + anti-solar zenith pointing (tracking off) + solar-altitude window gate + `FlatSource` dispatch + dusk `RunAsync` hook + config + tests | **DONE** |
| 3 | **On-demand surface** (`ISession.RunFlatsOnlyAsync` + CLI `tianwen flats` + `POST /api/v1/session/flats`) + **manual flat-panel device** (`ManualCoverDevice`/`ManualCoverDriver`, a degenerate `ICoverDriver` captured through the ordinary calibrator path; keyed-factory registered so it round-trips). | **DONE** |
| 4 | **GUI Flats mode** (`LiveSessionMode.Flats`): source selector + flats-per-filter + Start/Cancel, live preview of metering/capture frames, equipment 💡 add-Manual-Light-Panel, and a general session→UI **user-prompt channel** gated on the new `ICoverDriver.CanControlBrightness` capability. | **DONE** |

## Phase 4: GUI Flats mode in the Live Session tab (DONE)

Tracked by #849.

A **`LiveSessionMode.Flats`** entry on the Live Session tab, joining Preview / PolarAlign / Planetary via
the mode-pill dropdown. Since P6 of `docs/plans/hardware-in-the-server.md` (#936) the flat run is this computer's
node's: the tab starts it with the session tab's configuration (`POST /api/v1/session/flats`), knows it by its mirror's
run (`LiveSessionState.IsFlatRunGoingOn`) and never by `IsRunning`, so the tab keeps the preview layout and the mode
pill, and the per-frame `PollSession` mirrors the phase, the current activity and the captured frames into the preview.
(It was `FlatsBootstrapper` running `ISession.RunFlatsOnlyAsync` in the GUI's own process, gated on a `FlatsCts`.)

- **Side panel** (`LiveSessionTab.Flats.cs`, mirroring `.Polar`): setup form (illumination-source selector
  cycling Calibrator / Sky-dusk / Sky-dawn, a flats-per-filter stepper, a source hint, Start + Cancel) when
  idle; a phase pill + per-filter status line + Cancel while running. The `FlatIlluminationChoice` UI enum
  collapses `(FlatIlluminationSource, TwilightPeriod)` into one selector.
- **Live preview**: `Session.Flats.cs` publishes each metering + kept frame to the observable
  `LastCapturedImages` slot via `PublishFlatPreview` (ownership-transfer hand-off, mirroring polar's
  `onFrameCaptured`; low-rate, so the camera recycle pool is never starved), and sets a per-filter
  `_currentActivity` (`OTA n · <filter> · flat k/N`). Released in `FinaliseFlatsAsync`.
- **Equipment 💡**: a "+ Manual Light Panel" button appears next to `[Discover]` when an OTA Cover slot is
  the active assignment target (`AssignManualCoverSignal` → assigns the `ManualCoverDevice` URI via
  `EquipmentActions.ApplyAssignment`). The manual panel is not discoverable, so this is the explicit add.
- **User-prompt channel** (general, reused for darks later): `ISession.PromptRequested` +
  `SessionPromptEventArgs.Respond(bool)` + `Session.RequestUserConfirmationAsync` (headless callers
  auto-proceed when unsubscribed). The flat routine prompts **only** when a calibrator is present but the
  driver reports **`!CanControlBrightness`** (case D, a hand-switched manual panel: "switch it on, then
  Continue"); declining skips that OTA. Driver-controlled panels never prompt. GUI side: the prompt lands in
  `LiveSessionState.PendingPrompt`, renders as a centred overlay (`RenderSessionPrompt`, Continue/Cancel +
  Enter/Escape), and `RespondSessionPromptSignal` forwards the answer.

**Cover-capability model** (from the four hardware cases): the two axes are independent -- the **motorised
cover** axis is queried via `GetCoverStateAsync == NotPresent` (no flap → C, D), and the **brightness
control** axis is the new `ICoverDriver.CanControlBrightness` (default `true`; `false` only for
`ManualCoverDriver`). Flats prompt on `!CanControlBrightness`; a future **dark-frame** flow will prompt on
`CoverStatus.NotPresent` ("cover the scope") using the **same** `RequestUserConfirmationAsync` channel.

**One-path helpers (shared by the calibrator AND sky paths):** `ResolveFilterPositions` +
`PrepareFilterForFlatsAsync` (filter switch + denorm stamp), `CaptureFlatFrameAsync`,
`MeasureFlatLevel`, `WriteFlatToFitsFileAsync`; `RunFlatsOnlyAsync` additionally reuses the
`AllocateObservableState` + `ConnectTelescopeAsync` of `RunAsync`. Device kind is invisible to
`TakeFlatsAsync` -- flip-flat, driver panel and manual cover all flow through the same calibrator path
with no branching.

**The Equipment button carries no glyph.** "+ Manual Light Panel" is a plain text button; the light-bulb
is the **Live Session sidebar icon for Flats mode**, not a decoration on that button.

**Deferred within Phase 4:** live-thumbnail publishing for the **sky-flat** path (it already shows a status
line; only the calibrator path publishes frames so far); the **dark-frame** capture flow itself (the prompt
channel + capability are in place for it); and a per-filter progress *bar* (the status line is text-only,
since flats don't flow through `TotalFramesWritten`).

## Tests

- `FlatExposureSolverTests` (12) -- panel convergence under the linear panel model, both clamp directions,
  every fail mode (too-bright-at-min / too-dim-at-max / out-of-brackets), and the near-zero
  divide-by-zero guard.
- `SkyFlatExposureSolverTests` (10) -- in-tolerance capture with a re-centred next exposure, recoverable
  adjust, and the direction-aware wait/stop classification (dawn too-dim -> Wait, dawn too-bright -> Stop,
  dusk too-bright -> Wait, dusk too-dim -> Stop), clamp + near-zero guard.
- `SessionFlatsTests` -- calibrator orchestration: 4 filters x N flats written into `Flat` frame-type
  folders, calibrator off + cover closed afterwards; the no-calibrator skip writes nothing; a
  **`ManualCoverDevice`** assigned to the OTA writes flats through the **same** calibrator path (proving no
  branching); and the **on-demand `RunFlatsOnlyAsync`** happy path connects -> cools -> captures ->
  finalises to `SessionPhase.Complete` with the expected frame count. One that takes none (no panel, a panel that does not
  connect, that nobody switched on or that stays dark) is `Failed` and says why.
- `ManualCoverDriverTests` (4) -- the manual panel as a degenerate `ICoverDriver`: cover `NotPresent` +
  no-op flap, calibrator `Ready`-on-demand then `Off`, `MaxBrightness` 255, and the keyed-factory
  round-trip through `IDeviceHub.TryGetDeviceFromUri`.
- `FakeCoverCalibratorDiscoveryTests` (4) -- the fake cover/calibrator is discoverable and models both a
  flip-flat and a flap-less driver panel (`hasCover=false` -> `NotPresent`, calibrator still cycles).
- `SessionSkyFlatsTests` -- sky-flat orchestration: dawn + dusk each write 4 filters x N flats into
  `Flat` folders with tracking off; the window-already-past gate skips without writing; and a run by hand that took none, or
  not for every filter, says so. Shares
  `[Collection("Flats")]` with `SessionFlatsTests` so the shared-output-folder tests run sequentially.

## The session-to-UI user-prompt channel (moved out of CLAUDE.md, 2026-08-20)

General mechanism, used by flats now and darks later. The unattended default is the load-bearing
part and the reasoning for it is kept in full.

- **Session→UI user-prompt channel (general; flats now, darks later).** `ISession.PromptRequested` +
  `SessionPromptEventArgs.Respond(bool)` + `Session.RequestUserConfirmationAsync`. A subscriber (the GUI)
  awaits the user's Continue/Cancel, bounded by the session token (cancel → decline). **With no subscriber
  the session answers `SessionConfiguration.UnattendedPromptResponse`, which defaults to `Decline` -- it
  skips the gated step rather than proceeding.** Proceeding would assert a *physical* act ("the panel is on",
  "the scope is covered") that demonstrably nobody performed; flats survive that lie only because
  `FlatExposureSolver` fails the metering, and a dark-frame prompt has no such backstop -- light-leaked
  darks would be written as valid calibration. Blocking forever is equally unsafe: the await sits inside
  `RunAsync`'s try, whose finally parks the mount / warms cameras / closes covers, and a prompt nothing
  answers never returns (it does not throw), so the rig would sit exposed at dawn. **Operator-invoked** flat
  runs (`tianwen flats`, `POST /api/v1/session/flats`) therefore opt into `Proceed` in their own config --
  a human asked for the run and may have switched the panel on before walking back inside. Prompts also
  carry `RequiresPhysicalPresence`, so a UI can warn that answering from elsewhere asserts something the
  operator cannot see (it crosses the wire on `PendingPromptDto` for exactly that reason). GUI: `LiveSessionState.PendingPrompt` → `RenderSessionPrompt` centred overlay
  (Continue/Cancel + Enter/Escape) → `RespondSessionPromptSignal`. The **cover-capability model** has two
  independent axes: the motorised-cover axis is queried via `GetCoverStateAsync == NotPresent`, and the
  brightness axis is the new **`ICoverDriver.CanControlBrightness`** (default `true`; `false` only for
  `ManualCoverDriver`). The flat routine prompts **only** on a present-but-`!CanControlBrightness` calibrator
  (case D: hand-switched panel → "switch it on, then Continue"; declining skips that OTA); driver-controlled
  panels never prompt. A future dark-frame flow reuses the same channel gated on `CoverStatus.NotPresent`
  ("cover the scope"). Pinned by `SessionFlatsTests` (prompt Continue/Cancel + both unattended
  policies) + `ManualCoverDriverTests` (`CanControlBrightness`) + `EventBroadcasterPromptTests` (the hosted
  hold/liveness rules).

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Flat-Frame Acquisition (automation) (from CLAUDE.md)

`Session.TakeFlatsAsync` (`Session.Flats.cs`) is the automated end-of-session flat block: runs after
`ObservationLoopAsync` on normal completion only, before `Finalise` warms the cameras, gated on
`SessionConfiguration.TakeFlatsOnSessionEnd`. Same routines reachable on-demand via
`ISession.RunFlatsOnlyAsync` -> CLI `tianwen flats` / `POST /api/v1/session/flats`. Capture flows, the
exposure solvers, the cover-capability model, the GUI mode, config knobs and every test:
this document. What bites before you open it:

- **`SessionConfiguration.FlatSource` has exactly two values**, `Calibrator` (default) and
  `TwilightSky` -- a manual hand-switched panel is NOT a third one, it is a `ManualCoverDevice`
  captured through the same `Calibrator` path.
- **The GUI surface is a MODE on the Live Session tab, not a tab** (`LiveSessionMode.Flats`). The flat run
  is the node's (P6), started with the session tab's configuration; the view knows it by its mirror's run
  (`LiveSessionState.IsFlatRunGoingOn`), never by `IsRunning`, which a flat run does not set. That is exactly
  why hardware guards ask `DeviceOwnershipGate` and never a UI flag (see Device Ownership).
- **Native Gemini FlatPanel Lite driver** (`AddGemini()`): an ASCOM-free serial `ICoverDriver`. Wire
  spec + its two silent traps: `docs/architecture/gemini-flatpanel-lite-protocol.md`.
