# CI test times: before and after, Linux against Windows

Issue #2054 added the unit and functional suites on `windows-latest`, built the test projects once instead of in
every test job, and sharded every test job by class. This page keeps the tables the change was judged by, and how to
read a newer run.

    python tools/ci-test-timings.py <run id> --before <run id> --per-test 30 --min-seconds 2

A time is the SUM of a class's test durations, not wall-clock: four tests run at once, so a class waiting on a
starved thread pool reads slow here even when its own work is not. The Linux column is the `test-unit
(ubuntu-latest ...)` and `test-functional ...` jobs, summed over their shards; the Windows column the `test-windows`
shard named beside it; the before column the Linux time of run 42751729433, a green PR run of 2026-11-10 before any
of #2054 (its functional log printed no per-test times, so that column is empty for the functional suite).

## Per job, wall-clock

The time from the run's start is when gate reported; gate is the one check main's ruleset requires.

| | before (42751729433) | round 1 (42804689190) | round 2 (42814136317) |
|---|---:|---:|---:|
| build | 4m51s | 3m57s | 4m53s |
| test-unit (ubuntu-latest) | 20m27s | 27m40s | 14m39s |
| test-unit (ubuntu-24.04-arm) | 18m48s | 18m03s | 17m51s |
| test-functional | 15m21s | 11m52s | 15m59s |
| test-unit (debug) | 3m08s | 4m37s | 5m37s |
| build-windows | | | 6m01s |
| test-windows, each shard | | 6m47s to 14m27s (built itself) | 3m13s to 7m58s |
| gate, from the run's start | 25.5 min | 33.6 min (red) | 18.3 min |

### Round 3 and round 4, by job

Round 3 built the Linux test projects once per runner and suite (`build-linux`, three legs), sharded the Linux jobs
like the Windows ones (5 unit shards on each runner, 2 functional) and split `build-windows` by suite. Round 4 cut the
slow tests' causes, took the test builds' analyzers off and their catalogs from a cache, ran the Linux x64 shards from
`build`'s own build, and went to 4 unit shards and 3 functional, balanced by chain (below). A job's time is its own,
from its start; the wait is the longest any job of the row spent queued for a runner; "ended" is how far into the run
the row's last job ended.

| | round 3 (42885521250) | round 4 (42900071837) |
|---|---|---|
| build | 4m46s | 5m54s (packing the x64 test builds too) |
| build-linux (x64 unit, arm unit, x64 functional) | 6m17s, 5m53s, 5m00s | arm unit only: 3m36s, ended 4m03s in |
| build-windows | 7m28s and 7m04s, a leg per suite | 4m56s for both suites, ended 5m20s in |
| test-unit (debug) | 5m44s | 3m10s |
| test-unit (ubuntu-latest), each shard | 3m36s to 7m29s (of 5), ended 14m14s in | 4m01s to 7m41s (of 4), ended 14m02s in |
| test-unit (ubuntu-24.04-arm), each shard | 2m51s to 5m26s, waited up to 1m00s, ended 12m44s in | 3m38s to 4m37s, ended 11m00s in |
| test-functional, each shard | 4m42s to 5m15s (of 2), ended 12m00s in | 3m32s to 4m15s (of 3), ended 10m36s in |
| test-windows (unit), each shard | 4m31s to 6m11s, waited up to 2m27s, ended 15m25s in | 4m54s to 7m40s (of 4), ended 13m03s in |
| test-windows (functional), each shard | 5m34s to 7m29s, waited up to 3m17s, ended 17m53s in | 4m38s to 5m27s (of 3), ended 10m50s in |
| longest wait for a runner, any job | 3m17s | 6 s |
| gate, from the run's start | 18.0 min (red: the Windows cancel test below) | 14.2 min (green) |

Round 4 took the builds off the path (the Windows one ends 5.3 minutes in where it ended 7.9) and the runner waits
off the run (18 shards, none queued for more than 6 s), and every Windows job stayed under 8 minutes. What held its
gate was one unit shard on both OSes, 3/4, which tested for 6.5 minutes on Linux x64 and 6.2 on Windows while the other
shards took 3.5 to 4.7: its family prefixes had gathered the planetary viewer collection and PlanetarySharpeningTests
beside other CPU-heavy classes, 1067 s summed on Linux and 1228 on Windows against 603 to 927, two chains of about 5
minutes. And the Linux x64 shards waited for `build`, whose whole-solution compile with analyzers ran 4m47s; the
analyzer-free ARM64 build had ended two minutes earlier.

Two changes answer them, committed after round 4 and not yet run, since the flight's CI budget stopped further pushes:
the x64 shards run an analyzer-free `build-linux` leg of their own again (both suites in one job), and the unit shards
are rebalanced on round 4's own per-class times, 4 on Linux and 5 on Windows (whose build ends a minute later), from a
layout per shard count in `.github/test-shards.json`. On round 4's numbers the heaviest unit shard then sums 870 s on
Linux and 934 on Windows (against 1067 and 1228), and the x64 shards start about two minutes earlier.

## What the tables said, and what was done

- **The Linux x64 runner's speed moves 2x between runs of the same tree.** Round 1's `test-unit (ubuntu-latest)`
  summed 4577 s of tests in 21m31s, round 2's 2286 s, against 2471 s before. The arm leg, the Windows legs and the
  before run do not move like that. So a class's Windows to Linux ratio from one run says little near 2x, and #2092
  counts a class as over 2x only where it is so in both rounds.
- **The unit suite is not slower on Windows overall** (3531 and 3638 s summed against 4577 and 2286 s). Its classes
  over 2x Linux in both rounds are small (at most 29 s) and are filed with their numbers in #2092, most of them a short
  real delay paying the Windows timer's 15.6 ms quantum.
- **The functional suite's Windows stall left with the build.** In round 1 shard 3 of 3 summed 1083 s against 529 s
  on Linux, and its seven failures (all timeouts) fell in its first three minutes, with 1.5 s GC pauses and
  thread-pool starvation. Each shard then built its own test project, 3 to 5 minutes of jobs that took 7 to 14.5
  minutes. With `build-windows` building once (and the build's resident MSBuild and compiler servers off the test
  machine), every functional shard passed in round 2 and the suite summed 1315 s on Windows against 1348 s on Linux.
- **The Linux jobs were the long pole.** Building once per runner (`build-linux`) and sharding them like the Windows
  ones is round 3: five unit shards on each architecture and two functional shards, from the same
  `.github/test-shards.json` as Windows. The counts hold a run to about 20 jobs at once, the org plan's limit (round 1's
  x64 unit job waited three minutes for a runner), which is also why the Windows functional suite went from four
  shards to two.
- **Round 3 gated at 18.0 minutes, for two reasons, and sharding was neither.** A 5 to 7.5 minute test build sat in
  front of every shard, and 19 shards plus the builds against the org's 20 jobs at once left Windows shards queued for
  up to 3m17s. The slowest Linux shard was not the busiest: unit 4/5 summed only 629 s but held the five planetary
  viewer classes, one xUnit collection (`ViewerPlanetaryCollection`) and so one chain of 324 s, and took 6 minutes. A
  shard is never shorter than its longest chain, since xUnit runs a collection's classes, and a class's tests, one
  after another.
- **Round 4 cut the causes the runs pointed at, each measured on 4 cores (affinity 0xF, DOTNET_PROCESSOR_COUNT=4)
  before and after on one build:**
  - `SyntheticBackgroundTests.ByAreaACutHoldsKnotsPerExportCellOfItsArea` drew 360 whole cells, texture and all, to
    count their knots: 32.7 to 45.6 s on Linux x64. It now counts knots drawn onto planes of zeros through the one
    method `Cell` draws them with (`SyntheticBackground.DrawKnots`): 0.66 s.
  - `Image.AnalyseStar`, which star detection calls for every pixel over its level, zeroed its 1.3 KB annulus buffer
    on every call (a CPU trace of the synthetic plate solve put `Buffer.ZeroMemoryInternal` under it at 35 % of the
    samples). `[SkipLocalsInit]`, with its one counted buffer cleared: detection 30 to 40 % faster (795 ms against
    1189 on the RGGB fixture), every star, solution and residual the same.
  - `PlanetarySharpeningTests` rendered the same diffracted Jupiter once per test (and the viewer's planetary tests
    through `NoisyStack`), half as much CPU as all its sharpening: rendered once and copied out, 136 s against 165,
    every printed number the same.
- **Measured, and not a cause.** `ViewerE2E.PumpUntilAsync`'s full-frame paint every 10 ms: pausing up to 100 ms
  while the host wants no frame changed the five planetary viewer classes from 273 to 268 s, inside the noise, so it
  was not kept; their time is the sharpening they compare against (the slowest test sharpens the same master at every
  strength stop, once per DPI). The synthetic plate-solve theory's 7 s is 3.4 s of solve. `SaturnLimbFitTests`' and
  the rest of `PlanetarySharpeningTests`' time is the limb fit's Levenberg-Marquardt model evaluations (`DiskModel`'s
  `Evaluate` and `Blur`, from the same trace), work the tests are about.
