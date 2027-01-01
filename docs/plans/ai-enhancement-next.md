# PLAN: AI enhancement, next steps after first real-world validation

> Status: **NOT STARTED, but for section 4** (dust lanes made darker, built
> 2027-01-01). Captures the work surfaced by the first
> end-to-end runs against real masters on branch `ai-enhancement`. Companion
> to [`ai-enhancement.md`](ai-enhancement.md) (Phases 0-6 shipped
> there + see "Shipped since the original plan" below).

## Goal

Four buckets of follow-on work, the first three in order of immediate user-visible value:

1. **Frank-parity Star Stretch port** -- match the three-step pipeline
   inside `pixinsight-updates/src/scripts/star_stretch_v2.1.js` so a TianWen
   user can reproduce what PixInsight users do with Frank's script.
2. **Per-plate stretch control ("B")** -- different stretch functions /
   parameters for the stars-only plate vs the starless plate, applied
   between split and recombine. Aesthetic control + missing knob for
   star-friendly final-output rendering.
3. **Remaining work from the original plan** -- denoise enhancer,
   classical fallbacks, EnhancementWorkflow + `tianwen image enhance`,
   `tianwen stack --enhance`, runtime model self-bootstrap, NPU INT8 quant.
   Cross-referenced below.
4. **Dust lanes made darker** -- the counterpart of PixInsight's
   `DarkStructureEnhance`, by a way of our own. Built, as a step and as a
   dial in the viewer (section 4).

## Shipped since the original plan

Branch `ai-enhancement` carries quality + perf wins that landed after
Phases 0-6 of the original plan and aren't in `summary.md` yet:

| Commit | Topic |
|---|---|
| `937555a` | NAFNet 16-px chunk padding + `ArrayPoolHelper` for input tensors (fixes broadcast error on real-world image sizes, cuts ~200 MB GC churn) |
| `2b67a6f` | `tianwen image render` verb + `--png` flag on sharpen/remove-stars (PNG goes through the same `MasterPreviewRenderer` as the stack output) |
| `be5bbcf` | `Image.SubtractiveChromaticNoise` + `Image.Lerp` (via `TensorPrimitives.Lerp`); `SharpenRequest.{StarsScnrMode, StellarBlend, DeconvBlend}` |
| `a4ba20e` | win-arm64 switched from QNN -> DirectML (Adreno GPU); 2.4x speedup on the Skull master (6m42s -> 2m45s) |
| `a9ca142` | Auto-detect pre-stretched input in `ChunkedNafnetRunner` (skips MtfStretch round-trip when median(ch0 - min) >= 0.125) |

## 1. Frank-parity Star Stretch

Reference: `pixinsight-updates/SetiAstroScripts*.zip` ->
`src/scripts/star_stretch_v2.1.js`. The script's `applyPixelMath` +
`applyColorSaturation` + `applySCNR` are run in sequence on the stars-only
plate (the user has already split stars in PixInsight). Three primitives;
we have two:

### 1.1 MTF stretch with `amount` slider (have it)

```javascript
P.expression = "((3^amount)*$T) / ((3^amount - 1)*$T + 1)"
```

Algebraically equivalent to PixInsight STF / `Image.MidtonesTransferFunction`
with `target_median = 1 / (3^amount + 1)`:

| amount | target_median |
|---|---|
| 0 | 0.5 (identity) |
| 1 | 0.25 (current default) |
| 2 | 0.1 |
| 3 | ~0.036 |

We have `Image.MtfStretch(targetMedian, ...)`. Optionally expose an
`amount`-front-end (`MtfStretch(byAmount: 1.5)`) for callers thinking in
Frank's UI terms. Trivial.

### 1.2 `ColorSaturation` -- HSV-space saturation with Akima spline curve (port target)

```javascript
P = new ColorSaturation;
P.HS = saturationLevel;            // 1D curve over hue
P.HSt = ColorSaturation.prototype.AkimaSubsplines;
P.hueShift = 0.000;
```

What it does (PixInsight docs): per pixel, convert RGB -> HSV, look up a
saturation multiplier from the H -> S curve (interpolated by Akima
subsplines), multiply S, convert back. The curve lets callers boost some
hues more than others (e.g. push reds in stars without saturating greens).

What we need:

- `Image.AdjustSaturation(IReadOnlyList<(float Hue, float Saturation)> curve)`
  per-pixel HSV math. ~50 LOC.
