# Gradient-remover training (P5): flatten-and-inject

**Status: G0 + G1 DONE (2026-09-02/03); G1b and G2's master export DONE on the re-baked full store (2026-10-02:
the passband, not the field below 10 degrees, orders the amplitude; masks not crops, section 3 "Edges"); the
owner's first golden-set verdicts in (15 golden, 3 known-bad of 19, #1164); G3 (the airmass control, #700) and then
G4 (the first training) next.**
Design captured 2026-08-11, sharpened 2026-09-02 after the Siril and SAS Pro reference review. Tracked by #473. This is the P5 row of
[ai-denoise-deconv.md](ai-denoise-deconv.md) (design in its section 2.6) at run-level detail. Its
classical prerequisite is [background-extraction.md](background-extraction.md) Phases 1 and 2, and
it competes for the same `IGradientCorrector` slot that `GraXpertBackgroundExtractor` (GraXpert BGE)
fills today. Shared discipline: [model-training-roadmap.md](model-training-roadmap.md).

## 0. Why this one is different from the other three imaging models

- **The truth is manufactured, not measured.** A gradient is an additive low-frequency field in
  linear space, so input = flattened + synthetic gradient, target = flattened, is exact by
  construction. No pairing premise to violate, no clean-reference problem.
- **Full-resolution pixels never pass through the net.** The model predicts the background at low
  resolution (GraXpert-style, 256 px), which is bicubic-upsampled and subtracted at full resolution.
  The hallucination class that dominates the denoiser and deconvolver programmes is structurally
  absent; the failure class here is **eating real large-scale nebulosity**, and this archive is
  unusually good for that test because 135 mm fields of Carina, Vela and Orion have Ha across most of
  the frame.
- **The P0 tiles are the wrong artifact** (a 256 px crop of a 3008 px sensor is a near-constant
  offset, and the tiles are MTF-stretched while gradients are additive in linear). It needs its own
  whole-frame LINEAR exporter.
- **It has covariates nobody else has.** Every frame's header carries `DATE-OBS`, site and pointing;
  `MeeusMoon` and `VSOP87a` are in-repo; one `CatalogPlateSolver` solve per session gives the WCS
  rotation. So moon separation, moon altitude and illumination, target altitude and azimuth, and the
  in-frame direction of a sky-anchored ramp are all computable offline AND at inference from the
  header alone. GraXpert cannot do this.

## 1. What exists, with pointers

