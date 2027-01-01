# PLAN: Image stacking, calibration, registration, normalization, rejection, integration

## Goal

Add a complete amateur-astrophotography stacking pipeline to TianWen: master
bias/dark/flat generation, per-light calibration, star-based registration with
sub-pixel warp, intensity normalization, per-pixel outlier rejection, and final
integration. Cover both batch (post-session) and live (during-session) workflows.

Reference implementation: SetiAstroSuitePro (Python, `github.com/setiastro/setiastrosuitepro`,
GPL-3.0 per its own README and the GitHub API; **no local checkout exists on this machine as of
2026-09-02**, the `~/source/repos/other/setiastrosuitepro` path older notes cite is stale, so read
it from GitHub).
Match feature parity for the core algorithms, but redesign for SIMD / tile-pipelined
async / strong-typed Span\<float\> in C#.

## Non-goals (v1)

- **Drizzle**. Sub-pixel placement integration. Useful for upscaling small-pixel-scale
  data but high-effort and orthogonal to the core pipeline; defer to a follow-up plan.
- **Comet stacking**. Template-match + StarNet/DarkStar star removal + dual-stack blend
  is a worthwhile feature but materially distinct from sidereal stacking. Defer.
- **SER/AVI video stack** (planetary). Different domain, different cadence; the separate plan is
  [`planetary-stacking.md`](planetary-stacking.md) (lucky imaging: quality grading, feature-driven
  alignment points + mesh warp, per-AP split-CFA stack + Bayer drizzle, Meeus-CM derotation,
  wavelet sharpening, and a rolling-window live path).
- **Dark scaling by exposure**. SetiAstro doesn't do it either; nearest-match selection
  is enough for amateur data. Revisit only if users report mismatched-darks artifacts.
- **Satellite masking**. Useful but orthogonal; add later as a pre-rejection filter. Cosmetic correction is in since #453
  (2026-12-27): the sensor's known defects are repaired in every frame before the demosaic
  ([stacking-render-pipeline.md](../architecture/stacking-render-pipeline.md), "A stack that demosaics repairs the sensor's known defects").

## Architecture

All math + I/O lives in `TianWen.Lib.Imaging.Calibration` and
`TianWen.Lib.Imaging.Stacking`. The CLI command (`tianwen stack …`) is a thin
orchestrator: parses args, picks files, wires the engine pieces, prints
progress. Zero pixel-math in `TianWen.Cli`. Same engine is later re-used by a
GUI tab and by the live-session capture loop without duplication.

**SIMD strategy.** Use `System.Numerics.Vector<float>` for the hot inner loops
(rejection per-pixel column stats, multi-frame median pass, calibration
arithmetic). `TensorPrimitives` is fine for one-shot whole-array ops we already
use (scalar multiply, sum), but the rejection kernels have masked stats +
iterative reject passes that need direct vectorised control; `Vector<float>`
+ `Vector<int>` masks beat the framework wrapper for those. Reference: the
existing `TensorPrimitives.Multiply` site in `Image.cs:87-88` for the shape of
SIMD code we already ship.

## Pipeline shape

```mermaid
flowchart LR
    L[Raw lights<br/>on disk] --> Tile[For each output tile region]

    subgraph PerTile[Per-tile, in memory]
        Tile --> Read[Read padded source tile<br/>from each raw light]
        Read --> Cal[Calibrate<br/>- bias - dark / flat]
        B[Bias master] -.-> Cal
        D[Dark master] -.-> Cal
        F[Flat master] -.-> Cal
        Cal --> Warp[Warp by .match.json<br/>transform]
        T[.match.json sidecars<br/>per light] -.-> Warp
        Warp --> Norm[Normalize to reference<br/>min-offset + luma-median]
        Norm --> Stack[Stack tile column]
        Stack --> Rej[Per-pixel rejection<br/>SigmaClip / Winsorized / ESD]
        Rej --> Comb[Combine surviving<br/>mean / median]
    end

    Comb --> Out[Master light<br/>+ rejection map]

    subgraph Masters[Master generation - parallel path]
        BL[Bias lights] --> MB[Median combine] --> B
        DL[Dark lights] --> MD[Median combine] --> D
        FL[Flat lights] --> NormF[Per-channel<br/>or per-Bayer-quadrant<br/>normalize] --> MF[Median combine] --> F
    end

    subgraph Prep[One-time preprocessing - cached as sidecars]
        L -.-> Match[Star quad match<br/>vs reference]
        Match --> T
    end
```

**Disk discipline (diverges from SetiAstro).** SetiAstro writes a full
calibrated FITS per light then a full aligned FITS per light before integrating:
~22 GB of intermediates for a 100-frame 3008² RGB session. We don't.

Disk-resident artifacts (small):
- Master bias / dark / flat: one per group, written once, reused across sessions
- `<light>.match.json` sidecar next to each raw light: `Matrix3x2` transform to
  the reference frame, per-frame median / sigma / star count for rejection
  weighting, registration quality score
- Final integrated master FITS (the output)
- Optional rejection-map FITS (one per integration, MEF extension HDU)

Pixels are tile-pipelined in memory only: for each output tile region, read the
corresponding padded source tile from each raw light (memory-mapped via
`Image.Fits.cs`), apply calibration + warp + normalize + reject + combine,
write the tile to the output buffer. Memory budget per tile = `frames × tileH ×
tileW × channels × 4 bytes`: ~78 MB for 100 frames × 256² × 3ch, comfortably
fits in RAM. Tile sizing via `compute_safe_chunk` derives from
`GC.GetGCMemoryInfo()`.

Re-running integration with a different rejector is a single re-read of the raw
lights + the cached `.match.json` transforms; no recompute of calibration or
registration. That's the value of keeping the small mapping files on disk.

## Memory provisioning

Three tiers of pressure → three responses:

### Tier 1: Many frames (50–500), normal output (≤ 4K square)

Tile size adapts via `ComputeSafeChunkSide`:

```csharp
static int ComputeSafeChunkSide(int frameCount, int channelCount)
{
    var info = GC.GetGCMemoryInfo();
    // 50% of available, leave headroom for the output buffer + masters + framework
    var budget = (info.TotalAvailableMemoryBytes - info.MemoryLoadBytes) / 2;
    var perPixelBytes = (long)frameCount * channelCount * sizeof(float);
    var pixelsPerTile = budget / perPixelBytes;
    return Math.Clamp((int)Math.Sqrt(pixelsPerTile), 64, 2048);
}
```

For 500 frames × 3 ch on 8 GB free, that's a 730 px tile; for 50 frames the
same budget grows the tile to 2.3 K. Floor at 64 px to keep per-tile overhead
amortised; ceiling at 2048 to keep the column-rejection inner loop in cache.
Already in the plan as Phase 8's tile sizer.

### Tier 2: Big output, normal frame count (mosaic master, 8K+ square)

The output buffer itself blows the budget: 16K × 16K × 3ch float32 = 3 GB.
Today `WriteToFitsFile` (`Image.Fits.cs:224`) builds the whole output array in
RAM; for big mosaics that fails.

**Fix: memory-mapped output FITS.** FITS structure is mmap-friendly; header is a
fixed-size 2880-byte-block prefix, data region is raw row-major pixels with
`BITPIX = -32` and channel planes back-to-back, no compression in the standard
write path. Strategy:

1. `MasterFitsWriter` writes the FITS header (via existing FITS.Lib) with a
   zero-filled data region of the correct final size.
2. Reopen the file via `MemoryMappedFile.CreateFromFile(path, FileMode.Open,
   mapName: null, capacity: 0)`; capacity 0 = use file size.
3. Acquire a `MemoryMappedViewAccessor` over the data region (offset = header
   length, length = `imageW × imageH × channels × 4`).
4. Integrator writes each tile via
   `accessor.WriteArray<float>(byteOffset, tileBuffer, 0, tileBuffer.Length)`.
5. Optional: `view.Flush()` per tile if we want crash-safety; otherwise the OS
   flushes on close.

The integrator API takes a `Span<float>` "row span" per tile region; the source
of that span is either a `float[,]` (typical case) or an `MemoryMappedViewAccessor`-
backed adapter (mosaic case). Same hot loop, different backing store.

Wire-up: a new `IIntegrationSink` abstraction.

```csharp
public interface IIntegrationSink
{
    void WriteTile(RectI region, ReadOnlySpan<float> tilePixels, int channel);
    void Finalize();
}
```

Two concrete: `ArraySink` (the typical case, holds `float[c][h, w]`) and
`MemoryMappedFitsSink` (mosaic case, writes through to disk). User picks via
CLI `--out-of-core-output` flag, or the orchestrator auto-picks when output
size > 1 GB.

### Tier 3: Column stack alone exceeds RAM (500-frame mosaic at 16K²)

The per-tile column for 500 frames at the 64 px floor = 500 × 64² × 3 × 4 =
24.5 MB per tile. Fine. But at a 8 px tile it'd be 384 KB per tile and
processing becomes dominated by per-tile overhead. If even 8 px doesn't fit
(frames × ch × 4 > budget, never in practice with 8 GB free), we need:

**Multi-pass chunked integration** behind a `--chunked N` flag:

1. Split the frame list into K chunks of size N.
2. Integrate each chunk independently to a partial `(value, weight)` master.
   Weight = unrejected-pixel count per output pixel.
3. Combine the K partials with weighted-mean: `final = Σ(value_k × weight_k) / Σ weight_k`.

**Correctness caveat**: per-chunk rejection is not equivalent to across-all-frames
rejection; a pixel that's an outlier vs the full distribution may not be one
within its chunk. SetiAstro doesn't address this either; PixInsight has a
"large set integration" mode that does a two-pass approach (first pass = robust
stats per pixel, second pass = reject vs the pooled stats). Worth porting for
v2 if anyone hits it. For v1 the docs warn that chunked mode trades rejection
fidelity for memory headroom.

**Bottom line: ship tiers 1+2 in the v1 phases. Tier 3 is documented + a flag
slot but the implementation deferred until a real user hits the limit.**

## Existing assets (TianWen)

Verified 2026-05-14 against `src/`:

| # | Concern | Status | Source |
|---|---------|:---:|---|
| 1 | Image × Image arithmetic (subtract/divide/multiply) | ❌ | `Image.cs:87-88` has scalar mul only |
| 2 | Multi-frame integration (per-pixel median/mean) | ❌ | `StatisticsHelper.Median/Average` are per-span only |
| 3 | Master frame generation + application | ❌ | `FrameType` enum + per-type folders exist; nothing combines them |
| 4 | Registration warp (affine + bilinear) | ✅ | `Image.Transform.cs:50-112` `TransformAsync(Matrix3x2)` |
| 5 | Star quad matching → transform | ✅ | `StarReferenceTable.FindFit` + `FitAffineTransform` |
| 6 | Per-frame intensity normalization | ⚠️ | Only scalar rescale (`ScaleFloatValues`); no photometric fit |
| 7 | Streaming frame loader | ⚠️ | `TryReadFitsFile` is one-at-a-time, synchronous |
| 8 | Rejection algorithms | ❌ | Nothing |
| 9 | Drizzle / sub-pixel placement | ❌ | Out of scope v1 |
| 10 | Live stacking accumulator | ❌ | Nothing: `TODO.md:267` flags it |
| 11 | FITS write (BAYERPAT, FRAMETYP, WCS, etc.) | ✅ | `Image.Fits.cs:224-419` |
| 12 | Bayer split (4 sub-channels for pre-debayer stack) | ⚠️ | Debayer-to-RGB only; no per-Bayer-channel split |

**Verdict**: registration + FITS I/O are solid and directly reusable. The
computational core (Phase 1 arithmetic, Phase 3 integration + rejection,
master generation, live accumulator) is entirely new code.

## New primitives needed

Listed in dependency order, each builds on the ones above.