- `AkimaSpline` (1D) interpolator. Either use the existing
  `FritschCarlsonSpline` (see CLAUDE.md "Stretch Pipeline") which is
  similar (monotonic cubic Hermite) and probably acceptable, or port the
  Akima variant from scratch (~80 LOC; the algorithm is well-documented).
  Start with FritschCarlsonSpline-as-substitute since we already have it;
  port Akima later only if visual diffs appear vs PixInsight.
- A `StarsColorSaturation` field on `SharpenRequest` (similar shape to
  `StarsScnrMode`): if non-null, runs between sharpen and SCNR on the
  stars-only plate, NEVER on the starless plate.

Total: ~150-200 LOC + tests + per-pixel HSV-RGB primitives if not already
in `Image.Arithmetic.cs` (probably need to add them).

### 1.3 SCNR Green AverageNeutral with `preserveLightness=true` (have it, missing one flag)

Tracked by #826.

```javascript
P = new SCNR;
P.amount = 1.00;
P.protectionMethod = SCNR.prototype.AverageNeutral;
P.colorToRemove = SCNR.prototype.Green;
P.preserveLightness = true;        // <-- this
```

We have `ScnrMode.Average` + amount. **Missing**: the
`preserveLightness=true` mode. PixInsight's lightness-preserving SCNR
adjusts R/B alongside G so the overall pixel lightness (L from HSL or
CIELAB L*) stays constant. Without it, neutralising green also dims the
star; with it, the star keeps its overall brightness and only the hue
shifts.

Concretely: after `Gnew = G - amount * max(0, G - m)`, scale `(R, G, B)`
by `(L_before / L_after)` per pixel. ~30 LOC addition to
`Image.SubtractiveChromaticNoise` + new bool param.

### 1.4 Composite: `StarStretch` workflow command

Tracked by #826.

Once 1.2 + 1.3 land, the Frank-parity flow is a tiny orchestration:

```csharp
public sealed record StarStretchOptions(
    double MtfAmount = 1.0,                // 0..8, default 1.0 (target=0.25)
    HueSaturationCurve? Saturation = null, // null = skip
    ScnrMode ScnrMode = ScnrMode.Average,
    bool ScnrPreserveLightness = true,
    float ScnrAmount = 1.0f);
```

Applied to the stars-only plate (any of `StarsOnly`, `SharpenedStars`, or
a user-supplied star plate). Lives in `TianWen.Lib/Imaging/Enhancement/`,
no AI dep. CLI surface: a `tianwen image starstretch <input> [options]`
verb -- or just exposed via `SharpenRequest`.

## 2. Per-plate stretch ("B")

Tracked by #827.

Today the orchestrator returns `Starless`, `StarsOnly`, `SharpenedStars`,
`DeconvolvedStarless` as separate `Image` instances (all in linear units)
and recombines via additive or screen. There's no per-plate stretching
between the AI passes and the recombine.

### 2.1 Why we want it

- **Stars** typically benefit from an aggressive MTF (amount=1-3) +
  saturation + SCNR.
- **Nebula** typically benefits from a gentler MTF (amount=0.5-1.0) and
  zero SCNR.
- PixInsight workflow: stretch the two plates *separately* with different
  curves, then composite.

### 2.2 Two implementation options

| Option | Where | Lifetime impact on output |
|---|---|---|
| **A. Inside `SharpenPipeline`** -- per-plate stretch fields on `SharpenRequest`; recombine sums *stretched* plates. | `TianWen.Lib/Imaging/Enhancement/SharpenPipeline.cs` | Output FITS is in *display* units (not linear). Caller renders without further stretching. |
| **B. As a separate orchestrator step** -- `SharpenPipeline` keeps its linear-output contract; a new `PlateStretchStep` runs after `ProcessAsync` returns. | `EnhancementWorkflow` runner (see Section 3) | Output still linear from `SharpenPipeline`; the workflow runner does the per-plate stretching before write-out. |

B is cleaner and aligns with the SAS Pro "pipeline-as-list-of-commands"
shape we wanted to adopt anyway. **Decision: B**.

### 2.3 The `StretchTransform` abstraction

Generic over stretch method so both per-plate and final display can pick
freely:

```csharp
public abstract class StretchTransform
{
    public abstract Image Apply(Image input);
    public abstract Image Inverse(Image stretched);
}

public sealed class MtfStretchTransform(double targetMedian) : StretchTransform;        // wraps Image.MtfStretch
public sealed class AsinhStretchTransform(float stretchFactor) : StretchTransform;      // ~80 LOC; PI-built-in port
public sealed class GammaStretchTransform(float gamma) : StretchTransform;              // ~30 LOC trivial
public sealed class GhsStretchTransform(GhsParameters p) : StretchTransform;            // ~250 LOC ported from SAS Pro ghs_dialog_pro.py
```

