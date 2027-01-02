# CLAUDE.md

Guidance for Claude Code in this repository. **This file holds the rules that bite; the reasons, measurements and
incidents live in the doc each section names.** Every section here has its former text, in full, in that doc under
"Moved from CLAUDE.md, `<date>`" unless the doc already held it. Open the doc before changing what a rule names. A
comment or doc that cites a `CLAUDE.md` section by a name not found here means a former section:
`docs/architecture/claude-md-sections.md` says where each one's text is now. **A new rule goes into its doc in full
and here in one line.**

- Use extended thinking when analyzing bugs, designing architecture or refactoring.
- `python`, not `python3`; `pwsh`, not `powershell`.
- Line endings are LF everywhere (`.gitattributes` `* text=auto eol=lf`, `.editorconfig`). Never hand-convert a file; a file that shows as
  modified with an empty diff is a stale stat entry.
- **Exit codes 127 and 13x from GUI / CLI / Server processes mean the .NET process crashed.** Read the stderr log
  (`gui-stderr.log`) for the exception before concluding anything.

## Project Tracking

Full rules: `docs/architecture/project-tracking.md`.

- **The backlog is GitHub issues**, never a file. Labels `area:*`, `bench`, `needs-triage`, `from-todo`; priority is the
  organisation's Priority issue field, never a label. Never write an open `- [ ]` into `TODO.md` or `docs/todo/`.
- **Close an item through the PR that does it** (`Closes #n`).
- **Issue and plan link both ways, to the section:** the issue links a heading anchor on `main`, the plan names the issue
  at that section. A plan with open work has a milestone of the same name; a PR carries the milestone of the plan it
  advances. `tools/plan-issue-report.py --strict` (the `plan-report` skill and workflow) checks it.
- **A doc never cites a commit by hash** (PRs squash-merge). Cite the commit subject in quotes, a tag, or a PR or issue.

| File | Purpose |
|------|---------|
| `docs/plans/summary.md` | Status of every plan |
| `docs/plans/*.md` | Per-feature plans: the design and the why |
| `docs/architecture/*.md` | One deep-dive per subject (`ls docs/architecture/` is the index) |
| `docs/designs/<issue>/` | A design's screens, on main; a change to it alone skips CI (`docs/designs/README.md`) |
| `TODO.md`, `docs/todo/*.md` | The DONE archive only |
| `docs/known-limitations.md` | Root causes; read before "fixing" a suspected bug |
| `CHANGELOG.md` | One section per `MAJOR.MINOR`, added in the same commit as a version bump |

Skills are in `.claude/skills/<name>/SKILL.md`. The `chrome-review` agent runs in CI on every non-draft PR that touches
a UI project's `.cs` or `.razor` and fails the check on a high-confidence finding; run `/chrome-review` before marking a
PR ready.

## Project Overview

TianWen is a .NET 10 library for astronomical device management, image processing and astrometry, published as
`TianWen.Lib` on NuGet plus AOT binaries. The devices it drives and the tree of `src/` (under "Solution Structure"):
`docs/architecture/project-tracking.md`.

- Eight projects set `PublishAot` (`tianwen`, `tianwen-server`, `tianwen-ascomhost`, `tianwen-gui`, `tianwen-fits`,
  `tianwen-edit`, `tianwen-mcp` and `TianWen.Shell.Thumbnails`, the Explorer thumbnail handler);
  **only `tianwen`, `tianwen-server`, `tianwen-gui`, `tianwen-fits` are release assets**
  (`.github/workflows/dotnet.yml`; a new one needs its upload steps there).
- **An x64 program we publish is made for processors with SSE4.2** (`x86-64-v2`, `src/Directory.Build.targets`), no less and no more. What a released program costs is
  timed on a published one, never on a build (`docs/architecture/sibling-builds-and-releases.md`, "What processor an x64 program asks for").
- **A program another one starts ships beside it** (`src/ExeBeside.targets`, `<ExeBesideThis>`); never find a sibling's
  build output by walking up to the solution.

## Build & Test

```bash
# from src/
dotnet build
dotnet test
dotnet test TianWen.Lib.Tests --filter "FullyQualifiedName~Catalog"
```

**Tests run on Microsoft.Testing.Platform, not VSTest** (opt-in and the SDK floor in `global.json`). `--filter` is
unchanged; the VSTest `--logger` and `--blame-*` options fail the run. Their replacements, and the two suites that have
the dump and TRX ones: `docs/architecture/testing.md`.

**A whole suite is CI's to run, not a workstation's**: locally, build the test project and run the tests of the change
by `--filter`; the PR's checks are the full run. A whole local run needs the owner's ask or an intermittent failure to
hunt. On a computer that is also in use, run them through `tools/run-capped.ps1`, a hard memory limit (`docs/architecture/testing.md`).