### A. `Image` ↔ `Image` arithmetic (`TianWen.Lib.Imaging`)

New file `Image.Arithmetic.cs`. Methods:

- `Image.Subtract(Image other, float pedestal = 0f)`: light − bias / dark
- `Image.Divide(Image other)`: light / flat (normalized to ~1.0 mean)
- `Image.Multiply(float scalar)`: already exists, expose properly
- `Image.AddInPlace(Image other)`, for live-stack accumulation

Use `TensorPrimitives` (System.Numerics) for SIMD; same library already used in
the scalar-multiply path. Output is a new `Image` so callers can keep the inputs
immutable. Shape mismatch throws. NaN propagation matches the source convention
(stacked-image NaN borders are already anticipated per `TODO.md:267`).

### B. Multi-frame statistics (`TianWen.Lib.Stat`)

Extend `StatisticsHelper` with:

- `MedianOfStack(ReadOnlySpan<float> column)`: median of one per-pixel column from N frames
- `WinsorizedMean(ReadOnlySpan<float> column, float kappa)`, for Winsorized-sigma rejection

These run inside the tile reduce loop, not per-image.

### C. Frame loader (`TianWen.Lib.Imaging.Calibration`)

New `IFrameSource` interface + concrete implementations. `IAsyncEnumerable<Image>`;
streaming, one frame in memory at a time (or N in a small windowed buffer for
median computation that needs all). Concrete: `FitsFolderFrameSource(string folder)`
filters by `FrameType` header (via existing `Image.Fits.cs` reader). Avoids loading
all N frames before processing.

### D. Calibration application (`TianWen.Lib.Imaging.Calibration`)

`Calibrator(Image? bias, Image? dark, Image? flat)`: pure function with two
modes: `Apply(Image light)` for whole-frame use (master flat normalization,
verification tests) and `ApplyTile(ReadOnlySpan<float> src, RectI region, Span<float> dst)`
for the integration hot path. Validates flat normalization (median ≈ 1.0);
applies the pedestal trick from SetiAstro (`subtract_dark_with_pedestal`) to
prevent negative pixels when the dark mean exceeds the light's background.

The whole-frame mode is used by `MasterFrameBuilder` (which has to read each
calibration frame in full anyway). The tile mode is used by the `Integrator`
inner loop so calibration runs over the same tile slice as warp + normalize +
reject; no full calibrated image ever materialises.

### E. Master generation (`TianWen.Lib.Imaging.Calibration`)

`MasterFrameBuilder.BuildBiasMasterAsync(IFrameSource, …)`: windowed median
combine. Bias has no rejection (super-fast frames, low signal variance). Returns
`Image` ready to write as master FITS.

`BuildDarkMasterAsync`: same as bias.

`BuildFlatMasterAsync`: per-frame normalization to mean=1.0 first (Bayer-aware:
per-quadrant for RGGB to keep CFA balance), then median combine. Stamps
`FRAMETYP=MasterFlat` + grouping keys (exposure, temp, filter) in the header.

Grouping for masters: pure `record MasterGroupKey(int Exposure, float Temp, string? Filter, string Sensor, ImageSize Size)`.
Folder scan groups files by this key; one master per group. Auto-generated names
embed the group: `master_dark_300s_-10C_2026-05-14.fits`.

### F. Normalization (`TianWen.Lib.Imaging.Stacking`)

Port SetiAstro's `normalize_images`: per-frame `(frame − min_luma) × (target_median / median_luma)`.
Luma weights via existing `LumaWeighting` enum (Rec.709 default, same as SetiAstro).
Applied to each frame just before tile integration.

### G. Registration metadata persistence (`TianWen.Lib.Imaging.Stacking`)

`Registrator.AlignAsync(IFrameSource lights, Image reference) → IAsyncEnumerable<RegistrationResult>`.
For each light: detect stars, quad-match against the reference's star table,
fit affine via existing `StarReferenceTable.FitAffineTransform`, validate via
`Decompose` (uniform scale + low skew). Emit per-light:

```csharp
public sealed record RegistrationResult(
    string LightPath,
    Matrix3x2 ToReference,    // affine: source -> reference grid
    float ResidualPx,         // mean post-fit residual
    int MatchedStars,
    float MedianAdu,          // for normalization
    float SigmaAdu);
```

Persist next to each light as `<light>.match.json` via the existing atomic-
write helper. The integrator reads these back without re-running registration,
so re-running with a different rejector skips Phase 5 entirely. Reference frame
is chosen by best (lowest FWHM × highest star count) per simple scoring.

### H. Pixel rejector interface (`TianWen.Lib.Imaging.Stacking`)

```csharp
public interface IPixelRejector
{
    void Reject(Span<float> column, Span<bool> rejected);
}
```