Asinh is **PixInsight's built-in `ArcsinhStretch`** (not a Frank script)
-- worth adding because the PI community expects it for star-friendly
display stretching. GHS is the modern PI choice for nebulae (Cranfield).
Both invertible; safe to apply + reverse.

### 2.4 Where StretchTransform plugs in

1. **Per-plate stretch step in the `EnhancementWorkflow`**: `Sharpen` ->
   `PlateStretch(stars=<transform>, starless=<transform>)` ->
   `Recombine`.
2. **Display-side stretch in `MasterPreviewRenderer`**: today it's
   hard-coded to MTF via `StretchUniforms`; refactor to accept a
   `StretchTransform` parameter (default = current MTF behaviour) so the
   `image render` verb can take `--stretch asinh|mtf|ghs`.

## 3. Other deferred items (cross-refs)

Existing `ai-enhancement.md` Section "Phasing" lists Phases 7-10
already; restating the priority order with current state:

| Item | Status | Reference |
|---|---|---|
| `IDenoiseEnhancer` (`deep_denoise_*_AI4.onnx` wrapper) | NOT STARTED -- highest-impact missing AI piece. Slots after deconv on the *starless* branch (preserves star plate). Resolves the "deconv amplifies noise" speckle observed on first real runs. | Original Phase 8 (was "denoise") |
| `EnhancementWorkflow` + `IEnhancementCommand` + `tianwen image enhance` + `tianwen stack --enhance` | NOT STARTED -- task #21 in current session. SAS Pro pipeline-as-list-of-(command, options) shape. | Original Phase 7 |
| Runtime self-bootstrap of model files (in-app first-launch download + `tianwen models fetch` sub-command) | NOT STARTED. Critical for shipped binaries. | Original Phase 7 / TODO "Deployment" |
| Classical (non-AI) fallbacks (`AddTianWenClassicalEnhancers`) | NOT STARTED. Lucy-Richardson deconv, unsharp-mask, bilateral/NLM denoise. No fallback for star removal. | Original Phase 9 / TODO |
| `IUpscaleEnhancer` (`superres_{2,3,4}x.onnx`) | Dropped 2026-09-26: the model is SETI Astro's, whose licence allows it only inside SASpro (closed as #504). | TODO "image upscale" |
| `IWalkingNoiseEnhancer` (`deep_denoise_*_AI4_1w.onnx`) | Dropped 2026-09-26: the model is SETI Astro's, whose licence allows it only inside SASpro (closed as #503). | TODO "image denoise-walking" |
| `ITrailRemover` (`satelliteRemovalAI4.onnx`) | Dropped 2026-09-26: the model is SETI Astro's, whose licence allows it only inside SASpro (closed as #505). | TODO "image remove-trails" |
| `IAberrationCorrector` (`riccardoalberghi/abberation_models`) | NOT STARTED. Separate model repo; needs its own fetcher branch. | TODO "image correct-aberration" |
| Hexagon NPU INT8 quant (win-arm64) | NOT STARTED. Current DirectML-on-Adreno gives the GPU win for FP32. INT8 quant moves matmuls to the NPU. Swap `Microsoft.ML.OnnxRuntime.DirectML` -> `Microsoft.ML.OnnxRuntime.QNN` when ready. | Original Phase 10 / TODO |
| Per-chunk SEP-based PSF re-measurement | NOT STARTED. Current `HfdPsfEstimator` returns a whole-image scalar. | Original PLAN "Open questions" |
| GUI menu entry for `SharpenPipeline` | NOT STARTED. | TODO |

## 4. Dust lanes made darker (#527)

**Built** (2027-01-01): the step, `image darken-dust` and *Darken dust lanes* in the workbench (`DarkenDustOperation`, `Image.DarkenDust`, `DustLanes`,
`GreyMorphology`), and the control in the viewer, the dial *Dust lanes* under Tone (ADR-6).

PixInsight's `DarkStructureEnhance` holds a picture against a smoothed copy of itself and darkens what lies below that copy. The Siril script after it, which the
owner sent on 2026-12-31 (`JR_DarkStructureEnhance.py`), does the same with a wavelet's large layers. Nothing of either is used here (the one has no stated terms,
the other is GPL-3.0), and the way is another one.

### ADR-1: a dark structure has light on all sides

Beside a bright nebula the smoothed copy is bright too. Plain sky there lies below it, counts as dark, and the nebula gets a black rim. Here the picture is *filled up*
instead (`GreyMorphology.Close`): each place takes the least, over all discs of a size that hold it, of the brightest value in the disc. A lane with light on both
sides fills up to that light. Sky beside a nebula has light on one side only, some disc holds it and not the nebula, and it stays as it is.