**A build outside CI runs no code analyzers** (#3031; they were three quarters of `TianWen.Lib`'s compile). CI's `build` does; ask for them
with `-p:RunAnalyzersDuringBuild=true` (`docs/architecture/testing.md`).

Packages are versioned centrally in `Directory.Packages.props` (at the repo root), never in a `.csproj`.

## Sibling Libraries and Releases

Full rules: `docs/architecture/sibling-builds-and-releases.md`. A release is one edit of `<VersionMajorMinor>`; a
version literal in a csproj or workflow is a regression.

- In-house libraries (`DIR.Lib`, `SdlVulkan.Renderer`, `Console.Lib`, `FITS.Lib`, `FC.SDK`, `ZWOptical.SDK`, `QHYCCD.SDK`,
  `Fonts.Lib`, `SER.Lib`, `Lzip.Lib`, `Serial.Lib`, `USB.Lib`, `LAN.Lib`, `Node.Lib`, `WebGl.Renderer`, `AppShell`,
  `TianWen.DAL`, `Codecs`) are sibling clones at `../<repo>`.
- **One property, `UseLocalSiblings`, switches all of them to ProjectReference, and only when EVERY sibling folder exists
  under its repo's current name**; override with `-p:UseLocalSiblings=false`. CI always uses packages.
- A sibling is one `SiblingReference` line in the csproj (never a paired ItemGroup), also in the `Exists(...)` list
  (unchecked) and in `open-vs.ps1` (`LocalSiblingsListsTests`).
- No CPM opt-outs in `src/`. Never a local nupkg feed or `dotnet pack` to skip a release: commit, push, wait for NuGet.
- `TianWen.UI.Web` is in `TianWen.slnx`; only `.E2E` stays out (run it explicitly).
- A new CI job that builds or publishes needs both halves of the `VERSION_PREFIX` hand-off and `DOTNET_NOLOGO: 1`.

## Testing Conventions

Full rules: `docs/architecture/testing.md`, `docs/architecture/session-test-harness.md`.

- xUnit v3, Shouldly, NSubstitute. Test data is embedded under `Data/`. **No reflection in tests**: add an `internal`
  member.
- **A temporary folder comes from `TempFolders`**, never a bare `Directory.CreateTempSubdirectory`. Kept output and
  `TempFolders.Root` stay under the ORIGINAL temp (`TestRunTemp.Root`), never `GetTempPath()` after the redirect.
  `TIANWEN_KEEP_TEST_OUTPUT=1` keeps a dated output folder.
- **A test that drives a real GPU goes in `TianWen.Lib.Tests.Gpu`**, `[Collection(GpuCollection.Name)]`, its fixture from
  `OffscreenGpuFixtureBase`.
- **A thread stress test runs off CI** (`StressTestGate.SkipOnCi`) on threads of its own (`LongRunning`).
- **No test busy-spins** (no `SpinWait`, `SpinUntil`, `SpinOnce`): fix the order with a clock that notes it or a seam (`NoTestBusySpinsTests`).
- **A wall-clock latency bar is opt-in** (`TIANWEN_TIMING_TESTS=1`, `TimingTestGate`, `TimingCollection`) and never widened.
- **A test of 30 s or more on CI is `[Trait("Category", "Heavy")]`**, tagged by measurement, never by guess.
- **A test makes its timers on `FakeTimeProviderWrapper`, never on a `FakeTimeProvider` two threads use** (its timer can
  be queued with no callback and kill the clock: `session-test-harness.md`).
- **A shared fixture plus an assertion about a FIRST write is an order dependency**: establish the precondition in the test.
- **A test that reads the star catalogue takes `SharedCatalogDB.InitAsync`** (`OneStarCatalogueForAllTests`); what the code asks often is a stand-in
  written by hand (`FakeCelestialObjectDB`), never a substitute, which keeps every call (#2895).
- **A zero-allocation bound is asserted on the least of several readings** (`AllocationReadings.Least`), never on one.
- **The web build's browser tests run in CI when started by hand** (`gh workflow run web-e2e.yml --ref <branch>`); a test opens the atlas through `AtlasPage`, for
  the page drops every press while its star tiles load (#3076).
- **Any test that drives a `Session` is `[Collection("Session")]`** (it calls `SessionTestHelper.CreateSessionAsync`).
- **A test class joins a collection only where its definition says what it guards** (`EveryTestCollectionSaysWhatItGuardsTests`, #2950): a collection runs its classes one after another.
- **No wall-clock timeout inside a test**: `[Fact(Timeout = ...)]` plus `TestContext.Current.CancellationToken`. A
  `Timeout` on a synchronous test does nothing. Never set `parallelAlgorithm: aggressive`.
- A fake-clock `SleepAsync` throws on a cancelled token; a guider's `StopCaptureAsync` returns only once its loop exited, so on a pumped clock the stop is pumped.
- Every test project carries `xunit.runner.json` AND copies it to the output. Diagnose a slow suite from one TRX, not reruns;
  what a test allocates from `TIANWEN_TEST_COST_FILE` (`docs/architecture/ci-test-times.md`).
- **A test shard in CI runs the program it was handed and restores nothing** (`dotnet test --test-modules`, #2896; same doc).
- **Drive a session loop with `FakeTimeProviderWrapper.PumpUntilCompletedAsync` and its progress probe**; never choose a
  step, never `SleepAsync(subExposure)` in a pump loop. **A test that guides a SkyWatcher mount also passes `clockHeld`**,
  over a `ClockPerDevice` hub (#2330).
- **The test clock stands still while the run computes** (`FlowAtWork`, #3023): `ExternalTimePump` is set in the test's own method, before the run is started; the pump refuses a run it cannot see.
- **A session test asserts what the run did, never how many lights or minutes of the test clock it took**: the clock runs on
  while a busy machine is late with the loop (`session-test-harness.md`).
- **A change under `training/` runs `python training/run_tests.py`** (CI's `test-training`, CPU only, required by `gate`). A check in
  `test_n2n_functional.py` is also given its fault and must see it; a tiny run goes through `script_run.run_script`, not a new process.
- **A long job handed to pilot prints `pilot: progress` and `pilot: state` lines**, worded only by `training/denoise/pilot_progress.py`, `training/denoise/pilot-progress.ps1` and `PilotJobProgress` (`training/README.md`, "Progress lines for pilot jobs").
- `TianWen.Lib.Tests.Simulators` is opt-in (`SimulatorGate`; `TIANWEN_ALPACA_SIM`, `TIANWEN_ASCOM_CI`, `TIANWEN_PHD2_SIM`) and skips, never
  fails, with no simulator: `docs/plans/device-simulator-ci.md`.

### Driving the GUI and the TUI unattended

Every mechanism: `docs/architecture/unattended-ui-driving.md`.

- **An agent starts an app local-only**: through `tools/start-app.ps1`, or with `TIANWEN_LOCAL_ONLY=1`.
- **A Debug app is found by the inspector sidecar's `list_instances`**, never a port read off a log. Release has no inspector.
- `ProfileData.SiteLatitude/Longitude` must match the mount URI's. Anchor the clock with `TIANWEN_NOW` to a real night
  at that site. `StartSession` needs at least one pinned target.
- **Ground truth for telemetry is the NODE's log** (`%LOCALAPPDATA%/TianWen/Logs/<date>/Server_*.log`), not the GUI mirror.
- Use `render_liveness`, not a screenshot, to decide whether the render thread is stuck. `validation_report` with zero
  messages is evidence only when `active` is true.
- A terminal reads back as text (`screen` / `row` / `cell`); the modifier parameter is `mods`.
- A `tianwen-fits` behaviour test goes through `ViewerE2E` at DPI 1 and 1.5; a new host step goes into
  `StandaloneViewerHost`, never `Program.cs`.

## Coding Style

`src/.editorconfig` enforces it. 4 spaces, LF. File-scoped namespaces in new files; match the file you edit; never churn
one form to the other. Primary constructors for DI. Target-typed `new(...)` where the type is apparent. Expression bodies
for properties and one-line methods. `I` prefix, PascalCase, `_camelCase` private fields.

## Architecture

General coding rules in full: `docs/architecture/coding-rules.md`.

### Clock and logging

- `ILogger` and `ITimeProvider` come from `IServiceProvider`. A ctor with a non-generic `ILogger` silently gets `null`
  from DI: take `ILogger<TSelf>`.
- **`ITimeProvider.SleepAsync`, never `Task.Delay`** (`NoRawDelayInLibTests`). **A deadline is `ITimeProvider.CancelAfter(delay)`**, never
  `new CancellationTokenSource(delay)` (`NoWallClockDeadlineTests`).
- **`TIANWEN_NOW`** (ISO-8601, ideally with an offset) anchors the whole process clock to a simulated instant that then
  runs at real rate (`StartupTimeOverride`, wired once in `AddExternal`).
- **Every program hooks its unhandled exceptions once** (`UnhandledExceptionLog.HookForTheProcess`; with no file
  log, `UnhandledExceptions.HookForTheProcess` and a stderr writer; #1811, `EveryProgramLogsItsUnhandledExceptions`).
- **The file log writes on a thread of its own** (`FileLoggerProvider`, #541): a line is on disk after `Flush()`, not
  after `Log`. Code that ends the process by `Environment.FailFast` owes `FileLoggerProvider.FlushAll()` first; a
  test that reads a log file flushes first.

### Devices

Full rules: `docs/architecture/device-architecture.md`, `docs/architecture/device-ownership.md`, and one protocol doc per native serial
driver (a new native driver ships its doc in its first commit).

- Devices are URI-addressed (`DeviceBase`, `IDeviceSource<T>`, `IDeviceDiscovery`, `IDeviceHub`); query keys in
  `DeviceQueryKey`.
- **One driver per device; a driver's connect is all or nothing.** A connected device that does not answer is a transient
  THROW, an ASCOM one's too: what a driver lacks is found out at connect (`Answers`), and never on a poll.
- **Every vendor SDK call through `_deviceInfo` goes inside `using var sdk = EnterSdk();`.** A reopen or reset publishes a
  new cell (`PublishDeviceInfo`), never writes `_deviceInfo` in place.
- **Vendor native binaries live in `TianWen.Devices.Native`; only `tianwen-server` references it.**
- **A stored serial port is where the device was, not where it is**: a connect opens `DeviceBase.SerialPortToOpen`, the port
  that has its key now, never the URI's `port`; `SerialPortTakenException` reaches the user as it is.
- **A profile scan never probes a COM port**; a port that will not take bytes is given up (`HasAbandonedIo`); a Bluetooth
  port that cannot be an instrument is not probed (`SerialProbeExclusion`).
- **Every read on an `ISerialConnection` ends at its `ReplyTimeout`**; raise it for a reply that waits on motion, never
  make it infinite. Serial I/O is Serial.Lib's; closing is asynchronous (`TryCloseAsync`, `CloseInBackground`).
- **A device's fault is said with what USB did to it** (`UsbTroubleBeside`, the node's `UsbHistory`): a new line about a lost
  device or frame owes it, and a new device family on USB overrides `DeviceBase.CanBeUsbDevice`.
- **A mount is parked once it says so and no longer slews**: park through `MountPark.ParkAsync` (a run through
  `Session.SendToParkAsync`), which wait for both, never by `ParkAsync` alone (`driver-resilience.md`).
- **A run claims its devices from the hub** (`TryAcquireLease`, `DeviceLeaseSet`, `DeviceOwnershipGate`); every new kind
  of run owes the same. Read `Driver` only after `ConnectAsync(hub)`. Reads are never leased.
- **Never guard hardware access on a UI flag**: ask `DeviceOwnershipGate` and show its refusal. `DisconnectAsync(force:
  true)` is for process shutdown only.
- **Stopping the rig is one order, `RigShutdown`; quitting is one rule, `AppQuit`.** Never queue a camera warm-up beside
  a run's cancel.
- **Alpaca** (`AddAlpaca()`) is the cross-platform device source. Camera frames use binary `application/imagebytes`,
  whose wire order is column-major in image terms (`AlpacaImageBytes.DecodeChannel` transposes).
- **Secrets are never on a device URI or in the profile JSON**: `ICredentialStore`, keyed `{deviceId}/{settingKey}`. A
  masked `DeviceSettingDescriptor` routes to the store through `DeviceSettingHelper.Commit`. The file store is used on
  any OS under `TIANWEN_DATA_ROOT`.

### Plate Solving

Full rules: `docs/plans/plate-solver-performance.md`.

- **A `WCS` is in detected-centroid coordinates, 0-based, everywhere in memory.** Never subtract 1 from `SkyToPixel`,
  never write CRPIX by hand (`WriteToHeader` / `FromHeader` are the only conversions). On screen, a frame coordinate lands at
  `origin + (x + 0.5) * zoom` through `WcsAnnotationLayer.ImageToScreen` / `ScreenToImage` and nothing else.
- **A header hint is `OBJCTRA`/`OBJCTDEC` before `RA`/`DEC`** (CRVAL first); `WCS.FromHeader` and
  `Image.Fits.ParseTargetCoords` must agree.
- **No light that is properly exposed and free of cloud may fail our own solver**, whatever its header leaves out or states wrong (the owner's rule;
  `ArchiveSolveSurvey` asks it of the archive): nothing refuses a frame for want of a place or a scale. A caller's `searchRadius` is a limit, never a hint, and one that
  has seconds only gives one (`CaptureResult.SearchRadiusDeg`): a look over the whole sky that finds nothing takes 8 to 14 s of processor time.
- A remembered parity (`SolveHintCache`) is a hypothesis budget, never a skip. The quad seed answers where the frame is,
  never a solution, and so do a frame's stars alone (`StarPatternFinder`: the whole sky, any scale). `MinSampledFwhmPx` only un-does a bin.
- **An external tool never outlives the call that started it** (`BoundedProcess.WaitForExitOrKillAsync`), and a solver is asked whether it is there only when its turn
  comes (`PlateSolverFactory`), a question that runs on when its caller stops waiting.

### Sky objects, planner, atlas

- **Comets, meteor showers: never in `ICelestialObjectDB`.** Each consumer augments at its own layer
  (`ICometRepository`; `docs/plans/comet-ephemeris.md`, `docs/plans/yearly-planner.md` section E).
  - A failed Horizons fetch is remembered (`ApparitionRetryCooldown`). JPL sends no CORS headers: the browser bakes both
    hosts. **A request timeout is not a cancellation**: filter on `ct.IsCancellationRequested`. **A comet is asked for
    through `HorizonsComet.Command`** (`NOFRAG`, or a broken-up comet is a list and no orbit, #3037).
  - A shower's peak is the Sun reaching its solar longitude (`MeteorShowerCalendar.PeakNear`); its identity is the
    `CatalogIndex`; a night is judged at `MeteorShowerNights.NightInstant`; the atlas draws and hit-tests through
    `SkyMapState.ShouldDrawShowerRadiant`.
- **Planner pins** (`docs/architecture/planner-pin-identity.md`): **a proposal always produces exactly one row, and a
  solar-system body's identity is its `CatalogIndex`, never the `Target` value.** Match through
  `PlannerActions.IsSameObject`; `GetFilteredTargets` never drops a proposal.
- **A Wikipedia link is the article the bake verified** (`ICelestialObjectDB.TryGetArticle`); an unverified object gets
  no link. A link opens only where the host wired `InputRouter.OpenUrl`. `docs/plans/object-imagery.md`.
- **Atlas hover and click come from one resolver** (`SkyMapSearchActions.TryResolveHit`); only a changed answer asks for
  a frame (`HoverFrameRequests`); a cell is walked through `IRaDecIndex.EnumerateCell`; layer gates go through
  `OverlayEngine.PassesLayerFilter`. `docs/plans/in-app-sky-atlas.md`.
- **Smart framing** (`FramingGrouper`, `FramingPlanner`; `docs/plans/smart-framing.md`): sensor specs live in the profile
  JSON, never the camera URI. **A change to the SIMBAD merge logic bumps `SimbadMergeSnapshot.AlgorithmVersion` and
  re-runs `tools/precompute-simbad-merge.ps1`.** `OpenNgcCorrections` is the one place a wrong row is fixed. No external
  `lzip` binary (`tools/lzip-util.ps1`).
- **Night calendar** (`docs/plans/night-calendar.md`): one multi-day forecast serves the planner band and the calendar;
  every verdict goes through `NightVerdict.For`; every Open-Meteo hourly array is nullable per element; a night is its
  evening date; one widget on every host.

### Session

Full rules: `docs/architecture/session-invariants.md`, `docs/architecture/driver-resilience.md`,
`docs/plans/mount-safety-limits.md`, `docs/plans/gss-parity-audit.md`.

`Session.RunAsync`: initialise, wait for twilight, cool, rough focus, autofocus, calibrate guider, observation loop.

- **Single mount, many OTAs**: branch or re-order logic treats the OTA set as one unit.
- A failed run carries `ISession.FailureReason` (`SessionFailedException`). Init connects are fail-fast.
- A mount that cannot goto is pointed by `PointWithoutGotoAsync` only.
- **A goto or Home never unparks a mount** (`MountGoto.IsParkedAsync`); a run may, behind
  `SessionConfiguration.UnparkMount`, at its first move. Going home is `DeviceOperations.GoHomeAsync`.
- **Guider calibration slews to HA -0.5h, EAST of the meridian.**
- The loop waits for `ScheduledObservation.Start - ScheduledStartLeadTime` on the MOUNT clock.
- **A run keeps each camera at one gain and one offset**: the observation's, else the run's, else the profile's; where nobody asked nothing is sent, and what the camera stands at is kept. Every exposure of a run but the rough focus's starts through `Session.StartRunExposureAsync`; an unknown gain is null, never 0 (`CameraGainExtensions`).
- **A started exposure's frame is pending until it is fetched, saved or lost**; every fetch of the imaging loop's frames is `Session.FetchFrameAsync`; an idle camera whose picture fails to fetch `MaxFailedFetches` times loses that frame (#2706).
- **Never re-introduce an HA-only meridian flip check** (`MeridianFlipDecision.DecideFlipAction`). Where the pointing
  state is `Computed`, whether a flip happened is read off the image (`MeridianFlipVerification.FromSolves`).
- **No astro-dark is a fallback, never a throw** (`ObservationScheduler.CalculateNightWindow`).
- **Focus-drift refocus is a trend** (`FocusDriftDetector.EstimateTrendHfd`): the LSQ divisor is the included-sample
  count, the window clears on a drift refocus and a target change, one baseline per `AcquisitionSetting`.
- **A light judged cloud as it lands is a suspicion, never a reject** (`MAYBE_CLOUD_`, `LiveCloudJudge`,
  `Session.RecordLatestLightCloud`).
- **Whether the sky is clear again is asked of starlight, never of a count of stars** (`Starlight`), against the target's clearest light
  (`ClearSky`), never its newest. What stops the guiding waits for the frames under way (`WaitsForFramesUnderWay`).
- **A wait of more than seconds over a tracking mount sleeps through `SleepWatchingTheRigAsync`**: the poll is what keeps the mount's limits. One that looks
  at nothing (dark, a gap between targets) rests the mount (`WaitAtRestAsync`).
- **What keeps exposures from starting is `holdExposures`**: they start at the top of the imaging loop's pass, so leaving a pass early holds none back.
- **A run's mount is set going in one place, `Session.Goto.cs`** (every goto by `GotoAsync`, the tracking by `EnsureMountTracksAsync`; `OnePlaceSetsTheMountGoingTests`):
  it asks last thing whether the mount has ended the run (`MountEndsTheRun`), so no caller does.
- **Mount limits are not the meridian flip** (`MountLimits.Evaluate`): horizon keys on hour angle; only a measured or
  session-verified pointing state may drive the meridian test; `alreadyActed` latches; config is on
  `ProfileData.MountLimits`; a limit routes to `ImageLoopNextAction.LimitReached`; a mount that stops tracking unasked is
  a limit event. `default(PointingState)` is `Normal`: place a test mount by sync. `MountLimitWatcher` enforces with no
  session running. A goto is judged on its way only where the RA axis is read, a mount at rest past its limit is left alone, and the stop is
  `MountLimitAction`, which ends the goto first.
- **A guide pulse is two methods**: `StartPulseGuideAsync` starts and returns; `PulseGuideAsync` starts and waits, for the pulse's end
  when it is cancelled too: a mount refuses its next command during one. A test of the non-blocking starter needs `ExternalTimePump`
  and a `[Fact(Timeout=...)]`. A driver that times a pulse itself holds it through `PulseHold.RunAsync`: the timer is armed before the
  caller is told (#2330).
- **Every hot-path driver call goes through `Session.ResilientInvokeAsync`** with a preset (`IdempotentRead`,
  `NonIdempotentAction`, `AbsoluteMove`). A lost exposure throws nothing: `DALCameraDriver` gives it up itself.
- **A failed read is an unknown, never "arrived", "not parked" or "stopped tracking"** (`PollDriverReadOrNullAsync`; outside a run
  `ReadStatusAsync`). A mount or a camera that gives no sign of life for five minutes ends the run (`PollSignOfLifeAsync`).
- **A run opens a device again in one place, `Session.OpenAgainAsync`**, and only where its connection is gone (`ConnectionLost`), never for a missing reply: such a
  driver stays connected and fails what it is asked (`ThrowIfConnectionLost`). Where a mount points and what a focuser counts is looked at before it is used, and a
  connect moves nothing: a goto that was under way is forgotten, and whoever sent it sends it again.
- **A run ends through `Session.EndIn`, after its finaliser**: one that leaves its mount for a person to look after did not complete, and says so beside its own reason.
- **A run commands its guider only through `Session.Guiding.cs`**: one that is gone is waited for before a slew, and is never the end of the night by itself.
- **A command is done when the device says so.** The SkyWatcher driver sends each up to three times, then throws (`SendCommandVerifiedAsync`): a hiccup is
  made good, a loss is heard of. The start of a goto is never repeated blindly (`docs/architecture/skywatcher-protocol.md`, "A command that is lost").
- Canon: every announced object goes through one queue; mirror lockup is per exposure.
- Backlash is inferred from each autofocus (`BacklashEstimator`). Polar alignment is one routine, `PolarAlignmentRun`,
  ended by cancellation (`docs/plans/polar-alignment.md`).
- **Flats** (`docs/plans/flat-frame-automation.md`): `FlatSource` has two values; flat matching is by FITS headers, never
  the path; the GUI surface is a mode on the Live Session tab; with no prompt subscriber the session answers `Decline`; what
  gives up a filter or a telescope adds to `_missingFlats`, or flats started by hand end as complete without them.

### Deep-Sky Stacking (`TianWen.Lib.Imaging.Stacking`)

Full rules: `docs/architecture/stacking-render-pipeline.md`; comets: `docs/plans/comet-integration.md`. Separate from
the planetary stacker.

- **Output:** linear is FITS (full frame and `_autocrop`); display outputs are always the autocrop, rendered by
  `MasterPostProcessor`. A written master is [0, 1] with true labels (`ScaleFloatValuesToUnitCeiling` into new planes).
- **Never take a whole-frame statistic over a CFA mosaic.** A NaN in a rejection column disables rejection
  (`PixelRejection.MarkAbsent`).
- **A bad-pixel mask judges a photosite against its same-colour neighbours** (`BadPixelDetection`); no known defect is a
  star (`FrameRegistration.DetectAsync(knownBad:)`), and a stack that demosaics repairs it in every frame first (`AdoptOntoCanvasAsync(knownBad:)`, #453).
  A night that no dark fits reads its hot photosites off another dark of its camera, never subtracted (`BestDefectDark`). The flat recipe is in `InputSetFingerprint`.
- **A light that its brightest stars do not place is tried again with more of them and stacked where it shares a third of its picture with the reference; every place is held against
  all of its stars** (`FrameRegistration.MoreQuadStars`, `LeastInCommon`, `IsBorneOut`, `Confirm`; #1543).
- **A mosaic is one stack** (`--mosaic`, `StackingPipeline.Mosaic.cs`; `docs/plans/wcs-reprojection.md`): a light's place on its canvas is `LightPatches`, never one matrix; a panel is judged
  and combined by itself, all of them drizzled or none, and `MosaicJoin` alone makes them equally bright and high.
- **Whether a night moved is how many of its frames show the sky in one place** (`BadPixelAccumulator.InOnePlace`), never how far they spread; whether its colour lights are drizzled (from 5 on) is how
  they would feed the cells (`DrizzleCoverage`, #2787): hardly one from one photosite alone, and red and blue from at most 0.35 px beside the middle, to which each cell's light is put back (`DrizzlePlaces`); else held MHC (`StackingOptions.DefaultDebayer`). Of 5 to 29 a sample is judged by what the other frames gave nine cells (`DrizzleClip.WithNeighbours`).
- **A light goes into a drizzle at the contrast that its stars show, never its sky, and counts by its noise there** (`SharedContrast`, #2787): neighbouring cells are fed by different lights.
- **What lies on the sensor for a part of a run (dew) has no data in the lights that show it** (`SensorDroplets`, carried by `Calibrator.Covered`, #2573): every reader of a light after registration calibrates
  through that calibrator. Where no other light shows that sky the stack has a hole, NaN and never 0 (`CoveragePlane.MarkWhereNoLightReached`).
- **A light loses as much of its dark's unevenness as it says it has** (`DarkWarmth`, carried by `Calibrator.Warmth`, #455), never what a header's temperature would make of it.
- **A light is left out for being worse, never for being the least good of many alike** (`FrameQualityFilter.LeastSpread`): at the default cut its stars' width and length are forgiven a tenth, but not their number, for missing
  stars have something before them. A mosaic's panel goes by its own night (`AllPanelsCountFor`).
- **A cached master is taken only where it states its frames, what is in them and a flat's pedestal** (`MasterFrameBuilder.IsBuiltFrom`), never by
  its file name; two cameras never share one (`MasterGroupKey.Camera`).
- **A frame's kind is its own word, else its folder's name's, and the scan says which** (`FolderFrameKind`, `ScanFramesAsync`); no reader of the
  scan guesses a kind of its own.
- **A flat is chosen by its filter, its telescope and its days from the lights, never by its temperature; one at another f-number counts as 120 days further off, a folder's name before the card (`FocalRatio`)** (`CalibrationResolver.FlatRank`, the
  bake's and the stack's one order, #590), **and one of another known filter is never taken** (`CalibrationResolver.StatesAnotherFilter`).
- **Another program's finished master is a candidate of its own, taken as it is and never combined with raw frames** (`FinishedMaster`,
  `MasterSet.IsFinished`, #682): its scale and its colour pattern are the raw frames', never its own cards'.
- Never re-ingest our own outputs. A light's `CALSTAT` is a read guard.
- **A stack, its maps and a calibration master name the program that wrote them** (`SWCREATE`: the writer, then `BuildInfo.Program`, #3017), and so does a new writer; the card decides nothing.
- **Colour planes are placed on green per frame through `Image.ChannelOffsets`**, never measured elsewhere: by a shift, the frame's, and by how much larger
  the lens draws a colour, the run's (`ColourMagnification`, #2916). It is read off all the stars together (`ColourSums`); no star is left out for what its
  red or blue says.
- **A frame's sky comes off place by place before a clip or a drizzle's deposit, and the master is given one level back** (`FrameDrift`, `LocalSky`),
  or neighbouring rows are means of different skies; past the place where some frames end the sky that all have together goes on (`SharedSky`); a frame with
  something before its sky is left out of the whole block (`SkyClip`), never levelled and kept; a stack's stripe is read block by block (`PixelStripes`),
  never by one median over it (#2815).
- **Several lights are measured at once, and what they say is added up in the lights' own order** (`StackingPipeline.MeasureLightAsync`, `SideBySide`): what reads one
  light looks at no other and writes nothing shared, and a loop it may reach goes through `ParallelFor`, which keeps to that light's threads. A drizzle prepares its frames
  the same way (`DrizzleStrategy`): what one frame says for all of them is taken in the loop (`LocalSky.Of`), and a photosite is put on the level as it is deposited
  (`IDropLevel`), never in a plane of its own. A stack that is not drizzled asks for its frames by number, several at once (`IntegrationJob.WarpedFrameAt`), and owns and releases each; which of them the memory took is no part of the picture (`StagedStrategy`).
- **Whoever adds a drizzle up, the sums are the processor's to the bit** (`IDrizzleAdder`; the card's is `TianWen.Compute`): a formula both use is written once, in `DrizzleMath.cs`, with
  `product(a, b)` for every product that something is added to, and no division or root; the device (`StackingOptions.Device`) is in no step's key. A sum over a frame's sky is eight
  partial sums in one order (`PlaneSamples.Sum`).
- Calibration is grouped by temperature run; a flat run is its folder, without a pause of more than 18 h (`FlatRuns`). The archive scan is one function,
  `SessionDiscovery.ScanAsync`.
- A captured non-light says so in `IMAGETYP`; never widen a consumer's filter to admit one.
- **Render model:** one SPCC white balance, then each plate self-stretches. An enhance solves it on the linear master
  first and applies the fit into the pixels (`ColourCalibration.Applied`, `WBAPPLD`). A balance measured from the stars counts through any
  filter; one guessed from the sky never does behind a line filter (ADR-14). The filter-curve matcher never answers with a brand.
- **How a picture gets its colours is the person's choice and is stated on the file** (`PictureColours`, `ColourWhite`; `COLOURS`, `WBWHITE`), resolved in
  `ResolveAuto` alone; it changes no linear pixel.

### Planetary (`TianWen.Lib.Imaging.Planetary`)

Full rules, measurements and what was measured and NOT adopted: `docs/plans/planetary-restoration.md` ("Rules in full"),
`docs/plans/planetary-stacking.md`, `docs/plans/live-planetary-capture.md`. **Read them before changing a default.**

- One finalize (`PlanetaryMaster`), one best stack (`PlanetaryBestStack`), one AUTO (`PlanetaryAuto`), one sharpening
  (`PlanetarySharpening`), one capture loop (`PlanetaryCapture`), for every host.
- Live capture normalises ADU to [0,1] at the stream boundary and takes its layout from the actual frame; no driver call
  on the render thread.
- **The corpus is read, never written** (`SerReader.CropTo`; writes go through `ScratchSpace`).
- Orientation comes from `PhysicalEphemeris`; Saturn's rings are drawn from the ephemeris; a disk's centre and scale come
  from `PlanetaryLimbFit`; each colour is placed by its own limb fit.
- **The stack's defaults are the measured best** (`--legacy` is the old recipe); no step may grow faster than linearly
  in frames.
- **Sharpening:** nothing is drawn outside the limb; the derived gains are the truth's and are never multiplied; anything
  past them is the strength option; learned gains and deconvolution are options; the window is the frame mirrored.
- **A stack is scored through `PlanetaryMetrics`**; a real capture is judged against its own `_stack`/`_post`
  (`planetary judge`), never a display picture. Frame quality is read in the mid bands; on 8-bit frames plain
  correlation, never phase correlation.
- A recenter nudge asks `DeviceOwnershipGate` first. Read the plan before touching the Canon path.

### AI Enhancement, colour composition, background extraction

Full rules: `docs/plans/ai-enhancement.md`, `docs/plans/rc-astro-enhancers.md`, `docs/plans/narrowband-colour.md`,
`docs/plans/background-extraction.md`.

- `SharpenPipeline` runs role-typed enhancers; RC-Astro is preferred, deferred and licence-gated (`DeferredEnhancer`).
  **The program is shaped by what SERVES** (`CapabilitiesFor`, `CanonicalProgram`); a gate asks
  `IEnhancerAvailability.Serves`, never `is null`.
- **The SETI Astro tier is removed**: never open or derive from its model files (`EnhanceBackend` 2 stays unassigned).
- TianWen's deconvolver serves only when asked (`--ai-backend tianwen` and a stated kernel). A graph exported through
  torch.export clears `allowzero` on every Reshape. **Never pass a device index to DirectML.**
- **The canvas ring is the pipeline's** (`SanitiseForEnhance`, `Image.WithRingFrom`); a gradient corrector holds it out
  of its fit.
- **A TianWen model loads only against its contract** (`<stem>.contract.json`, `ModelContract`); a retrain gets a new
  file name. A new LFS file type the apps ship goes into `APP_LFS_INCLUDE` in `dotnet.yml`.
- **Our star remover is R22 half's seed 0** (`TianWenStarRemover`): `tianwen`, and Auto where StarXTerminator does not
  serve; the split protects cores, then fills our plate's digs (one choice, `ChooseFor`). It reads catalogue planes, so a
  shipped catalogue model needs a blank share above 0 (callers with no plate solution run it on blank planes).
- **Giant stars are taken out by measurement before our star remover** (`GiantStarRemoval`, #2892), in the split, for a remover whose
  `TakesGiantStep` says so, and before the builder of the truth plates (#2910), which gets a photo whose red and blue lie on its green
  (`ColoursOnGreen`, #2926); a score of the model alone passes `--no-giant-step`. A pixel without data leaves the step exactly as it came.
- **Halos come off only when asked** (`HaloRemoval`, `--remove-halos`, #1659), last, off both pictures of the split; a disc is told by its edge, and a change to
  that rule is judged on open nights by what it takes for a disc that is none (`docs/plans/ai-enhancement.md`).
- **Nothing trains a star remover before `dataset check-training` has passed its data**, export and cache alike, against the shipped model's
  (#2813; `docs/plans/star-remover-training.md`, "Nothing trains before its finished tiles are checked").
- **A change to the builder of the truth plates (`ClassicalStarRemover`) is judged by the light that known nebulae and galaxies keep, never
  by counted stars alone** (#2903): the versions that counted best had erased the Ghost Head (`docs/plans/star-remover-training.md`, "The star
  catalogue says what is a star in the truth plates").
- RC-Astro is driven through its CLI's NDJSON protocol, never ORT; it gets its plate marked `TOP-DOWN`, and an answer that is upside
  down is refused (`RcAstroRowAgreement`). A vendor's weights are read where the vendor put them.
  **Never make a shipped capability depend on a script only a checkout can run.**
- **Memory goes back to the system by `ManagedHeap` alone, before a program that needs much is started** (a forced collection keeps it), and a step of `SharpenPipeline` is a method of its own
  that is begun from outside, or what it read is held to the end (`EnhanceMemoryTests`; `stacking-render-pipeline.md`, "The memory of an enhance").
- **Mono colour composition:** each step is one verb on one routine; `image combine` is `ColourComposition.RunAsync`
  calling those routines and nothing between. A step writes on its input's scale. Stars are never denoised.
- **Classical background extraction** (`ClassicalBackgroundExtractor`, chosen by `GradientBackend`): thresholds are in
  noise units of the working grid; the polynomial iterates, the surface runs once; a one-channel RGGB input is fitted
  per photosite colour; the level is per plane; a master's zero canvas ring is masked to NaN before fitting.

### Operations and the workbench (`TianWen.Lib.Imaging.Workbench`)

Full rules: `docs/architecture/workbench-operations.md`; the design: `docs/plans/stacking-workbench.md`; the app
(`tianwen-edit`, the shared host, the screen): `docs/architecture/workbench-app.md`.

- **A verb's file-to-file work is its operation's routine** (`Operation<TSettings>`), which `WorkbenchRunner` reaches
  too. A new operation ships its step in `WorkbenchVerbParityTests`, to the byte (the enhance's:
  `WorkbenchEnhanceParityTests`).
- **Other pixels for the same settings is a new `Version`**; what serves a step (`ServedBy`,
  `IEnhancerAvailability.NameUnder`) is in its key.
- **An operation is registered by its type** (`AddWorkbench`); the catalog takes every `IOperation`, never a keyed
  lookup at run time.
- **A setting is a settable property with its default** (never `init`), in `OperationSettingsJsonContext`.
- **Nothing is decided by a file's date**: a step runs when its `StepKey` is not in the `StepStore`. A set of frames is
  keyed by every frame's digest (`FrameDigestIndex`; `--verify-frames` reads them all).
- **A step never asks what this computer remembers, nor the network** (`--no-telescope-memory`,
  `--no-clear-night-references`; a comet's ephemeris is a `CometTrack` file, #2489).
- **A step's command line writes beside the store, never into it**, and what an operation throws is its step's refusal, never the run's end.
- **A step asks for a map through `OperationInput.ReadMap`**, never the sidecar beside a path; a result that lies on its input's grid takes the
  frame counts on (`OperationOutput.WriteWithCounts`).
- **What lies beside an image (its maps, a stack's manifest) is named by `IntegrationFitsWriter.SidecarBaseOf`**, never by hand: no two images share one.
- **A built-in workflow runs to its end on any computer**: a step it can do without and nothing serves is left out and said (`WorkflowTemplate.DoesWithout`).
- **On the workbench screen every change goes through `ChangeProject`, and a control that waits is made by `DimmedFor`** (a node's own hover text
  hides the reason it is disabled for).
- A stored step reads files and writes one; only a derived step (crop) hands its result on in memory. Results named
  by the run (`IRunNamedOperation`) are kept under `StepKey.OfResult`; a step that writes no pixels
  (`IFindingOperation`) keeps its finding under `StepKey.OfFinding` (`PlateSolutionFile`).

### Hosting API and remote rigs

Full rules: `docs/architecture/hosting-api.md`, `docs/plans/hardware-in-the-server.md`, `docs/plans/remote-profile.md`.

Native v1 (`/api/v1/`) is the session plane; ninaAPI v2 (`/v2/api/`) is a shim; Alpaca is a device plane.

- **A pushed schedule beats the target queue**: never route a real schedule through `/targets`.
- **Subscribing to `PromptRequested` takes over the unattended answer.** Liveness is the client's presence beat, never
  its socket. A broadcast only queues.
- **Numeric enums on the wire**; default a `required` enum on a request DTO.
- **Previews go through `PreviewEncoder`**, lease the frame, and answer `If-None-Match` first; every frame route reads
  `NodeFrames`.
- The Alpaca plane cannot become the session plane; its device numbers are the active profile's order. Actuation routes
  ask the lease (`ActuationGate`, 409). A held camera's `imagearray` is the picture the node showed last, never the driver's:
  a driver gives a frame away once (`hosting-api.md`).
- **AOT is verified by `dotnet publish -r <rid>`.** RDG stays enabled in the `TianWen.Hosting` library and both JSON
  contexts stay registered; never a `ResponseEnvelope<object>` or an anonymous-type payload.
- **A run is the node's, never a request's** (`IHostedSession.TryStartAsync`, `TryAbort`, `INodeRun`); a request that
  lasts ends at `ApplicationStopping`.
- `new SessionConfiguration()` is the defaults; `default(...)` is zeros. A new field goes into `SessionConfigApiDto` and
  its round-trip test.
- **A slow operation is a job** (`NodeJobs.StartOrJoin`, 202); a job on a device holds the device.
- The node is found on its socket behind one lock (`NodeSocket`, `NodeLock`); a client uses `NodeTransport` and starts
  the keeper through `LocalNodeLauncher`. A new place that commands a cooler owes `IDeviceHub.SetCoolerIntent`; one
  cooling ramp, `CameraCoolingRamp`.
- A device is read through `DeviceHubReadingExtensions`; the node never reads a device a run holds.
- The node writes and reads a profile through `NodeProfiles` (a stale revision is a 412).
- **Over TCP, seeing is free and a command needs control** (`NodeAccessGate`); a new route goes in its surface's group. A `Host` that is no address, `localhost` or this computer's name is a 421
  and a browser `Origin` outside the node's network a 403 (`NodeHostRule`); a revoke ends what the grant made (`NodeGrantOrigins`).
- The node keeps the computer awake while it holds hardware (`NodeKeepsAwake`, a power request object).
- **Local-only is one decision per process, `LocalOnlyMode`**; a new network bind asks it (`LocalOnlyModeSourceTests`).
- **Remote rigs:** selecting a rig changes what you look at, never what this node owns. One `LiveSessionState` per view
  context; a handler that drives a rig resolves its node with `CommandTargetOrSay`.
- **Wire traps:** never `required` on a nullable wire property; an unknown crosses as null (`JsonNumber.OrNull`), never
  0 or a non-finite double; a serialised property with a default is `set`, never `init`.
- Polling is authoritative, the WebSocket a hint; every broadcast event is one the mirror handles; every request has a
  time budget, filtered on the ORIGINAL token. A member added to `LiveSessionState` goes into `MirrorParityTests`.
- **Control of a rig is a key its window holds** (`RigKeys`, by node id; paired by two typed codes), never a token; a window that holds a rig's key never goes on over plain HTTP, and one that paired but cannot read it opens nothing.
- **A rig is chosen by its binding, never by a name**, and commanded only over the connection to its key; this computer's own node is the one behind its socket or one it paired with, and `tianwen node` talks to the socket only.
- A run's notes are worded once (`SessionNotes`); whether a rig answers is one rule, `ISessionTelemetry.Contact`.

### Images and files

Full rules: `docs/architecture/image-pipeline.md`, `docs/plans/frame-lifecycle.md`,
`docs/plans/viewer-memory-footprint.md`, `docs/plans/image-codecs-facade.md`, `docs/plans/sensor-active-area.md`.

- **Who owns a frame is stated once, in the `<remarks>` on `Image`.** Never hold an image from `GetImageAsync` longer
  than needed. A preview of someone else's frame leases it; never `AdoptImageAsync`, never a bare read.
- `Image` is logically immutable; a new mutating API is named `Adopt*`, never a neutral `CreateFrom*`. Test fixtures
  must not share `Image` instances across tests. **Eviction is not release**; every read goes
  through `Planes`; a reload-backed frame is awaited with `AstroImageDocument.EnsurePlanesAsync` off the render thread.
- **No picture is held more often than it is shown** (the owner's word, #833): a document off the screen gives its planes back to its file (`LetPlanesGo`), a comparison's second
  picture is on the card only while somebody compares, and a starless plate is the picture less its stars (`StarSplit`).
- **Every histogram goes through `Image.Traverse`**; parallel row bands through `Image.TraverseInBands` only.
- **No statistic of a whole picture counts the empty canvas round it as sky** (`Image.CanvasToLeaveOut`, `stretch-pipeline.md`); a live frame has none (`StretchSolver.CollectFrameStats`).
- **A loop over pixels uses no fused multiply-add** (`MathF.FusedMultiplyAdd`, `Vector.FusedMultiplyAdd`): a released x64 program calls a function for each value, which no
  build made here shows.
- A demosaic the viewer offers has its own branch in `image.frag`; resolve `DebayerAlgorithm.Auto` first; every gradient
  compares two samples of the same colour; a tap past the edge mirrors.
- A driver's frame is in ADU that agree with `BitDepth` and `MaxADU`. **`Image.MaxValue` is the peak observed, not
  saturation**; `Image.UnitScaleDivisor` is the one source for [0,1], and `Image.ModelInputDivisor` the one divisor of a model's input, in training and at inference. **Unit-referred or ADU is `Image.IsUnitReferred`**
  (the `UNITREF` card, else the peak), never the peak alone: a deblurred star stands above 2.0 (#2504).
- **Every reader walks to the first HDU holding an image** (`ReadFirstImageHdu()`); a file is opened through
  `Image.OpenFits`; `.fz` is matched on `.fz` alone. `WCS.FromFits` keeps its single `ReadHDU`.
- **A FITS header becomes an `ImageMeta` in one place, `ParseImageMetaFromHeader`.** A declared pixel scale beats
  `FOCALLEN`. `ImageMeta.PixelSizeX` is the unbinned photosite; the `XPIXSZ` card includes binning. A light's guiding
  quality is its own exposure's (`ExposureGuideTally`), never a session average.
- **A Canon raw is cropped to `CanonRawFile.ActiveArea` on import**; ask `ActiveArea.CfaPattern` after cropping. Other
  cameras record their areas (`DATASEC`, `BIASSEC`; `FitsSection`).
- **Float TIFF values are [0, 1] on disk.** Codec types are in the `SharpAstro.*` codec packages, not DIR.Lib.
- **Directory walks go through `FileEnumeration`**, never the `SearchOption` overloads.
- **An embedded data file is asked of `DataFiles.Source` by NAME** (`IDataFileSource`, #2161), never
  `GetManifestResourceStream`: a host may supply it instead (`TianWen.Lib.EmbeddedData.<group>`). A reader awaits
  `OpenAsync`, or takes `OpenIfAtHand` and owes a load step. `DataFileSourceTests`.
- **AppData files have more than one process on them**: `IExternal.AtomicWriteJsonAsync` / `TryReadJsonAsync` or
  `SharedFile`, never a bare `FileStream`; a file every host adds to goes through `UpdateJsonAsync`. Add a new directory
  to the tree in `docs/architecture/runtime-data.md`.

### Viewer, rendering, stretch

Full rules: `docs/architecture/widgets-and-controls.md`, `docs/architecture/viewer-gpu-lifetime.md`,
`docs/architecture/stretch-pipeline.md`, `docs/plans/hdr-display.md`, `docs/plans/colour-theme.md`,
`docs/architecture/desktop-shell.md`.

- The Enhance popover's half is chosen by `ViewerState.EnhancesAsPlanet`. `LiveFramePreviewSource` (per exposure) and
  `LiveStackPreviewSource` (video rate) are not interchangeable.
- **GPU lifetime:** the picture on show changes between two frames only, a finished load's too (`ViewerController.HandleFileRequest`); never call
  `UploadDocumentTextures` outside `PrepareFrame`; never destroy a bound Vulkan object
  (`VulkanContext.DeferDestroy`). Run under `SDLVK_VALIDATION=1 SDLVK_SYNC_VALIDATION=1` when touching this.
- **Each half of a before / after is its picture as the viewer shows that one by itself**: its own statistics, balance, texture layout and grid (`PrepareBeforeStretch`, `TexturesOf`),
  under shared dials. A test draws what was uploaded (`CardStandIn`), never the source on show (`before-after-slider.md`).
- Auto-crop goes by the area the master states (`STACKSEC`, #2952), else its coverage plane; a crop is a clip every draw path owes. Absence is border-reachable;
  `Image.FillInteriorHolesInPlace` is the only hole filler.
- Read the catalogue through `ImageRendererBase.LoadedCatalog`. **The docked info strip reports; settings live in
  toolbar popovers.** A popover is a `Layout.Builder.Popover` node plus a `PopoverState`.
- **The star overlay shows `FrameFindings.Marks` (found and catalogued), never `Stars`, which is what a frame is measured by**
  (#2206, `widgets-and-controls.md`).
- **A light's grade is judged in one place, `LightGrading.Verdict`** (Lib); a reject is the `BAD_<CAUSE>_` rename;
  `MAYBE_CLOUD_` is a suspicion the stacker leaves out unless `--include-maybe-cloud`. A measure of the sky's LEVEL asks the Moon first
  (`LightGrading.Moon.cs`).
- **Stretch: wire a new stage into BOTH `image.frag` and the CPU kernel `StretchedPixel`** (`StretchTests_NewPipeline`).
  `Image.StretchValue()` is the one scalar stretch. `StretchMode.Auto` and `.Planetary` are UI intents resolved before
  any `StretchUniforms`, by every renderer. Background neutralisation is solved post-WB. Luma weights come from
  `StretchUniforms.LumaWeights`.
- **Shaders are pre-baked SPIR-V**: edit, re-bake (`dotnet run --project tools/BakeShaders -c Release --
  src/TianWen.UI.Shared/Shaders`, or `src/TianWen.Compute/Shaders`), commit the `.spv` and `sources.sha256`. ASCII only.
- **The star field is culled on two axes** (`StarMagnitudeIndex`, `StarChunkIndex`) and capped in total
  (`BudgetedMagnitudeLimit`); `docs/plans/web-tycho2.md`.
- **A quantized cache key takes its step from the BUCKETED value**; assert the gather count with a lower bound too
  (`docs/plans/web-showcase.md`).
- **The web host paints per event**: continuous gestures coalesce through `RequestRenderCoalesced()`; a delayed step
  waits at least 1 ms and loops. `docs/plans/web-host-carve-out.md`.
- **An idle window owes no frame, and no wish for one is lost**: a viewer's host says what waits for a frame and `FrameDemand` tells the event loop, a whole one for a raised flag;
  only what knows the one rectangle it changed says that instead (`OnlyThisChanged`: the readout of a move, the divider's strip, a spinner), and raises no flag. What ends with nobody to
  report it is in `ViewerController.HasToBeAsked`, never a yes from `TickPlayback`. A host asks `ImageRendererBase.UploadWantsFrame`
  and `ViewerController.FileWantsFrame`, never `NeedsTextureUpdate` (`RedrawAsksTheUploadTests`) or `IsLoadPending`; a test of what comes on show by itself pumps with
  `PumpWhenAskedAsync`; measure idle with `SDLVK_FRAME_LOG=1` (`docs/plans/damage-based-repaint.md`).
- **A word on anything but the panel or the page names what it stands on** (`GuiTheme.InkOn`, `ReadableInk`; `EveryWordIsReadOnWhatItStandsOn`), and on a
  control its lit fill too (`ReadableInkWhenLit`, a mark `SeenOn`; `WhatStandsOnAControlIsReadWhenItIsLit`).
- **Theme** (`GuiTheme`): a cache of palette colours keys on `GuiTheme.PaletteGeneration`; Night has zero blue and is
  judged at night; the accent is the colour of an action (`GoButtonBg`); what is chosen is one value, drawn whole (`GuiTheme.Chosen`, its edge by `WithEdgeOf`), never its fill alone; a list's scroll bar is `GuiTheme.Themed(scroll)` (`EveryScrollBarIsThemedTests`); a TUI row asks `TuiRowPalette`. A colour glyph's night colours are the palette's `ColorGlyphTint`, handed over by `Renderer.UsePalette` where a frame picks its palette; never set a renderer's tint (`GlyphTintSourceTests`). The atlas's colours are one table with a day's and a night's column, `SkyMapColors`, asked for where they are drawn (`SkyMapColorsTests`).
- **Desktop shell:** the single-instance gate is `InstanceGate`; activation is `sdlWindow.Activate()`; an app's
  identity is `DesktopAppIdentity`, claimed before its first window (one id for Windows and SDL); `DesktopAlerts` is the one place an alert is decided; a thumbnail
  provider reads nothing in `Initialize`; every file in a macOS bundle's `Contents/MacOS` is signed.

### Layout and input (`DIR.Lib.Layout`)

Full rules and the five traps: `docs/architecture/widgets-and-controls.md`; direction: `docs/plans/dir-lib-10.md`. Read
it before layout work.

- Build trees with `Layout.Builder` and the fluent methods; `global using Layout = DIR.Lib.Layout;`.
- A text field is `Layout.Builder.TextInput(state, fontSize)`; a choice, checkbox and double-click are declarations; a
  mark is a `Layout.Content.Icon`; a tooltip is `.WithTooltip` (with `.InScrolledRow` in a row whose presses are its list's, or it takes them); a control's key is `.WithShortcut`.
- **DSN-1's family**: an on/off preference is a `Switch`, a cost asks in place, a long task is a `BusyButton`, a host
  that paints motion sets the clock; **every text button is `Builder.Button`, in a row at least a button tall, and `fill: true` where it takes its row's width**
  (`EveryTextButtonIsABuilderButtonTests`).
- **A sentence that may wrap is `FormRowLayout.Paragraph`**, never a `Text` in a tall row: a `Text` is one line however tall its box. What is asked
  or refused over a tab stands on a `QuestionCard`.
- **A box is the engine's measurement of its content**, never a sum of constants. **A declared node takes design units**
  (`DeclaredLayoutTakesDesignUnitsTests`).
- **Every host routes press, move and release through `DIR.Lib.InputRouter`** and calls `AfterPaint()`; a press on a
  region is consumed there. No fourth key router. The pointer's appearance is a region's property.
- **Focus has one owner per window** (`WindowUiSettings.Focus`). `TextInputInteraction` swallows every key while a field
  is focused, so a binding that must survive one is a `.WithShortcut`, not a case in the host's key switch.
- `DpiScale` / `FontPath` / `EmojiFontPath` are widget properties, never parameters; never read `Ui.DpiScale` in a
  widget. Faces come from `BundledFonts.Resolve()`.
- TUI rows are trees (`IRowLayout.BuildRow(in RowContext)`); a new capability is a field on `RowContext`.

### State, threads, code quality

Full rules: `docs/architecture/coding-rules.md`.

- **Signal handlers route, they do not implement**: logic goes to `EquipmentActions`, `*Extensions.cs` or a persistence
  helper.
- **Shared UI state collections are `ImmutableArray<T>` with atomic replacement**, never `List<T>` or `Dictionary`.
- State touched after an `await` in `AppSignalHandler` is cross-thread: `ConcurrentDictionary`, `Interlocked`,
  `CircularBuffer<T>`.
- **Never `.GetAwaiter().GetResult()`.** Prefer a Task hand-off or `Interlocked` to a lock; a `lock` needs a justifying
  comment, must be unreachable from a render thread, and is `System.Threading.Lock`.
- No `WhenAll` for `ValueTask`: start both, then `try { await a; } finally { await b; }`.
- **A verb of the command line reports through `SynchronousProgress<T>`, never `Progress<T>`**, whose lines come in any order or not at all (#3026).
- **Never build the value for a `CompareExchange` inside the call.**
- **No null-forgiving `!` in production code**; state the invariant (`[MemberNotNullWhen]`, a pattern bind, `?? throw`).
- **Never copy an array through a cast `Clone()`** (`NoCastArrayCloneTests`).
- **A grid or plane of a megabyte or more that a routine only works in is `ScratchMemory.Rent` in a `using`**, never `new` and never the shared
  array pool, which keeps one for every thread (#2895); a test fills it with NaN (`ScratchMemory.HoldStartsAsNaN()`).
- **No JSON type holds a nullable struct whose last property can be null** (`JsonStreamReadTrapTests`).
- Pure math in `TianWen.Lib`, UI state in `TianWen.UI.Abstractions`, GPU calls only in `TianWen.UI.Shared` / `.Gui`.
