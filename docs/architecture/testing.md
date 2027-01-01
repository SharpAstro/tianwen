# Testing: the runner, the conventions and their reasons

What `CLAUDE.md` states in one line each, in full.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Build & Test Commands (from CLAUDE.md)

```bash
# All commands run from src/
dotnet build
dotnet test
dotnet test TianWen.Lib.Tests --filter "FullyQualifiedName~Catalog"
```

**A build outside CI runs no code analyzers** (#3031, `RunAnalyzersDuringBuild` in `src/Directory.Build.props`). Measured on
2026-12-28 (win-x64, 16 cores, `TianWen.Lib`'s 1,280 files, processor time): 223 s without them, 843 s with them. Two of
them take 97 % of the difference: the trim analyzer (`DynamicallyAccessedMembersAnalyzer`, IL2026 and its kin, on through
`IsAotCompatible`) and CA2000 (`src/.editorconfig`). A session's test build compiled for 1,673 s in all, and with several
sessions at it the machine was at 100 % for much of a day. The analyzers only report, and CI's build of the whole solution
runs them over the same sources on every pull request (`AnalyzersRunOnCiTests` keeps it that way); the editor runs them too.
Before a change that they are about (a new disposable class, reflection, a JSON type), ask for them:
`dotnet build TianWen.Lib -p:RunAnalyzersDuringBuild=true`. Why the two take so long is not known: both follow the data
through every method, so a few very long methods may be most of it.

**Tests run on Microsoft.Testing.Platform (MTP), not VSTest.** xunit.v3 4.x dropped the VSTest
bridge and the .NET 10 SDK refuses it outright ("Testing with VSTest target is no longer
supported"), so the opt-in lives in `global.json` -- this repo's ONLY one, which also states the SDK
FLOOR the repo builds with (`rollForward: latestFeature`): read the version there, never from here. Each test project is an
`Exe`, and `Microsoft.NET.Test.Sdk` / `xunit.runner.visualstudio` / `coverlet.collector` are gone
(nothing ever collected coverage; `Microsoft.Testing.Extensions.CodeCoverage` is the MTP
equivalent if it is ever wanted). What changes at a call site:

| VSTest | Microsoft.Testing.Platform |
|---|---|
| `--logger "console;verbosity=detailed"` | `--output Detailed` |
| `--logger "trx;LogFileName=x.trx"` | `--report-trx --report-trx-filename x.trx` |
| `--blame-crash` | `--crashdump` |
| `--blame-hang --blame-hang-timeout 5min` | `--hangdump --hangdump-timeout 5min` |
| `Sequence_*.xml` (written on crash) | `<app>_<hash>_crash.sequence.log`, TSV, written AS THE RUN GOES and deleted when the run exits cleanly (so a crash, a hang AND a kill leave one, and a green run leaves none) |
| reading `<Counters total=` back out of the TRX to catch a filter that matched nothing | `--minimum-expected-tests N` |

**`--filter` survived unchanged, VSTest syntax and all**, as did `xunit.runner.json` and the
`[Collection]` / parallelism rules (`docs/architecture/session-test-harness.md`). A stale `--logger` or `--blame-*` fails the run with an
unknown option rather than collecting less, which is the good outcome. The dump and TRX options
come from `Microsoft.Testing.Extensions.CrashDump` / `.HangDump` / `.TrxReport`, referenced by
`TianWen.Lib.Tests` and `.Functional` only, so they do not exist on the other two suites.

### Testing Conventions (from CLAUDE.md)

- **xUnit v3** with `[Fact]` / `[Theory]` + `[InlineData]`; **Shouldly** for assertions; **NSubstitute** for mocks
- Test data: embedded resources in `Data/` subdirectories
- **Never use reflection in tests**: add an `internal` property/method instead (test project has `InternalsVisibleTo`)
- **A test's temporary folder comes from `TempFolders`**, never a bare `Directory.CreateTempSubdirectory`, which
  nothing removes (1,253 had piled up in `%TEMP%`, #1197). It is made under the tests' common root,
  `%TEMP%/TianWen.Lib.Tests/t`, deleted when disposed (a test class's field, disposed after each test), and anything
  a delete missed is swept after a day. A node harness owns its own (`NodeHarness.StartAsync(onItsSocket: true)`,
  `KeptNode`). A helper that names a folder after its test takes the test's `TempFolders` (`FitsFixture.CreateTempDir`,
  `TempStackingWorkspace`): a fixed parent of its own under `%TEMP%` is a folder nothing sweeps (#1323: about
  9,000 folders and 1.1 GB in a week). `TestTempFoldersTests` fails on a bare `CreateTempSubdirectory` in any test project. **Every test process points TMP, TEMP and TMPDIR at a run folder of its own**, `<original temp>/TianWen.Lib.Tests/r<8 hex>` (`TestRunTemp`, a module initializer linked into all four projects, #2083): a bare `Path.GetTempPath()` and every process a test starts land there, `TestOutputRun` deletes it when the run ends (read-only marks cleared) and the next run sweeps a dead run's (a live one holds `.run.lock`); a nested test host reuses it through `TIANWEN_TEST_RUN`. **`TempFolders.Root` and the dated output keep their roots under the ORIGINAL temp** (`TestRunTemp.Root`), never `GetTempPath()` after the redirect: kept output must outlive the run folder, and a node's socket path must stay under about 104 characters. A dated output folder (`SharedTestData.CreateTempTestOutputDir`) lives as long as its test (`TestOutput`), and `TIANWEN_KEEP_TEST_OUTPUT=1` keeps it.
- **A test that drives a real GPU goes in `TianWen.Lib.Tests.Gpu`, never the unit suite** (#1634): a fault inside a GPU
  driver cannot be caught in .NET and ends its whole process, and the unit host died twice on one in NVIDIA's Vulkan driver.
  The run shares ONE instance and device (`SharedGpuStack`); a fixture derives from `OffscreenGpuFixtureBase`, which resizes
  the one target per class, and the class is `[Collection(GpuCollection.Name)]`, or the fixture throws naming both holders.
- **A thread stress test runs off CI** (the owner, 2026-10-10; `StressTestGate.SkipOnCi`): one that hammers an object
  from several threads for wall-clock time measures the runner, and on a shared 4-core runner its loops held the thread
  pool and stalled the whole test process into the hang dump (#1385). Its loops take threads of their own
  (`TaskCreationOptions.LongRunning`), never pool workers. A deterministic test of a known interleaving runs on CI as any other.
- **No test busy-spins** (#2803; `NoTestBusySpinsTests`): no `SpinWait`, `SpinUntil` or `SpinOnce` in a test project. A reader or a
  sweep that spins to win a race holds a core while it waits and finds the fault only by luck. Use a clock that notes the order
  (`SleepReportingTimeProvider` in the lens-hold test) or a seam that stops the code at the known point (`AfterClaimLook` in the
  recording against interlude test), so the order is fixed and the test fails every time. The guard fails the PR's check on one.
- **A test class joins a collection only where that collection has a definition whose summary says what it guards** (#2950,
  `EveryTestCollectionSaysWhatItGuardsTests`): xUnit runs a collection's classes one after another, so a collection named for a
  subject is a chain that holds up a CI shard. `Imaging` was one: 279 classes, 454 s on Windows, nothing guarded. The older
  collections without a definition are on that test's list, which only gets shorter.
- **A test class that calls `GuiTheme.Apply`, `ToggleNight` or `CycleTheme` is `[Collection(ThemeCollection.Name)]`** (#2169): the
  theme is process-static and its `State` and `PaletteGeneration` feed the sprite keys, Night tints and palette colours of every
  render test, and a `[Collection]` alone does not stop other collections running beside it, so `ThemeCollection` is defined with
  `DisableParallelization = true`. The class puts the theme back in a `finally`; `ThemeCollectionSourceTests` fails one outside it.
- **A wall-clock latency bar is opt-in, and never widened** (#2031): it skips unless `TIANWEN_TIMING_TESTS=1` (`TimingTestGate`,
  never on CI), is `[Trait("Category", "Timing")]` and its class is in the non-parallel `TimingCollection`, so it measures alone.
  What the code DOES (the primitive `HighResolutionWait.Arm` chose, the order of a pulse's events) is pinned in the normal suite
  (`HighResolutionWaitTests`, `DALCameraPulseTests`).
- **A whole suite is CI's to run, not a workstation's** (#2345). The PR's checks run the unit suite in four shards of under
  10 minutes each; on one machine the same suite is 57 minutes of summed test time after a whole build, and on a node
  it holds pilot's one job slot for the length of it (a run of 2026-11-20 held it for over 35 minutes, for a PR that had
  already merged). Locally, build the test project and run the tests of the change by `--filter`. A whole local run
  is for when the owner asks for one, or for hunting an intermittent failure (the `test-run` skill).
- **On a computer that is also in use, tests run under a memory limit: `tools/run-capped.ps1`** (#2895). On 2026-12-23 134 classes on
  four threads took 4.5 GB of a 16 GB laptop and left 0.4 GB free (they take 0.8 GB since). The script runs the built test program, and
  what it starts, in a job object of a limited size and below normal priority, and does not start it while too little is free:
  `pwsh tools/run-capped.ps1 -LimitMB 1200 <the test program> -class <name> -maxThreads 2`. It ends with what the run took at most, which
  is the figure for the next limit. .NET takes three quarters of the limit for the computer's memory, so what plans by that
  (`MemoryBudget`, `Array2DPool`) plans smaller there than on CI. For the same reason the limit is not one the test program sets for itself.
  **Whatever the run does, it ends after `-Seconds`** (600 unless given), and the script keeps that time from outside the job. With no memory
  left a .NET program need not fail: its runtime can go round at full speed and get nowhere. On 2026-12-24 a compiler did under a limit of
  1,560 MB, for 41 minutes, and the script, which was in the job with it then, never came to look at its `-Seconds 1200` (#2912).
  `tools/test_run_capped.py` pins it, and runs in CI on a PR that changes the script.
  A build goes through it too, one at a time: `pwsh tools/run-capped.ps1 -LimitMB 2100 dotnet build <project> -c Release /m:1
  /p:RunAnalyzers=false` (a slash, since PowerShell takes `-p:Name=value` apart; CI runs the analyzers). The script keeps the compiler in the
  job and gives it one heap, where it asks for one for each processor. Where only tests changed, `/p:BuildProjectReferences=false` builds that
  one project against what is built already: the functional tests in 8 seconds and 400 MB.
- **What a test needs at once is measured too**: `TIANWEN_TEST_COST_PEAKS=1` beside the cost file adds the heap a
  test started from, the heap's peak and the working set's (`docs/architecture/ci-test-times.md`, "How much memory a
  test needs").
- **What a test allocates is measured, not guessed**: `TIANWEN_TEST_COST_FILE` and `tools/test-cost-report.py`
  (`docs/architecture/ci-test-times.md`, "What the tests allocate"). Read bytes and collection counts; a time from a
  busy machine says nothing.
- **A zero or sub-kilobyte allocation bound is asserted on the least of several readings**
  (`AllocationReadings.Least`, #1331), and every reading is written to the test's output. An allocation the call
  makes on every pass shows in every reading, so a call that allocates each time can never read zero; a one-off
  landing on the measuring thread from elsewhere shows in one. **The body must do the same work on every pass**
  (#2440): a call that allocates only now and then can read zero in all of them. A periodic allocation (a pool
  refilled every Nth call) is put into every reading by making N or more calls inside one pass. A one-time one (a
  scratch buffer that grows to its size and then stays) is spent in the warm-up and is in no reading, like any
  first-call cost, and more calls in a pass do not bring it back (#2452).
  `RaDecCellEnumerationTests.ANineCellWalkAllocatesNothing` read 5,336 B once
  in 87 full-suite runs for a walk with no allocating path. What the one-off is, is not known: tiered
  compilation's promotion was the guess, and an allocation-free walk called 60,000 times in a fresh process never
  read anything but 0 B. A bound with room for a few kilobytes ("less than half a frame") needs none of this,
  unless the call rents planes from `Array2DPool`, which all tests share by shape: one that another test holds just then is
  made new, a whole plane more in that reading (`WaveletSharpenTests`, 2026-12-25).
- **A test that takes 30 s or more on a CI runner is `[Trait("Category", "Heavy")]`** (the owner, 2026-10-10): the PR legs
  filter it out (`dotnet.yml`) and `heavy-tests.yml` runs it nightly against main and on dispatch; a local `dotnet test`
  runs everything. Tag by MEASUREMENT on a green x64 leg (its log prints each test's time), never by guess: 28 such tests
  were 46 % of the suite's summed time and held the x64 leg at 21 to 28 minutes.
- **The native programs of a release are compiled every night too** (`heavy-tests.yml`, `native-programs`), for Linux x64:
  the release build runs on dispatch only, so a native compile that broke on 2 December 2026 showed on the 27th (#3001).
  It takes its LFS objects from the cache alone (`cached-only` of `.github/actions/lfs-pull`), so it costs the LFS budget
  nothing: without the cache entry it fails.
- **Avoid duplication**: extract shared setup to helpers (e.g., `SessionTestHelper`)
- **A test that reads the star catalogue takes the shared one, `SharedCatalogDB.InitAsync`** (#2895). A loaded catalogue takes
  about 3 s to read and stays at about 100 MB. The shared one had been there for long, and still 26 places loaded their own and
  six classes kept theirs in a static for the life of the process. `OneStarCatalogueForAllTests` fails on a new load; a
  test OF the loading is on its list, with its reason.
- **A stand-in that the code under test asks often is written by hand, never an NSubstitute one** (#2895): a substitute keeps
  every call it gets, with its arguments, for as long as anything refers to it. A catalogue substitute that a grading asked
  for every star of every light left about 245 MB behind in each of three tests. `FakeCelestialObjectDB` is the catalogue's; a substitute stays
  right for what is asked a few times or whose calls the test counts.
- **A shared fixture plus an assertion about a FIRST write is an order dependency**, whether or not
  today's order satisfies it. `IClassFixture<T>` lives for the whole class, so its state carries from
  one test to the next: establish the precondition in the test (write a known-different shape, then
  the one under test) rather than inheriting whatever the previous test left. Test order is not a
  contract and it moved under us: `StretchUboChangeDetectionTests` passed for as long as an ALTERING
  test happened to run immediately before the one that needed it, and the xunit 3.2.2 to 4.x upgrade
  reordered the class and turned it red in Release only.

## The web build's browser tests

`TianWen.UI.Web.E2E` drives the web build in a browser. A pull request only compiles it, and the deploy runs the four tests
that say whether the site may be served. All of them run in CI when started by hand, on any branch:
`gh workflow run web-e2e.yml --ref <branch>`. That workflow builds the page with the deploy's own steps
(`.github/actions/publish-web`), deploys nothing, and fails where a test skipped itself.

**A test opens the sky atlas through `AtlasPage`**, which returns once the atlas takes input. While the star tiles load, the
page drops every press on purpose. A dev server has no star tiles and so hides the mistake: on a published page
`OrreryPlaySpeedTests` failed three runs of six before it waited for them (#3076).

How to run them here, against a dev server or a published page: `src/TianWen.UI.Web.E2E/README.md`.

## The trainer's tests (`training/`)

The star remover's and the denoiser's trainer is Python (`training/README.md`), and its tests are too. Until 2026-12-17 nothing
ran them but the person changing the trainer, and two had been failing since the last help text was written: an unescaped percent
sign stopped `n2n_smoke.py --help`, which argparse formats only when asked for.

    python training/run_tests.py            # every file, one after another
    python training/run_tests.py functional # the files whose name holds that word

- **CI runs them as `test-training` in `dotnet.yml`**, for a change that touches `training/` or that workflow, and `gate` requires it
  there. Any other PR gets a skipped job: `plan`'s `training` output, read from the same list of changed files as
  `designs-only`, says which it is, and `gate` takes a skip only when that output is `false`. The merge queue and a push
  whose tree its PR tested skip it as they skip the .NET suites.
- **The CPU only, here and there.** Two runs of one seed agree to the bit on a CPU, and most of these tests compare runs to the
  bit. The job installs `training/requirements.txt` with torch's CUDA build read as the CPU build of the same version, so there
  is one list of pins. `run_tests.py` also gives every test a made-up settings file (`training/README.md`, "Running"), so none
  needs this machine's or can reach a folder it names.
- **`test_n2n_functional.py` is the trainer from end to end**, through a star remover round's own command line: a made-up export,
  `--prepare`, a few steps with the catalogue, a teacher's cache, its mask, the grey share and `--init-from`, a stop and a
  resume, the ONNX export and one tile through it. What it holds: the cache is the export to the bit; a pixel under the mask
  moves nothing, and the same pixel of another cell does; a resumed run is the run not stopped; the exported graph is the
  checkpoint; a cache with a row missing, left over or moved is refused.
- **A check that has never been seen to fail proves nothing.** Each of those is also given the fault it is there for (a changed
  pixel, a mask of ones, one lost part of the resume state, other weights) and has to see it, in the same file. A new check
  there brings its fault with it.
- **A cache's rows are stamped.** The tiles, noise planes and catalogue planes are three files read by row number, and nothing
  noticed a row moved in one of them: the trainer trained on, each draw beside another cell's planes. `--prepare` now writes
  a stamp of every row into `meta.json` and `--train` reads them back before its first step (51 s for a round's 757 cells from
  a busy hard disk, 0.6 s once the file is in memory). A cache prepared before has its files' sizes checked, and the log
  says that is all.
- **A run of a few steps goes through `script_run.run_script`**, which runs the script's own `__main__` in the test's process
  and answers as `subprocess.run` does. A tiny run is 1 to 2 s and starting Python and torch for it was 2 to 3 s more, over a
  hundred times: that was most of the time of the four slowest files. The weights are the same to the bit. A run that has to
  be killed still gets a process of its own.