Beyond the picture, and where a stack has no data, there is no light: a strip of sky along the edge is open to that side. A lane that runs out of the picture is
filled up to the edge.

### ADR-2: the depth is a ratio, the mean over five sizes

A place's depth is its light over the light it is filled up to, as a logarithm. The strength multiplies it: at 1 a lane at 70 % of the light beside it comes down to
about half. Five discs are asked, from `widest` (a sixth of the picture's shorter side) down to a quarter of it, and the depth is the mean of what they say. Dust up
to a quarter of `widest` counts in all five and so in full. Wider dust counts the less the wider it is. Where a disc ends within a dark place, a fifth of its depth ends
there, and no edge is seen. With three discs there was one.

The strength is 1 unless asked otherwise. The owner saw three of the nights below at 1 and 2 and found 2 a bit too strong (2027-01-01).

The first version asked discs down to 30 pixels, each half as wide as the one before. Narrow lanes got twice as deep with it, but the wide dust that fills half of a
picture of the Milky Way lost only 4 to 11 % of its light, and the owner saw hardly a difference.

Near black a ratio says nothing. A cell counts as no darker than the darkest grey of an 8-bit screen, so a sky that a stretch clipped to black is no dust.

The search runs on cells of 4 by 4 pixels, each the median of its pixels, and the depth is drawn over the pixels as a smooth surface (a cubic B-spline). The lanes'
own edges stay as sharp as the picture has them.

### ADR-3: plain sky is left alone

What a disc fills up by chance is told from the sky itself: how much cells of the darker half differ that lie four cells apart. That counts the sky's mottles as
chance too. Read from neighbouring cells it was the grain alone, and the darkest third of the Lagoon's picture lost 32 % of its light at strength 1, where it loses 17 %
now. Cells that were clipped to black are not asked: they differ by nothing, and a picture with many of them allowed for no grain at all.

What lies round a place is read off a smoothed copy, or bright grain would be filled up to. Beside a sharp bright edge that copy is brighter than the sky, so what
lies round a place is never more than the picture itself is filled up to. And a place counts only as far as the light round it stands above the sky, or the place below it.

### ADR-4: stars may stay in, but the step is best between taking them off and putting them back

Stars are bright points with sky between them, and a disc that holds no star is hard to find in the Milky Way. So what is brighter than its surroundings and
narrower than some 28 pixels is cut down first (the same filter the other way round, `GreyMorphology.Open`). Three things follow from that:

- It leaves the picture in plates as wide as its disc, which showed in the map of what is kept. Their steps are evened out: three times over, a cell becomes the mean
  of itself and the eight round it.
- In that mean a neighbour that is much darker counts as one step darker. A plain mean spread every dark edge over the 12 pixels beside it.
- Where a cell is darker than all that, a globule or a thread of a lane, it is read as it is, or the small dust went soft.

Rebuilding the picture from the cut one (the peaks go, all else comes back) leaves no plates either. But between dense stars it holds their light, and the lanes of
the Sagittarius Star Cloud fell apart into specks.

A star wider than 28 pixels stays, and the gap between two of them counts as a lane. A star in front of a lane loses what the dark behind it loses and keeps its own
light, or it would turn grey.

### ADR-5: one factor for all colours

Every colour of a pixel is multiplied by the same number, never by more than 1. The hue stays, and the grain in a lane shrinks with its light.

### ADR-6: the viewer draws by a map, and keeps no second picture

The dial shows what the step would write between the stretch and the tone, and so does `image render --dust-lanes`. The search needs the whole picture as it is shown, and takes
longer than a frame has. A stretched copy to search in, or a darkened one to show, would be one more picture in memory, which the owner does not want (2027-01-01: "paramount is
that we dont keep too many copies of the same image data around"). So the search reads the stretch a few rows at a time and keeps what it finds, two numbers for sixteen
pixels, and every draw reads the lanes off that. Beside the stretch it depends on the sky's level and on whether the stars are apart, and on nothing after it: the dial itself
costs no search. `docs/architecture/stretch-pipeline.md`, "The dust lanes are a stage that draws by a map".

The dial goes from 0 to 200 %, with the step's own strength, 1, in its middle. The step goes on to 5. It starts at 0: dust that is drawn darker than it is has to be asked for.

Where the stretch has black in it, as with a strong shadows clip, the map counts less as dust, by the rules above. The dial shows that as it happens; the step only once it
has run.

### Measured

What a place keeps of its light at strength 1, the middle value over the place, on drawn pictures of 1,200 by 1,200 pixels with grain (`DarkenDustTests` draws most of them
smaller):

| Drawn | Keeps |
|---|---|
| A lane at 70 % of the light beside it, 8, 20, 60 and 150 pixels wide | 0.64, 0.56, 0.64, 0.90 |
| The nebula right beside those lanes | 1.00 |
| A dark cloud at 60 % of a plain field | 0.73 |
| Plain sky, and sky beside a round nebula | 1.00 |
| Sky between 2,500 stars | 1.00 |
| The gap between two very large stars, wrongly | 0.48 |

Against a smoothed copy, with a bright disc 440 pixels across: the sky 10 to 80 pixels from its edge keeps 1.00 of its light here. Held against a copy
smoothed by 26, 42 and 82 pixels it keeps 0.87, 0.63 and 0.46. Beside a soft round nebula the smoothed copies take 2 to 5 %.

On stacked nights, the wide dust (all that is at least a tenth darker than what lies round it, more than half of each of these pictures):

| | Strength 1 | Strength 2 | The filter that #527 describes |
|---|---|---|---|
| The Lagoon | 0.85 | 0.72 | 0.97 to 1.00 |
| Dust by Antares | 0.92 | 0.85 | 0.95 to 0.99 |
| The Sagittarius Star Cloud | 0.93 | 0.86 | 0.98 to 1.00 |

The darkest tenth of it keeps 0.52, 0.70 and 0.67 at strength 1. Over the whole of nine nights the middle place keeps 0.94 to 1.00. Six were looked at (the three above, eta
Carinae, the Rosette and the Horsehead): no bright nebula got a rim, and neither plates nor edges show. With their own stars put back into the Lagoon and eta
Carinae, 8 and 6 % of the cells come out darker by more than a tenth than without stars. A picture of 3,008 by 3,008 pixels takes 0.15 s on an ARM laptop.

## Open questions

1. **AsinhStretchTransform parameterisation.** PixInsight's `ArcsinhStretch`
   takes `Stretch Factor` and `Black Point`; some forks also expose a
   `Highlight Protection` slider. Match PixInsight 1:1 (most users will
   set values copied from their workflow) or simplify? **Vote: match PI
   1:1 to start; simplify later if it proves over-knobbed.**
2. **Per-step MTF target on AI input?** Explored in session; concluded
   low-ROI because Frank trained all three AI4 models against
   `target_median = 0.25`. If someone wants this in future, add a
   `(double?)overrideTarget` per-call parameter on `ChunkedNafnetRunner.Run`.
   Out of scope here.
3. **Lightness preservation in SCNR -- HSL or CIELAB L\*?** PixInsight
   uses HSL by default (faster, slightly less perceptually uniform).
   Start with HSL; revisit if visual diffs vs PI are noticeable.

## Cross-references

- [`ai-enhancement.md`](ai-enhancement.md) -- original plan;
  Phases 0-6 shipped.
- [`background-extraction.md`](background-extraction.md) -- ABE /
  flatten; sits *before* the AI enhancement chain in the post-stack flow.
- [`stacking.md`](stacking.md) -- satellite removal belongs there
  as a pre-rejection filter; cross-link when `ITrailRemover` lands.
- [`CLAUDE.md`](../../CLAUDE.md) "Stretch Pipeline: CPU/GPU Mirror" -- existing
  display-stretch primitives that `MasterPreviewRenderer` already uses;
  `StretchTransform.MtfStretchTransform` wraps the same math.
- [`TODO.md`](../../TODO.md) "AI Enhancement" section -- per-verb TODOs that
  this plan groups under Sections 1-3.

## Reference files

- Frank's PixInsight Star Stretch v2.1:
  `pixinsight-updates/SetiAstroScripts05.12.2026.zip` ->
  `src/scripts/star_stretch_v2.1.js`. The relevant 3 functions are
  `applyPixelMath` (line 94), `applyColorSaturation` (line 103),
  `applySCNR` (line 116).
- Frank's SAS Pro star stretch (Python rewrite, same MTF math):
  `setiastrosuitepro/src/setiastro/saspro/star_stretch.py` and
  `legacy/numba_utils.py:2222 applyPixelMath_numba`.
- Frank's CosmicClarity input stretch (also MTF):
  `cosmicclarity/setiastrocosmicclarity_darkstar.py:517 stretch_image()`
  and `cosmicclarity/SetiAstroCosmicClarity.py:555 stretch_image()`.
