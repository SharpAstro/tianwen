# Deep-Sky Stacking, Enhance & Display-Render Pipeline

Architecture reference for the deep-sky integration pipeline (`tianwen stack`) and,
specifically, the **unified display-render** layer that turns a linear integrated
master into the colour-calibrated PNG quick-look and the `--split-plates` edit
TIFFs. Sibling of, but completely separate from, the planetary lucky-imaging
stacker (`docs/plans/planetary-stacking.md`).

**Scope of this doc:** the flow from `StackingPipeline.RunAsync` down to the
per-pixel stretch, with the colour / white-balance / pedestal decisions that keep
the PNG and the split plates colour-matched and neutral. The buffer-lifecycle /
live-capture path is a different doc (`image-pipeline.md`).

## Code map

| Concern | Type | Project |
|---------|------|---------|
| Orchestrator (scan -> cal -> register -> integrate) | `StackingPipeline` | `TianWen.Lib/Imaging/Stacking/` |
| Post-integration disk side-effects + enhance + render | `MasterPostProcessor` | `TianWen.Lib/Imaging/Stacking/` |
| SPCC + sky-bg WB, bg-neut, MTF stretch, PNG/TIFF render | `MasterPreviewRenderer` | `TianWen.Lib/Imaging/Stacking/` |
| Pure stretch-uniform math (CPU/GPU single source) | `StretchSolver` | `TianWen.Lib/Imaging/` |
| AI enhance step program (`CanonicalProgram`: BlurX-first, split or whole-frame) | `SharpenPipeline` | `TianWen.Lib/Imaging/Enhancement/` |
| Per-pixel CPU stretch | `Image.StretchedPixel` kernel (behind `RenderStretchedRgba` / `RenderStretchedRgba16`, which only quantise) / `StretchChannelCpu` | `TianWen.Lib/Imaging/` |
| CLI verb | `StackSubCommand` | `TianWen.Cli/` |

`MasterPreviewRenderer` + `StretchSolver` are **CPU-only** (no GPU, no UI), so they
live in `TianWen.Lib` and `MasterPostProcessor` drives them in-pipeline. The
viewer's `AstroImageDocument.ComputeStretchUniforms` / `ComputeSkyBackgroundWB`
forward to `StretchSolver`, so the stretch math has one source the GLSL + CPU
paths agree on.

---

## 1. Top-level pipeline: `StackingPipeline.RunAsync`

```mermaid
flowchart TD
    Start([RunAsync]) --> Scan[Scan DataRoot for FITS]
    Scan --> Prov{TianWen product?<br/>STACK_N gt 0 OR<br/>TianWen SWCREATE}
    Prov -->|yes, not --include-integrations| Drop[Drop from scan<br/>report in ScanSummary]
    Prov -->|no| Keep[Keep as input sub]
    Keep --> Cal[Build bias / dark / flat masters<br/>per cal group]
    Cal --> Group[Group lights by<br/>target / exp / gain / temp / pattern]
    Group --> Reg[Register each light<br/>star-quad match vs reference]
    Reg --> Strat{Strategy auto-pick}
    Strat -->|RGGB, 5 frames or more that feed every cell| Driz[Bayer drizzle]
    Strat -->|else| Demo[held MHC demosaic + sigma-clip reject]
    Driz --> Post[MasterPostProcessor.WriteMasterAsync]
    Demo --> Post
    Post --> Yield[yield GroupResult<br/>master path, SPCC, elapsed]
    Yield -->|next group| Group
```

**Provenance skip (never re-ingest our own outputs).** The scan drops any
TianWen-produced FITS so a processed image parked alongside the lights is never
re-stacked as a fresh sub. Two markers, both gated by `--include-integrations`
(`IntegrationFitsWriter`): `STACK_N > 0` (a master) OR a TianWen `SWCREATE` prefix
(`IsTianWenProduct` -- catches AI sharpen / enhance outputs, which inherit the
master's `SWCREATE` but carry NO `STACK_N` and an `IMAGETYP=Light` copied from the
original subs, so the `STACK_N` check alone misses them, and they silently
re-stack into a ghost master). The `ScanSummary` is reported on the progress
channel -- silent re-ingestion was the footgun this closes.