Implementations: `SigmaClipRejector(low, high, iterations)`, `WinsorizedSigmaRejector`,
`PercentileClipRejector`, `EsdRejector` (port SetiAstro's quartic `_soft_outlier_weight`).
Default: SigmaClip(3.0, 3.0, 5); matches SetiAstro's default. Inner loop uses
`Vector<float>` explicitly: load mask-and-data in lockstep, compute Σ + Σx² over
the unrejected lane subset, broadcast the κ band, generate the new rejection
mask via `Vector.GreaterThan` / `Vector.LessThan`. The masked-stats kernel is
the hottest loop in the whole pipeline; benchmark first, optimize second.

**As built, and what is open (2026-11-23).** Five rejectors exist: `SigmaClipRejector`,
`WinsorizedSigmaClipRejector`, `LinearFitClipRejector`, `PercentileClipRejector` and `MinMaxClipRejector`.
`StackingPipeline.BuildRejector` picks one by frame count (none under 5 frames, linear-fit clip under 30,
winsorized sigma clip under 60, sigma clip from 60), and `--reject-low-sigma` and `--reject-high-sigma` set the
sigma pair of whichever it picked. The `EsdRejector` named above was not built. It is #2463: the generalized ESD
test (Rosner, 1983), **written from the paper and not ported from another program's source** (the owner,
2026-11-23, who wants fewer derived pieces, so the port named above is off), selectable first, and measured
before it becomes what `BuildRejector` picks anywhere. The comet layer is the case to measure first: there a
pixel can hold a star in several frames, which is the several-outliers case the test is built for
([comet-integration.md](comet-integration.md), "Rejection: the comet layer and the star layer want opposite
thresholds"). **The winsorized clip is none** (#3055, 2026-12-31): from 1.35 sigmas on it keeps exactly what the plain
sigma clip keeps, because its sigma is a median deviation and does not feel where the outermost values are pulled to.

### I. Tile-pipelined integrator (`TianWen.Lib.Imaging.Stacking`)

`Integrator.IntegrateAsync(IReadOnlyList<RegistrationResult> lights, Calibrator cal, IPixelRejector rejector, IntegrationCombiner combiner)`:

1. Compute tile size from `GC.GetGCMemoryInfo().MemoryLoadBytes` and frame count
   (port `compute_safe_chunk`).
2. For each output tile region:
   - For each light: compute the padded source region under the inverse
     transform (small halo, ~10–20 px for typical sub-pixel alignment) and read
     just that tile from the FITS file via memory-mapped reader.
   - Apply `Calibrator.ApplyTile` to the source slice.
   - Warp into output-tile coordinates with bilinear sampling (reuse
     `Image.SubpixelValue` from `Image.cs:142-246`).
   - Apply per-frame normalization scalar pre-computed from the
     `RegistrationResult.MedianAdu`.
3. For each pixel position in the output tile: collect the N-frame column →
   rejector → combiner (mean / median).
4. Write tile to a pre-allocated output `float[,]`. Also emit rejection-count
   per pixel into a second `float[,]`.
5. Producer/consumer via `System.IO.Pipelines` + `Channel<TileSlice>`. Disk reads
   are the slowest step; overlap them with compute via `Channel`.

Output: `IntegrationResult { Image Master, Image RejectionMap, IntegrationStats Stats }`.
FITS writer emits MEF (primary HDU = master, extension HDU = rejection map);
SetiAstro pattern, but ours never wrote intermediate FITS so the diff is just
this final output file plus the per-light `.match.json` sidecars from Phase 5.

### J. Live stacking accumulator (`TianWen.Lib.Imaging.Stacking.Live`)

`LiveStacker` holds Welford state (`mu`, `m2`) per pixel as
`Float32HxWImageData mu` + `Float32HxWImageData m2` + `int n`. Bootstrap phase
(first 24 frames per SetiAstro): plain running mean; no rejection until we have
enough samples for σ. Then: mu-sigma clip with κ=3 (replace outlier with current
`mu`, not skip; matches SetiAstro). Two `ImmutableArray<float>` snapshots
exposed for UI: `MeanImage` (display) and `StdDevImage` (quality diagnostic).

Per-filter sub-stacks for narrowband (SHO/HOO/OSH compositing); defer to a v2 of
the live path; v1 single-filter only.

### K. Bayer pre-debayer stacking (deferred, but reserve the seam)

Tracked by #901.

When stacking raw CFA Bayer frames, current plan: **debayer first** (existing
`Image.DebayerAsync` path), then stack on 3-channel images. Matches SetiAstro's
default and avoids per-Bayer-quadrant arithmetic complexity.

Pre-debayer (CFA-drizzle-style) stacking is more accurate for fast-cadence data
(higher per-Bayer-cell SNR before demosaic interpolation smooths it out) but
needs: per-Bayer-quadrant flat normalization (have the math via the new
`BayerMediansInRegion`), 4 separate sub-channel integrations, then a final
demosaic of the integrated CFA. Reserve `Image.SplitBayerChannels()` as a future
primitive but don't ship in v1.

### L. HDR composition: a short master merged where the long one clips

Tracked by #1696. A target with a bright core (the Tarantula, M42, M8) is captured as a long set and a short one
([exposure-planning](exposure-planning.md) § "E2: a short set for bright cores"), and the stacker already integrates
them as separate groups, since a light group is keyed on its exposure. Nothing combines them. The merge, as PixInsight's
HDRComposition does it: register the short master onto the long one's grid (one transform, both are of one field), scale
it to the long one by a linear fit over the pixels both measure well (above the long one's noise, below its clipping),
and replace the long master's pixels where they near clipping with the scaled short ones, blended over a band so no
edge shows. The long master's headroom is known from its subs (the camera's full scale less the bias), so "near clipping"
is a level, not a guess. The output keeps the long master's linear scale and says what it merged in its header.

### M. Drizzle at 1.5x and 2x

Tracked by #1699. `DrizzleStrategy` is Bayer drizzle onto the reference frame's own grid: `DrizzleOptions.OutputScale`
is a deci-int built for 15 and 20, and anything but 10 throws `NotSupportedException`. A finer output grid is what
drizzle exists for on undersampled data: the Samyang 135 on an ASI533 samples its stars at 2.1 px FWHM (5.98 arcsec/px),
the SV545 on a QHY294C at 2.5 px. It needs the canvas sized by the scale, each drop's centre and its `pixfrac` extent
in output pixels (a source pixel spans 1.5 or 2 output pixels), the coverage and rejection maps at that size, the WCS
written for the finer grid, and the frame-count floor revisited, since a finer grid needs more dithered drops per cell.

### N. Drizzle onto a common target grid: the drop's footprint follows the transform

Tracked by #1700. `DrizzleKernel` maps each source pixel's CENTRE through the frame's affine transform and deposits a
fixed `pixfrac` square in output pixels. That is exact only while source and output pixels are one size, which holds
today because a light group is one camera and filter and registers to its own reference. Real drizzle maps the pixel's
footprint (its four corners) and deposits on the overlap, so a frame at another plate scale, or another rig's frame,
lands with its true area and flux. With it, subs from rigs of different scales could drizzle onto one target grid (the
owner's Samyang 135 at 5.98 arcsec/px and SH61 at 2.87, 2.09 apart) instead of being integrated apart and resampled as
masters (`image align`). This is the push side of what [wcs-reprojection](wcs-reprojection.md) § "Relationship to
drizzle" keeps separate from its pull-based reprojection of finished masters; a target grid shared by several rigs
also needs registration across groups (each group registers to its own reference today).

### O. One frame grade for the viewer, the stacker and the node

Tracked by #1981. The light grade the viewer shows (#1951, #1975, #1976) is `LightGrading` in `TianWen.Lib.Imaging.Grading`. It
covers the star score (`FrameRegistration.ReferenceScore`), the sky's patchiness, the night's darkest sky, twilight from the Sun's
altitude, and a rig's clear-night references (`LightGradeReferenceStore`). Only its palette colours stay with the UI
(`LightGradeColours`). Until that move, the stacker (`FrameQualityFilter`), the dataset bake (`SessionFrameAnalyzer`) and the
node during a run (`NightSkyGauge`) each judged a frame their own way, so a frame the viewer marked as cloud went into a stack
unless it was rejected by hand (`CaptureRejection`, the `BAD_<CAUSE>_` name).

The stacker's cloud filter grades each light after calibration and BEFORE normalization (F). Background matching erases the
night-sky term (a frame's sky against its night's darkest), and patchiness (the MAD of tile medians about a fitted surface, in
counts) is read before normalization too, since a per-frame multiplicative background match would rescale it. The
thresholds (`CloudFrom` 1.3, `LocalCloudFrom` 1.2, `NightSkyCloudFrom` 1.8) were measured on uncalibrated raw lights. A flat
lowers every frame's patchiness about alike, so the ratios should hold, but the filter was an option until the owner's labelled
E:/Captures nights read the same through the stacker as through the viewer. Two of the five (2026-09-10, 09-12) were read; the
other three (2026-05-14, 07-06, 08-31) were not, so the default rests on two nights. The stacker reads the rig's clear-night
references from the viewer's store (`LightGradeReferenceStore`, `Viewer/clear-sky.json`) and passes them to `CloudRejection`, so
a run cloudy from first light to last (07-06) can be judged against them; with none on file it judges on the group's own baselines.
`--no-clear-night-references` (`StackingOptions.ClearNightReferences` off) judges on the group's own baselines whatever is on file,
so the masters follow from the frames and the options alone: what a workbench `stack` step runs with (#2467).
**The grade's sky LEVEL is the raw light's** (`LightGrading.RawSkyLevel`, read before `Calibrator.Apply` consumes the frame,
#2003), the scale the viewer's references and `NightSkyCloudFrom` were measured on. Patchiness stays the calibrated frame's (the MAD of its
tile medians about a fitted surface, in counts, so a dark offset leaves it alone and a flat rescales it); on the reference path it is
compared with the viewer's patchiness of RAW frames, and that scale has not been measured through the stacker either (#2005). Read on
the calibrated frame, the level was off by what calibration subtracts (2026-09-10 with its matching dark: raw 3300 against 1996 at
the darkest, 1.65x), so a ratio against the darkest read high (the BAD_ frame at 01:24: 1.64x raw, 2.05x calibrated; 1.8 calibrated
is about 1.48x raw on that rig, and nearer 1.0x the closer a rig's sky sits to its dark) and one against a reference read low (a
cloudy-throughout run needed about 3x). Re-read through the stacker with the raw level, both labelled nights give the same result
(09-10: 169 of 181 agree, 09-12: 321 of 325, the same frames left out), but neither night can tell the scales apart: the six
09-10 frames between 1.48x and 1.8x raw are all left out by the star-quality filter or by patchiness either way. The level is the
whole frame's median (a mosaic's green photosites), since the stars are found only after calibration, against the viewer's
star-masked one. No real night has engaged the reference path through the stacker yet (07-06 is still unread). Patchiness is floored per rig within a group.
**Patchiness is calibrated within a run and raw against a reference (#2005).** A flat divides out the vignetting a raw frame's
surface fit cannot absorb, so the same lights read about half as patchy calibrated: 2026-09-10's clearest tenth 2.64 calibrated
against 5.40 raw, the flat removing 51 to 62 % of the raw patchiness, far past `CloudFrom` (1.3). Within a run the calibrated scale
is the better one (its frame-to-frame noise is lower, and every frame is compared with its own group calibrated alike), but a
clear-night reference is recorded from raw frames by the viewer, so on the calibrated scale a cloudy run's clearest read like the
reference's and the run judged itself. The stacker therefore reads the raw light's patchiness too (`LightGrade.ReferencePatchiness`,
before `Calibrator.Apply`) and the reference path alone reads it (`LightGrade.OnReferenceScale`); the 07-06 re-read through a
recorded reference is still owed. It says
why each frame was dropped. The node's per-frame cloud signal then reads the same verdict beside `NightSkyGauge`.

**First read through the stacker (2026-11-04, `--reject-cloud`, step 2 of #1981).** The night was 2026-09-10 (QHY294C, Helix, 220
lights, 44 of them the owner's BAD_ marks). The check ran on a copy with the BAD_ prefixes stripped, so the marked frames reached
the grade. With the night's own matching 60 s dark (Organized `QHYCCD-QHY294C/DARK/2026-08-22-g1600-o20-t-5-e60s`), the stacker's
filters kept 42 of the 44 marked frames out of the master:
- the cloud filter took 12 of them;
- the star-quality filter took 25;
- registration took the other 5.

They lost 11 unmarked frames: 9 to the star-quality filter and 2 to the cloud filter. The stacker's cloud verdict agreed with the
viewer's on raw frames for 169 of the 181 frames that reached it. With no dark matched, a flat dividing frames still carrying the
pedestal imprints its own shape, and the filter caught only 7 marked frames (0 unmarked). So the grade reads CALIBRATED frames as
it should, provided they are calibrated properly.

**Second read, and the default (2026-11-04).** The second night was 2026-09-12 (QHY294C on the SV545, IDAS), with the library dark
and the SV545's 2026-09-10 IDAS flats and dark-flats.
- Helix: 150 lights, the stacker's cloud verdict agreed with the viewer's on 135 of 135.
- LMC: 200 lights, it agreed on 186 of 190.
- 2 unmarked frames were left out.
- Of the owner's 42 marks, the cloud and star-quality filters took 19. The 23 still stacked are the faint end-of-night cloud the
  viewer's grade misses too: a limit of the grade, #1974, not of the filter.

Over the two nights the stacker and the viewer agree on 490 of 506 frames, so `--reject-cloud` is now ON by default.

**Third read: the sky trend and the bracket (2026-11-06, #2030).** The same copies, data and calibration, through the stacker with
`LightGrading.SkyOverTrend` (cloud from 4 % and 6x its trend's scatter) and `CloudBracketSpan` (15 min):

| night | marked left out (any filter) | unmarked left out | cloud filter: marked / unmarked |
|---|---|---|---|
| 09-10 before / after | 42 / 43 of 44 | 11 / 16 | 12 / 13, 2 / 7 |
| 09-12 before / after | 19 / 37 of 42 | 20 / 25 | 12 / 30, 2 / 7 |

- **09-12:** the 18 newly left out are the end-of-night run (03:55 to 04:37). The 5 unmarked are the evening's 0006-0011
  (patchiness 1.36-1.41, between marked cloud), as in the viewer.
- **09-10:** the newly left out are 0206 (marked), 0204 (between the owner's by-eye cloud calls 0203 and 0205), and 0154-0156 and
  0158 (23:56 to 00:00; 0157 was already left out as cloud). The viewer keeps 0154-0158: 3-6 % over the sky's trend, where 0157 and 0158 also lost about 10 % of their
  stars. The stacker reads the raw sky as the whole frame's median (`RawSkyLevel`), whose trend scatters less than the viewer's
  star-masked level, so the same 4 % passes its 6-sigma gate there. Whether 0154-0158 are thin cloud is the
  owner's call; until then the default stays on, at five more unmarked frames left out per night of 220 to 350.

`--reject-cloud false` turns it off.

**A forced drizzle counts the frames the filters kept (#1992, #2419).** `BayerDrizzle` and `TilePipelinedDrizzle` need 5
matched frames (`--drizzle-min-frames`; 60 until 2027-01-01, section Q), counted after the star-quality filter and this one,
because a drizzle's coverage is made of the frames that are integrated. Both filters are on by default, so a forced drizzle of just
as many lights is skipped when a few are left out. The skip says which filter took the group under the minimum, how many each left out, and what keeps
the frames (`--quality-reject-sigma 0`, `--reject-cloud false`): `DrizzleStrategy.ForcedSkipReason`, driven through the
pipeline by `StackingCloudEmptiedGroupTest`.

**The sky trend's reach follows the exposure.** The fit needs ten earlier clear frames, or four spanning 20 minutes
(`SkyTrendMinFramesOverSpan`, `SkyTrendMinSpan`), within the 60 minute `LocalWindow`. At 1 minute subs (both nights above) the
count decides, so those nights read exactly as before; a +6 % step held reads cloud for 51 minutes there. A count alone read 11
frames at 3 minute subs, 3 at 5 and none from 6 up; the span path is what lets longer subs read, and it ends where the window
holds fewer than four frames: the held step reads for about 40 minutes at 3 to 5 minute subs, 30 at 10, 15 at 15 and not at all
at 20 (pilot's probe on #2030), so a narrowband run at 10 to 20 minute subs gets little or no sky-trend cloud. The 4 % and 6-sigma bars were
tuned on 1 minute data only. A rise the line tracks (about 0.5 % a minute or less) reads clear, while one near 1 % a minute reads cloud
for the reach, unless the Moon can have made it:

**The Moon (2026-12, `docs/measurements/moonlit-sky-2026-12.md`).** Both rules on the sky's level took moonlight for cloud. The night-sky
term reads a frame against its night's darkest tenth, taken with the Moon down where it is down for part of the night: at a dark site a
clear night around the full Moon lost most or all of its lights. A light past 1.8x is now cloud only where its sky is also 1.5x
what the Moon makes expected (`LightGrading.MoonlitSkyCloudFrom`): the night's darkest sky, plus the light's own moonlight at what the night's frames say
a nanolambert adds on this rig. A rise of the sky the Moon can have made is no rise. What that costs, and what is left:
- **Cloud that lasts from moonrise to the night's end cannot be told by the night alone.** Every moonlit light of it is cloudy, so what the Moon adds is
  read off cloud, and most of it reads as moonlight. A clear night of the rig on file knows better, and with one nearly all of it is called; so the
  first clear night with a rig is worth keeping (the viewer records it), and `--no-clear-night-references` gives that up too.
- A haze that comes up with the Moon is seen less often at moonrise than in the dark: the sky's level cannot tell the two apart there.
- A light that does not say when it was taken, from where and what it pointed at is judged as if there were no Moon, as before.

Cloud is judged only where its baselines have at least 10 lights (`CloudRejection.MinGradedForCloud`, the viewer's own bar for a
clear night), because a handful of frames gives the verdict no baseline: a 4-frame group's clearest tenth is its one clearest
frame. The patchiness term is judged over the group, counting the lights that baseline is built from (outside twilight, a finite
patchiness); the night-sky term per rig and night, counting lights outside twilight with a finite sky level above 0 and a night.
A term that was not judged is not worded in the reason given.

Twilight is read off the Sun's altitude and needs no baseline, but a night is judged for it only when at least 10 of its graded
lights are outside twilight. A night that never reaches astro dark keeps every twilight light (and is not judged for cloud either),
and a sliver of dark (the Sun under -18 degrees for a few minutes only) does not take the rest of the night with it.

## Phasing

CLI-first: end-to-end pipeline shipped as `tianwen stack` before any GUI work.
Each phase is a separate PR target. Phases 1–11 land in `TianWen.Lib`; only
phase 12 touches `TianWen.Cli`. UI tab (phase 14) is optional and follows once
the CLI engine is stable.

| Phase | Scope | Depends on | LOC | Risk |
|---|---|---|---|---|
| 1 | `Image.Arithmetic.cs`, Subtract / Divide / Multiply / AddInPlace (`Vector<float>`) | - | ~150 | Low |
| 2 | `IFrameSource` + `FitsFolderFrameSource` (streaming) + memmap tile reader | - | ~250 | Low |
| 3 | `MasterFrameBuilder` (bias / dark / flat) + `MasterGroupKey` | 1, 2 | ~300 | Medium: Bayer flat norm |
| 4 | `Calibrator` whole-frame + `ApplyTile` (Span-based) | 1 | ~120 | Low |
| 5 | `Registrator` + `RegistrationResult` + `.match.json` sidecar | - | ~200 | Low, uses `Image.Transform` |
| 6 | `Normalizer` (luma-median match, BT.709) | - | ~100 | Low |
| 7 | `IPixelRejector` + `SigmaClipRejector` (`Vector<float>` masked stats) | - | ~200 | Medium |
| 8 | `Integrator`: tile-pipelined read→calibrate→warp→normalize→reject→combine | 1–7 | ~500 | High |
| 9 | MEF FITS write + `IIntegrationSink` interface + `ArraySink` | 8 | ~150 | Low |
| 10 | `MemoryMappedFitsSink` for tier-2 big-output stacks | 9 | ~150 | Medium |
| 11 | Additional rejectors: Winsorized, Percentile, ESD | 7 | ~250 | Medium |
| 12 | Additional combiners: median, exposure-weighted mean | 8 | ~80 | Low |
| **13** | **CLI: `tianwen stack` orchestrator** | 3, 4, 5, 8, 9 | ~250 | Low |
| 14 | `LiveStacker` engine: Welford online accumulator (pure math) | 1, 4, 5, 6 | ~250 | Medium |
| 15 | Session integration: `SessionConfiguration.LiveStacking*` config, per-target lifecycle, `LiveSessionTab` preview "show stack" toggle | 14 | ~300 | Medium |
| 16 | Tier-3 `--chunked` multi-pass integration | 8, 9 | ~300 | Medium: correctness caveat |

End-to-end smoke ships at **phase 13**: calibration → registration → integration
with the default SigmaClip rejector + mean combiner, accessible via `tianwen stack`.
Total to that milestone: ~2,520 LOC. Phase 10 (memmap output sink) unblocks
mosaic-scale masters; phase 11 expands the rejector menu; phases 14 + 15
(LiveStacker + session integration) add the in-session path so live preview
shows the accumulating stack during capture (per-target, automatic reset on
target switch). Phase 16 (chunked tier-3) is gated on real user need.

**Superseded 2026-10-17 by `stacking-workbench.md`**, which the owner asked for (a GUI stacking app, deep sky and planetary). As written before: a standalone stacking GUI app is not in scope; the existing FITS viewer +
session live preview cover the user-facing UX for both batch (post-session
inspect masters in the viewer) and live (preview pane during capture)
workflows. If a dedicated stacking workbench becomes desirable later it
would be a separate project rather than an extension of tianwen.

### Phase 13: CLI orchestrator detail

`TianWen.Cli/Commands/StackCommand.cs`: System.CommandLine subcommand. Pure
orchestration:

```bash
tianwen stack --lights ./Light --bias ./Bias --darks ./Dark --flats ./Flat \
              --output master.fits \
              [--reject sigmaclip:3,3,5 | winsorized:3,3 | esd:0.01] \
              [--combine mean | median] \
              [--reference auto | <path>] \
              [--no-cache]  # ignore existing .match.json, re-register
```

Steps the CLI runs:

1. Glob lights / calibration folders.
2. `MasterFrameBuilder.Build*Async` for bias/dark/flat groups missing masters.
3. `Registrator.AlignAsync(lights, reference)`: writes `.match.json` sidecars.
4. `Integrator.IntegrateAsync(...)`: emits the master + optional rejection map.
5. `Image.WriteToFitsFile(output)`.

No pixel math, no FITS reading, no SIMD in `StackCommand.cs`. Progress reporting
via the existing `IProgress<T>` plumbing the session loop already uses, written
through the console host for the TTY.

## Detailed notes per phase

### Phase 1: `Image` × `Image` arithmetic

Match the existing scalar-multiply API for consistency. Span-based, SIMD via
`TensorPrimitives`. New output `Image` (not in-place) for the immutable
arithmetic; preserves Image's intended semantics. `AddInPlace` is the lone
in-place exception for live-stack accumulation.

```csharp
public Image Subtract(Image other, float pedestal = 0f);
public Image Divide(Image other);
public void AddInPlace(Image other);
```

Bayer awareness is not needed at this layer; bias/dark/flat are all "same-shape
operand" math. The Bayer concerns are pushed up to the flat-master normalization
in phase 3.

### Phase 3: Master generation

Flat masters need per-Bayer-quadrant normalization for CFA flats; the four
Bayer positions have different responses to the flat field (filter colour
× sensor QE per position). Bayer pattern from `ImageMeta.SensorType` +
`BayerOffsetX/Y`. Reuse the new `BayerMediansInRegion` helper from `Image.Histogram.cs`.

Mean-vs-median combine: bias and dark masters tolerate mean (high-frame-count,
near-Gaussian noise). Flat masters use median to reject star ghosts and
particles on the sensor.

Finished masters of another program (Astro Pixel Processor, PixInsight's FITS files, N.I.N.A.) are taken as they are, by the
dataset bake and since 2026-12-29 by `tianwen stack` too (#682): never combined with raw frames, brought to their scale and
colour pattern by one loader (`FinishedMaster`), and candidates beside the masters we build. How:
[stacking-render-pipeline.md](../architecture/stacking-render-pipeline.md), "Which flat the lights take, and another program's
finished masters". Not read: `.xisf` files, and a master of Siril, which states the kind of its frames and no word that it is one.

### Phase 4: Calibration

Pedestal trick from SetiAstro's `subtract_dark_with_pedestal`: add a constant
offset (e.g. 100 ADU equivalent) before subtraction to avoid negative pixels
when dark mean > light background. Track the pedestal in `Image.Pedestal`
field (already exists) so downstream stretch / stats math can subtract it.

Flat choice at stack time: by filter, telescope and days from the lights, the dataset bake's own order
(`CalibrationResolver.FlatRank`), since 2026-12-29 (#590). Before, a flat was priced ten a degree and one a year. One group of
lights takes one flat, whatever number of nights it is of.

### Phase 7: SigmaClipRejector

Per-pixel column iteration with explicit `Vector<float>` for the masked stats;
this is the rejection inner loop and runs `tileH × tileW` times per integration:

```csharp
public void Reject(Span<float> column, Span<int> mask /* 0 = kept, -1 = rejected */)
{
    var width = Vector<float>.Count;
    for (var iter = 0; iter < _iterations; iter++)
    {
        // Pass 1: SIMD masked Σ + Σx² + active-lane count
        var sumVec = Vector<float>.Zero;
        var sqVec = Vector<float>.Zero;
        var countVec = Vector<int>.Zero;
        var i = 0;
        for (; i <= column.Length - width; i += width)
        {
            var x = new Vector<float>(column[i..]);
            var m = new Vector<int>(mask[i..]);                // 0 / -1
            var keep = Vector.Equals(m, Vector<int>.Zero);     // -1 where kept
            var keepF = Vector.AsVectorSingle(keep);           // -1f / 0f
            // -1f * x = -x ; we want kept * x, so negate sum at the end.
            sumVec += keepF * x;
            sqVec  += keepF * x * x;
            countVec += keep;  // -1 per kept lane
        }
        var sum = -Vector.Sum(sumVec); var sq = -Vector.Sum(sqVec);
        var count = -Vector.Sum(countVec);
        // ... scalar tail + mean/std + GreaterThan reject pass via Vector.GreaterThan
    }
}
```

Use `Span<int>` masks (`0` / `-1`) so the same vector becomes both a count and a
multiplicative weight. Benchmark this against a scalar baseline before adding
the other rejectors, if SIMD doesn't give a clear win for our typical
`frames ≤ 200`, the simpler scalar loop is fine and the other rejectors stay
scalar too.

### Phase 8: Tile integrator

`compute_safe_chunk` port:

```csharp
static int ComputeTileSide(int frameCount, int channelCount, long availableBytes)
{
    var perPixelBytes = frameCount * channelCount * sizeof(float);
    var pixelsPerTile = availableBytes / (perPixelBytes * 4); // 4x safety margin
    return (int)Math.Sqrt(pixelsPerTile);
}
```

`System.IO.Pipelines` producer reads tile slices from each FITS file in parallel
via `Channel<TileSlice>`. Consumer pulls N slices for the same tile region and
runs reject → combine. Output written into a pre-allocated master `float[,]`.

This is the new-code high-water mark; write a focused PR with tests first
(synthetic stack with known outliers, assert rejection map matches expectation).

### Phase 14: LiveStacker engine

Welford online variance; port the exact `delta/mu/m2` lines from
`live_stacking.py:1366`. Pure-math engine, no session or UI awareness;
session-side wiring happens in phase 15.

```csharp
internal struct WelfordPixel
{
    public float Mu;
    public float M2;
    public int N;
}

public sealed class LiveStacker
{
    public LiveStacker(int width, int height, int channelCount);
    public int FrameCount { get; }
    public void Reset();                         // clear all state for new target
    public void Accept(Image calibratedAligned); // one frame -> in-place accumulate
    public ImmutableArray<float> MeanSnapshot { get; }   // for preview rendering
}
```

One `WelfordPixel[C * H * W]` array per channel. Bootstrap: first 24
frames are plain `(prev_sum + x) / (n+1)`. After that: mu-sigma clip
with κ=3; outliers replaced by `Mu`, not skipped, so `N` increments
uniformly and the variance estimate stays valid.

Threading: producer (capture loop) calls `Accept` from the imaging
thread; consumer (UI render) reads `MeanSnapshot`. Snapshot rebuilds on
`Accept` and stays immutable for readers; matches the project's "shared
UI state = `ImmutableArray<T>` atomic replace" pattern (per CLAUDE.md).

### Phase 15: Session integration, per-target live preview

Tracked by #899.

This is the **user-facing live stacking story**. Replaces the original
plan's "GUI stacking tab" entirely; the existing `LiveSessionTab` in
`TianWen.UI.Abstractions` becomes the stacking UI.

**Configuration:**

```csharp
public partial class SessionConfiguration
{
    /// Whether the session accumulates a live stack per target during imaging.
    public bool LiveStackingEnabled { get; set; }

    /// Reset the accumulator when the session switches to a different target.
    /// True (default) gives one master-light per target; false keeps a single
    /// running stack across the whole session.
    public bool LiveStackingResetOnTargetChange { get; set; } = true;

    /// When non-null, the accumulator's current state is auto-saved as a
    /// FITS file under this folder when the target changes or the session
    /// ends. Filename = "<targetname>_<expSec>s_<n>frames.fits".
    public string? LiveStackingAutoSaveFolder { get; set; }
}
```

**Lifecycle (owned by `Session`):**

```csharp
// In Session state
private LiveStacker? _liveStacker;
private string? _liveStackerTargetId;

// In ImagingLoopAsync, after a successful frame capture + calibrate + register:
if (config.LiveStackingEnabled && registrationResult.Registered)
{
    var targetId = currentTarget.UniqueId;
    if (config.LiveStackingResetOnTargetChange && targetId != _liveStackerTargetId)
    {
        if (_liveStacker is not null && config.LiveStackingAutoSaveFolder is { } folder)
        {
            await SaveLiveStackAsync(_liveStacker, _liveStackerTargetId, folder, ct);
        }
        _liveStacker?.Reset();
        _liveStackerTargetId = targetId;
    }
    _liveStacker ??= new LiveStacker(image.Width, image.Height, image.ChannelCount);
    // Calibrate + register + normalize already happened above; warp + accept now.
    using var warped = await image.TransformAsync(registrationResult.ToReference, ct);
    _liveStacker.Accept(warped);
    
    // Push snapshot to the live-session state for the preview to render.
    liveSessionState.LiveStackSnapshot = _liveStacker.MeanSnapshot;
    liveSessionState.LiveStackFrameCount = _liveStacker.FrameCount;
}
```

**Preview switch (`LiveSessionTab`):**

Add a state field + keyboard binding:

```csharp
public sealed class LiveSessionState
{
    // existing fields...
    public bool ShowLiveStackInsteadOfLatestFrame { get; set; }
    public ImmutableArray<float>? LiveStackSnapshot { get; set; }
    public int LiveStackFrameCount { get; set; }
}
```

The preview pane's render switches source based on the toggle: when
`ShowLiveStackInsteadOfLatestFrame` is true, it renders
`LiveStackSnapshot` reshaped into the preview viewport; otherwise it
renders the latest single frame (current behaviour). Keyboard `K`
toggles. Toolbar gets a small `Stack` button alongside the existing
preview controls.

The status bar shows `Stack: <N> frames` when enabled, so the user can
see accumulation progress without switching the view.

**Why per-target reset is the default:** TianWen's session loop already
treats multi-target imaging as first-class (planner + scheduler). One
live stack per target means the user gets N usable masters out of a
multi-target session, not one mush. Users who want a single all-night
stack can toggle the config off.

## Open questions for the user

1. **Bayer in v1**: debayer-first stacking only? (matches SetiAstro default, simpler).
   Or reserve a hook for CFA-drizzle later?

2. **Rejection default**: SigmaClip(3, 3, 5) like SetiAstro, or Winsorized-sigma
   (better for low-count stacks)?

3. **Master location**: under `%LOCALAPPDATA%/TianWen/Masters/<group-key>/`? Or
   stay alongside the lights?

4. ~~**UI surface**~~: **RESOLVED**. CLI-first (phase 13 `tianwen stack`) for
   batch; the live-session preview pane in `LiveSessionTab` gets a "show stack"
   toggle (phase 15) for during-capture viewing. No new "Stacking tab" needed. A stacking app beside the session's path is `stacking-workbench.md` (2026-10-17).

5. **Live-stack scope v1**: single-filter only? Multi-filter SHO compositing
   adds 4-5 days but is what most narrowband users want.

6. **Drift correction in live stack**: register every Nth frame to the bootstrap
   stack? Or rely on plate-solved mount tracking and skip registration entirely
   for live? SetiAstro registers every frame.

7. **Reject WCS**: should the master inherit the reference frame's WCS, or
   propagate the registration-warped WCS from each input? Reference is simpler;
   warped is more correct but requires recomputing for each frame.

8. **Output bit depth**: float32 (matches stretch pipeline + SetiAstro) or
   uint16 (compatibility with older tools)? Float32 default with uint16 export
   as an option seems right.

## What we port wholesale

- `normalize_images` formula (min-offset + Rec.709 luma median match)
- Welford online accumulator transition logic (bootstrap → mu-sigma)
- `compute_safe_chunk` tile-sizing heuristic
- `_soft_outlier_weight` quartic weight (ESD rejector)
- `_bias_to_match_light` layout-normalization dispatch
- Pedestal-trick from `subtract_dark_with_pedestal`

## What we redesign

- **Rejection**: `IPixelRejector` interface + SIMD per-Span impl, not torch dispatch
  with DirectML workarounds. C#/SIMD is fast enough for our frame counts (≤ 200);
  GPU compute shaders are an optimization-later target.
- **Tile I/O**: `System.IO.Pipelines` producer/consumer, not ThreadPool +
  `_MMFits` ad-hoc memmap.
- **Registration thread architecture**: `Task` + `Channel<T>` + `CancellationToken`,
  not QThread.
- **MEF FITS output**: typed `IntegrationResult` record passed to a focused writer,
  not the mixed-concern reducer-that-also-writes pattern.
- **Group keys**: pure `record MasterGroupKey(...)` value type, not tangled in UI state.
- **No PyTorch / no Numba**. SIMD intrinsics from `System.Numerics.Tensors` give
  similar throughput in C# for the rejection inner loops.

---

## Phase 8 implementation status (2026-05-16)

Phase 8's "tile integrator" entry above is the v1 plan. The shipped implementation
is much richer: a **strategy-pattern selector** that picks one of six executors
based on a runtime memory + disk probe, plus a **`FrameCache`** that turns the
RAM-staging memory wall into a soft-degrade curve. Phase 8 is essentially feature-
complete; the original "high-risk" entry now reads as "shipped, six strategies,
56 unit tests, validated on real Liberty 120s dataset."

### Resume here (when picking the work back up)

**Verdict, measured 2026-05-16: skip rejector SIMD; chase debayer.**

`PixelRejectorBenchmarks` (untracked, 112 LOC at `src/TianWen.UI.Benchmarks/PixelRejectorBenchmarks.cs`)
ran on the host (Snapdragon X 12-core Arm64, ShortRunJob). Per-call cost, zero alloc across all five impls:

| Rejector | N=10 clean / 1-outlier | N=50 | N=244 (SoL operating point) |
|---|---:|---:|---:|
| Sigma | 118 / 189 ns | 361 / 561 ns | 2.31 / **2.68 µs** |
| Winsorized | 193 / 303 ns | 682 / 1622 ns | 6.60 / 7.22 µs |
| LinearFit | 132 / 221 ns | 1335 / 2387 ns | 16.18 / 15.17 µs |
| Percentile | 47 / 40 ns | 203 / 232 ns | 1.32 / 1.40 µs |
| MinMax | 43 / 38 ns | 204 / 235 ns | 1.52 / 1.40 µs |

End-to-end SoL 244-frame (Statue of Liberty Nebula, 3008² IMX533M, mount-flip mid-session
producing a 3179×3159 canvas, 242 matched + 2 skipped, SigmaClipRejector, Float16Staged):

| Phase | Wall | Share |
|---|---:|---:|
| Integration total | **334.3 s** | 100% |
| → Debayer (43 frames) | 133.0 s | **40%** of integration, 63% of per-frame |
| → Load | 43.8 s | 13% / 21% |
| → FindStars | 15.5 s | 5% / 7% |
| → Warp | 12.4 s | 4% / 6% |
| → Calibrate | 5.6 s | 2% / 3% |
| → Stage + read-back + reject + combine + IO (remainder) | 123.7 s | 37% |
| Post-process (plate solve + SPCC + write FITS+PNG + autocrop) | 5.5 s | - |
| 137.4M rejections, 1.88% mean rate |  |  |

**Rejection-only ceiling** for SoL: 2.68 µs × 27M pixel-columns ÷ 12 cores ≈ **6 s wall ≈ 1.8% of 334 s**.
Even a perfect 2× SIMD speedup is ≤ 3 s on a 5.5-min run. **Do not write the SIMD rejector kernel.**

(Written after all on 2026-12-31, `ColumnLanes`. This verdict counted the rejector's own call and not what stands around it: with the filling of a column, its mean and its standard error a
column cost seven to fourteen times what it does now. And since a demosaic takes 27 ms and not 547, that was a quarter of such a stack: 7 of 30.6 s for 24 photos.
`stacking-render-pipeline.md`, "Outliers are looked for in many columns of the stack at once".)

**Real targets, in order:**
1. **Debayer**: 133 s on 243 frames = 547 ms/frame. AHD is already vectorised
   (`Unsafe.Add` Phases 1+2+3, ~28% speedup commits 958e42e + ee0afd2). Either
   port to sub-region debayer so TilePipelined can decode only the strip footprint
   it's about to integrate (Phase 8.x "Sub-region debayer + per-tile warp helpers"
   listed below; was lower priority before; **now is the biggest single win**),
   or move debayer to GPU compute (Vulkan pipeline already exists in
   `TianWen.UI.Shared/VkFitsImagePipeline`).
2. **Float16Staged staging IO**: ~118 s of the "remainder 123.7 s" bucket is writing
   14.6 GB warped-half-precision to `_staging/` then reading it back. TilePipelined
   skips this entirely (re-decodes raw per strip via `PartialFitsReader`). On a
   roomy host TilePipelined could win; on the SoL workload it actually lost
   badly due to cache thrashing (see selector fixes below).

**Selector fixes landed in this session (2026-05-16, all uncommitted):**

- **Memory-pressure penalty on floor, not target.** Added `FloorRamBytes` (init-only
  property) to `StrategyFit`, defaulting to `EstimatedRamBytes` so non-adaptive
  strategies keep current behavior. `TilePipelinedStrategy` opts in with
  `FloorRamBytes = minRam` (the 2.82 GB strip + in-flight + output floor). The
  selector's `MemoryPressurePenalty` now reads `FloorRamBytes`. Confirmed correct
  by the first SoL rerun: TilePipelined went from `score=0.719` (penalised down
  by 18%) to `score=0.980` (no penalty fired; floor comfortably under free RAM).
- **Default `RankingPolicy.Balanced` (was `FidelityFirst`).** `FidelityFirst` has
  `SpeedWeight=0` which made the selector completely indifferent to wall time;
  a 0.06-fidelity bump justified arbitrary slowdown. `Balanced` (50/50) still
  favours fidelity within the same speed bucket but lets normalised speed break
  ties.
- **Excess-eta penalty.** Same multiplicative shape as the memory penalty:
  `if eta > 1.5 × cheapest-survivor-eta, score *= (1 - clamp((ratio-1.5)*0.30, 0, 0.5))`.
  Defence-in-depth when the cost model under-reports a slow strategy. Composes
  multiplicatively with the memory penalty so combined cap is `(1-0.5)*(1-0.5)=0.25`,
  i.e. no strategy loses more than 75% of its score.
- **Cost-model `DebayerAllFrames` constant.** Added `CpuNsPerDebayerPixel = 60.0`
  (calibrated from Skull/SoL measurements: 547 ms/frame on 3008² AHD = 60 ns/pixel
  single-thread-equivalent). All five frame-grouped strategies now add
  `_costs.DebayerAllFrames(probe)` to their eta. **TilePipelined gets an extra
  cache-miss term**: `EstimateCacheMissRate(probe, freeRam/4) * DebayerAllFrames`
  for pass-2 re-decode work. On SoL 244-frame this predicts ~1310 s vs
  Float16Staged's ~725 s. Float16Staged then wins comfortably under Balanced
  + excess-eta penalty.
- **`IntegrationProgress` + `IntegrationPhase`** records for structured status
  reporting from strategies. `IntegrationJob` carries `IProgress<IntegrationProgress>?`.
  TilePipelined reports `LoadingFrames f/N` per-frame in pass-1 and
  `Integrating strip/totalStrips` per-strip in pass-2. Test orchestrator
  collects events into a `ConcurrentDictionary<IntegrationPhase, IntegrationProgress>`
  and the 30 s monitor emits ONE `[stage] phase X/Y (Z%) elapsed=Xs eta=Ys`
  line per active phase per tick; fire-and-forget producer, consumer is the
  sole rate limiter.
- **Monitor enrichment** (also in `SnapshotResourcesAsync`): now emits
  `cpu=XX% ws=X.XGB load=X.X/X.XGB alloc=XMB/s free=X.XGB(C:\)` per tick;
  CPU% via `Process.TotalProcessorTime` delta, alloc/s via
  `GC.GetTotalAllocatedBytes` delta. Disambiguates CPU-bound vs IO-stalled
  vs idle/deadlocked without per-strategy progress callbacks.

**Verified during this session:**

- First SoL rerun (selector fix + Balanced policy, but no cost model fix yet)
  picked TilePipelined and ran for **20+ minutes before user cancelled**
  vs Float16Staged baseline of 334 s; confirmed the cost model itself was
  the real bug, not just the ranking weights. Triggered the cost-model
  calibration above.
- Cancelled-run cleanup: `output/_staging/` removed, disk recovered.
- 13 `IntegrationStrategySelectorTests` + 22 integration/stacking/strategy
  tests pass after all changes.

**Suggested concrete next step (was #1, now #2 since rejector SIMD is dead):**
1. **Fix the selector memory-pressure penalty** (~10 LOC) + re-run SoL 244 to confirm
   TilePipelined gets auto-picked + beats Float16Staged's 334 s. Predicted savings
   ~80-100 s by skipping staging IO.
2. **Debug why 2 of 244 SoL frames were skipped.** Evidence captured from the
   2026-05-16 run log (since the log is `append: false` and gets clobbered on the
   next run, this is the only copy):

   - Reference: `2026-02-14_23-30-25__-5.00_60.00s_0045.fits` (6420 stars, 240 quads)
   - Both skips: same failure mode `SKIP (no quad fit at any tolerance)`; the
     `StarReferenceTable.FindFit` widening tolerance ladder (0.000 → 0.020 →
     0.050 → 0.100 → 0.200) returned zero matches at every level.

   **Skip #1** (timestamp `2026-02-15_00-14-19`, frame `_0021`):
   ```
   [..._0019] stars=6559 quads=304 -> MATCH qt=0.100 tx=4062.9px rot=-179.920deg
   [..._0020] stars=6631 quads=309 -> MATCH qt=0.100 tx=4056.1px rot=-179.915deg
   [..._0021] stars=6567 quads=310 -> SKIP (no quad fit at any tolerance)
   [..._0022] stars=6283 quads=302 -> MATCH qt=0.100 tx=4056.3px rot=-179.924deg
   [..._0023] stars=6285 quads=299 -> MATCH qt=0.100 tx=4059.0px rot=-179.939deg
   ```

   **Skip #2** (timestamp `2026-02-15_01-26-17`, frame `_0084`):
   ```
   [..._0082] stars=6972 quads=312 -> MATCH qt=0.200 tx=4057.7px rot=-179.987deg
   [..._0083] stars=6770 quads=311 -> MATCH qt=0.050 tx=4058.5px rot=-179.982deg
   [..._0084] stars=6884 quads=304 -> SKIP (no quad fit at any tolerance)
   [..._0085] stars=6929 quads=307 -> MATCH qt=0.050 tx=4058.6px rot=-179.972deg
   [..._0086] stars=6869 quads=296 -> MATCH qt=0.050 tx=4062.0px rot=-179.991deg
   ```

   **Why this is interesting**: star counts (6567, 6884) and quad counts (310, 304)
   on the failing frames are in the middle of the neighbouring distribution. Their
   neighbours all match cleanly at the same translated/rotated state (`tx≈4060 px,
   rot≈-179.97°`: these are flipped-side frames). Nothing about the failing frames'
   front-of-pipeline stats screams "bad data". Likely causes:
   - The top-500-by-flux quad selector happens to pick a different subset of stars
     on these two frames, missing the quads that hash to reference matches.
   - A transient (sat trail, aircraft) inserts a few bright fake stars that climb
     into the top-500 and poison the quad signatures only at certain tolerances.
   - Numerical edge case in `StarReferenceTable.FindFit` widening loop.

   **Debug starting points**: raw frames still on disk at
   `C:\temp\stack\LIGHT\2026-02-15_00-14-19__-5.00_60.00s_0021.fits` and
   `..._01-26-17__-5.00_60.00s_0084.fits`. Run `FindStars` + quad build manually
   against just those two vs the reference, dump the quad signatures, compare to
   a matching neighbour's quad list. If the quad selector is the culprit, the fix
   may be "rebuild quads from top-N stars where N adapts to the reference's quad
   count, not a fixed 500." Every dropped frame is ~1 minute of paid telescope time
   so this is worth doing before perf work.
3. **Phase 13 CLI `tianwen stack` orchestrator.** `StackingEndToEndManualTest`
   already wires every piece end-to-end; promote to `TianWen.Cli/Commands/StackCommand.cs`
   System.CommandLine subcommand. ~250 LOC arg parsing + progress.
4. **Sub-region debayer + halo-aware AHD/VNG**: the biggest end-to-end win once
   the selector picks TilePipelined more often. ~300-500 LOC.
5. **Phase 15 session integration of `LiveAccumulatorStrategy`**: selector
   placeholder exists; missing the `SessionConfiguration.LiveStacking*` config,
   `ImagingLoopAsync` per-target lifecycle, and `LiveSessionState.LiveStackSnapshot`
   + `K` toggle in `LiveSessionTab`. Pure-math engine already shipped.

**Resource-snapshot logging** (committed in this session): `StackingEndToEndManualTest`
now spins up `SnapshotResourcesAsync` after `[start]`, logging working set / GC load /
free disk every 30 s. Eliminates the "did it crash or is staging just slow?" ambiguity
that bit this session. Float16Staged's 5-minute staging pass on a 9.8 GB-free disk
went from "must have crashed" (it didn't) to a visible `[mon]` line every 30 s.

**Lower-priority Phase 8.x leftovers** (see "Open follow-ups" below): SIMD byte-swap in
`PartialFitsReader`, MEF MMAP output sink (Phase 10), `PartialFitsReader` promotion to FITS.Lib.

### Strategy menu

| Strategy | Source of truth | Best for | Files |
|---|---|---|---|
| `InRamAllFramesStrategy` | RAM (N × warped canvas) | Roomy host, fidelity 1.00 | `InRamAllFramesStrategy.cs` |
| `TilePipelinedStrategy` | Raw FITS on disk; re-decode + warp per strip | Memory-tight host where stage-to-disk is undesirable | `TilePipelinedStrategy.cs` |
| `StagedStrategy.Footprint` | Disk-staged warped float32, per-frame AABB-trimmed | Most production stacks; saves 5-50% disk vs full-canvas staging | `StagedStrategy.cs` |
| `StagedStrategy.Float16` | Disk-staged warped Half, full canvas | Tight disk; ~half the staging cost of float32 | `StagedStrategy.cs` |
| `ChunkedTwoPassStrategy` | RAM, chunk-flushed partial sums | Huge frame counts where RAM-for-all-frames busts the cap but a chunk does fit | `ChunkedTwoPassStrategy.cs` |
| `LiveAccumulatorStrategy` | Welford online; one frame at a time | Live capture preview (Phase 14 lifecycle) | `LiveAccumulatorStrategy.cs` |

### Selector machinery

- **`IntegrationProbe`** snapshots the host: `AvailableRamBytes` (physical, from
  `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`), `FreeRamBytes` (currently free,
  used for soft scoring only), disk space + kind, frame geometry, live flag.
- **`ResourceBudget`** (default 75% RAM / 80% disk safety) maps the probe to a
  working cap.
- **`IntegrationStrategySelector.Pick`** is a two-phase chooser: each strategy's
  `Evaluate` reports `CanRun` + `EstimatedRamBytes` + `EstimatedDuration` against
  the hard gate. Survivors get a `(fidelity, speed)` weighted score under a
  `RankingPolicy` (default `FidelityFirst`); a **memory-pressure soft penalty**
  multiplies the score by `(1 - clamp((est/free - 1) * 0.25, 0, 0.5))` so a
  RAM-heavy strategy loses points when free RAM is tight even though it passed
  the physical-RAM gate. `preferred` parameter lets test code force a specific
  strategy.

### `FrameCache`: the shared accelerator

Two-tier strong+weak cache keyed by frame index (`FrameCache.cs`):
- `_strong[f]` holds first `StrongCap` frames: guaranteed-alive for the
  integration's lifetime. `StrongCap` is `FrameCache.DecideCacheCap(n, frameBytes)`
  ≈ 50% of currently-free heap at construction time, capped at N.
- `_weak[f]` holds **every** registered frame as a `WeakReference<Image>`. A weak
  hit on `TryGet` auto-promotes to a strong-ref so subsequent passes can't lose
  the frame mid-integration.

Wired into:
- **`TilePipelinedStrategy`** directly (pass 1 populates, pass 2's strip loop
  `TryGet`s; miss → re-decode raw + re-register).
- `StagedStrategy` does not use it any more (2026-12-31): a frame stays in memory by its reader
  (`StreamingFrameReader.AdoptInMemory`, `HalfInMemory`) and reads back as its file would, or it is on the disk.
  The weak tier made a stack depend on the garbage collector: a float16 frame that was still alive came back
  unrounded. It takes from `FrameCache` how large a share of the memory frames may have.
- `ChunkedTwoPassStrategy` not wired: it doesn't use `StreamingFrameReader`,
  it's RAM-only with a per-chunk buffer drop, so there's no read-path surface
  to interpose on.
- `InRamAllFrames` doesn't need it (everything in RAM by design).
- `LiveAccumulator` is incremental, no re-read pattern.

### Phase 8 sub-phase ship log

| Sub-phase | Commit | Scope |
|---|---|---|
| 8.0 | `bbab3c8` | `IntegrationJob` v2 surface (`RawLightSources`, `Calibrator`, `DebayerAlgorithm`, `CanvasWidth/Height`) + `TilePipelined` scaffolding |
| 8.1 | `f4a7013` | `PartialFitsReader`: memory-mapped FITS sub-region reader, 9 unit tests, supports `BITPIX in {8, 16, 32, -32, -64}` + BZERO/BSCALE + BE→host swap |
| 8.2 | `330b4b3` | `Image.WarpRegionAsync` (sub-rectangle inverse-bilinear warp) + strip-pipelined `TilePipelinedStrategy.RunAsync` |
| selector | `da67544` | Physical-RAM hard gate + free-RAM soft penalty + `FreeRamBytes` probe field + 75% safety default |
| 8.2 perf | `7415671` | Strong+weak cached debayered frames inside TilePipelined → **~10× speedup** on Liberty 120s (10.9 min → 1.6 min) |
| log polish | `7dcc873` | `(raw-sourced, N=...)` label for strategies that don't use `WarpedFrames` |
| refactor | `40fce57` | `FrameCache` extracted as shared helper |
| 8.3 bench | `7ece80b` | BDN `PartialFitsReaderBenchmarks` vs FITS.Lib: **36× faster on tile reads** (0.40 ms vs 14.28 ms), 6000× lower allocation |
| cache wire | `e17d585` | `StreamingFrameReader.SetCachedImage` + FrameCache wired into FootprintStaged + Float16Staged |
| 8.4 | `8d16b3d` | Spill-to-disk in FootprintStaged + Float16Staged + IProgress wiring + cost-model recalibration (LoadAndCalibrateAllFrames + stack ns/px 8→40) + SVBony alias fix + Parallel.For star detection + MedianFast |
| 8.5 | _staged_ | Producer double-work elimination: pass A's `calibrated` image cached in `FrameCache`, pass B's `WarpedFramesProducer` skips Load+Calibrate on hits (debayer stays per-pass: VNG vs AHD) |
| 8.x | `2faacab` | SIMD byte-swap in `PartialFitsReader`: Vector128.Shuffle prologue + scalar tail for BITPIX 16/32/-32 |
| promotion | _staged_ | `PartialFitsReader` promoted to FITS.Lib 4.6.0 under `nom.tam.fits.IO`; TianWen.Lib.IO copy deleted, two callsite `using`s updated |

### Phase 8.3 benchmark (numbers worth remembering)

Host: win-arm64, .NET 10, synthetic 3008² BITPIX=16 fixture.

| Read | FITS.Lib | PartialFitsReader | Ratio |
|---|---|---|---|
| Full 3008² | 13.0 ms / 55 MB alloc | 22.3 ms / 9 KB alloc | mmap 1.72× slower CPU, **6000× less alloc** |
| **Tile 256×256** | 14.3 ms / 55 MB alloc | **0.40 ms** / 9 KB alloc | mmap **36×** faster |

FITS.Lib has no sub-rectangle API, so a 256² read still allocates the full 36 MB
plane. PartialFitsReader's tile read is what TilePipelined actually drives.

### Open follow-ups (Phase 8.x)

Tracked by #900.

- **Producer double-work elimination** -- on the 2026-05-17 SoL 60s run,
  predicted 772 s for Float16Staged-with-spill but actual was 1497 s (1.94x
  over) under concurrent CPU load. Diagnosis: the test's WarpedFramesProducer
  re-runs Load + Calibrate + Debayer + FindStars + Warp per frame when
  iterated by the strategy, even though registration already did this work
  seconds earlier. Per-stage measured (242 frames): Debayer 786 s,
  FindStars 110 s, Load 106 s, Warp 107 s, Calibrate 78 s; StreamingIntegrator
  pass-2 (sigma-clip+combine) ~309 s. Mitigations landed (2026-05-17):
  - Added `CpuNsPerLoadCalibratePixel = 50` and `LoadAndCalibrateAllFrames`
    helper; wired into every strategy's eta (was missing entirely).
  - Bumped `CpuNsPerStackPixelPerFrame` from 8 to 40 (calibrated from the
    309 s pass-2 / 7.53G canvas-pixels = 41 ns/px).
  - Debayer + warp constants left alone: today's data was contention-biased
    so the 6x debayer overshoot is mostly user-load + AHD, not a model bug.
    Re-measure on a clean run before adjusting.

  Architectural fix landed (2026-05-17): pass A's match loop now stashes
  every successful frame's post-`Calibrator.Apply` image in a `FrameCache`
  (sized by `DecideCacheCap` against currently-free RAM). Pass B's
  `WarpedFramesProducer` checks the cache before re-loading; on a hit it
  skips Load + Calibrate entirely. The debayer hop stays per-pass because
  pass A uses VNG (centroid accuracy) and pass B uses AHD (color fidelity)
  -- swapping them breaks SPCC, confirmed empirically. Strong cap fills
  first; remaining frames land as weak refs that may survive a bonus hit.
  Expected savings on a 244-frame SoL run with ~6 GB free: ~80 strong-hit
  frames * 1.5 s/frame (Load+Calibrate) = ~120 s minimum, more if weak
  refs survive. Hit rate is logged after pass B as
  `[cache] calibrated-frame cache: H/T hits (P%, strongCap=N)`.

  FindStars is single-work (only pass A) and Warp is single-work
  (only pass B), so no further sharing is possible across passes without
  pre-computing the canvas BB before pass A (would require two full
  scans of the source set just to get transforms). Defer.

- **Spill-to-disk staging (Phase 8.4 candidate)** -- extend `FootprintStaged`
  and `Float16Staged` so frames that fit in `FrameCache.StrongCap` skip the
  disk write entirely. Today both strategies write all N frames regardless of
  how many will live in RAM the whole time; the FrameCache wire-up (e17d585)
  only accelerates the *read* side. With spill semantics, disk usage scales
  with overflow instead of total: roomy 64GB host -> 0 disk, 16GB SoL host
  with 244 frames @ 108MB -> ~11GB float16 (vs 13GB today). Sketch:
  - RunAsync loop: `if (index < cache.StrongCap)` register a `CacheBackedReader`
    that returns the warped Image straight from cache; else stage to disk +
    `StreamingFrameReader` as today.
  - Reader uniformity: both branches implement the same `IFrameReader` (or
    just the existing reader contract with an "in-cache" sentinel path) so
    `StreamingIntegrator` doesn't branch.
  - Cost-model: `diskBytes = max(0, N - strongCap) * bytesPerFrameFormat`.
    The selector will already prefer the spill variant on roomy hosts because
    the disk-IO cost line drops to zero; on tight hosts it degrades to today's
    full-stage behaviour. No new strategy kinds needed -- just edit the two
    existing classes.
  - Open question on precision: float-only (float32 via `FootprintStaged`,
    float16 via `Float16Staged`). Scaled int16 was discussed and dropped
    (per-frame `(offset, scale)` header bookkeeping not worth the small
    precision gain over float16). Float32 spilled bytes ~12B/px, float16
    ~6B/px; the selector picks between them on disk budget + fidelity policy.
  - Risk: if `FrameCache.DecideCacheCap` ever shrinks mid-run (GC reclaim,
    other RSS pressure), the strong-ref guarantee breaks and a CacheBackedReader
    would have nothing to read. Mitigation: pin the strong-cap frames in a
    `_strong[]` array that survives until RunAsync's `finally`. The cache
    already does this -- just need to ensure the spilled-tier reader path
    doesn't drop the strong reference prematurely.
- **Sub-region debayer + per-tile warp helpers** (originally planned as Phase 8.2):
  the current TilePipelined still does a full-canvas debayer per frame, then a
  per-strip `WarpRegionAsync`. Adding true sub-region debayer (with halo-aware
  AHD/VNG) would let the strategy decode only the raw bytes the current strip's
  inverse-transform footprint covers. With `PartialFitsReader` (Phase 8.1) the
  raw read is already region-bounded; the bottleneck moves to "full debayer per
  frame." Estimated ~300-500 LOC for halo-aware sub-region BilinearMono/VNG/AHD.
  Low priority: the cached debayered path already covers the common roomy-host
  case end-to-end.
- **SIMD byte-swap in `PartialFitsReader`**: full-read scalar loop costs ~3×
  FITS.Lib's bulk-swap path. `Vector<uint>` + `BinaryPrimitives.ReverseEndianness`
  closes the gap. Low priority: production hot path never does full reads
  through `PartialFitsReader` (it does sub-tile reads where the gap is moot).
- **summary.md entry** for stacking.md (untracked today).
- ~~**Promote `PartialFitsReader` to FITS.Lib**~~ -- DONE (FITS.Lib 4.6.0,
  namespace `nom.tam.fits.IO`, net10.0-only target).
- ~~**SIMD byte-swap in `PartialFitsReader`**~~ -- DONE (Vector128.Shuffle
  prologue + scalar tail for BITPIX 16/32/-32; ~4x decode-CPU speedup,
  end-to-end masked by memory bandwidth on the full-frame bench).

### What did NOT happen (deferred from the original plan)

- **Phase 13 CLI `tianwen stack` orchestrator**, not started. The
  `StackingEndToEndManualTest` (1457 LOC) is the orchestrator in flight today;
  it doubles as the CLI sketch. Promotion to a `tianwen.Cli` command is a
  separate task.
- **Phase 14 `LiveStacker` engine**: `LiveAccumulatorStrategy` is the
  selector-level placeholder (Welford lifecycle), but the session-side wiring
  (Phase 15) hasn't started.
- **Phase 10 `MemoryMappedFitsSink`** for tier-3 mosaic outputs, not started.
  Tier-3 isn't a live user need yet; `ChunkedTwoPass` covers the in-between case
  where N×canvas exceeds RAM but a chunk fits.

### Where to look in the codebase (cold-start guide)

```
src/TianWen.Lib/Imaging/Calibration/
├── IntegrationProbe.cs          # Probe + ResourceBudget + IntegrationCostModel + DiskKind + StrategyFit
├── IIntegrationStrategy.cs      # Interface + IntegrationStrategyKind enum
├── IntegrationStrategySelector.cs  # Two-phase picker + memory-pressure soft penalty
├── IntegrationJob.cs            # The v2 job record (RawLightSources, Calibrator, ...)
├── FrameCache.cs                # Two-tier strong+weak cache, DecideCacheCap heuristic
├── InRamAllFramesStrategy.cs
├── TilePipelinedStrategy.cs     # 2-pass strip-pipelined; uses FrameCache directly
├── StagedStrategy.cs            # One staged strategy, two stagers: float32 footprint-trimmed and float16 full canvas; what the memory takes stays there
├── ChunkedTwoPassStrategy.cs    # RAM-only chunked partial sums; no cache surface
├── LiveAccumulatorStrategy.cs   # Welford online (selector-level only today)
├── StreamingFrameStaging.cs     # StreamingFrameReader (a frame in its file or in memory, the same rows from both), staging writers
├── StreamingIntegrator.cs       # Chunk reader/reject/combine for staged strategies
├── Integrator.cs                # In-memory integrator used by InRam + per-strip in TilePipelined
├── Normalizer.cs                # Per-channel min/median stats + Normalizer.Apply
└── Calibrator.cs                # bias/dark/flat application; Apply + ApplyTile (Span-based)

../FITS.Lib/CSharpFITS/IO/
└── PartialFitsReader.cs         # mmap'd FITS sub-rectangle reader (was Phase 8.1
                                 # in TianWen.Lib.IO; promoted to FITS.Lib 4.6.0,
                                 # namespace nom.tam.fits.IO; net10.0-only)

src/TianWen.Lib/Imaging/
└── Image.Transform.cs           # WarpToReferenceGridAsync + WarpRegionAsync (Phase 8.2a)
```

Tests: `src/TianWen.Lib.Tests/`; `IntegrationStrategySelectorTests`,
`TilePipelinedStrategyTests`, `WarpRegionAsyncTests`, `PartialFitsReaderTests`,
plus the master `StackingEndToEndManualTest` for real-dataset validation
(skipped when `C:\temp\stack\` is absent so CI stays green).

Benchmarks: `src/TianWen.UI.Benchmarks/PartialFitsReaderBenchmarks.cs`
(synthetic int16 FITS fixture written at `[GlobalSetup]`).

### P. The frame gate judges the guiding of each light's own exposure

Done for #450. `FrameQualityFilter.Filter` takes each light's `ImageMeta.Guiding` (already parsed with the frame, no second
header read) and draws a guiding line beside its HFD, ellipticity and star lines: median plus sigma times the MAD (at least a tenth, section R), under the
same keep floor, with `FrameRejectReason.GuidingTooPoor` as its own flag. The line is on `GUIDEPK` when at least four lights
state a peak, else on `GUIDERMS`, one choice per session so every light is judged on the same quantity;
`FrameGateLimits.GuidingAbove` carries it (NaN when not drawn) and `GuidingIsPeak` says which. A light with no guiding cards is
unknown: it takes no part in the line and is never rejected for guiding. A light whose `GUIDEN` is under
`FrameQualityFilter.MinGuideSamples` is not judged either. The stack's reject log names the guiding value (peak or RMS, and its
sample count) and the line. `SessionFrameAnalyzer.ApplyGate` passes the guiding too. Tests: `GuidingGateTests`.

### Q. A few photos of a colour camera are drizzled too

Done for #2787 (2027-01-01). Until then a colour stack was drizzled from 60 photos on, and fewer were turned into pictures by AHD one by one. An interpolation
gives a small star other shares of red and blue than its photosites hold (AHD up to half as much again, VNG a quarter too little) and leaves a nebula's as they are, so the balance that is measured from the stars came out
wrong. The same night of Eta Carinae, 60 s photos of an ASI533MC Pro through a 3 nm filter, green as 1:

| Photos | Drizzled: red, blue | Demosaiced: red, blue |
|---|---|---|
| 33 | 0.532, 1.050 | 0.423, 0.947 |
| 18 | 0.532, 1.051 | 0.420, 0.953 |
| 12 | 0.527, 1.054 | 0.419, 0.954 |
| 8 or 9 | 0.530, 1.053 | 0.420, 0.952 |
| 6 | 0.528, 1.059 | 0.417, 0.949 |

No drizzled one had a pixel without data. Against a drizzle of 18 other photos of the night, the scatter of its stars' brightness in percent, for the brightest, the middle and the faintest third:

| Photos | Red drizzled | Red demosaiced | Blue drizzled | Blue demosaiced |
|---|---|---|---|---|
| 12 | 3.4, 8.0, 15.7 | 21.7, 17.4, 16.9 | 10.0, 12.3, 18.8 | 12.2, 13.8, 19.2 |
| 9 | 5.5, 12.2, 22.3 | 22.4, 18.7, 21.2 | 16.0, 19.3, 28.6 | 14.8, 17.6, 25.2 |
| 6 | 6.4, 13.7, 24.4 | 22.4, 18.4, 21.9 | 17.7, 22.7, 33.5 | 14.6, 18.4, 27.0 |

Green's scatter is a quarter to a half less in a drizzle for the brightest and a tenth to none less for the faintest with 6 and 9 photos. An empty sky has about 20 % more grain in red and 13 to 19 % more in blue, since nothing is averaged
from neighbours any more.

**What it took.**
- **Fewer photos** (`DrizzleStrategy.AutoSelectMinFrameCount`, 60 to 5; under 5 nothing finds an outlier).
- **Every cell's light put back to its middle** (`DrizzlePlaces`; `docs/architecture/stacking-render-pipeline.md`, "A cell shows how bright it is at its middle"). With few photos it comes from a third of a pixel beside it, each
  cell's from another side, and the edges of stars had pixels of other colours. Two sums more for each cell say where its light comes from, and the slope there brings it back: a drawn star's red is off by 1.2 % of its peak and
  no longer by 2.8, where the held MHC demosaic is off by 1.8. Every drizzled stack has it, large ones too, where it does less.
- **No grid of dots in the dark places beside a nebula's core** (`LocalSky`; the same document, "Both greens of a block are read, or neither" and "And the top of something steep is not read"). The 31 photos of the Orion Nebula of
  2022-12-03 had two left after they went in at one contrast: a green one, for one green of a block had its own sky and the other a guess, and a red one, for the burnt-out middle of the core was taken for sky and the blocks beside it
  took that over. On the night's own photos the typical pixel of the dark hole beside the core goes from 19 noises of grid in red and 13 in green to 3.
- **No star where a drop of dew dried before the nebula** (`SensorDroplets`; the same document, "Where nobody can tell, the place goes too").
- **Two questions whether the photos feed every cell** (`DrizzleCoverage`; the same document, "A colour camera's lights are drizzled where hardly a cell would hang on one photosite" and "How far beside the middle that light may
  come from"). How many cells would hang on one photosite: a drawn drizzle whose worst cells got 0.1 to 0.25 of a photosite's light still gave a star's red to 1.6 %, and a grain that
  differed between the four cells of the mosaic by a factor of 1.2 at most. And how far beside its middle a cell's red and blue would come from: over 0.35 px the edges of stars get single pixels of other colours although each
  cell is put back; before they were it was a quarter of a pixel.
  Of the archive's 68 nights of 5 registered photos and more from a colour camera (where each photo lies is in the October 2026 bake's log; no photo was opened for this) 65 are drizzled, the first three of these are not, and
  the other four are since the limit went from 0.25 to 0.35:

  | Night | Photos | Light from beside the middle, px | Cells that hang on one photosite |
  |---|---|---|---|
  | Lagoon and Trifid 2023-08-09, Uranus-C | 19 | 0.44 | 6 % |
  | Prawn 2022-05-29 | 50 | 0.41 | none |
  | Lobster 2022-05-29 | 20 | 0.40 | 61 % |
  | Rim 2022-05-24 | 100 | 0.32 | none |
  | Seagull 2022-02-05 | 15 | 0.32 | none |
  | Carina, wide, 2025-03-19, the group of 71 | 71 | 0.31 | none |
  | 12P/Pons-Brooks 2024-06-23 | 20 | 0.28 | none |

  The question before, at most 40 % of the photos in one place, let the Rim pass, whose 100 photos lie in a few places, and kept Orion and others out that feed every cell well.
- **One contrast for all photos** (`SharedContrast`; the same document, "Every light goes into a drizzle at the contrast that its stars show"). The first drizzle of Orion's 31 photos of 2022-12-03 had a grid of dots in the
  nebula's core: each photo was scaled by its sky, which fell by a fifth over the night while the stars stayed as bright, and neighbouring cells are fed by different photos. It concerned large stacks as well.
- **Another demosaic for the rest** (`StackingOptions.DefaultDebayer`): MHC, each value held between its neighbours, in place of AHD, which levels red and blue against green by the sky and smooths the differences between the
  colours. Three nights stacked three ways, none with a pixel without data; the last two columns say how much of the differences between the bright stars' colours is left, red and blue, the drizzle being 100:

  | Night | Drizzled: red, blue | AHD | Held MHC | Left by AHD | Left by held MHC |
  |---|---|---|---|---|---|
  | Eta Carinae, 33 photos, 3 nm | 0.532, 1.050 | 0.423, 0.947 | 0.632, 1.097 | 54, 33 | 107, 122 |
  | Orion 2022-12-03, 31 photos | 0.652, 1.425 | 0.664, 1.205 | 0.690, 1.499 | 76, 37 | 91, 106 |
  | Lobster 2022-05-29, 21 photos, no dark | 0.788, 1.576 | 0.685, 1.227 | 0.815, 1.651 | 38, 20 | 105, 109 |

  Its balance is not the drizzle's either, 3 to 19 % off in red and 4 to 5 in blue, for the hold cuts the peak of a narrow red star; AHD's was up to 20 and 22 % off. Levelling the colours by the stars before it, as AHD does by the sky, changed nothing in a drawn scene.
  AHD leaves black and red pixels round the Lobster's bright stars, a drizzle single coloured cells (that night has no dark). The bake's own demosaic, VNG, is as it was.
- **An outlier test for few samples** (`DrizzleClip.WithNeighbours`; the same document, "Drizzle rejects per DEPOSITED SAMPLE"). Drawn stacks of the noise, the stars and the cosmic rays of that camera, a trail 2.5 px wide in one
  photo and 100 times as high as its noise, and what is left of it, in the stack's own noise. The demosaiced stack is judged by the linear fit clip that so few photos get:

| Photos | Drizzled, at the most from its middle to 7 px beside it | Demosaiced, in its middle |
|---|---|---|
| 5 | 0.2 (28 if nothing is judged) | all of it |
| 8 | 0.1 | all of it, 36 |
| 9 | | nearly all of it, 35 |
| 10 | | 0.0 |
| 12 | 0.1 | 0.0 |

  Of a trail that burnt the sensor out a drizzle keeps 0.2 at the most with 5, 8, 12 and 29 photos. These are means along the trail. A single cell on its flank can still
  stand out, where a sample was raised by hardly less than the test allows: 1 of 5,183 in the stacks of 5 to 29 photos that the tests draw, by 5.3 noises.

**What it costs.** To judge by the others, each photo is added up once more by itself and taken off the sums of all: 13.6 ms for a photo of a megapixel instead of 6.1 (24 photos, a laptop with 12 threads). That is 0.8 s for 12
photos of 9 megapixels, and four planes a colour more in memory.

**What was tried on the way and left something.** Leaving out only the judged sample: 7.7 noises of a trail in one of 5 photos stayed. Leaving its photo out of the sums and not out of the slope: two lines along the trail, 1.7 noises high with 5 photos,
and over a hundred where the trail had burnt the sensor out. Plain differences of sums in single precision: a quarter of a burnt-out trail's samples stayed over a quiet sky (`DrizzleClip.OthersSquares`).

**Left as it is.** From 30 photos on a cell is judged alone, by a slope that holds the judged sample: a burnt-out trail leaves lines of some 3 noises 1 to 3 px from its middle in a stack of 33, an ordinary satellite 0.2. The card's programs hold that
rule, so changing it is a change to both.

### R. A light is left out for being worse, not for being the least good of many alike

Done 2027-01-02. The gate (sections O and P) draws each line three spreads off the session's middle light, so the steadier a night was, the nearer the line lay. Of nine photos of Eta Carinae that were all alike it left out
the one with the sharpest and the most stars, for they were 0.4 % longer than usual. In the dataset of October (101 sessions that nothing is kept from, 8,628 lights that registered) the gate left out 325, 120 of them
for missing stars. The other 205, held against the middle light of those that were used:

| left out for | lights | least | half of them under | a tenth of them over |
|---|---|---|---|---|
| wide stars alone | 81 | 0.6 % wider | 4.5 % | 13.7 % |
| long stars alone | 97 | 0.4 % longer | 2.3 % | 5.6 % |
| both | 27 | 2.2 % wider | 11.2 % | 13.8 % |

That threw light away for nothing one could see: ten in a hundred lights whose stars are a tenth wider make a stack's stars a hundredth wider, and its noise a twentieth less. So the spread of a width, of a length and of a
guiding error counts as at least a thirtieth of its middle value (`FrameQualityFilter.LeastSpread`). At the default cut of 3 a light goes from a tenth worse on, and a finer cut is still finer. The length is that of the
stars for their width, which the ellipticity says steeply near round ones: 0.45 is 1.12 times as long as wide, and a tenth longer is 0.58. 169 of the 205 come back. The session that
gains most for its size is 12P of 2024-06-23, 7 of its 29 lights, and the one that gains the most lights the Lagoon and Trifid of 2023-08-03, 25 of 237.

**A count of stars is not forgiven that.** On a steady night 4 in 100 stars are not missing by chance, something lies before them. On the night of the Helix Nebula with a power line across its first six lights a line 4 % under
the usual count told all six from the rest (by a stand-in for the count, [stacking-obstruction-detection.md](stacking-obstruction-detection.md)), and such lights leave a darker stripe in the stack. A count does not always say
it, though: on the 14 covered lights of the M42 of 2022-12-03 it is higher than on the others, and their sky's level is what leaves them out. The faintest stars come and go by the noise alone, so the spread of a count is at least
0.3 of its square root (`LeastSpreadOfACount`). That is for small counts, where a light went for 42 stars instead of 43.

**A panel of a mosaic is judged by its own night.** Its lights are held against the others of their panel, but how far off is usual was read off all panels together, since five lights cannot say it. So a panel of a restless night
was judged by the calm of another. Of a mosaic of two nights of the archive, 64 lights of the Orion Nebula and 63 of the Horsehead, 22 of Orion's went: its stars grew a tenth wider and a third fewer from the night's first
hour to its last, and the Horsehead's lights were alike to a hundredth. With the least spreads above it were still 8, all for their count of stars. Stacked by itself Orion loses none. Now the panel's own lights say how far
off is usual, and all panels together beside them, which count for as much as twenty of its own (`AllPanelsCountFor`). Neither of the two panels loses a light so, and a handful of lights is still judged by what the
others say. Good lights left out in made-up mosaics, of a panel whose lights vary by a tenth beside one of 60 that vary by a fiftieth:

| lights in the restless panel | all panels said it | now | stacked by itself |
|---|---|---|---|
| 60 | 24 % | 1 % | 1 % |
| 20 | 35 % | 3 % | 1 % |
| 8 | 40 % | 5 % | 3 % |
| 5 | 43 % | 13 % | 6 % |

**Of a mosaic each least spread is that of the panel's own numbers.** A panel's values are held against the middle of all panels, and the least of a length and of a count do not grow in proportion to them. So each is
worked out from the panel's own middle value. Taken from the middle of all, a panel of 43 stars beside one of 4100 lost a light for 42, and of two panels of different ellipticity one lost a light whose stars were a
twentieth longer.

The bad lights are found as before: in 60 made-up mosaics of seven panels with five lights, all 60 that went soft and all 60 behind a cloud, and 8 of the 1,980 good ones go where it were 17. The stack's log names each panel's
lines in that panel's own numbers.

What the cap spares is chosen by how far off a light is, in parts of what its line allows, where it was in spreads: on a night of even widths a light an eighth too wide no longer goes before one that has lost half its stars.

Tests: `FrameQualityFilterTests`, `GuidingGateTests`.