- **The last unit shard ran one test at a time for its second half** (#2900, run 51296167107). It takes every class no other
  shard names, and by December it needed 13.6 minutes on Windows where the others needed 3 to 5, and hit the job's limit of 15 on
  the next run. From the seventh minute one test ran on four cores: 227 of its classes are in the `Imaging` collection, 11.2 minutes
  one after another, though the collection guards nothing. Its two longest left it, `GiantStarRemovalTests` (197 s: eight runs of the
  step over five giants each) and `N2nDenoiserTests` (150 s), which leaves a chain of 5.4 minutes.
- **Two days later it did so again, and the `Imaging` collection is gone** (#2950). Its chain had grown to 454 s of the 696 the shard
  tested for (run 51766213620), one test at a time from the eighth minute, since every new imaging class copied the attribute from its
  neighbours: 279 files carried it. It had no definition and no fixture, and two of its classes leaned on it for exact readings of the
  whole process: `FitsPooledReadTests`, which now asks for its own array, and `ChannelBufferLeakTrackerTests` (the Debug leak
  table, which every pooled read adds to), which now has a collection of its own that runs alone. A test class joins a collection only where that
  collection's definition says what it guards (`EveryTestCollectionSaysWhatItGuardsTests`, with the older undefined ones on a list that
  only gets shorter). The last shard, which takes every class no other shard names, had also gathered 1898 s summed on Windows against
  646 to 930, so the shards were balanced again, twice: from that run, and then from the first run without the chain (51777093826). A
  class that had the machine to itself takes up to four times as long beside three others (`StackStripeTests` 26 s, then 97), so the
  first balance left the last shard at 1539 s against 748 to 1054. By the second run's times the shards hold 981 to 1102 s on Windows
  and 1144 to 1398 on Linux x64. Balance from a run that has the change in it, not from the one before it.
- **Round 4's test build skips analyzers and XML documentation**, which only report and which `build` still runs over
  the same sources: a full rebuild of the unit test project's graph took 1m55s against 3m50s. The catalog
  preprocessing comes from a cache keyed on its inputs (`.github/actions/catalog-cache`), the Linux x64 shards run
  `build`'s own build (two jobs fewer), and the shards are balanced by chain as well as by sum (`.github/test-shards.json`):
  4 unit and 3 functional, 18 test jobs instead of 19.
- **`ExternalPlateSolverProcessTests.ACancelledSolveKillsTheToolAndRethrows` timed out at 60 s on Windows in round 3**,
  the first of its class to start `pwsh` in that process, and printed nothing. The test now waits for the tool's id
  or the solve, whichever comes first, logs every stage and tool line live, and the stand-in starts its child without
  a cmdlet (module auto-loading is the one first-use cost on its path). The log said it (#2195): `ping` wrote
  to the same output as the stand-in, so now and then the inner process's id landed inside one of ping's lines
  ("Pinging 127.0.0.1 68352with 32 bytes of data:"), no line was an id, and the test waited for one to its timeout. 1 run
  in 120 on a quiet machine. The two probe tests wait for the same id and timed out the same way (#2549), with no log to
  show it. ping has an output of its own since, every test of the class logs, and the class is in
  `TianWen.Lib.Tests.Functional`, with the other tests that start real processes.

## Run 42900071837 (round 4) against the before run, classes at 2 s or more

### unit: 1040 classes, Linux before 2471 s summed, Linux 3149 s summed, Windows 3710 s (182 at 2 s or more shown)

| class | Linux before s | Linux s | Windows s | W/L | tests L/W | failed on W | Windows shard |
|---|---:|---:|---:|---:|---:|---:|---|
| PlanetarySharpeningTests | 152.2 | 190.3 | 281.2 | 1.5 | 39/39 |  | unit-3 |
| ClassicalStarRemoverTests | 76.7 | 152.7 | 235.2 | 1.5 | 17/17 |  | unit-2 |
| SyntheticBackgroundTests | 181.9 | 152.3 | 192.0 | 1.3 | 35/35 |  | unit-2 |
| ViewerWaveletDeriveTests | 67.5 | 166.5 | 191.8 | 1.2 | 21/21 |  | unit-2 |
| DatasetBuildRunnerTests | 96.9 | 43.0 | 168.0 | 3.9 | 18/18 |  | unit-1 |
| ViewerPlanetaryMasterTests | 36.0 | 112.0 | 111.2 | 1.0 | 8/8 |  | unit-3 |
| ViewerPlanetaryLookTests | 38.4 | 106.8 | 77.2 | 0.7 | 6/6 |  | unit-3 |
| DatasetDegradationExporterTests | 106.4 | 86.4 | 88.9 | 1.0 | 48/49 |  | unit-1 |
| SkyTextureTests | 28.8 | 69.8 | 104.3 | 1.5 | 8/8 |  | unit-4 |
| PlanetaryLimbFitTests | 98.3 | 102.1 | 102.4 | 1.0 | 13/13 |  | unit-2 |
| StarInjectionTests | 98.3 | 95.3 | 46.4 | 0.5 | 66/66 |  | unit-1 |
| PlateSolverTests | 81.5 | 55.5 | 69.5 | 1.3 | 21/31 |  | unit-1 |
| VelaMosaicFieldTests | 30.3 | 75.4 | 59.3 | 0.8 | 53/53 |  | unit-3 |
| PlanetaryDegradeTests | 41.5 | 50.6 | 68.8 | 1.4 | 29/29 |  | unit-2 |
| ViewerAutoViewTests | 20.7 | 54.9 | 67.8 | 1.2 | 5/5 |  | unit-3 |
| PlanetaryRenderTests | 67.5 | 47.7 | 41.6 | 0.9 | 12/13 |  | unit-1 |
| PlanetaryCompositionTests | 66.0 | 48.5 | 43.5 | 0.9 | 7/7 |  | unit-1 |
| N2nDenoiserTests | 13.5 | 46.8 | 61.1 | 1.3 | 18/18 |  | unit-3 |
| SaturnLimbFitTests | 57.2 | 52.2 | 55.5 | 1.1 | 7/7 |  | unit-1 |
| DatasetSessionRegistrarTests | 56.1 | 37.1 | 41.8 | 1.1 | 13/13 |  | unit-1 |
| PlanetaryBestStackTests | 29.8 | 52.8 | 38.1 | 0.7 | 3/3 |  | unit-3 |
| ViewerBestStackTests | 13.7 | 48.3 | 52.5 | 1.1 | 12/12 |  | unit-3 |
| PlanetarySpectralRatioTests | 20.7 | 46.3 | 32.8 | 0.7 | 3/3 |  | unit-3 |
| StretchTests_NewPipeline | 21.3 | 29.1 | 44.6 | 1.5 | 15/15 |  | unit-3 |
| StretchTests_DebayeredImageUnlinked | 16.2 | 32.3 | 43.6 | 1.3 | 4/4 |  | unit-3 |
| DatasetTileExporterTests | 10.0 | 38.3 | 43.2 | 1.1 | 11/11 |  | unit-1 |
| PlanetaryColourTests | 36.6 | 42.0 | 29.6 | 0.7 | 18/18 |  | unit-2 |
| PlanetaryCaptureStreamingTests | 16.6 | 8.3 | 41.6 | 5.0 | 8/8 |  | unit-3 |
| OrreryTests | 38.5 | 30.6 | 27.2 | 0.9 | 101/101 |  | unit-1 |
| OnnxTianWenDeconvolverTests | 8.8 | 33.2 | 35.6 | 1.1 | 19/19 |  | unit-3 |
| Planetary.PlanetaryChannelAlignmentTests | 35.3 | 27.3 | 16.4 | 0.6 | 11/11 |  | unit-3 |
| PlanetaryPictureTests | 31.2 | 32.0 | 30.4 | 1.0 | 6/6 |  | unit-2 |
| StarRemovalEvalTests | 21.1 | 20.6 | 29.8 | 1.4 | 10/10 |  | unit-2 |
| ColourAlignmentStackingTests | 21.9 | 27.7 | 28.7 | 1.0 | 9/9 |  | unit-4 |
| Cr2ImportTests | 23.1 | 15.5 | 25.0 | 1.6 | 3/3 |  | unit-4 |
| StackingPipelineRgbBayerSyntheticTest | 2.8 | 6.2 | 24.9 | 4.0 | 2/2 |  | unit-4 |
| PlanetaryLookFitsTests | 18.7 | 24.9 | 20.2 | 0.8 | 2/2 |  | unit-3 |
| PlanetaryGhostTests | 20.1 | 23.2 | 24.5 | 1.1 | 11/11 |  | unit-3 |
| ApertureFromSpectrumTests | 21.4 | 13.8 | 24.3 | 1.8 | 8/8 |  | unit-4 |
| ExternalPlateSolverProcessTests | 20.5 | 20.3 | 23.2 | 1.1 | 4/4 |  | unit-4 |
| Tycho2PartialCatalogTests | 23.0 | 13.7 | 18.2 | 1.3 | 9/9 |  | unit-4 |
| NightCalendarTests | 21.6 | 20.0 | 22.1 | 1.1 | 23/23 |  | unit-4 |
| GuideStarAcceptanceTests | 21.9 | 13.5 | 15.5 | 1.1 | 53/53 |  | unit-4 |
| PlanetaryFrameTimeOrderTests | 11.4 | 17.5 | 21.3 | 1.2 | 6/6 |  | unit-3 |
| SaturationStackingTests | 11.9 | 20.1 | 18.5 | 0.9 | 7/7 |  | unit-4 |
| StackingIntermediateDumpTests | 3.5 | 7.2 | 19.9 | 2.8 | 3/3 |  | unit-4 |
| CorruptReadoutTests | 3.7 | 5.3 | 19.5 | 3.7 | 5/5 |  | unit-4 |
| LightGradingTests | 7.3 | 19.5 | 17.7 | 0.9 | 42/42 |  | unit-4 |
| PoleMasterFrameSolveTests | 10.4 | 13.0 | 19.4 | 1.5 | 2/2 |  | unit-4 |
| CometModelTests | 11.9 | 15.4 | 18.7 | 1.2 | 10/10 |  | unit-4 |
| OrreryCometTests | 18.1 | 11.8 | 10.4 | 0.9 | 35/35 |  | unit-1 |
| PlanetaryTrainingPairsTests | 6.9 | 14.1 | 17.9 | 1.3 | 2/2 |  | unit-3 |
| DALCameraVideoTests | 2.1 | 3.2 | 15.7 | 5.0 | 35/35 |  | unit-4 |
| PlanetaryPointKeepTests | 2.2 | 4.2 | 15.1 | 3.6 | 2/2 |  | unit-3 |
| DatasetCrossNightExporterTests | 6.4 | 14.7 | 6.1 | 0.4 | 17/17 |  | unit-1 |
| ViewerAutoFrameDemandTests | 8.2 | 11.6 | 14.4 | 1.2 | 8/8 |  | unit-3 |
| SkyMapPlanetDiscTests | 4.1 | 7.9 | 14.1 | 1.8 | 36/36 |  | unit-4 |
| ViewerBestViewTests | 5.6 | 8.1 | 14.0 | 1.7 | 2/2 |  | unit-3 |
| BiasPedestalFallbackTests | 1.8 | 9.8 | 13.4 | 1.4 | 1/1 |  | unit-4 |
| PlanetaryIdentificationTests | 7.8 | 11.8 | 13.4 | 1.1 | 10/10 |  | unit-3 |
| SimbadMergeSnapshotTests | 8.5 | 13.3 | 12.1 | 0.9 | 20/20 |  | unit-4 |
| StretchTests_MonoImage | 1.9 | 5.4 | 13.2 | 2.4 | 2/2 |  | unit-3 |
| AlignmentPointMatchingTests | 10.0 | 13.0 | 10.0 | 0.8 | 3/3 |  | unit-4 |
| Tycho2RegionBakeProbe | 6.2 | 9.0 | 13.0 | 1.4 | 2/3 |  | unit-4 |
| SyntheticStarDetectionTests | 2.0 | 12.3 | 4.8 | 0.4 | 26/26 |  | unit-2 |
| InheritedWhiteBalanceStampTests | 12.3 | 10.8 | 3.1 | 0.3 | 2/2 |  | unit-4 |
| SaturnDerotationTests | 12.2 | 7.2 | 6.8 | 0.9 | 2/2 |  | unit-1 |
| FindBestFocusTests | 8.4 | 5.8 | 11.9 | 2.1 | 5/5 |  | unit-4 |
| TexturedHoleFillTests | 5.0 | 6.5 | 11.4 | 1.7 | 1/1 |  | unit-4 |
| DrizzleParallelBitIdentityTests | 3.1 | 11.1 | 3.1 | 0.3 | 13/13 |  | unit-4 |
| GpuStretchPipelineTests | 11.0 | 9.5 | 0.0 | 0.0 | 26/0 |  |  |
| DrizzleOutlierRejectionTests | 1.8 | 1.5 | 10.4 | 6.7 | 5/5 |  | unit-4 |
| DatasetPsfNoiseReportTests | 6.8 | 10.2 | 5.3 | 0.5 | 17/17 |  | unit-1 |
| PlanetaryFinishingTests | 2.3 | 6.0 | 10.1 | 1.7 | 7/7 |  | unit-3 |
| CanonPreviewRobustnessTests | 9.7 | 7.0 | 7.6 | 1.1 | 19/19 |  | unit-4 |
| DebayerRegressionTests | 6.4 | 6.7 | 9.6 | 1.4 | 5/5 |  | unit-4 |
| StackingPipelineRgbBayerDrizzleTest | 4.2 | 9.1 | 3.2 | 0.3 | 3/3 |  | unit-4 |
| SaveTargetExtensionTests | 2.4 | 2.8 | 9.1 | 3.3 | 10/10 |  | unit-4 |
| TiffRoundTripTests | 6.2 | 9.0 | 7.2 | 0.8 | 6/6 |  | unit-4 |
| StarRemoverRunnerTests | 7.9 | 7.9 | 8.9 | 1.1 | 17/17 |  | unit-2 |
| Tycho2RegionSelectorTests | 7.7 | 7.3 | 8.9 | 1.2 | 7/7 |  | unit-4 |
| FakeFieldSolveProbe | 8.8 | 4.3 | 1.7 | 0.4 | 6/6 |  | unit-4 |
| Tycho2LiteLookupParityTests | 2.0 | 3.7 | 8.8 | 2.4 | 1/1 |  | unit-4 |
| CometRepositoryTests | 2.2 | 3.4 | 8.4 | 2.5 | 17/17 |  | unit-4 |
| SyntheticClusterExportTests | 2.2 | 8.2 | 2.9 | 0.3 | 4/4 |  | unit-2 |
| DeviceOwnershipTests | 7.6 | 8.0 | 4.0 | 0.5 | 20/20 |  | unit-4 |
| FindStarsFromFitsFileTests | 4.6 | 7.5 | 6.9 | 0.9 | 12/12 |  | unit-4 |
| ViewerSkyBackdropAgreementTests | 1.8 | 4.3 | 7.5 | 1.7 | 10/10 |  | unit-3 |
| StandardErrorPlaneTests | 3.3 | 7.5 | 2.1 | 0.3 | 22/22 |  | unit-4 |
| PolarAlignmentRampIntegrationTests | 4.3 | 6.7 | 7.4 | 1.1 | 1/1 |  | unit-4 |
| PlanetaryInverseTests | 4.9 | 7.3 | 6.6 | 0.9 | 8/8 |  | unit-3 |
| ContrastBoostTests | 1.0 | 2.0 | 7.2 | 3.6 | 15/15 |  | unit-4 |
| StretchTests_ColorImageLuma | 4.8 | 7.2 | 6.0 | 0.8 | 1/1 |  | unit-3 |
| PlanetaryLimbKernelTests | 4.7 | 7.2 | 4.4 | 0.6 | 1/1 |  | unit-2 |
| Tycho2BulkInjectionTests | 4.7 | 4.7 | 7.1 | 1.5 | 5/5 |  | unit-4 |
| SharedAppDataFileTests | 1.9 | 5.3 | 7.0 | 1.3 | 4/5 |  | unit-4 |
| ViewerDisplayMemoryE2ETests | 0.4 | 0.5 | 6.9 | 14.3 | 16/16 |  | unit-3 |
| PlanetaryApStackTests | 2.3 | 6.9 | 1.1 | 0.2 | 12/12 |  | unit-3 |
| NightSummaryTests | 3.7 | 6.8 | 4.6 | 0.7 | 10/10 |  | unit-4 |
| SolverSamplingFloorTests | 3.1 | 2.1 | 6.7 | 3.1 | 6/6 |  | unit-4 |
| PlanetaryCeilingsTests | 1.8 | 3.6 | 6.5 | 1.8 | 8/8 |  | unit-3 |
| DebayerRegionTests | 2.9 | 3.9 | 6.4 | 1.7 | 2/2 |  | unit-4 |
| SolveHintCacheTests | 2.7 | 3.1 | 6.4 | 2.1 | 4/4 |  | unit-4 |
| StarDetectionRetryProbe | 1.0 | 3.6 | 6.2 | 1.7 | 7/7 |  | unit-2 |
| PlateSolveParityRaceTests | 0.3 | 0.6 | 6.0 | 10.8 | 5/5 |  | unit-4 |
| Cr3ImportTests | 5.9 | 3.0 | 4.3 | 1.5 | 2/2 |  | unit-4 |
| CometMaskTests | 5.5 | 1.8 | 3.4 | 1.9 | 10/10 |  | unit-4 |
| SkyMapDarkNebulaScreenFilterTests | 4.1 | 5.0 | 5.4 | 1.1 | 6/6 |  | unit-4 |
| DatasetSplitAndParityTests | 0.8 | 5.2 | 2.7 | 0.5 | 7/7 |  | unit-1 |
| ClassicalBackgroundExtractorTests | 1.1 | 5.0 | 2.8 | 0.6 | 19/19 |  | unit-2 |
| RealFrameSolveTests | 3.0 | 5.0 | 3.7 | 0.7 | 2/2 |  | unit-4 |
| FakeTimePumpTests | 1.6 | 4.9 | 3.0 | 0.6 | 6/6 |  | unit-4 |
| StretchLinkedRealImageWhiteBalanceTests | 0.3 | 1.6 | 4.9 | 3.1 | 2/2 |  | unit-3 |
| OrreryGpuTests | 4.9 | 4.1 | 0.0 | 0.0 | 7/0 |  |  |
| ViewerEnhancePopoverTests | 0.6 | 2.6 | 4.8 | 1.8 | 41/41 |  | unit-3 |
| TonightsBestTests | 4.8 | 3.9 | 3.0 | 0.8 | 15/15 |  | unit-4 |
| SkyMapDeepLinkTests | 3.2 | 3.5 | 4.7 | 1.3 | 7/7 |  | unit-4 |
| CaptureStatisticsFileTests | 1.7 | 4.4 | 1.7 | 0.4 | 3/3 |  | unit-4 |
| ViewerTonePopoverTests | 0.2 | 0.6 | 4.4 | 7.1 | 12/12 |  | unit-3 |
| LiveCloudJudgeTests | 0.6 | 0.6 | 4.3 | 6.9 | 7/7 |  | unit-4 |
| LayoutRectSweep | 3.0 | 4.1 | 3.1 | 0.8 | 1/1 |  | unit-4 |
| DatasetGradientFrameExporterTests | 0.8 | 2.5 | 4.0 | 1.6 | 7/7 |  | unit-1 |
| ImageTransformTests | 3.9 | 2.4 | 0.5 | 0.2 | 5/5 |  | unit-4 |
| PlanetaryCaptureLiveViewTests | 1.9 | 0.8 | 3.8 | 5.0 | 10/10 |  | unit-3 |
| PlanetaryMoonProbeTests | 2.1 | 3.8 | 3.4 | 0.9 | 8/8 |  | unit-3 |
| StretchedNoiseTests | 1.2 | 3.8 | 3.4 | 0.9 | 10/10 |  | unit-3 |
| FindStarsFromCameraImageTests | 3.8 | 1.6 | 1.4 | 0.9 | 6/6 |  | unit-4 |
| ExpectedSkyModelTests | 0.8 | 3.1 | 3.8 | 1.2 | 8/8 |  | unit-4 |
| InfoPanelLiveStackViewerTests | 3.7 | 3.3 | 3.5 | 1.0 | 6/6 |  | unit-4 |
| NeuralGuideTrainerTests | 3.6 | 1.6 | 2.2 | 1.4 | 4/4 |  | unit-4 |
| SyntheticLuminanceTests | 0.2 | 3.5 | 0.9 | 0.3 | 4/4 |  | unit-2 |
| ChannelOffsetsTests | 2.3 | 1.7 | 3.5 | 2.1 | 15/15 |  | unit-4 |
| StretchTests_ColorImagelinked | 0.4 | 0.9 | 3.5 | 4.0 | 1/1 |  | unit-3 |
| HdHipCrossSnapshotTests | 1.2 | 1.6 | 3.5 | 2.3 | 2/2 |  | unit-4 |
| StarMagnitudeIndexTests | 3.1 | 2.3 | 3.5 | 1.5 | 14/14 |  | unit-2 |
| CelestialObjectDBTests | 1.9 | 2.6 | 3.5 | 1.4 | 356/356 |  | unit-4 |
| StarDetectionSkyTriggerTests | 0.6 | 3.4 | 3.0 | 0.9 | 1/1 |  | unit-2 |
| TiffReadoutTileTests | 2.0 | 3.4 | 2.7 | 0.8 | 52/52 |  | unit-4 |
| SkyMapPinnedOnlyGatherTests | 2.8 | 3.4 | 3.4 | 1.0 | 7/7 |  | unit-4 |
| RegistrationComparisonTests | 3.1 | 3.4 | 2.1 | 0.6 | 10/10 |  | unit-4 |
| RaDecCellEnumerationTests | 1.2 | 1.3 | 3.3 | 2.5 | 2/2 |  | unit-4 |
| SpccWhiteReferenceProbe | 1.9 | 2.3 | 3.2 | 1.4 | 1/1 |  | unit-4 |
| DatasetStarlessReportTests | 1.1 | 3.1 | 2.8 | 0.9 | 1/1 |  | unit-1 |
| SaturnRingFaceTests | 1.1 | 1.4 | 3.1 | 2.2 | 5/5 |  | unit-1 |
| SyntheticCatalogProjectionTests | 1.2 | 2.0 | 2.9 | 1.4 | 6/6 |  | unit-2 |
| OrreryNightTests | 1.0 | 2.9 | 0.6 | 0.2 | 2/2 |  | unit-1 |
| FaintFrameStretchStatsTests | 1.5 | 1.3 | 2.8 | 2.1 | 8/8 |  | unit-4 |
| PhotometricTransparencyTests | 2.1 | 2.1 | 2.8 | 1.3 | 8/8 |  | unit-4 |
| PlanetaryCaptureInterludeTests | 1.0 | 1.0 | 2.8 | 2.8 | 11/12 |  | unit-3 |
| PlanetaryReframeTests | 2.8 | 2.3 | 2.4 | 1.1 | 3/3 |  | unit-3 |
| GuiWindowTests | 0.0 | 0.0 | 2.7 |  | 0/1 |  | unit-4 |
| ExpectedSkyFitterTests | 1.7 | 2.7 | 0.9 | 0.3 | 3/3 |  | unit-4 |
| CelestialObjectDBBenchmarkTests | 1.6 | 2.2 | 2.6 | 1.2 | 4/4 |  | unit-4 |
| CoverageEdgeWalkTests | 1.6 | 1.5 | 2.6 | 1.7 | 11/11 |  | unit-4 |
| ViewerDisplayMemoryTests | 0.0 | 0.2 | 2.6 | 12.0 | 6/6 |  | unit-3 |
| SkyMapHoverAndPictureTests | 1.1 | 1.7 | 2.6 | 1.5 | 38/38 |  | unit-4 |
| IncrementalSolverTests | 2.5 | 1.9 | 2.0 | 1.1 | 13/13 |  | unit-4 |
| SpccBeforeEnhanceTests | 0.5 | 1.4 | 2.5 | 1.8 | 30/30 |  | unit-4 |
| PlanetaryFrameDerotationTests | 0.1 | 0.2 | 2.5 | 15.0 | 7/7 |  | unit-3 |
| MoffatCompositionTests | 1.8 | 1.6 | 2.5 | 1.6 | 14/14 |  | unit-4 |
| ViewerGradeVerdictE2ETests | 1.2 | 2.5 | 1.9 | 0.8 | 8/8 |  | unit-3 |
| PlanetaryBayerTwinTests | 0.6 | 1.8 | 2.5 | 1.3 | 7/7 |  | unit-3 |
| PlanetaryPowerSpectrumTests | 1.8 | 2.4 | 2.3 | 1.0 | 2/2 |  | unit-3 |
| PlanetaryWaveletGainsTests | 2.0 | 2.4 | 1.3 | 0.6 | 6/6 |  | unit-3 |
| SharpenPipelineTests | 0.9 | 1.4 | 2.3 | 1.6 | 29/29 |  | unit-4 |
| Tycho2MemberManifestTests | 1.3 | 2.0 | 2.3 | 1.2 | 17/17 |  | unit-4 |
| ViewerObjectSelectionTests | 0.6 | 2.3 | 1.8 | 0.8 | 32/32 |  | unit-3 |
| ModelContractTests | 0.1 | 0.1 | 2.3 | 31.3 | 32/32 |  | unit-4 |
| StackingCloudEmptiedGroupTest | 0.8 | 2.3 | 0.9 | 0.4 | 3/3 |  | unit-4 |
| OrreryPanelTests | 2.3 | 1.6 | 1.8 | 1.1 | 12/12 |  | unit-1 |
| OrreryCompassTests | 2.2 | 1.8 | 1.9 | 1.0 | 7/7 |  | unit-1 |
| DatasetGradientReportTests | 0.4 | 1.1 | 2.1 | 2.0 | 21/21 |  | unit-1 |
| SkyMapAtlasNightCurveTests | 1.0 | 1.2 | 2.1 | 1.8 | 20/20 |  | unit-4 |
| ViewerSkyPaletteRoutingTests | 0.1 | 1.6 | 2.1 | 1.3 | 2/2 |  | unit-3 |
| QuadScaleRecoveryTests | 1.2 | 1.1 | 2.1 | 1.9 | 5/5 |  | unit-4 |
| ViewerWaveletDialRangeTests | 2.1 | 0.2 | 0.1 | 0.4 | 5/5 |  | unit-3 |
| SyntheticClusterSceneTests | 1.5 | 1.7 | 2.1 | 1.3 | 14/14 |  | unit-2 |
| GpuVngDebayerParityTests | 2.1 | 1.7 | 0.0 | 0.0 | 20/0 |  |  |
| ViewerWhiteBalancePopoverTests | 0.2 | 0.7 | 2.1 | 3.1 | 16/16 |  | unit-3 |
| SessionAutoFocusFrameCaptureTests | 2.0 | 1.6 | 1.7 | 1.1 | 2/2 |  | unit-4 |
| ViewerRepaintResidueTests | 0.3 | 0.6 | 2.0 | 3.3 | 7/7 |  | unit-3 |
| StarStatisticsTests | 0.4 | 1.9 | 2.0 | 1.1 | 10/10 |  | unit-2 |

#### unit: the 30 slowest tests

| test | Linux before s | Linux s | Windows s |
|---|---:|---:|---:|
| ClassicalStarRemoverTests.AColourFieldWithUnequalChannelSkiesStillHasItsStarsSubtracted | 16.8 | 32.4 | 60.2 |
| PlanetaryBestStackTests.ADerotatedRunCountsItsLimbFitLoadsAndReportsEveryStageOnceInOrder | 29.6 | 52.7 | 38.0 |
| SkyTextureTests.SparseSharpStructureFillsTheTailThatTheMadIgnores | 4.6 | 6.0 | 50.1 |
| ViewerPlanetaryMasterTests.AMastersStopShowsWhatPlanetarySharpenWritesAtThatStrength(dpi: 1) | 10.7 | 43.5 | 32.6 |
| PlanetaryLimbFitTests.EachChannelIsFittedAgainstItsOwnLimbAndOneWithNoDiskKeepsTheSharedFit | 40.5 | 39.6 | 36.1 |
| PlanetaryCaptureStreamingTests.AutoRecenterOffLeavesTheRoiWindowFixed | 12.9 | 7.0 | 38.4 |
| SyntheticBackgroundTests.ByAreaACutHoldsKnotsPerExportCellOfItsArea | 36.0 | 0.6 | 0.4 |
| ViewerPlanetaryLookTests.TheLiveStackedViewDrawsTheLookOnTheMastersADeriveBalanced(dpi: 1) | 13.3 | 35.3 | 14.7 |
| ViewerPlanetaryLookTests.TheLiveStackedViewDrawsTheLookOnTheMastersADeriveBalanced(dpi: 1.5) | 11.4 | 34.8 | 19.4 |
| ViewerPlanetaryMasterTests.AMastersStopShowsWhatPlanetarySharpenWritesAtThatStrength(dpi: 1.5) | 10.8 | 34.3 | 29.8 |
| N2nDenoiserTests.TheChunkSeamsDoNotShowInTheStitchedOutput(overlap: 128) | 8.1 | 26.8 | 33.3 |
| ViewerWaveletDeriveTests.DeriveOnAColourCaptureMovesEveryLaterMastersColoursOntoGreen(dpi: 1.5) | 10.7 | 25.0 | 33.1 |
| ViewerWaveletDeriveTests.DeriveTakesTheBalanceSaturationChosenInThePanel(dpi: 1) | 10.6 | 32.6 | 31.0 |
| PlanetaryColourTests.ASaturnsGlobeIsBalancedToSaturnsColourWhereItsRingsLeaveItClear | 28.4 | 32.2 | 15.8 |
| PlanetarySharpeningTests.ADerivationReportsItsStagesInOrderOnAColourMaster | 11.6 | 16.7 | 31.4 |
| PlanetarySpectralRatioTests.TheFitFindsTheR0ARatioWasMadeAt | 14.6 | 30.6 | 21.9 |
| ViewerWaveletDeriveTests.DeriveOnAColourCaptureMovesEveryLaterMastersColoursOntoGreen(dpi: 1) | 10.9 | 24.5 | 30.2 |
| StarInjectionTests.AMeasureTheFitCannotReachIsShrunkTowardIndependent | 29.5 | 23.1 | 12.2 |
| SyntheticBackgroundTests.ASteeredTextureRunsAlongThePlatesCoarseContoursWhereAnIsotropicOneDoesNot | 5.2 | 7.0 | 29.5 |
| ViewerWaveletDeriveTests.DeriveTakesTheBalanceSaturationChosenInThePanel(dpi: 1.5) | 11.0 | 29.0 | 27.9 |
| SkyTextureTests.WhiteNoiseReadsAFlatSpectrumAndNoKurtosis | 5.8 | 28.9 | 2.2 |
| SaturnLimbFitTests.TheLimbFitFindsAnEdgeOnSaturnWhereItWasPut(instant: "2025-11-25T19:00:00Z") | 25.1 | 17.5 | 28.8 |
| StarInjectionTests.AFlatTruthReadsTheSameGainInEveryBandOnceTheSkyBiasIsTakenOff | 18.1 | 28.5 | 9.4 |
| SyntheticBackgroundTests.AWanderLoosensTheTieToTheCoarseContoursButKeepsTheTextureOneWay | 21.1 | 27.6 | 19.8 |
| PlanetaryCompositionTests.TheJoinAveragesOnlyTheStacksThatReachAPixelThroughTheStepFilesAsInTheRecipe | 26.7 | 17.8 | 16.6 |
| SyntheticBackgroundTests.TailsFromASmoothPlateDrawASmootherTextureThanTheOneWidth | 26.6 | 20.6 | 24.5 |
| OnnxTianWenDeconvolverTests.TheShippedDeconvolverIsThePythonRuntime | 6.6 | 23.6 | 25.9 |
| DatasetBuildRunnerTests.Run_Resume_RedoesASessionWhoseInputsMovedOrWhoseMasterIsIncomplete_AndOnlyThat | 10.1 | 4.8 | 24.0 |
| DatasetBuildRunnerTests.Run_Resume_RedoesAMovedSession_AndRebuildsOnlyTheNamedSessions | 12.2 | 6.5 | 23.5 |
| SyntheticBackgroundTests.AFineSteerFollowsThePlatesOwnFineStructureWhereItDisagreesWithTheCoarse | 13.4 | 15.1 | 23.3 |

### functional: 109 classes, Linux before 0 s summed, Linux 1171 s summed, Windows 1389 s (65 at 2 s or more shown)

(run 42751729433 printed no per-test times for this suite, so its before column is empty)

| class | Linux before s | Linux s | Windows s | W/L | tests L/W | failed on W | Windows shard |
|---|---:|---:|---:|---:|---:|---:|---|
| FakeCameraMountCouplingTests | 0.0 | 139.4 | 152.3 | 1.1 | 15/15 |  | functional-2 |
| NodeRunsProcessTests | 0.0 | 136.1 | 142.3 | 1.0 | 2/2 |  | functional-1 |
| SessionImagingTests | 0.0 | 51.3 | 126.7 | 2.5 | 16/16 |  | functional-1 |
| SessionObservationLoopTests | 0.0 | 86.1 | 92.6 | 1.1 | 18/18 |  | functional-2 |
| EquipmentFlowProcessTests | 0.0 | 73.5 | 75.9 | 1.0 | 1/1 |  | functional-2 |
| MotionOperationTests | 0.0 | 42.3 | 51.2 | 1.2 | 23/23 |  | functional-1 |
| NodePlanetaryTests | 0.0 | 42.4 | 49.2 | 1.2 | 11/11 |  | functional-1 |
| QuitThroughTheNodeTests | 0.0 | 47.8 | 43.5 | 0.9 | 11/11 |  | functional-3 |
| NodePolarAlignmentTests | 0.0 | 37.5 | 42.7 | 1.1 | 7/7 |  | functional-1 |
| GuideDarkLibraryNodeTests | 0.0 | 33.3 | 11.9 | 0.4 | 4/4 |  | functional-3 |
| NodeKeeperProcessTests | 0.0 | 16.9 | 31.0 | 1.8 | 7/7 |  | functional-1 |
| SlewLessSessionTests | 0.0 | 30.4 | 24.1 | 0.8 | 3/3 |  | functional-2 |
| PlanetarySequenceThroughTheGuiTests | 0.0 | 26.4 | 29.5 | 1.1 | 1/1 |  | functional-2 |
| PlanetaryRecordingThroughTheNodeTests | 0.0 | 23.7 | 11.0 | 0.5 | 4/4 |  | functional-2 |
| LocalNodeLauncherTests | 0.0 | 16.4 | 21.4 | 1.3 | 20/20 |  | functional-2 |
| NodeLiveViewTests | 0.0 | 18.4 | 20.7 | 1.1 | 6/6 |  | functional-1 |
| SessionPhaseTests | 0.0 | 15.5 | 19.2 | 1.2 | 6/6 |  | functional-3 |
| NodeGuidingTests | 0.0 | 4.9 | 18.3 | 3.8 | 4/4 |  | functional-3 |
| GuiContextGatingTests | 0.0 | 9.1 | 18.1 | 2.0 | 9/9 |  | functional-3 |
| MirrorParityTests | 0.0 | 12.7 | 17.7 | 1.4 | 1/1 |  | functional-1 |
| PlanetaryThroughTheNodeTests | 0.0 | 17.6 | 11.2 | 0.6 | 5/5 |  | functional-2 |
| MeridianFlipVerificationSessionTests | 0.0 | 15.3 | 17.3 | 1.1 | 5/5 |  | functional-1 |
| GuideLoopTests | 0.0 | 17.1 | 12.0 | 0.7 | 19/19 |  | functional-3 |
| NodeJournalProcessTests | 0.0 | 10.9 | 17.1 | 1.6 | 3/3 |  | functional-1 |
| NodeJournalServiceTests | 0.0 | 13.7 | 16.9 | 1.2 | 19/19 |  | functional-3 |
| EquipmentThroughTheNodeTests | 0.0 | 14.1 | 16.7 | 1.2 | 10/10 |  | functional-1 |
| LocalNodeConnectionTests | 0.0 | 14.5 | 16.4 | 1.1 | 8/8 |  | functional-2 |
| SessionCloudTests | 0.0 | 13.8 | 16.1 | 1.2 | 4/4 |  | functional-2 |
| NodeAccessTests | 0.0 | 13.6 | 16.0 | 1.2 | 17/17 |  | functional-3 |
| NodePresenceTests | 0.0 | 15.1 | 15.2 | 1.0 | 2/2 |  | functional-3 |
| RigSiteTests | 0.0 | 5.8 | 13.5 | 2.3 | 6/6 |  | functional-3 |
| NodeFrameStreamTests | 0.0 | 10.5 | 12.9 | 1.2 | 6/6 |  | functional-3 |
| LiveSessionThroughTheNodeTests | 0.0 | 12.2 | 11.9 | 1.0 | 7/7 |  | functional-3 |
| SessionFilterTests | 0.0 | 3.7 | 11.1 | 3.0 | 3/3 |  | functional-3 |
| CliVerbsThroughTheNodeTests | 0.0 | 8.4 | 10.5 | 1.2 | 14/14 |  | functional-3 |
| RunsThroughTheNodeTests | 0.0 | 8.8 | 9.1 | 1.0 | 6/6 |  | functional-3 |
| DeviceStateTests | 0.0 | 8.3 | 8.9 | 1.1 | 3/3 |  | functional-3 |
| NodeActiveProfileTests | 0.0 | 2.4 | 8.4 | 3.5 | 3/3 |  | functional-1 |
| TuiEquipmentSlotClickTests | 0.0 | 7.7 | 8.2 | 1.1 | 8/8 |  | functional-3 |
| SessionAutoFocusTests | 0.0 | 5.7 | 7.3 | 1.3 | 7/7 |  | functional-3 |
| NodeRunLifecycleTests | 0.0 | 5.4 | 7.2 | 1.3 | 13/13 |  | functional-3 |
| NodeSolveTests | 0.0 | 4.4 | 7.0 | 1.6 | 4/4 |  | functional-3 |
| AlpacaServerRoundTripTests | 0.0 | 2.6 | 6.5 | 2.5 | 15/15 |  | functional-3 |
| RigCommandRoutingTests | 0.0 | 5.9 | 6.3 | 1.1 | 3/3 |  | functional-3 |
| PlanetaryFilterChangeTests | 0.0 | 3.1 | 6.0 | 1.9 | 2/2 |  | functional-3 |
| SessionLifecycleTests | 0.0 | 3.6 | 5.7 | 1.6 | 31/31 |  | functional-3 |
| LocalProfileAtConnectTests | 0.0 | 5.5 | 5.5 | 1.0 | 1/1 |  | functional-3 |
| RigControlTests | 0.0 | 4.1 | 5.0 | 1.2 | 2/2 |  | functional-3 |
| NodePreviewExposureTests | 0.0 | 4.1 | 4.8 | 1.2 | 5/5 |  | functional-3 |
| GuiNodeHarnessAskAgainTests | 0.0 | 3.6 | 4.8 | 1.3 | 3/3 |  | functional-3 |
| HostingApiTests | 0.0 | 0.9 | 4.6 | 5.1 | 30/30 |  | functional-3 |
| SharedMemoryProcessTests | 0.0 | 3.4 | 4.2 | 1.2 | 1/1 |  | functional-3 |
| RemoteRigContactTests | 0.0 | 2.0 | 4.2 | 2.1 | 1/1 |  | functional-3 |
| NodeDarkLibraryTests | 0.0 | 3.1 | 4.0 | 1.3 | 5/5 |  | functional-3 |
| NodePlanetaryFindTests | 0.0 | 2.4 | 3.4 | 1.4 | 1/1 |  | functional-1 |
| CameraOperationTests | 0.0 | 0.2 | 3.4 | 15.9 | 9/9 |  | functional-3 |
| PlanetaryReadoutsThroughTheNodeTests | 0.0 | 3.1 | 2.2 | 0.7 | 1/1 |  | functional-2 |
| NodeFrameTests | 0.0 | 2.2 | 3.1 | 1.4 | 8/8 |  | functional-3 |
| NodeActuationGateTests | 0.0 | 0.7 | 3.1 | 4.2 | 27/27 |  | functional-3 |
| SessionScoutAndProbeTests | 0.0 | 1.7 | 3.0 | 1.7 | 14/14 |  | functional-3 |
| PlanetaryFilterThroughTheNodeTests | 0.0 | 2.3 | 2.6 | 1.1 | 1/1 |  | functional-2 |
| GuiderCalibrationOnFakeGuideCameraTests | 0.0 | 1.8 | 2.5 | 1.4 | 1/1 |  | functional-3 |
| NodeGuideLoopTests | 0.0 | 2.1 | 2.5 | 1.2 | 3/3 |  | functional-3 |
| TuiLiveSessionRigRowsTests | 0.0 | 2.4 | 2.3 | 1.0 | 2/2 |  | functional-3 |
| ControlRequestOnThisComputerTests | 0.0 | 2.3 | 2.3 | 1.0 | 2/2 |  | functional-3 |

#### functional: the 30 slowest tests

| test | Linux before s | Linux s | Windows s |
|---|---:|---:|---:|
| EquipmentFlowProcessTests.TheEquipmentTabsFlowsRunOverTheSocketAgainstASpawnedNode |  | 73.5 | 75.9 |
| NodeRunsProcessTests.AnInteractiveRunStopsAGraceAfterItsLastClientGoesAndAClientBackWithinItKeepsIt |  | 70.4 | 74.3 |
| NodeRunsProcessTests.ASessionAndADarkLibraryGoOnWithTheirLastClientGone |  | 65.6 | 68.0 |
| FakeCameraMountCouplingTests.GivenBuiltInGuiderWithMisalignedSkywatcherAndCameraPulseWhenCalibrateAndGuideThenStaysLockedWhileMountDrifts |  | 38.9 | 43.4 |
| SessionImagingTests.GivenFilterLadderAlternatingEveryFrameWhenFocusDriftsSlowlyThenRefocusFires |  | 9.3 | 32.4 |
| NodePolarAlignmentTests.AWatchedRunGoesOnAClientBackWithinTheGraceKeepsItAndAnUnwatchedOneStops |  | 32.2 | 32.2 |
| GuideDarkLibraryNodeTests.GuideDarkLibraryTakesAFrameSetPerExposureInTheGuideCamerasFolderAndTheLoopAppliesThem |  | 31.7 | 9.6 |
| PlanetarySequenceThroughTheGuiTests.AStartedSequenceRunsOnTheNodeAndThePanelsStateFollowsItToItsEnd |  | 26.4 | 29.5 |
| FakeCameraMountCouplingTests.FreshNeuralModelTrainsStablyAndSavesNewSample |  | 22.8 | 22.8 |
| FakeCameraMountCouplingTests.GivenCloudWhenGuidingRestartsWithReusedCalibrationThenAcquisitionFailsLoudly |  | 18.3 | 22.1 |
| QuitThroughTheNodeTests.WithACameraCoolingItOffersToWarmItUpAndTheNodeDoes |  | 21.4 | 21.5 |
| FakeCameraMountCouplingTests.GivenCloudDuringGuidingThenStatusReportsLostLockAndRecoversOnClear |  | 16.9 | 21.0 |
| FakeCameraMountCouplingTests.GivenCloudDuringFirstCalibrationWhenItClearsThenRetrySucceedsAndGuides |  | 18.5 | 20.4 |
| FakeCameraMountCouplingTests.GivenGuidingWhenDitherThenSettleCompletesViaGetSettleProgressAlone |  | 20.4 | 17.8 |
| SessionImagingTests.GivenStartOfNightAutoFocusWhenFocusDriftsAtALongerExposureThenRefocusFiresAndFiresAgain |  | 5.5 | 19.1 |
| SessionObservationLoopTests.GivenSkywatcherWithLimitsWhenTargetCrossesMeridianThenItFlipsAndTheLimitStaysClear |  | 15.1 | 18.6 |
| MirrorParityTests.ASessionSeenThroughAMirrorMatchesItSeenInProcess |  | 12.7 | 17.7 |
| SessionObservationLoopTests.GivenSkywatcherWithAFlipConfiguredLaterThanTheLimitThenTheLimitStopsTheRunAsALimit |  | 15.7 | 15.7 |
| SessionObservationLoopTests.GivenAcrossMeridianTargetWhenHACrossesDeadbandThenFlipAndContinueImaging |  | 15.3 | 4.8 |
| NodePresenceTests.APromptWaitsForAWindowThatKeepsDrawingAndIsLetGoOnceItFreezes |  | 15.0 | 15.0 |
| LocalNodeConnectionTests.AWindowWhoseNodeWentFindsItsNodeAgain |  | 14.2 | 14.7 |
| MotionOperationTests.AGotoAwayFromThePoleNeverReadsTheSiteLatitude |  | 13.7 | 14.1 |
| NodePlanetaryTests.ARecordingFinishesItsDurationThoughNobodyWatchesAndTheLiveViewStopsAGraceAfter |  | 13.3 | 13.8 |
| MotionOperationTests.AGotoAtTheSitesPoleGoesHomeAndAnyOtherDoesNot(dec: 70, expectedHomeCalls: 0, expectedStep: null) |  | 13.6 | 13.8 |
| SlewLessSessionTests.AFlipTurnsRaAHalfTurnAtOnceThenWaitsForTheOperatorToSwingDecOverThePole |  | 12.5 | 9.8 |
| SlewLessSessionTests.ARigThatCannotGotoIsCentredWithItsOwnRaMotorAndTheOperatorsDec |  | 12.2 | 9.0 |
| SessionImagingTests.GivenHighAltitudeTargetWhenImagingLoopThenHighUtilization(subSeconds: 20, leastUtilization: 0.75) |  | 4.7 | 11.8 |
| SessionImagingTests.GivenHighMinAltitudeWhenTargetDropsBelowThenImagingStopsEarly |  | 11.3 | 11.3 |
| NodeLiveViewTests.ALiveViewNobodyWatchesStopsOnceTheGraceIsSpent |  | 10.3 | 11.1 |
| NodePlanetaryTests.ACaptureNobodyWatchesStopsOnceTheGraceIsSpent |  | 10.2 | 10.9 |

## What the tests allocate (#2345)

The tables above are times. A test's time is not only its own work: the test host runs a workstation collector, so
every collection stops every thread, and a test that allocates gigabytes slows each test running beside it.
SharpAstro/Codecs measured that on its suite (its issue #92: half of one test's wall time in the full suite was
collector pauses that other tests caused) and cut its suite from 276 to 71 GiB allocated. This is the same
measurement here.

    $env:TIANWEN_TEST_COST_FILE = "C:/temp/cost.tsv"
    dotnet test TianWen.Lib.Tests -c Release --no-build --parallel none --filter "FullyQualifiedName~ClassicalStarRemoverTests"
    python tools/test-cost-report.py C:/temp/cost.tsv --top 30 --per-test 15

`TestCostProbe` (registered on the unit test assembly) appends one line a test: its wall time, the bytes allocated,
the collections of each generation and the time the collector held every thread, all read off the PROCESS's counters.
So a line is one test's only in a serial run (`--parallel none`). `TIANWEN_TEST_COST_TYPES=1` adds what was allocated,
by type, to `<file>.types` (a sample from the runtime's allocation tick: it names the type, not the call site).
The sample runs late: the runtime hands its ticks to the probe from a thread of its own. In the one measurement of it
(256 MB allocated on a single thread, three runs; see `TestCostProbe`) 2 to 17 percent of the ticks were still on
their way as the allocating ended. So a test's tail can be missing from its lines: dropped when the sampler is cleared
for the next test, or counted to that test when it arrives after the clear (#2382, #2389).
Without the variable the probe is one null check a test.

The probe appends to its file and never empties it, so a second run into the same file adds to the first. Name a new
file for a run or delete the old one. The report cannot tell a second run from a theory: it says when a NAME is on
more than one line, which is either a second run appended to the file or rows of one theory whose display names xunit
shortened to the same text (a string argument is cut at 50 characters). Its allocation tables then sum that name's
lines, and its memory tables keep the hungriest of them.

**Read the bytes and the collection counts, not the times, unless the machine is quiet.** On the laptop this was first
run on (2026-11-21), five of six classes allocated within 2 percent of their first run, while the same six classes run
twice in parallel with nothing changed took 185 s and 147 s. A wall-clock claim wants a CI runner and
`tools/ci-test-timings.py <run> --before <run>`.

The first read, the 30 unit classes with the most summed time (69 percent of the suite), serial, Release: 182 GiB
allocated, 12,503 / 2,655 / 804 collections. A third of it is two classes whose garbage is product code's:
`ClassicalStarRemoverTests` (32.5 GiB over 17 tests, 71 percent of it `double[]` from the per-star fits) and
`SyntheticBackgroundTests` (31.0 GiB over 36 tests, `float[]` planes and `Complex[]` transform buffers). The table of
all thirty, the type samples and the candidates are in #2345.

A pumped viewer test (one that pumps the viewer until a master exists) allocates for as long as it runs, so its bytes
follow the machine's speed: `ViewerPlanetaryLookTests` read 9.5 GiB in a slow run and 6.4 GiB in a fast one.

**Fewer collections buy no time on the runners (#2359, closed unmerged).** The obvious next step was tried: the unit
test steps with a 256 MB gen0 budget (`DOTNET_GCgen0size=0x10000000`), which cuts the gen0 collections of the six
heaviest classes tenfold on a workstation (29,000 to 2,900). Its run against four runs on the same base that started
within two minutes of it:

| leg | with the budget | four controls | their mean |
|---|---:|---|---:|
| unit, ubuntu-24.04-arm (4 shards) | 840 s | 828 to 863 s | 845 s |
| unit, ubuntu-latest (4 shards) | 1051 s | 956 to 1256 s | 1082 s |
| unit, windows (5 shards) | 1281 s | 1029 to 1340 s | 1182 s |

On the steady leg it is worth 5 s in 845, and on the other two the controls differ from each other by 300 s. So
allocation is not what the suite's time is made of, and cutting it further is not a way to make CI faster: what would
is the tests' own work, which is what their fields and fixtures are sized at. It also says how to read any timing
claim here: one run against one run on the x64 or Windows legs shows nothing under about a quarter.

### How much memory a test needs (#2345)

What a test allocates is not what it needs at once: 30 GiB allocated and dropped a megabyte at a time needs a megabyte.
What it needs at once is what decides how many tests fit side by side on a runner, and what a fixture or a cache costs
every test after it.

    $env:TIANWEN_TEST_COST_FILE = "C:/temp/peaks.tsv"
    $env:TIANWEN_TEST_COST_PEAKS = "1"
    dotnet test TianWen.Lib.Tests -c Release --no-build --parallel none --filter "FullyQualifiedName~ViewerWaveletDeriveTests"
    python tools/test-cost-report.py C:/temp/peaks.tsv --per-test 20

With `TIANWEN_TEST_COST_PEAKS=1` a line gains three fields, in bytes, and the report two tables:

- **the heap at the start**: the managed heap as the test began, collected until stable first. It is what the process
  holds live BETWEEN tests: fixtures, caches, statics. A step up in it that never comes down is a cache or a leak, and
  the test just before the first one whose start shows the step filled it (the heap is read in `Before`).
  The start also holds the running class's own instance and fixtures, built before `Before` runs, so it is the
  process's live heap PLUS the current class, and a class's fixture is released when its class ends.
- **the heap's peak**: the highest heap read while the test ran (every 25 ms, and once as it ends). Less the start it
  is what the test ADDED: its live objects and the garbage waiting for a collection at that moment.
- **the working set's peak**: how large the process got, native memory and all. It also holds what the collector freed
  and has not handed back, so it follows the tests before this one: it is the process's figure, not the test's.

Serial runs only, as for the bytes. And a run for peaks is not a run for collection counts: a collection before every
test moves when the collector runs (the same 30 classes read 12,503 / 2,655 / 804 collections without it and
10,717 / 2,003 / 544 with it, in a run that also allocated 5 percent less).

The first read (2026-11-21, the same 30 classes, serial, Release, win-arm64, 557 tests):

| | |
|---|---:|
| the most one test added to the heap | 1,698 MiB |
| tests that added 1 GiB or more | 14 |
| tests that added 512 MiB to 1 GiB | 45 |
| tests that added under 128 MiB | 390 |
| the working set's peak over the run | 2,520 MiB |
| the heap held between tests, at the start of the run | 40 MiB |
| the heap held between tests, by the end | about 620 MiB |

So a serial test process needs about 2.5 GiB at its worst, for these 30 classes: they were chosen by summed time, not
by memory, so a fast class that builds big planes is not in the read (the other 31 percent of the suite has not been read). Four tests at once fit a 16 GB runner even if the four
hungriest met: about 7.5 GiB of heap, the 0.6 held and four times 1.7. The six classes whose hungriest test adds more than a GiB are
`ViewerPlanetaryLookTests`, `ViewerWaveletDeriveTests`, `ClassicalStarRemoverTests`, `DatasetDegradationExporterTests`,
`SyntheticBackgroundTests` and `ViewerPlanetaryMasterTests`.

**The 620 MiB held between tests arrives in four steps, and none is shown being given back.** (The last row reads
644 MiB against about 620 at the end of the run: the 24 MiB is read as a fixture of the running class, counted in a
start and released with its class, not as a step that came back. The probe does not prove it.) A step shows in the start of the
test AFTER the one that left it, so the test named here is the one that ran just before the step, in this run's order:

| the heap held | left by |
|---|---|
| 45 to about 220 MiB | `PlateSolverTests`: the first Tycho-2 walk (to 146), then its catalogue solves |
| 219 to 367 MiB | `StretchTests_NewPipeline.GivenSyntheticStarFieldWhenSpccCalibratedThenWritesTiff` |
| 382 to 439 MiB | `StretchTests_DebayeredImageUnlinked.GivenFitsFileWhenStretchingItShouldDisplay`, an RGGB frame's case |
| 438 to 644 MiB | the same test's case on a real 60 s light, or what `PlanetaryLimbFitTests` builds before its first test |

The first is the star catalogues, loaded once for the process and meant to be kept. The probe says when the heap stepped,
not who holds it. A heap dump and the code behind each step said that on 2026-12-23 (#2895). There were three holders:

- **DIR.Lib kept every finished layout tree, and with it the renderer that drew it**: 75 finished pictures, 389 MB of the
  dump's 709 MB. Fixed in DIR.Lib 14.7.16471.
- **Star catalogues of a test's own**: 26 places loaded one, 3 s and about 100 MB each, and six classes kept theirs for the
  life of the process. `StretchTests_NewPipeline`, the second step above, was one of them. Every test takes the shared one
  now (`OneStarCatalogueForAllTests`).
- **The calls a substitute remembers, with their arguments**: about 245 MB after a grading test that asked a catalogue
  substitute for every star. `FakeCelestialObjectDB` is written by hand and keeps none.

Who holds the last two steps (`StretchTests_DebayeredImageUnlinked`) is still not looked up.

What it came to, on DE1 (16 processors, win-x64), over 134 viewer, tab and atlas classes:

| | before | after |
|---|---:|---:|
| held between tests at most (128 of them, one at a time) | 1,257 MB | 197 MB |
| all 134 on four threads: memory committed at most | 5,131 MB | 764 MB |
| the same run: time | 524 s | 229 s |

The six classes left out of the first row sharpen a planet. They are most of what the four threads needed, and that was the
product's own work, not the tests' (`docs/plans/planetary-restoration.md`, "The memory the sharpening works in"). All 134 also
pass under the 1,200 MB of `tools/run-capped.ps1`, the test program at 853 MB at most.

## The shards restore nothing (#2896)

A shard runs the test program that `build-linux` or `build-windows` handed it: `dotnet test --test-modules <program>`,
which reads no project and so needs no package. It used to run `dotnet test <project> --no-build`, which reads the project
first, and the project cannot be read without its packages. So each of the 19 shards restored them all:

| median of six green runs | Linux, unit | Linux, functional | Windows |
|---|---:|---:|---:|
| the NuGet cache | | | 15 s |
| `dotnet restore` | 19 s | 18 s | 11 s |

That was about 7.5 minutes of runner time a run. The restore also looked the floating pins (`14.7.*`) up again, which could
fail the whole run. nuget.org serves the packages of one release one by one, in no order: `SharpAstro.DIR` 14.7.16271 was
there 4m12s before `SharpAstro.DIR.Html` 14.7.16271, which it depends on. A restore in between fails with NU1102 ("Unable
to find package"). Run 51110346840 lost all 19 shards to it, while the five jobs that build had restored a few minutes
earlier and were green. It is not rare: of the last 14 releases of `SharpAstro.Png`, 10 were served before a package of the
same release that they depend on, the longest 3m40s before.

The five jobs that build (`build`, `build-linux` twice, `build-windows`, `test-unit (debug)`) still restore, all in the
run's first minute. One that meets such a gap fails at "Restore dependencies" with NU1102. Rerun the failed jobs once
`https://api.nuget.org/v3-flatcontainer/<package id in lower case>/index.json` lists the version.

## A job cancelled after its steps finished (#2493)

Run 45131970579, attempt 1, job 137551412713 (`test-functional (2/3)`): every step succeeded, `Complete job` included,
by 07:42:55 (it started at 07:39:09, so 3m46s of work). Then the GitHub-hosted runner went silent and no log was ever
uploaded (the log blob answers `BlobNotFound`). At 07:57:55 the job was cancelled with "The job has exceeded the
maximum execution time of 15m0s", its `timeout-minutes`. (07:57:55 is 15m0s after the last step ended at 07:42:55, not
after the start at 07:39:09, which would be 07:54:09; so GitHub's timeout clock evidently ran from the job's last
report, not from its start.) The `gate` job saw a `cancelled` need and exited 1, which
the PR's checks showed as the bare "Process completed with exit code 1" that #2493 was filed on.

A scan of every `dotnet.yml` run since 2026-11-16 found no other case. The cause is the hosted runner, not a test: the
steps were done in under four minutes. The timeout is not to be raised for it, and the job is not to be split (the
org rule: a repeating failure is measured and fixed, never given more time or retries).

What changed: `gate` now checks each need on its own and prints one `::error title=gate::<job> was <result>`
annotation per refusing need with a sentence on what that result means (`failure`: a step failed; `cancelled`: its
`timeout-minutes` or a runner that stopped answering, which the job's annotations and step times tell apart; `skipped`:
a job it depends on did not succeed). The annotation carries the job id (`test-functional`), not the shard
(`test-functional (2/3)`), because the `needs` context holds only the id: the shard is found on the run page. Which results pass is unchanged.

A second occurrence: comment on #2493 with the run id and job id, and file it upstream with GitHub as a hosted runner
that stopped reporting after its last step.

## A shard on a machine that is slow from its first second

Run 51110346840, attempt 2, `test-windows (functional 2/3)` (job 157840313019) was cancelled at its 15 minute limit, and `gate`
failed with it. The 91 tests that had ended by then took 1283 s of test time, against 373 s in the green run 51101477258. Of those
over half a second the median was 8 times slower, from the first to the last, and one ran into its own 120 s limit (19.9 s in the
green run). So no test did it, and no change either.

The step "The machine as the tests start" tells such a machine before a single test has run, by the CPU seconds its processes have
used so far:

| | green run | this machine |
|---|---:|---:|
| `System` | 11 | 77 |
| WindowsTerminal | 7 | 107 |
| explorer | 4 | 37 |
| Runner.Worker | 3 | 28 |

Defender's real-time protection was off on both, with over 13 GB free. In the 268 pull request runs between 2026-12-16 and
2026-12-22 that shard's tests took a median of 179 s, 90 % of them under 195 s and the longest 208 s, so the limit is four times
what the slowest one needed: it is not to be raised for this, and the tests are not to be split. Look at that step first; where
its numbers are several times the green run's, rerun the job, which gets another machine. Where they are not, it is a test.

## The trainer's tests (`test-training`)

Run only for a change under `training/` or to `dotnet.yml` (`docs/architecture/testing.md`, "The trainer's tests"). Two runs of
the PR that added the job, four files at once on the runner's four cores:

| | first (49940959919, red) | second (49943796260) |
|---|---:|---:|
| the packages | 39 s | 34 s |
| the tests | 2m19s | 1m43s |
| the job | 3m09s | 2m26s |

The first run's slowest files were `test_n2n_functional` (129 s) and `test_n2n_save_best` (121 s), 59 s and 68 s in the second.
A profile on one thread gave the cause: a third of a step of the first was one 25 px square maximum filter, about 1 s a call, now
taken as its rows and then its columns (the same values in a fifth of the time or less), and both ran batches twice the size their
checks need. Before either run, the four slowest files had lost about half their time on a workstation by not starting a new Python
for every tiny run (`script_run.py`).