**Which program made it (#3017).** `SWCREATE` of a stack, of its maps and of a calibration
master is the writer's name, then the library's version and commit
(`TianWen.Imaging.Stacking.Integrator 12.0.0+e78565da`, `BuildInfo.Program`); the manifest's
`CreatedBy` and a dataset session's `Program` in `stats/sessions.jsonl` say the same. Before
2026-12-28 they had the name alone, and of two stacks of one night only the folder told which
of four fixes that had landed within 26 hours was in it. The card says what made a file; it
decides nothing: a step runs again by its own version, a session by its recipe.

**What kind a frame is: its own word, else its folder's (2026-12-22).** The scan
(`StackingPipeline.ScanFramesAsync`, the one the stack, the workbench's import page, its inspections and the grade read)
takes `FRAMETYP` or `IMAGETYP` where the file states one it knows. A file that states none takes the kind the name of its folder
says (`FolderFrameKind`: whole words, the deepest folder that names a kind, a dark flat before a dark; a name with two kinds in it,
an offset with a number and a dark nebula say none), and `FrameInfo.KindFolder` keeps which folder said it. The run says how many
there were and from where. A file that states a word nobody knows (`ImageMeta.UnknownFrameType`) is left out and says so: its
folder does not overrule its own word. Until then only the import page read the folders, so it showed darks the stack never took.
A dataset bake's scan of the archive (`SessionDiscovery.ScanAsync`) is another one and reads the cards alone: a file that states no
kind is in no bake, whatever its folder is called, so which frames a model was trained on does not change with a folder's name.

**A group of fewer than four lights is left out** (`StackCalibration.MinSubGroupFrames`) with one line in the log, for beside a real group it is nearly always a frame or two whose cards drifted. Where no group is
larger each is a result of the run with what it lacks (2026-12-31): until then the run ended in "0 integrated / 0 groups" and why stood in the log alone.

**A master says what it was built from, and a stale one is built again (2026-12-22).** A master's file name says which
configuration it serves, never which frames built it, so a cache asks the file (`MasterFrameBuilder.IsBuiltFrom`; `MasterSet.IsBuiltIn`):

- `DSETFPR`, `DSETNIN`: the frames, by name and date, and how many (`InputSetFingerprint`, which holds the flat recipe too).
- **A flat's fingerprint holds the pedestal's.** The bias or dark flat taken out of each flat before it is normalised changes the
  master's pixels and not its own frames, so a flat built on last week's bias was served after this week's bias was added. Which
  pedestal a flat takes is planned with the flat (`StackCalibration.PlanFlats`), before anything is built, against the flat's own key and date.
- `DSETCON`: what is in the frames, from each one's name, size and first 128 KiB (`InputContentDigest`). Frames put in the place of
  others under the same names and dates are other frames. A master without the card is trusted on the first two, as it was before.

**Two cameras never share a master (2026-12-22).** `MasterGroupKey.Camera` is the camera by the name its frames state (`INSTRUME`).
Two bodies of one sensor model agree on size, gain and offset and share neither amp glow nor dust, so one's darks were averaged
into the other's master. The sets are split by it, and `CalibrationResolver.CameraCompatible` refuses a master of another camera
to a group of lights (an unknown camera on either side is no difference), as the dataset bake already did. The camera is in a file's or a group's name
only where two would otherwise share one, so a folder of one camera keeps the names it always had.

**Registration, and what a master's width is made of (2026-09-07).** Detection runs once per light on
the pre-debayer mosaic (`FrameRegistration.FindStarsAsync`), where a single warm photosite is refused by
its peak-photosite share of the 3 by 3 flux (`Image.SinglePhotositeFractionMax`, measured 0.92 to 0.99
for warm pixels against 0.15 to 0.41 for stars); the bulk affine is a RANSAC over quad centres
(`StarReferenceTable`), and `RegistrationRefiner.RefineRigid` closes its residual with a Procrustes over
nearest-neighbour pairs, dropping any pair whose raw positions coincide while the bulk affine moved the
detection (`UnmovedTolerancePx`): a detection fixed to the sensor pairs with its own copy at minus the
drift, and averaging those in halved every shift under 5 px on a warm night. Each frame is then placed
on the union canvas by `Image.WarpToReferenceGridAsync` with the kernel `--warp-interpolation` names:
clamped Lanczos-3 (`Lanczos3Clamped`, the default since 7.1) adds none measurable and bounds the ring
the plain kernel draws on a debayered plane (13 percent of a star's peak, since per colour a 2 px
star is a spike; the clamp is PixInsight's rule at a measured 0.7), bilinear (every master built
before 7.1) adds phase times one minus phase of a pixel's variance per axis, about a pixel of FWHM in
quadrature at 2 px seeing. **A master is the mean of its
warped frames to 0.3 percent**, star by star: the combine, the rejection and the normalisation add no
width, so a master's width is its subs' plus the kernel's plus any misregistration, and nothing else.
The measurements behind each clause: `docs/plans/deconvolver-training.md`, E2.10a "the third finding
placed" and R1; the traps: `docs/known-limitations.md`.

**A light that its hundred brightest stars do not place is tried again with 300 and then 1,000 of them**
(`FrameRegistration.MoreQuadStars`, 2026-12-30, #1543). A quad is known again only where all four of its stars
are among the brightest of both frames, and two frames that share a fifth of their sky have few of the
hundred brightest in common. Of 400 made-up pairs each (turned any way, a quarter of the faint stars missed by
one of the two, a tenth of the stars false) so many were placed, by the first try and by all three:

| Stars a frame | 30 % of the picture in common | 20 % | 15 % | 10 % |
|---|---|---|---|---|
| 150 | 47, 118 | 15, 51 | 7, 18 | 4, 10 |
| 400 | 351, 366 | 226, 257 | 110, 131 | 34, 44 |
| 1,200 | 355, 400 | 219, 386 | 110, 330 | 40, 180 |
| 3,000 | 353, 400 | 228, 397 | 112, 378 | 34, 276 |

- **Not 1,000 from the start.** The fainter stars are the ones that differ from frame to frame, and there is a
  night on which 500 of them placed nothing (`FrameRegistration.DefaultQuadStars`).
- **What is found is held against every star of the frame**, since more stars make more quads that look alike: at
  least eight stars, and at least a fifth of those that lie on both frames, meet one of the reference's within
  2 px. Of 7,596 matches of such pairs the 7,565 right ones met 64 % of them or more, the 31 wrong ones under
  eight stars or 2 %. The limit lies low because a real frame has fewer to meet: warm photosites, a lens that
  bends its corners.
- **The first try is held against it too** (`FrameRegistration.IsBorneOut`): alone it placed 60 of 8,358 pairs 12
  to 210 px off, by its loosest tolerance and a handful of quads, and such a light went into the stack. A match
  that enough stars bear out, and that another round of the fit does not change, keeps exactly the transform it
  had. Any other is fitted until no more stars meet (`Confirm`, which also wants the camera's scale, to a
  hundredth), and is given up where that does not bear it out either.
- **Such a light is stacked where it shares a third of its picture with the reference**
  (`FrameRegistration.LeastInCommon`). A stack is cropped to what every light reaches, so one that is far off
  would cost the picture more than it brings. It is left out as `SkippedTooLittleInCommon`, and the log says how
  much it shares and where it lies. The first try's lights are taken however little they share, as ever.
- **A match that draws the whole frame together is no place** (`FrameRegistration.KeepsItsSize`): once in those
  pairs the affine put every star of a frame onto one star of the reference.
- **A light that shows its stars twice says so** (`FrameRegistration.TwiceBy`). Where the telescope moved while a light was
  exposed, the nearest star to each is its own second image. Where the two are about as bright, none of its shapes is one of
  the reference's, however many stars are asked, and it is left out as `SkippedStarsTwice`: right so, for it would put every
  star into the stack twice. Where the second image is faint the light has a place and keeps it, and the log names it. It is
  told by the hundred brightest stars: a third of them or more have a neighbour at one and the same offset, up to 40 px
  away. Eight of 22 lights of an M33 night are so, and none of the 165 of three other nights. Such a light has up to twice as
  many stars, which speaks for it in `ReferenceScore`, so `TryPickReference` passes it over: no other light would find its
  place on it.
- **Two finished masters are held against each other's stars in the same way** (`MasterAlignment.MatchAsync`: `image align`,
  the workbench's Align, a dataset's pairs of nights). They were left where the shapes put them. Of 9,000 made-up pairs with 60
  to 500 stars that placed 7,012, 215 of them more than a pixel off at their worst corner, 55 more than five, one 3,178. Fitted
  to all of their stars 6,989 are placed, 22 of them more than a pixel off and none more than 1.4, and with 500 stars the middle
  one lies 0.08 to 0.12 px off instead of 0.13 to 0.18. Those figures are of that sweep of 9,000, which is not in the tree. The pairs a test holds are others
  (`MasterAlignmentTests.AMasterLiesWhereAllOfItsStarsSay`: 700 of them, 600 with 150 stars), and the worst of its 150-star ones are 2.24 and 1.73 px off. A master of another scale finds no match at all, as ever: the matcher
  compares the longest side of a shape in pixels.

Pinned by `RegisterLoopLittleInCommonTests`, which has pairs that the first try alone misplaced, by
`FrameThatShowsItsStarsTwiceTests`, and for masters by `MasterAlignmentTests.AMasterLiesWhereAllOfItsStarsSay`.

**Drizzle normalises per frame, per CFA COLOUR, same as every other strategy normalises per channel.**
`DrizzleStrategy` and `TilePipelinedDrizzleStrategy` forward-project raw CFA samples directly (no
debayer, no warp), and used to skip `Normalizer` entirely on the theory that "every interior pixel
averages the same frames, so a session-long sky trend is one constant across the whole master." That
was never true: the forward-project deposit spreads weight UNEVENLY across the 2x2 CFA phases under
sub-pixel dither (measured 13-30% per-frame variance on a real 135-sub RGGB session), so different
output channels end up as the weighted average of a different effective MIX of frames. A session-long
sky trend then bakes into the master as a fixed phase-locked 2x2 colour bias (measured R 1.67, G 1.06,
B 1.90 sigma of block-median spread on 10P/Tempel 2), independent of any comet mask -- see "A masked
layer needs a strategy that NORMALISES" in `docs/plans/comet-integration.md`, which found the same root
cause first, just amplified by masking.

The first fix called `Normalizer.ComputeStats`/`Apply` on each frame's whole raw CFA plane -- ONE
scalar per frame, mixing all four Bayer positions together, dominated by green (2x the photosites of
red or blue). That closed most of the gap (R 1.67 -> 0.45, B 1.90 -> 0.40 sigma) but left a visible
residual (R 0.31, B 0.30 sigma even/odd COLUMN level, same sign in 100% of blocks) because a pooled
scalar cannot follow a per-COLOUR drift: measured on the same 10P/Tempel 2 session, bias-subtracted
sky G fell 46% while R/G and B/G held within only ~2-3% -- small, but real, and invisible to a scalar
dominated by G. Both strategies now call `Normalizer.ComputeCfaStats`/`ApplyCfa` instead: Red, Green
and Blue photosites are each mapped onto `IntegrationJob.Options.NormalizationTarget` with their OWN
scale (mirroring how every debayered strategy already normalises R/G/B independently via
`Normalizer.ComputeStats`'s per-`ChannelCount` loop -- a raw Bayer plane is `ChannelCount == 1`, so the
per-channel discretion needs a per-colour CFA traversal instead). This dropped the residual to R 0.02,
B 0.01 sigma even/odd column level (same sign in ~57% of blocks, i.e. noise, not bias) and R 0.06,
B 0.06 sigma block-median phase spread (down from 0.45/0.40, now level with G's 0.04). Per-pixel noise
did not move materially.

**Matched-star R/G and B/G colour ratios DID move substantially (measured ~3.7x and ~1.6x) between a
single-scalar/unfixed master and a per-colour one -- checked, and this is expected, not a regression.**
A single WHOLE-FRAME scalar is the SAME multiplier for every colour, so it cannot change the RATIO
between channels (confirmed: R/G, B/G moved <0.4% between the unfixed and single-scalar masters).
Per-colour normalisation maps each colour's OWN median to the target independently, which is
mathematically equivalent to DIVIDING every star's apparent brightness in that colour by that colour's
own sky level -- so it erases the camera's raw inter-channel colour balance, star and sky alike, not
just the session-long DRIFT in it. That sounds alarming until you check what the STANDARD (debayered)
path already does: `Integrator`/`TilePipelinedStrategy`'s existing, unmodified `ApplyNormalization`
(default on everywhere) runs the exact same per-channel scale-to-target on a debayered frame's R/G/B
planes, and on the shared `RgbBayerSyntheticFixture` (a fixed per-colour gain baked into BOTH sky and
star equally) it washes the master's R/G/B medians to EXACTLY 1.0000, not the raw gain ratio --
confirmed by instrumenting `StackingPipelineRgbBayerSyntheticTest`. TianWen has never preserved raw
camera colour through integration on EITHER path: § 4 below, "The render model: WB once, per-plate
self-stretch", is why -- SPCC fits colour against real Gaia photometry on the FINISHED master, which is where a
systematic per-channel multiplicative error (exactly what per-colour normalisation introduces, and
exactly what SPCC's white-balance fit corrects) belongs. Per-colour drizzle bringing its PRE-SPCC
colour handling in line with the standard path's PRE-SPCC colour handling is the fix working as
intended, not a side effect to walk back. (The two masters compared here used `--no-plate-solve`, so
neither ever reached SPCC; the comparison is pre-SPCC against pre-SPCC on both sides.)

**An UNNORMALISED drizzle has the same phase bias, and the fix there is a SHIFT, not a rescale.** The
dataset bake (`SessionRegistrar`) integrates with `ApplyNormalization` off on purpose: its master must
stay on the subs' linear scale for the tiler and the N2N pairs, so none of the above reached it, and
its drizzled masters carried the pattern. Measured on the 2026-09-16 bake with the even/odd
adjacent-difference metric (`tools/master-quality/measure.py`, background pixels of the central square,
in per-pixel sigma): 57 drizzled masters at a median 0.28 sigma, 27 above 0.3, 9 above 1, worst 8.9
(Statue of Liberty); 28 non-drizzle masters at most 0.053, which is the metric's floor.
`IntegrationOptions.DrizzleSkyReference` fixes it without touching the scale: every frame's per-CFA
colour sky is shifted onto one session-wide sky (`Normalizer.OffsetCfaToReference`), so the phases
agree and a star keeps its flux over the sky. The registrar takes that sky as each colour's MEDIAN
over the subs, measured on the calibrated raw frames its warp pass already loads, and hands the same
sky to the master and both halves, so the pair stays level-matched. **Not the registration
reference's own sky**, which was the first version: the reference is chosen for its stars, and on
Statue of Liberty its sky was 2.1x the session's, which lifted the whole master onto that pedestal
and halved every structure's contrast relative to the sky (the absolute differences were unchanged),
the quantity the tile stretch works in. Rebaked Great Orion (SV605CC, 68 frames): R and B column
offsets 2.20 and 2.39 sigma (94 and 96 percent sign agreement) became 0.02 and 0.00 (51 and 50
percent), and the green checkerboard (0.77, invisible to the row and column terms until the metric
gained one) went to 0.03. Rebaked Statue of Liberty (SV605CC, 256 frames, median sky): the worst
master's blue column offset of 8.88 sigma (100 percent) became 0.06 (52 percent), every term of every
channel is at most 0.12, and the field median sits 6 to 7 percent under the old master in all three
colours (R 0.00622 against 0.00665), where the reference-frame sky had doubled it. Blue's background
sigma fell from 7.1e-4 to 1.8e-4: three quarters of what that plane had been reporting as noise was the
pattern. Old against new, per channel, is `measure.py` over both files (level, background sigma and
the three pattern terms) and `compare_masters.py` beside it for the eye. It also removes the dark and bright bands along a drizzled master's
partly covered edges, which were the same drift: an edge pixel averages only the frames that reached
it. Pinned by `DrizzlePerFrameNormalizationTests` (the unnormalised pattern, then its removal at the
reference's levels), `NormalizerCfaTests` and `DatasetSessionRegistrarTests`.

**A frame's sky is levelled PLACE BY PLACE before the frames are mixed (#2815).** Both fixes above put a frame's WHOLE sky on one
level. What its sky did in one place of it stayed: a gradient that turns through the night, haze, a cloud over one corner.
Neighbouring pixels that average different frames then average different skies, and the master has a stripe from one pixel row to the
next, red and blue opposite ways because their photosites sit on opposite rows. In eta Carinae 2025-01-14 (ASI585MC Pro at 24 mm, 116
frames, many of them through cloud) the red rows stood 2.7 times the grain apart. It came in two ways and has one cure:

- **In a Bayer drizzle** a cell's red comes only from the frames whose red photosites land on it, so an uneven dither feeds one row
  from other frames than the next, clip or no clip. `LocalSky` reads each raw frame's sky on 32 px blocks OF THE CANVAS, so that every
  frame's block is the same piece of sky, takes it off each photosite before the deposit, and gives the master one level back. It reads
  each of the pattern's four photosites by itself, because a sensor can hold its two greens at two levels, which is a pattern of its own
  (five raw frames of that night: 22 counts apart, a frame's noise being 500).
- **In a stack of demosaiced frames** every pixel has every frame, and without a clip there is no stripe. **The clip makes it.** A frame
  whose sky stands off is dropped where the noise carries it over the line and kept a pixel away; a filled-in red is the mean of measured
  ones and quieter than they are, so its column drops the frame and the measured one beside it keeps it. `FrameDrift` already read each
  frame's sky for the standard error; now it comes off every sample BEFORE the clip (`IntegrationColumnKernel`), and the level goes back
  on. The demosaic is not to blame: any of them has quieter filled-in values.

**On demosaiced frames the sky is how far a frame stands off the first one** (`FrameDrift.Reader`): every second pixel less the first
frame's, the middle of those in each 32 px block, so the scene both show drops out before anything is measured. **A block whose pixels
disagree is not read** and takes the drift beside it, because the glow round a giant star follows the seeing by thousands of counts and is
no sky. The first form of this took the middle of each block's own values. It rode up and down that glow, and a stack of the Pleiades lost
up to half of the light at one side of its brightest stars while every ordinary star kept all of its own. `AGiantStarKeepsItsLight` draws
that star. **The block takes it before the frames are compared**: some of them read a block there and others do not, and the usual sky of those
that do is not the night's, which the blocks beside it go by (`AFallingSkyLeavesNoPatchBesideAGiantStar`). What
the levelling itself still moves beside such a star is some 0.6 percent of its light in a tile of 6 px at the most; the clip alone moves 6 to 11.

**A drizzle leaves a giant star's blocks out as well** (`LocalSky.SteepBlocks`): those whose photosites spread over five times as far about
their plane as in the frame's usual block, which on a raw light is 33 of some 9000 blocks at most. **The first frame that reaches a block says
for all of them**, since a block that some frames read and others did not would leave the star's light in part of the frames, and no one level gives
that back. With those blocks read a photo stood 11 to 14 of its grain off the truth 42 to 50 px from a drawn giant whose seeing changes by 12
percent; a plain drizzle stands 5 off, and one without them 4 (`AGiantStarKeepsItsLightInADrizzle`).

**Both greens of a block are read, or neither** (2027-01-01, #2787). The sky is read for each of the four places of the mosaic's pattern, and a master is given one level back for each colour. In the dark bay before the core of
the Orion Nebula the photosites of one block spread by just about five times the usual, one green over that line and one under it. So one was held from the blocks beside it and the other read, green got the mean of the two
back, and its cells of even rows stood as far under their surroundings as those of odd rows stood over them: a grid of dots, strongest in the middle of the block and gone at its neighbours', up to 15 times the master's
noise. Red and blue had none of it there, which told the cause (`BothGreensOfABlockAreReadOrNeither`).

**And the top of something steep is not read** (2027-01-01, #2787). Burnt-out photosites are all alike, so a block in the middle of a burnt-out core looks like the calmest sky there is. In the core of the Orion Nebula one block
had 176 of its 289 red photosites burnt out and was read as a sky of 0.96 of white. The blocks round it were left out for being steep, and where a block is left out it takes the mean of its read neighbours (`BlockGrid.Hold`):
three of them had that one alone. So the sky that was taken off the dark hole beside the core climbed from 0.12 to 0.96 of white from one block to the next. A light's sky is taken off where each photosite lies and the master
gets it back at the cell's middle, which is a third of a pixel from there, in even rows and columns to one side and in odd ones to the other: a grid of red dots, 19 times the noise in the typical cell and up to 63. So read blocks
that hang together with no other read one, because only steep ones lie round them, are left out with those where they stand over them by more than those spread: here by five times as much. The calm inside of a bright ring does not,
and is read. So are more blocks than there are steep ones, which is the far side of an edge that crosses the picture (`TheTopOfSomethingSteepIsNoSky`). It is the first frame's to say, as above.
  - *On that night's own lights*: a copy of these steps, run on a crop of the 31 raw lights, draws the stack's grid as it is (1.00 to 1.01 of its height, correlation 1.00). In noises, with both repairs and each cell put back to its middle
    (`DrizzlePlaces`): in the dark hole the typical cell goes from 19, 13 and 3 in red, green and blue to 3, 3 and 2, and in the dark bay the worst hundredth of the green cells from 27 to 4. What is left there is the nebula's own fine structure.

**What goes back is a mean of the frames' skies in which each frame has one weight for the whole picture** (`BlockSurface.LevelOf`). A frame's sky is
one height and a shape about it, and the weight says how near the shape lies to the one the frames have together, counted in what is usual at each block:
whole up to three times as far as in the better quarter of the frames, none from six times that on. So nearly every frame of a clear night has the same one.
It has to: what the frames are levelled by holds the light of a giant star too, which changes with the seeing, and weights that fell off at once took 3.7
percent of a drawn giant's light in a drizzle, where these take 0.1. The height given back is taken from the frames that have a part. The plain mean would leave a passing cloud in the master as a patch, now that the clip no longer sees it. Until
December 2026 each block had a robust mean of its own (`StatisticsHelper.BiweightMean`), and that put steps between the blocks (#3012). The training build does not scale its
frames, so their skies lie hundreds to thousands of counts apart, and a robust mean weighs them otherwise in one block than in the next:

| night | frames | each block's own robust mean | the plain mean | one weight a frame |
|---|---|---|---|---|
| Orion Nebula, 2021-11-28 | 56, the sky falling by 6,750 counts | steps of 0.83 noises, up to 10 noises off | 0.05, 1.8 | 0.05, 1.1 |
| Centaurus A, 2022-03-12 | 110, by 1,900 | 0.13, 0.7 | 0.07, 0.7 | 0.06, 0.4 |
| Large Magellanic Cloud, 2021-12-29 | 22, by 1,700 | 0.05, 0.3 | 0.04, 0.3 | 0.04, 0.3 |
| eta Carinae, 2025-01-14 | 125, 69 through cloud | 0.88, 17 | 0.20, 6.9 | 0.04, 0.7 |

In noises of a pixel of the stack: how unlike a block is to those beside it, and how far the level stands off what the night's clear frames say (the 99th
percentile). It goes back only where a frame has a sample: a pixel no frame reached holds nothing (0 or NaN), and
with the level in it the ring round a stack would pass for sky. A stack nothing is clipped from (under five demosaiced frames) is combined as it comes,
and the live view's running mean (`LiveAccumulatorStrategy`) is not levelled.

**Past the place where some of the frames end, the others go on from the sky that all of them have together (`SharedSky`).** There the mean is one of
fewer frames, and what those have of their own shows as a step. After the meridian flip the camera sees the sky the other way round, so what the flat
leaves of the lens's shading lies the other way round on it, and the mount seldom points where it did. In a mosaic of the Vela remnant the photos of one
field lay 420 px further on after the flip, and the strips along two sides of the field stood 1 to 2 percent of the sky off, each in a tint of its own.
Two things come off a frame that reads on, before the mean is taken there:

1. **Its slope** over the common sky, seen in the blocks that all of the frames read. It is followed for half as far again as those blocks reach from
   their middle, and held from there on.
2. **What it still lies off the common sky beside the edge**, as the blocks within some 130 px of the nearest place there say. So it goes on without a step.

The blocks that all of them read keep their value. A frame without a part in the level goes on too, at next to no weight: under a bright sky the shading
stands far over the noise of a block, and of 12 photos before the flip and 4 after it the 4 have no part, but nobody else reads on past the 12. A cloud
there weighs nothing beside them. Where all of the frames have less than a quarter of one in common, nothing is told from it, and an edge can stay.

The way was chosen on five nights of other fields and three cameras, 12 photos from either side of the flip each: a strip that both lots read was hidden
from one of them, and what each way says there held against the sky made of all photos. In percent of the sky, in the first 128 px past the edge and further out:

| | 12 and 12 photos | 12 and 4 | 4 and 12 |
|---|---|---|---|
| the frames' heights alone, until December 2026 | 1.71, 1.94 | 2.81, 3.20 | 1.48, 1.68 |
| their slopes | 0.14, 0.19 | 0.24, 0.30 | 0.19, 0.28 |
| their slopes and curves | 0.14, 0.21 | 0.21, 0.28 | 0.20, 0.29 |
| set onto the edge alone | 0.25, 0.49 | 0.43, 0.83 | 0.28, 0.53 |
| slopes and curves, then set onto the edge | 0.08, 0.16 | 0.13, 0.21 | 0.12, 0.22 |
| **their slopes, then set onto the edge** | **0.08, 0.15** | **0.13, 0.21** | **0.11, 0.17** |
| the same, of lots mixed at random | 0.06, 0.06 | 0.08, 0.09 | 0.07, 0.06 |

`SkyLevelTests` holds the level against the one of the same drawn photos before their ends were cut off, `StackEdgeTests` a whole drizzle and a stack of demosaiced photos.

**Where something stands before a frame's sky, the frame has no part in that block (`SkyClip`).** A roof, a tree or a thick cloud takes the stars with
the sky. As such a frame comes, the clip drops it for being too dark; levelled it is a sky like the others' without stars, and theirs lose its share of
their light. So the clip's own line is drawn a second time, for a whole block: the median and the median deviation of the frames' skies there with a
pixel's noise about each, at the rejector's own sigmas, and a frame past it is left out of all of the block. Two neighbouring pixels then have the same
frames, so no stripe comes of it. The light that faint stars (under three times one frame's noise) keep behind a roof, in drawn frames:

| dark frames | the clip alone (before #2815) | levelled only | levelled, and left out by the block |
|---|---|---|---|
| 2 of 16 | 0.81 to 0.87 | 0.87 | 0.99 to 1.00 |
| 4 of 20 | 0.80 | 0.76 to 0.77 | 1.01 to 1.03 |
| 3 of 30 | 1.00 | 0.89 | 0.99 to 1.00 |
| 6 of 30 | 1.00 to 1.02 | 0.78 | 0.98 to 1.00 |
| 12 of 60 | 1.00 | 0.79 | 0.99 to 1.00 |

In the short sets that is more than the clip alone left them, because a line fitted through sixteen values follows two of them. A pixel that only such
frames reach, at the photo's edge, keeps them. In a drizzle it holds for the second pass, whose photosites it masks, and a cell left empty by it takes
what the first pass summed. A trail as wide as a block is left out the same way, and a narrower one is the clip's, as before.

**What every frame reaches is stated in the master (`STACKSEC`, `ImageMeta.StackSection`, #2952).** A frame that is left out of a part of the picture
is missing in the coverage plane there, and the plane was where the auto-crop and a model's stretch (`WellCoveredStretch`) read the rim: every frame on
a count plane, 95 percent of full weight on a drizzle's. So such a part was taken for rim wherever it touches the border, and cut away. The Lagoon's flip
side of 2025-05-25 (15 frames, one or two left out of half the picture in red and green) kept 11 percent of itself where its old stack kept 93, and eta
Carinae 2025-01-14 (115 frames) 74 where it had kept 96; twelve other nights stacked again kept what they had within 3 percent. No bound on the plane tells
the two apart: at 85 percent both nights are whole, but older stacks, whose frames are not levelled, would show the steps at their rims again. The
registration knows the rectangle, so `tianwen stack` and the dataset's store write it into the master, and the crop is that rectangle less the holes the
plane shows in it, the rule `_autocrop` is written by. Without the card everything is read as before.

The rectangle is one INSIDE the region the frames share (`CanvasGeometry`'s `ReachedRect`, about the largest such one), not
the box around it (`StatsRect`, which statistics still go by; the dataset's tiles are laid out in `ReachedRect` too, #2980). The two are about the
same while the frames are only dithered. `ReachedRect` is clipped in double, taking a crossing of an upright or level edge from the edge itself, so that an ulp costs it
no row, and without a tolerance: the warp samples
nothing outside a frame, so a pixel a few thousandths short of one is empty. With a frame turned against the others the box is
about the whole reference frame: of 10 frames of 3000x2000 with 3 turned by 10 degrees it held 479,097 pixels that not all 10
reach.

**In a drizzle a reading must not follow the dither**, since the rows do. So a photosite at a block's edge counts by its share of the block, and the block's
sky is a robust PLANE: about one level, a nebula's slope would widen what counts as sky and let the stars in, each as the dither samples it.
On a steep flank a levelled drizzle is nearer to the sky than a plain one, whose cells take their samples from one side of their middle
where the dither is uneven.

**`PixelStripes` reads it, block by block of 256 px, because the stripe turns over.** `measure.py`'s one median over the central square read
that stack's rows at 0.03. `dataset build` prints the reading for every stack and warns at 10 percent of the grain, and `dataset check-training`
fails data cut from such a stack. The worst colour and pattern of each night, in percent of the grain:

| night | camera | frames, kind | stored stack | the same lights again |
|---|---|---|---|---|
| eta Carinae 2025-01-14 | ASI585MC Pro | 115, drizzled | 268.6 (red rows) | 0.9 |
| M42 2022-12-03 | ASI533MC Pro | 31, drizzled | 89.3 (green checkerboard) | 0.6 |
| 12P 2024-06-23 | ASI533MC Pro | 21, demosaiced | 11.1 (blue rows) | 0.6 |
| HIP 80609 2026-04-21 | ASI533MC Pro | 186, drizzled | 67.1 (blue rows) | 0.5 |
| Lagoon 2025-05-25 | ASI585MC Pro | 52, drizzled | 29.2 (red rows) | 0.6 |
| Omega Centauri 2024-02-16 | ASI533MC Pro | 79, drizzled | 24.6 (blue rows) | 0.8 |
| Pleiades 2022-01-04 | iTelescope T68 | 20, demosaiced | 7.7 (red rows) | 0.8 |

The last four were stacked before `SkyClip` was in. M42 is the same to the last bit with it and without, since the shadow over its left side in some
frames is too thin for the clip's line. The levelling takes it out: against a stack of the night's 14 clear lights the stored stack stood up to 2.4 of
the grain too dark there, and the new one stands 0.2 off.

The largest of the nine readings (three colours, rows, columns and checkerboard) of any of these new stacks is 1.5 percent. The stars keep
their light and their width: per night and colour the median star's light is 0.998 to 1.010 of what it was and its width 1.000 to 1.008, and
the grain 0.92 to 1.00. The step at a photo's edge, where only some of the frames reach, goes too: the outermost 32 px of the Pleiades'
stack stood 3 to 8 grains off the photo beside them, and stand 0 to 2 off now.

Pinned by `StackStripeTests`, `PixelStripesTests`, `BlockGridTests` and `StandardErrorPlaneTests`.

**A camera's two greens are brought to one level as a light is calibrated (#2922).** A sensor can hold them at two. A drizzle levels each of the
pattern's four photosites by itself, but a demosaic takes both greens for one colour and carries the step between them into green row by
row. It is the same in every frame, so it stays in the stack while the noise falls. The last step of `Calibrator.Apply` (`GreenBalance`)
reads how far each green stands off the mean of the four beside it diagonally, all of the other kind, so that a sloping sky is no step,
and moves each kind by half of it. It does so only from 0.1 of a pixel's noise on, and a frame below that comes back as it was: on one night of each
colour camera and filter of the archive (17, 2026-12-24) the ASI462MC's greens stood 0.21 to 0.22 apart and every other camera's 0.04 at most. The night it
was found on (Helix 2024-08-18, ASI462MC, demosaiced) had neighbouring rows of green 20 percent of the grain apart in its stack of 186 lights, and 1
percent stacked again; in the stacks of 76 and of 24 lights it was the columns, 8 and 12 percent apart, and is under 1. Red and blue came out as before. The run's
log says how far apart the greens stood and on how many of the lights.
Pinned by `GreenBalanceTests` and `ColourAlignmentStackingTests`.

The old final `flux/weight * (1/sourceMaxValue)` divide is now
the identity in the normalised case (dividing twice would re-introduce the bug in a different form)
and survives only as the fallback for a caller that explicitly disables normalisation.
`TilePipelinedDrizzleStrategy` normalises once at load time (pass 1 and the pass-2 cache-miss reload
path), not per strip, so a cached frame stays byte-identical to `DrizzleStrategy`'s single full-canvas
pass -- pinned by the existing `Stack_TilePipelinedDrizzle_MatchesBayerDrizzleByteForByte` parity test.
It normalises IN PLACE (`Normalizer.ApplyCfaInPlace`), because it owns the calibrated frame and keeps only
the normalised one; the copy was a whole plane of garbage per frame, about 36 MB at 3008 squared.
`DrizzleStrategy` writes no normalised plane at all: a photosite comes onto the stack's level as it is
deposited (`CfaLevel`, `OntoTheLevel`), by the same float operations in the same order, which is what
keeps the two strategies the same to the byte ("Several frames are prepared at once" below).
Reproduced and pinned by `DrizzlePerFrameNormalizationTests` (a flat RGGB set whose dither drifts and
sky level both ramp monotonically with frame index, the same time-correlated shape a real session's
periodic tracking error / progressive dithering plus its sky trend produce, PLUS a small per-colour
ratio drift riding on top -- the second fixture case that fails the single-scalar version and passes
the per-colour one).

---

## 2. Post-processing: `MasterPostProcessor.WriteMasterAsync`

```mermaid
flowchart TD
    In([WriteMasterAsync]) --> Fix[Scale into 0..1 by the observed peak<br/>new planes, one scalar for all channels]
    Fix --> Crop[Pre-compute autocrop<br/>largest rectangle inside the footprint intersection]
    Crop --> Solve[Plate-solve<br/>prefer autocrop input, NaN-ring-free]
    Solve --> FL[Backfill focal length<br/>from solved pixel scale]
    FL --> Files[Write master_slug.fits and master_slug_autocrop.fits<br/>WCS embedded, their maps beside them, all side by side]
    Files --> Enh{--enhance?}

    Enh -->|yes, once the files are written| EnhPath[EnhanceAndWriteAsync<br/>see section 3]
    Enh -->|no, while they are written| RawPng[RenderPreviewAsync<br/>RAW master -> _autocrop.png]

    EnhPath --> Stamp[The files are awaited, then take the white balance's cards]
    RawPng --> Stamp
    Stamp --> Done([return MasterWriteResult<br/>Result, SolvedWcs, Spcc])
```

**The files are written side by side, and beside the preview** (2026-12-30). A master and its autocrop come with up to five maps each, every one a file of its own that is
compressed by one thread, and writing them one after another took longer than the plate solve, the colour calibration and the preview together. They are the same to the byte
(`Write_EveryMapIsTheFileThatWritingItAloneGives`). The preview only reads the picture in memory, so it need not wait for them; the white balance's cards do, for they go into the
finished files. **The master is the run's result, so a preview that fails still leaves it whole on the disk** (`AMasterIsWrittenWholeThoughItsPreviewFails`). An enhance waits for
the files: it takes the memory for itself, and hours on some computers.

**A master's labels are true, and it is written in [0, 1].** Every strategy normalises each frame so a
channel's sky median lands on `NormalizationTarget` (0.5), and nothing divides back afterwards, so a
star sits tens of times above it. Measured on the 10P/Tempel 2 set on 2026-09-17: the tile strategy's
master peaked at 61.7, the per-colour drizzle's at 62.0, with 0.07 to 0.17 percent of pixels above 1.
The strategies labelled those masters `MaxValue = 1` (the first source frame's value, or a hard-coded
1), and step 0 here re-tagged anything else to 1 on the belief the data were "already in [0, 1]", so the
file claimed `DATAMAX = 1` over pixels up to 62 and the viewer, trusting the label, clipped every star
core flat. Three rules now hold:

- **`IntegratedMaster.Labelled` at every strategy's master creation** (and the comet composite): the
  observed peak as `MaxValue` (`Image.ObservedRange`, the vectorised NaN-skipping scan the FITS reader
  uses), and **no `SensorFullScaleAdu`**. The second is not cosmetic: a TianWen-captured light carries its
  MaxADU as `SATURATE`, `UnitScaleDivisor` prefers it over the peak, and without the clear a master of
  such lights is divided by 65535 instead of its peak (measured in the test: a peak of 0.0009 instead of
  1). A normalised master has no sensor saturation level.
- **Step 0 scales by the canonical divisor whenever anything is above 1**, `Image.ScaleFloatValuesToUnitCeiling`,
  into NEW planes: one scalar for every channel, so colour and the sky-to-star ratio survive, and never in
  place, because the pipeline still holds the integration and builds the comet composite from it
  afterwards. It is deliberately NOT `ScaleFloatValuesToUnit`, which is the same division behind a different
  question, "are these samples ADU?", and so leaves a peak up to 2.0 alone (`Image.UnitScaleTolerance`,
  flat-division overshoot). A starless or nebula-only layer normalised to a sky of 0.5 can peak at 1.5; the
  first version of this step asked the tolerant question and wrote it with `DATAMAX = 1.5`. Pinned by
  `MasterUnitScaleTests`, which asserts the ratios alongside the ceiling (a per-channel divide would also
  "fit in [0, 1]" and change every star's colour) and has a 1.5 case.
- **Pedestal and black point are the integration's.** The normaliser maps each frame's pedestal to zero,
  so the strategy tells the labeller whether its frames went through it (`normalised`) and a normalised
  master states pedestal 0 and `MinValue` 0. Five strategies had copied the first frame's pedestal, which
  the writer put in `PEDESTAL` and the display subtracts; both drizzle strategies had hard-coded 0 with
  normalisation OFF, where the frames' pedestal divided by their full scale is still in the data.
  **`MinValue` stays the stated zero, never the observed minimum**: it is the black point the display
  takes its pedestal from (`GetPedestralMedianAndMADScaledToUnit`), and the 10P/Tempel 2 drizzle master's
  darkest finite pixel is 69 percent of its sky median (0.00488 against 0.00712), so labelling it would
  lift the zero most of the way to the sky off one pixel. The comet composite did exactly that until
  `IntegratedMaster.Composite` gave it its layer's zero. Pinned for every strategy, drizzle both ways, by
  `IntegratedMasterLabelTests`.

**Output contract by data type (do not regress):**

| Tier | Files | Cropped? | Notes |
|------|-------|:--------:|-------|
| Linear (canonical) | `master_<slug>.fits` + `master_<slug>_autocrop.fits` | both | only place uncropped raster exists; `--output-format exr` mirrors both |
| Enhanced linear | `master_<slug>_sharpened.fits` + `_sharpened_autocrop.fits` | both | `--enhance`; raw masters never overwritten |
| Display PNG | `master_<slug>_autocrop.png` | **always** | bare `_<slug>.png` only when coverage is full (no autocrop) |
| Split plates | `master_<slug>_stars.tif` + `_starless.tif` | always | `--split-plates`; sRGB-ICC float, Screen-blend stars over starless |

The PNG is a display artifact, so the pipeline (NOT the CLI) renders **only the
autocrop** -- the autocrop region is NaN-ring-free, so WB / bg-neut can never be
poisoned by partial-coverage edges. The CLI renders nothing; it sets
`StackingOptions.RenderPreviewPng`, writes EXR from the emitted FITS, and prints
the SPCC summary from `GroupResult.Spcc`.

**Ultra HDR (gain-map JPEG) display output.** Alongside the cICP-PQ PNG, the pipeline emits a
gain-map (Ultra HDR / hdrgm 1.0) JPEG -- a broadly-supported HDR delivery format (Android / Chrome /
Adobe). It rides the same stretched display raster this section renders (never the linear FITS/EXR
masters or split-plate TIFFs, same rule as `MaskedBoost`). Where it *differs* from the cICP-PQ PNG is
the point: the PQ path is a uniform re-map of the already-clamped SDR raster, whereas the gain map does
**per-pixel highlight recovery**. `Image.RenderHdrLinearRgb` renders a display-referred *linear*
rendition (1.0 = SDR white) from the PRE-MTF signal -- `rescaled = (norm - shadows) * rescale`, the
value the midtones transfer function (which clamps its input to `[0,1]`) flattens to a white plate in
SDR. So a bright core the stretch over-blew keeps its structure + gradient on HDR viewers, while the
faint field matches SDR exactly (the gain is gated on the clip -- `rescaled > 1` -- so it is 0 below it,
NOT read off the MTF-vs-sRGB-EOTF shadow-lift difference). One luminance gain per pixel preserves the
SDR base's hue (a gray gain map recovers luminance/structure, not saturation). Chain:
`MasterPreviewRenderer.RenderAsync(ultraHdrPath:)` builds the SDR-8 base + HDR-linear pair ->
`JpegGainMap.Compute` fits the map (auto-fitting `HdrCapacityMax` to the recovered headroom) ->
`JpegEncoder.Encode` encodes both renditions -> `JpegGainMap.Assemble` splices GContainer XMP + MPF.
Selected via the `MasterRenderOutputs` `[Flags]` enum (`stack --output-format uhdr`, `--hdr-peak-nits`)
or `ImageOutputFormat.UltraHdr` (`image render/sharpen --output-format uhdr`, `--png-pq-peak-nits`);
headroom = peak nits / 203-nit BT.2408 SDR reference white, cores rolled off smoothly toward the cap.
Backlog: [`../todo/imaging.md`](../todo/imaging.md) (RGB gain map for saturation recovery; read-side
reconstruction).

---

### What comes after the last photo is little work (2026-12-31)

Of the 72 s that 243 photos of 9 megapixels took on a desktop with a graphics card, 7 s went by after the last one was added up, most of
it on one thread while the others stood still. Before and after, on one laptop, for a master of 3058 x 3083 in three colours (113 MB):

| Step | Before | Now | What it is now |
|---|---|---|---|
| The balance's four cards, a file | 4.2 to 4.9 s | 0.4 to 5 ms | written where the header stands (`FitsHeaderEditor.StampOwnAsync`) |
| The preview's PNG | 2.5 s, 63 MB | 0.5 s, 55 MB | in eight pieces, without the alpha plane that said nothing (`DisplayRasterExport.Png16Options`) |
| A map of 57 MB, gzipped | 1.6 s | 0.28 s | in pieces of 1 MB, eight at once (`GzipInPieces`) |
| The balance's stars found in the catalogue (3,716) | 860 ms | 96 ms | each star of the catalogue looked up once (`NeighboursOf`) |
| A photo's digest for the manifest | a second read of every photo | 4 ms a photo | taken as the photo is measured, while its file is still in memory |

- **A file of the run's own is stamped in place, any other never.** `FitsHeaderEditor` amends the archive's photos, so it writes a new file,
  compares every byte of the data with the old one and only then puts it in the old one's place. It did so for each of the balance's four
  cards, in the master and again in its autocrop, on files that this very run had written. `StampOwnAsync` puts all cards in at once, over the
  old header where that keeps its length, and goes the careful way where it does not. It is for a file that nobody else has seen yet: a computer that stops in the middle of
  it leaves a header half written.
- **A gzip in pieces is one ordinary gzip file** (one member, one deflate stream): each piece is flushed to a whole byte without the mark that
  ends the data. GNU gzip and Python's read it whole, as does a reader that stops after the first member. The data is cut by its place alone, so
  the file is the same whatever the number of threads, and it is a hundred-thousandth larger.
- **The manifest names each photo by the digest of its data.** They were taken when all else was done, and by then a slow disk had to give every
  photo once more. A photo whose file could not be read at that moment is read at the end as before (`OnceTheLightsAreCombined_NothingReadsThemAgain`
  takes the photos away after the combining).

At the other end, `CelestialObjectDB.InitDBAsync` loads on the thread pool. The catalogue's files are embedded, so nothing that its load awaits
has to be waited for, and an async method like that runs to its end on the thread that calls it: a stack that meant to load the catalogue beside
the scan stood still for a third of a second, and so would a window (`StartingTheLoadDoesNotHoldUpWhoeverStartsIt`).

---

## 3. Enhance + render: `EnhanceAndWriteAsync`

This is where the order is enforced: **one** SPCC white balance solved on the LINEAR
master with the stars in (a broadband fit multiplied into the pixels as the program's
first step), then the deblur, the gradient correction, star removal and denoise, then a
**per-plate stretch**. Why that order, and why it is measured rather than PixInsight's:
"The rules in full", under "A broadband SPCC fit goes INTO the pixels before the enhance".

```mermaid
flowchart TD
    In([EnhanceAndWriteAsync]) --> GC[ManagedHeap.GiveBack<br/>the integration heap goes back to the system<br/>avoid GPU TDR on iGPU]
    GC --> Wb["ONE white balance on the LINEAR master<br/>(SolveWhiteBalanceAsync, or the inherited triple)<br/>a broadband SPCC fit -> WhiteBalanceStep heads the program<br/>anything else stays a display multiplier"]
    Wb --> Steps{"SharpenPipeline.CanonicalProgram:<br/>which roles SERVE this master?"}

    Steps -->|BlurX + a star remover| Blur["BlurX-first program:<br/>Deblur (whole frame, auto-PSF)<br/>-> GradientCorrection<br/>-> RemoveStars (the split)<br/>-> DenoiseStarless<br/>-> ScnrStars<br/>-> Recombine"]
    Steps -->|a star remover, no BlurX| Split["Split program:<br/>GradientCorrection<br/>-> RemoveStars (the split)<br/>-> SharpenStars, DeconvolveStarless<br/>(each only where one serves)<br/>-> DenoiseStarless<br/>-> Recombine"]
    Steps -->|no star remover| Whole["Whole-frame program:<br/>Deblur (only where BlurX serves)<br/>-> GradientCorrection<br/>-> DenoiseFrame<br/>no plates"]

    Blur --> Final[Final = recombined enhanced master<br/>+ kept stars / starless lineage]
    Split --> Final
    Whole --> Final
    Final --> WriteSharp[Write _sharpened.fits<br/>+ _sharpened_autocrop.fits]
    WriteSharp --> OneSolve["ONE RenderAsync on the ENHANCED master:<br/>the linear solve's balance (identity where it is in the pixels)<br/>+ renders the preview PNG"]
    OneSolve --> Plates{--split-plates?}
    Plates -->|yes| Tiff["Per-plate TIFF:<br/>stars  = self-stretch + shared WB<br/>starless = self-stretch + shared WB"]
    Plates -->|no| Ret([return SpccDiagnostics])
    Tiff --> Ret
```

`--split-plates` is a **single AI pass**: `KeepIntermediates =
StarsAndStarlessLineage` keeps the stars-only + denoised-starless plates from the
SAME `ProcessAsync`. No second enhance runs. Without a star remover the program is
whole-frame and has no lineage to keep, so the plates are skipped with a warning naming
why, and the enhanced master is still written.

### The memory of an enhance (2026-12-31)

RC-Astro is a program of its own and takes about five times the picture for itself, out of what this one leaves. A mosaic of 77 megapixels in three colours, 0.93 GB as numbers, was too much for a computer
with 64 GB: twice, once at the end of its stack and once by `tianwen image sharpen`, OpenCV inside of StarXTerminator was refused the 0.93 and 1.86 GB that it asked for. A third run got through, and was watched:
TianWen held 20 GB when the star remover was called and 31 before the denoiser, 22 and 33 such pictures, of which 6 to 9 were in use by the count below; 0.3 GB were left for all other programs. And when the
stacker began to enhance, 15.9 GB were still in use: by their size the stacks of the mosaic's 20 parts make 9.4 of them, the mosaic with its maps 3.4, and a second copy of its master and errors, on the scale
that they were combined on, 1.9.

- **What is no longer used is given back before another program starts** (`ManagedHeap`). .NET keeps the room of what it collected for the program's own next pictures, after a forced collection too; only
  `GCCollectionMode.Aggressive` hands it to the system. A test that lets go of a picture of 128 MB holds 139 MB before, 139 after a forced collection and 10 after this one
  (`WhatIsNoLongerUsedGoesBackToTheSystem`). `RcAstroCli` asks for it where at least 2 GB were made since the last time (`GiveBackForAnother`): a program that is started once for every light does not stand
  still for each.
- **How much is free is known from the last collection**: `MemoryBudget` reads what that found when it began. So a small one follows the large one, or the next question, such as whether a mosaic's panels fit,
  is answered with the memory that has just been given back still taken.
- **A step of `SharpenPipeline` is a method of its own, and is begun from outside of the last one's end.** A local that lives across an `await` is a field of its method and stays until that returns, whatever was
  released. And what waits for a step runs on inside of that step's end, on the same stack, where all that the step read still counts as used. Hence the local function and the `Task.Yield` after it
  (`AStepLetsGoOfThePicturesThatItRead`).
- **The panels go before the mosaic is written** (`JoinedAsync`), **and a layer is brought to the scale it is written in before it is handed on** (`MasterPostProcessor.OnUnitScale`), or it lies in memory twice
  (`TheStacksAreLetGoBeforeTheirPictureIsEnhanced`, a mosaic's and an ordinary one's).

Counted with stand-ins for the programs, in pictures of the size of the one that is enhanced:

| When this is called | In use, before | In use, now | Held, before | Held, now |
|---|---|---|---|---|
| the deblur | 3.3 | 3.3 | 6.0 | 3.9 |
| the gradient correction | 3.3 | 3.3 | 8.0 | 3.9 |
| the star remover | 6.3 | 4.3 | 13.1 | 4.9 |
| the denoiser | 7.7 | 5.3 | 16.5 | 5.9 |
| the denoiser, a second time | 8.8 | 6.4 | 16.6 | 7.0 |

What was held before is a laptop's with 16 GB, where .NET collects early. The computer with 64 GB held 22 pictures at the star remover and 33 at the denoiser. On the laptop giving
back took 8 to 41 ms a time, with pictures of 48 MB.

**A run whose enhance failed says so last, and fails.** The master is written before the enhance and is whole, so the stack goes on; until now only the log said that something was missing.
`GroupResult.NotEnhanced` names every such master and the reason, for a comet's run writes and enhances three, and `tianwen stack` ends with them, with the command that enhances each by itself, and with exit code 1.
That the computer had too little memory is said in plain words before what the library said (`RcAstroCli.FailureOf`). A preview that cannot be written once the enhanced master is on the disk is no failed enhance.

---

## 4. The render model: WB once, per-plate self-stretch

This is the load-bearing colour decision:

```
SPCC / WB  ONCE on the linear master (stars in)  ->  enhance (deblur, gradient, star removal, denoise)  ->  per-plate STRETCH
```

```mermaid
flowchart LR
    Enh[Linear master<br/>stars in] --> SPCC[SPCC solve ONCE<br/>-> shared WB triple R,G,B]
    SPCC --> P[Preview PNG]
    SPCC --> S[Stars plate]
    SPCC --> SL[Starless plate]
    P -. self-stretch:<br/>own bg-neut + own MTF .-> Pout[(neutral preview)]
    S -. self-stretch:<br/>own bg-neut + own MTF .-> Sout[(stars, calibrated colour)]
    SL -. self-stretch:<br/>own bg-neut + own MTF .-> SLout[(neutral starless)]
```

**Only the white balance is shared.** Each output (preview, stars, starless)
computes its **own** background-neutralisation + shadow/MTF from its own pixels.
Sharing the master's *full* stretch uniforms instead would graft the master's
bg-neut onto a plate whose background differs -> double-correction -> a colour cast
(this was the original `--split-plates` regression). Sharing only the WB keeps the
star colours on the SPCC calibration while every plate's background lands neutral.

| Quantity | Source | Shared? |
|----------|--------|:-------:|
| White balance (SPCC) | linear master, stars in | **yes** (one solve) |
| Background neutralisation | each plate's own pixels | no (per-plate) |
| Shadow / midtones / rescale (MTF) | each plate's own pixels | no (per-plate) |

---

## 5. The unified solve: `ComputeStretchUniformsAsync`

Single source of the bg-neut + stretch math, used by both the PNG render
(`RenderAsync`) and the split-plate TIFF (`RenderStretchedPlateTiffAsync`).

```mermaid
flowchart TD
    In([ComputeStretchUniformsAsync<br/>renderImage, statsImage, wbOverride]) --> Zero[WithZeroPedestal statsImage<br/>MinValue -> 0, share arrays]
    Zero --> Bg[ScanBackgroundRegion<br/>per-channel background median]
    Bg --> Applied{balance already in<br/>the pixels? WBAPPLD}
    Applied -->|yes| Identity[identity WB<br/>a supplied triple ignored]
    Applied -->|no| Wb{wbOverride supplied?}
    Wb -->|yes shared WB| UseShared[use shared SPCC triple<br/>skip solve]
    Wb -->|no| SolveWb[FindStars -> SPCC<br/>-> sky-bg fallback -> identity]
    Identity --> Bn[MinPivot bg-neut, post-WB:<br/>bn_X = K/wb_X - 1 / bg_X - 1]
    UseShared --> Bn
    SolveWb --> Bn
    Bn --> Uni[Per-channel stretch uniforms<br/>StretchSolver.ComputeStretchUniforms<br/>+ BackgroundNeutralization]
    Uni --> Out([Uniforms, Spcc, Wb])
```

### Which square is sky, and why a balance in the pixels is checked first

**The background square is the darkest COVERED one, however dim** (`Image.FindBackgroundRegion`, the
viewer's document and the gallery's 1:1 patch included). It used to need a mean luma above an absolute
0.001, standing in for "not the canvas ring", which rejected real sky wherever the sky sits below a
thousandth of the frame's scale. A 3 nm L-Ultimate master of eta Car (ASI533MC, 2026-02-20) kept an
outlier of 463k ADU at its canvas edge, so its sky sat at 1.5e-4; the scan landed in the Ha, MinPivot
subtracted the nebula as if it were sky, red went below zero and rendered as one flat value over the
frame (159 at every percentile, against 51 / 50 / 52 once the scan found the sky). A square holding a
NaN or an exact zero is the ring and never sky; only when no square is covered does the darkest
positive one answer, as before. `CoveredSquareIsSkyTests`.

**A frame whose balance is in its pixels ignores a supplied triple.** The override used to be taken
before the frame's own `WBAPPLD` was read, so `image render --white-balance` on an enhanced master
applied the balance twice (R x 1.65^2, B x 2.0^2 on Omega Centauri: a magenta cluster over a sky the
neutralisation kept grey). `MasterPostProcessor` already passed none there; now no caller can.
`SpccBeforeEnhanceTests.ASuppliedBalanceDoesNotStackOnOneAlreadyInThePixels`.

### Why `WithZeroPedestal` (the parity-restoring fix)

The stretch derives per-channel shadows from the **pedestal-subtracted** median
(`GetPedestralMedianAndMADScaledToUnit` subtracts `MinValue/MaxValue`). Raw stacked
masters happen to have `MinValue ~ 0`, so the subtraction is a no-op -- which is the
*only* reason the historical raw-master render path was colour-neutral.

An **enhanced** master is different: GraXpert background-extraction flattens the
floor to roughly half-scale (`MinValue ~ 0.16-0.41`). Subtracting that floor leaves
the faint per-channel medians as tiny near-zero residues, where small absolute
differences explode:

- 120s: `R - ped = 0.012` vs `G - ped = 0.002` -> 6x -> **green crushed** (magenta cast)
- drizzle: `median 0.012 - pedestal 0.164` -> **negative** -> the whole frame renders **black**

The auto-stretch's own shadow clipping (`median - k * MAD`) already finds the black
point, so the floor is just a uniform DC offset best left in place. `WithZeroPedestal`
rewraps the stats image with `MinValue = 0` (a cheap by-reference array share, no
pixel copy), so the enhanced master behaves exactly like the proven raw path. The
render images are stretched with the resulting `Pedestal = 0` uniform, so render +
stats stay in one coordinate space.

---

## 6. Per-pixel CPU stretch order (`StretchChannelCpu`)

The CPU loop mirrors the GLSL shader (`feedback_cpu_gpu_stretch_mirror`). For each
channel, with `Pedestal = 0` from the zero-pedestal stats:

```mermaid
flowchart LR
    raw[raw pixel] --> n1["norm = raw * NormFactor - Pedestal"]
    n1 --> n2["bg-neut: norm = norm*bn + (1-bn)"]
    n2 --> n3["WB: norm = max(norm * wb, 0)"]
    n3 --> n4["shadow+rescale: (norm - sh) * re"]
    n4 --> n5["MTF(midtones, .)"]
    n5 --> n6["* NormalizeScale"]
    n6 --> n7["gamut clamp: /max if max gt 1"]
    n7 --> out[16-bit channel]
```

Order: normalize -> **bg-neut -> WB** -> shadow/rescale -> MTF -> normalize-scale ->
gamut clamp. bg-neut runs *before* WB; the MinPivot bn gains are solved in post-WB
space so the post-shader background is neutral across channels by construction.

---

## 7. Parity verification (`temp/stack/output` reference)

Measured per-channel percentiles, background ratio at the 5th percentile of
luminance (`1.000` = neutral):

| Output | New (`output_split`) | Old reference (`output`) |
|--------|----------------------|--------------------------|
| 120s preview PNG | R/G=1.00, B/G=1.00 @ median 0.098 | R/G=1.00, B/G=1.00 @ median 0.098 |
| 120s starless plate bg | R/G=1.025, B/G=0.999 | R/G=1.20, B/G=0.94 (old `DualStretchPlates` cast) |
| 120s stars plate bg | R/G=1.00, B/G=1.00 | n/a (old path) |

The PNG is at parity; the split plates are *more* neutral than the old
`DualStretchPlates` output (which carried the R/G=1.20 background cast the unified
render was built to remove).

---

## 8. Dedup notes

The unification collapsed several near-duplicate code paths into single sources:

- `DualStretchPlates` (deleted) -- the self-contained plate stretch that lacked the
  PNG's WB + bg-neut. Replaced by the shared `MasterPreviewRenderer` path.
- The CLI-side PNG render + autocrop-fallback logic (deleted) -- moved into
  `MasterPostProcessor` so PNG + plates share one solve.
- `ComputeStretchUniformsAsync` is the single producer of bg-neut + stretch
  uniforms for both the PNG and the plates.
- `StretchSolver` is the single producer of the stretch-uniform math the viewer
  (`AstroImageDocument`), the CPU stretch, and the GLSL shader all agree on.

---

## 9. Two opt-in display stages, and the rule both obey

Both are **render** stages that touch the display raster only. The linear FITS / EXR masters and the
`--split-plates` TIFFs are never touched (the plates stay edit-ready for the user's own finishing),
and identity options collapse to null so the untouched render path stays byte-identical.

### Masked finishing boost

`Image.MaskedBoost` (`Image.Masks.cs`) composes the mask primitives (`LuminanceRangeMask` ->
`Saturate` / `ContrastBoost` -> `BlendThroughMask`) into the Affinity "masked contrast boost +
saturation" finishing macro; the basic mask support (`Invert`, `Binarize`, `GaussianBlur` =
feathering, scalar `Multiply` for partial-strength masks) lives alongside it. `stack --saturation X
--contrast-boost Y` (and the same flags on `image render`, for iterating against an existing master
without re-stacking) bake it into the rendered preview PNG ONLY, applied to the STRETCHED rgba16
buffer between `RenderStretchedRgba16` and the PNG/PQ encode
(`MasterPreviewRenderer.ApplyMaskedBoost`).

**Never apply the mask primitives to a LINEAR master.** The luminance mask degenerates to ~0
everywhere (background at ~0, star cores rolled off, nebulosity a few percent of peak), which is
exactly why this is a render stage and not a `SharpenStep`. Pinned by `ImageMaskTests` +
`MasterPreviewMaskedBoostTests`.

### Ultra HDR: the two load-bearing invariants

Section 2 above describes the format and the chain. The two things not to regress:

1. **The recovery gain is gated on the clip** (`maxRescaled > 1`) and is exactly 1 below it. Do NOT
   derive it from `Rec709(rescaled)/Rec709(base_lin)` across the whole frame: the MTF's shadow-lift
   versus the sRGB EOTF makes `rescaled > base_lin` in the faint field too, which would push the
   background into HDR. That is the bug the `RenderHdrLinearRgb` background test caught.
2. **ONE luminance gain multiplies all three channels**, preserving the SDR base's hue. A gray gain
   map recovers luminance/**structure, not saturation**; per-channel re-saturation needs an RGB gain
   map, which is deferred.

Cores roll off smoothly toward the cap via `RollOffHeadroom`. It can only recover headroom the master
actually holds -- a sensor-saturated core stays flat. Pinned by `MasterPreviewUltraHdrTests`.

### The one stretched-TIFF writer

`Image.WriteStretchedTiffAsync` (verbatim [0,1] floats -- no `1/MaxValue` rescale -- plus
`IccProfiles.SRgbV4`) is shared by `stack --split-plates` and `image sharpen`. Do not add a second
one; the float-TIFF on-disk convention it implements is in `CLAUDE.md` under "Float TIFF Convention".

## 10. Captured intermediates: `SessionConfiguration.SaveIntermediates`

Moved here verbatim from `CLAUDE.md` on 2026-09-12.

**A CAPTURED frame that is not a light says so in `IMAGETYP`, and never relies on the skip above.**
`SessionConfiguration.SaveIntermediates` (default OFF, one switch, `Session.IO.cs`'s
`WriteIntermediateFrameToFitsFileAsync` the one write path) keeps the frames a session takes to
*measure* something and would otherwise release unseen, under
`<output>/Intermediates/<date>/<filter>/<frame type>/[group/]`:

- **`FrameType.Focus`** -- every auto-focus V-curve rung plus the verification exposure, grouped one
  folder per run (`ota<n>_<runStart>/`, a directory rather than a filename convention because our
  timestamp format contains underscores). This is a real defocus ladder for the deconvolver corpus;
  [docs/plans/ai-denoise-deconv.md](docs/plans/ai-denoise-deconv.md) 2.1b carries the measurements
  that say why the archive could not supply one.
- **`FrameType.Scout`** -- the FOV-obstruction probe and nudge-test frames, kept whatever the star
  count (a zero-star scout is the interesting one), which is what answers "why did it think the field
  was blocked?" the morning after.

**Each kind gets its OWN frame type rather than one `Intermediate`,** because path is cosmetic here as
everywhere and headers are truth: collapse them and the only way to tell an AF rung from a scout is
the folder. Exclusion from stacking is by frame type -- the scan and the dataset builder both select
`Light`, so these drop out by the same mechanism that excludes darks, NOT by the provenance heuristic
(authorship) or the folder. A scout is the one that most needs this: it is in focus and points where
the lights point, differing only in exposure, so nothing about the pixels would stop a scan ingesting
it. **Never widen a consumer's filter to admit `Focus` or `Scout`.**

Deliberately NOT covered, so the switch can never fill a disk: condition-recovery test exposures
(unbounded while cloud lasts), the rough-focus sweep, plate-solve frames and flat-metering frames.
Each is one `WriteIntermediateFrameToFitsFileAsync` call away if it earns its keep.

## Colour alignment: red and blue are placed on green per frame (#1993)

**Why.** Registration finds ONE transform per frame, on its stars, and used to move all three colour planes by it. The
atmosphere does not: it disperses each star into a short spectrum along the vertical, so a colour frame's red and blue sit on
opposite sides of green by an amount that changes with altitude through the night. In the master that is a red/blue split on
every star, and once stretched a blue cap over a red one on a bright, steep feature.

**What was measured** (M83, 2025-03-07, QHY294PROC 11M mode, Quattro 8", 1.58"/px, site -37.9; per sub, on the RAW mosaic,
median over 60 to 170 stars): red against green moved from (+0.282, +0.149) px at altitude 34 degrees to (+0.140, +0.055) px
at 53, blue against green from (-0.151, -0.081) to (-0.064, -0.012), so red to blue went from 0.49 px to 0.22 px. The split
roughly halves as the target climbs, as tan(zenith distance) does: it is in the light, not in the Bayer handling. The masters
carried it (Bayer drizzle R-G +0.107, +0.223 and B-G -0.069, -0.152; AHD about half of that, because a demosaic pulls red and
blue toward green).

**And a lens draws each colour at a size of its own (#2916).** Its focal length is another for every colour, so the further a star stands from the
middle, the further apart its colours lie. With a 24 mm lens behind a dual-band filter red is 0.122 % larger than green: 2.7 px in the corners of a
3,859 px wide photo, where one shift a frame left every star a red tail. The newest colour stack of each of 21 pairs of lens and camera
(2026-12-24, up to 4,000 lone stars each): 24 and 25 mm 1.5 to 2.7 px at the corner in red, 270 mm behind a 3 nm dual-band filter 0.9, 35 mm 0.6 to
0.7, 180 mm behind such a filter 0.5, the other 14 under 0.35; blue 0.6 px on the 25 mm. A term of the third order took nothing more away on
the 24 mm photo. So a colour is placed by its shift and made as small as green about the frame's middle (`ChannelShifts.Larger`).

**The one primitive.** `Image.ChannelOffsets(stars, reference: green)` (`TianWen.Lib.Imaging`,
`Image.ChannelOffsets.cs`) is the ONLY place a colour's offset is measured: how far each colour's light lies from the
reference over the frame's stars, with the star count and what one star alone is off by, on a raw Bayer mosaic (each colour on its own
photosites at their TRUE positions, the cell position taken out) and on a debayered image alike. A frame with too few usable
stars reads nothing (`ChannelOffsetsResult.IsMeasured` false, NaN, never zero). The stacker, `tianwen image channel-offsets`
and any later reader (the viewer, the session) ask it and never re-derive it.

**A colour is read off all the stars together, never star by star (`ColourSums`, #2916).** Red and blue have a photosite every second pixel. A star
1.5 px wide, as a short lens draws it, lights one or two of them, and its own centroid is its nearest photosite: half a pixel of scatter a star.
That alone would even out. But a star counted only when red and blue both read within a pixel of green, so a red that lies to one side chose the
stars by their place in the cell, and with them blue. On drawn stars 1.5 px wide with blue exactly on green, 8 to 14 % of them passed and said blue
lay 0.3 px off; on the 24 mm night of 2025-01-14 a frame read red at (+0.17, +0.31) px and blue at (-0.06, -0.21) where its finished stack has them
at (+0.33, +0.09) and (0, 0), so the alignment put blue 0.2 px OFF its place. Stars wide enough to be read one by one leaned too where the lens
draws red larger, since the ones near the edge lay over the pixel. Now each star's light under a round weight and its first moment about where the
law puts it are added over the stars and divided once, at the end: what the photosites miss of one star they have too much of in another. The
weight follows the colour's own width (1.2 times it, 2 to 4 px), and no star is left out for what its red or blue says. On the drawn stars that
reads both colours to about 0.02 px (rms) over 300 of them. The limits are asked of the law that settles, not of a step on the way to it
(a first step can overshoot): the shift at the frame's middle (`MaxOffsetPx`) and the share (`MaxLarger`), since in pixels a share grows with the frame. The reference is still read star by star: green has a photosite in every row and column.
Then it is read once more through each colour's own window, and those two readings are compared. A lens draws a corner star lopsided, so its middle
lies elsewhere for every width of the window, and against green's own, narrower centroid both colours read 0.007 % smaller than they are (HD 71216, the
Lagoon): the aligned stack had red 0.13 px and blue 0.17 px off in its corners, where they had lain right. Through one window the frames of five nights
agree with their stacks made without an alignment to 0.03 px in the corners.
At the frame's middle it puts both colours within 0.06 px of where those stacks have them (Orion, Tarantula, Pleiades, HD 71216, the Lagoon); the old
reading was up to 0.06 px off there too, since their stars are wider.

**Where it applies.** The measure pass reads each colour frame's offsets once, on the CALIBRATED MOSAIC with the stars its
detection just found (no second detection pass), as `ChannelShifts` in the frame's own source pixels, taken out BEFORE the
registration transform (dispersion belongs to the optics and the frame's axes, not the sky). Then:

- **How much larger a colour is, is the run's** (`ColourMagnification.OfRun`): the middle one of the frames' own readings, since it belongs to the
  lens and the filter and one frame's few stars say it badly. A frame with too few stars for a reading has it too. It is taken out where it stands three
  times over its error and moves a colour by 0.05 px in the corner; else the frames are placed by their shifts alone, as before.
- **Debayered paths** (in-RAM warp producer, `TilePipelined`): each colour plane is warped by `ChannelShifts.Compose`, its own
  translation and its size, then the frame's transform: one resampling, as before. These planes come out of a demosaic that pulled red and blue toward green, so the
  strategies remove the offsets the demosaic LEFT (a second reading, taken on the same demosaic the
  stack uses), not the mosaic's full shift, which would overshoot (AHD keeps about 80 % of red's and 50 % of blue's).
  **Where the colours lie pixels apart a demosaic cannot be put right afterwards:** it has given a small star's red a false core on green, beside its
  own light further out. The second reading follows the core, so at the edge of the 24 mm photo red stays 1.3 px out (1.9 before); moved by all of
  its light the false core would stand as a red dot on the star's other side. A drizzle has no such core.
- **Bayer drizzle** (`BayerDrizzle`, `TilePipelinedDrizzle`): each photosite colour is deposited where `ChannelShifts.OnCanvas` puts it,
  beside where the transform alone would, with the mosaic's reading, so drizzle and the debayered paths agree.
- A frame with too few stars aligns with zero offsets and is counted in the run's one `colour alignment:` log line (median and
  longest red and blue offsets); `--no-colour-align` (`StackingOptions.AlignColours`) switches the whole step off.

**No light is demosaiced whole to be measured.** Its stars are found on the mosaic (`FrameRegistration.FindStarsAsync`), and the second reading
demosaics only the ground of the stars it looks at, 600 at the most (`Image.DemosaicedChannelOffsetsAsync`). Round each star a square of 64 pixels is
cut out of the mosaic and demosaiced by itself, and its inner part laid where it stands in the frame. That gives the whole frame's reading to the bit,
by every demosaic with three planes and in every Bayer phase (`DemosaicedChannelOffsetsTests`): a demosaic looks a few pixels round a photosite, AHD five,
and the one thing it asks of the whole frame, its two gains, each part is handed. The whole frame is still demosaiced where the parts would be no less
work (many stars on a small sensor), and where a colour lies more than 7 px off its star, further than a part reaches. Before, every light was
demosaiced whole twice, by VNG ahead of its star finding and by AHD for this reading, and both pictures were thrown away. The first was a leftover: a
demosaic could once rescale the frame it was given, so its place before the star finding mattered; it leaves its input alone now. On 40 real lights of 9 megapixels the
whole run now takes a fifth less processor time, on 80 drizzled ones a quarter less (2026-12-28), and every pixel of the masters and every value of the
manifests came out the same. A grading
run (`--grade-only`) reads no colours at all, since it places no frame.

**A drizzle does without the second reading** (2026-12-29). It demosaics nothing, so it has no use for what a demosaic leaves of the offsets, and
reading that was a fifth of the measure pass: 69 of 330 s on 243 lights of 9 megapixels. But which way a stack goes is picked once its lights are
registered. So the selector is asked before the pass as well, with what is known by then (every light of the group, a canvas of one frame's size, frames that
feed every cell until they are seen not to), and where it says a drizzle, or one is forced (and drizzle is not opted out), the reading waits for the real pick. A layer that is demosaiced after
all, because its frames hardly moved for example, has it taken then: the same reading on the same lights, calibrated the same way, so the master is the
same to the bit whenever it was read (`ANightThatStandsStillIsDemosaicedWithTheReadingThatWaitedForThePick`). That costs such a night a second load of every
light. A comet run does not wait unless a drizzle is forced, since one of its layers is demosaiced as a rule.

**Several lights are measured at the same time** (2026-12-30). One light by itself keeps only a part of the processor busy: most of its steps run on one
thread, and only its star detection, its votes on bad pixels and the reading of what a demosaic leaves of its colours' offsets spread out. So everything a
light says by itself is read by one routine that looks at no other light and writes nothing another one reads (`StackingPipeline.MeasureLightAsync`, whose
answer, a `LightReading`, keeps no picture). `SideBySide.SelectAsync` runs several of them at once and hands their answers on in the lights' own order, and a plain loop adds them
up. So no master and no manifest depends on which light was done first (`HowManyLightsAreMeasuredAtOnceChangesNothing`). Bad pixels are counted in two
halves for it: what one light votes (`BadPixelAccumulator.VotesOf`, the work) and the count (`Add`, in the lights' order). The reading that waited for the pick
of a strategy is taken the same way. **What is added to the pass goes into `MeasureLightAsync` where it is about one light, and into the loop where it is about
the run, never into both.**

How many at once (`LightsAtOnce`): one for each thread of the computer, and no more than fit into half of its free memory, since each one under way holds
its picture several times over. The log says the number.
At most four files are read at the same time, whoever asks (`FrameInfo.FileReads`: `LoadFullAsync` takes a place, and what reads a light's file by itself does so through `ReadInAPlaceAsync`), since a spinning disk or a network share gets slower with more; the computing goes on with as many lights as before.

**Each light keeps to its part of the threads** (2027-01-02, `SideBySide.ThreadsForEach`): one each where there are as many lights as threads, a few each where the memory holds fewer lights, and all of them
for up to four lights. Until then there were never more than four lights at once, and a loop inside the work on any of them went over all threads. So the lights waited for one another at the end of each loop, and
the processor went from picture to picture, each time with other pixels to bring from memory. More than half of the threads stood still, and more lights at once did not help: 6, 8 and 12 took as long as four
(17.4, 16.8 and 17.6 s against 17.5 and 16.2 for 80 lights), and 12 cost nearly half as much processor again. Lights of 9 megapixels, a small program that takes the steps of either pass, a processor with 8 cores
of two threads each and nothing else running on it:

| | At once | Threads for each | Lights a second | Threads busy | Most memory in use |
|---|---|---|---|---|---|
| Measured | 4 | all 16 | 9.0 | 6.7 | 0.9 GB |
| Measured | 16 | one | 15.8 | 12.3 | 3.4 GB |
| Made ready for the drizzle | 4 | all 16 | 16.2 | 6.1 | 0.4 GB |
| Made ready for the drizzle | 16 | one | 30.8 | 12.6 | 0.9 GB |

- **A loop that the work on a light may reach goes through `ParallelFor`**, which asks how many threads the work it stands in has (`SideBySide.ThreadsHere`). With one it is a plain loop on the thread it is
  begun on. A bare `Parallel.For` takes the other lights' threads; `NoLoopInTheWorkOnALightTakesMoreThanItsThreads` and `ADemosaicTakesNoMoreThanItsThreads` listen to .NET's own word of every loop that
  is begun, and fail with the name of who began it. .NET says nothing of a `Parallel.ForAsync`. So a loop that awaits is begun by `ParallelFor.RunAsync`, and a test of one counts its threads (`ThreadsAtWork`).
- **The last lights under way spread out again**: a thread that a finished light leaves goes to those that are left.
- **The pool of planes is asked to keep what so many lights use** (`Array2DPool.Hold` in `MeasureLightsAsync`), or every light would have most of its planes made anew.
- **What a stack keeps whole is not prepared by so many** (`MostWholeFramesAtOnce`, four): a strategy that holds demosaiced and warped photos needs its memory for those.

**Each of a light's steps goes through every pixel, so what one pixel costs decides** (2026-12-30). On 9 megapixels, one core of a laptop (Snapdragon X):

| Step | Before | Now |
|---|---|---|
| Its votes on bad pixels (`BadPixelAccumulator.VotesOf`) | 333 ms | 49 ms |
| The sky map under its stars, measured and drawn (`BackgroundMap`) | 124 ms | 17 ms |
| How much of its dark it has in it (`DarkWarmth`) | 23 ms | 6 ms |
| The fine fit on the reference, 2,000 stars each (`RegistrationRefiner`) | 2.5 ms | 0.14 ms |
| Once a stack: the odd photosites of a flat (`BadPixelDetection.MayBeOff`) | 783 ms | 31 ms |
| Once a stack: a dark's photosites against their neighbours (`BadPixelDetection.ExcessOverNeighbours`) | 671 ms | 20 ms |
| Once a stack: thirty calibration frames combined (`MasterFrameBuilder.CombineMedian`) | 3,668 ms | 229 ms |

Every value is the one the plain loop gives, to the bit, and the tests hold those loops. Four things do most of it:

- **The middle one of a few values is found by a fixed row of comparisons** (`NeighbourResiduals`, `MedianNetwork`): which two are compared does not depend on the values, so eight photosites go
  through it at once and the processor has nothing to guess. Where a value is missing (NaN) the photosite goes by sorting.
- **A median over many values is looked for where the last one lay** (`StatisticsHelper.MedianNear`): the block beside it, or the round before.
- **A colour's photosites are every second one of a row** (`EverySecond`): two registers are read and one kept, instead of one photosite after another.
- **What holds for a whole row or column is worked out once** (`BlockSurface.FillRow`, `BackgroundMap`), and a star is looked for only among those near it in x (`RegistrationRefiner.NearestWithin`).

**Then the same steps again, by what they still did for nothing** (2026-12-31). Two real lights of 9 megapixels on the same laptop, old and new in turns, the least of 36 runs each:

| Step | Before | Now |
|---|---|---|
| Its stars found (`FrameRegistration.FindStarsAsync`) | 73 and 128 ms | 40 and 55 ms |
| Dark patches where dew lies on the sensor (`SensorDroplets.PatchesOn`) | 40 and 39 ms | 25 and 24 ms |
| Its votes on bad pixels (`BadPixelAccumulator.VotesOf`) | 38 and 40 ms | 23 and 26 ms |
| Asked how much of its dark it has in it, and calibrated (`DarkWarmth`, `Calibrator.Apply`) | 35 and 35 ms | 16 and 16 ms |
| Graded (`LightGrading.Grade`) | 35 and 37 ms | 7.5 and 7.6 ms |
| How uneven its sky is as it came from the camera (`Image.SkyPatchiness`) | 17 and 18 ms | 1.6 and 1.7 ms |
| All that a drizzle asks of it | 275 and 324 ms | 139 and 160 ms |
| The same by a program with twelve threads | 240 and 268 ms | 114 and 121 ms |

A stack that demosaics its lights asks for their colours' offsets a second time, 62 and 69 ms on one core, which stayed as it was (`DemosaicedChannelOffsetsAsync`). Every value is again the one that the plain
way gives, to the bit, on ARM and on x64:

- **Whether a photosite stands out alone is counted, not sorted.** It asks whether the middle one of its eight neighbours lies over a bar, and that is so where five or more of them do and not where three
  or fewer do. A row keeps one bit a photosite for "over the bar", so 64 photosites are counted at once, and only one with exactly four is looked at by itself (`NeighbourResiduals.VotesOfRow`).
- **The votes are cast a band of rows at a time** (`VotingBands`): no more than three rows of blocks are ever needed, a megabyte that stays near the processor, where the residuals of the whole frame were 36.
- **A median of many values asks a sample of them first** (`StatisticsHelper.TryOfMany`): the sample says between which two values it lies, one way through all of them counts those below and picks out those
  between, and these are counted into their order. A median that is looked for near another one and is not there says by how many values it was missed, so the second look goes where it is (`TryNear`).
- **The rounds of a clip go over the few values that a round can ask for** (`ClipRounds`): those about the middle, those about one deviation from it, and the outermost. Of the others only their number matters.
- **A star's box is a row of bits a row** (`Image.AnalyseStar`), of which each smaller box is a part, and the samples round its middle are taken once for both walks through them.
- **The three passes of a blur follow each other down the picture** (`BoxBlur`), so it is read from memory once and not three times, and who asks only for some of the rows gets each as it is done and keeps none.

Where such a shortcut finds that it does not hold, for a missing value, a sample that misled or a clip that went too far, the plain way is taken. The tests hold the plain ways and bring each of these cases about
(`OrderStatisticShortcutTests`, `NeighbourResidualsTests`, `VotingBandsTests`, `AnalyseStarTests`, `BoxBlurTests`, `SkySurfaceTests`, `DarkWarmthTests`, `SensorDropletsTests`).

**A stack's pictures live in memory that goes round** (2026-12-30; `docs/architecture/image-pipeline.md`, `docs/plans/frame-lifecycle.md`). 9 megapixels are 36 MB as numbers, and arrays that large are
given back only with a full collection. So a light is calibrated in the one picture that its first step made, the steps after it write into that one (`Calibrator.Apply`), and its plane goes back
to `Array2DPool` for the light after it. The calibration frames of one master share a set of planes with those of the next (`StackingPipeline.BuildAllMastersAsync`, `Array2DPool.Hold`); each set
of 30 used to stay behind, over 1 GB, until something else made the collector look. Recorded over a complete drizzle of 80 such lights, by a program that had four threads:

| | Before | The lights' planes go round | The masters' too |
|---|---|---|---|
| Large arrays made | 26.5 GB | 8.1 GB | 5.8 GB |
| Collections | 218 | 84 | 83 |
| The program stood still for them | 914 ms | 307 ms | 375 ms |
| The longest of these stops | 46 ms | 22 ms | 28 ms |
| Largest managed heap | 5.8 GB | 5.2 GB | 3.7 GB |

All three made the same master, to the bit. The stacker as it was before the combining was made faster (#3046) made 41.8 GB of large arrays on that run, and its heap grew to 8.1 GB.

**The manifest carries the offsets.** `ManifestFrame.ColourOffsets` holds a matched frame's readings (six floats, the mosaic's
red, green, blue as x,y pairs, or twelve with the demosaiced reading after them, which a drizzle does not take; `null` for an unmeasured frame), and
`ManifestFrame.ColourMagnification` what the lens draws larger and the frame's middle (`null` where it draws nothing larger). A `--manifest`
run (a starless or comet layer) takes a frame's recorded offsets with its recorded transform and does NOT measure that frame on
its own plate, which for a starless plate has no stars to read: a layer built from a manifest is aligned exactly as the
original run was, and writes the offsets through to its own manifest. Where the manifest is a drizzle's and the layer is demosaiced, the reading it
lacks is taken on the lights that the manifest names (by path and digest, uncalibrated: a star stands where it stands), and on the run's own frames only
where those are the lights themselves or the lights are gone: what a star remover leaves of a star passes for one, and is not one. Only where neither
serves do that layer's colours stay as they were, with a warning. A manifest written before this existed has none, so a
run measures those frames on its own plates as it always did, which works wherever stars exist and aligns with zero
elsewhere. The schema version stays 1: an older reader ignores the key, a newer one reads its absence as `null`.
`StackManifestTests` pins the round trip and the old file, and `ColourAlignmentStackingTests.AManifestRunUsesTheRecordedOffsetsAndDoesNotMeasure`
pins the reuse with a manifest whose offsets were swapped for ones that correct nothing.

**The frames of a manifest are not judged again** (2026-12-29). They were judged when it was written, and a `--manifest` run stacks every one of them that it finds: neither
the star-quality gate nor the cloud judge looks at them, and the run records the manifest's own gate lines as its own. Until then both judged the layer once more. Over the
lights themselves that drew tighter lines round the survivors, and of starless plates it left out each one on which no star at all was found (8 of 19 in a made-up
night): two layers of one night, of different depth. A light left out by hand or by a Grade step still goes.
`StackingCloudEmptiedGroupTest.ARunDrivenByAManifestStacksItsFramesAndDoesNotJudgeThemAgain` pins it for both judges.

**Not here:** the dataset's bake (`SessionRegistrar`) aligns no colours, neither by a shift nor by their size: its masters keep them where the lens
put them, which is the dataset owner's to change.

**Check.** The synthetic-lights test (`ColourAlignmentStackingTests`) reads the master's own stars on all four strategies
and holds red and blue within 0.03 px of green aligned, in the corners too with a red drawn 0.8 % larger, and clear of it with `--no-colour-align`. Real frames: the 50 clear ones of the 24 mm night of 2025-01-14, drizzled. Over
25 places of the photo red lay up to 2.2 px from green and lies within 0.52 now (by the shift that makes green's mean star, blurred, into red's, which
needs no window: 1.14 px outward in the corners before, 0.04 inward now); blue lay 0.2 to 0.3 px off nearly everywhere, put there by the old
reading, and lies within 0.15. The other real-data check is
re-stacking M83 2025-03-07: median R-G and B-G centroid offsets in the master under 0.03 px (`tianwen image channel-offsets
<master>` on a debayered master reads them).

## The rules in full (moved from CLAUDE.md, 2026-09-25)

CLAUDE.md keeps one line per rule; this is the full text, with the measurements behind each rule.

`StackingPipeline.RunAsync` (CLI `tianwen stack`): scan DataRoot -> build bias/dark/flat masters -> per
light group register (star-quad match) -> integrate (strategy auto-picked: Bayer drizzle on RGGB with
>= `DrizzleOptions.MinFrameCount` (5) frames that feed every cell, else held MHC + sigma-clip rejection) -> `MasterPostProcessor.WriteMasterAsync`
(plate-solve, SPCC WB, FITS + autocrop + optional enhance + previews). Sibling of, but **completely
separate from**, the Planetary stacker below. **Full flowcharts, the render model, the two opt-in
display stages and the parity notes: `docs/architecture/stacking-render-pipeline.md`.**

When its standard output is redirected (a pilot job's is a file), `tianwen stack` also writes `pilot: progress <done>/<total> <unit>: <group>: <phase>` and `pilot: state <group>: <phase>` lines from `StackProgressWords.Of`, worded and throttled by `PilotJobProgress` (#2875); a terminal gets none.

**AHD equalises the CFA gains before interpolating (#1991).** Each AHD channel is interpolated from
photosites at different positions, so on a mosaic with a colour cast (a 3:1 red to green gain) an
undersampled star or a 2 px point source got its red and blue peaks displaced and its colour ratio
inflated: on M83's stars the AHD master read R/G 2.82 to 3.06 against 2.05 to 2.15 on the Bayer-drizzle
master (the issue's stars table). `DebayerAHDAsync` now divides R and B by their gain to
green (the median of each colour's own photosites, one pair per frame, whole-frame so every
`DebayerRegionIntoAsync` strip agrees) in the working rows of each tile (`AhdTiles`), runs the four phases unchanged, and
multiplies R and B back on write, so a flat field's level is unchanged. A gain outside [0.25, 4] against
green (a near-zero sky, a line-selective filter) stays at unity, and the debayer says so at Debug naming the
colour, once per frame (`TilePipelinedStrategy` hands it `IntegrationJob.Logger`), so a frame that skipped
the equalisation can be told from one that had it. Pinned by `DebayerAhdGainEqualisationTests`, whose bound on
a compact star's colour ratio is 3.5 percent at FWHM 2.2 and 3 at 2.0: AHD's own phase 3 and 4 take about 3
percent off a star only two photosites wide, with no cast at all, and #2053 owns that fix and the tightening
of the bound back to 3 percent.

**The demosaic and the warp of a photo take a thirteenth and a quarter of the time** (2026-12-31; `image-pipeline.md`, "The AHD demosaic in tiles, and the Lanczos-3 warp
many pixels at a time"). 24 drawn photos of 5.8 megapixels stack in 45.5 s instead of 55.3 on the laptop, which holds that run up with its memory and its disk.

**Outliers are looked for in many columns of the stack at once** (2026-12-31, `ColumnLanes`). Where nothing is drizzled, a pixel of the master is a column of as many values as there are photos: put on
one level, clipped, averaged and asked for its standard error. The clip asks for a middle value in every round, and so does the error, and each sorted the column anew. Now as many columns as the
processor has lanes, four or eight, are sorted together and once, by a list of comparisons that is the same whatever the values are (`SortingNetwork`), and the rest is read off the sorted column: a
middle value is looked up, the distances from it are two sorted lists end to end, and what a clip by sigmas keeps is one stretch. Only a clip along a line (`LinearFitClipRejector`, under 30 photos)
keeps a mark for each value. One thread of a laptop (Snapdragon X, four lanes), for one column, with the rejector that a stack of so many photos takes:

| Photos | One by one | Together |
|---|---|---|
| 8 | 720 ns | 102 ns |
| 24 | 887 ns | 64 ns |
| 60 | 817 ns | 70 ns |

The same 24 drawn photos, kept in half precision this time (`Float16Staged`, where the run above wrote them to the disk in full, `FootprintStaged`), stack in 25.6 s instead of 30.6, their rejection in 2
instead of 7. What is left there is mostly one photo after another being made ready.

- **A column comes out as if it were alone**: the same values are left out, and mean, counts and error are the same to the bit (`ColumnLanesTests`, against the rejectors themselves).
- **The mean is summed in double**, in which a column's values add up without rounding (they would have to lie some million times apart). So it is the same for four lanes, for eight and for one by
  one, and for any order of the photos. In single precision it was not, and the last digit of a master moves.
- **The two-pass strategy is the exception** (`ChunkedTwoPassStrategy`, which the selector can take for a stack that is not drizzled). It holds no column: it clips each photo against the mean and
  spread of a first pass and adds what is kept in single precision, so neither of the two points above is true of it.
- **A rejector that changes has to change in both places**, in its own class and in `ColumnLanes`. One that is not known there (`Plan.For`: percentiles, the lowest and highest values, any combiner but
  the mean) still works, a column at a time.
- The winsorized clip that 30 to 59 photos get is taken for the clip by sigmas, which is what it comes to at any limit from 1.35 sigma up (`WinsorizedSigmaClipRejector`, #3055).

**The photos of a stack that is not drizzled are made ready several at a time** (2026-12-31). Each has to be loaded, calibrated, demosaiced, laid on the canvas and asked for its levels before it can be
combined. One photo by itself keeps about four of twelve cores busy with that, and they went one after another. Up to four are made ready at a time now
(`StackingPipeline.MostWholeFramesAtOnce`, fewer where memory is short), by the strategies that hold or stage whole photos (`InRamAllFramesStrategy`, `StagedStrategy`, `ChunkedTwoPassStrategy`) and by
the warp pass of the training bake (`SessionRegistrar`). A drizzle takes more (`LightsAtOnce`); here the memory for more under way would be taken from what the photos that stay have. On a laptop (Snapdragon X, twelve cores, little memory free, so that half of the photos go to
the disk) 24 drawn photos of 5.8 megapixels were ready in 7.3, 8.6 and 10.2 seconds instead of 11.5, 14.1 and 15.9, in turn.

- **A photo is asked for by its number** (`IntegrationJob.WarpedFrameAt`), each once a pass, and **the strategy owns what it is given and releases it**. The making of one looks at no other and writes nothing
  shared. What has an order, a photo's sky against those before it (`FrameDrift.Reader`) and the ticks, is done in the stack's order as they come back (`SideBySide`), so which of them is done first is no
  part of a stack.
- **The step that both pipelines share takes the photo** (`FrameRegistration.AdoptOntoCanvasAsync`): its defects are repaired in its own planes, the demosaic and the warp write into planes of the pool,
  and each goes back as soon as it is spent. Only the demosaic and the warp know every sample of their planes to be written; a rented plane comes as its last user left it.
- **A staged photo reads back the same from memory and from the disk.** Which photos stay in memory is a matter of what is free, so it must be no part of the picture: in half precision
  (`Float16Staged`) one that stays is rounded as its file would be (`HalfRows`), which lets twice as many stay, and one that is cut to its footprint shows nothing outside it. Until now a photo that had gone to
  the disk came back unrounded for as long as the garbage collector had not taken it, so two stacks of the same photos could differ in their last digits.
- **The room is shared out once, before there is a photo**: first the planes of those under way, then as much of the rest as `FrameCache` allows for those that stay. What this program let go of since the last
  collection counts as used, so a plan that wants more than seems free has it given back first (`MemoryBudget.FreeFor`).
- **Rows are combined one by one, each by the thread that takes it** (`IntegrationColumnKernel.Stack`): the row of every photo then fits a processor's cache. A strip of 64 rows was read whole and then
  combined, with every thread woken and waited for twice. Now the threads are woken for up to eight strips. A file is still read some strips at a time and not row by row
  (`StreamingFrameReader.ReadAhead`), since a disk that has to seek takes its time for each; how many goes by the memory that one strip in single precision took before. 24 photos of 3 x 2 megapixels, the best of
  seven rounds, measured twice, for about the same processor time (0.8 to 1.2 s):

| Photos in files | Strip by strip | Row by row |
|---|---|---|
| all 24 | 638 and 701 ms | 236 and 293 ms |
| 12 | 428 and 414 ms | 116 and 150 ms |
| none | 298 and 320 ms | 110 and 223 ms |

**Output contract is by data type -- do not regress it:** **Linear (canonical)** is FITS, full-frame
`master_<slug>.fits` AND cropped `_autocrop.fits` (`--output-format exr` mirrors both; full-frame linear
pixels live only here). **Display / stretched** (the PNG quick-look, `--split-plates` TIFFs) is ALWAYS
autocropped: `MasterPostProcessor`, NOT the CLI, renders ONLY the autocrop, so WB / bg-neut can never
be poisoned by partial-coverage / NaN-ring edges.

**A written master is in [0, 1] and its labels are true.** Normalisation puts every channel's sky at 0.5
and stars tens of times above it (61.7 on a real master), so **every strategy's master goes through
`IntegratedMaster.Labelled(master, normalised)`** (observed peak as `MaxValue`, NO `SensorFullScaleAdu`: a
light's `SATURATE` would otherwise win `UnitScaleDivisor` and black the master out; and, when the STRATEGY
says its frames were normalised, pedestal and black point zero, never the first frame's) and
`MasterPostProcessor` scales it with **`ScaleFloatValuesToUnitCeiling`**, into NEW planes, never in place
(the comet composite is built from the integration afterwards). **Not `ScaleFloatValuesToUnit`**: that
asks whether samples are ADU and leaves any peak up to 2.0 alone, so a layer peaking at 1.5 was written
unscaled. **`MinValue` is the black point, not a range statistic** (the display takes its pedestal from
it, and a real drizzle master's darkest pixel is 69 percent of its sky), so it stays the strategy's zero;
the composite takes its layer's via `IntegratedMaster.Composite`. A new strategy that skips the labeller
writes `DATAMAX = 1` over pixels up to 62 again, which the viewer clips flat.
`docs/architecture/stacking-render-pipeline.md` section 2.

**Comet / moving-target integration (`stack --comet [designation]`)** registers on the BODY (comet
sharp, stars trail); the rate derives from the frames (`OBJECT` + site + exposure epochs -> topocentric
JPL Horizons track fitted through the reference WCS), `--comet-rate dx,dy` is the offline override.
**Read `docs/plans/comet-integration.md` before touching this** -- it carries the design, every
measurement, and thirteen traps that break the model SILENTLY. Four that reach beyond the feature:

- **Registration is the ONE place the pipeline plate-solves anything but the finished master** -- the
  rate is needed *while* integrating.
- **The star layer SUBTRACTS the body; it does not exclude or reject it,** and the model MUST come from
  star-removed plates. Kappa-sigma cannot substitute (the body inflates the very sigma meant to catch
  it), and a model differenced from stars-still-in plates smears every star into a dark streak.
- **A NaN in a rejection sample column disabled rejection everywhere, in every rejector** (NaN
  comparisons are all false), so canvas edges had never been rejected -- fixed via
  `PixelRejection.MarkAbsent`; not comet-specific.
- **Judge these layers at 1:1, never by a band median** (use p0.5/min for streaks, and never compare
  differently-integrated layers against each other).

**A WHOLE-FRAME STATISTIC OVER A CFA MOSAIC DESCRIBES NONE OF ITS FOUR POPULATIONS**, and the four
need not share a level even in the dark: a non-neutral in-camera white balance is a digital gain on
the raw stream, so it scales the PEDESTAL, and on the eta Carinae ASI294MC the photosite colours sit
at R 540, G 520, G 520, B 621 ADU in a 10 s dark and 536/512/512/616 in a 32 us bias. Three places
know this and each learned it the hard way -- `Normalizer.ApplyCfaInPlace` (a whole-frame scalar left
a column stripe), `ClassicalBackgroundExtractor` (one plane removed the AVERAGE gradient and left
each colour's own), and now `BadPixelDetection`, whose sampling stride was EVEN, which on a mosaic
lands on (even, even) everywhere: the noise scale was one colour's, the sigma-8 threshold landed
below blue's floor, 100% of blue was flagged hot and the master was written with an all-NaN blue
plane while the session reported success. **Split by photosite before any median, MAD, sigma or
gain**, keep a subsample stride ODD so an UNDECLARED mosaic cannot phase-lock, and remember the
guard: a threshold flagging more than `BadPixelDetection.DefaultMaxMaskedFraction` is a degenerate
estimate, not a defect set, so it masks nothing. `IntegratedMaster.Labelled` is the backstop for
every strategy -- a master with a channel holding no finite pixel throws rather than being written.

**A master's per-pixel sidecars are QUANTISED then gzipped, and the defect mask is one of them.**
One rule, `IntegrationFitsWriter.MapStorage`, for coverage, rejection and bad pixels alike: whole
numbers that fit keep unit steps (a coverage COUNT stays that count, 8-bit to 255 frames), anything
else spreads its own observed range over 16 bits through `BSCALE`, and the file is written `.fits.gz`.
**The order is the whole point** -- a real 3072x3060x3 float32 coverage map is 112.8 MB and gzips to
94.7 MB (1.2x) because mantissa bits are noise, while quantised first it is 1.71 MB (66x). The gzip is made in
pieces, several at once (`GzipInPieces`, section 2, "What comes after the last photo is little work"). Write
through `WriteCoverageMap` / `WriteRejectionMap` / `WriteBadPixelMap`, address a sidecar by its
LOGICAL path and resolve it with `ExistingSidecarPath` (older stores hold the uncompressed form), and
ask `IsMapSidecarPath` before treating a `.fits` in a master folder as a master. Its name, and a manifest's, starts with
`IntegrationFitsWriter.SidecarBaseOf` and is never put together by hand, so no two images of a folder share one
(`docs/architecture/workbench-operations.md`, "No two images share a map"). The bad pixel map is
APP's format (`BITPIX = 8`, 127 linear / 255 hot / 0 cold) so their maps and ours are interchangeable,
and it is on the SENSOR's geometry, never the master's canvas.

**The saturation sidecar counts, per master pixel, the subs that had a photosite at the ADC ceiling there**
(#1991, `master_<slug>.saturation.fits.gz`, `MAPKIND = SATURATION`, `SaturationCounter`). Registration and
rejection smear a star clipped in every sub to a peak well under the master's own, so SPCC's peak gate cannot
see it; this count can, and SPCC's clip gate is its only reader. **It is judged on the RAW decode**, never a
calibrated frame: the ceiling is what the raw frame states (`ImageMeta.SensorFullScaleAdu`, a `SATURATE` card,
else 0.999 of the container's full scale, since N.I.N.A. and SharpCap left-align a 14-bit ADC into 16 bits and
clip at 65532, never 65535), never the observed `MaxValue`. **It is counted beside the strategies, not
inside each**: which photosites a light has there is noted as it is measured (`SaturationCounter.NoteOf`), and they go through the same source-to-canvas
transform the strategy warps with (`RawLightSource.TransformToCanvas`), each marking its pixel and the eight
around it (the demosaic's and a drop's footprint), once per frame, so a count never exceeds the frame count and
the cost is linear in frames. Until 2027-01-02 every light was read once more for it, a third time in a drizzle. That is left to one with more
than one photosite in 256 at the ceiling, of which there is no note, and the log says how many were. Several lights are counted at once (`CountAsync`), and one is added to the counts at its clipped
photosites only, without a way over the canvas. That covers the AHD tile path and both drizzle paths alike. **A set with nothing at
the ceiling writes NO sidecar** (and removes one an earlier run left, best effort: a file a viewer holds open
stays, said at Debug naming it, since SPCC's own count never reads it but a later reader of the folder would), and
absence means "the peak gate alone"; the post-processor uses the run's in-memory count, cropped with
the master (`CropIntegrationResult`), never a reload from disk, so `TryReadSaturationMap` is the read path for
anything outside the run. Pinned by `SaturationStackingTests`, whose wide dither puts the canvas origin about
13 px from the reference frame's, so the marks are checked against where the master itself has the clipped star
(measured: with the canvas shift taken out of the count's transform, the AHD-path and Bayer-drizzle-path tests go
red and the rest stay green), and by `SaturationSidecarTests`
for the post-processor's hand-off and the renderer's drop. **Not run on real data:** the M83 re-measure (stack the
session again, compare the SPCC fit with and without the sidecar), and one test through a plate solve, `WriteMasterAsync`
to a star dropped: the fake catalogue cannot solve, so that link is two pins either side of the solve.

**Drizzle rejects per DEPOSITED SAMPLE, at the stack's own thresholds, and coverage is not a
substitute** (#93). Coverage says whether any frame reached a cell; a satellite trail has full
coverage. Both drizzle strategies used to ignore `job.Options.Rejector`, so every trail and airplane
in a drizzled session reached the master (the gallery's Omega Cen card). `DrizzleClip` now runs two
passes (moments, then a clipped deposit) and judges each sample against the OTHER samples in its
cell: **leave-one-out is not optional**, since an outlier inflates the spread it is judged by and its
naive z can never pass (n - 1) / sqrt(n), about 4.6 for a red cell of a 91-frame session, under the
high sigma of 5. **A sample may also deviate by the cell's local SLOPE** (`DrizzleClip.SlopeScale`,
2, astrodrizzle's `driz_cr_scale` term): a drizzle deposits a photosite as it is, so near a star a
deposit varies with WHERE the star fell inside it, and without the allowance the clip took a median
0.75% of every faint star's flux on that master (0.05% with it, the trails removed just the same).
The tile strategy's strip moments carry a one-row halo so the slope reads the same neighbours as on
the full canvas. A rejecting drizzle asks for every frame twice, by its number and for several at once
(`IntegrationJob.RawBayerFrameAt`), so a producer gives the same frame both times and shares nothing
between two calls. It does NOT replace the dark gate: a hot photosite that tracking lands in the same
cell every frame is the rest of that cell, not an outlier. Pinned by `DrizzleOutlierRejectionTests`.
**Of 5 to 29 frames a sample is judged by what the other FRAMES gave its cell and the eight round it** (`DrizzleClip.WithNeighbours`, 2027-01-01, #2787), for a cell of red gets one to seven samples there
and a test needs four others. The frame's own are taken off the sums of nine cells before it is judged (`DrizzleMoments.TakeFrom`), all of them and in the slope too: of a trail one frame gives nine cells
two or three samples, which hid behind one another, and with the trail in the slope its flanks were allowed for. That is a third deposit for every frame, and four planes a colour more. From 30 frames on a
cell is judged alone, as before. The figures are in the remarks of `DrizzleClip`, the tests in `DrizzleOfFewFramesTests`. A cell that has nothing but an outlier is a hole then, never the outlier: with frames that
lie apart by parts of a pixel each gives every cell something, and no drawn stack had one. **Fewer than 30 frames are the processor's**, also where a card was asked for, which the log then says: the card's programs do
not know this rule, and a few frames take the processor a few seconds.
**Its cost is paid in parallel and once per stream, and both are BIT-IDENTICAL to the serial code**
(2026-09-24; the bake had doubled on drizzled sessions, all of it in the single-threaded deposit
kernels). A deposit is split across canvas strips (`DrizzleKernel.ForEachStrip`): each strip writes
only its rows and still visits its photosites in row-major order, so every cell sums in the same
order, and its source halo is sized from the transform's smallest singular value (a fixed halo
drops contributions on a flipped or scaled frame). Of each row it visits only the photosites that can
reach it (`ISourceToCanvas.Columns`): the rectangle around a strip is 3.5 times as tall as the strip for a
frame that lies turned by 3 degrees and 34 times at 45. `DrizzleStrategy.RunSubsetsAsync` builds several
integrations from one stream, **each with its own rejector** (`BuildRejector` follows the frame
count), so the bake's master, halves and pier sides cost two passes over the raw lights, not two
each. Pinned bit for bit by `DrizzleParallelBitIdentityTests`, which fail with the halo removed.

**The processor deposits one colour at a time, and many photosites at once** (2026-12-30). Each colour has planes of its own, so
one after the other leaves every cell its contributions in the frame's order. A row of a mosaic holds two colours and a clipped
deposit reaches into eleven planes for each: by itself, a colour moves through half as many places in memory. A cell is one number
for all planes of a colour (`IDropSink`), where each looked its row and column up again. And where drops lie side by side, which
is nearly everywhere in a frame that lies straight or upside down, as many are taken at once as the processor has lanes, four or
eight (`DrizzleKernel.DepositLanes`); what does not (the edges, a rounding that falls the other way, a masked photosite, a frame
turned by more than about 10 degrees) goes one by one. The arithmetic is `DrizzleLanes`, a second writing of `DrizzleMath`, and
the sums are the same to the bit: `DrizzleLanesTests` hold each function and the whole deposit to that. **A change to one is a
change to both.** Both passes of a photo of 4 megapixels, on 12 cores with four lanes:

| The photo lies turned by | Before | Now |
|---|---|---|
| 0.1 degrees | 50 ms | 18 ms |
| 1 degree | 59 ms | 27 ms |
| 3 degrees | 56 ms | 34 ms |
| 10 degrees | 60 ms | 29 ms |
| 45 degrees | 88 ms | 30 ms |
| 180.2 degrees | 52 ms | 22 ms |

What limits it now at small angles is how fast the planes come from memory and go back: for every colour the first pass adds to three of them, and the second reads four and adds to seven.

**Several frames are prepared at once, and each of their steps is done once** (2026-12-30). Since the deposit runs on all cores, what comes before it
is most of a drizzle's time: a frame is loaded and calibrated, and its colours' medians and its own sky are read off it. `DrizzleStrategy` does that for several
frames side by side (`SideBySide`, as many as `LightsAtOnce` says but never fewer than two, so that one is prepared while another deposits, also on a
small computer) and deposits them one after the other in the stack's order, so every cell's sums are
formed as they are with one frame at a time, to the bit. What it rests on:

- **A producer loads a frame by its number and looks at no other** (`IntegrationJob.RawBayerFrameAt`, a stream until then).
- **What one frame says for all of them is taken in the stack's order, never beside the reading.** A giant star's blocks are left out by the stack's first
  frame that reaches them (`LocalSky.SteepBlocks`), so what is read off one frame (`LocalSky.Read`) is apart from what becomes of it (`LocalSky.Of`), which
  the loop calls. Beside the reading, the first frame to be ready would say it, and that is another one in every run.
- **A photosite comes onto the stack's level as it is deposited** (`IDropLevel`, `OntoTheLevel`), where the deposit has just worked out where it lands. A
  frame used to be written down normalised and then less its sky, two more ways through all of its photosites, in both passes. The medians and the sky
  are kept from the first pass, so the second one only loads its frames.

**A light is asked about itself once** (2026-12-31). What part of its dark's warmth it has (`DarkWarmth.ReadOn`) and how far its greens stand apart (`GreenBalance.StepOf`) is read off
some 300,000 of its photosites, and with a dark that has warm ones that was three quarters of calibrating. It says the same every time, so in the streaming drizzle what it says when it is measured
(`LightSays`) goes with it into both passes. It counts only for the very masters it was asked about (`LightSays.HoldsFor`), and a plate without stars is another picture and is asked itself.
The other readers do not hand it on: both tiled strategies (`TilePipelinedStrategy`, `TilePipelinedDrizzleStrategy`, through `RawLightDecoder`) ask a light at every decode, frame-cache misses of the
second pass included, and so does the second reading of a light whose colours the demosaic still owes. Their pixels are the same; only the time differs.

**The masters go over it a row at a time** (`Calibrator.Swept`): bias, dark, flat, and the next row. A step at a time, a picture of 36 MB came from memory for each of them, and it went into another one
with the first. Now it stays in its own planes. Every value is what the steps one by one make of it (`PooledFramesTests.InOneWayThroughALightIsWhatTheStepsMakeOfIt`). One core of a laptop (Snapdragon X)
calibrates 9 megapixels in 14 ms the second time where it took 51, all twelve in 7 where they took 40.

**Reading a frame's sky is the largest part of preparing it**: 36,000 fits on 9 megapixels, a plane through some 290 photosites each.

- **Two steps do for nineteen fits in twenty** (2026-12-31; until then five, each with two medians). What a photosite counts changes as the plane moves, so a step goes only 83 hundredths of the way: each goes a fifth further
  than its sums say. The first starts from every third eight of the values, for the steps lead to the same place from anywhere near it. One that moves the plane by under a twentieth of the
  spread is the last. And how far the values spread is asked about the plane itself, not about their own middle, which is one median a step. On two real frames and a drawn one the skies lie 0.0004
  to 0.0015 of the frame's noise from where a hundred steps lead, nearer than the five steps came (0.0008 to 0.0028), and on the drawn one as far from its true sky as before, 0.073. The noise of
  290 photosites alone moves a sky by 0.06 (`RobustPlaneTests.AFewStepsEndWhereManyDo`).
- **A block in doubt is fitted again as before.** Under a bright, sharp-edged object that covers about half of a block the fit has two places to rest, and the quick start found the one on the
  object far more often than five plain steps do. There the spread about the plane is more than 1.6 times, or less than 1/1.6 of, what the difference from one photosite to the next says the noise
  is. Such a block starts from the median of all its values and takes five plain steps (`RobustPlaneTests.ABlockHalfUnderAnObjectFindsTheSkyAsOftenAsThePlainStepsDo`). The distances and the time
  given here were measured before this rule, which also costs one median of some 85 differences a block; neither was measured again.
- **They are made eight photosites at a time, in single precision** (`RobustPlane`, `PlaneSamples`). Each step fits what the plane before it leaves of the values, so what one step rounds off the next
  one finds.
- **Each sum is eight partial sums**, a photosite going to the one of its number modulo eight, added up in one order whatever a processor's vectors hold. So a sky is the same on every computer
  (`RobustPlaneTests` holds the fit as a plain loop, to the bit).
- **Which photosites a block has is worked out for a whole row at once** (`LocalSky.BlockSamples`): every second one of a frame's row is of one place in the pattern, and those lie evenly on a
  straight line on the canvas, so the block has them from a first to a last one. Until then every photosite was placed and asked by itself.
- **A median is looked for where the last one lay** (`StatisticsHelper.MedianNear`): one way through the values counts those below that and picks out the tenth beside it, and the middle one of these
  is found by moving a limit, two or three times, until as many lie under it as should. Nothing there makes a processor guess at a value, which was most of the time as long as the picked ones
  were sorted by. Where the median proves to lie elsewhere, all of the values are; what is remembered says how soon a fit is done and never what it comes to.

One core of a laptop (Snapdragon X) reads the sky of a real frame of 9 megapixels in 24 ms, where the five steps took 58 to 69. That is why the sky is not read on the graphics card.

**A mosaic's three medians are counted, not sorted** (`MosaicMedians`): a float's bits are a whole number in the order of the floats, so one way through the photosites counts them by its first
18 bits, which says where each colour's middle lies to a five hundredth of its value, and a second way counts the few that lie there by the rest. One thread does it in a quarter of the time that
three took to sort one colour each, and the medians are `MedianFast`'s to the bit (`MosaicMediansTests`).

The tile strategy still writes a levelled plane, for it reads a cached frame once for every strip, and the two are held together to the byte. Pinned by
`FramesThatComeInTheWrongWayRound_MakeTheMasterOfFramesOneAtATime` (the last frame of each four is ready first, and it alone has a steep patch) and
`AFrameLevelledWhileItIsDeposited_GivesTheSumsOfOneLevelledBefore`.

### A mosaic is one stack (2026-12-30)

`--mosaic` (`StackingOptions.Mosaic`, `StackingPipeline.Mosaic.cs`) makes one picture of all the lights that share a camera and a filter, whatever object they name and whatever exposure, gain and temperature they have. Where they lie, what is
done panel by panel and what comes out is in [wcs-reprojection.md](../plans/wcs-reprojection.md), "A mosaic is one stack". What it changes in this pipeline:

- **`RunAsync` plans before it registers** (`PlanMosaicAsync`): the lights' places come from their stars and one plate solution, and there is no register loop.
- **A group can have several sets of masters** (`GroupCalibration`, `StackCalibration.ChoicesFor`): one for each night and camera setting (`LightSubGroup.Batches`), chosen by the rules an ordinary group's is, and
  asked for by the light (`GroupCalibration.For`). Every other stack has one, for a group takes one dark and one flat. What a step leaves out as a bad photosite is what the nights and the masters of *its* lights say
  (`BadPixelsOf`).
- **A light's place is `LightPatches`, not one matrix.** `MatchedLight.Transform` says about where all of it lies, for what only wants to know that (which photosites move, how far a footprint reaches).
- **A layer is combined and written in two halves** (`CombineLayerAsync`, `WriteLayerAsync`), so a mosaic combines each panel by itself in its window of the canvas, or each night of
  it that has the lights for that (`PartsOf`), joins them (`MosaicJoin`) and writes once.
- **All panels are drizzled or none** (`DrizzleAllPanels`, `BentLights.Drizzled`), so that the picture has one grain and one shape of star.
- **The judges look at a light beside those of its own panel that were exposed alike** (`JudgedBeside`, `JudgeAsync`, `FrameQualityFilter.Filter(panels:)`, `GradedByPanel`).
- **Its master is not cropped**, by the stack or by the viewer: `ALIGNMNT` says `Mosaic` and `STACKSEC` names all of it.

### A drizzle on a graphics card (2026-12-30)

`DrizzleStrategy` hands every frame to an `IDrizzleAdder`: the processor (`ProcessorDrizzle`, `DrizzleKernel` on all cores) or a graphics card in its place (`CardDrizzle`, in the project
`TianWen.Compute`). **Whoever adds up, the sums are the same to the bit**, so the device is no setting of a step and in no step's key, and a card that gives up in the middle leaves the stack to
the processor, which starts over. `StackingOptions.Device` says which (`tianwen stack --device`, in RC-Astro's words: `auto`, `cpu`, `gpu`, `gpu1`, or a part of a card's name); `auto` is the best
card that will do, and a card that was asked for by name is never replaced without a word.

**The arithmetic is written once** (`DrizzleMath.cs`): compiled by C# as it stands, and by the shader compiler once `tools/BakeShaders` has taken away the class around it. It keeps to what a card
rounds exactly as a processor does (adding, subtracting, multiplying, floor, ceil, comparing) and so has no division, no root and nothing in double. What the card has of its own is the way
round: the processor takes photosite after photosite and adds each to the cells that its drop reaches, and on the card every cell looks for the photosites that reach it
(`Shaders/drizzle.glsl`), row by row as the frame has them, which is the order in which the processor's loop comes by the cell too.

Five things it rests on, each learnt the hard way:

- **Every product that something is added to is written `product(a, b)`.** A card works out a * b + c with one rounding instead of two where its driver sees both. Vulkan has a mark that forbids it
  (`NoContraction`, GLSL's `precise`), and the driver of a GTX 1070 ignores it: 78 % of the first pass's sums had another last digit, marked or not. So a product passes through an integer
  operation with a number that is 0, which the driver cannot know, before anything is added to it. That costs no time that could be measured. In C# `product(a, b)` is `a * b`, which .NET never merges.
- **A driver is not taken at its word.** `CardCheck` adds nine small frames up on both, once per process and card, one by one and several together, and compares every number of every sum. A card with one that differs is not used. The log names it and says why, also where `auto` takes another card. A card that does not finish a piece of work within 60 s has given up, as one that was reset has (`Card.Answered`: a timed-out wait is a result above zero, which `CheckResult` lets pass).
- **What needs a division is the processor's.** A cell's mean and its slope are quotients, and are worked out between the passes, from the sums, and sent back.
- **Programs find their memory by address** (`bufferDeviceAddress`, Vulkan 1.2). A bound buffer may be 134 MB on the Adreno of a Surface laptop, and one plane of sums of 9 megapixels has 111; past
  the limit the trial's sums were garbage and nothing said so.
- **No address is read that is not there, not even by a cell that is switched off.** Mesa's card, which the processor plays, takes several cells through a program at once and leaves a loop when the
  last of them has. So it goes through the loop's body once more with all of them switched off, and what they would read in common it reads all the same. With `frames[i]` that was the frame after
  the last one, whose address is 0, and the process ended (signal 11, on both Linux systems in CI). The frame that is looked at is `frames[min(i, count - 1)]`.

**Up to four frames go to the card together** (2027-01-02). A card's program reads and writes a cell's sums from its memory, and with each frame by itself that took longer than the arithmetic: in the second
pass it was all that a stack waited for. So frames are laid into memory that both reach until there are four of them (`CardDrizzle.MostAtOnce`), and for each cell the program goes through
all four, in the order they came, between one reading of the sums and one writing. The order of a cell's sums is the processor's as before, so they stay the same to the bit, and how many
went together is no part of a stack. A bent light (`LightPatches` of more than one piece, as a mosaic's are) goes by itself, for its patches take turns.

A card needs 144 bytes for each cell of the canvas and target, and a plane of 4 bytes a cell for each frame that goes along and one more: with four of them 1.5 GB for 9 megapixels and 4.3 GB for 26.
Where less is free fewer go together, and where there is no room for one the stack is left to the processor.

**What changed when the arithmetic did.** The outlier test was in double, with a division and a root (`DrizzleClip.Keeps`), and a photosite's place came from `Vector2.Transform`, which merges. On
24 real frames of 9 megapixels, 1,090,750 contributions of 868 million are left out where 1,090,753 were. 141 of 27.7 million values moved by more than a tenth of their noise. 38 of them are cells of one
or two contributions at the canvas's edge, which have no noise to speak of and moved by 2 in ten million. In each of the other 103 one contribution lay within a thousandth of the line between
kept and left out, most within a ten-thousandth, and fell to its other side; they lie singly over the picture, and none moved by more than its own noise. Held against sums in double, the old test and the new are
wrong equally often (`DrizzleMathTests`).

**On two kinds of processors a stack differs in its last digits.** The sums are the same, but a frame's place comes from its stars by .NET's `Matrix3x2` and `Vector2`, which multiply and add in one
step where the processor can (FMA), and that rounds otherwise. Of 80 photos stacked on one computer with AVX and without it (2026-12-31) the calibration masters and the defect map are the same files,
the frames' places differ by about a millionth of a pixel, and a pixel of the master by a hundred-thousandth of its grain, one in a thousand by some four ten-thousandths or more, and a few by up to
1.3 grains, where a contribution fell to the other side of the clip's line. A program published for any processor is made without AVX, so its stack is another file than that of a plain build on the
same computer. Two files that differ tell of a change in the code only where the same kind of program made both.

**Provenance skip (never re-ingest our own outputs).** The scan drops any TianWen-produced FITS and any program's stack of lights
(`STACK_N > 0`, `IMAGETYP = 'Master Light'` or a TianWen `SWCREATE`, gated by `--include-integrations`). Markers, the ghost-master
failure mode and the `ScanSummary` reporting: the architecture doc above.

**Calibration is grouped by temperature RUN, never by the degree, and a session is matched on its
lights' MEDIAN temperature.** `MasterGroupKey.FromFrame` rounds one frame's `CCD-TEMP`; group
calibration by `CalibrationEpochs.SetGroupKey` (a flat's exposure to three significant figures, since a
flat wizard jitters it) and split with `CalibrationEpochs.SplitSets` (epochs, then `TemperatureClusters`
runs at a measured 1.5 C), join the flat sets one FOLDER holds whatever their exposures with
`CalibrationEpochs.JoinFlatRuns` (twilight sky flats; never across folders, which would blend nights),
and key a session with `CalibrationResolver.SessionKey`, in the resolver, the coverage report and
`tianwen stack` alike. By the degree, an uncooled run became one group per degree and 18 of
145 sessions got masters of 2 to 7 frames; by `Lights[0]`, one unsettled first frame chose the dark.
Flats rank filter, proof tier, then DAYS from the lights; temperature only breaks ties (a cold flat set
had taken 18 sessions from their own). `docs/known-limitations.md`, 2026-09-24.

### Which flat the lights take, and another program's finished masters (2026-12-29, #590, #682)

**One order for the bake and the stack: filter, telescope, days (more of them for another f-number), and only then gain and temperature** (`CalibrationResolver.FlatRank`,
asked by `CalibrationResolver.BestFlat` and `StackCalibration.BestFlat`). A flat says what dust and shading lay before the sensor; the
days between it and the lights are what the dust had time to do, and its temperature says nothing about either. Until then the stack
charged a flat ten a degree and one a YEAR, so a cold flat of another season went before the night's own, shot with the cooler off. Worked
out over the owner's archive: another flat than the night's own on 23 of the 51 nights with more than one flat of their camera and filter,
0.27 % rms left on the middle one of the 23 and 1.7 % on the worst, where the right one lay beside it.

- **Neither divides by a flat of another known filter** (`CalibrationResolver.StatesAnotherFilter`; the owner's rule, for the bake since
  2026-10-01 and for the stack since 2026-12-29). Measured between the archive's 54 flat runs, two by two, straight slopes aside: another filter
  through the same lens leaves 1.6 % rms on the middle pair, no flat at all 1.1 %, another lens with the same filter 0.9 %. A filter worked out
  from the colours of a night and written into its files (`docs/plans/filter-inference.md`) is as known as one the capture software wrote. A filter that only
  one side states is not known to differ, so such a flat is taken where none states the lights' own. Lights that go without a flat for this
  reason are told so, in the log and on the Calibrate page, with the filters that are there and the fix for one filter under two names.
- **They differ in what else they refuse.** The bake refuses other optics, and unproven optics more than 14 days away. The stack's flats were
  put beside the lights by a person, so of the rest it refuses only another camera's or another frame size's and takes the least bad: another
  telescope's comes last, with a warning in the log and the fix on the Calibrate page.
- **A group of lights takes one flat, whatever number of nights it is of**, the one of the night most of its lights are of
  (`StackCalibration.DaysFrom`: the days are averaged by their square roots, since a plain mean puts a flat that lies between two
  nights level with one of theirs). The log and the Calibrate page say how far it lies from the others.
- **Two telescopes' flats never share a master**: the telescope and focal length are part of what a flat set is (`CalTrain`), as in the bake.
- **Two nights' flats never share a master** (2026-12-30, `CalibrationEpochs.MaxFlatRunGapDays`; the bake's too). A run is the flats of one folder without a pause of more than 18 hours (an evening and the next morning are one run, two evenings are two), whatever their exposures, and
  the lights take the nearest run whole, because dust moves from night to night. Until then two nights within 30 days stayed apart only where their exposures differed: the archive holds runs of 4.46 s and 4.48 s, and two
  of one exposure would have been blended. Darks, dark flats and bias frames are one library however many nights and folders they took.
- **The f-number of a flat** (2026-12-30, `FocalRatio`; the bake's too). A lens shades its corners by how far it is stopped down. Of a Samyang 135 mm with a 3 nm filter the corners stand 1.1 % lower against the middle in green at
  f/2.8 than at f/3.2, 1.3 % in blue and about 3 % in red. Over the frame, the highest less the lowest in green: two runs at one f-number differ by 0.2 to 1.3 % within two months, two at the two f-numbers by 1.6 to 2.3 %, and a run of the
  year before by 3.4 to 3.9 %, for dust moves. So a flat at another f-number counts as 120 days further from the lights (`CalibrationResolver.OtherFocalRatioDays`): it goes behind one at their own for some months, and not for a
  year. A group can hold lights of two f-numbers and takes one flat, so the 120 days count by the share of its lights that are at another one than the flat's, in whatever order they come. Flats of two f-numbers never share a master.
  - **A folder's name says it before the card does** (`2025-12-17 Panel 1 f3.2`, the nearest folder first), then `FOCRATIO`, then the focal length by the aperture. A camera lens is stopped down by hand, and the capture program is not
    told: every photo and every flat of that lens says 2.8, and the starlight of a night in an f3.2 folder is 0.76 times that of one at f/2.8, as it should be. Where neither side or only one says a number, nothing is asked, as before. A folder's number counts only with a decimal (`f4.0`): a whole one counts something, as AutoStakkert's `AS_F4` does its frames.
  - The log and the Calibrate page say where folder and card contradict each other, where the flat taken is at another f-number than the lights, and where a group's lights are of two. They do not say why it was taken (its telescope, its filter cards or its days), and the page asks for flats only at an f-number
    where new ones, shot with one of the lights' nights, would be taken before the flat taken now (`StackCalibration.FNumbersToShoot`).
- **A flat's own offset is chosen by the heat each candidate would leave in it** (`CalibrationResolver.FlatPedestalScore`, the bake's too).
  Charged by the degree, a bias one degree nearer went before the dark flats shot beside warm flats, though it leaves all their heat in. A dark
  flat that states no temperature is taken to be shot beside its flats and pays nothing for it (until then, in the bake too, a flat shorter than
  a second went onto a bias instead). The degree tie-break between biases is charged to biases alone. A finished dark that states no temperature
  is taken to be 4 degrees off (`UnstatedFinishedDarkDegrees`): the raw dark flats of the owner's uncooled nights, up to 3 degrees off, go before
  it, and it still goes before a bias of the same date.

**A finished master of another program is a set of one frame** (`MasterSet.IsFinished`, `StackCalibration.PlanFinished`) beside the sets of
raw frames, for all four kinds: a finished flat alone would do harm, since its lights would keep an offset that only the finished dark or bias
beside it takes out. The scan hands them on apart from the frames (`FrameScan.Masters`), so nothing combines one with raw frames, and the
person's word on the import page stands over its kind. `FinishedMaster.LoadAsync` is the one loader of the bake and the stack.

- **What says so**: `IMAGETYP` or `FRAMETYP` beginning with MASTER, else Astro Pixel Processor's (APP) `CALFRAME`: 252 of its 391 masters and
  maps in the owner's archive have only that. Its `FILTER` or `FILT-1` of `RGB`, `MONO` or `all channels` is the camera's channels and no
  filter. One without a capture date is dated by its `DATE`, the day it was made (39 of 65 of APP's flats).
- **Scale**: APP stores masters from 0 to 1 since its version 1.083 and in the raw frames' numbers before. A dark, dark flat or bias from 0 to 1
  is multiplied by the raw frames' full scale (`BitDepth.UnsignedFullScale`); with none known (raw frames stored as fractions) it is no
  candidate. A flat is brought to a mean of 1, colour by colour, and no offset is taken out: the program that made it did that. It then loses
  its droplets in the same step as a flat of ours (`MasterFrameBuilder.RepairFlatInPlace`), by their shape alone: its frames, which would show
  what changed during the run, are gone.
- **Colour pattern and rows** (`FinishedMaster.On`, the bake's too): the pattern is the raw frames', not the file's card. APP repeats the pattern a capture program stated and drops
  the offset stated beside it, so three flats say GBRG over an RGGB sensor. The rows lie as the raw frames': of 51 of APP's flats that a raw
  flat of their camera tells apart from their mirror images, all 51.
- **Raw frames of its own night go first** (half a day is added to its distance, `CalibrationResolver.FinishedMasterDays`, in the bake, the
  stack and the import page alike), and **one that nothing takes is not read** (`StackCalibration.OnlyTaken`): most lie beside the frames they
  were made of. **A master that states only `DATE` is the exception**: it is dated by the day it was made, so it can go before raw frames taken
  before that day. **So are raw dark flats far from their flats' temperature**: more than 4 degrees warmer, or about 7.7 colder, they leave more
  error than a finished dark flat that states no temperature is taken to, and one near enough in date goes before them.
- **One that cannot be read is no candidate**, and the choice is made again without it (`StackingPipeline.PlanSetsAsync`). A scan reads headers
  alone, so a file cut off in its pixels is found out only then.
- It is filed with the masters we build (`master_..._finished.fits`), so Calibrate, the cache and the inspection treat it as one.

**The archive scan is ONE function, `SessionDiscovery.ScanAsync`, and it never excludes before
reading.** The build, its discovery listing and the coverage report all call it (three loops used to,
and a bake scanned the archive twice), and the CLI hands its scan to the build. An unchanged file's
header comes from the root's `FitsHeaderIndex` (raw header BYTES under `<scratch-root>/_header-index`,
keyed on path, size and write time, replayed through the same parse and stored only when the replay
matches), which took a cold 26-minute scan of the USB disk to seconds. A stored header is the FILE's, read
through its END card (`FitsHeaderBlocks.ReadThroughEnd`), and never sized from the parsed header: FITS.Lib
keeps one card of each repeated key, so a header that repeats enough cards parses a block short, and a
cache cut there ended before END and was read for ever (#1529). The same frames feed calibration
grouping, and a calibration frame under an `ExcludePathSegments` folder still calibrates, so a scan that
skipped excluded folders would silently change a session's calibration. **A resume fingerprints the
calibration a session CHOSE** (`CalibrationResolver.Choose`, the metadata-only half `ResolveAsync`
builds from), never the whole library, so deleting one camera's frames leaves every other camera's
sessions valid. (A store fingerprinted the old whole-library way was recognised and re-recorded until every
store had been resumed once; that path is gone, #795.) **`--rebuild-session <wildcard>` rebuilds named sessions** whose inputs did not
move, for a fix that reaches only some of them (a solver that now places a field it refused).

**A master is the mean of its warped frames, star by star, to 0.3 percent, so its width is its subs'
plus the warp kernel's plus any misregistration, and NOTHING in the combine.** Three things measured
on one warm night (2026-09-07) bite anyone reading a master's sharpness: a detection fixed to the
sensor (a residual warm pixel) pairs with its own copy in `RegistrationRefiner` and a least-squares
refiner averages it in, which HALVED every shift under 5 px until the unmoved rule (`UnmovedTolerancePx`;
the log's `N unmoved dropped` is a calibration diagnostic); the detector's mono fold turned one warm
photosite into a 2 by 2 blob that passed the size floor, so half a star list was warm pixels and every
median over it read their width (the guard is the peak photosite's share of the 3 by 3 flux,
`Image.SinglePhotositeFractionMax`); and bilinear resampling costs phase times one minus phase of a
pixel's variance per axis, about a pixel of FWHM in quadrature at 2 px seeing (Lanczos-3 costs none
measurable, and **`Lanczos3Clamped` is the DEFAULT since 7.1**, decided 2026-09-12, for `stack` and
the dataset bake alike; every master built before it is bilinear). **The clamp is not optional on
OSC data: a debayered plane samples a 2 px star on a 2 px pitch, so per plane it is a spike and the
plain kernel digs a ring of 13 percent of the peak two pixels out on every fractional-phase sub**
(the synthetic RGGB fixture; a mono 2 px star rings 0.04 percent), deep enough to push the SAS
auto-detect's min-anchored gate statistic over 0.125 and hand a LINEAR sub to the net unstretched.
PixInsight's rule at a MEASURED threshold of 0.7, not its 0.3, which lifts every smooth star's skirt
by 0.73 px of second-moment FWHM in quadrature; the sweep is on `Image.LanczosClampingThreshold`
and the pin is `WarpInterpolationTests`. Integer-phase frames (the reference, any frame whose shift is near-integer)
are the free control for the kernel's cost. The star profile fit (`PsfProfileFit`) fits the CORE and
reports the wing: a fit over the far wing refused every sharp input. Measurements:
[docs/plans/deconvolver-training.md](docs/plans/deconvolver-training.md) (E2.10a "the third finding
placed", R1, E1g-2).

**`Lanczos3Rooted` takes the rest of that ring away, on request** (#2444). The clamp bounds the undershoot and leaves some: on M83 (45
frames, VNG, 4,336 stars) 54 percent of the stars have a pixel darker than the sky by over 1 percent of their peak in green and 86 in
blue. The rooted kernel shifts the square root of the brightness above the sky (`RootedPlane`; a straight line within 15 sky noises) and
holds the result at the lowest of the four pixels round the place; that leaves 18 and 34 percent, where a Bayer drizzle of the same
frames has 18 and 44. Star widths stay within 5 percent (VNG's blue 1.91 to 1.82 px, the others within 1 percent). It is taken only where the
16 pixels round the place span more than the scale, so sky and smooth nebula are `Lanczos3Clamped`'s to the bit: taken everywhere, the
root put M83's faint light 1 percent low, the bias noise has on a curve. By AHD the galaxy's light now agrees to 0.03 percent; by VNG
it still reads 0.6 percent under the clamped kernel's, not explained. A frame with no noise estimate (under 64 px, or every block flat
or touching a NaN) is shifted by `Lanczos3Clamped`. Whole frames only: the tile-pipelined strategy and the planetary folds refuse it (the
selector never picks the tile-pipelined strategy for it), and a drizzle ignores it, as it does every kernel. The default stays `Lanczos3Clamped`.

**A place without data stays one under the sharp kernel** (#2573, 2026-12-28). A pixel without data drops out of the kernel and the others are scaled up to one. Near the
middle of a gap the others are its far lobes, a few hundredths each and half of them negative: they drew their own noise many times over, and where only negative lobes were
left the clamp answered with a zero. So a mean of frames had single pixels a quarter, a ninth or a third too dark round every place where one of them had no data. Where such
pixels take more than half of what the positive lobes weigh, the place has no data either (`Image.TooMuchIsLost`), as it has none under the bilinear warp when its nearest
pixel has none. A frame without a gap is warped as before to the bit, and so is a frame's own edge, whose missing pixels are not counted as lost.

**A CAPTURED frame that is not a light says so in `IMAGETYP`, and never relies on the skip above.**
`SessionConfiguration.SaveIntermediates` (default OFF; `Session.IO.cs`'s
`WriteIntermediateFrameToFitsFileAsync` the one write path) keeps every AF V-curve rung plus the
verification exposure (`FrameType.Focus`, one folder per run) and the FOV-obstruction probe and
nudge-test frames (`FrameType.Scout`, kept whatever the star count) under
`<output>/Intermediates/<date>/<filter>/<frame type>/[group/]`. **Each kind gets its OWN frame type,
never one `Intermediate`** (path is cosmetic, headers are truth); exclusion from stacking is by frame
type, NOT the provenance heuristic or the folder, and **never widen a consumer's filter to admit `Focus`
or `Scout`** (a scout is in focus and points where the lights point). Deliberately NOT covered, so the
switch can never fill a disk: condition-recovery exposures, the rough-focus sweep, plate-solve and
flat-metering frames. `docs/architecture/stacking-render-pipeline.md` § 10; the AF ladder's use:
`docs/plans/ai-denoise-deconv.md` 2.1b.

**`--enhance`** runs `SharpenPipeline` on the master ONCE, writing `_sharpened.fits` (never
overwriting the linear masters); deblurrer-aware (RC-Astro present -> BlurX-first PixInsight-OSC
flow, no stellar-sharpen; none -> SAS-shaped remove/sharpen/deconvolve). `--split-plates` is the
SAME AI pass exporting the kept stars/starless plates as edit-ready TIFFs -- NO second enhance run.

**Render model: WB once, per-plate self-stretch.** ONE white balance, solved
on the LINEAR master before the enhance; each plate then computes its OWN background-neutralisation + MTF
from its own pixels -- grafting the master's bg-neut onto a plate double-corrects it into a colour cast
(the original `--split-plates` regression).

**An SPCC fit goes INTO the pixels before the enhance (option B, 2026-10-09; through a line filter too since 2026-12-31).** The order is
SPCC on the linear data, then the deblur, the gradient, the star extraction and the denoise, so every
enhancer sees the colour it will be shown in, and it is MEASURED, not borrowed (the paragraph below).
It is not an order PixInsight prescribes, though the code said so until #1399: PixInsight's SPCC
documentation names none, RC-Astro advises a Correct-Only BlurXTerminator BEFORE SPCC, and common
workflows remove the gradient first, since background neutralisation reads a reference sky. The gradient
after SPCC is harmless for a broadband fit, and measured so below: SPCC's photometry subtracts each star's
local background from an annulus, so a smooth additive gradient cancels to first order; a per-channel
gain commutes with a per-channel additive model; and background neutralisation is still solved after the
enhance, on the corrected pixels. `MasterPostProcessor` solves the balance on the linear
master (the crop where there is one, `MasterPreviewRenderer.SolveWhiteBalanceAsync`) and, where
`WhiteBalanceSolve.ToApply` answers (an SPCC fit, through whatever filter), the canonical program
starts with a `WhiteBalanceStep`: `Image.WithWhiteBalanceApplied` multiplies the gains in about the
pedestal, divided by the largest so no channel is lifted past its level. Every plate the run returns,
and every file written from them, carries `ColourCalibration.Applied` (FITS `WBAPPLD = T`, the gains as
applied), and the renderer, the viewer's document (`AstroImageDocument.IsColourInPixels`) and the display
anchor (`FrameShape.ColourInPixels`) show such a frame with an identity balance and never fit SPCC on it.
The raw master keeps its UNBALANCED pixels and the triple still to apply. The same rule reaches every
host of the enhance: `image sharpen` and the enhance endpoint apply the balance a file STATES
(`MasterPreviewRenderer.StatedToApplyAsync`), the viewer its own SPCC fit
(`AstroImageDocument.PhotometricColorCalibration`).

Why: solved on the ENHANCED master, SPCC read stars the deblur and the denoise had reshaped. Measured on
the Centaurus A master (QHY294 Pro C, IDAS LPS D3, 2026-10-09), against the fit on the linear master
(1.441, 1, 1.585): BlurX alone moved it 5 to 7 %, NoiseX on the starless plate added 18 % in blue, and
the whole enhance landed at (1.416, 1, 2.003), 26 % bluer. Where the gradient correction sits made under
1 % of difference (1.453, 1, 1.587 on the flattened master). `image sharpen` with the balance applied
reproduces the hand-run order to the third figure in the background (R/G 0.360, B/G 0.931).

**SCNR acts on balanced colour only** (`SharpenPipeline`, the `ScnrStarsStep`): it takes green down to
where a neutral star has it, and a neutral star has R = G = B only once the colour is balanced. On an
unbalanced OSC plate green is the strongest channel of nearly every star, so SCNR stripped it from all of
them and the balance applied at render time turned them magenta: the dataset gallery's Omega Centauri,
a whole globular cluster, and the enhanced half of most cards lifted by up to 0.37 in R/G. The step runs
after a `WhiteBalanceStep` or on an input already `WBAPPLD`, and is skipped otherwise (a plate stretched
for display first is the caller's choice, `--dual-stretch`). `image sharpen --white-balance` takes the
SPCC triple `image render` printed for a file that states none, so the gallery enhances in this order too.

The sky-background estimate is a guess about the sky, so it stays a display multiplier and never enters
linear data. **A colour frame naming no filter is taken as unfiltered**, which is the throughput its SPCC
fit integrated. The raw master is untouched either way. **Three colour defects fixed on the SWAN/10P sets, measured in
`docs/plans/comet-integration.md` (colour section):** SPCC's clip test reads the frame's OBSERVED peak
from the pixels, never `MaxValue` (a rewrapped `MaxValue = 1.0` is a display convention; 10P dropped
545 of 545 stars); SPCC's matcher claims each catalogue star ONCE, brightest detection first (a deep
master out-detects Tycho-2); the stacking normaliser anchors every frame on its PEDESTAL
(`Image.Pedestal`), never a pixel statistic (a per-channel MINIMUM let one hot pixel swing a frame's
gain x3.7; absolute normalised levels quoted before 2026-08-27 are in the old units).

**How a master's picture gets its colours is a choice (`tianwen stack --colours`, `--white`; 2026-12-31, #3062).** `measured`: the
SPCC balance and one stretch for all colours. `separate`: each colour stretched by itself, which cancels any balance.
`foraxx`: that, with the two lines taken apart before, the oxygen made as bright as the hydrogen after it, and green mixed anew
of the two (`ForaxxLook`; `docs/plans/narrowband-colour.md`, ADR-18). Left out it is the measured balance where there is one, else
each colour by itself. `--white galaxy|sun` says what the balance holds to be white; left out it goes by the filter, the Sun
behind one that passes lines only. The choice is `StackingOptions.Colours` and `.White`, resolved per master by
`MasterPostProcessor.ColoursForAsync` (a mono master has none, and a master that names a broadband filter keeps its measured
colours when the palette is asked for). It is written on every master (`COLOURS`, `WBWHITE`), and every later picture of the file
follows it. **It changes no linear pixel**, so it is in no stack's key. An enhance is another matter: the white is multiplied into
its pixels, so `EnhanceSettings.White` and `WhiteBalanceSettings.White` are in theirs.

**A star is matched with the catalogue by its distance on the sky, and the catalogue is asked once (2026-12-31).** SPCC, a
light's photometric zero point and the live session's balance match through one routine, `Tycho2ColorCalibration.MatchStars`.
It had a distance of its own, and that took right ascensions for degrees. They are HOURS in every type here
(`WCS.PixelToSky`, `CelestialObject.RA`, `CoordinateUtils.PropagatePm`), so what lies between two stars in right ascension
counted a fifteenth: a star 60" to the east passed for one 4" away. It is `CoordinateUtils.AngularSeparationDeg` now, as
everywhere else. On five finished stacks of real nights, solved with both:

| Scale | Detections | Matched before | Of them too far away | Farthest | Matched now | Red | Blue |
|---|---|---|---|---|---|---|---|
| 2.87"/px | 1197 | 319 | 1 | 30" | 318 | 0.3682, 0.3682 | 1.0321, 1.0321 |
| 5.98"/px | 1342 | 488 | 6 | 7" | 481 | 0.4504, 0.4508 | 1.3711, 1.3711 |
| 5.98"/px | 2483 | 2065 | 19 | 18" | 2045 | 0.4705, 0.4705 | 1.0641, 1.0644 |
| 5.98"/px | 2581 | 2172 | 8 | 42" | 2162 | 0.5018, 0.5017 | 1.0499, 1.0500 |
| 2.07"/px | 945 | 292 | 3 | 52" | 289 | 0.6043, 0.6044 | 0.8943, 0.8943 |

- **No picture looks different.** The fit throws out the stars that disagree with the others, and it had thrown nearly all of
  these out. The zero points move by 0.0012 mag at most.
- **It is worse where the plate solution is poor.** Of detections drawn over the real catalogue 5 to 8" off their places, 1 to 4 %
  were matched with a star 13 to 166" away. None is now.
- **The funnel's middle distance was too small too**: 0.14 to 0.77" on these five, where it is 0.26 to 1.02". Figures of it in
  older documents are of the old distance.
- **Why no test saw it:** each one moved its stars in declination alone. And a test whose WCS stood one pixel off both ways (5.4")
  went on matching 28 of its 72 stars, those that lay near a catalogue star in declination.

A cell of the catalogue is a square degree, so hundreds of detections share the hundreds of stars in it. Each detection looked all of
them up, in each of the three passes. `NeighboursOf` looks a star up once and hands the passes what lies near each detection: the
matching of these five takes 5 to 44 ms on a laptop instead of 58 to 338.

**A balance measured from the stars through a line filter is a measurement and is shown** (ADR-14 of
`docs/plans/narrowband-colour.md`, which has its error and what it is not). Until 2026-12-31 it was fitted, written on the
master and then cancelled by stretching each colour by itself. What is still refused behind such a filter is a balance GUESSED
from the sky (`WhiteBalanceSolve.ColourIsAGuess`, `ResolveAuto` under the stretch pipeline). **Per-star spectra would make it
better and are BLOCKED on data, not maths** (Gaia DR3 `xp_sampled`, ADR-3): a Pickles SED is a spectral type average and cannot
tell Ha absorption from emission over 3 nm. **Naive HOO is rank-deficient** (`G = B = OIII` renders uniformly
teal by construction). Algorithms + seventeen ADRs: `docs/plans/narrowband-colour.md`.

**The filter-curve matcher must never answer with a brand, nor a MORE SPECIFIC product.**
`FilterCurveDatabase` matches by token overlap over 183 curves; three gates -- a two-token
(BRAND+CHANNEL) key must be covered in FULL, an unmatched token absent from every other filter name
refuses the match (by document frequency, not a stop-list), and a two-sided token difference refuses
it (a ONE-sided difference still resolves, e.g. `Baader R CCD 31mm`). Re-run
`ReportKnownLightPollutionFilters` after every added curve. Seven standalone light-pollution curves
are ours, digitised via `tools/digitize-filter-curve/` (the **`digitize-filter`** skill); the
`L-eNhance` tri-line (Hb 486.1) trap, gate table and coverage: `docs/known-limitations.md`.

**A QE curve keys on the DIE; the crop fallback's geometry keys on the CAMERA.** Opposite answers to
what looks like one question, and both are right: silicon sets quantum efficiency, so an IMX585 is an
IMX585 in a ZWO or a Player One body, while ACTIVE AREA differs between them (ASI585MC Pro 3840x2160
against Uranus-C 3856x2180), which is why `SensorGeometry` is keyed the other way. A product name
reaches its die through TianWen.DAL's `SensorModelNames` (longest key wins, the Antares guard, the
not-keyed lines such as Player One Apollo); `FilterCurveDatabase.TryMatchSensor` asks it first and,
when it names a die, that die's answer is final. Tianwen keeps only the die-to-curve step (a
two-entry table for IMX462 and MN34230, whose curves are not named by the bare die) and the
substring and digit fallbacks for names DAL does not know. A new product is keyed in TianWen.DAL,
never here. **A wrong alias is worse than a missing one**: missing falls back, wrong applies a
confidently incorrect QE to a colour calibration. So a token that is a substring of another word is
qualified (`aresc`, not `ares`, which lives inside "Antares"), an ambiguous product line gets no key
at all (Player One Apollo is IMX428 OR IMX432), and **a vendor's marketing name is read off the
vendor, never recalled**: Artemis is the IMX492, not the IMX533 its stablemates Ares and Saturn use.

**Zero-pedestal render (do not regress).** Shadows derive from the pedestal-SUBTRACTED median -- a
no-op on raw masters, but an enhanced (GraXpert-flattened) master needs
`MasterPreviewRenderer.WithZeroPedestal` or subtracting the floor explodes or blacks out a drizzle
frame.

**Unified display render** (`MasterPreviewRenderer` + `StretchSolver`, CPU-only, in `TianWen.Lib`) is
driven in-pipeline by `MasterPostProcessor`. **The CLI renders nothing** -- it only sets
`RenderPreviewPng`, writes EXR, and prints the SPCC summary; the viewer forwards to the same
`StretchSolver`. **Two opt-in DISPLAY stages** (`--saturation`/`--contrast-boost` via `Image.MaskedBoost`,
and `--output-format uhdr`) touch **only the display raster**, never the linear masters or split-plate
TIFFs; **never apply the mask primitives to a LINEAR master** (the luminance mask degenerates to ~0).
**Stellar-sharpen is opt-in** (default OFF) and **hard-skipped when a deblurrer is live** (BlurX already
tightens stars; the SAS sharpener turns tight cores into square white blocks):
`docs/plans/rc-astro-enhancers.md`.

**CLI flags + viewer Enhance action.** `--ai-backend auto|rc|tianwen` (`sas` removed 2026-09-26, `n2n` renamed `tianwen` 2026-10-09) + tuning flags parse through the
shared **`EnhanceOptions.TryParse`** (also used by the server endpoint) into an immutable
`EnhanceOptions` -- no mutable settings singleton, so parallel enhances cannot tear. `tianwen-fits`'s
Enhance action runs off the render thread via `ViewerController._enhanceTask`; the GUI has no
document-viewer tab yet. **Server enhance endpoint:** `POST /api/v1/image/enhance` + `GET .../status`,
single-flight, tied to `ApplicationStopping` not the request: `docs/architecture/hosting-api.md`.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Deep-Sky Stacking + Enhance Pipeline (`TianWen.Lib.Imaging.Stacking`) (from CLAUDE.md)

- **A bad-pixel mask judges a photosite against its same-colour NEIGHBOURS, never a frame-wide level** (a warm sensor
  corner is dark current, `BadPixelDetection.ExcessOverNeighbours`), and **the lights' map also takes a weak, persistent
  vote** (`BadPixelAccumulator.WeakOutlierSigma`): a pixel 2 sigma warm in every sub is a defect a per-sub test never
  sees, but a frame votes only where the photosite stands ALONE (`Beside`, its immediate neighbours of every
  colour), or a faint star that barely moves is masked. **The autocrop is clipped where the coverage plane shows
  absence** (`MasterAutoCrop.Scan` under `MasterAutoCropRule.ForStack`, #2291).
- **A master flat repairs what is not the light path, while its frames are in hand** (`FlatDefects`, inside
  `MasterFrameBuilder.BuildFlatMaster`): a group of photosites over 10% off its own colour's 7x7 neighbourhood takes its
  neighbours' median when it CHANGED across the run (`TransientSwing`, from `MinFramesForTime` frames) or MOVES light (a
  photosite brighter than its neighbours beside one darker: a lens; dust only darkens, a responsive photosite is bright
  alone). A steady defect keeps the flat's value. **The flat recipe is in `InputSetFingerprint` (`FlatRecipe`)**, so a
  change to it rebuilds cached flats. **Behind it, the master's remaining defects are masked and no known defect is a
  star** (`BadPixelDetection.BuildMaskFromMasters`, ONE call for the stacker and the dataset registrar;
  `FrameRegistration.FindStarsAsync(knownBad:)`): a defect sits where it sits in every sub AND the reference, so as a "star"
  it registers a sub at the identity. Condensation in the SV605CC flats of 2026-10-17 did that to 52 of 154 subs.
- **A stack that demosaics repairs the sensor's known defects in every frame first, and a warm dark masks its hottest
  photosites, not none** (#453, 2026-12-27). A photosite of the map takes its own colour's median beside it
  (`BadPixelDetection.WithMaskedFromNeighbours`) before the demosaic, in the one step both pipelines share
  (`FrameRegistration.AdoptOntoCanvasAsync(knownBad:)`), in the strip-wise strategy's own decode and in the sub that the tiler
  warps again (`WarpedSubSource`); a drizzle leaves it out of its deposit, as before. Until then only the drizzle read the map,
  on the ground that a clip across the frames takes an outlier out. It cannot where the sky hardly moves between them, for no
  frame disagrees: the comet 12P of 2024-06-23 (21 subs, 16 of them at one pointing) kept some 430 coloured dots, the Rosette of
  2021-12-31 (11 subs that never moved) 1,963, of which 1,948 are photosites with over 1,600 ADU of dark current, the hottest
  hundredth. That second map was empty besides: the camera has no cooler, 13.7 % of its photosites stood over eight sigma of the
  dark's own noise, and past 1 % (`DefaultMaxMaskedFraction`) a map masked nothing. Now the threshold is raised to where 1 % is
  left. Of the dataset's 138 stacks eleven, of nine nights, had a dark and a map of 0 to 29 photosites, all of cameras without a
  cooler; a cooled camera's map holds some 20,000.
- **Both votes of the lights' map measure a photosite by the grain of the ground it lies on, and count it only where it stands alone** (`SubplaneGrain`, `GrainBlock`,
  `Beside`; 2026-12-27). By the dark sky's grain alone a bright nebula is full of outliers that have nothing wrong with them: the maps of two nights of Orion and one of the Large Magellanic Cloud held
  29, 123 and 41 of a thousand photosites on the brightest 500th of the frame and under 1 on dark sky. So both bars grow with the light round the photosite, as a photon count's grain does, one slope a lattice, read off the frame itself, and then by what is left of the
  grain round it. And the edge of a burnt-out star passed the strong vote, which had no guard, wherever the night moved by less than such a star is wide: 1,027 photosites of the
  Large Magellanic Cloud of 2021-12-29, 99.6 % of them on stars. An outlier now votes only where its eight immediate neighbours are off by no more than noise is, or than a tenth of what it is itself.
  Judged by the night's own dark, which the lights' map never reads: that night's map held 8,424 photosites with 4,942 known to the dark and holds 4,290 with 4,236; Orion's of 2022-12-03
  went from 4,506 with 768 to 762 with 744.
- **Whether a night moved is asked of how many of its frames show the sky in one place** (`BadPixelAccumulator.InOnePlace`, within 2 px, at the frame's middle, corners and sides), never of how far
  they spread. A few frames far off, or two clumps, spread far while every star stands on one photosite in half of the frames. The lights' own map of bad photosites asks it.
- **A colour camera's lights are drizzled where hardly a cell would hang on one photosite** (`DrizzleCoverage.Of`, `DrizzleFeed.ThinShare`, at most one in a hundred, `DrizzleStrategy.MostThinlyCovered`; asked for by name they always
  are; 2027-01-01, #2787) **and red and blue would come from at most 0.35 px beside its middle** (the next point but one). A cell's red comes from one photosite in four, so lights that lie on each other feed it from the same one: a defect there is a hole or a dot, and the four cells of the mosaic are drawn from
  unequal parts of the lights. Of the dataset's 138 stacks the Lobster of 2022-05-29 (21 subs within a pixel) had 6,085 pixels without data inside the picture, and red's coverage ran from 1.9 to 10.6 over
  the four cells. So of the photosites that reach a cell the best is taken away, and the others have to give it a tenth of one's light. That is worked out from the lights' places before any is added up, at 15 by 15
  places of the canvas. Until then the question was how many show the sky in one place, at most 0.4 of them, and it refused most small nights with ordinary dithers though every cell was well fed: of drawn nights of 5, 6, 8 and
  12 lights dithered by 3 px it let 25 to 56 % through, where this one lets 94, 99, 100 and 100 % through, and 0 to 7 % of those that only drift by up to a pixel. Those are demosaiced, with their known defects repaired
  first, and the log says what kept them from a drizzle and which demosaic they got (`[drizzle] not used`). **All of a dataset session's masters are drizzled or none**, the one that is fed worst decides.
- **A cell shows how bright it is at its middle, though its light comes from beside it** (`DrizzlePlaces`; 2027-01-01, #2787). A drizzle's cell is the mean of the photosites that reached it, each where it landed. Few lights,
  or lights in a few places, feed a cell from one side and its neighbour from another, each colour from other sides again: on a smooth sky nobody sees it, at the edge of a star single pixels came out purple, green or red, and
  beside a steep glow there was a grid of dots. So two sums more are kept for each cell and colour, of how far its drops lie from its middle, across and down, weighted as its light is and of the same samples (what the outlier
  test left out is in neither). After the divide the cell's light is carried back to its middle by the slope there: of the plane that fits it and the four cells beside it best, each standing where its own light comes from.
  - *It is the same linear sum of five cells whatever they hold*, so noise stays noise: a fiftieth of its variance goes where the way is a quarter of a cell. A cell at the edge of the picture or beside a hole, whose slope is
    known less well, is put back only where that adds no more than a fifth to its variance. A cell that `FillEmpty` filled has no place of its own and stays as it is.
  - *What it does*, on drawn stars, 2.4 to 3.9 px wide, with the places of the lights of 29 nights of the archive (which the log of the October 2026 bake holds; no photo was opened), root mean square over the pixels round a
    star, in percent of its peak, for red, green and blue: 2.81, 1.41, 2.88 before, 1.23, 0.66, 1.37 now, and 1.81, 0.78, 2.11 for held MHC. With the slope of all eight cells round it 1.32, 0.71, 1.44. A glow as steep as the
    one round Orion's core, drawn without noise, was off by 1.7 % of its light in red and blue with 6 lights, and by 0.15 now.
  - *What it cannot do*: it goes by a slope, and where the light is curved a cell that is fed from both sides still shows more or less than one that is fed in its middle. That is left where a night lies in two or three places.
  - The sums are the processor's and the card's alike, to the bit; putting the cells back is done once, by the processor (`PutBack`), for a canvas that comes in strips too. The planetary drizzle does not do it.
- **How far beside the middle that light may come from is asked before a stack is drizzled unasked** (`DrizzleFeed.OffMiddle`, at most 0.35 px, `DrizzleStrategy.MostOffMiddle`), for what is left at a star after the cells are put
  back grows with it: 1.4 % of its peak in red from 0.25 to 0.35 px and 2.1 % beyond, where held MHC stands at 1.7 and 2.1 and makes the whole star up to 11 % too bright besides, green most, which a drizzle keeps to a tenth of a
  percent. To the eye a drizzle's stars are as they should be up to 0.31 px, and have single pixels of another colour from 0.36 on. The question is asked of the root mean square over the cells, by the same places as the one
  before. 5 lights of an ordinary night lie at 0.33, 10 at 0.20, 30 at 0.13. Of the archive's 68 nights of 5 lights and more 65 lie under the limit, three at 0.40 to 0.44. Until each cell was put back to its middle the limit was 0.25.
- **Every light goes into a drizzle at the contrast that its stars show, and counts by its noise there** (`SharedContrast`, `FrameContrast`, `Image.BrightnessOf`; 2027-01-01, #2787). A drizzled light's sky has to go onto the
  stack's level, and one factor did that for sky and starlight: the level over the light's own sky. But a night's sky changes far more than what gets through it: over the 31 lights of Orion's night of 2022-12-03 it fell by 17 to
  20 %, and the stars and the nebula stayed as bright within 5. The last lights went in with a fifth more contrast than the first. Where every pixel is a mean of all lights nobody sees that. In a drizzle neighbouring
  cells are fed by different ones, and that night's lie in three places: the four cells of the mosaic's pattern stood 50 below and 78 above their surroundings in the nebula's core, a grid of dots.
  `LocalSky` takes such a difference off wherever the ground is smooth, and leaves the steep blocks out, which are the brightest. Added up again from the 31 lights the same dots came out (blue 11.4, in the stack 11.3), and
  with one contrast a quarter of them. So the sky goes onto the level by an offset, and what stands over it is multiplied by what makes the light's stars as bright as the others show them.
  - *How much of the starlight a light shows* is read colour by colour while it is measured: up to 1,000 stars that stand alone and are not burnt out, each added up out to one and a half of the light's half-flux diameters over the sky in a ring
    round it. The lights are compared on the canvas, by the stars that lie on each other within 1.5 px, at least 12, first with the light that has the most and then with all that are known, so it reaches along a mosaic.
    The sums are divided and not a mean of ratios taken, each star held to 4 sigma of the others. Over those 31 lights that says a share to 0.5 % in red and green and 0.9 in blue; 100 stars
    say it to 0.8 and 1.2, and all stars alike instead of by their light to 1.1 and 1.7. A colour that says it to no better than 5 % takes the share of all three together, and a light with too few stars in common goes by its sky, as before.
  - *And it counts* by one over the square of its sky's noise at that contrast (`IDropLevel.Counts`, a drop's area is multiplied by it, in both drizzles and on the card alike), with a mean of 1. The one factor had done that by the way: under a bright sky it was small. With one
    contrast and all lights alike a stack of which one half was taken under three times the sky of the other would be an eighth noisier. So a stack's coverage is in average lights now.
  - The manifest records each light's shares (`ManifestFrame.Starlight`), and a run that takes its lights from one takes them from there: its plates may have no stars, and what a star remover leaves of one is not a star. An older
    manifest has none, and then the sky says it. The bake's own drizzle, which scales nothing, is as it was. The log says how far the lights lay apart (`[contrast]`).
- **A night that no dark can be subtracted from takes its map of hot photosites from another dark of its camera, whatever that one's exposure, gain and
  temperature** (`CalibrationResolver.BestDefectDark`, `GroupCalibrationChoice.DefectDark`; #453, 2026-12-27). It is never subtracted, and such a night is not
  drizzled for it. The Seagull of 2022-02-05 (240 s at -10 C, no dark that fits, two pointings 6 px apart, too near each other for the lights' own map) had no map at
  all: of the 498 coloured dots of its stack 321 lay on photosites that the camera's other darks hold, 56 would by chance. Any of them would do: each of the camera's 23 darks, of 2022 to 2026,
  held at least 299 of the 321, but for two of under a second. Those with one to six times the lights' heat held 309 to 320, so the one nearest to twice their heat is taken, exposure and
  temperature together, a year between them counting as a fifth of a doubling. A dark whose camera is not named is not taken, nor another camera's. Which one it was stands in the
  provenance (`CalibrationProvenance.DefectDark`), and it is a part of the session's digest.
- **A photosite goes bad from one day to the next, so the map asks a dark taken after the night too** (`CalibrationResolver.IsAskedAcross`, `DefectDarkAcross`; #3004): beside the dark
  that is subtracted, or stands in for one, where the first is from more than three days before the night, the best of those taken after it. It is never subtracted, and only one with a quarter to
  sixteen times the lights' heat, exposure and temperature together, is asked: a much shorter one shows too few. The Prawn and the Lobster of
  2022-05-29 and the Rim Nebula of 2022-05-24 have no dark of their own. The camera's darks of January and March hold nothing at 51, 56 and 46 places where their stacks have a dot, up to 1,400 noises
  high; the one of the 29th of July holds 147 of the 153. Those nights hardly moved, so no clip and no map of the lights' own could find them. A photosite that went bad after the night is masked for nothing,
  which costs a frame one photosite of its own colour beside eight others. The reverse is not asked: beside a dark from after the night, an older one holds none that was bad on the night and that the
  later one lacks. A dataset build and `tianwen stack` ask through the same method.
- **A masked photosite that a star lies on keeps its own value, as far as the photosites beside it bear it out** (`keepStars`, `OnAStar`; #453,
  2026-12-27). Its own colour's median comes from two photosites off, where a small star has no light, so it takes the star's top off in that one
  colour. Under a sky that moves that is another star in every frame; on the Rosette above it was the same one eleven times, and 324 of its 7,584 stars lost
  a fifth or more of one colour, 140 of them over 60 %. So the eight photosites beside a masked one, of the other colours on a mosaic, are asked: where their middle one stands
  over its own surroundings by more than one noise (read by blocks of 64 px, for beside a star the nearest ones are its wing), a star is there. The photosite's own value then stays
  up to seven times that height, and is taken for three times where it is higher, which only a photosite does. Measured on good photosites of that night with a hot
  one's rest put on them: half of the star tops of 30 to 100 noises come back within 1 % and 8 % of their height, nine in ten between 17 % too dark and 18 % too bright; the
  plain median loses all of it. Plain sky keeps the plain median, for a bounded value runs dark there, and so does what star detection reads.
- **What lies on the sensor for a part of a run (dew) has no data in the lights that show it** (`SensorDroplets`, `Calibrator.Covered`; #2573, 2026-12-28). The M42 of 2022-12-03 had
  thirty-seven droplets on the sensor, each a small lens: a black ring of 6 to 26 photosites about a bright middle. Sixteen of its 31 lights held them over the same sky, so no clip could tell, and the
  stack had seventeen black rings, up to 200 noises deep. The measure pass lists what is dark on each light (`PatchesOn`): darker than its darkest sky and than what a tenth of its surroundings
  lie under, for a ring on a bright nebula is no darker than plain sky. It asks the means of nine quads of photosites, and the quads themselves for the smallest, whose ring is one quad wide: no mean is
  dark there. A quad counts from 88 % of the light round it on, and is asked once more from 70 %, for beside a steep slope of the nebula the paler quads run on into it. With 70 % alone the smallest, 8 photosites
  across, was listed on the first of the four lights that show it as it dries, and a tiny ring stayed (2027-01-02). Once the lights are registered they tell together what of it is on the sensor (`OnTheSensor`). It has at most about a third of the light's darkest sky, on two lights or more: the glow of our own air is
  before every cloud, so nothing in the sky is as dark, and the ring of a droplet has a twentieth. Or it stays there while the sky moves
  on; or it comes or goes while the sky stands still, on lights whose sky is not so bright that it would hide a cloud. And the lights that look elsewhere do not have it at its place on the sky. A dark
  cloud does none of these, nor does M42's own dark bay. One other light that shows the sky is enough, with the grain of one light: as long as two were asked for, a stack of that night kept thirteen black rings, for
  of the seventeen lights it takes by itself one alone looks elsewhere (2027-01-01).
  **A droplet goes whether another light shows its sky or not** (`SensorPlace.TakesMostOfTheLight`: on one of its lights half of the light or more is gone; 2027-01-02). Nothing of that sky is to be seen through it, and its bright
  middle is light from elsewhere, so a hole is better. One of the thirteen had stayed, for the light that looks elsewhere has another droplet half over its sky. A stack has no data where no light shows the sky, and says so by NaN, also one
  that is not drizzled, which wrote 0 (`CoveragePlane.MarkWhereNoLightReached`; `[dew]` in the log counts every pixel inside the picture that lacks a colour, a drizzle's unfed cells too). A colour has no data by itself, so each strategy counts its colours apart. Whoever reads a stack fills that (`Image.FillInteriorHolesInPlace`): each pixel of a hole is the mean of the eight round it, so a slope
  of the sky goes on through it and the grain of its rim does not run into it. The dataset's tiler fills nothing, so the dataset build fills its masters before they are tiled. In a mosaic the other panel gives the sky where it reaches.
  **A paler shadow stays where no other light shows its sky**, for that can still be seen through it: dust in a run without a flat. All of the place has to be shown, with nothing else on it there, and what counts is the sky that most of
  the lights with the shadow hide: near an edge of the sensor the light that looks elsewhere hides a sky that only it reaches. In a drizzle it also stays where the lights that show the sky have their photosites on the very middle of
  cells, as the reference's own are, for that is red for one cell in four (`SensorPlace.IsReachedByADrizzle`, `DrizzleCoverage.ReachesEveryCell`). And where a run is also integrated in parts (the halves and flip sides of a dataset's
  session, the panels of a mosaic), every part that holds it has to show the sky by itself. From there on the run's calibrator carries the places, so every strategy, the tiler's lights and the comet's core have it: each light is asked for itself, for a droplet fades, and has NaN there before anything is demosaiced, as long as what is left of it can be told from the noise. **Where
  nobody can tell, the place goes too, if many others show that sky** (2027-01-01, #2787). After the telescope had moved on, one droplet of that night lay before the brightest flank of the nebula, beside the dark bay. Its ring took 39 % of
  the light there at first and 15 % on the seventh light, and was brighter than the bay all the same, so nobody saw it: the stack had a small star there with a ring of coloured dots, and no star is in the sky. So a light says one of
  three things of a place. It shows something: darker than a tenth of its surroundings. It shows nothing: a rest of a tenth would be seen, each quad taken together with the one across the place, so that a slope counts for nothing. Or it
  cannot tell, because its sky is too uneven there or its noise too high, and then it has no data there as well, where of each integration a quarter of the lights and more show the sky that any of them has there, with photosites that
  nothing lies on, and reach every cell of a drizzle (`SensorPlace.IsGivenUpInDoubt`). On a crop of that night's 31 raw lights the first 16 show that droplet and the others cannot tell, and in the stack the nebula goes on where the star was. A star
  remover reads whole frames, so its plates are made without, and lose the same places when they are stacked. A run without dew is stacked as before, to the bit.
- **A light loses as much of its dark's unevenness as it has** (`DarkWarmth`, `Calibrator.Warmth`; #455, 2026-12-28). A photosite that is warm in the dark stands over its neighbours by its dark
  current, which roughly doubles with every 6 degrees and grows with the exposure. No header has to say how much of that a light has, and no bias is needed: what a photosite has over those of its own colour
  beside it knows no offset, in the dark or in the light, so the light is asked. By classes of what the dark's photosites have over their neighbours, each 2.5 times the last (the warmest grow slowest
  with the temperature), up to 20,000 of each say by their clipped mean what part of it the light has, and that part is subtracted; the dark's level and glow are, as ever, whole. On the Large Magellanic
  Cloud of 2021-12-11, taken at 15 to 17 °C with a dark of 26, a light had 0.1 to 0.3 of its dark's warmth. With the whole dark 27,000 to 32,000 of the 2.9 million red photosites and as many blue
  ones lay five noises too low in every light, and now 85 to 136; the mean of six lights has a quarter less grain (119 to 91 counts in red). The first class is what does not stand out in the dark: there the part says how much of the
  dark's grain is the camera's own pattern, which is in every light and goes, and how much is the few darks' noise, which is in none and stayed in the stack before. A dark with fewer than 500 warm
  photosites is subtracted as it is. It takes 60 ms a light of 12 million photosites, and 4 s once a dark. Which dark a light gets is not touched by it: the exposure band that keeps mislabelled dark flats
  out stands (`CalibrationResolver`), and so does the bias that scales a dark's level where the bake has one.
- **A light's `CALSTAT` is a read guard** (#466, `PreCalibration`, `ImageMeta.PreCalibrated`): a correction its own
  software already applied (B, D, F) is never applied again, in the bake (`CalibrationResolver.Choose`) or `stack`;
  the provenance records the letters (`CalibrationProvenance.PreCalibrated`), so such a session reads calibrated.
