# Known Limitations and Root Causes

Why certain limitations and subtle bugs exist or existed -- the *reasons*, not the task list
(open work lives in `../TODO.md` + `todo/`). The point is to not re-learn these the hard way,
and to not "fix" things that are physics rather than bugs. Distilled from since-deleted handoff
notes plus this codebase's recurring failure modes.

## Astrometry / polar alignment

### Near-pole plate-solve is noise-limited by geometry, not by a bug

At very high `|Dec|` (e.g. Dec = -89.97 deg) the live polar-align gauge reads ~1' peak-to-peak
of jitter, and RA appears to swing wildly (3h <-> 21h <-> 1h between consecutive solves). This is
**geometric, not a solver defect**:

- The J2000 unit vector at the pole has `Z ~ -1` and `X, Y` in the ~5e-4 range.
- Small CD-matrix centroid uncertainty from the catalog matcher (~0.5 px ~ 7" over ~120 inliers)
  propagates to ~5e-4 of unit-vector noise = ~1.7' of axis noise.
- RA is geometrically singular at the pole, so its *coordinate* value is unstable even when the
  underlying unit vector is steady. The live tracker sees the unit-vector noise; the RA readout is
  a red herring.

**What to do:** do not chase this with tighter matching tolerances. Median the recovered **axis
vector** (renormalised) over a short window -- that beats the noise down ~sqrt(N) without EWMA lag.
Median the axis (the quantity we care about), NOT the WCS center (medianing the RA-singular center
is what a reverted prototype got wrong). Tracked in `todo/sequencing.md` (polar align).

### Sidereal-frame transport: two timestamps are two J2000 frames

Two pointing vectors captured even seconds apart do **not** share a J2000 frame -- a
topocentric-fixed axis has a J2000 representation that rotates at the sidereal rate. Treating
`v1` (at T1) and `v2` (at T1+~16 s) as co-framed gave Phase A axis recovery a **4-5' sidereal
bias**. Fix: stamp the capture UTC and sidereal-back-rotate the later vector into the earlier
vector's frame before any geometric solve; anchor a single `_referenceUtc` so downstream
normalisation stays in that frame.

This is the same class of error as the fake-mount guide-render bug below: **sidereal is a frame
transform, never an additive offset.**

### Quad-match tolerance mixes units

`StarReferenceTable` quad invariants mix an **absolute-pixel** `Dist1` with **normalised** ratios
`Dist2..Dist6`. A single fixed `quadTolerance` therefore fails when absolute scale drifts (pole
rotation + user knob motion + catalog-driven seed centroids push `Dist1` past the gate) -- quads
that should match get rejected, and the fast path silently falls back to a full solve every tick.
Fix: sweep the tolerance (`FindOffsetAndRotationWithRetryAsync`) and accept the first affine that
passes `Matrix3x2Helper.Decompose` validation (mirror/scale/skew rejection); the Decompose check is
the real correctness gate, not the star count.

### Differential solvers accumulate; always align to a frozen seed

The first `IncrementalSolver` composed each frame's affine onto the *previous frame's output* WCS.
Errors compounded over ~30 frames into a ~5-10' systematic axis bias. The fix was to quad-match
every frame independently against the **frozen seed** reference, so per-frame plate noise is the
precision floor with no accumulation. General rule for any incremental/differential estimator:
re-anchor to an immutable reference, never to your own last output.

### The Tycho-2 blob has one star it cannot address (and held 254 identifiers twice until #396)

Found 2026-09-21 by `RaDecCellEnumerationTests`, which walks every grid cell of the sky and holds the
cell scan against every entry of `CopyTycho2Stars` bucketed into its cell box. Both are properties of
the baked `tyc2.bin.lz`, not of any lookup, and both had been invisible because
`Tycho2LiteLookupParityTests` stepped over a candidate its lightweight lookup could not read.

- **254 stars were in the blob under one identifier twice. FIXED 2026-09-25 (#396).**
  `Get-Tycho2Catalogs.ps1` appended Supplement 1 (the bright Hipparcos and Tycho-1 stars the main
  catalogue lacks) after the main catalogue without asking whether the identifier was already there,
  and 254 of its 17,588 were: TYC 2271-1073-1 is in `tyc2.dat` at V 7.555 and in `suppl_1.dat` at
  V 10.6, and the blob had both, in the same region, encoding to the same `CatalogIndex`. A cell scan
  yielded the index twice (the hover resolve then hit-tested the same position twice, harmlessly), the
  binary search found whichever sorted first, and the two magnitudes disagreed. The raw files
  themselves have no duplicate within either.
  **What they are, measured over the raw files:** every one is a Hipparcos record (flag `H`, Hp in
  place of VT) 0.26 to 1.16 arcsec (median 0.91) from the main star at the common epoch 1991.25,
  fainter in all 254 by a median 2.9 mag, and under the main star's own HIP number with the next CCDM
  component (A in the main catalogue; B in 250, C in 3, P in 1). So each is the faint companion of a
  close double that Tycho-1 saw as one star: Tycho-2 gives the Tycho-1 TYC3 to the brighter
  component (its ReadMe, note 9) and Supplement 1 copies the Tycho-1 identifier onto the companion
  (note 1). **The rule:** the identifier is the main record's, so the baker skips a supplement record
  that reuses one. At an arcsecond and fifteen times fainter the companion cannot be told from its
  primary anywhere the app draws or plate-solves, and no HIP number is lost, since the primary maps
  the same one. **The re-bake is the old blob with exactly those 254 records removed**, checked
  region by region: nothing added or reordered, every removed record's identifier held twice, the
  kept record always the brighter. 2,557,247 stars; the GSC bounds of the five regions whose extreme
  star was a companion shrank by at most 0.98 arcsec, and every other output is byte-identical in
  content. `RaDecCellEnumerationTests` now asserts no identifier is held twice.
- **One star has component 4, and the packed index has two bits for it.** `CatalogUtils.PackTyc2`
  gives `tyc3` a two-bit field (`TYC3_MASK = 0b11`); Tycho-2 main uses components 1 to 3, and the one
  Supplement 1 entry with a 4 (TYC 1327-606-4, V 12.6) encodes as TYC 1327-606-0, which decodes to a
  star that does not exist, so `TryGetTycho2Star` and `TryLookupByIndex` both refuse the index the
  cell scan yields for it. Widening the field changes the bit layout of EVERY Tycho-2 index, which is
  persisted in planner pins and written into test constants (`CatalogIndex.Tyc_6447_45_1`), so it is
  not a one-line change; one twelfth-magnitude component is not worth it today. Pinned as exactly one
  unreadable entry by the same test. **Its HIP number (30075, component D) is kept out of the HIP
  cross-reference by the baker**, which would otherwise load it as TYC 1327-606-0 and put a star that
  does not exist among the catalogue's indices: it did, for one re-bake, once the fix below parsed
  component letters, and `GivenAllCatIdxWhenTryingToLookupThenItIsAlwaysFound` failed on it. HIP 30075
  keeps its components 1 to 3.
- **3,768 Supplement 1 records mapped no HIP number. FIXED 2026-09-25 (found re-baking for #396).**
  The supplement's HIP field is the six-digit number and the CCDM component letter in ONE field
  (`69673A`), and the baker parsed the whole field as an integer, which fails on every letter. Of the
  396 HIP numbers nothing else mapped, 384 resolved to nothing in the app (HIP 375, HIP 570, ...); the
  other 12, Arcturus and Alpha Centauri A among them, were reached through the HR and SIMBAD
  cross-identifications instead. The baker now reads the six digits, as the main parser does its
  field 23: 3,513 HIP to TYC pairs added and 396 numbers newly resolvable, and no number that
  resolved before resolves to another star, since the multi-TYC JSON keeps the main-catalogue entry
  first and the loader resolves a number to its first (checked pair by pair against the raw files).

## Imaging / stretch pipeline

### The AI runner's linear/stretched auto-detect read the canvas ring as sky (FIXED 2026-09-26); an interior zero still sets its floor

**Fixed for the ring, which was the whole of what this archive showed.** `ChunkedNafnetRunner.ApplyInputStretch`
now leaves the canvas ring (`Image.AbsentPixels`, the crop's own absence scan: unusable and connected to
the border) out of both the auto-detect and the stretch's minimum and median, through ONE measurement
(`Image.MinAndShiftedMedian`), and both runners put the ring back to its exact zero after inference
(stretched from a floor above zero it clamps to 0, and 0 unstretches to that floor, so it cannot survive
the round trip alone). Masked rather than cropped, because the same runner serves the full-frame `stack
--enhance` master, whose output keeps its canvas; the exporters, which measure the whole master before
cutting cells, get it for free. Over the 190 retained masters of `2026-09-25-full` (2026-09-26) every
one carries a ring (0.06 to 15.5 percent of the canvas, median 0.45); the floor moves on 108 (77 had a
floor of exactly 0; on the rest a pixel NaN in another channel counted in channel 0), and 9 verdicts
flip, all to linear: three E13 pool sessions (dropped from E13 before the fix), three ASI294MM luminance
masters, and the three Carina-Wide 2025-03-19 masters, an EVAL field whose eval tiles were therefore
exported unstretched while every other field's were stretched. Pinned by `NafnetInputStretchRingTests`
and, end to end through the shipped model, `N2nDenoiserTests.ACanvasRingIsLeftOutOfTheStretchAndComesBackExactlyZero`.

**Every model trained before the fix no longer matches inference exactly, the shipped one included.**
Their tiles were exported with the OLD stretch (a zero-ringed master from a floor of 0) and inference
now uses the fixed one, so for a ringed input the two differ until a re-export and a retrain. Where
the old gate flipped, the fix is a clear improvement (those masters reached the net unstretched); for
the other zero-ringed masters the then-shipped `tianwen_denoise_osc_e2wide_s2` answered differently (its successor,
`convmapb_s2`, was trained on a store baked after the fix, so it matches inference), and
by how much is NOT measured. In E13's 78-session pool the floor moves on 43 sessions, and the median
the stretch maps to 0.25 shrinks to 0.79 of its old value (as low as 0.19). E12 and E13 stay internally
consistent (old stretch throughout, same eval caches), so they read as comparisons within it; the
Carina-Wide 2025-03-19 eval field's tiles were exported unstretched, so its absolute numbers move on a
re-export. Settled since: the shipped model, `convmapb_s2` (2026-10-01), was trained on a store baked after the fix,
so it matches inference, and the comparison owed for its predecessor lapsed with it (#489, closed 2026-09-27).

**What remains: an INTERIOR exact zero (a clipped pixel) is a measurement and still sets the floor**, so
a bright-sky frame with one still reads as stretched. The percentile alternative named below would
cover it and is not taken; no archive master has been seen to need it. The history follows.

`ChunkedNafnetRunner.NeedsStretch` is SAS Pro's heuristic: unit-scale the frame, take
`median(value - min)`, and call anything at or above `AiNafnetInputs.StretchAutoDetectMedianThreshold`
(0.125) already-stretched, skipping `ApplyInputStretch`. It is right for the shape of frame it was
designed around, where sky is a small fraction of the peak. **It is wrong for a linear master whose sky
is a large fraction of it**, and this archive has some.

Measured over all 79 retained masters of `2026-09-full` (2026-09-06): the statistic runs p5 0.0008,
p50 0.0044, p95 0.0449, so the typical master clears the threshold by nearly 3x. **Two exceed it.** The
worse one is a 120 s ASI585 stack whose raw median is 21,013 against a max of 66,060, so its sky sits at
32 percent of full scale with the stars clipped near saturation and a dynamic range of only about 3x. It
is genuinely linear; the heuristic simply cannot tell that apart from a stretched frame. The other sits
at 0.127 against the 0.125 bar, which is a knife-edge rather than a clear call.

**Consequences, and they differ by caller.** `DatasetDegradationExporter` REFUSES such a master
outright rather than exporting pairs from it, so the training path fails loudly and drops the session
(the message names the auto-detect). At INFERENCE nothing refuses: the stretch is skipped and the model
is fed the frame as-is. In this particular case the damage is smaller than it sounds, because the
unstretched median of 0.32 lands near the 0.25 the training tiles carry, so the LEVEL is roughly right
and only the nonlinear SHAPE differs; it is not the 100x level error of the H0 defect
([denoiser-training.md](plans/denoiser-training.md) fact 0). The effect has not been measured.

**Not repaired on a sample of two, and one obvious repair does not work.** The natural discriminator is
skew, since a linear astro frame's brightest pixels sit orders of magnitude above sky while a stretched
one's do not, but this master's bright end is CLIPPED, so its q99.9-to-median ratio is 1.85 and a
skew test would call it stretched too. Anything better needs more than two examples to be tuned on.

**Measured again 2026-09-14 with the auto-crop in front of it (`MasterAutoCropProbe`, the 79 masters of
`2026-09-12-clamped`): both refusals are the MIN anchor, and both are admitted inside the crop.** The
statistic is `median(value - min)`, and on a master with an exact-zero canvas ring the minimum is the
ring, so the statistic is the raw median: 0.321 on the ASI585 SMC master, 0.133 on the eta Car Ha one.
Inside the viewer's crop rectangle the minimum is the darkest SKY pixel and the same statistic reads
0.044 and 0.022, under the bar by 3x and 6x. The bright-sky description above is right about the frame
(its median IS 32 percent of full scale) and wrong about what the heuristic saw: a min that is not the
frame's. Cropping the ring before the exporter's gate admits both sessions; a percentile in place of the
min would do the same without a crop. Neither is done yet; the exporter has no crop step.

### SPCC's remaining error budget is the white-reference sub-type, and it is a few percent

`Tycho2ColorCalibration.WhiteReference` defines the spectrum that renders neutral and defaults to
`AverageSpiralGalaxy` = the SWIRE **Sb** template, matching PixInsight's and Siril's SPCC default.
It resolves a REAL spectrum by record name through `FilterCurveDatabase.TryGetSedByName`: the 25
SWIRE galaxy templates (Polletta et al.) are already embedded in `pickles_sed.gs.gz` alongside the
131 Pickles stellar ones. They are absent from the lookup by colour on purpose --
`FilterCurveDatabase.StarsByColour` names stars alone, so a galaxy can never be matched to a *star's*
colour index -- and that is also what hid them: a white reference carried as a B-V could not reach
them, so it had to stand a B-V-matched star in for the galaxy.

**The stars' own spectra count for more than that, and were wrong until 2026-12-31** (#3062). The table that
says which spectrum a star of a given B-V gets held the M giants 0.16 to 0.32 too blue, so an orange giant got
an M giant's spectrum. Measured on the star lists of 25 finished stacks of open nights through wide filters
(28,845 stars, four cameras: L-Quad Enhance, IDAS LPS-D3, UV/IR cut, Semi-APO), old table against
`StarsByColour`: the reddest stars ask for 1.33 against 0.99 times the red the others do, 91 against 94 % of the
stars are kept, and one star scatters by 16.1 against 14.6 % in red and 16.1 against 13.1 % in blue. The
balance's red moves by +2.7 % (-1.5 to +5.5) and its blue by -2.7 % (-5.2 to +2.1). The library holds up to three
spectra under one name, an ordinary star's and its metal-poor and metal-rich ones', so each is known by the colour it
shows itself; with one of each name alone the stars agree as well. **What is left is a slope in
blue** (hot stars ask for 1.11 of the balance's blue, stars redder than B-V 1.1 for 0.92 to 0.95), **and about
half of it is the noise of the catalogue's colours.** Tycho-2 gives a star's magnitude to 0.013 mag below 9 and
to 0.10 mag over all of them ([HEASARC](https://heasarc.gsfc.nasa.gov/w3browse/all/tycho2.html)), so a faint
star listed as very blue or very red is less so on average. By brightness, what the same stars ask for beside
the balance:

| V | hot stars, B-V below 0.2: red / blue | B-V 1.1 to 1.4 | redder than 1.4 |
|---|---|---|---|
| below 9.5 | 1.04 / 1.05 | 0.98 / 0.92 | 0.94 / 0.96 |
| 9.5 to 11.25 | 1.04 / 1.06 | 1.02 / 0.94 | 0.99 / 0.96 |
| 11.25 to 12 | 0.94 / 1.11 | 1.07 / 0.93 | 1.18 / 0.87 |
| fainter | 0.83 / 1.19 | 1.19 / 0.85 | 1.33 / 0.76 |

Where the bright ones' own slope comes from is not known. The faint ones pull the balance a little: on the stars
brighter than 11.25 alone its red comes out 2 % stronger through a 3 nm filter (27 stacks with a hundred of them) and
1 % through wide ones (20 stacks), where blue also comes out 2 % weaker, with 0.7 to 0.9 % of its own uncertainty.
The fit still takes them all.
Three things that look wrong in the model were tried on the same stars and are not the cause: the sensor's
sensitivity that `BuildChannelThroughputs` counts twice (the colour curves hold it already), a spectrum added up
as energy where a camera counts photons, and a plain UV/IR cut, for which no curve is found. Each moves the
balance by less than 1 % in the middle of the 25 stacks, and none makes the stars agree better in red and in
blue.

Everything below was measured on one SMC OSC master (QHY294C / IMX492, 221x60s, 3837x2619), and the
ordering is the point -- it says where accuracy actually comes from:

| source of error | effect on the fit | status |
|-----------------|-------------------|--------|
| no white reference at all | the difference between a green cast and neutral | fixed |
| B-V-matched star vs the real Sb spectrum | R 0.527 -> 0.463, B 1.205 -> 1.300 | fixed |
| **spiral sub-type Sa / Sb / Sc** | **R 0.456-0.475 (4 %), B 1.256-1.333 (6 %)** | **dominant, open** |
| optical filter not in the header | **R -5.2 %, B -2.2 %** (measured with the REAL LPS-D3 curve) | fixed for this rig |
| clipped stars in the fit | R 1.7 %, B 1.6 % | fixed |
| aperture radius 4 -> 18 px | R 0.8 %, B 0.7 % -- flat | not a lever |

Two things follow. **The sub-type is the knob**, not the maths: PixInsight's exact "average spiral"
spectrum is not published, so if a PI fit on the same data disagrees by a few percent, reach for
`WhiteReference.SpiralSa` / `SpiralSc` before suspecting the integration. And **the white reference
makes SPCC much less sensitive to a missing filter curve** than it looks: before the reference
existed, naming this frame's IDAS LPS moved the fit by -17 % / +22 %; with it, the same rename moves
it -4.3 % / -2.6 %, because the reference is integrated through the *same* throughput and any
band-dependent factor common to both cancels in the division. Only the interaction between the
filter's notches and the differing spectral shapes survives. That is also why the photon-vs-energy
lambda weighting in `FilterCurve.IntegrateSedThroughput` does not bias the result -- but the
guarantee only holds while star and reference go through literally the same code, which is what
`IntegrateBandRatios` is for.

Reproducibility, as a cross-check on the whole chain: the same night's data at three stages of APP
processing -- full frame, cropped, and cropped + light-pollution-corrected + background-neutralised
-- fits R = 0.463 in all three (identical to 3 dp) and B within 1.3 %.

#### The filter curve we have is not the filter that took the data

The SMC frames above were shot through an **IDAS LPS-D3** (formerly NGS1). `filter_curves.gs.gz`
embeds **`IDAS_LPS_P3_LIGHT_POLLUTION`** and no D-series curve at all. P and D are different filters,
not spellings of one: per the vendor's own page the **D3 is a NOTCH filter**, suppressing OI 557.7 nm,
NaI 589.0 / 589.6 nm and OI 630.0 / 636.4 nm, where the P-series is a broad multi-band shaped to
preserve continuum colour. So the **-4.3 % / -2.6 % row above was measured with the P3 curve standing
in** and indicates the SCALE of an unmodelled LP filter, not the D3's actual effect. Do not quote it
as the latter.

Two ways to get this wrong, and the second is worse:

- **Writing `FILTER = 'IDAS LPS-D3'` resolves to nothing.** `TryMatchFilter` gates on
  `shared * 2 >= keyTokens.Count`, and `IDAS_LPS_P3_LIGHT_POLLUTION` tokenises to five
  (`idas lps p3 light pollution`) of which the D3 name shares two -- `p3` and `d3` are different
  tokens -- so 4 < 5 rejects it. The throughput falls back to sensor QE x CFA, which is exactly what
  the current `FILTER = 'RGB'` already produces. Rewriting the file changes no number.
- **Writing `FILTER = 'IDAS LPS-P3'` DOES resolve** (three of five tokens, passes the gate) and is the
  actively harmful option: SPCC would integrate a transmission curve the light never passed through
  and return a confidently wrong triple. Same failure shape as the phantom `CFA_R` -> `BAADER_R`
  fuzzy match that this session removed -- one token apart, entirely plausible-looking.

**That token gate is therefore load-bearing and is pinned by a test**, because loosening the matcher
(a natural-looking "be more forgiving about filter names" change) would silently start resolving D3
to P3. A near-miss must stay a miss.

#### FIXED: the D3 curve was digitised from the vendor chart, mechanically and checkably

The vendor publishes the spectrum only as a PNG plot, and a curve read off a chart BY EYE must never
be entered as if measured -- it would shape the entire colour calibration while looking
authoritative. So the extraction is a tool instead:
**`tools/digitize-filter-curve/digitize_filter_curve.py`**. It calibrates off the chart's own
gridlines (fitting a uniform grid rather than thresholding, which is what separates a gridline from a
legend border -- on this chart the gridlines run 410..1173 px and the legend's borders 637..638, so
length cannot tell them apart), selects the filter's black trace against the coloured lamp/line
traces, excludes the legend box (it holds a black line SAMPLE, ink of exactly the right colour at a
wavelength where the filter is opaque -- ~29 % at 760 nm, where the truth is 0), and takes the ink's
vertical centroid per column.

**It re-draws the result back onto the source chart** (`--overlay`), which is the only real proof, and
it validates against prose the vendor wrote rather than against the chart it read:

| vendor states blocked | extracted |
|---|---|
| OI 557.7 nm | 1.8 % |
| NaI 589.0 / 589.6 nm | 3.4 % / 2.6 % |
| OI 630.0 / 636.4 nm | 1.4 % / 10.9 % |

Peak 96.6 %, 852 samples over 349..1200 nm. Those five wavelengths took no part in building the curve
or calibrating the axes, so their landing in the notches tests the digitisation and the scaling
together. A mis-set axis range or an unconverted percent would not produce this.

**Local curves survive re-import, which is the part that needed designing.** `filter_curves.gs.gz` is
rebuilt WHOLESALE from upstream by `tools/import-sasp-data`, so a curve appended by hand would be
destroyed by the next import with no sign in the diff. Local additions therefore live as committed
CSVs in `tools/import-sasp-data/local-filters/` and are merged on every run; `--merge-only` rebuilds
from the existing file plus those CSVs with no upstream fetch. The CSVs are in CHART units (nm,
percent) so a row can be checked against the plot by eye, and the importer converts to the database
convention (**Angstrom, fraction 0-1**) once, with a guard that refuses a file already in fractions --
percent where a fraction is expected makes a filter 100x over-transmissive and every calibration from
it confidently wrong.

**Measured effect on the SMC master**, `FILTER` card patched in place to `IDAS LPS-D3`:

| | no filter term | with the D3 curve |
|---|---|---|
| SPCC fit | R 0.464, B 1.301 (585 stars) | **R 0.440, B 1.273** (563 stars) |
| sensor luma weights | 0.3550 / 0.4064 / 0.2386 | 0.2488 / 0.4562 / 0.2951 |

so **R -5.2 %, B -2.2 %** -- close to the -4.3 % / -2.6 % the P3 stand-in had predicted, which
retrospectively justifies that estimate as a scale indicator while not being the number itself. The
luma-weight shift is the independent confirmation that the curve reaches the throughput rather than
merely resolving by name: red falls and green/blue rise, which is what blocking the red OI lines and
the sodium doublet must do.

Two things the importer's own history left behind, both fixed: it resolved the repo root by counting
`".."` and was one short, so every defaulted path landed under `tools/` -- and
`Directory.CreateDirectory` then made an empty `tools/src/TianWen.Lib/Astrometry/Catalogs`, untracked
and so invisible to `git status`. The root is now found by searching upward for `src/TianWen.slnx`, a
FILE the real root has and a stray output directory cannot manufacture; a directory marker was tried
first and was defeated by that very decoy.

### FIXED: an auto-stretch that cancelled the white balance it was given

**Root cause: `Linked` replicated channel 0's STATS instead of sharing one CURVE.**
`StretchSolver.ComputeStretchUniforms` set `ch1 = ch2 = ch0` and then scaled each copy by *that
channel's own* WB multiplier, which yields three different curves whose anchors move in lockstep with
the multipliers they are meant to reveal. Channel c's curve was fitted so `median0 * wb_c` lands on
the stretch target while its data arrives as `median_c * wb_c`, so the rendered ratio came out as
`median_c / median0` -- `wb_c` divided out exactly. A white balance had no effect on a linked render.
`MasterPreviewRenderer` compounded it by rendering `Unlinked`, which absorbs a per-channel gain by
design.

Measured on the SMC master, downsampled to 960x655, before the fix:

| WB handed to the renderer | rendered mean R,G,B | p99 | p99.9 |
|---------------------------|--------------------|-----|-------|
| 1.003 / 1 / 0.999 | 28.31 28.72 27.70 | 71 74 70 | 147 147 144 |
| 0.341 / 1 / 0.850 | 28.29 28.72 27.70 | 71 74 70 | 146 147 143 |
| 0.536 / 1 / 1.186 | 28.30 28.72 27.70 | 71 74 70 | 146 147 144 |

Three very different white balances rendering to within 0.02 of a byte of each other, so SPCC's
colour never reached the display and anything judging a WB change from one of these PNGs was
measuring nothing. The evidence is deliberately an internal A/B -- same renderer, same file, three
WBs -- because no external image can settle it: a finished edit carries a hand-chosen stretch, star
separation and saturation work, so its channel statistics say nothing about what an auto-render
should produce. **Do not use a finished edit as a target for this renderer.**

**The fix, in three parts.** `Linked` now derives ONE curve from the mean of the per-channel
WB-applied medians and MADs and writes it into all three uniform slots, which is PixInsight's and
Siril's linked STF; the shader needed no change, because Linked and Unlinked always differed only in
the uniforms. `MasterPreviewRenderer` renders `Linked`. And `ViewerActions.DefaultStretchMode` is
`Linked`, so a fresh viewer shows the calibration instead of a mode that discards it. Pinned by
`StretchLinkedWhiteBalanceTests`.

**`Unlinked` still absorbs the auto calibration, and that is correct.** A per-channel
auto-normalising curve neutralises the background, which is the entire purpose of an unlinked
stretch; the MANUAL white balance survives there because only the AUTO half scales the stats (see the
`shaderWhiteBalance` split in `StretchSolver`). The two modes now differ in behaviour rather than
merely in which stats they copy, which is what makes the PixInsight names finally mean the same thing
here as they do there.

**FIXED, and found by the fix above: background neutralisation ignored the white balance.** Once the
calibration reached the display, the SMC master rendered visibly, wrongly BLUE -- and pressing NeutBg
did nothing, reporting gains of `1.00 / 1.00 / 1.00`. Both facts had one cause. The gains run BEFORE
the WB multiply (`pedestal -> bg-neut -> WB -> curve`), and `ComputeGains` honoured its
`whiteBalance` argument for `MinPivot` only -- Mean, the default, ignored it. So on a master whose
background APP had already equalised, Mean correctly answered "already neutral", and the SPCC triple
then took the post-WB background to a **2.66x blue-over-red** imbalance:

| | pre-WB bg | x WB | post-WB bg |
|---|---|---|---|
| R | 0.0019 | 0.464 | 0.000882 |
| G | 0.0020 | 1.000 | 0.002000 |
| B | 0.0018 | 1.301 | 0.002342 |

Every method now solves for a neutral POST-WB background: the method picks a pivot LEVEL over the
WB-applied backgrounds and each channel's target is that level divided back through its own
multiplier. On the numbers above this lands all three on 0.001741 exactly (B/R = 1.0000). A neutral
or absent WB reduces to the previous arithmetic bit-for-bit, so an uncalibrated image is untouched.
`AstroImageDocument` passes its calibration in, keys the per-method gain cache on **(method, WB)**
(keyed on method alone it would serve gains solved for a stale triple -- the same
stale-cached-projection shape as a palette-derived texture outliving a theme switch), and a
calibration landing after a neutralisation re-solves it. Pinned by `BackgroundNeutralizationTests`.

**The gain readout is F4, not F2, and that is load-bearing.** The gain is affine about 1.0
(`out = v*g + (1-g)`) while a sky background sits near 0.002, so the gain that fixes a 2.66x cast is
`(0.9981, 1.0003, 1.0005)` -- three `1.00`s at two decimals. The readout said "this did nothing" over
an image it had visibly just fixed, which cost real time in diagnosis.

**The remaining order note:** the industry sequence is neutralise, calibrate, then stretch linked,
and `MasterPreviewRenderer` follows it (its per-channel stats are pre-folded into post-bg-neut space
before the shared curve is derived).

**Still open: TianWen's WB triples are not directly comparable with PixInsight's digit-for-digit.**
PI applies its own normalisation, so establish both conventions before reading a disagreement as an
error in either. The white-reference sub-type remains the largest term in our own error budget (Sa /
Sb / Sc span 4 % in R and 6 % in B).

The master these were measured on (`*-lpc-cbg.fits`) is **linear**: 99.7 % of its pixels sit within
1 % of the sky floor, the median is at 0.046 of full range and only the top 0.01 % passes 0.34. APP's
"cbg" is a calibrated *background* (light-pollution correction plus background neutralisation, and it
makes the three channel backgrounds identical to 5 decimal places), not a stretch -- which is exactly
why the sky-background gray-world fallback measured (1.003, 1.000, 0.999) on it and looked like a
successful calibration.

### CPU/GPU stretch mirror drifts silently

The stretch math runs twice (GLSL shader + CPU mirror for TUI/tests). They diverge silently unless
every stage is mirrored. Concrete bugs this produced: bisection direction inverted in
`ConvergeStretchFactor`; WB applied before shadow on GPU but shadows derived from pre-WB stats
(WB-reduced channels clamped to zero); LUT divisor `lut.Length-1` (CPU) vs hardcoded `32` (GLSL);
`stretchMode` enum mapped wrong so Unlinked hit the Luma path on GPU only. See the
"Stretch Pipeline: CPU/GPU Mirror" section in `../CLAUDE.md` for the contract that prevents this.

### A dataset session is one target through one FILTER, and the canonical filter name cannot say which

**Fixed 2026-08-02**, before it was ever observed: the build had only been exercised on the broadband
reference archive, and this would have surfaced on the first narrowband-bearing run of
`D:\Astro-Pics`. Recorded because the obvious fix is the wrong one, and because the same reasoning
will apply to whatever gets added to the session key next.

`SessionDiscovery.GroupSessions` keyed sessions on `(SessionDir, Instrument, Target)` with no filter.
The code argued against itself: the comment immediately above the key says a dated LIGHT folder
"routinely holds several pointings distinguished only by OBJECT, and mixing them would both break
registration and poison the session-relative star-count gate". Exactly the right reasoning, applied
to Target and not to Filter.

On a **mono narrowband archive** the consequences were concrete, because Ha and OIII of one target on
one night land in one folder under one OBJECT:

1. **The star-count gate sees a bimodal population.** `SessionFrameAnalyzer.ApplyGate` is MAD-based
   and session-relative, which is right, but OIII detects far fewer stars than Ha through equivalent
   filters. The OIII frames sit in the left tail and are rejected as `StarCountTooLow` for being a
   different filter rather than for being bad. `maxRejectFraction` caps the damage at 50%, which is
   still half a night of good data.
2. **`SessionRegistrar` integrates one master per session**, so Ha and OIII frames are stacked
   together. The result is not a line master and not anything else either. For an N2N dataset that is
   a corrupted training target, produced silently.
3. **Flats are filter-specific**, and `CalibrationResolver` picks the flat from `Lights[0]`, so a
   filter-mixed session calibrates everything against whichever filter happened to sort first.

**The trap: keying on the canonical filter name does not fix it.** The natural move is to copy what
`MasterGroupKey` compares on, which is `Filter.Name` plus `Bandpass`. That fails on real data, because
`Filter.FromName`'s patterns are **anchored** (`^\s*...\s*$`): `"Ha"` parses, but `"Ha 3nm"`,
`"OIII 3nm"` and `"Antlia ALP-T"` match nothing and all canonicalise to the single value
`Filter.Unknown`. A key built from the canonical name alone therefore merges Ha and OIII right back
together for precisely the archives the split exists to separate, while looking correct in any test
whose fixture spells its filters `"Ha"` and `"OIII"`.

The session key is `(SessionDir, Instrument, Target, FilterOf(frame))`, where `FilterOf` is the
canonical name when the header parsed and the **trimmed raw header text** when it did not.
`Bandpass` is deliberately absent: it is a function of the canonical name for every recognised
filter and `None` for every unrecognised one, so it partitions nothing the name does not.

**Identity is not interpretation, and the key deliberately stays on the identity side.**
`FilterCurveDatabase` ships 180 spectral curves with fuzzy name matching, and it is the right tool
for asking *what lines does this filter pass* (measure the throughput at 4861 / 5007 / 6563 / 6717 Å;
see [plans/narrowband-colour.md](plans/narrowband-colour.md)). It is the wrong tool for asking
*are these two frames the same filter*. Resolving the session key through it would make a pure,
synchronous grouping function depend on an async embedded-resource load, and fuzzy matching would let
two genuinely different filters that both land on one curve entry collapse into a single session,
which is the merge this whole entry is about.

Two properties worth keeping if this key changes again. **Over-splitting is the safe direction**: an
over-split session still registers to a valid master and any remainder below `MinSubsPerSession` is
dropped through a reported counter, whereas a merge corrupts a master silently. And **the id only
grows when the new field is present**, because `test-sessions.txt` is a stable per-id hash, so an id
that does not move cannot change train/test sets; every broadband session built before filters
entered the key keeps its exact id and its exact assignment.

**A frame with no `FILTER` card at all needs a declaration, not a better parser.** N.I.N.A. does not
model a hand-fitted filter, which is how a dual-band usually goes onto an OSC, so those frames carry
nothing to key on. `.tianwen-meta.json` (`FrameMetaSidecar`) declares it per directory, cascading
like `.gitignore`, applied at the frame source so lights and their flats learn it together. Format
and the reasoning behind fill-only semantics:
[plans/ai-denoise-deconv.md](plans/ai-denoise-deconv.md).

See [docs/plans/narrowband-colour.md](plans/narrowband-colour.md) for what the archive sweep is
otherwise wanted for.

### FIXED: a brand token alone won the fuzzy filter match, so a duo-band resolved to a dichroic

**Root cause: the coverage gate only ever asked about the KEY, and a two-token key is BRAND +
CHANNEL.** `FilterCurveDatabase.TryMatchFilter` scored a candidate on shared tokens and admitted it
when `shared * 2 >= keyTokens.Count`. For a key like `OPTOLONG_B` that is two tokens, so matching the
brand alone satisfied it, and the score penalised only the key's *extra* tokens -- never the needle's.
The needle's most discriminating word could match nothing at no cost:

| written `FILTER` card | resolved to | what that curve actually is |
|---|---|---|
| `Optolong L-eNhance` | `OPTOLONG_B` | a broadband blue LRGB dichroic, for a dual-band Ha+OIII |
| `Optolong L-eXtreme` | `OPTOLONG_B` | same |
| `Optolong L-Ultimate` | `OPTOLONG_B` | same |
| `Optolong L-Quad Enhance` | `OPTOLONG_B` | a filter the database does not carry at all |
| `IDAS` | `IDAS_NBZ` | whichever IDAS curve had fewest tokens, so a dual-band for a bare brand |
| `CFA_R` | `BAADER_R` | a mono dichroic, put into a modelled OSC throughput |

The correct entries lose because they are *longer*: `SONY_CMOS_B-UVIRCUT_/_OPT._L-ENHANCE` is seven
tokens, so `Optolong L-eNhance` covers two of seven and the half-coverage gate rejects it, leaving the
field to the brand's two-token LRGB curves. The bare-token forms (`L-eNhance` with no brand) were
already tested and already returned false; adding the brand is what flipped it, and no test wrote the
brand.

**This is the bad failure mode, not the mild one.** A missing curve makes SPCC decline, which is
visible. A wrong curve is used as if it described the glass in the light path: the `CFA_R` instance
skewed a real SPCC fit until it was found by hand, and it is recorded in
`StretchTests_NewPipeline` as one of four causes that "each moved the fit".

**A second route to the same wrong answer, found by adding a curve.** `OPTOLONG_L_QUAD_ENHANCE`
captured L-eNhance, L-eXtreme and L-Ultimate, and `OPTOLONG_L_ULTIMATE` would capture L-eNhance and
L-eXtreme -- not through a two-token key this time, but because `optolong` plus the single letter `l`
already clears half-coverage on a three- or four-token key. Two gates, because one does not cover the
other:

| gate | rejects because | catches |
|---|---|---|
| document frequency | an unmatched KEY token names exactly one curve, so it is what makes that curve specific | `L-eNhance` -> L-Quad Enhance (`quad` names one curve) |
| two-sided token difference | needle has a token the key lacks AND key has one the needle lacks, so the names diverge | `L-eNhance` -> L-Ultimate (`ultimate` names SEVEN, so frequency is silent) |

Frequency is measured over the catalogue rather than hand-listed, because the distinction is not
lexical: `idas` unmatched by `LPS-D3` must be ALLOWED (three curves, a brand), `light`/`pollution`
unmatched by `IDAS LPS P3` must be allowed (two each, a series suffix), `quad` names one.

The two-sided rule is far narrower than it sounds, because **a one-sided difference still resolves in
both directions** -- a name that says LESS (`LPS-D3` leaves `{idas}`, `Askar D1` leaves
`{colourmagic}`) and a name that says MORE, which is what a real filter-wheel slot looks like
(`Baader R CCD 31mm` leaves `{ccd, 31, mm}`). Single-character tokens deliberately COUNT: `Baader B`
against `BAADER_R` is `{b}` versus `{r}`, exactly the divergence that must be refused. And a
tokenisation artifact cannot trigger it, because `Askar Colour Magic D1` normalises to the curve's own
name and returns on the exact path first.

**Fix:** a key of two tokens or fewer must be covered in FULL. The bare-channel-letter path (a needle
of `R` or `Ha`, which shares no token with any key but ends one) is explicitly exempt, since one
token is all it ever had to offer. Pinned by `ABrandTokenAloneIsNotAFilterMatch` over all six rows
above, by `AOneSidedTokenDifferenceStillResolves` / `ATwoSidedTokenDifferenceIsRefused`, and by
`TheColourMagicDuoBandsPassTheirOwnLineAndBlockTheOther`, which pins the names beside the physics.
The "second route" above (a new curve capturing its own siblings) is pinned separately by
`AddingASpecificProductDoesNotCaptureItsSiblings` -- re-run `ReportKnownLightPollutionFilters` after
adding any curve and read every line, including ones you did not touch.

**Optolong's duo-bands genuinely are not in the database except pre-convolved with a sensor**
(`SONY_CMOS_*-UVIRCUT` / `CANON_FULL_SPECTRUM_*` x L-eNhance / L-eXtreme / L-ULTIMATE), so "no match"
is the honest answer for a bare **L-eXtreme**. Standalone light-pollution / duo-band coverage is
`IDAS_LPS_D3`, `IDAS_NBZ`, `ASKAR_COLOURMAGIC_D1` (OIII+Ha), `ASKAR_COLOURMAGIC_D2` (OIII+SII),
`OPTOLONG_L_QUAD_ENHANCE` (quad-band), `OPTOLONG_L_ULTIMATE` (dual 3 nm) and `OPTOLONG_L_ENHANCE`
(tri-line) -- **all seven digitised here** from vendor charts by `tools/digitize-filter-curve/`, the
chart-unit CSVs under `tools/import-sasp-data/local-filters/` (see the `digitize-filter` skill for the
chart families, the gates and the retraction manifest). Upstream adds only
`IDAS_LPS_P3_LIGHT_POLLUTION`, `OPTOLONG_L-PRO_LIGHT_POLLUTION` and `SVBONY_SV260`.

### L-eNhance is TRI-LINE, and Hb 486.1 is the one wavelength that identifies it

Not a labelling nicety: its blue window is **23 nm** wide (the vendor annotates it "FWHM OIII&Hb"), so
the channel that looks like OIII carries OIII **plus H-beta summed together**, and anything unmixing an
OSC frame shot through it on a strictly two-line Ha/OIII model is solving the wrong system (see
[plans/narrowband-colour.md](plans/narrowband-colour.md)). Nor is the band flat: **Hb 486.1 reads
96.4% against OIII 500.7's 85.9%**, because the band centres near 490 and 500.7 sits on its falling
shoulder.

**Hb 486.1 is also the identity check against L-Ultimate**, whose 3 nm blue band reads **0.0%** there.
Optolong have published charts under the L-Ultimate name that are actually L-eNhance, and that one
wavelength separates them. Pinned as a pair by `TheEnhanceIsTriLineAndPassesHBeta` and
`TheUltimateIsTwoNarrowBandsAndDoesNotReachHBeta`.

**This is why the ZOOMED charts matter.** At the ~1 px/nm of a full-range chart you cannot tell whether
Hb falls inside the blue band; at 9 px/nm you can. A wide chart yields a curve that looks fine and
loses the one fact that distinguishes the filter. The cost: L-eNhance has no full-range chart, so its
out-of-band is ASSERTED (zeros at 350/460/525/630/680/800) rather than measured -- each band is
bracketed by measured zeros, but UV/IR leakage is invisible to it.

SPCC declines on the two ColourMagic curves, and **the curve is not what is missing** -- the SED
library is (see the narrowband entry below). They are here for sensor-matched luma weights, for the
narrowband colour work where which line lands in which CFA channel is the whole question, and as the
pre-convolved response a duo-band OSC frame must be modelled through rather than the bare CFA.

### FIXED: `LoadAsync` built its task as the `CompareExchange` argument, so every racing caller loaded

**Root cause: an argument is evaluated before the call it is passed to.**

```csharp
var existing = Interlocked.CompareExchange(ref _loadTask, Task.Run(() => DoLoad(ct)), null);
if (existing is not null) return new ValueTask(existing);
```

`Task.Run(...)` runs whether or not the CAS wins. A loser returned the winner's task -- correctly
waiting for a complete load -- and then let its own `DoLoad` run on in the background, where
`ImmutableInterlocked.Update(..., current.AddRange(incoming), ...)` **appended** a second copy of
every curve. Two concurrent callers turned 180 filters into 360 and 16 sensor curves into 32. Not
merely a wrong count: `TryMatchFilter` enumerates `_allFilters`, so every candidate was scored twice.

And the flag led the data. `Interlocked.Exchange(ref _loaded, 1)` was reached by the CAS winner
*before* `DoLoad` had run, so `IsLoaded` answered true over an empty database -- the same shape as the
viewer's SPCC guard declining against a database nobody had loaded.

**Fix:** publish a `TaskCompletionSource` placeholder first, do the work behind it, and raise
`_loaded` only once the data is there; the two accumulating arrays now REPLACE rather than append, so
they cannot double however they are entered.

**Why it survived a green suite: the count tests only fail on the interleavings that race.** The full
suite passed at 178/16 the run before, and failed at 356/32 under a narrower `--filter` that happened
to schedule two loaders together. The invariant is *duplicate-freeness*, which holds under every
interleaving, so that is what `ConcurrentLoadsLeaveNoDuplicateCurves` asserts -- eight concurrent
loads, then distinct names. A count is one consequence of the invariant, not the invariant.

### A narrowband stack has no colour path, and naive HOO is uniformly cyan by construction

Two separate things, both easily mistaken for a broken colour pipeline.

**SPCC has no per-star spectrum, so mono Ha/OIII/SII masters get no calibration.**
`Tycho2ColorCalibration.ComputeSpectrophotometricWhiteBalance` integrates a Pickles SED against QE x CFA x filter. That is
the right model for a broadband frame and a rougher one for a 3 nm passband: a Pickles template is a spectral *type average*
and cannot know whether a given star shows Ha in absorption or emission. Composed of three mono masters, a picture's palette
is whatever channel assignment plus per-channel autostretch produce.

**A colour camera behind a line filter is another case, and since 2026-12-31 its balance counts** (ADR-14 of the plan below):
every star of the field shines through both windows into one frame, so their colours say how strongly the camera sees each.
How good that is, and what it is not (a calibrated ratio of two lines), stands there with the measurement. Per-star spectra
(Gaia, #684) would make it better.

**Naive HOO is rank-deficient.** `R = Ha`, `G = OIII`, `B = OIII` makes G and B the *same array*.
Two independent signals in a three-dimensional colour space means every OIII region lands on exactly
one hue (cyan), and no stretch, saturation, WB or curve can produce blue from it. If an HOO master
renders uniformly teal, the renderer is working correctly and the palette is the problem. The fix is
to introduce a third quantity, normally ~15% Ha mixed into blue standing for H-beta (the Balmer
decrement ties Hb to Ha; intrinsic ratio 2.86, with dust extinction accounting for the gap between
that 0.35 and the 15-20% used in practice).

Both are planned, with the algorithms and nineteen ADRs, in
[docs/plans/narrowband-colour.md](plans/narrowband-colour.md). For a colour camera's two lines three palettes are there, Foraxx first
(ADR-15, ADR-19): oxygen teal, and gold where both lines are strong; and before a palette the lines can be taken apart (ADR-16) and made
equally bright (ADR-17).

### Normalisation invalidates derived floors

`ScaleFloatValuesToUnitInPlace` sets `MaxValue = 1`. A MAD floor written as `invMax * 0.5f` then
collapses to `0.5` -- half the dynamic range -- pinning every masked MAD and driving shadows ~28x
too high. Lesson: floors/thresholds derived from `MaxValue` (or any pre-normalisation scale) break
the moment the image is rescaled. Use a fixed bin-width floor (`0.5/65535`) that is correct
regardless of normalisation state. (See also the `Image` mutability notes in `../CLAUDE.md` --
`ScaleFloatValuesToUnitInPlace` mutates in place and leaves the original `MaxValue` inconsistent.)

### An uncalibrated master flat under-corrects by its own offset fraction (FIXED 2026-08-03)

A recorded flat is `offset + signal`. `BuildFlatMaster` normalised each frame to mean=1 and
medianed them, which divides the offset in, so the master described a flatter field than the
illumination it stood for and the correction applied to the lights was scaled by
`signal / (offset + signal)`. Measured on a real ASI533MC Pro frame: bias 788 ADU under a flat at
38,912, so 2.03%, leaving about 0.41% of a 20% corner vignette uncorrected.

Two reasons it went unnoticed for so long, both worth remembering. Half a percent of residual
vignetting is genuinely invisible in a stretched picture, so no amount of looking at output would
have found it. And the archive's dark-flats made the gap look filled: 17,697 of them were scanned,
grouped and cached by every run, and never handed to a builder, so the folder listing said the
calibration existed.

It matters for the training set more than for a picture. The residual is a smooth,
position-dependent multiplicative error that is **identical in every sub of a session**, so it
survives every Noise2Noise pair intact and is exactly the kind of structure a denoiser learns as
signal rather than removes.

Fixed by subtracting a master bias from each flat before normalising. Bias rather than dark-flat
because at flat exposures they are the same measurement (a 1.09 s dark-flat medians 784 against the
bias's 788, dark current over a second on a cooled sensor being nil) and bias needs no exposure
match. See `MasterFrameBuilder.BuildFlatMaster`, pinned by `MasterFrameBuilderTests`.

### A flat with no optics cards matched every light on its camera (FIXED 2026-09-17)

`CalibrationResolver` refuses a flat whose `TELESCOP` or `FOCALLEN` differs from the light's, and
treated a card missing on either side as a match. SharpCap writes neither card on a flat (and only
`FOCALLEN` on a light), so every SharpCap flat was a candidate for every light on that body, and
temperature chose among them. The `2026-09-16-flatfloor` bake shows two wrong picks:

- the ASI585's 24 mm eta Car session, which has no flat of its own, got the 289 mm ZS61 flat shot
  103 days earlier through a different filter;
- the ASI1600MM's Luminance session got the Ha flat from 12 days earlier over its own flat from the
  next day, because the Ha set was 10 C nearer the lights' setpoint.

Nothing looked wrong, because a flat from another train still divides out to a plausible picture;
only the calibration map, which records the right association and is never read by code, said so.

**Unknown means NOT REFUSED, never proven.** A flat is now used when its cards prove the train (an
optics card stated on BOTH sides and agreeing, `CalTrain.ProvesOpticsOf`) or when it was shot within
`CalibrationResolver.UnprovenFlatMaxDays` (14) of the lights. The ranking is: filter first, then
card-proven ahead of date-proven, then the old score for the first kind and the distance for the
second, never the closest temperature. The filter has to lead: ranked after the proof, the ASI533's
N.I.N.A. L-Ultimate 3nm flats (whose `FOCALLEN` proves the Samyang) outranked sixteen SharpCap
sessions' own broadband flats, one of them 0.89 days away. **And the filter has three answers, for
the same reason the optics do**: the same filter costs nothing; a filter stated on only one side
ranks behind it (`FlatFilterPenalty`); two stated filters that differ are no candidate at all
(`StatesAnotherFilter`, the owner's call of 2026-10-01: a broadband set flat-fielded the Uranus-C
dual-band Lagoon; `tianwen stack` keeps to it too since 2026-12-29). With the middle case scored as a full mismatch, a session whose filter comes from
a sidecar saw its own card-less flat from that morning as exactly as wrong as the narrowband set 575
days away, and the proof tier picked the narrowband one.

**What "the same filter" and "stated on one side" mean was settled by the archive-wide FILTER merge
(2026-10-01)**, which found three ways the rule above misread a filled-in archive:
- **A spelling is not a second filter** (`Filter.SameIdentity`, behind `MasterGroupKey.SameFilterAs`):
  an unrecognised filter's identity is its header text, and the QHY294C 2026-08-16 flats state
  `IDAS LPS-D3` while their lights now state `IDAS LPS D3`; compared as text, the refusal left both
  2026-08-01 sessions no flat. Letters and digits are the identity, case, spacing and punctuation
  are not.
- **A filter stated by the FLAT alone costs nothing inside the lights' campaign** (14 days), and 500
  beyond it. Against lights that state none, the flat's filter is evidence only through its date:
  charged everywhere, the 2024-02 Vela panels in Astro-Unsorted moved from their 2024-02-10 set to a
  card-less one 406 days away the moment the merge wrote `IDAS LPS D3` into it, while beyond the
  window the 500 still keeps the Rosette 2024-12-29 lights off a narrowband set a year later.
- **A calibration frame counts once, whichever names reach it** (`CalibrationResolver.IsCopyOfAFrameSeen`):
  the same camera, start time, exposure and size met again in ANOTHER folder is a copy, and the
  first root listed keeps its copy (so a bake lists the curated root first). Lights were always
  deduplicated, calibration frames never: a curated copy and its Astro-Unsorted original made one
  group of twice the frames wherever their FILTER cards agreed (398 from the ASI533's 199 2024-02-10
  dark-flats, 600 from 200 for the 2024-07 L-Ultimate set), so the old masters double-counted, and
  the merge moved which twins collided. Frames of one folder that share a start time (a short
  exposure stamped to the whole second) are never taken for copies.

**A tighter window is not the safer one.** A session refused by it falls through to whatever
card-proven flat is left, and on the ASI533 that is a narrowband set a year away. Measured over
both bake roots: a night's own set lies 0.03 to 1.97 days out, a campaign's shared set up to 8.9
(the Vela mosaic panels, "Cal Jun"), and the nearest other-train flat only the window can refuse
17.5. The constant's remarks carry the rest. Every N.I.N.A. set in Organized carries both optics
cards, so this only moves SharpCap-era sessions. The coverage report's `flat_train_proof` column
says which evidence admitted each flat. Pinned by `CalibrationResolverTests` (three real cases).

The durable fix is data: an old flat set shot days away from its lights is only usable once it has
optics cards, and the evidence for which train it was on is the calibration map and the folders,
since a flat cannot be plate-solved.

### Calibration was grouped and ranked by the degree (FIXED 2026-09-24, #307 `#96`)

`MasterGroupKey` carries `CCD-TEMP` rounded to an integer, calibration was grouped by that key, and
both `BestDark` and `BestFlat` charged 10 per degree against 1 per year with no term for how many
frames a group held. Right for a cooled camera at its setpoint; wrong for anything that drifts. Read
off `dataset coverage` over the four bake roots (145 sessions):

- **18 sessions (1,156 lights) were calibrated from masters of 2 to 7 frames.** An uncooled dark run
  that drifted across several degrees became one group per degree, and the degree nearest the lights
  won: 2 frames of the 294MC's 50-frame 2021-12-29 run for its Orion M42 night; the 2 frames of the
  ASI585's 76-frame -10 C library that read -9.4 C while the cooler settled, for six sessions; 4 of
  the 100 flats for the ASI294MM's Leo Triplet. A 2-frame master puts one noise pattern into every
  light, which both halves of an N2N pair then share.
- **The light side was ONE frame**: a session was keyed on `Lights[0]`, so Lagoon 2025-05-25, whose
  first light read -9.4 C and the rest -10, was matched as a -9 C session.
- **Temperature outranked the night for card-proven flats.** The ASI533's L-Ultimate flats were shot
  warm (20.9 to 27.0 C, cooler off) on every night but one, 2026-01-21 at -5.1 C, and that one set
  calibrated 18 sessions 3 to 35 days away over their own. Where no card names the filter it went
  further: the SY135 nights of 2022-12-24 took an IDAS-LPS-D3 flat 265 days away over their
  same-night UV-IR-Cut set. The 2026-09-17 fix above had already taken temperature out of the
  date-admitted tier's ranking and left it in the card-proven one.

**Fixed as one rule, in one place.** `TemperatureClusters.Split` (the gap rule `LightGroupKey.Assign`
already used for lights, factored out) splits frames that agree on everything but temperature where
two consecutive readings differ by more than a tolerance, and a run's key carries the rounded MEDIAN.
`CalibrationEpochs.SplitSets` applies it within each epoch (epochs first, so another shoot's readings
cannot bridge two setpoints), and both the dataset resolver and `tianwen stack` group calibration
through it; a foreign master keeps the degree, being one file served as it is. The tolerance,
`CalibrationEpochs.TemperatureToleranceC` = 1.5 C, is measured: the largest gap between consecutive
readings inside any of the archive's 173 runs is 1.00 C, and the closest two runs that must stay two
sit 2.9 C apart. A session is keyed on its lights' median (`CalibrationResolver.SessionKey`, used by
the resolver and the coverage report alike), and flats rank filter, proof tier, DAYS from the lights,
then gain and temperature as a tie-break. Pinned by `CalibrationResolverTests` and
`CalibrationEpochsTests`; seven of the new tests fail with the old grouping and ranking restored.

**`tianwen stack` kept its own ranking of flats until 2026-12-29** (#590): only the grouping above was shared, and its matcher still
charged a flat ten a degree and one a year. The order is one now (`CalibrationResolver.FlatRank`), and so is the choice of a flat's own
offset (`FlatPedestalScore`). A folder of one night was never touched by it; a folder of many took another flat than the night's own
on 23 of the owner's 51 nights with more than one flat of their camera and filter. Pinned by `StackingMasterMatchTests`, one of which holds the
stack's choice to the bake's over 300 made-up shelves of flats. What stays: a group of lights of several nights takes ONE flat, and flats
shot at one exposure (to three figures) within 30 days at one temperature are ONE master, whichever nights they are of, in both paths.

**Exposure split a flat run the same way.** The key compares exposure exactly and a flat wizard
steps it while settling: the SV605CC's 2025-12-20 L-Quad run was 46 frames at 0.47768 s and 3 at
0.47808 s, two groups slugged alike, and two sessions took the 3-frame one. The grouping key is one
function, `CalibrationEpochs.SetGroupKey` (temperature left to the set, a FLAT's exposure to three
significant figures, a dark's kept exact for its scaling), called by both grouping paths. Of the 96
filed flat and dark-flat runs two hold more than one exposure, that one and an ASI533 set with one
frame each at 0.205 s and 16.4 s beside fifty at 6.68 s, which the rule kept apart as a wizard's
probes.

**And twilight sky flats split into singletons nothing could build** (2026-10-04). A sky flat's
exposure follows the sky to hold the level: LDN 1622's QSI 683ws flats (2015) are twenty frames a
filter at twenty exposures, dusk and dawn of two days, every one at 0.26 to 0.37 of full scale. Split
by exposure, Blue and Green resolved no flat, Red a pair and H-alpha four frames (the 44.5 s set, which
ended minutes nearer the lights than the 44.1 s set of thirteen). Dropping the exposure from the key was
measured and refused: it changes six of the bake roots' 32 flat families, each a run of separate nights
within the 30-day epoch that then kept one master per night only because each night's exposure differs,
while the flat choice prefers the lights' own night (since 2026-12-30 nights are kept apart by their folder
and date, whatever their exposures). `CalibrationEpochs.JoinFlatRuns` joins only the sets
of one family that share a FOLDER (one capture run) and lie no more than 18 hours apart, at the median exposure
of their frames, in both grouping paths. In the bake roots that touches one folder besides LDN 1622's four: the ASI533 set
above, whose "probes" measured at its own level (1.000 and 0.933 of its median mean, the fifty 0.996
to 1.017), so they join and its key and name stay `6.68 s`. `dataset coverage` before and after: the
four LDN 1622 sessions on 20-frame flats, the one ASI533 session on 52 frames instead of 50, the other
144 rows unchanged.

**Measured over the four bake roots once the Samyang frames all read 130 mm** (`dataset coverage`,
before and after): sessions on a master of fewer than 10 frames 18 to 0, sessions passing over
their own same-night flats 16 to 1 (the ASI585 Helix, which resolves no flat at all), and the flats
drawn from another filter's folder 6 to 2, both of them sessions with no flats of their own
borrowing the same lens's set a few days away (Seagull 2022, the Uranus-C's Lagoon).

**`tianwen stack`'s master cache had to learn what built a master** (found in #348's review). The
dataset cache has always checked a cached master's input set (`DSETFPR` / `DSETNIN`) before serving
it; `stack`'s trusted any file under the right name, and a name says which configuration a master
serves, never which frames built it. With the new grouping a drifting run's master takes the name one
degree's master already had, so a re-run over an existing `masters/` folder would have served the
one-degree master while logging the whole run's frame count. Both caches now write and check the same
pair (`MasterFrameBuilder.InputSetFingerprint` / `ReadInputSet`); a master from before the check
declares nothing and is rebuilt once. The old grouping had the same collision without any upgrade:
the SV605CC's two flat groups above slugged alike, so under `stack` whichever was built second was
served the first one's file. Pinned by `StackingMasterCacheTests`, both of which fail with the old
check restored. Every built master's log line now also prints its temperature range, since the run
rule bounds the gap between readings and not a run's width: a library begun while a cooler was still
pulling down chains into the setpoint's set, outvoted in the per-pixel median but visible there. The
widest run in the archive is 4.8 C.

### The rejecting drizzle doubled every drizzled session's bake time (FIXED 2026-09-24)

#346's per-sample clip (a satellite trail no longer reaches a drizzled master) streams the frames
twice, once for each cell's moments and once to deposit what passes. In the dataset bake that was
paid by every integration of a session (the master, its two halves, each pier side and its halves),
each of which re-read its raw lights from the archive disk and deposited them on ONE core. Measured on
the 29 sessions the 2026-09-19 and 2026-09-24 bakes both timed: the drizzled ones went from 199 to 413
minutes (x2.07), the staged ones were unchanged (x1.03), and nearly all of it was the two integration
stages, `integrate` x4.0 and `halves` x3.6. The 2026-09-24 full bake was stopped at session 59 of 141
with about 16 hours still to run.

Where a pass's time went, per 3008x3008 frame (`DrizzleCostProbe`, Release, real ASI533 lights on the
archive's USB hard disk): a cold load 329 ms (38 ms warm: the disk, not the decode), calibrate 23, sky
offset 46 to 60, and the deposit kernels plain 434 to 488, moments 600 to 626, clipped 966 to 1,918
(the leave-one-out test on every deposit). Two thirds of a rejecting master was the kernels, on one
core of sixteen.

**Fixed without changing a single output bit**, which is what let the stopped bake resume rather than
redo its 58 finished sessions:

- **The deposit runs in parallel canvas strips** (`DrizzleKernel.ForEachStrip`): each strip writes only
  its own rows and visits its photosites in row-major order, so every cell forms its sums in the same
  order as the serial loop. On 16 cores: plain 461 to 47 ms, moments 600 to 61, clipped 1,203 to 119.
  The strip's source halo is sized from the transform's smallest singular value; the bit-identity
  tests fail on a flipped and a half-scale frame with the halo removed.
- **The slope plane and the final divide are SIMD and parallel**, with the same float operations in
  the same order: the slope 715 to 17 ms per target.
- **One stream builds every integration** (`DrizzleStrategy.RunSubsetsAsync`), each with its own
  accumulators and its own rejector (`BuildRejector` follows the frame count), so a flipped session's
  nine integrations cost two passes over its lights instead of eighteen. Frames were prepared one ahead
  on a background task while the current one deposited; since 2026-12-30 several are prepared at once
  (`docs/architecture/stacking-render-pipeline.md`, "Several frames are prepared at once").

**Measured end to end** on SV605CC Lagoon-and-Trifid 2026-08-01 (140 lights, flipped), re-baked with
the fix beside the stopped bake's store: all 8,700 tiles (the combined master's and both sides')
byte-identical, the integration of everything 2.2 minutes against 4.7 + 6.0, the session 11.8 minutes
against 27.2, and back to its 11.5 before the clip existed. Export (3.0 minutes, 8,700 tiles) is now
the largest stage.

### A bake scanned the archive twice, cold, and one camera's calibration change invalidated every camera (FIXED 2026-09-25)

**The scan.** A header read is a seek on the archive's USB hard disk, about 15 a second: the 2026-09-24
re-bake spent 26 minutes reading 35,000 headers before its first session. And every `dataset build`
scanned twice, because the CLI's session listing (`SessionDiscovery.DiscoverAsync`) and the build
(`DatasetBuildRunner`) each had their own loop, as did the coverage report; the second was quick only
because the first had just warmed the file cache. Now there is one scan (`SessionDiscovery.ScanAsync`),
the CLI hands it to the build, and a root's headers are remembered between scans (`FitsHeaderIndex`:
the raw header bytes, keyed on path, size and write time, replayed through the one parse). Measured on
real folders (`FitsHeaderIndexProbe`): every N.I.N.A., SharpCap, QHY and SVBONY header in them
replayed identically, and the 1,898 flats of one folder took 77 s to read and 122 ms from the index.

**Not done, deliberately: skipping excluded folders before their headers are read.** The same frames
feed calibration grouping, and a calibration frame under an `ExcludePathSegments` folder still
calibrates today (only lights are dropped there), so skipping it would change a session's calibration.

**The resume.** The ledger folded a digest of the WHOLE calibration library into every session's
fingerprint, so deleting one camera's damaged 200 s dark on 2026-09-24 made all 58 finished sessions of
the stopped bake stale for a resume, whatever camera they were. A session is now fingerprinted on the
calibration it CHOSE (`CalibrationResolver.Choose`, the metadata-only half of `ResolveAsync`, which
builds from the same choice): each role's group and its frames. A new set the resolver would now choose
changes the choice and so the fingerprint; one it would not choose changes nothing
(`CalibrationDigestTests`). A store fingerprinted the old way was at first read as stale once, on its
first resume: for `2026-09-25-full` that was all 140 sessions, a 13-hour bake, when seven had changed
lights. A resume recognised the legacy form and re-recorded such entries in the current form until every
store had been resumed once under it; that path was then deleted (#795). `--rebuild-session` rebuilds named
sessions whose inputs did not move (`Run_Resume_RedoesAMovedSession_AndRebuildsOnlyTheNamedSessions`).

**Also added the same day: session staging** (`SessionStager`, on by default, `--no-stage-lights`):
the next session's lights are copied onto the scratch volume while the current one bakes, so its
several passes read a local copy. Only the read is redirected (`FrameInfo.StagedPath`); every record
still names the archive file.

### Some dark-flats are recorded as `IMAGETYP='DARK'`

On the reference archive, 2,220 dark-flat frames sit in a `DARKFLAT` folder while their header says
`DARK` (against 17,697 that say `DARKFLAT`), and in the Vela tree it is all 340 of them. The tell is
the exposure: they match the flats to the millisecond (4.46 s, 4.61 s, 1.09 s), and a
`MASTERDARKFLAT` exists at those same exposures. It is a capture-time configuration, not a bug in
anything we own.

**It is currently harmless, and only just.** `CalibrationResolver.BestDark` gates candidates to a
0.5x to 2.0x exposure window whose comment says it excludes dark-flats, and no camera in the archive
has a mislabelled dark-flat inside that window for any of its lights. The closest is ASI533MC Pro:
6.7 s mislabelled darks against 15 s lights, which is 0.45x, under the cutoff by 0.05. SV605CC has
them at exactly 10 s and 15 s but no lights below 60 s.

**Do not narrow that window** without re-checking this, and do not "fix" the labels by reclassifying
a short `DARK` as a dark-flat on exposure alone: a genuine short dark library would be
indistinguishable. Preferring an exposure-matched dark-flat as the flat pedestal is the change that
would make the labels start to matter; bias was chosen partly to avoid depending on them.

### A `PsfKernel` narrower than about 1.5 px does not blur by its label

`PsfKernel.Build` evaluates the Moffat (or Gaussian) at pixel CENTRES and renormalises the truncated
taps. That is exact enough from 2 px FWHM up (the composed width lands within three percent of the
continuous profile's), and wrong below it: a nominal 1 px beta-4 Moffat puts 65 percent of its mass in
one pixel and widens a 2.15 px core as a 0.73 px continuous kernel would (0.59 on a 1.53 px core, 0.79
on 2.81), and a nominal 0.5 px kernel is a near-delta worth 0.1 px. Area sampling does not rescue it
(4x4 gets 1 px to 0.91 to 1.07 and 0.5 px to 0.56 to 0.81), because a half-pixel profile has no
representation on the pixel grid at all. Measured 2026-09-07 by composing the sampled taps with a
continuous core (`docs/plans/deconvolver-training.md`, E1d).

**What it did.** The estimated-kernel oracle probe read its width estimates against the nominal
width and reported a 0.65 under-read at 1.1 to 1.3x blur, while quadrature "read 0.92" there only
because its own 1.3x over-read cancelled the kernel's 0.7x under-delivery; against the width applied
the composed estimate was within 0.92 to 1.07. E1b's and E1d's light-end bins were run at effective
blur ratios nearer 1.12 and 1.005 than their labels. **What it did not do:** the trainer conditions on
`Psf01Estimated`, measured on the degraded cell, so no training label carries the error.

**Where it stands.** `MoffatComposition.ComposedFwhm(core, beta, PsfKernel)` composes with the kernel
as sampled and `EffectiveKernelFwhm` inverts it; the probe prints `effK` and `estW/e`; the exporter's
training-only `Psf01FromKernel` composes with the kernel applied. Still open: the exporter DRAWS a
nominal width, so a draw under about 1.5 px realises a lighter blur than `degradations.jsonl` records
and the light end of the training distribution is lighter than intended; drawing the blur RATIO and
solving for the kernel is the fix, and needs a re-export to take effect. The general rule is the
same one denoiser-training H8 learned on a point-sampled Gaussian: the truth of an injected blur is
the kernel APPLIED, and a sub-2 px result must never be read against a label.

### SharpCap frames carry no site, so a per-sub quantity that needs one is NaN for a third of the archive

Every SharpCap capture in the archive (all 27 sessions checked, 4.0 and 4.1) writes `OBJCTRA`,
`OBJCTDEC`, `RA`, `DEC` and `DATE-OBS` and **no `SITELAT` / `SITELONG` / `SITEELEV`**; N.I.N.A. writes
all of them. `SiteContext.Airmass` answers NaN without a site, so `SessionPsf.SubAirmass` is NaN for
those 27 of 79 sessions and E2.9's per-session fit could not run on them (`docs/plans/
deconvolver-training.md`, E2.9). SharpCap 4.1 writes an `AIRMASS` card of its own (15 of the 27), 4.0
did not (the nine Vela SNR panels, Omega Cen, the 2022 Eta Car, the SII Eta Car).

**Why the card can stand in, and only where it does.** On the 52 sessions carrying both, the computed
air mass and the card agree to a median 0.001 to 0.015 (one 0.034, one 0.311 on a session whose folder
and `OBJECT` name different stars), so `tools/psf-airmass-report.py --airmass either` uses the card
where the computation has no site, labelled as such. The store itself still records the card only as
a cross-check (`SubHeaderAirmass`), never in `SubAirmass`. **Owed:** a site fallback for the dataset
build (the profile's site, or a `--site lat,lon` switch) so the computed value exists for SharpCap
sessions too; sixty minutes of measure stage once built. Check the header inventory of every capture
software in an archive before pre-registering a per-sub computed quantity.

### A FITS written before FITS.Lib 6.3 may carry a DATE-OBS up to 0.89 s late (FIXED 2026-09-29)

FITS.Lib's `FitsDate.GetFitsDateString`, through which every DATE-OBS TianWen writes goes, appended the BARE millisecond
count: a frame 43 ms past its second was written `.43`, which every reader, FITS.Lib and TianWen included, takes for
430 ms. So a frame that started 1 to 99 ms past its second (about one in ten) reads back 90 to 891 ms late. Six of 157
darks in the uranus dark A/B scratch carried it (`DATE-OBS = '2026-09-26T16:19:22.43'` for a frame at 22.043). The
parse had its own loss: the fraction went through a double into a millisecond count, so SharpCap's stamps to the tick
(`'2022-09-03T12:09:53.0352280'`) came back to the millisecond. FITS.Lib 6.3 writes the milliseconds with their zeros
(and more digits when the ticks need them) and reads the fraction to the tick.

**Files already written are not repaired, and cannot be told apart by their text alone**: a `.43` is either a 430 ms
stamp or a 43 ms one written by the old code. A file's two-digit or one-digit fraction is the tell only for files
TianWen wrote (`SWCREATE`), since the old writer never wrote fewer than three digits for 100 ms or more. Nothing that
reads DATE-OBS today needs better than a second (calibration epochs, sessions, a comet's motion over an exposure), so
the old files stand; a quantity that needs sub-second times must read a file written since.

### A night whose cooler drifts across a degree stacks as several masters, and two filters of one target share a master file name

`LightGroupKey` wraps `MasterGroupKey`, whose temperature is `CCD-TEMP` rounded to the degree, so
`tianwen stack` partitions lights by that integer: the Great Orion Nebula session of 2025-10-15
(SV605CC, 13.7 to 12.1 C over the night) came out as three masters of 49, 18 and 4 frames, each with
its own reference frame and canvas, and the L-Ultimate Orion night beside it (6 to 8 C) as three more.
Nothing downstream can put those back together, since the references differ. Found 2026-09-07 when
E2.10 needed one manifest for one night (`docs/plans/deconvolver-training.md`, E2.10a).

**Fixed as an opt-in.** `--group-temp-tolerance <C>` (`StackingOptions.LightGroupTemperatureToleranceC`,
default 0 so every existing invocation groups exactly as before) sorts a target's frames by temperature
and cuts only where consecutive readings are further apart than the tolerance, so a drift stays whole
and a different night's 8 C still separates; the cluster's key carries its rounded median temperature
for the dark match and the slug. The default is not changed because the rounding is also what pairs a
group with a dark at its temperature, and a wider default would silently widen every dark match.

**Still open: the LIGHT slug carries no filter.** `MasterGroupKey.Slug` appends the filter only for
flats, so two light groups that differ ONLY by filter (same object, exposure, temperature, gain) map to
one file name, `master_<object>_light_<exp>s_<T>C_g<gain>.fits`, and the second overwrites the first
in one run. The grouping itself is correct (the filter is in the KEY); only the name collides, and a
`--group-filter` cannot separate them either. Adding the filter to the light slug changes every light
master's file name, so it is recorded rather than done here.

### The per-sub width in the PSF store is the registration detector's, and on an OSC frame it does not read seeing

`SessionPsf.SubFwhm` (and the quality gate's `FrameMetrics.MedianFwhm`) come from the one detect site,
`FrameRegistration.FindStarsAsync`, which measures on the PRE-DEBAYER mosaic through the mono path, for
registration reasons that stand (a debayered plane manufactures spurious detections; the mosaic keeps
the choice filter-independent). As a WIDTH on an OSC frame that measure reads a floor: on the Great
Orion Nebula 2025-10-15 night every sub reads exactly 1.70 px there, the sharp ones and the one both
debayers put at 2.8 to 2.9 px, while the store holds 1.71 to 2.60 for the same subs, which is that
floor plus what the 2000-star retry does to a median. The debayered GREEN plane's bright-star fit
ranks the same six subs 1.7 to 2.5 px in the order the sky did. Found 2026-09-07 when a seeing split
ranked on the store put the night's softest frame in the sharp third
(`docs/plans/deconvolver-training.md`, E2.10a); E2.9's air-mass slopes were computed on the same
column and are withdrawn to inconclusive.

**Two things it is not.** It is not a registration problem: the detector's positions are fine, and
that is what it is for. And it is not a mono-camera problem: a mono frame has no mosaic and the width
is a width. **Owed:** a `SubFwhmGreen` column from `PsfProfileFit` on the debayered green plane at the
mosaic detections' positions (no second detection), filled by `--remeasure-subs`; until then, rank
OSC subs on nothing in the store, and treat a per-channel width on a debayered OSC sub as a property
of the interpolation (AHD and VNG disagree by two on red).

**Corrected 2026-09-07 evening: the 1.70 is not the mono path's floor.** The unmoved detections of
that night (residual warm pixels, half of every list) read FWHM 1.69 to 1.71 and HFD 1.70 to 1.71 on
the mono plane, the stars 2.55 to 2.86 and 3.38 to 3.75; a median over such a list is the warm pixels'
width, and that is what the store, the estimator and the gate reported for every sub. The mono path
reads a star's width, widened by the fold; it is the LIST that is wrong (two entries down). The
`SubFwhmGreen` column exists now, and its fit refuses on exactly the sessions whose lists are half warm
pixels, so the owed item is the detector guard, not another column.

### FIXED: the registration refiner averaged sensor-fixed detections into the shift, halving it under 5 px of drift (2026-09-07)

`RegistrationRefiner` closes the sub-pixel residual the quad match leaves by pairing each detection
with its nearest reference detection within 5 px and fitting a Procrustes over the pairs. A detection
fixed to the sensor (a residual warm pixel: the Orion 2025-10-15 group's dark was a -5 C one under
12 C lights, and the 2000-star retry lowers the detection threshold until it reaches them) is in both
lists at the same raw position, so under the bulk affine it pairs with its own copy at a residual of
minus the frame's drift, and a least-squares fit over stars and copies together lands between them.
With half the list warm pixels the refined shift was half the bulk one on every frame within 5 px of
the reference (frame 0036: -1.72 px for a true -3.57), the refine RMS read 0.9 to 1.9 px where it
should read 0.3, and every stack of the night sat at 2.7 px on green from subs of 1.7 to 2.5: a sum of
frames each misplaced by half its own drift, which grows with the frame count and looked like a
resampling cost. The bulk quad solution (RANSAC over the brightest quads) was right throughout.

Fixed by `UnmovedTolerancePx`: a pair whose raw positions coincide within 0.35 px while the bulk
affine moved the detection by more than 0.7 px is dropped and counted (`N unmoved dropped` in the
register log). **What remains:** a frame that drifted under 0.7 px cannot be separated by position,
keeps them, and is biased by up to half its drift; and the count is a calibration diagnostic in its own
right (hundreds a frame mean the dark did not match). The measurement, the three probes and the
pre-registered validation: `docs/plans/deconvolver-training.md`, E2.10a, "the third finding placed".
Every master stacked before the fix from a well-guided night with residual warm pixels carries this
blur, the retained dataset masters included.

### A single warm photosite passes the star detector on an OSC mosaic

On an RGGB frame `Image.FindStarsAsync` measures on a `BilinearMono` fold of the mosaic, which turns one
hot photosite into a 2 by 2 blob of a quarter of its excess; that blob has an HFD near 1 px and passes
the detector's size floor (`HFD > 0.8`, "at least 2 pixels in size"), so a residual warm pixel is a star
to every consumer of the list: the registration (fixed above, downstream of it), the quality gate's HFD
and FWHM medians and the reference pick, the PSF store's per-sub fit (`SubFwhmGreen` refused on 0 of
60, 78 and 84 subs of the three warmest SV605CC sessions, against 42 to 100 percent elsewhere), and
the plate solver's candidate list. The 2000-star retry makes it worse: on a field with 700 real stars
it lowers the threshold until warm pixels fill the list. **Owed:** a guard in the RGGB branch of
`DetectStarsAsync` on the raw mosaic (a detection whose flux sits in one photosite is not a star),
pre-registered and measured on the Orion night's moved and unmoved populations before it ships,
because it touches every consumer of the star list and the fixtures pin star counts. **Shipped the
same evening** (`Image.SinglePhotositeFractionMax`, 0.85): the real RGGB fixture loses 1.2 percent of
its detections, all of them the narrow spikes; on the Orion frames the lists halve and the unmoved
pairs fall from hundreds to a handful. **The store re-measure with the guarded detector (79 sessions,
8,507 subs, 96 minutes, the same evening) gave two of the three sessions their green fits back and
not the third:** Orion L-Quad 2025-10-15 fits 55 of 68 (green 1.82 / 2.17 / 2.46 px at p10 / p50 /
p90, the widest within-night spread in the archive at 1.36), Orion L-Ultimate 2025-10-14 64 of 77,
Tarantula L-Ultimate 2025-10-14 still 0 of 84; the archive's green fit fraction moved 73 to 74
percent (5,987 of 8,037), E2.9's slopes are unchanged (1 of 78 sessions at a 1.3x air-mass span),
and E2.10's candidate list grew from 14 to 19 with the Orion L-Quad night now its best pair (1.89
against 2.38 px, 1.26x). **What the third session shows, measured on its own subs
(`ReportWhyTheGreenFitRefusesASessionsSubs`, `C:/temp/e2/green-fit-refusals-tarantula-*.txt`):** a
population the 0.85 guard does not reach. On that night (sensor 12.7 to 9.0 C, no dark warmer than
-5 C) the fit refuses `PoorFit` at a log residual of 0.5 to 1.0 on the warm early subs and passes at
0.26 to 0.31 once the sensor has cooled, raw or calibrated alike; the stacked profile it refused is a
spike (0.04 of peak at 0.9 px against 0.21 on a passing sub) with a bump at 1.5 px, which is a hot
photosite as VNG renders it on the green plane, not a star. The detections the guard KEPT split by
their peak-photosite share into a class under 0.5 (about 1,000 to 1,200 a frame, stable through the
night: the stars) and a class between 0.5 and 0.85 (2,260 on the 12.7 C sub, 1,076 at 9.0 C: warm
pixels whose eight neighbours' noise pulls the share under the threshold, and pairs). The cooled
sister night (-10 C) carries as many of the second class and fits anyway, because there they are
faint; at 12.7 C they are an order of magnitude brighter and the profile fit stacks its 400 brightest
by PEAK over the signal floor, so they fill it. The single-photosite guard was measured on the
unmoved-versus-moved pairing, which admits only detections bright enough to pair, so this faint
class never entered the measurement. **Owed:** a guard that is noise-aware (the neighbours'
background-subtracted sum against their noise, not a fixed share), or the fit's stack ranked by flux
rather than peak, or both; pre-register with the share classes above as the readout, on this night,
its cooled sister and an Orion warm night (where the class is 15 to 53 a frame on L-Quad and 103 to
142 on L-Ultimate).

**Readout taken 2026-09-13, both candidates built as opt-ins** (`SpikeGuard.NeighbourSignificance`:
a share over 0.5 is a spike unless the eight neighbours' background-subtracted sum exceeds three
sigma of its own noise; `PsfProfileFit.StackRanking.Flux`: the fit's 400 ranked by the detector's
flux instead of the peak; `ReportWhyTheGreenFitRefusesASessionsSubs` with `TIANWEN_E210_GUARD` /
`TIANWEN_E210_RANK`, six raw subs a night, `C:/temp/e2/e21-readout/`). Per night, the 0.5 to 0.85
class on the first sub, the under-0.5 class (the stars), and the green fits over the six subs:

| night | guard | class 0.5 to 0.85 | stars (share under 0.5) | green fits of 6 | widths px |
|---|---|---|---|---|---|
| Tarantula L-Ult 2025-10-14, 12.7 C | share, peak (shipped) | 2,260 | 1,001 | 3 (3 `PoorFit`) | 1.33 to 1.36 |
| | share, flux | 2,260 | 1,001 | 6 | 1.21 to 1.44 |
| | noise, peak | 87 | 1,001 | 6 | 1.24 to 1.54 |
| Tarantula L-Ult 2025-11-01, -10 C | share, peak | 1,863 | 2,349 | 6 | 1.26 to 1.43 |
| | noise, peak | 82 | 2,349 | 6 | 1.28 to 1.50 |
| Orion L-Quad 2025-10-15, 13.7 C | share, peak | 15 | 567 | 6 | 1.83 to 2.74 |
| | noise, peak | 5 | 567 | 6 | 1.84 to 2.77 |
| Orion L-Ult 2025-10-14, 8.1 C | share, peak | 127 | 404 | 6 | 1.29 to 1.58 |
| | noise, peak | 60 | 404 | 6 | 1.29 to 1.62 |

The noise-aware guard removes 95 to 98 percent of the class on both Tarantula nights (2,260 to 87,
1,863 to 82) and touches no star: the under-0.5 count is identical to the digit on every sub of
every night. With it the warm night's six subs all fit, and the detection-level median the
registration's quality gate and reference pick read (`mosaic` in the readout) becomes a star
statistic (1.74 to 2.33 px on the 12.7 C sub, where 1.74 was the spikes). The flux ranking alone
also gives the warm night its fits (6 of 6) but leaves the class in the detections, and adding it
on top of the noise guard changes nothing (the stacks are identical). The cost the guard was
expected to have (a faint sharp star with an insignificant neighbourhood) does not show at this
resolution: the under-0.5 population is unchanged and the fitted widths move by 0.00 to 0.07 px,
the stack's composition. **Recommendation, the decision the user's:** the noise-aware guard as the
shipped rule, since it fixes the detections every consumer reads, with the flux ranking left as
the opt-in it is; then the store's green count on the warm night after the change (0 of 84 today).
The synthetic pin is `StarDetectionWarmPixelTests.TheNoiseAwareGuardReachesTheFaintWarmClassTheShareDoesNot`.

### FIXED: the star detector's trigger was one level for the whole frame, so a bright nebula's texture filled its list (2026-10-12)

`Image.DetectStarsAsync` started a candidate wherever a pixel stood one level above ONE histogram
background for the frame. Inside a bright nebula every pixel does, so the core's texture became
"stars", filled the retry ladder (which stops at 2,000) before it reached the field's faint stars, and
registration built its quads from texture. Seen in the viewer on M42 in H-alpha (the FLI PL09000 nights),
where about 40 of a frame's 67 detections sat inside the nebula's core and the faint field stars around it
were missed. On one 300 s frame the old trigger's second pass made 57,139 `AnalyseStar` calls for 49
stars, and a frame the gate dropped read 7.4 px FWHM, the width of a nebula knot (3.3 px with the fix).
The measurement after a trigger (the annulus, the SNR gate) was always local; only the trigger was not.

**The trigger now reads the local sky**: a pixel is a candidate where it stands above
`Sources.BackgroundMap` (photutils' `Background2D` shape, 64 px cells) by the ladder's level in units of
the LOCAL noise, floored at a quarter of the frame's noise so that a cell whose spread reads zero cannot
make every positive pixel a candidate. On the same frame its second pass makes 161 calls for 71 stars. On the RGGB fixture it
keeps 3,062 of the old trigger's 3,065 detections and adds 554 at the same median FWHM (1.95 px) and a lower
SNR (25 against 58), which is what fainter stars look like (`StarDetectionSkyTriggerTests`).

**Measured where it matters, the bake's own registration**: the same eleven sessions baked by the binary
before and after, into scratch stores, read-only on the archive (subs kept, with what dropped them):

| session | before | after |
|---|---|---|
| M42 Ha 300 s, FLI PL09000, 2020-12-04 | 13 of 21 (gate 2, registration 6) | 20 of 21 (gate 1) |
| M33 Red, STL-6303, 2021-12-29 | 15 of 22 (registration 7) | 16 of 22 (registration 6) |
| SMC, ASI585MC, 2024-10-02 | 54 of 67 (registration 13) | 57 of 67 (registration 10) |
| M42 RGB, ASI533MC, 2022-12-03 | 30 of 33 (gate 3) | 31 of 33 (gate 2) |
| Vela SNR, ASI533MC, 2022-12-03 | 50 of 51 (gate 1) | 51 of 51 |
| Centaurus A, ASI294MM, 2022-03-12 | 106 of 107 (gate 1) | 104 of 107 (gate 3) |
| Pleiades, SV605CC; Lagoon and Leo Triplet, ASI294MM | 51 of 58, 77 of 78, 20 of 22 | the same |
| M42 Ha 60 s, 2020-12-07 (excluded, #1541) | 4 of 23 | 4 of 23 |
| LMC luminance, 2021-12-11 (held out, #1540) | 30 of 55 (registration 25) | 25 of 55 (gate 1, registration 29) |

The nine sessions that train keep 427 subs against 416. Two rows went the other way, and neither is the
trigger failing. Centaurus A's gate drops a frame past the session's median ellipticity plus a multiple of
its MAD, and with the new measurements three frames at 0.440 to 0.448 sit past that line where one at 0.443
did, on a session whose registered frames read 0.39 to 0.44 (median 0.42) in both bakes. The
LMC night is two runs, 12:47 to 14:43 and 14:59 to 16:55, that do not register onto each other with either
trigger: the reference landed in the second run before (2,799 stars) and in the first after (5,965), and each
bake keeps the run its reference is in.

**What it costs**: `BackgroundMap.Estimate` once per frame. Single-threaded it was the whole of the extra
cost, 555 to 1,018 ms a frame, and made the bake's measure step 3 to 6 times slower; it now runs in bands of
cell rows on every core, the same mesh to the bit (59 to 91 ms; 16 cores). With that, detection on the Ha
frame costs what it did (221 to 352 ms against 215 to 271), and on an 11.7 Mpx ASI294MM frame 188 to 240 ms
against 66 to 73, most of it measuring twice the stars.

### The bake's registration finds no quad fit between frames that hold thousands of stars, within one session

**Answered for three of the four nights (2026-12-30, #1543).** Every light of the SMC and of the Pleiades night finds its
place now, by the first try. The six of M33 show each star twice, 4 px apart: the telescope moved while they were exposed, in
all six the same way. To leave them out is right, and the log says why (`FrameRegistration.TwiceBy`). The LMC night is held
out and was not read. `RegistrationOnRealLightsProbe` reads such a night; a light that its brightest stars do not place is
tried again with more of them (`docs/architecture/stacking-render-pipeline.md`). What was measured before:

Every registration drop left after the trigger fix above is `no-quad-fit` on a frame with 600 to 6,500
stars, so it is not the detector's. Quads are built from each frame's 100 brightest stars. What the failures
share, from the same scratch bakes:

- **LMC luminance 2021-12-11**: two runs of one night, neither registering onto the other (above).
- **SMC 2024-10-02**: the first run sits 566 to 631 px off the reference, where the second run's dithers stay
  within 57 px; 10 of its 29 frames fail, interleaved with frames of the same run that match.
- **M33 Red 2021-12-29**: one session holding three nights and both pier sides (E and W in the file names). The
  six W frames of 2021-12-30 fail, and they build 45 to 50 quads where every matched frame builds 58 to 72;
  the E frame of the same night matches at 179.8 degrees.
- **Pleiades 2025-10-28**: the first six frames (00:10 to 00:19) fail; every later frame matches within 18 px.

**One cause is measured, and fixed (2026-10-19): the quads met and the affine's shape test threw them out.**
On the owner's SV605CC Sculptor of 2026-09-12, seven subs that plate-solve at their neighbours' pointing found
13 to 39 consistent quad pairs against the reference (`SubMatchProbe`, calibrated as the stack does), and the
affine fitted to those quad centres failed `StarReferenceTable.FindOffsetAndRotationAsync`'s demand of scale
ratio and skew within 1e-3, at +0.0012 to +0.0020; one of them against its own neighbour, two minutes apart,
read +0.0023. The centres agree to about a pixel, which over a 3000 px field is already 1e-3 of shape, so the
test was chance: the same sub matched with the top 50 or 300 stars and not with 100 to 200.
`FrameRegistration.TryMatchAsync` now fits a similarity to the same inliers once every rung's affine has
failed, and takes it at 2 px RMS or less (`SimilarityFallbackMaxRmsPx`); the rigid refinement over every star
sets the transform.

### FIXED (2026-10-19): condensation in the flats registered subs on their own defects, at the identity

The owner's SV605CC flats of 2026-10-17 were taken while the camera cooled from +4 to -5 C, and condensation
formed ON the sensor (4 photosites across, so not the window, whose shadow at f/4.4 is tens of photosites wide).
Followed through the 46 raw flats in capture order, the droplet photosites read 1.5% off their neighbours at +4 C,
75% at -5.3 C, and 58% four minutes later; random photosites stay at 0.9%, and the lights an hour later read 0.7%.
The master flat kept 499 droplets of about 15 photosites, each a small lens: a 2x2 core at 1.5 to 1.8 in a ring
of 8 at 0.35 to 0.44.

Dividing a light by that flat wrote the inverse into every sub at the same sensor positions, and the bright rings
were 15 to 42 of the 100 brightest detections. Since they sit where they sit in the reference too, the quad
matcher registered subs on them at the identity: 52 of 154 September subs in the two-night Sculptor stack (3 to 5
of 300 stars on a reference star under that transform, about 270 under the neighbouring sub's), 3 in September
alone and 2 in October alone, all on the far side of the flip. The master showed it twice. Every bright star had a
ghost dash at +48..+61, +3..+19 px, the spread of those subs' true offsets, and its point-mirrored copy from the
flipped ones. And every droplet's dark core, which the bad-pixel map did not flag, piled up at one spot: -3.5 to
-4.2 sigma, read as dew in the lights.

`BadPixelDetection.BuildMaskFromFlat` now flags a flat photosite over 10% off its own colour's 7x7 neighbourhood
(this flat's scatter is 0.44%, its 99.99th percentile 1.97%), `BuildMaskFromMasters` unions it with the dark's
for the stacker and the bake alike, and `FrameRegistration.FindStarsAsync` reads every masked photosite as its
neighbours, so no known defect is a star. A refine pair share does NOT separate such a match on its own: with the
rings a third of the detections, the false matches still paired 28 to 40% of the stars against 57 to 98% for the
true ones.

**The master flat now repairs them itself** (`FlatDefects`, run inside `MasterFrameBuilder.BuildFlatMaster` while the
46 normalised frames are still in hand), which beats masking: the photosites keep their data. Of the 565 flagged
groups, 554 changed across the run (their deviation's 5th-to-95th percentile span over 20%; the droplets' median span
was 139%), and the 473 with a photosite over +10% beside one under -10% (a lens; an absorber only darkens) were all
among them. The 11 steady groups spanned 2 to 4%, the frames' own noise: dead or low-response photosites at 0.13 to 0.9
of their neighbours, which a flat must keep correcting. They keep the flat's value. Lights calibrated by the repaired
master read 0.69% off their neighbours at the repaired photosites, against 0.66% at random photosites and 75% before.
The stack-time mask stays as the net under a master built elsewhere. Re-stacked with the repaired master (all three
sets, 2026-10-19), it flags 13 photosites where it flagged 8,215; no sub registers at a false identity in any of the
four stacks; no droplet core in the two-night master sits below -5 sigma (36% did before either fix); and the
single-colour outliers in the droplet region are the masked build's (two-night: 169 / 69 / 14 per million pixels in R /
G / B, against 165 / 69 / 15 masked and 1,858 / 1,696 / 1,283 before). Coverage there gains only what 0.6% of the
region's photosites can give, so on these stacks the repair and the mask come out alike. The repair's worth is that the
master itself is right, for every consumer of it.

### FIXED (2026-12-28): a dark of another temperature dug pits into the sky, or left its warm photosites standing (#455)

A stack subtracted its dark as it was. The ASI294MC has no cooler and an eighth of its photosites are warm in a dark of 240 s at 26 °C; the lights of the Large Magellanic Cloud of 2021-12-11 were taken at
15 to 17 °C and had a tenth to a third of that warmth. So about 1 % of the red and blue photosites lay five noises too low in every light, and the stack had pits of five to ten pixels all over its red and
blue, up to 28 noises deep. Of 168 sessions whose dark has a thousand warm photosites, 21 had under 0.8 of its warmth (another temperature; a dark of 120 s for lights of 60 s where no bias was
at hand; hot pixels the capture program had taken out; photosites that went bad after the lights) and 5 over 1.25, up to 3.3 times on a cooled camera's night that was not cooled. Each light says
now how much it has (`DarkWarmth`, `stacking-render-pipeline.md`, "Deep-Sky Stacking"). That night's 55 lights stacked again have a grain of 20.3, 40.5 and 16.3 counts in red, green and blue where it was
30.8, 51.5 and 26.7 by the same program without this, and of a million pixels 113, 66 and 70 lie five spreads too low where 6,026, 537 and 8,230 did.

What stays: the dark's level and its glow are subtracted whole. A level that is off is one number for the frame and goes with the sky; where the flat then divides by a corner's shade a few counts of it remain.

### FIXED (2026-12-28): dew on the sensor left black rings in a stack (#2573)

The M42 of 2022-12-03 (31 lights of 120 s) began with dew on the sensor: thirty-seven droplets of 6 to 26 photosites, each a lens, its ring at 0.0 to 0.4 of the sky's level about a middle at 2.5.
The smallest were gone from the sixth light on, and the last two lights had none. The night was not dithered: sixteen lights at one pointing, eleven 41 photosites on, four 34 more. So over
sixteen lights each droplet hid the same sky, more than any clip takes for outliers, and seventeen of them stood in the stack, up to 200 noises deep; the clip took out most of the others, which
had fewer lights. `SensorDroplets` now finds them on the lights and the photosites under one have no data in the lights that show it (`stacking-render-pipeline.md`, "Deep-Sky Stacking"). A
light counts as showing one as long as its rest can be told from the noise: of eleven lights with a rest of a tenth each the stack had a dot of eighteen noises. On the slope of a bright nebula a rest can stay,
for there it has to be darker than the darker side beside it.

The stacks that demosaic their frames then had single pixels too dark round each of those places: where only the negative lobes of the clamped kernel still found a pixel, the
warp wrote a zero. That was so round every pixel without data, dew or not, and is fixed with it (`stacking-render-pipeline.md`, "A place without data stays one under the sharp kernel").

It asked for two lights that show the sky behind a droplet, and of the seventeen lights that a stack of this night takes by itself (fourteen have a dark bar at their left edge and are left out, #2014) one
alone looks elsewhere: thirteen of the thirty-seven stayed, as black rings. One is enough since 2027-01-01. The sky there has the grain of one light.

Three places were left in that stack until 2027-01-02. Over one piece of the sky that one light has another droplet, and a black ring stayed, for all of the sky had to be shown. Over another it has a droplet of which a fifth is left. That was
not listed, so the sky counted as shown, and then it was blanked there too: a hole of 176 pixels, which pictures filled with coloured streaks. The third was the smallest droplet, 8 photosites across, listed on the first of the four lights that
show it as it dries. A droplet goes in any case now, a hole is filled so that each pixel is the mean of those round it, and small droplets are listed as long as they can be seen.

What it does not find: a pale shadow that lies on the sensor in every light while the sky hardly moves. No light says what is behind it.

### A `--manifest` stack's output manifest re-listed the whole group, not the frames it stacked (FIXED 2026-09-13)

`tianwen stack --manifest <third>` integrates only the manifest's frames (`STACK_N` 79 and 80 on
E2.10b's thirds of a 244-frame group, 2026-09-07) but wrote an output manifest listing all 244: every
group frame the input manifest did not list as matched was recorded as a quality reject, as though
this run had considered it. It had not; the selection was the input manifest's, and the written
manifest's own contract separates "considered and rejected" from "never offered". Those frames are
no longer listed, so a downstream split reads the stacked set (pinned by
`StackingPipelineRgbBayerSyntheticTest.AManifestStackWritesTheFramesItStackedNotTheGroup`). Still
cosmetic and still true: the progress counters count the group ("register 88/244"); read `STACK_N`
or the log's "N/N matched" line for what a filtered stack contains.

### A stacked master is its subs plus the warp kernel's own blur, and bilinear costs about a pixel of FWHM in quadrature at 2 px seeing

Every frame but the reference is resampled onto the reference grid (`Image.WarpToReferenceGridAsync`),
and until R1 the kernel was bilinear and only bilinear: a triangle of unit base, whose variance at a
fractional phase is phase times one minus phase per axis, 0.25 px squared at half phase. Measured star
by star on the Orion 2025-10-15 night (`docs/plans/deconvolver-training.md`, "the third finding
placed"): a master is the MEAN of its warped frames to 0.3 percent, so the combine adds nothing, and
the frames at fractional shifts read 2.4 to 2.7 px where the frames at integer shifts (the reference,
and one whose drift happened to be near-integer) read their subs' 2.15. On a synthetic 2.15 px star a
half-pixel shift adds 1.15 px of FWHM in quadrature under bilinear and 0.00 under Lanczos-3
(`WarpInterpolationTests`). **What follows:** every master built before R1 carries it, the retained
dataset masters and the deconvolver's training targets included; a seeing-split pair cannot be built
from masters whose width does not follow their inputs; and a drizzle master has its own pixel-kernel
cost, measured 4 to 9 percent apart from a staged one before either registration fix.
`--warp-interpolation Lanczos3` is opt-in while its ringing on real frames is measured (R1); the
default flip changes every master and is the user's decision.

### FIXED (E1g-2, 2026-09-07): the star profile fit refused a SHARP master, because a Gaussian core with a faint wing is not a Moffat

**Fixed the same evening by fitting the CORE** (`PsfProfileFit.CoreFitFloor`: bins above two percent
of the peak, about two FWHM) and reporting the wing beside it (`Result.WingAt2Fwhm`, `WingAt3Fwhm`, the
profile's own value). Every refused profile returns (the R1 Lanczos master 2.32 px, the two-frame
stack 2.20, the VNG subs 1.73 to 1.90), every accepted width is unchanged to the hundredth, and the
exponents rose by one to three everywhere because the wing bins had been pulling them down. **What
remains:** above an exponent of about six the core cannot tell exponents apart (a beta-7 synthetic
reads 10.7), so a high beta means "Gaussian-cored" and the wing number carries the rest; and the
store's `MoffatBeta` column and E0's beta statistics were measured with the wing in the fit, so they
are a different quantity from a post-E1g-2 value until the masters are re-measured. The history:

`PsfProfileFit` stacks bright isolated stars after a per-star annulus background, then fits a Moffat in
LOG space, equal weight per quarter-pixel bin, over every bin above 0.2 percent of the peak out to 12
px, with the width fixed at the stacked profile's half maximum and only the exponent searched; it
refuses above a log residual of 0.5. A sharp stacked star (the R1 Lanczos master at 2.3 px, a two-frame
stack, a VNG sub at 1.8 px) is Gaussian to within 0.02 at every bin out to 2 px and then carries a
faint wing of half a percent to two percent from 3 to 5 px. No Moffat with that half-maximum width
follows both: the exponent that reaches the wing overshoots the core (0.159 where the profile has
0.106 at 2.1 px), the one that fits the core has no wing, and with two dozen equal-weight bins in log
space across three decades the search settles between them at 0.77 to 0.83 and refuses. A blurrier
master sits closer to the Moffat family and passes (the bilinear twin at 2.47 px, beta 3.9; the whole
night, 2.61, beta 4.6). **So the fit refuses sharp inputs systematically, which is the estimator step
refusing the frames the deconvolver most wants to measure**, and the betas it accepts on blurrier
masters lean the same way. It was first read as far-wing background residue (a floor relative to the
profile's outer level was built and withdrawn within the hour: the annulus already leaves the outer bins
at 0.03 to 0.07 percent, and the relative floor turned a detached halo's `PoorFit` into
`TooFewFitBins`); the fit's `Diagnostics` now carry the stacked profile, so the shape is read rather
than inferred. **The fix (E1g-2 in `docs/plans/deconvolver-training.md`)** is the log fit over the
bins above 2 percent of the peak (`PsfProfileFit.CoreFitFloor`, about 2 FWHM) with the wing reported
beside it (`Result.WingAt2Fwhm` / `WingAt3Fwhm`). On the sharp masters every refused profile returns
with the accepted widths unchanged to the hundredth; over E1e's 180 oracle rows the fit's own
refusals fell from nine entries to one, though the row count only fell 30 to 25, because behind the
shape refusal on the Eta Car 24 mm frame sits a star budget (the brightness band holds 38 / 10 / 2 / 0
stars at 1 / 2 / 3 / 4 px of injected blur), which no fit cures.

### A narrowband filter on an OSC sensor is effectively MONO, and the bake still builds it as colour

`FilterCurveDatabase.IsLineSelective` protects the RENDER and nothing upstream of it. It is read by
`MasterPreviewRenderer` (which picks `StretchMode.Unlinked`, so a fit of nothing is never asserted as
colour) and by `AstroImageDocument`, and by NOTHING in the debayer or the integration-strategy
choice: `StackingPipeline` picks Bayer drizzle purely on the CFA pattern, `DrizzleStrategy.AutoSelectMinFrameCount`
and how the lights feed its cells (`DrizzleCoverage`), and otherwise demosaics with held MHC. So a narrowband session
shot on a colour sensor is integrated into a three-plane master in which one plane holds the signal
and the other two hold out-of-band leak and noise.

**Measured on the archive's one such session** (`Rim Nebula 120s SII 4deg`, 2024-07-06, ASI533MC Pro
RGGB, 54 x 120 s, filed by group R under `SII`): through that filter the photosites respond
R 4.52 : G 1.00 : B 0.42 (its own flat, white balance divided out), so red carries about 76 percent
of the flux, green 17 and blue 7. The sky agrees, at R/G 5.25 to 5.63 and B/G 0.50 to 0.625 over a
sky of 0.1 to 0.2 ADU/s. SII sits at 672 nm, where a green or blue photosite has no business seeing
anything: what those two planes hold is filter out-of-band transmission and CFA crosstalk, not the
line.

**The right treatment is to extract the matching photosites and carry the result as MONO** -- red for
SII and Ha, green (with blue as a partner) for OIII -- at half resolution, rather than demosaicing
into three planes. Two thirds of the current master is not colour information and cannot become any;
it dilutes every whole-frame statistic taken over the master, and the only thing standing between it
and a rendered colour cast is the stretch-side veto.

**Not urgent, and deliberately not fixed yet**: one session in the archive is affected, its render is
already protected, and the linear master keeps the red plane intact, so nothing is lost that a later
extraction cannot recover. The note exists so the next person to read a three-plane SII master knows
it is expected rather than a defect, and so the fix is specified when it is wanted: gate the strategy
on the filter's line-selectivity the way the renderer already gates the stretch, and give the mono
result the same `FilterIdentity` so session grouping is unchanged.

### A stored expected sky is never found during a run for a rig whose camera names no filter (found 2026-11-07, #1974)

`ExpectedSkyStore.Find` matches a frame's key exactly, and the filter in that key is `Filter.IdentityKey`. Every camera
driver (DAL, ASCOM, Alpaca, and the fake) reports `Filter.Unknown` with no text when no wheel names a filter, and that
filter's identity key is EMPTY on purpose (`Filter.FromName`: an unrecognised filter with no text is "no filter", so a
narrowband flat cannot match lights with no filter card). The FITS writer then puts `FILTER = Unknown` for it
(`FilterNameForFits` falls back to the display name), and the reader keeps that text as the raw name, so the same frame
read back from its file has the identity key `Unknown`. `ExpectedSkyFitter` keys from files, so a model fitted for such a
rig is stored under `Unknown`; the session's judge keys the LIVE frame, looks for an empty filter, and never finds it. The
veil and transparency terms then read nothing in a run, while the viewer, which reads files, finds them.

**Measured**, by `SessionCloudTests` with the fake camera's default filter: a stored model an e-fold darker than the run's
sky, a dark site, and 0 of 18 lights saved as `MAYBE_CLOUD_`, the stored key printing `Unknown` for its filter. With a
named filter (a one-shot-colour camera behind a light-pollution filter, which keys the same live and from a file) the
run reads the model.

**What it reaches**: any rig without a filter wheel, one-shot-colour cameras among them. By the same reading of the code,
not tested, the clear-night references (#1976) have it too: `LightGradeKey` carries the same filter component, so a
reference recorded from files for such a rig does not equal the live group's key.

**Not fixed in the leg that found it**, because the choice moves what keys mean beyond the expected sky: either read the
placeholder `Unknown` as no filter wherever a grade or expected-sky key is made (the fitter, `LightGradeKey.Of`, the two
lookups), which re-keys references already recorded as `Unknown`; or stop the writer and reader turning "no text" into the
text `Unknown`, which touches every consumer of `IdentityKey` (flat and light matching among them). Either way the test
that proves it is `SessionCloudTests` on a camera that names no filter, which it does not yet have.

## Devices

### An SV605CC behind a VIA VL817 hub

Tracked by #1749 (bench). An SVBONY SV605CC cooled hard indoors stops delivering frames while its controls still
answer, its USB hub resets, and afterwards the camera stays unreachable until replugged. Seen through N.I.N.A. on a
laptop (19 Oct 2026, behind an SVBONY SV241's hub) and through TianWen's SVBony.SDK on the desktop (21 Oct, behind a
Gemini Power&Data Hub Advanced 3's hub). Both boxes carry the same VIA VL817 USB 3 hub (`2109:0817`/`2817`, billboard
`2109:8817`), and both programs ran SVBCameraSDK 1.13.4, so the stall is not one binding's. With the camera's USB
direct to the PC it ran 71 minutes at 80 % cooler with no fault; a night with another hub in front of the VL817, and
outdoors, was clean too. Not yet separated from cable, temperature and run length: two later runs through the same hub
were clean.

What is settled:
- **A stream restart does not clear the stall; closing and reopening the camera does.** `SvbSession.CancelExposure`
  stops and restarts the stream after a lost frame, and three in a row stayed lost; a new process's open delivered at
  once.
- **Never close the camera while a frame read is blocked.** N.I.N.A. crashed twice inside the SDK doing exactly that.
  SvbSession's reader waits in 250 ms slices and is joined before the stream stops.
- **From SVBony.SDK 1.14 the cooler is kept below 90 %** (the owner's rule for these bodies): the SDK has no power
  limit, so the binding's `CoolerGovernor` raises the camera's target a degree, at most every 30 s, while the cooler
  sits at 90 % or more, and brings it back toward the asked target, a degree at most every 2 minutes, once the power is
  down to 80 %. The frame records the target the sensor was held at. The hour at 80 % ran clean behind this hub, so
  the ceiling keeps a run out of the duty the stalls came with; it does not explain them. Not yet seen acting on
  hardware.
- **The node's log has the hub's side of it now** (#1745): when the hub reset, what went with it and what came back, and beside
  a lost frame how long before it that was. So the next stall says by itself whether the hub went first.
- **A power box's current is not evidence here.** The Gemini box samples volts and amps once every 3 s, instantaneously,
  against the cooler's PWM, so its reading sits at 2 A or at idle for minutes as the two clocks drift and flickers at the
  crossings, while the cooler runs steadily. Only an average over minutes estimates the draw (power-boxes P5, #1733).

### The guide-star bar was measured on synthetic and fake fields, never on a real faint guide field

Raised by #2050 (guider calibration accepted a candidate that was not a star). `GuiderCentroidTracker.StarSigmas` (6
noise sigmas of the 3x3 mean over the annulus's noise) and its prefilter keep a noise maximum, a hot pixel and a blob
with no stellar profile out of the candidate list, and a calibration started at a position with no star refuses up front.
Both halves of the bar are measured on `GuideStarAcceptanceTests` and the fake guide camera only. How a real faint guide
star on a real sensor (read noise, hot pixels, seeing) sits against it is not looked at: a faint star it misses would
read as "no star" at a position the operator chose. Open until a real faint guide field is run through `FindStars` and
`GuideStarReadout` (a bench check, tracked as #2056; the bar's comment on `StarSigmas` says the same).

## GPU / rendering

### Dangling stack pointer via single-argument Vortice ctors

`new VkPipelineColorBlendStateCreateInfo(attachment)` stores `pAttachments = &attachment` pointing
at the constructor's stack frame, which is reclaimed on return. On strict drivers (Mesa lavapipe)
the garbage `VkBlendOp` produced fully black output; on ARM64 the stack happened to hold valid ops,
so it "worked." Always `stackalloc` the attachment array with a lifetime spanning the
`vkCreateGraphicsPipeline` call and set `pAttachments` explicitly. Recorded in memory
(`feedback_vkblend_dangling_ctor`); it bit `VkPipelineSet`, `VkFitsImagePipeline`, `VkSkyMapPipeline`.

## Desktop shell

### Explorer draws no thumbnail for a FITS on a OneDrive path, and it is not our handler

Reported after 7.1.1627: a folder of FITS under OneDrive shows the app's file-type icon while the same
files copied to a local directory show thumbnails.

**It is not a failure, and the error code is what misleads.** Asking
`IShellItemImageFactory.GetImage` with `SIIGBF_THUMBNAILONLY` answers `0x8004B205`, which reads like an
error and is `WTS_E_EXTRACTIONPENDING`: the shell has QUEUED the extraction asynchronously and is
telling the caller to ask again. Reading it as a failure produced a first, wrong report that the
thumbnail feature was dead for every FITS. Retried properly, a OneDrive-backed file stays pending
indefinitely (twelve attempts across six seconds) while the same bytes in a local directory answer on
the first attempt. The files are `PINNED | REPARSE_POINT`: on the device, still behind the cloud filter.

**Our code is exonerated by direct measurement, not by argument.** `ThumbnailRenderer.RenderAsync` over
a `FileStream` on those very OneDrive files returns correct rasters -- 256x171 in 547 ms for the 238 MB
IMX455 single frame, 256x252 in 47 ms, 256x181 in 210 ms -- so reading a cloud placeholder is not the
problem, and buffering the shell's `IStream` is the only other thing the handler does.

**The cause is that inside a sync root our handler is never asked.** A cloud sync engine may register
ONE thumbnail provider for its whole sync root, and it then answers for every file in that root
REGARDLESS OF EXTENSION -- the documented placeholder mechanism, and a different registration from the
per-extension `IThumbnailProvider` the shell uses everywhere else. OneDrive registers one. Measured on
this machine, not inferred:

```
HKLM\...\CurrentVersion\Explorer\SyncRootManager\OneDrive!<sid>!Personal|<cid>!154
    ThumbnailProvider = {021E4F06-9DCC-49AD-88CF-ECC2DA314C8A}   "FileSync ThumbnailProvider"
                                             LocalServer32 -> ...\OneDrive\<ver>\FileCoAuth.exe
    [UserSyncRoots]  <sid> = C:\Users\<user>\OneDrive
```

which is exactly the folder in the report. So the shell asks OneDrive, OneDrive has no thumbnail for a
FITS and never produces one, and the extraction stays queued forever -- which is precisely what
`WTS_E_EXTRACTIONPENDING` for ever and ever looks like from outside. **Nothing about this is specific to
FITS, to our handler, or to MSIX packaging**: PaintShop Pro's `.pspimage` reports the identical symptom
against its own handler, working outside OneDrive and not inside, pinned or not.

**Not fixable from the app, and worth being clear why.** The per-root registration is OneDrive's and
covers every extension; there is no way to contribute a handler for ONE file type inside somebody else's
sync root, and taking that key would hijack thumbnails for every file the user syncs. The workaround is
the one the user already found: files outside the sync root draw thumbnails normally.

**A TIFF drawing correctly in the same folder was the other misleading signal**, and the first
explanation offered here for it -- an in-box WIC codec loaded in-process versus a packaged handler
confined to the surrogate -- is supersededly wrong. The simpler reading, consistent with the
registration above, is that OneDrive's own provider serves the TIFF because the service renders that
type and has nothing for FITS. Inference, not measurement, but it needs no second mechanism.

**What this DID change is the handler's own appetite, and in the opposite direction to the report.**
Chasing the thumbnail into the sync root would have been the wrong fix: reading the stream is what
HYDRATES a placeholder, so a handler reached inside a cloud folder downloads every frame merely
because Explorer asked whether thumbnails exist -- and the pictures would all look right while it
happened. `AstroThumbnailProvider` therefore reads nothing in `Initialize` (it keeps the `IStream`;
`GetThumbnail` does the reading) and implements `IThumbnailSettings`, answering
`WTS_E_FASTEXTRACTIONNOTSUPPORTED` under `WTSCF_FAST` -- a flag that means "answer from something
embedded or do not answer", and a FITS embeds nothing. OneDrive was inadvertently protecting the user
from a download storm we would otherwise have caused; the protection is now ours and applies to every
sync engine, including the ones that DO route to a per-extension handler.

`ThumbnailDiagnostics` (failures only, `OutputDebugString` plus a log under
`LocalApplicationData/TianWen/Logs`, redirected by MSIX into the package LocalCache) stays in place for
the next shell question: a line means the handler ran and how far the stream got, an empty log against a
thumbnail-less window means it was never asked. It cannot be used to confirm the above on the SHIPPED
package -- 7.1.1627 predates the instrumentation, so its silence is not evidence.

Unrelated but adjacent, and correct behaviour: `corr.fits` answers `0x8004B200`
(`WTS_E_FAILEDEXTRACTION`) because an astrometry.net correspondence table carries no image HDU, which
is the HDU walk declining cleanly rather than a bug.

## Dependency injection

### `Microsoft.Extensions.Logging` never resolves a non-generic `ILogger`

DI registers `ILogger<T>` (open generic) and `ILoggerFactory`, never `ILogger`. A ctor
`(Foo, ILogger? logger = null)` therefore silently gets `logger = null`, and every
`_logger?.LogDebug(...)` goes dark -- which is exactly how the `CatalogPlateSolver`-fails-on-drizzle
bug hid for weeks (no diagnostics fired). Use `ILogger<TSelf>` for direct resolution, or a factory
lambda when a non-generic `ILogger` ctor parameter must be preserved. Full writeup in the
"Plate Solving" section of `../CLAUDE.md`.

## Fake device simulation

### Sidereal baked into the fake mount's reported RA breaks the guide-loop render

`FakeMountDriver.GetRightAscensionAsync` returns `_ra + _accumulatedRaHours` where
`_accumulatedRaHours` includes the full sidereal advance. The hand-rolled `GuideLoopTests`
renderer drives the star from `(reportedRa - initialRa)`, so the simulated guide star races across
the frame at ~20 px per 2 s exposure -- past the 16 px tracker ROI -- and is lost after ~2 frames.
The neural-vs-P comparison consequently records only ~2 error samples over 360 frames and proves
nothing. A real tracking mount holds sky-RA roughly constant (sidereal is tracked out), so sidereal
must never be an additive term on reported RA. The coherent fix (believed/true seam, disturbances
as composable terms, sensor vs pointing stages) is designed in
[`architecture/fake-disturbance-model.md`](architecture/fake-disturbance-model.md).

## Scan provenance: every package spells it differently

Measured across the 10P archive (540 FITS) and three Astro Pixel Processor stacks, 2026-08-25.

**The first pass at this concluded APP's HOO composite "carries no provenance card at all". That was
wrong, and wrong in an instructive way: the census searched for `SWCREATE` / `IMAGETYP` / `STACK_N` /
`NUMFRAME` and APP writes none of them.** The file is in fact richly self-describing --

```
SOFTWARE= 'Astro Pixel Processor by Aries Productions'
VERSION = '2.0.0-beta29'
FRAME   = 'Other/Processed'    / frame was processed by Astro Pixel Processor
FILT-1  = 'HOO 1 composite'
```

-- in a vocabulary we simply were not reading. A search that does not cover the space says nothing
about the space.

| card | who writes it | says |
|---|---|---|
| `IMAGETYP` / `FRAMETYP` | N.I.N.A., MaxIm, most capture software | frame type |
| **`FRAME`** | **Astro Pixel Processor** | frame type, incl. `Other/Processed` for derived output |
| `SWCREATE` | SharpCap, N.I.N.A. | author |
| **`SOFTWARE`** | **Astro Pixel Processor** | author |
| `SWMODIFY` | us (and MaxIm's convention) | who modified someone else's file |
| `STACK_N` / `NUMFRAME` | us / APP + others | an integration of N frames |

All six are read now: `FRAME` falls in behind `FRAMETYP` and `IMAGETYP`, `SOFTWARE` behind
`SWCREATE`, and `FrameType.Processed` exists so "this is derived" is a positive statement rather than
the `None` that means "we could not tell".

**Two traps worth keeping.** `EXPTIME = 0` is NOT usable as "not a real frame" -- a bias is
legitimately zero-second. And `'Other/Processed'` contains a **slash**, which is also the FITS comment
separator: a reader that splits on it before extracting the quoted string truncates the value to
`Other` and the match silently fails. (Both spellings are accepted, so it does not matter which
arrives.)

**Still open: `SWMODIFY` is overloaded.** Its correct meaning is "our software modified someone else's
file", which `FitsHeaderEditor` header-tagging also is -- `dataset tag-filter` amended 525 frames of
the 10P set. The scan needs the narrower "we produced these PIXELS, do not re-ingest". They only fail
to collide because header surgery writes no `SW*` card, which is a convention rather than a guarantee:
the day tagging stamps `SWMODIFY` honestly, every frame it touched drops out of its own stack. A
dedicated "derived pixel product" card would make the guard a fact instead of an accident.

## A `--noise-scale` stars export is sized against the recorded noise, which a crowded master overstates

`dataset degrade --mode stars --noise-scale S` carries each plate cell at S times the master's noise by adding
sqrt(S^2 - 1) times the master's RECORDED sigma. The record is read off the master with its stars in, and in a crowded
field it overstates the noise between the stars (#1786: 1.11 to 1.17 times on the Lobster master, up to 1.5 on an eta
Carinae one). A plain stars export has held its level to the starless plate's reading since 2026-11-19; under a noise
scale it is left at the record on purpose, so such an export still compares with the #1947 noise-check arms. On Lobster
(the plate reads 0.8 of the record) a scale of 4 gives a cell at 3.96 of the record, about 24 % over four times the
noise that is really there. Bounding it would change what those arms measured; nobody has needed it yet.

### Explorer detail columns: an unpackaged install needs elevation, and a cloud placeholder gives none

Tracked by #2429, plan: `docs/plans/explorer-thumbnails.md`, "Detail columns". Windows reads a property handler
only from `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\PropertySystem\PropertyHandlers\<ext>`, so the
tarball's registration without elevation writes the thumbnails and associations and logs one warning that the
columns need the Store install or an elevated registration. Separately, the handler is given a stream and reading
it hydrates a OneDrive placeholder, so the columns of a file that is not on disk stay empty, and inside a sync
root the shell may not ask the handler at all (see the thumbnail entry above). Neither is fixable from the app.
