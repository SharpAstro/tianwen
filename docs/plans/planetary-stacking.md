# PLAN: Planetary stacking - lucky imaging (grade, align, stack, derotate, sharpen, live)

## Goal

Add a complete planetary / lunar / solar **lucky-imaging** stacking pipeline to TianWen:
grade thousands of short SER-video frames by sharpness, select the best, align them with
multi-point (AutoStakkert-style) registration, stack with per-alignment-point quality
weighting, optionally de-rotate (WinJUPOS-style) to beat planetary rotation, and finish with
multi-scale wavelet sharpening. Plus a **live** path: a rolling ~5-minute running stack that
sharpens in front of the user as a SER plays back, wired so a live planetary camera can feed
the same stacker later.

This is the "SER/AVI video stack (planetary)" item that
[`stacking.md`](stacking.md) explicitly listed as a **non-goal / separate plan** ("Different
domain, different cadence, separate plan"). It is separate for a real reason: **planetary
alignment and stacking are fundamentally different from the deep-sky pipeline.**

## Why this is NOT the deep-sky pipeline

The shipped pipeline in [`stacking.md`](stacking.md) is deep-sky/sidereal and reuses none of
its *registration* or *integration* semantics here:

- **Alignment.** Deep-sky registers by matching *star quads* (`StarReferenceTable.FindFit`,
  `SortedStarList.FindOffsetAndRotationAsync`) - it assumes a stellar point-source population.
  A planet is one extended disk with zero usable field stars. `AnalyseStar` (HFD/FWHM/centroid)
  is meaningless on a disk. Planetary alignment is **disk-centroid + phase-correlation** (global)
  then a **grid of alignment points** each tracked locally (handles atmospheric distortion
  varying across the disk) - a displacement-mesh warp, not a single `Matrix3x2` affine.
- **Stacking.** Deep-sky does per-pixel sigma-clip rejection across ~100-500 registered subs.
  Planetary stacks the best *N%* of ~1000-10000 frames, **per alignment point** (different parts
  of the disk are sharp in different frames - the lucky-imaging insight), quality-weighted, then
  blends the AP tiles. Rejection is light (cosmic/satellite hits only).
- **Cadence.** Deep-sky: minutes-long subs, dither between them. Planetary: millisecond
  exposures, hundreds of fps, and **rotation smears detail in ~3-6 min** (Jupiter) - so the
  usable window is short, which is why de-rotation and a rolling live window both matter.

What *is* reused: the low-level pixel primitives (warp sampler, drizzle kernel, image
arithmetic, rejectors, the 1D FFT), `SER.Lib`, the multi-source previewer, and the AI/enhancement
post path. See the reuse map below.

## Decisions (confirmed with the user)

- **Multi-point AP from the start** (not a global-only v1), with a global centroid +
  phase-correlation **bootstrap** to seed the AP search. The mesh warp is a new primitive.
- **Planetary-specific align + stack** in their own namespace; only low-level primitives reused.
- **De-rotation in scope** (WinJUPOS-style): within-capture (extend the usable window) and
  multi-stack (combine stacks/channels taken at different times to a common epoch).
- **Wavelet sharpening in scope** (Registax-style multi-scale a-trous).
- **Live = a rolling ~5-minute window** best-of running stack (NOT an all-frames Welford
  accumulator - planetary rotation forbids stacking the whole night). SER-playback first, fed
  through a frame-stream abstraction so a live camera plugs in later with no rework.
- **Quality estimator is a first-class build**: a global score (frame selection + reference
  pick) and a per-AP local score (per-AP best-of selection).

## Non-goals (v1)

- **Live full-AP stacking.** Live uses the cheaper global align over the rolling window; full
  AP + mesh warp is the batch path. (AP-live is a stretch goal once the batch AP path is fast.)
- **Lunar/solar mosaic stitching.** AP stacking applies to lunar/solar surface patches, but
  panel mosaicking (multi-ROI panorama) is a separate feature.
- **GPU acceleration.** CPU (SIMD) first. Align/stack/wavelets can move onto the existing Vulkan
  pipeline (`VkFitsImagePipeline`) later; the CPU path stays the source of truth (CLAUDE.md
  CPU/GPU mirror rule).
- (Was a non-goal; now **in scope** - split-CFA stacking is the chosen v1 path, see resolved
  decision 1. The final demosaic of the integrated CFA reuses the previewer's MHC.)

## Architecture

New namespace `TianWen.Lib.Imaging.Planetary` for the planetary-specific math + orchestration.
It depends on (does not duplicate) the existing primitives in `TianWen.Lib.Imaging`,
`TianWen.Lib.Imaging.Stacking`, `TianWen.Lib.Stat`, and `SER.Lib`. The CLI command and the live
previewer wiring are thin orchestrators - zero pixel math outside `TianWen.Lib`.

### Pipeline shape

```mermaid
flowchart TD
    SER[SER capture<br/>1000s of frames] --> Src[SerFrameStream<br/>random-access, off-thread]
    Src --> Debayer[Debayer per frame<br/>reuse MHC]
    Debayer --> Q[Quality estimate<br/>gradient/Laplacian, disk-masked]
    Q --> Sel[Select best N percent<br/>+ pick reference]

    Sel --> Boot[Global bootstrap<br/>disk centroid + phase correlation]
    Boot --> AP[Alignment points<br/>grid on disk, contrast-gated]
    AP --> Local[Per-AP local match<br/>phase correlation / NCC]
    Local --> Mesh[Per-AP displacement field<br/>-> per-pixel mesh warp]

    Mesh --> Stack[Per-AP best-of stack<br/>quality-weighted mean<br/>+ light rejection + opt. drizzle]
    Stack --> Blend[Blend AP tiles -> master]

    Blend --> Derot[Optional de-rotation<br/>Meeus CM + spheroid reproject]
    Derot --> Wave[Wavelet sharpen<br/>a-trous, per-scale gain]
    Wave --> Out[Sharpened master<br/>TIFF/PNG/FITS -> enhancement pipeline]

    subgraph LivePath[Live - rolling 5 min window]
        Src -.-> Win[Windowed stacker<br/>add frame / evict aged-out<br/>global align, running best-of mean]
        Win -.-> LPS[LiveStackPreviewSource<br/>push-stream -> previewer GPU stretch/WB]
    end
```

### Reuse vs build (verified against src/, 2026-06-23)

| Concern | Status | Where |
|---|:--:|---|
| SER read + frame-range slice | reuse | `SER.Lib` `SerReader`, `Cut`/`CutTo` (1.1.x) |
| SER -> [0,1] float frame | reuse | `TianWen.Lib/Imaging/Ser/SerImageBridge.cs` |
| Final demosaic of integrated CFA (once) | reuse | the previewer's `DebayerMHCAsync`/`GpuDebayerMode` |
| Split Bayer mosaic into 4 CFA sub-planes | reuse (seam) | `Image.SplitBayerChannels()` reserved in `stacking.md` item K |
| Affine warp + bilinear sampler | reuse | `Image.Transform.cs` `WarpToReferenceGridAsync:92`, `WarpRegionAsync:169`, `SubpixelValue` |
| Resample / bin | reuse | `Image.Resize.cs` `BilinearResize`, `Image.Transform.cs:346` `Downsample` |
| Drizzle (pixfrac, scale) + **Bayer drizzle** (CFA channel separation) | reuse | `Stacking/DrizzleKernel.cs`, `DrizzleStrategy.cs` (already Bayer-aware) |
| Pixel rejectors + combiners | reuse (light) | `Stacking/IPixelRejector` + Sigma/Winsorized/Percentile/MinMax |
| Image arithmetic | reuse | `Image.Arithmetic.cs` (Subtract/Divide/Add) |
| 1D FFT | reuse (basis) | `Stat/FFT.cs` |
| Planet positions / light-time | reuse | `Astrometry/VSOP87/*`, `Astrometry/SOFA/*`, `Lunar/MeeusMoon.cs` |
| Display + GPU stretch/debayer/WB | reuse | multi-source previewer, `IPreviewSource`, `ImageRendererBase` |
| Off-thread publish to render thread | reuse (pattern) | SER playback `SequencePlayer` / `TryPublishDecoded` |
| Sharpen/enhance post | reuse | `TianWen.AI.Imaging`, GHS |
| **SerFrameStream / planetary frame source** | **build** | new `Planetary/` |
| **Quality estimator** (gradient/Laplacian default + FFT-high-band option; global + per-AP) | **build** | new `Planetary/`; FFT variant reuses the 2D FFT below |
| **2D FFT + sub-pixel phase correlation** | **build** | `Stat/` (atop 1D FFT) |
| **Disk tracker**: center-of-mass (cheap, every frame) + limb/ellipse fit (center, scale, PA) | **build** | new `Planetary/` (AnalyseStar is point-source only; COM = coarse find, ellipse fit = derotation anchor) |
| **Feature detector for AP seeding** | **build** | new `Planetary/` (top-N high-gradient / corner response) |
| **Alignment points + displacement-mesh warp** | **build** | new `Planetary/` + `Image.WarpByMeshAsync` |
| **Planetary integrator (per-AP quality-weighted)** | **build** | new `Planetary/` |
| **Meeus per-planet CM formulae + disk geometry** | **build** | `Astrometry/` (positions exist; CM longitude does NOT - confirmed absent) |
| **Spheroid de-rotation reprojection** | **build** | new `Planetary/` |
| **Multi-scale wavelet sharpening** | **build** | new `Imaging/` (`WaveletSharpen`) |
| **Windowed live stacker + LiveStackPreviewSource** | **build** | `Planetary/` + `UI.Abstractions` |

## Stage design

### A. Frame source - `SerFrameStream` / `IPlanetaryFrameStream`

The deep-sky `IFrameSource` (`IAsyncEnumerable<FrameInfo>`, folder of FITS) does not fit: planetary
frames are random-access indices in one SER, read off-thread, in the thousands. Define a planetary
frame abstraction:

```csharp
public interface IPlanetaryFrameStream
{
    int FrameCount { get; }                 // -1 / unbounded for a live camera stream
    bool HasTimestamps { get; }
    DateTimeOffset? TimestampOf(int index);
    ValueTask<Image> LoadAsync(int index, CancellationToken ct);   // [0,1]; raw mosaic for Bayer
}
```

- `SerFrameStream` wraps `SerReader` + `SerImageBridge`. **Split-CFA path (decision 1):** for a
  Bayer source it loads the raw `[0,1]` mosaic and splits it into 4 CFA sub-planes via the reserved
  `Image.SplitBayerChannels()` seam - it does **not** debayer up front; the demosaic happens once,
  on the integrated CFA, after stacking. Mono loads a single plane. All `.ser` I/O stays off the
  render/UI thread (the standing previewer rule).
- The same interface is what a future `LiveCameraFrameStream` implements (frames pushed by the
  camera, `FrameCount` grows, `LoadAsync(latest)`). This is the "wire it so a camera plugs in"
  seam the user asked for - the batch grader/aligner and the live windowed stacker both consume
  `IPlanetaryFrameStream`, blind to whether it's a file or a live camera.

### B. Quality estimation - `IFrameQualityEstimator`

Lucky imaging lives or dies on the quality metric.

```csharp
public interface IFrameQualityEstimator
{
    float Score(Image frame, Rectangle region);   // higher = sharper
}
```

Blur = lost high spatial frequency (bad seeing low-pass-filters the frame). Two estimator families,
selectable behind the interface (matching AutoStakkert's selectable quality methods):

- **Spatial (default):** `GradientEnergyEstimator` (sum of squared Sobel gradients) /
  `LaplacianEnergyEstimator` (variance of the Laplacian - the classic focus measure). One
  convolution pass per frame; cheap enough for 10,000 frames x per-AP. **This is the default.**
- **Frequency (option):** `FftHighBandEstimator` - 2D FFT, ratio of high-band power to total power.
  The most direct blur measure, and nearly free to offer because the 2D FFT is built anyway for
  phase-correlation alignment (Phase 3). Costlier per frame, so it is an opt-in, not the default.

**The noise trap (applies to both):** sensor noise is broadband and inflates a naive high-frequency
score - it rewards noise, not detail. Mitigations, all in the estimator: (1) **disk-mask** - measure
only over the planet / high-signal region, never the noisy background; (2) **band-limit** - use the
mid-high band, not the very top octave where noise dominates (chiefly for the FFT variant);
(3) optional light pre-denoise + per-frame brightness normalization so frames compare fairly.

- **Global score** drives frame selection (keep best N%: 25% as first built; since the enhanced pipeline, #1159, half for a
  sharpened master and a tenth for a plain one, graded by the gradient) and reference pick (single best, then refine to a
  quality-weighted top-K, per decision 3; a stack of the best 1,000 since #1159).
- **Per-AP local score** (same estimator over each AP patch) drives per-AP best-of selection - the
  lucky-imaging edge: different parts of the disk are sharp in different frames.
- **The run's quality curve as a picture** (#1364, `planetary stack --report`): AutoStakkert's graph, every frame's grade
  sorted best first with the keep's cut marked, and the grades through the run in time order, drawn from the grades the
  stacker already keeps (`--grade-cache`), so a keep can be chosen before anything is stacked. Drawn by hand for the
  2026-10-07 Saturn it fell steeply only over its best 5 to 6 % and gently after, which is why that night kept half.
  - **Built (2026-10-10).** `--report` draws `<master>_quality.png` beside each run's master, for one file, a session, each
    file of one and `--auto` alike; `--report-only` grades the run as the stack would (`LuckyImagingStacker.GradeAsync`, from
    the grade cache when one is named) and draws it with nothing stacked. The curve is `PlanetaryQualityCurve` (Lib), read off
    the grades the keep was chosen on (`PlanetaryStackResult.Grades`): each graded frame over the best (100) against the share
    of the run's frames, the keep cut where `FrameGrader.SelectBest` cuts, reference cuts at 10, 20, 35, 50 and 70 %, and the
    10th to 90th percentile and median per 100 frames, a bin never spanning two files. A frame the stack leaves out (cut,
    smeared, dim, unreadable) is in neither panel and counted in the caption by cause. The picture is
    `PlanetaryQualityReport` (UI.Abstractions), drawn with the renderer's primitives as the altitude chart is, its quality
    axis starting a little below the lowest quality shown. On the 70,000-frame 2026-10-07 green session (sets 4 to 10) it
    drew from the grade cache in 2 s: 71 at 10 %, the half keep's cut at 61, the head ending near 7.4 % (the hand-drawn sets
    9 and 10 read 72 and 62).

### C. Alignment - global bootstrap, then alignment points

1. **Global bootstrap.** **Center-of-mass first (cheap, every frame):** threshold the disk
   (`background + N-sigma`, disk-masked) and take the intensity-weighted centroid in one O(N) pass -
   noise-robust (averages out), removes bulk drift so the next step searches a tiny window. Then
   sub-pixel **phase correlation** vs the reference removes residual jitter. Yields a per-frame
   integer+sub-pixel translation. **Caveat:** COM is a *relative* anchor (consistent frame-to-frame,
   which is all registration needs); it is **not** the true geometric center on a partial phase
   (crescent/gibbous Venus/Mars/Mercury - pulled toward the lit side), so derotation's absolute
   center comes from the limb/ellipse fit, never COM. Full-disk Jupiter/Saturn: COM approx center.
2. **Alignment points (AP) - feature-driven (decision 2).** Place AP patches on the highest-
   contrast surface features (a contrast/feature detector picks the centres), not a regular grid -
   APs land where there is signal to track. For each frame, match each AP patch locally to the
   reference by phase correlation / normalised cross-correlation -> a local shift per AP. The sparse
   AP shift field interpolates to a **per-pixel displacement mesh**; warp the frame by the mesh.
   This corrects seeing-induced distortion that varies across the disk - a single affine cannot.
   **Split-CFA interaction:** detect features + track APs on a luminance proxy (quadrant sum), then
   apply the *same* mesh warp to all four CFA sub-planes so they stay co-registered (cheaper than
   per-plane tracking; see remaining open questions).
3. **2D phase correlation** (new, in `Stat/`): build a 2D FFT from the existing 1D `FFT` (row-
   column decomposition), compute the normalised cross-power spectrum, sub-pixel peak via
   parabolic/centroid fit. Unit-tested against synthetic known shifts.
4. **Mesh warp** (new, `Image.WarpByMeshAsync`): per-pixel sampling using the AP displacement
   field (triangulated or bilinear-over-grid), reusing the existing `SubpixelValue` bilinear
   sampler. This is the AP analogue of the affine `WarpToReferenceGridAsync`.

### D. Stacking - per-AP quality-weighted

For each AP region: take the best-N% frames *by that AP's local score*, warp by the AP mesh,
combine by quality-weighted mean (light Sigma/MinMax rejection for transient hits), optionally
drizzle (1.5x/3x via the existing `DrizzleKernel`) for undersampled data. Blend the per-AP tiles
(feathered overlap) into the integrated result.

**Split-CFA (decision 1) - two combine modes for a Bayer source:**
- **Drizzle off**: run the per-AP quality-weighted stack **per CFA sub-plane** (4 integrations
  sharing the one luminance-proxy AP mesh) -> an integrated CFA mosaic -> a single final demosaic
  (reuse the previewer's MHC) -> linear RGB master.
- **Drizzle on = Bayer drizzle**: instead of stack-then-demosaic, **drizzle each sub-plane's real
  photosite samples directly onto the (upscaled) output grid** at their mesh-warped positions, with
  **no demosaic** - the per-frame/AP sub-pixel diversity fills each channel's grid. Reuses the
  existing Bayer-aware `DrizzleKernel`/`DrizzleStrategy`; drizzle's forward-scatter pairs naturally
  with per-sample CFA positions + the mesh. Higher resolution when upscaling. Caveat: green has 2x
  the samples (G1+G2) -> denser green grid, and pixfrac/output-scale must keep per-cell coverage
  complete (ample with planetary frame counts).

Mono produces one plane directly (drizzle optional, no CFA concern).

### E. De-rotation (WinJUPOS-style)

Jupiter smears in minutes. Two uses, both built on a new **physical-rotation layer** - the
**Meeus per-planet central-meridian formulae** (decision 4; positions exist via VSOP87/SOFA/Meeus,
but the CM-longitude + disk-geometry layer does **not** - confirmed by grep). Meeus is lighter and
amateur-accurate; the general WGCCRE model was considered and rejected as overkill:

- **6a - within-capture derotation**: de-rotate each (aligned, selected) frame to the capture
  midpoint epoch before stacking, extending the usable window past the smear limit.
- **6b - multi-stack derotation**: de-rotate finished stacks/channels taken at different times to
  a common epoch and combine (the classic WinJUPOS workflow; also fixes RGB temporal offset).

**Geometry - measured vs computed (the key split):**
- **Computed from ephemeris (Meeus), never measured:** the axis **position angle (P)**, the
  **sub-observer planetographic latitude (B / D_E)** that sets tilt + foreshortening, the
  **central-meridian longitude (System I/II/III)** at the capture time, and the apparent oblate
  ellipse *shape* (axis ratio from flattening + foreshortening). You cannot reliably recover a
  planet's pole from one seeing-blurred frame, and you do not need to - the ephemeris knows it.
- **Fit from the image (limb/ellipse fit), to anchor the model to the pixels:** the disk **center**
  (x0, y0) and **scale** (equatorial radius in px), plus an optional small PA refinement. This is
  the same limb/ellipse fit alignment uses - shared primitive.

Reprojection: fit the limb -> drop the ephemeris oblate-spheroid model (ellipse + axis PA +
sub-observer latitude + CM longitude) onto the fitted center/scale -> unproject each pixel to
planetographic lon/lat on the spheroid -> rotate longitude by `delta_t * rotation_rate` -> reproject
to the target epoch. The oblateness + foreshortening are exactly why a flat 2D image-rotation is
wrong. This is the largest astronomy build; phase it after the core stacker ships. (Moon/Sun -
libration / differential rotation - are out of v1 scope.)

### F. Wavelet sharpening - `WaveletSharpen`

Registax/AstroSurface-style multi-scale **a-trous** (B3-spline) decomposition: N detail layers +
a residual; per-layer gain + optional per-layer denoise threshold; recompose. Applied to the
linear master. CPU first (SIMD), structured so it can later move to the Vulkan pipeline with the
CPU path as the source of truth (CLAUDE.md mirror rule). The sharpened master then flows into the
existing AI-enhancement / GHS path for any further processing.

**The viewer's gain dials hold every derived gain** (#1435, done 2026-10-10). They spanned 0 to 10,
and the 12-inch SCT Jupiter derives 12.7 for band 2 and -1.4 for band 3: both dials drew pinned at an
end, and touching either clamped the gain into the track. The dials now span
`ViewerState.WaveletDialRange`: 0 to 10, widened to whole numbers holding every gain the last
derivation gave at any strength stop. One range for every band, so the dials compare as positions, and
it follows the derivation alone, never the gains on the dials, so it cannot move under a drag. A press
on a derived gain's handle gives it back to the track's resolution. Zero is not marked on the track
(DIR.Lib's slider has no marks); the value column reads it. Pinned by `ViewerWaveletDialRangeTests`.

### G. Live - rolling 5-minute window + push preview

- `RollingWindowStacker`: maintains a time-based window (~5 min of capture time from frame
  timestamps; falls back to a frame count when untimed). As a frame enters: grade, global-align
  (phase correlation - cheap; full AP is batch-only in v1), and fold into a running best-of mean.
  As a frame ages out of the window: evict its contribution (running sum + per-frame contributions
  so eviction is O(pixels), not a re-stack). The window keeps only the best-graded frames it has
  seen within the time span, so the live stack tracks current seeing and never smears across
  rotation.
- `LiveStackPreviewSource : IPreviewSource` (new): the push-stream the previewer follow-up
  anticipated - and `IPreviewSource` is already documented "deliberately seek-agnostic so a future
  live-camera stream can implement it too." Its "current frame" is the latest published master:
  `FrameCount`/`FrameIndex` track frames-folded (or stay 1), `SelectFrame` is a no-op, and
  `GetChannelData`/`ChannelStatistics`/`ComputeStretchUniforms` read the current master, recomputed
  when a new one is published. The windowed stacker publishes each updated master to the render
  thread via the **same Task-handoff / double-buffer pattern** SER playback uses (`SequencePlayer` /
  `TryPublishDecoded`) - no blocking I/O on the render thread.
- **Install seam (verified)**: `ViewerController` holds `IPreviewSource? Source` and is shared by
  **both** `tianwen-fits` and the GUI viewer tab (same `ViewerController` + `ViewerState`). Today a
  source is installed only via `HandleFileRequest` (open-by-extension). Add a **non-file analogue
  `ViewerController.ShowLiveSource(IPreviewSource)`** that assigns `Source`, reuses the existing
  `StashForDispose` (retire the previous source post-frame) and `TickPlayback` / `_playerBoundSource`
  rebind. The session (running in the GUI) creates the `LiveStackPreviewSource` when live stacking is
  enabled and hands it to the GUI's `ViewerController`. The live stack then inherits the previewer's
  GPU stretch / debayer / zoom-pan / white-balance for free, in both surfaces, with no per-surface code.
- Source-agnostic: the windowed stacker consumes `IPlanetaryFrameStream`, so "SER playback now,
  live camera later" is a swap of the stream implementation, not a rewrite.

## GPU acceleration + CPU fallback

The heavy stages are embarrassingly parallel and ideal GPU-compute targets: 2D FFT +
phase-correlation, the gradient/Laplacian quality reductions, per-AP NCC, warp / mesh-warp,
drizzle scatter, the per-pixel integration reduction, and the a-trous wavelet (separable
convolutions). With thousands of frames the payoff is large.

**Stance: CPU is the source of truth; GPU is an acceleration layer that must match it.** This is the
project's existing CPU/GPU-mirror rule (CLAUDE.md), not a new one. Consequences:

- **Ship CPU-only first.** Every stage lands as a CPU (SIMD) implementation - correct, testable,
  CI-green, and runnable anywhere with no Vulkan dependency. The feature is complete on CPU before
  any GPU work. The CPU path stays the **correctness oracle** the GPU path is validated against.
- **GPU is headless *compute*, a new capability.** The existing `VkFitsImagePipeline` is
  *fragment*-shader/display (render a quad to a window). Batch + live stacking need **offscreen
  compute** (storage buffers, multi-pass dispatch, no swapchain) so the CLI and the live path can
  use it without a window. Building that compute capability in `SdlVulkan.Renderer` is Phase 13.
  Its base stands since 2026-12-30, in a project of its own, `TianWen.Compute`, so that the CLI carries no window library: the
  deep-sky drizzle on a card, turned round into a gather, with its arithmetic written once for the processor and the card and
  the same to the bit on both (`docs/architecture/stacking-render-pipeline.md`, "A drizzle on a graphics card"). What a card
  rounds like a processor and what it does not, and how a driver is checked before it is used, is written down there.
- **Three fallback tiers:** hardware GPU (speed) -> **CPU mirror** (guaranteed correctness +
  portability, no Vulkan) ; and the **software Vulkan renderer already used in CI** can run the real
  SPIR-V compute shaders headless to catch shader regressions (CPU-emulated, slow - a *validation*
  path checked against the CPU oracle, not a performance path).
- **Selection** mirrors the deep-sky `IntegrationStrategySelector` host-probe: a capability probe
  picks GPU-compute when available, else the CPU path.
- **Gotchas:** drizzle's forward scatter needs atomic accumulation (or a gather reformulation) on
  the GPU - the one non-trivial shader; GLSL must be **ASCII-only** (shaderc rejects non-ASCII even
  in comments).

## Phasing

CLI/engine-first, like the deep-sky plan. Phases 1-9 land in `TianWen.Lib`; the live preview
source touches `TianWen.UI.Abstractions`; the CLI touches `TianWen.Cli`. End-to-end "stack a SER
to a sharpened master" ships at **Phase 6** (global + AP + stack + wavelets); derotation and live
follow.

**Status (2026-06-23):** Phases 1-8 are **implemented + unit-tested** on branch
`feat/planetary-stacking` (AP-mesh core + wavelet sharpen + CLI; 88 tests) and **validated on a real
30,000-frame Bayer Jupiter SER** (`tianwen planetary stack` -> linear + sharpened FITS masters + a PNG;
belts resolved). The CPU engine lives in `TianWen.Lib.Imaging` (`WaveletSharpen`/`ATrousWaveletTransform`)
+ `TianWen.Lib.Imaging.Planetary` + `TianWen.Lib.Stat`; the CLI is `TianWen.Cli/PlanetaryStackSubCommand`.
Phase 6's optional **Bayer drizzle** is now implemented (`LuckyImagingStacker.StackDrizzleAsync` +
`PlanetaryDrizzleOptions`, CLI `--drizzle <scale>`): forward-scatters raw CFA samples through the shared
`Stacking/DrizzleKernel` onto an upscaled grid (no interpolation, no demosaic). **AP-mesh drizzle** (default
on; `--drizzle-global` for whole-disk-only): `DrizzleKernel` was generalised over an internal
`ISourceToCanvas` struct map (JIT-monomorphised, no virtual dispatch; the deep-sky `Matrix3x2` path is now a
byte-identical wrapper over `AffineMap`), and the planetary path supplies a `MeshSourceToCanvas` that
forward-scatters each raw sample through the per-AP `DisplacementMesh` -- so drizzle gets the local seeing
de-warp on top of sub-Bayer resolution (it reduces to the affine `(mosaic - 2*shift)*scale` when residuals
-> 0). On the test SER the mesh-vs-global drizzle difference is subtle (small, well-tracked, seeing-limited
planet -- resolution/seeing dominates), but it is correct and matters more under stronger differential
seeing. The AS!3 reference's edge was full-res 439-point local de-warp, which the half-res split-CFA path
still cannot fully match.

**Wavelet sharpening presets (Phase 7) + CLI `--sharpen-preset`:** an a-trous decomposition is a bank of
frequency bands, so the per-scale gain curve IS a bandpass. `default` peaks the finest (noisiest) band;
`bandpass` peaks the mid belt-structure band and holds the finest down (cleaner belts, less limb noise);
`combo` lifts fine AND mid in one pass (AutoStakkert-sharpen + bandpass -- and since reconstruction is
linear, stacking two sharpenings is just one gain profile, so "which order" is moot). `--sharpen-gains`
overrides the preset.

Real-data validation surfaced + fixed a Phase-6 integrator bug: the per-AP per-pixel best-of weight
(`FrameSharpnessMap`, local Sobel energy) **amplified a faint real halo into a bright ring** -- in a
low-signal region the weight is highest in exactly the frames where that region was brightest, so the
weighted mean drifted bright (radial profile: halo r=144 inflated 0.087 -> 0.165, ~2x, plus a spurious
dark trough). Fixed with `PlanetaryDisk.SignalConfidence` + a confidence gate in
`Image.AccumulateByMeshWeightedInto` (`PlanetaryStackOptions.PerPointSignalGate`, default on): best-of
weighting stays full on the bright disk body, blends to an unbiased mean in faint regions. Gated radial
profile now matches the true baseline to ~0.001 while keeping disk-body sharpening.

Still soft vs an AutoStakkert ap439+Drizzle1.5 reference: the remaining gaps are AP count (CLI default 64,
just a param) and -- the structural ceiling -- the half-res split-CFA resolution vs a full-res 439-AP local
de-warp, not the sharpen (bandpass/combo presets + AP-mesh drizzle now cover the sharpen + local-de-warp
levers).

**Phase 9 (live) MVP shipped (2026-06-24):** `RollingWindowStacker` (`TianWen.Lib/Imaging/Planetary/`) +
`LiveStackPreviewSource` (`TianWen.UI.Abstractions/`) + a RAW/STACK toggle (transport-bar button + `K`) in
`tianwen-fits` (and the GUI viewer tab, via the shared `ViewerState`/`ImageRendererBase`). It is the
**follow-the-playhead** variant: the raw `SerPreviewSource` stays the playback driver, and the live stack
shows the quality-weighted global-aligned mean of the time-bounded window ending at the current frame,
re-folding on the fly (O(pixels) add/evict, full rebuild on backward jump / reference age-out). Global
align only (full AP stays the batch path, per non-goal #1). Demosaic-once and normalise reuse the shared
`PlanetaryMaster` helper, so the live and batch masters can never drift. Verified end-to-end in
`tianwen-fits` on a real RGGB SER + a 40-frame mono SER (toggle denoises the disk, no crash).

Live wavelet sharpen is now **adjustable in the viewer**: 6 Registax-style per-a-trous-layer gain sliders
(finest first) + an on/off + reset, in the info panel directly under the RGB white-balance sliders, shown
for the stacked view. `LiveStackPreviewSource` caches the un-sharpened master and re-applies the wavelet
pass off-thread on a slider change (no re-stack), so dragging a layer updates the image within a frame or
two; the validated planetary fine-scale denoise is reused so amplified gains don't pull up limb grain.

**Live perf (2026-06-24).** A real 30k-frame / 77s / 387fps capture initially took ~30s per update because
the 5-min time window covered the WHOLE capture. Fixes: (1) `RollingWindowOptions.MaxWindowFrames`
(default 500) caps the window by frame count regardless of the time span -> a full rebuild dropped from
~30s to ~1.8s; (2) **sharpen-priority** -- a wavelet-slider change re-sharpens the cached master (~30ms)
and defers the slower re-stack; (3) **per-request cancellation** (a per-work CTS) lets a slider preempt an
in-flight stack, and `StackToAsync` invalidates the window on cancel so the next call rebuilds cleanly. The
hot path is align-bound (~85-89%), so `GlobalAligner` caches the reference tile's forward FFT once via
`PhaseCorrelation.PrepareReferenceSpectrum` (lossless,
~1 of 3 FFTs/frame). The default wavelet curve was retuned live to `[4.8, 4.3, 3.7, 2.7, 1.5, 0.6]` (hard
fine/mid boost + coarse-band suppression to flatten the gradient). BenchmarkDotNet benches + a
`profile planetary` per-stage breakdown live in `TianWen.UI.Benchmarks`.

Phases 10-11 (de-rotation, #815) shipped through `docs/plans/planetary-restoration.md`'s R6, measured there (parts 1 to 3). Not yet done: Phase 12's native video (#813) and Phase 13 (GPU, #816), plus an
AUTO parameter mode (#817, below). The "EAA free-run" mode listed here until 2026-09-25 shipped as follow-latest in
live-planetary-capture Phase A (`LiveStackPreviewSource.RequestFollowLatest`).

| Phase | Scope | Depends on | Risk | Status |
|---|---|---|:--:|:--:|
| 1 | `IPlanetaryFrameStream` + `SerFrameStream` (off-thread, debayer-on-load) + small SER fixture test (reuse `Cut`) | SER.Lib 1.1 | Low | DONE |
| 2 | `IFrameQualityEstimator` + Gradient/Laplacian (disk-masked) + best-N% selection + reference pick | 1 | Low | DONE |
| 3 | 2D FFT + sub-pixel **phase correlation** in `Stat/` (synthetic-shift tests) | - | Medium | DONE |
| 4 | **Global align**: disk-centroid + phase-correlation translate; first end-to-end stack (best-of mean, no AP) on a real SER | 1,2,3 | Medium | DONE |
| 5 | **Alignment points**: feature-detector AP placement + per-AP local match + `Image.WarpByMeshAsync` (mesh warp); luminance-proxy mesh applied to all CFA sub-planes | 3,4 | High | DONE |
| 6 | **Planetary integrator**: per-AP quality-weighted best-of stack + tile blend + optional drizzle; **end-to-end milestone** | 4,5 | High | DONE |
| 7 | **`WaveletSharpen`** (a-trous, per-scale gain/denoise) | 6 | Medium | DONE |
| 8 | **CLI**: `tianwen planetary stack` (or `tianwen stack --planetary`) orchestrator | 6,7 | Low | DONE |
| 9 | **Live**: `RollingWindowStacker` (5-min window) + `LiveStackPreviewSource` push-stream wired into the previewer (GUI + tianwen-fits) | 4,6 | Medium | DONE (follow-the-playhead, global align, adjustable wavelet sliders, perf-tuned; the EAA free-run shipped as follow-latest in live-planetary-capture Phase A, `LiveStackPreviewSource.RequestFollowLatest`) |
| 10 | **De-rotation 6a** (within-capture): Meeus per-planet CM + disk geometry + spheroid reproject; derotate-to-midpoint before stack | 6 | High | DONE (#815, 2026-09-30): `PlanetaryStackOptions.Derotation`, `planetary stack --derotate`, every stacking path; the IAU ephemeris, not Meeus (planetary-restoration R1); measured in its R6 part 2 |
| 11 | **De-rotation 6b** (multi-stack / RGB temporal): derotate finished stacks to a common epoch + combine | 10 | High | DONE (#815, 2026-09-30): `PlanetaryDerotation`, `planetary derotate`; measured in planetary-restoration's R6 part 1 |
| 12 | **Live camera stream** (`LiveCameraFrameStream`) feeding the same windowed stacker (true EAA) | 9 | Medium | DONE on fake (A+B+C, 2026-06-28): `IVideoCameraDriver` contract, `LiveCameraFrameStream` push-stream, `PlanetaryCaptureController` w/ rapid-exposure fallback, fake colour video (drifting Jupiter + realistic noise), Live Session 🪐 planetary mode w/ shared viewer + capture/ROI/focuser panel, and the **COM recenter loop** (ROI auto + opt-in coarse mount jog + manual N/S/E/W nudge). See [live-planetary-capture.md](live-planetary-capture.md). D native video DONE for ZWO, ToupTek and QHY, Player One remaining (#813); a capture records to SER on the node (`SerRecording`) through the Planetary mode's Record control (#1344). E Canon Live View DONE (2026-07-16; zoom and pan 2026-08-03) |
| 13 | **GPU compute acceleration**: headless compute capability in `SdlVulkan.Renderer` (storage buffers, no swapchain) + GPU impls of FFT/quality/NCC/warp/drizzle-scatter/integrate/wavelet, capability-probed; CPU mirror stays source of truth + fallback; software-Vulkan CI shader-exercise | 6,7 | Medium | NOT STARTED (#816) |

## Resolved design decisions (2026-06-23)

These were the open questions; all six are now decided (the user took the high-fidelity fork on
each where one existed):

1. **Bayer planetary -> split-CFA from the start.** Align + stack each Bayer quadrant separately
   (higher per-cell SNR before demosaic interpolation smooths it out), then demosaic the integrated
   CFA. Reuse the `Image.SplitBayerChannels()` seam the deep-sky plan reserved (`stacking.md` item
   K). This raises Phase 1 (frame source emits 4 sub-planes) and the integrator (4 sub-channel
   stacks + a final demosaic of the integrated CFA).
2. **AP placement -> feature-driven.** Place alignment points on the highest-contrast surface
   features (AutoStakkert-style), not a regular grid. Needs a contrast/feature detector (new) feeding
   AP centres; raises Phase 5.
3. **Reference frame -> single-best, then refine to top-K.** Bootstrap with the single highest-
   quality frame; once a coarse align exists, rebuild the reference from a quality-weighted mean of
   the top-K (upsampled). Avoids the chicken-and-egg of needing an align to build a top-K reference.
4. **De-rotation ephemeris -> Meeus per-planet central-meridian formulae** (Astronomical Algorithms),
   not the general WGCCRE model. Lighter, amateur-accurate, per-planet CM longitude + disk geometry.
   Still new code on top of the existing VSOP87/SOFA positions, but smaller than WGCCRE.
5. **Live AP -> global align only.** The live 5-min-window path uses disk-centroid + phase-correlation
   global align; full feature-driven AP stays batch-only (AP-live is a later stretch).
6. **Output -> mirror the deep-sky stacking output.** Emit the linear master (FITS/TIFF) **and** a
   display PNG, minus the deep-sky-only plate-solve / SPCC steps (don't apply to a planet). For
   planetary the PNG is the wavelet-sharpened display image. **DONE (deviation from deep-sky):** the
   deep-sky `MasterPreviewRenderer` auto-stretch is an MTF that targets a faint background and so
   blows a bright disk out to a white blob -- planetary uses its own gentle, near-linear stretch
   instead: `Image.ComputePlanetaryStretchUniforms` (per-channel black point at p0.5% + a single
   COMMON scale so the sky stays colour-neutral + a mild gamma->MTF midtones lift), rendered through
   the single-source `Image.RenderStretchedRgba16` via `MasterPreviewRenderer.RenderPlanetaryAsync`
   (CLI `--png-gamma`, default 0.75). No autocrop (the disk is small and centred; the full frame is fine).

## Remaining open questions

- **Split-CFA + AP interaction**: run feature detection / AP tracking on a luminance proxy
  (quadrant sum) and apply the same mesh warp to all four CFA sub-planes, or track per sub-plane?
  Luminance-proxy is far cheaper and keeps the four planes co-registered; likely the answer.
- **Feature detector**: reuse a thresholded local-contrast / Harris-style corner response, or a
  simpler "top-N highest-gradient cells"? The latter is cheaper and probably enough for AP seeding.

## An AUTO parameter mode

**Tracked by #817.** A SharpCap-style AUTO mode, the owner's standing wish: the stack chooses its own settings from the
capture, in the CLI (`planetary stack --auto`) and in the viewer (a Full view beside Frames and Live, which the Best view folded into), where
today it asks for them or takes one default for every night. The owner's goal of 2026-10-09: a fully working auto
mode in both, on top of the `_post` fidelity the pipeline already reaches.

**The design is the owner's (2026-10-09): a base model adjusted per capture.**
- A base model, trained on a grid of synthetic twins (seeing, noise, frame count, planet, aperture; each twin's truth
  known), predicts the settings from what a capture shows of itself: its quality curve's shape, its noise, its limb's
  edge, its frame count.
- The capture's own twin, calibrated to its statistics, then tunes them in a small neighbourhood.
- Every tuned night adds a point to the base model's grid.
- The look (saturation, contrast) is no twin's to learn. It stays fitted to the posts and the owner's eye
  (`PlanetaryColourLook`).

**Where it stands (2026-10-10):** A1 built the calibrated twin; A2 found no per-capture tune that carries, and A3 no regime
of seeing or frame count whose best setting the seed spread can tell from the defaults. So the base model is the measured
defaults, and AUTO (A4) adds what a user still had to supply: what the capture is (planet, filter, telescope), read off the
capture itself.

**What an AUTO setting is**: the keep fraction, the sharpening (the gains, or the strength and target they are
derived at), and a colour master's finest-band choice. These move a master's error. The alignment-point count and the
resampling kernel did not (the 2026-06 study below, #1195).

### The viewer's Auto view is a still picture, and never shows an older stack as its result

(#1875.) While the Full view is chosen the viewer costs a still frame: playback holds and the live rolling stack does not follow.
Until THIS capture's Auto master exists, the picture is the raw frame at the held playhead (`ViewerController.Source` is the raw
source, never the live layer or an older Auto layer), whether Auto was chosen from Raw or from Stack with a live master. The status
bar says so in one wording, `ViewerState.AutoShowsFramesWording` ("Showing the frames while the Full stack runs"), derived from
`ViewerState.AutoShowsFrames` and cleared when the master is on show. Pinned by `ViewerAutoFrameDemandTests` through `ViewerE2E`
from both entries at DPI 1 and 1.5.

The hold lasts only while there is something to show for it: a run asked for, pending, or its master. A run cancelled (Shift+K
while it runs) or failed lets go at once: playback resumes, the live stack under it shows and follows again, the line clears, and the
bar says how the run ended ("Full stack cancelled", "Full stack failed: ..."). Pinned by
`AnAutoRunCancelledOrFailedLetsTheViewUnderItPlay`, both exits at DPI 1 and 1.5.

### A0. Do a twin's best settings carry to another realisation of its night?

**Done (#1369).** Yes, within one model of the night's air: the colour Jupiter twin's two seeds share their oracle
gains, and either seed's gains recover 1.000 and 0.998 of the other's headroom over the derived ones. No, across
different models of the air: the 2022-09-03 Red twins' oracle gains do worse than the derived ones on each other. So
the per-capture tune is worth exactly as much as the twin's calibration.

**The "yes" is not A2's case** (#1398): two seeds of one twin share their model exactly, while A2 always applies a
tune made on a calibrated twin to a capture that twin only approximates, at least one calibration step away. A0 says a
tune survives a new realisation of the same air; it says nothing of a tune surviving the calibration's own error, which
is what A2 rests on, so that is measured before A2 is built (below).

### A1. The twin calibrated automatically

**Tracked by #1388.** `planetary twin <capture>`: measure the capture (`PlanetaryCaptureStatistics`), fit the twin generator's options
(`DegradeOptions`) to those statistics, and write the options with the twin they make (`twin.json` in `--output`, never
beside the capture, whose folder is read-only). #1281 took
eleven trials by hand to calibrate one colour twin, and R2 (`planetary-restoration.md`) as many for 2022-09-03 Red;
this is that search, run by the code. A Bayer capture's statistics are measured per colour plane first (they are
mono-only today). What R2's calibration settled, and so what the search is:
- **Read off the capture, never fitted**: the camera (offset, read noise and gain through the 8-bit rounding,
  `PlanetaryDegrade.RoundedGaussianFit`), the mount's drift (the shift's one-second running mean), the flux
  (replayed), the exposure, the frame rate, the planet's geometry and the telescope.
- **Fitted, five knobs**: the free air's r0 and wind, the still layer's r0 (its outer scale the tube's), and the
  scatter's share and core.
- **Against the statistics R2 found informative**: the limb's edge width in the mean of every frame and of the best
  tenth, the disk's motion by the limb, the aligner's error against the limb, the per-band noise on the disk, the
  flux's fast and slow parts, and the halo's annuli. Not the quality spread or its lag 1 as the Laplacian reads them:
  R2 found that reading to be noise.
- **Searched on a short twin, confirmed at the capture's length**: #1281's trial 11, met at 300 frames, read 0.87 to
  0.93 of the real capture's single-frame edge width at 2,600, so the last step measures at full length.

**What is built** (`planetary twin`, `PlanetaryTwinCalibration`, `TwinComparison`, `OpalMaps`):
- **One comparison** for `planetary degrade` and the search (`TwinComparison.Compare`): every statistic's real, twin and
  ratio, the fitted ones marked, and one mismatch, the mean squared log ratio over the fitted ones, so a ratio high and
  low cost alike and an unmeasured one is left out.
- **The map by planet and date** (`OpalMaps.ForCapture`): the OPAL apparition nearest the capture's year (the later on a
  tie), each plane's filter nearest its wavelength, so a 650 nm red capture of 2022 takes F658N.
- **The search** (`PlanetaryTwinCalibration.FitAsync`): Nelder-Mead over the knobs' logarithms, every trial on one seed so
  two differ by their knobs alone. A colour capture is fitted over its three photosite colours' rows together, with a
  static defocus a colour as three more knobs: #1281's twin needed one (red's single frames read 1.37 times as blurred
  as green's, which no shared air gives).
- **Each window's disks are placed on that window's own reference**: a statistic's zero shift is its window's
  reference frame, and the mount drifts about a pixel a second, so the search's placement put the confirmation's disk
  pixels away from the real one's (0.0329 against 0.0441 for the same knobs).
- **`--trials 0` confirms given knobs with no search**: the baseline a search is judged against.
- **The statistics register plainly** (`--whitened-correlation` keeps R2's): on the EdgeHD Jupiter the whitened global
  aligner jumped between wrong peaks by whole pixels, up to 15, while the disk moved 2. Over 600 green frames it read an
  aligner's error of 2.38 px and a mount wandering 2.24 px where plain correlation read 0.15 and 0.29, and the limb's own
  seeing is 0.33. Both the error the search fits and the mount drift the twin replays come from that aligner, which is
  why the colour twin's disk moved 1.30 times the real one's in every colour.

**Measured on 2022-09-03 Red (arm A, #1388)**: 80 twins of the first 300 frames from R2's hand values found r0 7.75 cm,
wind 24 m/s, still layer 2.28 cm, scatter 4.65 % with a 7.2" core, a third of the hand values' mismatch on that window
(0.021 against 0.068), in 89 minutes. At 3,000 frames it matches no better than the hand values (0.044 against 0.047)
and fails rule 1 on four statistics: the aligner's error (1.20 against the hand's 0.86), the two inner halo annuli (1.30
and 1.24 against 1.10 and 1.00) and the frame-to-frame flux (1.80 against 1.05). **The first 300 frames are not a small
copy of the capture**: over them the real frame-to-frame flux reads 0.0053, equal to the quarter-second figure, and over
3,000 frames 0.0012, so a 1.2 s window cannot split the flux into its slow and fast parts; the aligner's error reads 0.94
against 0.71; and the twin's halo, fitted through the 8-bit rounding, reads its outer annulus low over 300 frames while
the real one does not move. The search fitted the window.

**Arm C (plain correlation, 1,000-frame trials, #1388)**: 60 twins from the hand values in 120 minutes found r0 8.89 cm,
wind 12.5 m/s, still layer 2.57 cm, scatter 2.59 % with a 16.7" core. At 3,000 frames it matches five times nearer than the
hand values (0.0070 against 0.036; 12 of 14 fitted statistics within 10 %), its r0 4.6 % and its still layer 5 % from the
hand's (rule 2), in under three hours (rule 4). **Rule 1 fails as written on two rows**: the disk's motion (0.875 against
the hand's 0.898, both short of the real) and the halo at 1.3 to 1.6 radii (1.12 against 0.99). One scatter of one core can
lift the outer annuli to the real ones (0.81 and 1.06 against the hand's 0.58 and 0.67) only by over-lifting that ring, so
the halo's shape is the residual, and a second term (the pupil's far wing, #1222) is the generator's, not the search's. The
1,000-frame window holds: its flux, aligner's error and noise confirm at 3,000 within 3 %. A2 proceeds on this twin.

### A2. The per-capture tune

**Tracked by #1389.** On the calibrated twin, find the settings that serve its truth best (the keep the sharpened
master's band error prefers, and the strength and target the sharpening's gains are derived at: settings the stack
already has, never free per-band gains) and apply them to the real capture.

**The tune is a measuring tool, `tools/planetary-tune`** (the owner, 2026-10-11): no tune it finds carries (below) and no regime
moves the defaults (A3), so it does not ship as a verb. The library keeps what it needed: a twin's truth read and scored once
(`PlanetaryTruth`, which `planetary measure` and the other truth-scoring verbs now share) and the sharpening's target on the best stack
(`PlanetaryBestStackOptions.Target`).

**The gate is the real capture against its `_post`** (`planetary judge`): the tuned master no further from it than the
default master, band by band, within the defaults' own seed spread. The twin's other seed (A0's transfer) is reported
beside it, never the gate, since it is the one case A2 never faces (#1398).

**Measured first: how a tune carries across a calibration step** (#1398, set on #1389 before it runs). Twins of
2022-09-03 Red from A1's arm C: its best knobs (seed 1, and seed 2), the search's runner-up (0.13 from the best in the
knobs' logarithms, a mismatch the calibration cannot tell from the best's) and its fourth best (0.35 away, within 10 %).
Each is tuned against its own truth, and the best twin's choice is read as the share of each other twin's own headroom
over the defaults it recovers. If it recovers at least 0.8 of the runner-up's, A2 tunes on the calibrated twin as
designed; if not, the tune is finer than the calibration can resolve, and A2 takes instead the setting whose worst
headroom over the three twins is largest, which the `_post` gate then judges.

**Measured (#1389): the tune does not carry, and the robust choice is today's defaults.** Each twin tuned over keeps
0.1 to 0.75, strengths 1 to 2.5 and both targets, band error against its own truth:

| Twin | the defaults | its own best | the best twin's pick (keep 0.75) |
|---|---|---|---|
| best (seed 1) | 0.6736 | keep 0.75: 0.6645 | 0.6645 |
| seed 2 | 0.6814 | the defaults | 0.6955 |
| runner-up (0.13 away) | 0.7592 | the defaults | 0.8196 |
| fourth best (0.35 away) | 0.7996 | keep 0.25: 0.7808 | 0.8186 |

- The runner-up's own tune has no headroom, so rule 1 cannot be read as a share; read for what it asks, it fails: the
  best twin's pick makes the runner-up 8 % worse than the defaults. By rule 2 the defaults are the only setting no twin
  reads worse than the defaults.
- The keep the tune prefers flips between twins the calibration cannot tell apart (0.75, 0.5, 0.25), and the largest
  headroom anywhere, 2.4 %, is under the spread between two seeds of one air (seed 2 reads the best twin's pick 2.1 %
  worse). Strengths past 1 and the aperture target are far worse on every twin, the derived gains being the truth's.
- So over the settings the stack has, a per-capture tune on 2022-09-03 Red has no headroom the calibration can resolve,
  and the `_post` gate compares the defaults with themselves. The EdgeHD capture is not measured (its colour search is
  deferred for cost). A tune took 8.5 to 15.5 minutes for 32 candidates.

### A3. The base model

**Tracked by #1390.** A grid of twins over seeing, noise, frame count, planet and aperture, each with its tuned settings, and a regression
from the capture statistics to those settings. It is the first guess A2 starts from, and the viewer's answer while a
tune has not run.

**Measured (2026-10-10): no regime has an optimum away from the defaults, so the base model IS the defaults.** A2 left one
question (#817): does any regime have its best setting away from the defaults by more than the seed spread? Rules set on
#1390 before the run (amended once, before it, to tune A2's whole search of 32 settings, since the tune's settings are
fixed). Six regimes around A1's calibrated twin of 2022-09-03 Red, each made as A2 made its twins (`planetary twin --trials 0
--start`), its two r0s times 0.7, 1 and 1.4 at 1,000 and 3,000 frames, tuned by A2's tune (then the verb `planetary tune` on an
unmerged branch, now `tools/planetary-tune`):

| Regime (r0s, frames) | Defaults | Its best (seed 1) | Seed 2 |
|---|---|---|---|
| 1, 3,000 (A2's twin) | 0.6736 | keep 0.75: 0.6645 (1.4 %) | |
| 1, 1,000 | 0.9048 | keep 0.75: 0.8957 (1.0 %) | |
| 0.7, 3,000 | 1.8882 | keep 0.25: 1.5566 (17.6 %) | defaults 1.0936; keep 0.25 1.3 % worse |
| 0.7, 1,000 | 2.3654 | the defaults | |
| 1.4, 3,000 | 0.4698 | the defaults | |
| 1.4, 1,000 | 0.5312 | keep 0.25: 0.4494 (15.4 %) | defaults 0.5392; keep 0.25 1.2 % worse |

- A2's twin reproduced A2's numbers exactly, so the binary and the twin are the ones A2 measured.
- The two regimes past the 3 % bar (rule 2) both failed rule 3: a seed-2 twin of each picked another setting, and on both
  keep 0.25 was worse than the defaults. **In poor seeing the band error swings between two realisations of one air**: at
  0.7 and 3,000 frames the defaults read 1.89 and 1.09, so the seed-1 twin was an unlucky draw on which one keep landed
  better.
- Over all eight tuned twins strength 1 through the pupil was the best strength and target every time, and the keep the
  tune prefers flipped with the seed: A2's finding again, over seeing from 0.7 to 1.4 times the night's and 1,000 to 3,000
  frames. So nothing predicts a better setting than the defaults, and AUTO runs them (A4).
- **Not covered, named (rule 5):** the planet (no mono Saturn twin is calibrated), the aperture (one telescope), and a frame's
  own noise apart from the frame count (`planetary twin` reads the camera's gain off the capture). Eight twins and eight
  tunes took 2 h 10 min.

### A4. The surfaces

**Tracked by #1391.** `planetary stack --auto` and `planetary sharpen --auto` in the CLI, and Full in the viewer's planetary view, which shows
the base model's master at once and the tuned one when its run finishes. One routine for both, as
`PlanetaryBestStack` is for Best. The viewer half is verified by driving the app through the SDL inspector.

**Built (2026-10-10).** A2 found no tune that carries, so AUTO's settings are the measured defaults and what it adds is
reading what the capture **is**, nothing asked. One routine, `PlanetaryAuto` (identify, then `PlanetaryBestStack` at the
defaults, then one writer), runs behind `planetary stack --auto` and the viewer's **Full** view (Raw, Live, Full; the Best
view folded into it, below). The master says what it was read as (`OBJECT`,
`TELESCOP`, `APTDIA`, `FILTER`, through `PlanetaryStackOptions.Optics`), which `planetary sharpen --auto` reads back.
`PlanetaryIdentification` takes each fact from the first source that gives it, and says where in words:

| | given | the capture's own words | then |
|---|---|---|---|
| planet | `--planet` | FireCapture's `Profile`; the mount's pointing in SharpCap's settings against the ephemeris; the file's name, then its folders | the frames tell a Jupiter from a Saturn the path named |
| filter (mono) | `--wavelength` | FireCapture's `Filter`, SharpCap's filter wheel; the file's name | broadband, 550 nm |
| telescope | `--aperture-mm` with `--design`, or `--telescope` | the SER header (a TianWen recording's); FireCapture's `Scope`; the file's name, then its folders (inches, cm, EdgeHD, C-series, Skymax, PDS, a number beside a design's word) | the telescope last said for the same camera (`PlanetaryTelescopeMemory`), else none and the preset |

**Three choices (2026-11-23, #2468).** AUTO still asks nothing, and a person may choose three things of the finished
masters, none of which tunes the stack to its capture: the strength past the derived gains, sharpening a colour
master's luminance only, and the colour balance's saturation or none (`PlanetaryAutoChoices`). `planetary stack --auto`
takes them as `--strength`, `--sharpen-luminance`, and `--colour-saturation` or `--no-colour-balance`, and refuses
every other setting as before; `planetary sharpen --auto --sharpened` takes the first two. The viewer's Full view has
set the strength and the saturation from its panel since #1880.

The rules for the frames were set on #1391 before anything was read, and amended twice after the reading, both said there:
- **The ring test.** Over the 200 SERs on hand, every Jupiter's median blob elongation read 1.064 to 1.112 and every
  Saturn's 2.401 to 3.139, so the threshold is their geometric mean, **1.63**, used only where Saturn's rings are at least
  **7.3 degrees** open (the smallest opening measured, 7.339, the owner's 2026-10-07 Saturn). It unnamed the two
  `own-saturn` files that are the owner's 2021 Jupiter.
- **It decides only between Jupiter and Saturn** (amended): a crescent Venus reads 1.54 to 3.55 and a partial Moon up to
  2.34, as elongated as the rings, so the frames never name a planet themselves nor overrule any other.
- **A mount's pointing and a path that disagree name neither** (amended): on 2024-09-17 SharpCap recorded the mount
  0.69 degrees from Saturn while the frames show the full Moon, 9.15 degrees away from that pointing; the folder said Moon.
- A telescope is remembered per camera when a person states it: the viewer's panel while a capture is open, and
  `--auto`'s given telescope. None of the owner's captures names its telescope anywhere, so for those it is said once.

**Measured (2026-10-10), on the five captures with a `_post`** (the 12-inch SCT and EdgeHD 11 Jupiters, the EdgeHD 11 and
Meade 16-inch Saturns, the EdgeHD 11 Mars), each read with nothing given:
- **Rule 1 holds on all five**: the viewer, driven through the SDL inspector (open, Auto, wait, read back), wrote masters
  identical to `planetary stack --auto`'s, pixels and every header card.
- **Rule 2 holds within A2's seed spread (2.1 %) on every band and column but one.** `planetary judge` against each post,
  Auto beside Best with the telescopes those captures were judged with before (305 mm at 0.35, 280 mm at 0.375, 406 mm at
  0.37): on three captures Auto is as close to the post as Best or closer in every band and column (band 2's gain on the
  detail both hold 0.617 / 0.609, 0.476 / 0.439, 0.522 / 0.500), its correlation never lower. **The EdgeHD Saturn is the
  exception**: its band 2 gain is closer (0.967 / 0.935), but its globe's band 2 carries more energy than the post, 1.040
  against Best's 1.008, past the spread, and in bands 3 to 5, where both masters overshoot the post, Auto overshoots by 0.1
  to 0.9 % more (within it). Auto modelled the EdgeHD as a generic SCT (obstruction 0.33) where the judged runs used 0.375,
  which sharpens harder. Mars has no `_post` judge yet (#1436).
- Rule 3 has nothing to show (no tune carries, A2). Rule 4's screenshots are on the PR.

**Best folded into Auto (the owner, 2026-10-11).** The two views ran one routine at one set of defaults and differed only in where
the planet, filter and telescope came from, so the viewer keeps one, **Full** (Raw, Live, Full; Shift+K opens it):
- **The panel's choices are given to the identification** (`PlanetaryIdentityGiven`), as `--planet`, `--wavelength` and
  `--aperture-mm` are on the CLI: the planet and filter when chosen (Auto until then), the telescope only once it is set on the
  capture on show (`ViewerState.PlanetaryTelescopeSetHere`, cleared when another opens).
- **The telescope's order** is: set here, then the capture's own word (header, settings, names, the camera's remembered one), then
  the viewer's last telescope (`PlanetaryTelescopePersistence`, as the Best view took it), else none and the preset. After a run the
  panel shows the telescope it read, unsaved.
- **The panel's strength reaches the run**, as it reached Best's; at the truth the masters are `planetary stack --auto`'s to the bit
  (`AutoReadsTheCaptureAndWritesTheMastersPlanetaryStackAutoWrites`), under its names (`master_<capture>_auto*.fits`).
- **The captions say what each choice is**: chosen, or what the run read and where. Pinned by
  `ATelescopeSetOnTheCaptureIsGivenAndTheViewersLastTakenOnlyWhereTheCaptureNamesNone` and the Best tests moved onto Auto.

### The 2026-06 parameter study

On the real 30k-frame Bayer Jupiter SER, before the twins existed:
1. **The keep fraction looked minor** (5, 10 and 25 % alike by eye). Since #1083 a sharpened stack keeps about half the
   frames, and on 2026-10-07 Saturn stacking only the quality curve's steep head (1 to 5 %) lost on noise and on fine
   detail (#1364).
2. **The AP count barely matters.** From 64 to 400 points, linear sharpness gains only 2 % (and dense points #1195 at most 3 %).
3. **Wavelet sharpening is the lever**, now derived per capture (`PlanetarySharpening`) where the study used fixed gains
   (`WaveletSharpenOptions.PlanetaryDefault`).
4. **The ceiling was the bilinear resampling in the mesh warp**, since replaced by Lanczos-3 (#1086) and Bayer drizzle.

## Cross-links

- [`stacking.md`](stacking.md) - the deep-sky/sidereal pipeline this one deliberately does not
  reuse for align/stack (only low-level primitives). That doc's "SER/AVI video stack" non-goal
  points here.
- [`multi-source-previewer.md`](multi-source-previewer.md) - SER playback + `IPreviewSource`; the
  live stack displays through it, and `LiveStackPreviewSource` is the push-stream its follow-up
  note anticipated.
- [`planetary-restoration.md`](planetary-restoration.md) - the truth and the measurements this
  stacker's parameters are chosen on (2026-09-28): a Hubble or Cassini map rendered at a capture's
  geometry and degraded with the capture's own measured seeing, metrics validated against it, the
  blur measured twice and inverted, and the wavelet gains derived from it. Its R1 and R6 are
  section E's disk fit and de-rotation (#815); its R4, R5 and R8 give the AUTO mode (#817) the
  known truth it asks to be judged against.

## Live-capture drivers and the recenter loop (shipped)

Moved out of `CLAUDE.md` on 2026-08-20, which had accumulated the whole Phase C/E story inline.
The Canon detail in particular is a list of things that fail SILENTLY, so it is kept verbatim.

- **Concrete `IVideoCameraDriver` implementers.** `FakeCameraDriver` (synthetic drifting disk, full ROI-jog).
  `CanonCameraDriver` (**Phase E core, shipped**): FC.SDK Live View (EVF) streaming, each EVF JPEG frame
  decodes straight from the SDK `byte[]` via `Image.TryDecodeRaster` (the in-memory core of
  `TryReadViaCodecs`, no temp-file round-trip) into a **3-channel [0,1] RGB `Image`** (EVF is camera-processed,
  not raw CFA), single-stream gated + mutually exclusive with the single-shot CR2 path, ISO live-tunable via
  `ApplyVideoControlsAsync`. **The 5x/10x EVF-zoom planetary regime and its pannable crop are SHIPPED** on
  FC.SDK `3.0.751`: `NumX` snaps to a zoom level (`ZoomForWindow`), `VideoRoi` reports the body's own crop, and
  `CanJogRoi` / `JogRoiAsync` pan it via `SetEvfZoomPositionAsync`. `CanJogRoi` is true **exactly while the crop
  is magnified and the body advertises the pan operation**, so at 1x the recenter loop falls back to mount jog,
  which is correct rather than a limitation: at 1x the crop is the whole frame and the accepted pan range
  collapses to a point. Five things this path must keep right, every one of which fails silently:
  (1) the zoom factor is a **threshold, not a value** (1-4 give 1x, 5-8 give 5x, 10+ give 10x), so the level
  thresholds sit *between* the nominal factors, or feeding back the body's own 1104 px crop of a 5472 px sensor
  answers `Fit` and the stream drops out of magnification on its first resize check; (2) `Evf_AFMode = LiveFace`
  silently blocks magnification while ACKing the zoom, so `Live` is written first, but **only when actually
  magnifying**, since it is a setting the user sees in the body's own menus; (3) `Factor` is **4.96** for a
  nominal 5x, so pixel scale comes from the rect, never the level asked for; (4) a zoom takes ~1 s during which
  the body streams PRE-zoom frames, so level changes use `verify: true` while the per-frame **pan** uses
  `verify: false` (a second of polling on the capture loop is the thing to avoid) and updates the cached window
  from the clamped request; (5) a pan coordinate past `[0, sensor - crop]` is **discarded**, not clamped, by the
  body, so the far corner is computed host-side. **`VideoRoi` is sensor px and deliberately NOT the yielded
  frame size** (the EVF renders a 1104x736 crop as ~1024x680, so one frame px is ~1.08 sensor px at 5x): the
  recenter loop under-corrects by that ratio, which a damped loop absorbs as lower gain, whereas frame px would
  break the `sensorWidth - roi.Width` pan-range arithmetic it cannot get wrong. Pinned by `CanonEvfZoomTests`.
  **The old blocker note was wrong twice, in two different ways, and both are the lesson.** It was first dated
  on a version ("pending FC.SDK 1.5") and 1.5, 1.6 and 1.7 all shipped without it. It was then restated as
  pending "a point/rect property accessor", which could never arrive: over PTP there is **no**
  `Evf_ZoomPosition` or `Evf_ZoomRect` property at all. Those are EDSDK's model of the feature; the camera takes
  zoom and pan as *operations* (0x9158 / 0x9159) and reports the crop in a live-view frame record. **So do not
  date a blocker on a release, and state it in terms of the protocol rather than of a wrapper's shape**, or the
  note describes something that cannot happen. `DALCameraDriver` (ZWO/QHY native raw video) is Phase D, not yet
  implemented.
- **COM recenter loop** (Phase C, hold the planet centred): `PlanetaryRecenterController.Decide` (pure, in
  `TianWen.Lib/Imaging/Planetary/`) takes the disk centre of mass + the readout-window geometry and returns a
  `RecenterDecision`, a **per-axis-deadband** (not distance, a big offset on one axis must not drag the other
  centred axis) damped ROI jog toward the disk on each axis with pan range, plus a coarse mount nudge (sized
  `offset × pixelScaleArcsec`, capped) on any axis that is edge-blocked (window at the sensor edge / no pan
  range / camera can't `JogRoi`). `PlanetaryCaptureController.MaybeRecenterAsync` runs it on the capture loop
  per frame (`BoundingBox`+`CenterOfMass` on the live frame) and actuates: a staged `JogRoi` (drained the same
  iteration) and/or a **single-flight, fired-non-blocking** mount pulse. The new `IVideoCameraDriver.VideoRoi`
  exposes the live window so the loop knows its remaining pan range. **One mount actuator**:
  `MountActions.PulseGuideArcsecAsync` (arcsec → guide-rate-sized capped `StartPulseGuideAsync`) serves both the auto
  loop and the manual `JogMountSignal` (RECENTER panel N/S/E/W buttons, focuser-jog routing model). Auto-recenter is
  opt-in OFF since 2026-09-28 (live-planetary-capture.md, "Frame rate at full frame"); mount jog is opt-in OFF.
  The mount **sign is uncalibrated** (`FlipRa`/`FlipDec` + the per-axis cap bound a wrong guess; a guider-style
  calibration is the deferred refinement). `ConfigureRecenter`/`AttachMount` stage config + the mount on Start.
- **Live viewer integration** (`LiveStackPreviewSource : IPreviewSource`, in `.UI.Abstractions`): a RAW/STACK
  toggle (transport-bar button + `K`) and Registax-style 6-layer wavelet sliders (under the WB sliders) in
  `tianwen-fits` and the GUI viewer tab (shared `ViewerState`). **Follow-the-playhead**: the raw
  `SerPreviewSource` stays the playback driver; the live stack shows the window ending at the current frame.
  All stacking/sharpening is **off the render thread** with **sharpen-priority** (a wavelet-slider change
  re-sharpens the cached master immediately, ~30 ms, and defers the slower re-stack) and **per-request
  cancellation** (a per-work CTS lets a slider preempt an in-flight stack; `StackToAsync` invalidates the
  window on cancel so the next call rebuilds cleanly). `_rawMaster`/`_doc` are render-thread-only (the
  background task hands results back through its `Task<T>`; the project's lock-free hand-off).

## Full stack progress by stage (#1879)

`PlanetaryBestStack.RunAsync` and `PlanetaryAuto.RunAsync` report a `PlanetaryStackProgress` (a `PlanetaryStackStage` and a fraction
inside it) instead of a percent of frame reads. The stages are Stacking, Derotating (the limb fits and the quarter stacks they read),
Finishing (normalise, channel limb fits, demosaic, crop), Sharpening and BalancingColour, each reported as it starts, and Writing, which
only a caller that writes reports. `PlanetaryStackProgress.Words` is the one place the labels live. Rules:

- **Stacking's fraction is loads over the expected loads, and never falls.** A de-rotated run's limb-fit loads are in the estimate
  (`ExpectedLoads`: one quarter stack of `clamp(n/100, 5, 200)` frames plus two of a quarter of the capture). The stacker reports
  `Stacking` again once its reference is settled, and from then the count is exact (loads so far plus the kept frames), so a run that
  was not turned enough to de-rotate corrects its estimate down instead of stalling short of the end.
- **Stacking reaches 1 only as the next stage starts**, and the last stage ends at 1; nothing is reported after it.
- **`tianwen planetary stack --auto` prints each stage's wall time to stderr** (`PlanetaryStageTimer`).

### Where the tail went (measured, this desktop: win-x64, 16 cores, GTX 1070)

`tianwen planetary stack --auto` on the 17,934-frame Saturn capture `2023-10-10-1320_8-CK-L-Sat_pipp.ser` (256x160, split CFA, de-rotated;
8,967 frames kept), stopwatches in the code of main before the change. The progress read 99 percent from the last counted load, which came
at 1142.3 s of the stack's 1291.8 s and 28,169 loads in all (the estimate counted 27,901, 17,934 graded + 1,000 reference + 8,967 folded: the limb fits made 268 more), and the run took 1707.5 s:

| Step | Seconds |
|---|---|
| Grade, north, reference (`PrepareAsync`) | 237.7 |
| Fold | 904.7 |
| Finish (normalise, channel limb fits, demosaic, crop) | 149.4 |
| Sharpen | 237.6 |
| Balance, layer clone, apply | 177.0 |

So 564 s (a third of the run) happened at 99 percent.

After the change, stage times from the CLI (run of 1675.5 s):

| Stage | Seconds |
|---|---|
| Stacking | 994.6 |
| Fitting the planet's turn (the limb fits and the derotated reference stack of 1,000 frames that runs inside the stage) | 172.3 |
| Finishing the master | 120.7 |
| Sharpening | 220.8 |
| Balancing colour | 166.7 |
| Writing | 0.3 |

The stages after Stacking add to 680 s, the run no longer sits at 99 percent through them, and Stacking itself now ends at 1 as it
hands over. The two timings come from separate runs on a busy machine (other jobs queued beside them), so a difference of a few percent
between them is noise. The step that surprises is Balancing colour: 167 s for a 256x160 master, three quarters of the sharpening's time.
It is filed as #1887.