| Piece | State | Where |
|---|---|---|
| The role | shipped | `IGradientCorrector : IImageEnhancer` (`src/TianWen.Lib/Imaging/Enhancement/`), `EnhanceAndEstimateBackgroundAsync` returning the surface; `GradientCorrectionStep` must run first in `SharpenPipeline` (enforced) |
| Today's implementation | shipped | `GraXpertBackgroundExtractor` (`src/TianWen.AI.Imaging/GraXpert/`): GraXpert BGE, downsample to 240, pad to 256, per-channel median+MAD normalise, single NHWC pass, denormalise, smooth, upsample; output `source - background + mean(background)`. Read from the user's GraXpert install (`%LOCALAPPDATA%\GraXpert\GraXpert\bge-ai-models\1.0.1\model.onnx`, 217.7 MB); GPL-3.0 code, CC-BY-NC-SA-4.0 weights, never redistributed and never a training target |
| CLI surface | shipped | `tianwen image flatten` with `--save-gradient` (`src/TianWen.Cli/ImageSubCommand.cs`) |
| Classical flattener | **SHIPPED 2026-09-02** (`ClassicalBackgroundExtractor`, also the `IGradientCorrector` that `AddTianWenAi()` falls back to when GraXpert is absent; that plan's "Implementation" section has the measurements) | [background-extraction.md](background-extraction.md); after the 2026-09-02 review the recommended Phase 2 is the sample-free robust-rejection + structure-mask + masked-low-pass-inpainting surface (AutoGradientRemoval.py), degree 2 polynomial, correction in LINEAR, level preserved |
| Ephemerides | shipped | `MeeusMoon` (`Astrometry/Lunar/`, internal), `VSOP87a` (`Astrometry/VSOP87/`), `CatalogPlateSolver`, `FitsHeaderEditor` writing `AIRMASS` / `CENTALT` / `CENTAZ` |
| Scenes | on disk | **190 retained linear session masters in the full store** (`D:/Astro-Dataset/2026-09-29-full/session-masters/`, recipe 3, the same store the denoiser's E16b was built from), each with its coverage and bad-pixel sidecars and, where it rejected anything, a rejection sidecar. The two bakes G1 measured (`2025-2026-organized`, 51 masters; `2025-2026-darkscaled`, 67) were deleted in the ring-fix cleanup of 2026-09-29. Calibrated subs are still NOT retained (scratch is wiped per session) |
| Real pairs (control) | not measured (#700) | 2.1c: same-night, same-field high-vs-low-airmass frames on zenith-crossing targets; the cards are on disk |

### What GraXpert does, read from its source (2026-10-02)

Read from GraXpert's public source (`main` at c3bc2211, GPL-3.0) and docs, no model file opened, because the
question is what our model must do that it does not:

- **Its AI path sees the image and nothing else**: no mask, weight map or sample points (`background_extraction.py`,
  `extract_background`). Leaving nebulosity alone is purely what its training taught it; neither the code nor the
  docs claim it was trained for that (the relevant docs pages read "TODO").
- **Its classical path's only protection is rejecting bright sample points**: a grid (15 per row by default), each
  point moved to the darkest of five windows and kept only while its median is under the global median plus a
  tolerance times the MAD of the points, one-sided; plus points added or removed by hand. No star or nebula mask.
- **Edges, the owner's observation, confirmed**: the AI path pads by repeating the edge and has no zero-border
  detection, so a stacking ring clips to the bottom of its input range and pulls the background down; the
  classical path's darkest-window move prefers a dark edge, and only a crop or deleting points by hand avoids it.
- **The model**: weights CC BY-NC-SA 4.0, crediting about 35 contributors of training images; architecture and
  training data not stated. A separate repository, AstroAI, holds a UNet training script that adds a randomly
  drawn background to an image minus its own background (the same shape as flatten-and-inject), but it trains at
  224 px against inference's 256 and its export script converts a different model, so it may not be what ships;
  it carries **no licence**, so it is read, never copied.

So the gaps this plan closes are the presence plane (edges), the header covariates, division as a first-class
mode, and nebulosity protection taught on purpose: real nebulae under a known injected gradient. That last needs
trustworthy flattened scenes, and G1b put the brightest nebulae in the amplitude tail, where a degree-2 fit can
take frame-filling nebulosity for gradient.

## 2. Hypotheses

**H1. A classical flattener is a prerequisite AND the baseline, and it must exist before any net.**
It produces the flattened scenes the pairs are built from; its residual is the number the net must
beat; and its report over every master is the gradient-distribution measurement that calibrates the
injection (amplitude relative to sky, orientation, shape percentiles). Without it the injection
family is a guess and "removed to below the classical residual" has no denominator.
*Test:* build background-extraction Phases 1 and 2; run it over all 67 masters; record per master
the fitted surface's amplitude (peak-to-peak over the frame, in units of the frame's background
sigma and of its median), principal direction, and low-order shape coefficients.
*Prediction:* amplitudes span roughly 1 to 30 background sigma, dominated by a linear term, with
direction correlating with the frame's `CENTAZ`-projected up-direction and with moon azimuth on
moon-up nights. This table IS the injection distribution.

**RESULT 2026-09-03 (G1): amplitude and horizon direction confirmed, "dominated by a linear term"
half right, the Moon refuted.** `tianwen dataset gradient-report` over both bakes, independently:
`2025-2026-darkscaled` (67 masters, 197 planes, 62 solved, 15 moon-up) and `2025-2026-organized`
(51 masters, 153 planes, 51 solved, 14 moon-up). Reports and the per-master JSONL are in each bake's
`stats/`. Read the second as a replication: every figure below lands within a few percent on it.

- **Amplitude is real but the bulk sits an order of magnitude below the top of the predicted range.**
  Peak-to-peak of the fitted model, in the plane's own background sigma: p5 0.83, p25 1.58, **p50
  2.32**, p75 3.53, p95 13.66, max 18.2 (organized: 0.79 / 1.59 / **2.28** / 3.09 / 6.80). As a
  fraction of the fit's median level: p50 8.3 %, p95 31 %. So the injection family must be *dense
  near 1 to 4 sigma* with a tail to about 20, not uniform over 1 to 30: sampling the predicted range
  uniformly would spend most of its capacity on gradients this archive does not contain.
- **The amplitude is a property of the FIELD OF VIEW, not of the night.** Per camera, p-p / sigma
  p50: ASI585MC Pro (the 24 mm wide field, 9 masters) **11.28** (p95 20.81), ASI1600MM Pro 8.56 (2
  masters, so read it as a hint), SV605CC 2.42 (14), ASI533MC Pro 2.24 (42). Every master at or above
  12 sigma is one of the 24 mm wide-field ones. The second bake is the natural control: it holds no
  585 masters at all (SV605CC 2.57, ASI533MC 2.12) and its p95 is 6.80 against darkscaled's 13.66, so
  the entire high tail is the wide field rather than a set of unusually bad nights. Condition the injection on
  plate scale and frame coverage, or the wide-field frames define a tail the narrow ones never see.
- **A dome is the plurality shape, so "dominated by a linear term" cannot be taken as "a ramp".**
  Linear share of the peak-to-peak: p5 0.26, p50 0.64, p95 0.93; shape census over 197 planes is
  Dome 100, Ramp 50, Saddle 40, Bowl 7 (organized: 88 / 33 / 27 / 5 of 153), and 100 of 197 planes
  carry a dome deeper than a quarter of their linear range. Curvature median 1.11 sigma. **The
  injection needs the quadratic term; a linear-only family would be off-distribution for half the
  archive**, which is also why degree 2 is the right default for the classical fit.
- **Direction tracks the horizon, and this is the one prediction that lands cleanly.** |brightening
  minus anti-zenith| over the solved masters: p50 34 degrees, **58 % within 45 degrees** against 25 %
  by chance (organized: p50 33, **61 %**), with 25 of 57 masters inside 30 degrees. It survives the
  epoch caveat below, which can only have diluted it.
- **The Moon is refuted, not merely unconfirmed.** On moon-up masters |brightening minus Moon PA| is
  p50 112 degrees with **7 % within 45** (organized: p50 91, 7 %), i.e. materially WORSE than chance
  in both bakes, over 15 and 14 masters. Whatever moonglow contributes here does not point away from
  the Moon in the frame; do not condition the injection on Moon azimuth on this evidence. It stays
  worth re-testing on a set selected for a bright Moon well clear of the horizon.
- **Epoch caveat, and it bounds every direction figure above.** Covariates are evaluated at the
  master's `DATE-OBS`, which is the reference sub's start rather than an exposure-weighted mid-session
  instant, so the parallactic angle carries tens of degrees of uncertainty over a multi-hour session.
  The horizon correlation is measured THROUGH that smearing; a mid-session epoch can only sharpen it.
- **The fit itself:** kept fraction p50 0.79, iterations p50 11, canvas ring masked as absent 0.3 %
  of a frame at the median. About 30 to 38 s per master in Release for a plate solve plus nine fits.

**H2. Flatten-and-inject on masters alone gives enough scene diversity, given augmentation.** 67
masters is few scenes, but each yields unlimited (gradient, target) pairs, and the covariates rotate
with the scene under flips and rotations if the injector rotates them consistently.
*Arm M:* masters only, K = 64 gradients per master per epoch, flips and 90-degree rotations.
*Prediction:* on held-out masters, injected gradients are removed to below the classical residual
(H1's number) and nebulosity flux at 32-256 px scales is preserved to within 2 percent.
*Kill:* residual above classical, or nebulosity loss above 5 percent on the Ha-rich fields. Then
arm S below is needed.

**H3. Calibrated SUBS as scenes buy real sky-gradient variety.** A calibrated sub's residual
background after flats IS sky gradient (vignetting is gone), and 5,908 subs are 5,908 realisations of
altitude and moon geometry drifting through a night. The dataset builder already calibrates every
sub during its analyze stage (385 ms per frame); a `--export-whole-frame` option can write each
calibrated sub downsampled to model resolution at no extra read cost.
*Arm S:* masters plus downsampled calibrated subs (flattened by the classical fit first).
*Prediction:* arm S beats arm M on the real-frame gate (H6) by more than the seed spread, because
it has seen real gradient shapes rather than only synthetic ones.
*Kill:* a tie. Then masters suffice and the sub exporter is dropped.

**H4. Injecting from the measured distribution, conditioned on covariates, beats isotropic
injection.** Moon up and close should draw a strong directed ramp toward the projected moon azimuth;
a moonless dark frame the weak altitude ramp; the Krisciunas and Schaefer (1991) moonlight model over
the footprint gives a physically-shaped non-linear surface no polynomial produces at small
separations.
*Arms:* isotropic polynomial injection against covariate-conditioned injection (H1's regression
plus the K&S term).
*Prediction:* on real held-out frames (H6) the conditioned arm's removed component agrees with the
site prediction in direction to within 20 degrees on 90 percent of moon-up frames; the isotropic
arm's does not.
*Kill:* no difference on the real-frame gate. Then the covariates stay diagnostics.

**H5. Optional covariate CONDITIONING (scalars the net receives) helps it tell an expected gradient
from large-scale nebulosity.** The core ambiguity of this model class; only testable after H4.
*Arms:* no conditioning against moon separation, moon altitude, illumination, target altitude and
the projected ramp direction as scalar inputs.
*Prediction:* nebulosity preservation on the Ha-rich fields improves (loss halves) at equal residual.
*Caveats:* clouds break the physics, so covariates are inputs the net may weigh, never a subtraction
the pipeline asserts; several scalars need a new `OnnxIoNames` signature (`ImagePlusScalar` carries
exactly one). Deferred if H4 fails.

**H6. A per-site light-pollution prior in horizon coordinates gives real frames the only
physics-anchored gate they can have.** Synthetic injection only ever tests synthetic truth. LP is
quasi-static in alt-az for a fixed site and locally linear over a 5-degree field, so per-sub linear
fits (moonless frames, or K&S moon term removed first) regressed against pointing alt-az and
time-of-night, with a per-train pixel-fixed term alongside, give a per-frame LP prediction from
pointing plus WCS rotation plus clock.
*Test:* fit the prior on the calibrated-sub fits from H3's exporter; hold out sessions; predict each
held-out frame's ramp direction and relative amplitude; compare against what the model removes.
*Prediction:* systematic disagreement (wrong direction, under-removal along the predicted axis) on a
held-out frame fails the model; agreement is a consistency check, never exact subtraction (LP varies
with hour, season and aerosols; the fit is a distribution with error bars).
*Bonus:* the pixel-fixed term measures residual flat error per train for free.
*Licence:* a thin site can bootstrap from VIIRS upward radiance (public domain) through a
Garstang-style propagation; the Falchi 2016 atlas is CC BY-NC and stays out of anything shipped
(TianWen is AGPL-3.0-or-later, which grants downstream commercial use, so NC material inside a
shipped artifact is a grant we do not hold).

**H7. Real airmass pairs (2.1c) are a CONTROL on the injection model, not a training source.** A
high-altitude frame of a field is a flatter version of the low-altitude one on the same night. The
difference is a real gradient with a known independent variable.
*Test (no training):* on zenith-crossing sessions, fit the classical surface to each sub, plot
amplitude against `AIRMASS`, and compare the high-minus-low difference surfaces against the injection
family's shapes.
*Prediction:* the real difference surfaces are dominated by a linear term aligned with the vertical
(CENTAZ-projected up), and their amplitudes fall inside H1's distribution. If they fall outside, the
synthetic family is unfair and H1's distribution is re-fitted to include them.
*Never pair across nights* (transparency, moon and focus all move). Tracked by #700. E2.9 (deconvolver-training.md) found few sessions span enough air mass, so count them first.

**H8. The trained model beats the classical fit only on frames where the fit's model is wrong.** A
degree-2 polynomial plus inpainting surface handles most gradients. The net's value is on
nebula-everywhere fields where no sample or pixel is background, and on moon-scatter surfaces.
*Test:* stratify held-out masters by nebulosity coverage (fraction of the frame above the classical
fit's structure mask) and report both methods per stratum.
*Prediction:* parity on sparse fields, a clear win for the net above 50 percent coverage. If the net
does not win there either, ship the classical fit as the `IGradientCorrector` fallback and stop.

**H9. Trained on the whole canvas with a presence plane and synthetic edges, the model is indifferent to
the frame's edge, at no cost inside it** (added 2026-10-01, the owner's point: GraXpert assumes clean edges
and its background is garbage where they are not). Design in section 3, "Edges".
*Arms:* crop-only (each sample cut to its autocrop rectangle, no presence plane) against masked (the whole
canvas, the presence plane as a second input, the loss over present pixels, synthetic edges drawn per
sample).
*Prediction:* (a) the masked arm's predicted background over the area both cover moves by at most 0.1
background sigma RMS, and 0.5 sigma at worst within 8 model pixels of the new edge, when a synthetic ring,
wedge or ragged border is added to a held-out master; the crop-only arm, run on the same edged input as a
deployed model would be, moves several times more. (b) Inside the all-frames rectangle the masked arm's
injected-gradient residual is within the seed spread of the crop-only arm's.
*Kill:* (b) fails, the masked arm losing inside by more than the seed spread. Then the model trains
crop-only and the runner owns the edge (fills the absent ring from the classical surface before the net,
puts it back after), which is the weaker design because a crop discards the optical edge, where the
strongest gradients sit.

## 3. Data and the exporter

**Sample = one whole calibrated frame downsampled to model resolution, LINEAR.** GraXpert's recipe
(downsample to 240, pad to 256) is the reference shape; ours: area-average the linear frame to 256
on the long side, per-channel, keep the median and MAD as normalisation constants beside the sample
(the same constants `GraXpertBackgroundExtractor` derives at inference so the two paths agree), store
fp16 CHW plus a JSONL row with session id, camera, filter, `DATE-OBS`, site, `CENTALT` / `CENTAZ` /
`AIRMASS`, moon separation / altitude / illumination (computed at export, stored so a consumer never
recomputes ephemerides), the WCS rotation, and the classical flattener's fitted coefficients for that
frame (the "residual truth" of what was removed to make the scene).

**Scenes:** the retained masters (flattened classically) for arm M; plus, for arm S, every calibrated
sub written by a new `DatasetBuildOptions.ExportWholeFrame` option inside `DatasetBuildRunner`'s
analyze stage, before registration, since registration is irrelevant to a whole-frame low-frequency
sample and the warp would only introduce NaN borders. Flatten each classically before storing the
target; store the fitted surface too.

**Injection at training time, in torch, on the 256 px sample** (cheap at this resolution, unlimited
draws): low-order 2D polynomials with coefficients from H1's distribution; edge ramps; corner glows;
the K&S moon-scatter surface evaluated over the footprint from the stored covariates; amplitudes in
units of the sample's own background sigma so the injection is calibrated per frame, never in
absolute ADU. Flips and rotations applied to scene AND covariate directions together.

**Held-out split by session**, the same stable hash bucket the tile bakes use, so a frame's siblings
never leak.

### Edges: masks, not crops (2026-10-01)

A master's edge is three different things, and a crop treats them as one:

- **The absent ring**: no sub reached it, so it holds exact zero or NaN (`Image.AbsentPixels`, border-reachable
  only). It is not data.
- **The thin band**: fewer subs reached it, so its level is right and its noise is up to 60 percent higher
  (`Image.LargestCoveredRectangle` remarks). Level-matched frames (the drizzle sky reference, the AHD
  normaliser) should leave it continuous; any step left is a frame's own gradient dropping out of the mean.
- **The optical edge**: vignetting the flat missed, corner glow. That IS a gradient, often the frame's
  strongest, and the thing the model is for.
- **An optically DARK area** (the owner's point, 2026-10-01): a corner past the image circle, a heavily
  vignetted rim, an off-axis-guider prism's shadow. It is PRESENT and at full coverage depth, so the
  presence plane cannot see it, yet it holds little or no sky; and it is MULTIPLICATIVE (sky and signal
  dimmed together), so removing it as background can level the sky but never restore the stars and
  nebula under it. Measured in the full store (2026-10-01): none of the bake's 37 flat masters falls below
  half its peak illumination anywhere (blocks of about 60 to 90 px), the deepest being the QHY294C behind
  the 8-inch f/3 Newtonian (corners at 0.60 to 0.67 of peak). The bake's PSF store records every
  session's calibration masters by name (`Calibration`): 171 of 190 name a flat, 11 name a dark and no
  flat, and 8 record nothing (4 resumed from an earlier bake whose records predate the field, 4 the bake
  logged as matching no dark or flat). Against the curation's own `session-calibration-map.csv`: 16 of
  those sessions have no flat for their OPTICAL TRAIN (flats exist for the camera, through other scopes,
  and the map says they must not transfer), and one was a header fault, Helix 2025-08-09, whose lights
  carried the measured `FOCALLEN` 368.8 against its same-night flats' nominal 360, so the resolver refused
  them; fixed in the archive 2026-10-01 (`_provenance/CORRECTIONS.md`), its re-bake owed. Of the map's 118
  sessions with a flat, the other 117 resolve it or were never baked by rule (`BAD_` capture rejects). So the
  store has no hard-dark area to learn from, while a user's frame can (a full-frame sensor
  on a small refractor). The injection family therefore needs a multiplicative falloff beside the additive
  gradients, up to near-dark corners. Subtracting a falloff can only level its sky; DIVIDING by it is a
  virtual flat that restores the signal too, which is GraXpert's division mode (the owner's point,
  2026-10-01) and the classical extractor's `BackgroundCorrection.Divide`. So the model predicts one
  surface and the runner applies it either way, subtract for sky glow, divide for vignetting; a falloff's
  label is exact only on a flat-fielded scene with the falloff multiplied in, which is also why the
  sessions integrated without a flat stay out of training (their true flat is unknown) and are at most a
  qualitative test. And the thin-band estimators below cannot tell a coverage step from a dark edge that
  coincides with the band, so they are read only where the flat says the edge is lit.

Cropping to the all-frames rectangle discards the third to avoid the first, and a model trained only on crops
is off-distribution on every input that was not cropped, which is GraXpert's failure: its path downsamples the
ring with the frame, so the zeros pull the background down at every edge. The classical fit already does the
right thing (its block mean is NaN where no finite pixel is, and the fit excludes it). The model inherits it:

1. **The exporter writes the whole canvas**, area-averaged over PRESENT pixels only, and beside it a
   **presence plane** at model resolution: the fraction of each block's pixels that are present. Interior
   holes are filled first (`Image.FillInteriorHolesInPlace`, the one rule), so only the edge counts as
   absent. The presence plane is computable for ANY file, ours or a foreign master, which is why it is the
   input: the coverage DEPTH (the sidecar's frame count, or a drizzle's weight) exists only for our own
   masters, so it is stored beside the sample for analysis and loss weighting and never fed to the net. A
   deploy-time input the deploy cannot supply would be the denoiser campaign's out-of-range coordinate again.
2. **The model takes image + presence**, the two-input graph shape `convmapb` introduced
   (`OnnxIoNames.IsImagePlusPlane`), so the export, parity and runner plumbing exist. The loss counts
   present pixels only; injected gradients are defined over the whole canvas.
3. **Edges are augmented**, because our own masters are kinder than the world's: the absent ring was 0.3
   percent of a frame at G1's median. Per sample, in torch at model resolution with a supersampled mask so a
   block on the boundary gets a fractional presence: field-rotation wedges, offset rings, ragged
   APP-style borders, mosaic-shaped coverage, zero against NaN fill, and no edge at all (a pre-cropped
   frame is a presence plane of ones).
4. **The runner** downsamples the same way and puts the ring back exactly as it came, the rule the NAFNet
   runners already keep (`CopyAbsent`).
5. **The row records the autocrop rectangle** (`LargestCoveredRectangle` from the coverage sidecar), so
   H9's crop-only arm is a flag in the trainer, not a second export.

### The thin band's level steps, measured at G2

Measured before any model. Per master, across each coverage step of the sidecar, the median of the flattened
frame in a strip just inside against just outside, in background sigma. *Prediction:* under 0.1 sigma on every
master of the full store, level-matching having left only a dropped frame's own gradient, about the gradient's
range over the frame count. Steps above that are a stacking problem (no smooth surface removes a step) and are
reported, not trained around.

**RESULT 2026-10-02: refuted, and it concentrates in the non-drizzle path.** Tracked by #1163. Over the 118
masters with at least 50 boundary pairs (the export's `ThinBandStepSigma`, thin sample minus the full-depth
sample two away): worst-channel |step| p50 **0.14 sigma**, only **37 % under 0.1**, **25 over 0.5**, the worst
10.0 (ZWO ASI294MM Cen A 2022-03-12), 3.9 (QHY178M Vela 2022-12-03) and 2.0 (ASI294MM Leo Triplet). Not the flip
merge (2 of 12 merged-with-flips masters over 0.5). **22 of 61 `Float16Staged` (AHD + sigma clip) masters step
by more than 0.5 sigma against 3 of 57 `BayerDrizzle`**, and 7 of 13 sessions with no flat against 18 of 105
with one; the two overlap (the AHD masters hold every mono session and most of the old flat-less SharpCap ones),
so the strategy is a lead, not yet a cause. Until #1163 says which, **G3 masks the thin band in its loss on
any master whose measured step exceeds 0.5 sigma** (every frame file carries its depth plane), so the model is
never taught to reproduce a step.

### Which flattened scenes can be trusted (G2 check, 2026-10-02)

G1b put the brightest nebulae in the amplitude tail, so before any training pair is built on a flattened scene
the 16 masters past 12 sigma, and three typical ones, were looked at: source, fitted surface and flattened scene
on the source's own stretch, from the export's frame files.

- **Narrow fields keep their nebulae.** On every field under about 6.5 degrees the surface is a smooth light
  pollution ramp and the flattened scene keeps the nebula whole: M42 at 2.5 and 4.1 degrees, the Rosette, the
  Seagull, the SII eta Car, the QHY294C's Cen A and SMC. The narrow-field high tail is real gradient on broadband
  nights, as the passband finding says, not nebulosity taken for gradient.
- **Wide Milky Way fields: judged right by the owner, so no width exclusion.** On the ASI585's 24 mm Carina
  frames (four masters, 25.6 degrees) the surface rises from the dark off-plane sky towards the band, and Claude
  read that as the Milky Way's own glow taken for gradient, proposing to keep fields of 10 degrees and wider out
  of G3's training scenes. The owner judged all four flattenings golden, and the 35 mm Orion and Rim with them
  (the review below): the rise is light pollution. Wide fields are training scenes like the rest; whether a fit
  can still mistake glow for gradient somewhere is what the golden set will show, not a rule made in advance.
- **The no-flat sessions show why they are excluded.** The ASI294MM's M42 of 2021-11-28 and the ASI533's of
  2022-12-03 have a dome for a surface (vignetting), and subtraction leaves their corners dark: a multiplicative
  falloff that only division mends.
- **Smaller notes.** The ASI294MM Leo Triplet keeps diagonal bands no degree-2 surface follows (a flattened scene
  with gradient left in it); comet 12P's frame has an obstruction darkening one corner, present pixels with no
  sky (the fourth edge, section 3); and the thin-band steps of #1163 are visible by eye on the QHY178M Helix and
  the QHY294C SMC.
- **The realistic flow, auto-crop first** (the owner's point: a user crops, then flattens). `tianwen image
  autocrop` then `image flatten --backend classical` on the same 19 masters, and `--backend graxpert` on the same
  crops for a second opinion. On the strong light-polluted fields the two surfaces agree to under 3 % of their
  range (Cen A, which the owner judged very good, 2 %). They part on the flat-less ASI294MM M42, where the
  degree-2 dome bulges in the centre real vignetting does not have and over-corrects it into a dark spot while
  GraXpert's surface follows the falloff, and on the SMC and Running Chicken, where GraXpert's surface bulges
  under the nebula and ours does not.

### A golden set and a second opinion (owner, 2026-10-02)

Tracked by #1164. The verdicts exist; the check does not yet. Every change to the classical fit, and later every
model, is to be judged on the same masters the owner has looked at, so a regression shows before it ships:

- **The golden set**: masters with the owner's verdict and a note, the auto-cropped master as the input (the
  realistic flow), good ones beside known-bad ones, so both directions are pinned. **The first verdicts (the
  owner, 2026-10-02, on a review page showing each crop, both surfaces and both flattened images): 15 golden and
  3 known-bad of 19.** Golden: Cen A, the Rosette, the Seagull, both Orions of the 135 mm campaign and the
  35 mm one, the 24 mm eta Car and all four 24 mm Carina frames, comet 12P ("more honest about the small
  obstruction"), the 35 mm Rim, the QHY294C SMC, the SII eta Car, the QHY178M Helix and Running Chicken. Known-bad:
  the two flat-less M42s (over-corrected, #1165) and the Leo Triplet, for stack artefacts, clouds and a power
  cable, not its gradient ("gradient itself okay"). **Ours judged better than GraXpert on 7** (eta Car 24 mm, Rim,
  SMC, SII eta Car, Helix, Running Chicken, 12P), mostly because GraXpert's surface took nebulosity or a galaxy's
  glow with it (the Helix is visible in its surface); **GraXpert better on 2**, both flat-less.
- **The check**: re-run the current corrector on the golden crops, report each surface's change against its
  pinned one in background sigma, render the contact sheet, and fail past a tolerance on a master judged good.
  The masters live on the archive disk, so this is a local check, not CI.
- **GraXpert as a second opinion, on crops only** (it assumes clean edges): agreement says a surface can be
  trusted, disagreement says a person should look. It is never the truth and never a training target (its
  weights are CC BY-NC-SA, read from the user's own install, for comparison only).
- **Colour, next.** The review compared luminance (the channels' mean), which hides a colour cast either method
  leaves: light pollution is coloured, and both fit each channel on its own. The check compares per channel.

### Where the flatten and the stack can improve (owner's verdicts, 2026-10-02)

What the verdicts and the owner's notes point at, each tracked:

- **Vignetting without a flat** (#1165): the only cases GraXpert won. A degree-2 dome is the wrong shape for a
  flat-topped falloff and subtraction the wrong operation for a multiplicative one; the classical extractor needs a
  radial falloff term, divided out, chosen automatically where the bake recorded no flat.
- **Local normalisation, then seam blending, in the integrator** (#1166): the stacker normalises each frame
  globally (a gain on the AHD path, a sky offset on drizzle), so frames whose gradients differ leave a step where
  one drops out (#1163). Astro Pixel Processor and PixInsight normalise locally; we do not yet.
- **The retained masters' scale** (#1167): AHD masters are kept on an ADU-like scale and drizzled ones on [0, 1],
  undocumented. (`image flatten` hands an ADU master back in ADU, done by #2202.)
- **Left for the model, not filed:** a residue both methods leave, the corner glow the owner saw in the QHY178M
  Helix's upper right (amplifier glow the darks did not take), and the Leo Triplet's diagonal bands. A degree-2
  surface cannot follow a corner; a learned one should, and the golden set will say whether it does.

### A de-vignetting model, checked against the flat (owner's proposal, 2026-10-02)

The owner's idea: a second model, trained on what a flat removes, so that a session without a flat goes
through it and then the gradient model and comes out as its flat-fielded twin does through the gradient model
alone. **The order is the physics**: a sub is `(signal + sky) x V + dark`, the vignetting `V` multiplying the
added sky glow, so divide first and subtract second, and the gradient model keeps training on flat-fielded
masters only, as section 3 already requires. The test is `G(D(stack without its flat))` against
`G(stack with it)`, in background sigma, per channel. Tracked as #1169.

What makes it work and what it costs, read off the store and the G2 export (2026-10-02):

- **The target needs no second integration of the lights.** A master flat is normalised to mean 1 per Bayer
  colour (`MasterFrameBuilder.BuildFlatMasterAsync`), so it carries shape and not colour, and to within the
  per-frame normalisation and rejection a session's master without its flat is its flat-fielded master times
  `V_eff`: the master flat carried through each frame's registration warp and averaged as the lights are.
  `V_eff` is the flat itself only for a stack that never turned. A meridian flip averages the flat with its own
  half turn, and field rotation blurs it about the rotation centre (the QHY294C SMC), so it cannot be read off
  the store as it stands: the store keeps its 60 master flats but no per-frame transforms (no stack manifest is
  retained), and nothing can integrate a session with its flat left out today. Producing `V_eff` is one more
  warped plane per frame in the bake, beside the coverage plane, not a second pass over the lights.
- **A real integration without the flat is the end-to-end truth, not the training data.** It is needed only
  for the held-out sessions that have flats, where it is the comparison above, and where it also measures how
  far `master x V_eff` sits from the real thing (the normalisation and rejection then see vignetted frames).
- **Only the smooth part is learnable, and only it is compared.** A flat also takes dust donuts and the pixel
  response; a 256 px model cannot place a dust mote, so the target is `V_eff` low-passed to the gradient model's
  scale, the comparison is made at that scale, and dust stays a residual the flat-less path keeps, reported on
  its own rather than counted against the model.
- **The deploy cases are on trains the model would never see.** Of the 17 masters baked without a flat, 12 sit
  on an optical train (as the export names it) with no flat-fielded master in the store: the ASI533 at 250 mm
  (three, among them the known-bad M42), the QHY178M bare and at 138 mm (three), the QHY183M, the Uranus-C
  behind the FMA135 and the RC51, the ASI462MC, and the ASI585 at 24 and at 181 mm (the 24 mm one may be the
  25 mm train's lens, which the names cannot tell). Only 5 share a train with flat-fielded masters: the ASI294MM
  bare and at 250 mm (two each, the other known-bad M42 among them) and the Uranus-C at 180 mm. The 172
  flat-fielded masters carry 24 train names and fewer real trains: three of the names are the ASI533 at 130 mm,
  most likely the one Samyang 135, and hold 96 of the 172 between them. So an honest evaluation holds out whole trains, never sessions, or the
  model learns which train it is looking at and calls that de-vignetting.
- **Two baselines it must beat.** The classical flat-topped falloff of #1165; and, for the masters on a train
  that has flats, that train's nearest master flat in time, low-passed. Vignetting belongs to the optics and
  changes when the spacing or the train does; the resolver refuses such a flat past 14 days for its dust, which
  the low pass removes.

## 4. Model

Small. GraXpert's BGE is a 217 MB graph; a background predictor at 256 px does not need it. Start with
the 0.81 M U-Net from `n2n_smoke.py` at base 32 with a 3-channel output predicting the background
surface (not the corrected image), L2 on the surface plus an L2 on `input - surface` against the
target at the 32-256 px DoG bands (nebulosity preservation, the band loss with the band ORDER
inverted relative to the denoiser: here the coarse bands are the signal). Covariate scalars, if H5
runs, broadcast as extra planes. Adam 2e-4 cosine, seeds fixed, cuDNN deterministic; minutes per
seed at 256 px.

The model predicts LOW-RES background only. Inference: normalise as at export, predict, denormalise,
bicubic-upsample to full resolution, subtract, add back `mean(background)` (level preserved, the
convention every reference and the existing extractor share).

## 5. Metrics and gates

- **Injected-gradient residual** on held-out masters: RMS of `(predicted - injected)` in background
  sigma units, required below the classical fit's residual on the same frames (H1's denominator).
- **Nebulosity preservation:** flux in the 32-256 px DoG bands inside the classical structure mask,
  target vs corrected, within 2 percent (gate) and reported per coverage stratum (H8).
- **Real-frame LP consistency** (H6): direction within 20 degrees and relative amplitude within a
  factor 1.5 of the site prediction on moon-down frames; direction toward the projected moon on
  moon-up frames. A consistency check with error bars, never an exact-subtraction assert.
- **Photometric integrity** (programme section 7): a smooth additive surface cannot change aperture
  flux relative to local background by construction, but measure the signed flux bias anyway; it is
  the check that the upsample and level add-back did what they claim.
- **Level:** output median equals input median per channel (the reviewed references all preserve
  level; a model that re-baselines fails).
- **Edge invariance** (H9): the same held-out master with and without a synthetic edge, background compared
  over the area both cover, in background sigma. A gate on every candidate, never only on the arm that was
  built for it. GraXpert, run from the user's own install, may be measured on it as a reference point; its
  output is never a training target.
- **No GraXpert output anywhere** in the loop: its weights are CC-BY-NC-SA and its outputs are not
  ours to target. The classical fit is the baseline.

## 6. Experiments, in order

| Step | What | Cost | Decides |
|---|---|---|---|
| G0 | **DONE 2026-09-02.** Background-extraction Phases 1 and 2 (the classical flattener, sample-free, linear, level-preserving) with its synthetic tests; its two reasoned thresholds were measured by G1 and both are now settled (`background-extraction.md`) | done, one day | H1 prerequisite, the baseline, the fallback |
| G1 | **DONE 2026-09-03.** Gradient-distribution report over both bakes (118 masters, 350 planes) as a sibling of `psf-noise-report.md`: `tianwen dataset gradient-report`, `stats/gradient-report.md` + `gradient-masters.jsonl` per bake. Answered H1 (see section 2) and measured both of G0's reasoned thresholds | done, a day | H1; the injection family |
| G1b | **DONE 2026-10-02** (read below the phasing table: four of six predictions hold; the passband, not the field below 10 degrees, orders the amplitude). G1 again over the full store's 190 masters (the bakes G1 read are gone, and the store holds cameras G1 never saw, the QHY294C and SV605CC 2026 sessions among them); predictions below. Each record now carries its master's own scale, only ever a solve (this run's, else the solved WCS in the master's header; never `FOCALLEN`, nor a `PIXSCALE` our writer stamps from it) and the report bins by field width; the run started on the binary before that, and the next run gives those records their scale from the header without re-solving | ~2 h, no GPU | the injection family on today's data; the solves and covariates G2 reuses |
| G2 | **Masters DONE 2026-10-02**: `tianwen dataset gradient-export` over the re-baked store's 190 masters, 0 failed, 28 test by the bake's pinned split, 172 flat-fielded, 17 recorded with no flat, 1 unrecorded (Seagull 2022-02-05, baked before a session with no master recorded that as an empty provenance), 360 MB at 256 px (`C:/temp/e2/gradexport-full-2026-10-02`), 6 minutes at `--parallel 6` (byte-identical to one at a time). The thin band's steps refuted their prediction (section 3, #1163). Whole-frame linear exporter (masters; then the `ExportWholeFrame` sub option) on the whole canvas with a presence plane (section 3, "Edges"), covariates joined from G1b's store, fitted coefficients and the autocrop rectangle per row; the thin band's level steps measured. Each row also carries its session's optical train and the calibration the bake recorded (the PSF store's `Calibration`), with `HasFlat` null where nothing was recorded, never false, so training reads `HasFlat == true` and the no-flat sessions stay out (section 3) | 1 to 2 days | H2, H3, H9 data |
| G3 | Airmass-pair control on the zenith-crossing sessions, no training | half a day | H7 (#700) |
| G4 | Arm M, three seeds, masked and crop-only (H9); nebulosity strata report; edge-invariance gate; labelled comparison at full resolution on three Ha-rich masters | 6 x minutes | H2, H8, H9 |
| G5 | Arm S vs arm M | 3 x minutes plus the sub export bake (~1 h) | H3 |
| G6 | Isotropic vs covariate-conditioned injection | 6 x minutes | H4 |
| G7 | Site LP prior fitted from G2's sub fits; the real-frame gate | a day | H6 |
| G8 | Covariate conditioning, only if H4 passed | 6 x minutes | H5 |
| G9 | Export (fixed 256, opset 17, parity to torch), contract JSON, `OnnxTianWenGradientCorrector : IGradientCorrector`, routing beside `GraXpertBackgroundExtractor` | 2 days | Ships |
| G10 | De-vignetting model (#1169, section 3, "A de-vignetting model, checked against the flat"; priority next, below the star remover). Nothing exists yet: the bake writes `V_eff` (the master flat through the frames' warps) beside the coverage plane, a flat-left-out integration for the held-out sessions, then train on the smooth `V_eff` with whole trains held out, against #1165's falloff and a train's borrowed flat. The `V_eff` plane can land with the next re-bake, before G4 | `V_eff` with a re-bake; a day to train once G4 exists | Flat-less sessions flatten like flat-fielded ones |

**G1b, predicted before its report existed (2026-10-01).** The same verb at the same defaults over a store
built by a later recipe, so G1's findings should replicate in kind:

- Amplitude: per-plane peak-to-peak p50 between 1.5 and 3.5 background sigma, the high tail still the
  ASI585MC 24 mm wide field's (every master at or above 12 sigma one of them).
- Shape: Dome still the plurality, Ramp second.
- Direction: brightening within 45 degrees of anti-zenith on at least half the solved masters.
- The Moon: still no better than chance within 45 degrees on moon-up masters.
- New, and the sharper test of "amplitude is a property of the field of view": binned by each master's OWN
  plate scale and field width, never by its camera. **A camera is not a field** (the owner's point): the
  QHY294C moved between scopes (1.58 and 4.72 arcsec per pixel in this store, more in the archive), the
  ASI533MC sits at 2.9, 6, 21 and 31, the ASI585MC at 1.62 to 24.1 and the Uranus-C at 2.24 to 8.66 (the
  masters' own solved WCS, 179 of 190). G1's per-camera table therefore mixed scopes, and its "ASI585MC 11.28
  sigma" was the 24 mm frames alone. Over field width (long side) in three bins, under 4, 4 to 10 and over 10
  degrees, the per-master p50 amplitude rises in that order.

**RESULT 2026-10-02 (G1b): four of six hold; the high tail and the field-width rise do not, and the passband
explains what field width did not.** The verb over the re-baked store (190 masters, 185 solved, 63 moon-up,
528 planes; every record stamped with its master's write time and measured with `--force`, the report showing
only the masters present). Report and per-master JSONL in the store's `stats/`.

- Amplitude: per-plane p-p p50 **2.53 sigma** (p5 0.73, p25 1.54, p75 4.78, p95 13.16), inside the predicted
  1.5 to 3.5, and 6.8 % of level at the median, as G1's 8.3 % was. **Holds.**
- Shape: Dome 222, Ramp 149, Saddle 123, Bowl 31, Flat 3 of 528 planes. **Holds.**
- Direction: |brightening minus anti-zenith| p50 41 degrees, **54 % within 45** (180 solved masters). **Holds.**
- The Moon: **3 % within 45** on 60 moon-up masters, p50 118. **Holds** (no better than chance), and below chance
  as in G1. Not taken as a reversed Moon: a Moon above the target sits "up" in the frame, opposite the
  anti-zenith the brightening follows, so the horizon relation alone pushes this statistic past 90. The
  re-test still wants a set selected for a bright Moon well clear of the horizon.
- **The high tail is not the ASI585 24 mm alone. Refuted.** 16 masters reach 12 sigma on a plane: 7 are wide
  fields (the ASI585 at 24 mm, five, and the ASI533 behind a 35 mm lens, two, at 17.8 to 25.8 degrees), but 9
  are fields of 1.8 to 6.4 degrees, among them the ASI294MM's Leo Triplet (35.9), the ASI533's Rosette,
  Seagull and Orion of the 2024-12 to 2025-01 campaign on the 135 mm (34.9, 25.6, 23.2), comet 12P (23.2), and
  the QHY294C's Cen A and SMC (13.7, 12.4).
- **Field width orders amplitude only past 10 degrees. Half refuted.** Per-master p50 of the planes' mean:
  under 4 degrees 2.51 (52 masters), 4 to 10 degrees **2.42** (124), 10 and over **7.79** (10), and the four
  unsolved 24 mm Carina frames 14.51. Below 10 degrees the field does not order it at all.
- **What does order it is the passband**, in background sigma: UV/IR Cut p50 6.04 (21 masters, p95 34.9),
  Unidentified-Broadband 8.90, Baader Semi-APO 5.80, against Optolong L-Ultimate 3nm **1.70** (80 masters),
  SII 1.93 and Unidentified-Broadband-BlueCut 2.01. Relative to the level the spread is far smaller (0.098
  against 0.069 of level), so most of it is that a broadband sky's own sigma is small against its level: the
  same light pollution is many more sigma through a broadband filter. The narrow-field high tail is mostly
  broadband nights, plus the brightest nebulae (M42, Rosette, Seagull), where a degree-2 fit can take
  frame-filling nebulosity for gradient: the fields where the flattened scene itself is least trustworthy,
  and so the ones to inspect before G3 trains on them.
- **For the injection family:** draw the amplitude conditioned on the passband (broadband against line or
  light-pollution filter) and on field width past 10 degrees, in both units, sigma and fraction of level;
  the 10-degree threshold replaces the three bins. Fit numbers: kept p50 0.80, iterations 11, ring 9.3 % of a
  frame (the full store's drizzled masters carry wider rings than G1's bakes), a median 41 s a master single
  threaded.

## 7. Integration

`OnnxTianWenGradientCorrector : IGradientCorrector` in `src/TianWen.AI.Imaging/Onnx/`, sharing
`GraXpertBackgroundExtractor`'s downsample / normalise / upsample / add-back skeleton (extract it to a
base so the two cannot drift); `EnhanceAndEstimateBackgroundAsync` returns the surface, which is what
`tianwen image flatten --save-gradient` already asks for. Selection: the classical
`ClassicalBackgroundExtractor` from background-extraction is the AI-free fallback and the default
when no weights are present (shipped 2026-09-02 as `FallbackGradientCorrector`, GraXpert when its
weights resolve, the classical fit otherwise); the in-house net sits behind the same in-house backend flag as the
other roles (the `n2n`-to-`tianwen` rename noted in the deconvolver plan); GraXpert stays where it
is. With this and P4 the in-house tier can run the whole canonical program.

## 8. Phasing

| Phase | Deliverable | Exit |
|---|---|---|
| P5.0 | **DONE 2026-09-02.** Classical flattener shipped (background-extraction Phases 1 and 2) | G0 |
| P5.1 | Gradient-distribution report (**G1 done 2026-09-03**); whole-frame exporter; airmass control | G1, G2, G3 |
| P5.2 | Arm M and arm S answered with posted comparisons | G4, G5 |
| P5.3 | Injection conditioning and the site prior; real-frame gate defined | G6, G7 |
| P5.4 | v1 exported, wired, contract-asserted | G8 (optional), G9 |

## 9. Open questions

- **Which downsample?** Area-average is the honest choice for a background; GraXpert's exact
  resampler is not known to us and does not need to be, since our extractor derives its own
  normalisation constants and the parity that matters is ours against ours.
- **Mono frames** are natural here (a background is a background). **Decided at G2's design (2026-10-01):**
  the exporter writes each master at its own channel count (one or three) with a presence plane per sample;
  whether the model shares one per-plane net across channels or reads colour jointly (light pollution is
  coloured, and the channels' gradients correlate) is G4's choice, and nothing in the export forecloses it.
- **One surface or two?** A frame without a flat carries both at once: sky glow ADDED, vignetting
  MULTIPLIED (`observed = (scene + glow) x falloff`). One surface applied by subtraction or by division
  (GraXpert's choice) gets one of them right; a model with an additive and a multiplicative output could
  separate them. Decide after G4 shows how far one surface gets on a mixed injection.
- **How the flattener's own residual artefacts enter the training pairs:** they become background the
  net must preserve (the same argument as the star remover's bootstrap plates). Injected gradients
  must be placed independently of where the flattener struggled, or the net learns that removing a
  gradient reveals artefacts.
