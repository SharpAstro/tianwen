# The stretch pipeline: CPU/GPU mirror, link modes, white balance

The subject in full. `CLAUDE.md` keeps only the rules; this file carries the reasoning and the
measurements behind them. Companions: [`stacking-render-pipeline.md`](stacking-render-pipeline.md)
(sections 5-6, the unified solve and the per-pixel CPU order) and
[`../known-limitations.md`](../known-limitations.md) (the auto-stretch that cancelled its white
balance, and the CPU/GPU drift note).

## Two implementations, one set of uniforms

The pipeline runs in two parallel implementations that must produce visually equivalent output for the
same `StretchUniforms`:

- **GPU**: `TianWen.UI.Shared/Shaders/image.frag` (loaded by `VkFitsImagePipeline` from the baked
  `Shaders/spirv/image.frag.spv`): `stretchChannel` (per-channel) + the Luma branch that mirrors
  `StretchLumaPixelCpu`; used by the live FITS viewer.
- **CPU**: `Image.StretchChannelCpu`, `Image.StretchLumaPixelCpu`, `Image.ApplyHdr`,
  `Image.ApplyCurveLut`, `Image.ApplyBoost`, `Image.ApplyFinish`, and the per-pixel kernel `Image.StretchedPixel`, which runs all of them in order.
  `Image.RenderStretchedRgba` (8 bit) and `Image.RenderStretchedRgba16` (16 bit) are its two writers and only
  quantise, so a new stage goes into `image.frag` and the kernel and nowhere else; `StretchRenderAgreementTests`
  holds the two writers to agree exactly. Used by `ConsoleImageRenderer` (TUI Sixel) and tests
  (`StretchTests_NewPipeline`). Never uses the GPU.

Pipeline order in both: pedestal subtract -> bg neutralization -> WB -> shadow/rescale -> MTF ->
luma blend -> background reduce -> dust lanes -> curves (LUT or boost) -> HDR knee -> finish -> normalize -> clip -> star screen. Per-channel for
Linked/Unlinked, luma-Y'/Y for Luma. Where Y'/Y would take a channel past 1, Luma keeps the pixel's luminance and pulls its
colour toward the grey of it until the largest channel is 1 (`Image.ClipKeepingLuminance`, the shader's
`clipKeepingLuminance`, #2627): holding the hue there instead (one scale capped at 1 over the largest channel) drew a pixel at
Y over its largest channel, a figure of its colour alone, so a star core bluer than its rim drew darker than the rim. A star
split's screened stars clip the same way, and so does what the tone takes past 1, a bright colour under more saturation or under the
normalise. There the two had each a way of its own until 2027-01-01: the kernel scaled the pixel down by its largest channel, the
shader cut that channel off, up to 31 of 255 apart, so a bright coloured spot was another colour on the screen than in the saved file.
Two parity tests had seen it and had been given wider bounds for it, as a difference that the finish magnifies. The step `saturate`, the
terminal's viewer and the PNG that `image sharpen` writes of a stretched image clip this way too, or a saved image would not have the
colours the Tone popover shows.

**The finish is the Affinity masked contrast boost and saturation, as ONE stage of the stretch**
(`StretchUniforms.FinishContrast` 0 to 1, `FinishSaturation` 1 = off; `Image.ApplyFinish` and the shader's
`applyFinish`, held together by `GpuMatchesCpuForTheMaskedFinish`). Its mask (`Image.FinishMask`) is read per pixel
from the STRETCHED luminance against the post-stretch background (the boost's `curvesMidpoint`): zero on the sky,
full a quarter of the way to white, easing out over the last fifth below white, so the sky's noise and the star cores
are left alone. Contrast is a smoothstep S-curve on the luminance between the background and white, the colour kept;
saturation then moves each channel away from the new luminance. The viewer's Tone popover (Contrast, Saturation),
the CLI's `image render --contrast-boost --saturation` and the stacking preview (`stack --contrast-boost
--saturation`, `MaskedBoostOptions`) all drive this stage, so no host has a masked boost of its own: the separate pass
that boosted the finished 16-bit buffer through a blurred percentile mask (`Image.MaskedBoost`) was removed with it.

**The viewer neutralises the background by default, min pivot after the white balance, as the headless render
always has.** A white balance levels the stars, not the sky behind them; shown Linked with the sky left coloured, one
channel's background sits below the shared shadow point and clips once a denoise has shrunk the noise (the enhanced
L-Quad Sculptor master, its SPCC triple in the pixels, rendered as a flat cyan field). And a balance already IN the
pixels (`AstroImageDocument.IsColourInPixels`) counts as an active calibration for Auto, so the frame renders Linked,
as the headless render resolves it; Unlinked, each channel's own curve undid the balance.

**One colour chain, every step always run, an identity where it has nothing to do** (the owner, 2026-10-22: "a more
uniform pipeline, not a mess of if else"):

- **The balance has ONE source, the document's calibration.** A file that STATES an SPCC fit (its `WB*` cards, written
  by the stacker that fitted it) carries it from the moment it opens (`AstroImageDocument.AdoptStatedBalanceAsync`,
  popover "SPCC, from the file"), exactly as a fit made in the viewer does, through a line-selective filter too
  (`docs/plans/narrowband-colour.md`, ADR-14). The calibration is ON by default (`ViewerState.ColorCalibrationEnabled`), so
  such a master opens as the CLI renders it, and the enhance bakes in what is shown (`EnhanceActions.EnhanceWhiteBalance`):
  the calibration on display, when it was measured from stars, and nothing when it is switched off.
- **What it holds to be white is a choice** (`ColourWhite`: an average spiral galaxy, or a star like the Sun; card `WBWHITE`,
  absent is the galaxy). Asked for by a person, else stated by the file, else by the filter: the Sun behind one that passes
  lines only. Another white looks at no star again (`Tycho2ColorCalibration.WithWhite`, `MasterPreviewRenderer.AgainstWhiteAsync`).
  In the viewer it is two buttons in the colour popover, there only where the balance on show was measured from stars and is
  a display multiplier (`AstroImageDocument.CanChangeWhite`): an enhanced picture has it in its pixels, its stars included.
- **The enhance's background stage is the gradient AND the level.** The gradient correction flattens each channel about
  its OWN level, by design; right after it the sky is levelled IN THE PIXELS on every colour frame
  (`Image.WithBackgroundNeutralised`: each channel raised by an offset to the brightest channel's sky, so the colour above
  the sky is kept and no sample drops). A sky already level takes a zero offset.
- **Every stretch mode neutralises, then balances, then curves**, Luma included: its branch skipped the neutralisation,
  and its curve was solved on a luminance measured above its own pedestal while the pixels measured it above the
  per-channel pedestals (`StretchSolver`'s Luma branch now solves in the pixel path's coordinates).
- **Luma keeps a pixel's colour ABOVE THE BLACK POINT** (the curve's shadow), not above the pedestal: measured above the
  pedestal, the sky every pixel of a galaxy shares diluted its ratios to grey. On the enhanced L-Quad Sculptor master the
  core reads R 0.0018 / G 0.0014 / B 0.0011 over its levelled sky, an orange Linked crushes to white near the top of its
  curve and Luma now shows.
- **An auto stretch is sized by the data's real noise, not by what a denoiser left.** Every enhance stamps how many times
  quieter it left the frame (`ImageMeta.NoiseReduction`, FITS `NOISERED`, the mean noise in over the noise out,
  compounding over earlier enhances), and every solve multiplies the frame's measured MAD back by it
  (`StretchSolver.ComputeStretchUniforms`' `noiseScale`: the viewer, a reopened file, the headless render, thumbnails).
  The preset (`(0.2, 2.8)`) and the user's choice of it are untouched; only the noise the black point is sized by
  changes. Without it the enhanced Sculptor master solved to midtones of 0.000127 (MAD 6e-6, a fifth of its pre-denoise
  noise) and every pixel above the sky went toward white, its colour noise with it. A frame no enhance touched carries
  no card and stretches exactly as before.
- **An enhanced frame keeps its star split for the render** (`AstroImageDocument.StarSplit`, #1771): the enhance's
  starless plate is the picture every display lever acts on (not held: it is the recombined picture less its stars, made as it
  is uploaded), and its stars plate is kept LINEAR and stretched as it is
  drawn by the CLI's colour asinh (`Image.AsinhStretch`, `Image.AsinhLumaScale`: every channel times the one factor its
  Rec.709 luminance gives, no black point, unclipped) at the Tone popover's Stars dial (`ViewerState.StarStretch`, carried
  in `DisplayRendition`, `image render --star-stretch`). **The dial is PixInsight's ArcsinhStretch stretch factor, the
  curve's slope at black, never the beta**: `StarSplit.BetaFor` solves `beta / asinh(beta)` for it, on a log track from 1
  (the identity) to 1000, PixInsight's own maximum and the default (`StarSplit.StarCurve`, beta 9,893). The beta of 300 it
  replaced is a stretch of 47: on the enhanced Sculptor master it drew a median star 6 levels above the sky where the
  picture before the enhance drew it at 55, and the field's stars above three sigma of the sky fell from 5,045 to 2,252;
  at 1000 they are 5,895 (250: 4,026, 500: 5,209, 2000: 6,053, measured through `image render --viewer --enhance`).
  **The arcsinh is one of two methods** (`StarStretchMethod`, the Stars section's choice, `ViewerState.StarMethod`,
  `image render --star-method`), since one curve or the other suits different optics: SETI Astro's Star Stretch,
  `3^amount x / ((3^amount - 1) x + 1)` on each channel alone (the MTF at `1 / (3^amount + 1)`, measured against SETI's
  own exports to an rms of 0.002), at its own Amount dial (`ViewerState.StarAmount`, 0 to 8, default 5, `--star-amount`).
  The method goes to the shader in `lumaWeights.w` and the curve's parameter in `finishParams.z`
  (`ScreenedStars.CurveParameter`: the beta, or `3^amount`). Either way the magenta is taken out first (`ScreenedStars.Demagenta`,
  green up to the lesser of red and blue: SCNR maximum-neutral on the inverted pixel, #1777), saturated about its
  luminance by the Stars section's Colour dial (`ViewerState.StarSaturation`, default `StarSplit.StarSaturation`, 1.6,
  `lumaStretch.w` in the shader) and clipped keeping its luminance (`Image.ClipKeepingLuminance`, the shader's
  `clipKeepingLuminance`, the same clip as Luma's: a core past the top gives up only as much colour as it must, where scaling
  the whole pixel down by its largest channel drew a core bluer than its rim darker than the rim, #2627), then screened
  over the stretched result after the
  normalise (`ScreenedStars.Display`, `Image.ScreenStars`, `a + s(1 - a)`; the shader samples the
  plate from descriptor set 2, a 1x1 placeholder when a frame has none, with `finishParams.z` the beta, 0 for no split,
  and `.w` one over asinh of it). The beta is a uniform, so the dial costs no re-upload and the plate is held once. **A
  per-channel curve is the wrong one for stars**: StarStretch (the CLI's default) runs each channel into the top of its
  curve on its own, which whitened every core; the asinh keeps a star's colour to its core, chosen by eye on the enhanced
  Sculptor master against StarStretch 2 and 3.5 and betas 100 and 1000 (#1773). The stars take no OTHER display lever,
  which is the point: one curve over the recombined frame lifted every star's wings with the faint signal, the blue rings
  round the Sculptor's bright stars (#1771, #1772). The document's own image stays the recombined master
  (statistics, star detection, what Save writes as FITS); a saved PNG composes as the screen does. Held by
  `StarSplitRenderTests` and `GpuMatchesCpuForTheStarScreen`. In Luma mode the producer always populates BOTH
`StretchUniforms.LumaStretch` (scalar Luma MTF params) AND per-channel `Shadows/Midtones/Rescale`
(linked branch params) so the shader can blend between them via `LumaBlend`.

A new pipeline stage (saturation boost, denoise, ...) is wired into BOTH the GLSL shader AND the CPU
helpers. A stage that only exists in GLSL is a regression for the tests and the TUI.

**Luma mode's provenance: SetiAstro's PixInsight "Statistical Stretch" script.** Stretching one
scalar luma value and rescaling R/G/B by the stretched/raw ratio (rather than stretching each
channel independently) is a direct descendant of that script's approach, along with `LumaBlend` and
the Luma-weighting options below. The shipped `[x]` items and their provenance notes live in
`docs/todo/imaging.md`'s "Learnings from PixInsight Statistical Stretch (SetiAstro, v2.3)" section;
see [`pixinsight-parity.md`](../plans/pixinsight-parity.md) for the indexed cross-reference (this
architecture doc previously carried none, which is the gap that doc exists to close).

## Demagenta on a frame with no star split (#1824)

The demagenta of #1777 (`G' = max(G, min(R, B))`, `ScreenedStars.Demagenta`) is shipped on the stars plate of a star
split only. A frame with no enhance has no such plate, and its magenta star cores stay magenta. #1824 asks whether the
same step should run on that frame: **A**, on the whole frame, or **B**, weighted by the star mask (`rise = w * dG`,
`w` the mask feathered by a Gaussian of 1 px). **Nothing is implemented**: this section is the measurement the owner
picks from. `tools/master-quality/demagenta.py` made every figure, from the sidecars of
`tianwen image sources <master> --maps` (reproduce: that command, then `python tools/master-quality/demagenta.py
<master> --sidecars <dir> --out <dir>`). Figures are the share of a region's pixels whose green rises by more than 1
sigma and 3 sigma of the green RMS map, and the 99th percentile of the rise in sigma.

**The three masters.** Sculptor (L-Quad, 233 subs) and Tarantula (L-Quad, 104 subs) are TianWen drizzle masters,
linear, three planes. The Sag Triplet is an external HOO composite (R = Ha, G = B = OIII): it has no exposure,
instrument or TianWen card, and sits on a pedestal of about 0.064 (plane minima 0.0637 to 0.0642, medians 0.0658), so it
is linear plus a pedestal as far as its numbers can say, not proven so.

**HOO is a no-op, by construction.** G equals B in every pixel (maximum difference 0), so `min(R, B)` is never above
G and the rise is zero everywhere: 0 pixels of 9.4 million move, under A and under B. Ha-red over cyan, which the rule
looks like it could lift, is untouched, because it only ever lifts where both R and B exceed G. A and B are bit-equal
to the master on this frame and need no special case.

| Master | Variant | Region | Pixels | > 1 sigma | > 3 sigma | p99 rise |
|---|---|---|---|---|---|---|
| Sculptor | A, whole frame | stars | 529,820 | 15.79 % | 3.23 % | 6.470 |
| Sculptor | A, whole frame | structure | 15,029 | 0.11 % | 0.01 % | 0.061 |
| Sculptor | A, whole frame | sky | 7,907,667 | 12.01 % | 0.82 % | 2.883 |
| Sculptor | B, star mask | stars | 529,820 | 15.79 % | 3.23 % | 6.470 |
| Sculptor | B, star mask | structure | 15,029 | 0.02 % | 0.00 % | 0.000 |
| Sculptor | B, star mask | sky | 7,907,667 | 0.01 % | 0.00 % | 0.020 |
| Sculptor | B, ring 1 to 4 px past the mask | magenta left (residual) | 655,945 | 11.06 % | 0.62 % | 2.718 |
| Tarantula | A, whole frame | stars | 3,158,007 | 3.30 % | 0.56 % | 2.060 |
| Tarantula | A, whole frame | structure | 161,931 | 1.29 % | 0.15 % | 1.137 |
| Tarantula | A, whole frame | sky | 5,578,273 | 1.48 % | 0.01 % | 1.171 |
| Tarantula | B, star mask | stars | 3,158,007 | 3.30 % | 0.56 % | 2.060 |
| Tarantula | B, star mask | structure | 161,931 | 0.58 % | 0.08 % | 0.701 |
| Tarantula | B, star mask | sky | 5,578,273 | 0.00 % | 0.00 % | 0.070 |
| Tarantula | B, ring 1 to 4 px past the mask | magenta left (residual) | 1,984,983 | 1.09 % | 0.01 % | 1.034 |
| Sag Triplet HOO | A and B | stars, structure, sky, ring | 3,455,322 / 106,754 / 5,783,954 / 2,703,660 | 0.00 % | 0.00 % | 0.000 |

Inside the star mask A and B are the same number (the weight there is 1). They differ only outside it.

**What the crops show** (before | A | B through one stretch from the before frame; every crop looked at):

- **Stars: A and B give the same picture.** The magenta halo on the brightest Tarantula star and the pink core of the
  brightest Sculptor star both go to white-and-red in both, with no visible difference between the two. On Sculptor
  both leave a faint stair pattern in the whitened core, the R and B planes' own noise copied into G, and no
  difference between them.
- **Sky: A tints it, B does not.** On Sculptor A turns the dark sky of the whole frame a visible green (12 % of the sky
  pixels lift past 1 sigma, p99 2.9 sigma, which is the pure noise bias of `min(R, B) - G`, the sky rows of B being 0.01
  %). On Tarantula A takes some of the faint blue cast off the dark edge (1.48 % of the sky), which is a colour change and
  not a star fix; B leaves it. The sky-patch crops show the same on both.
- **Structure: A moves it twice as much as B, and neither is visible.** The Sculptor galaxy keeps its salmon and its
  core (0.11 % and 0.02 %). Tarantula's nebula moves 1.29 % under A and 0.58 % under B, the B share being the star
  mask's margin overlapping the nebula, and the crops of the nebula look the same to the eye.
- **The halo past the mask.** The ring 1 to 4 px past the mask carries 12.25 % of Sculptor pixels over 1 sigma and
  1.45 % on Tarantula, which are the sky's own noise-bias rates (12.01 %, 1.48 %): the ring figures cannot tell a halo
  from noise, so none can be measured above it. B removes 0.12 % and 0.01 % of them. One Sculptor star with a pink fringe
  (the left edge of the structure crop) keeps its fringe in B and shows a little less of it in A.
- **Crowding sets B's cost.** The star mask covers 6.3 % of Sculptor's valid pixels and 35 % of Tarantula's (the
  crowded-field rule raised its detection to 5 sigma), so on Tarantula B is a third of the frame and its saving over A
  is smaller than on Sculptor.

**Recommendation: B, the star mask weighted demagenta, as one toggled stage in the CPU and GPU mirror.** It gives the
star cores of A exactly (same figures in the star rows, same picture) and none of A's cost: no green sky on Sculptor
(0.01 % against 12.01 % of the sky), half the structure change on Tarantula. Its open point is the fringe past the
mask: the mask's margin (`--margin`, 3 px) is the lever, and the figures above cannot size it, so it wants an eye on a
frame with bright pink fringes before the margin is fixed. The stage must go into `image.frag` and the CPU helpers
together, take the mask from the same detection `image sources` runs, and skip a frame that carries a star split, so
the stars plate is not demagentaed twice. A is the simpler stage (no mask) and the one to pick if a frame must render
with no detection pass; the price is the sky tint above.

## `Linked` and `Unlinked` mean what they mean in PixInsight

The difference lives ENTIRELY in the uniforms -- neither the GLSL nor `StretchChannelCpu` branches on
the mode, so `StretchSolver` is the only place the distinction exists and the only place it can
silently collapse.

- **Linked writes ONE curve into all three slots**, derived from the mean of the per-channel
  WB-applied medians and MADs (PI's and Siril's linked STF), so a white balance survives as colour.
- **Unlinked writes each channel's own auto-normalised curve**, which absorbs the auto calibration and
  neutralises the background -- that is what the mode is FOR, not a bug.

`ViewerActions.DefaultStretchMode` (= `StretchLinkModes[0]`) is the single source for every VIEWER
default and is `StretchMode.Auto`, and every renderer resolves it before building uniforms, headless
included: `MasterPreviewRenderer` from the same four inputs as the viewer, while the node's
`PreviewEncoder` and the live pane's `LiveFramePreviewSource` resolve from channel count alone, since a
live frame carries no calibration (colour Unlinked, mono Linked). Both headless renderers used to render
Linked explicitly; the master's literal clipped red on narrowband cards, and the encoder's kept a raw
colour sky's imbalance as a cast (P0b item 15 of `docs/plans/hardware-in-the-server.md`).

### The bug this replaced

Linked used to replicate channel 0's *stats* and scale each copy by that channel's own multiplier,
giving three curves whose anchors tracked the multipliers and divided them back out: a WB had **no
effect** on a linked render, three very different SPCC triples rendered identically, and the default
mode was Unlinked so SPCC looked like a no-op everywhere. Pinned by `StretchLinkedWhiteBalanceTests`;
measurements in [`../known-limitations.md`](../known-limitations.md). **Never re-derive a per-channel
curve in the Linked branch.**

## `StretchMode.Auto` is a UI intent, never a shader mode

(`StretchMode.Planetary` is the second: the high-key planetary stretch `planetary stack`'s preview is drawn with, resolved by the
document to `Unlinked` uniforms from the frame's own percentiles (`Image.ComputePlanetaryStretchUniforms`), and the mode a frame
whose `OBJECT` names a planet opens in, by ONE rule, `StretchMode.ForFrame`, for the viewer, the thumbnail and `tianwen view`.
`docs/plans/planetary-restoration.md`, "The planetary stretch in the viewer".)

It is resolved to a concrete mode before any `StretchUniforms` is built. Auto is LAST in the enum so
the shader's numeric values for None/Linked/Unlinked/Luma are unchanged, and `StretchSolver` maps a
stray Auto to Linked as a backstop.

Resolution is the pure extension `mode.ResolveAuto(isColour, calibrationActive,
colourIsNotPhotometric, channelsAlreadyAgree, colours)` (`StretchModeExtensions`, TianWen.Lib, shared with the
Explorer thumbnail renderer, which counts a calibration where the header states a balance measured from stars or one in the pixels). The fifth input is what the person chose for the picture, or the file states
(`PictureColours`, card `COLOURS`, `tianwen stack --colours`): it decides where it was made, and only while the mode is Auto.
A mode picked by hand is what is seen.

`colourIsNotPhotometric` came in once a literal `StretchMode.Linked` in `MasterPreviewRenderer` (the dataset bake and
`tianwen image render`) exposed a gap: a rule for line-selective filters (`FilterCurveDatabase.IsLineSelective`, a 38 nm cut
measured over all 183 shipped curves) applied to the interactive viewer alone and to nothing the bake drew, so a 3 nm
L-Ultimate master's SPCC (`1.136, 1.000, 1.860`) rendered Linked: the one shared shadow point came off the mean of three
unequal medians, and red -- weakest after that triple -- clipped to zero once the enhance had shrunk the MAD (five of 139
gallery cards, every one of them that filter). The black point is sized by the noise the data had before the enhance now
(`ImageMeta.NoiseReduction`), so a sky that is level to within that noise stays above it, red's too
(`PictureColoursTests.TheSkyOfAnEnhancedMasterThroughALineFilterKeepsItsRed` draws such a master both ways). **And since 2026-12-31 the rule refuses a guess, not a
measurement** (ADR-14): a balance fitted to catalogued stars counts through a line filter too, where refusing it cancelled the
one thing the picture knew about its colours. What stays refused is a balance GUESSED from the sky behind such a filter, which
a nebula's own lines fill, and one for two channels that are one plane.

| input | resolves to | why |
|---|---|---|
| colour + a balance measured from stars, whatever the filter | Linked | the WB shows as colour |
| colour + a balance guessed from the sky + the filter is line-selective (narrowband) | Unlinked | the sky of such a frame is a nebula's light and says nothing about white |
| colour + two channels that are one plane (HOO) | Unlinked | three gains cannot be measured on two planes |
| colour, no calibration | Unlinked | each channel's background neutralises, no cast asserted |
| mono | Linked | there is nothing to link |
| colour + `COLOURS` / `--colours` says so | `separate` Unlinked, a palette's word that palette, `measured` as the rows above | the person's choice |

**A palette for two lines (`StretchMode.Foraxx`, `RedTeal`, `NaturalMix`) is Unlinked and one word more**: `StretchSolver` builds
the uniforms of Unlinked with `Palette` set, and the palette mixes green and blue anew right after the stretch, before anything else touches
the pixel (`linesMixed` in `image.frag`, `Image.LayPalette` in `StretchedPixel` and in the console's renderer). Each is two numbers, how much
of the hydrogen goes into green and into blue (`LineMix`), and `LinePalette`'s extensions are the one table of them, of their stretch modes and
of what a menu calls them. `StretchUniforms.ShownMode` names what is seen, `Mode` what the shader's switch runs. The formulas, where they are
from and why they come after the stretch: `docs/plans/narrowband-colour.md`, ADR-15 and ADR-19.

**And since 2027-01-01 a palette is laid on lines that are apart and equally bright** (ADR-18 there). `PaletteLook` reads a picture once,
off the thread that draws, and gives two things: statistics, which the stretch is solved from in place of the picture's own, and, for a
solved stretch, its uniforms with the look on them (`PaletteLook.On`). It is the same for every palette. Two sets of numbers reach the pixel:
`StretchUniforms.Lines` (`LinesTakenApart.Of`, `linesApart` in the shader) BEFORE the stretch, where three exact zeros stay zero, and
`StretchUniforms.Oxygen` (`OxygenCurve.Of`, `oxygenLifted`) between the stretch and `linesMixed`. `default` of either does nothing. Whoever
solves the stretch of a palette owes both halves, the statistics and `On`: `AstroImageDocument`, `MasterPreviewRenderer` and
`ThumbnailRenderer` do. A document answers `LacksPaletteLook` until `ReadPaletteLookAsync` has run for the balance it has; the viewer runs it
with the load, or beside its frames (`ReadPaletteLooks`), and every writer of a file awaits it first. Guards: `PaletteLookTests` (against the
four steps, pixel by pixel), `ViewerPaletteTests` (when it is read), `GpuStretchPipelineTests.GpuMatchesCpuForAPalettesWholeLook`.

The lines apart have a darkest value of their own, which the stretch takes off, while the sky that Boost turns about was measured above the drawn
picture's. The look carries the difference (`StretchUniforms.SkyShift`), which `ComputePostStretchBackground` adds, so no caller does. A raw Bayer sub
is one plane in the viewer: `ReadPaletteLookAsync` demosaics it for the read alone.

**A palette is chosen from small pictures of the one on show** (ADR-19 there; `PalettePreviews`, drawn beside the frames, and `PaletteTiles`, the
tiles that the viewer's popover and the workbench's palette step share). The small ones are drawn by the same pixel kernel with the same
numbers as the picture, so each is what the picture will be, but for the dust lanes, which have to be looked for under each stretch. The popover
keeps one small copy, under a megabyte, and lets go of it when it closes. A raw Bayer sub's holds the means of each block's red, green and blue
photosites (`Image.DownsampleMosaic`). Which tile is on is asked of the document (`AstroImageDocument.PaletteUnder`), never of the stretch alone: a
master that asks for a palette itself is in it under Auto, and "No palette" shows that one in the stretch Auto would take without the request
(`InNoPalette`).

**"Normalize" goes by the picture's own units** (`Image.PredictPostStretchMaxScale`). It read a histogram's top bin as a part of 65535 and
divided by the picture's peak once more, so for a picture in a camera's units it found nothing to bring up and did nothing.

The fourth input, whether the frame's backgrounds already agree, is `StretchSolver.ChannelsAgree` (the
0.15 percent rule), which the viewer's `ChannelsAlreadyAgree` delegates to; it used to live on the
document alone. Through `RenderAsync` it rarely decides, because with no catalog that path still
solves a sky-background white balance and a calibration is then active, so the pin is on the predicate
rather than the outcome.

The two producers resolve it with what only they know -- `AstroImageDocument` from its channels and
`autoWb is not null` (which already honours the SPCC toggle), `LiveFramePreviewSource` from channel
count with no calibration. So running SPCC on an Auto frame flips it to Linked on its own, which is the
decision the user otherwise made by hand. The StretchLink button names what Auto resolved to
("Auto (Linked)"), and while the stretch is off it names the stretch STF would turn on
(`ViewerState.StretchModeOn`, #1440): Planetary on a SER, never a mode in effect nowhere. Pinned by `ColorCalibrationToggleTests`, `ViewerActionsTests.DefaultStretchMode_IsAuto`
and `NarrowbandStretchModeTests.TheHeadlessRendererRefusesAGuessAndShowsAMeasurement`; the choice, the white and the palette by
`PictureColoursTests`. A test or renderer that needs a fixed curve passes an explicit mode, never Auto.

## Background neutralisation is solved for a neutral POST-WB background

So its gains depend on the calibration. The gains run before the WB multiply, so neutralising the
pre-WB background and then multiplying by a non-neutral triple just re-tints it -- which rendered a
correctly-calibrated SMC master visibly blue while `NeutBg` reported `1.00/1.00/1.00`. Every
`BackgroundNeutralizationMethod` honours the `whiteBalance` argument (it was MinPivot-only, and Mean is
the default); a neutral WB reduces to the old arithmetic bit-for-bit.

**Anything caching these gains owes the WB in its cache key** -- `AstroImageDocument` keys on
`(method, WB)`. Gains print at **F4**: they are affine about 1.0 against a ~0.002 background, so the
triple that fixes a 2.66x cast is `(0.9981, 1.0003, 1.0005)` and F2 shows three 1.00s.

The `MinPivot` gain formula (`out = norm * g + (1 - g)`) ports SetiAstro Suite Pro's
highlight-protecting neutralization and is algebraically verified equivalent to SETI's own
`out = 1 - (1 - val) * g` (`BackgroundNeutralization.ComputeGains`, provenance recorded in
`docs/todo/imaging.md` and indexed in [`pixinsight-parity.md`](../plans/pixinsight-parity.md)).

## The background reduce is a display stage, on by default in the viewer

`StretchUniforms.BackgroundSky` (1 = off, offset-stored like `FinishSaturation`, so a stretch built anywhere else renders
as before) is the LEVEL the stretched sky is curved down to, a share of the display range, bright structure kept: the CLI's
`--dual-stretch` reduce, its one definition `Image.ReduceBackgroundValue` (the LUT `ReduceBackground` reads, the CPU
renders, the TUI, and the shader's `reduceBackground`, the level in `whiteBalance.w`). It runs straight after the stretch,
anchored on the post-stretch sky the render is handed (`curvesMidpoint`), with the compression the level over that sky,
at most 1 (`BackgroundReduceCompression`, the shader's `reduceCompression`), so **a sky the stretch already puts at or
below the level is left alone**; **every later stage pivots on the REDUCED sky** (`ReducedBackground`). The curve's sky
tangent is held to three times each neighbouring secant (Fritsch and Carlson), or a bright sky under a strong
compression dipped below zero just above black.

**A level, not a share of the sky** (#1792). #1788 shipped it as a share (0.55 of the sky), which multiplied with the
stretch's own target: the default 0.2 put the sky at 0.11, the 0.1 preset at 0.055. A level puts it at one place whatever
the target, as Astro Pixel Processor 2.0's Adaptive Deep Sky Stretch reads its "background level %"; the stretch's target
then says how hard the data is stretched, the reduce where the sky sits.

The viewer's Background popover (#1779, the old NeutBg dropdown) carries it: on by default at 0.11
(`ViewerState.DefaultBackgroundSkyLevel`, where the owner's first choice took the default target), which on the enhanced
Sculptor master put the sky at (27, 30, 25) of 255 against the Wikipedia lead image's (25, 27, 30); it stands down under a
planet's stretch (`BackgroundReduceStandsDown`), whose sky is already black and where it only made the picture follow the
sky estimate. `image render --sky-level` takes the same default; `MasterPreviewRenderer`'s other callers (stack previews,
thumbnails) pass 1 and are unchanged. The popover also says what the neutralisation did, as each channel's stretched sky in
0..255 levels with and without it, where the gains themselves (about 1e-5 from unity on a denoised frame) printed as
1.0000.

## The dust lanes are a stage that draws by a map

`StretchUniforms.DustAmount` (0 = off) draws dark dust before a nebula and dark clouds before a field of stars darker, 1 about twice as deep: the viewer's Tone > *Dust lanes*
(`ViewerState.DustAmount`) and the CLI's `image render --dust-lanes`. It is the step `darken-dust` between the stretch and the tone, by the same routines, and its picture is the one that stretching into a
file, running the step on it and doing the tone to the result would give (`DustInARenderTests`). How a dark structure is told from plain sky: `docs/plans/ai-enhancement-next.md`, section 4.

Every other stage reads one pixel. This one has to know where the structures lie, and that is looked for in the whole picture **as it is shown**, so it cannot be computed as the picture is drawn:

- **What was found is a `DustMap`** (`StretchUniforms.Dust`), two numbers for each four by four pixels: how much darker the place is than the light round it, and how bright that light is. It is a
  twenty-fourth of a colour picture's memory. The search stretches a few rows at a time and keeps none of them, so no stretched copy of the picture is ever made.
- **The kernel and the shader draw by it** (`DustRow.Of`, the shader's `dustKept`, held together by `GpuMatchesCpuForTheDustLanes`): a cubic B-spline over the cells' middles, one factor for all
  colours. On the card it is one texture of two floats a texel in descriptor set 3, one for each half of a comparison, and it goes when nobody asks for it. A draw finds its texture by the map it is to go
  by, never by its half: a half can be pinned to what the other one shows in the very frame that is drawn.
- **It is found for a stretch, a sky and a star split** (`StretchUniforms.BeforeTheDust`), the stages before it. The dial, the curves, the soft clip and the finish come later and need no new search.
- **The viewer looks for it beside the frames** (`ImageRendererBase.Dust.cs`), one search at a time. Until it is there the picture is drawn without, and while the stretch is being moved by the map found
  last, or it would flicker. Pixels that were read back from the file for the search go there again. A save awaits it (`AstroImageDocument.FindDustAsync`).
- **With the stars apart it is that of the picture without them**, which the search takes off row by row.
- A video, a live view, a single raw frame and one channel by itself have none: the dial is dim there and says why. Neither has the terminal's viewer (`ConsoleImageRenderer`), which has no such dial.

**The search is not in `Image.StretchedPixel` and must not move there**: a render of a part of a picture (a saved crop, `DustMap.CutTo`) has to show the structures of the whole.

## The single producer, and its coordinate space

`AstroImageDocument.ComputeStretchUniforms` is the single producer of `StretchUniforms`; it scales
per-channel stats by WB before deriving shadows/midtones/rescale so the post-WB norm and shadow are in
the same coordinate space. `ConvergeStretchFactor` takes a `whiteBalance` scalar and operates entirely
in post-WB space (median, mad, binNorm all multiplied) so the converged stretchFactor matches the
per-channel rendering.

## The statistics a stretch is built on must resolve the frame's own noise

Every curve here starts from a channel's median and MAD (`Image.GetPedestralMedianAndMADScaledToUnit`,
`Image.GetStats`), read off a histogram. A unit-scaled frame is binned at 1/65535, which is far finer than a
normal sky needs, and not fine enough for one sky: an **enhanced narrowband master**. The eta Carinae 2026-02-20
pier A master, after the RC-Astro enhance, had its sky at about 1e-4 of full scale with a noise MAD of 0.2 to 0.5
of a bin (medians 5.08 / 11.42 / 6.53 bins, MADs 0.52 / 0.33 / 0.20, measured exactly on its pixels). The coarse
walk took each median as a whole bin and floored every MAD at half a bin, so the three channels of the Unlinked
stretch (a line-selective frame's) were curved on numbers the rounding chose. That card rendered green (sky
52 / 59 / 44) while its raw view and its pier B sibling, whose rounding fell differently, did not.

So a **float** frame whose coarse MAD is under `Image.RefineBelowMadBins` (8) is read again on a zoomed histogram,
the same `Traverse` kernel with the scale multiplied by 256 and the pedestal moved to a window 64 coarse bins either
side of the coarse median (`Image.RefineStretchStats`). The median is taken against the COARSE count, since the zoom
drops what lies above its window and piles what lies below into its first bin; the window is eight times the widest
MAD refined, so the MAD's walk never reaches either edge. The MAD floor is then half a FINE bin. After it, all four
eta Carinae renders (both piers, raw and enhanced) read a sky of 51 / 51 / 51.

Two cases keep the coarse walk, both deliberately:

- **An integer source** (`BitDepth` integral, a 16-bit frame scaled to unit included). Its samples sit on a lattice
  no finer than a coarse bin, so a zoom only reads the lattice back, and it would move a MAD the coarse walk
  interpolated (0.667 bins on a 40/30/30 three-level sky) to the lattice's 1. No frame gains from that.
- **A float frame that is one value** (a constant plane): the zoom finds it in a single fine bin, a MAD under one
  fine bin, and the coarse statistics and their half-bin floor stand.

Pinned by `FaintFrameStretchStatsTests`, whose faint-sky rows fail with the refinement switched off.

## The empty canvas round a picture is no sky

The panels of a mosaic do not fill the rectangle they are joined in, and a stack of moved photos has an empty border. Those pixels
are exact zeros in every channel, darker than any sky. Counted with it they move the median into the sky's dark half and widen the
MAD, so the black point falls lower and the sky is drawn with less contrast. For a sky whose grain is one:

| of the picture is empty | the median moves by | the MAD is | the sky's contrast is |
|---|---|---|---|
| 6 % (a stack of moved photos) | -0.08 | x 1.08 | 93 % |
| 14 % | -0.21 | x 1.23 | 82 % |
| 25 % | -0.43 | x 1.57 | 64 % |
| 40 % | -0.97 | x 2.88 | 35 % |
| more than half | to 0 | its floor | none: everything is white |

What measures a picture to change it left the canvas out already (the stretch step of the workbench, every enhancer), and so did the
numbers that the viewer takes once it has found the stars, so a mosaic changed its look a moment after it was opened.

**So no statistic of a whole picture counts the canvas** (`Image.CanvasToLeaveOut`): `GetPedestralMedianAndMADScaledToUnit`, `GetStats`,
`Statistics`, the luminance's, and with `EstimateNoiseProfile` the noise that an enhance records (`NOISERED`) and that
NoiseXTerminator's strength goes by. The canvas is what `Image.AbsentPixels` says it is, zero in every channel and joined to the
border. Its zeros all fall in one bin, and are taken out of that after the walk, so the walk itself is as it was. `Histogram` counts
what it is asked to. The histograms a person looks at (the viewer's, `tianwen image histogram`) are made from `Statistics`, so they have
no column at nought for the canvas either.

- **The sides are asked first**: only where 16 pixels in a row along one of them are empty is the canvas looked for, which takes some
  30 ms for nine megapixels in three colours. A few dead pixels at an edge are none.
- **Stars on black are a picture as they are.** A canvas is left out only where the picture's unbroken pieces along a row average a
  tenth of the frame's width or more, so a narrower picture is still counted with its canvas. A picture with a margin, turned, in
  two panels corner to corner or as an upright strip mostly has a fifth of the width or more; the pieces of a stars plate are short.
  Black that the stars enclose counts as picture and makes the pieces longer: a densely lit stars plate can be taken for a
  canvas, where the median is a lit pixel either way.
- **A frame off a camera has no canvas.** Its zeros are what the sensor read, and how many of them join would change from one frame to
  the next. So none is looked for in a mosaic of photosites or in a walk with a stride, and the live preview and the node's previews
  ask for a frame's numbers (`StretchSolver.CollectFrameStats`, `CollectFrameHistograms`).
- **A drizzle's border is NaN**, which nothing here ever counted; an enhance turns it into zeros.

Pinned by `EmptyCanvasStatsTests`.

## The SPCC / Calibrate toggle gates the RENDER, not the measurement

`ComputeStretchUniforms` and `ComputeBackgroundNeutralization` take `applyColorCalibration` (from
`state.ColorCalibrationEnabled`): false renders as if no auto triple existed while
`AstroImageDocument.ColorCalibration` keeps holding it, so toggling off shows the raw frame and
toggling on restores the exact render with no re-fit. It used to gate only the toolbar highlight and
the manual-WB stash, so "turning SPCC off" and pressing W changed nothing on screen.

Two things ride with it:

- **W is a toggle** (`SetColorCalibrationEnabled(!enabled)` then `TryStartColorCalibration`), not
  start-only, or it is a no-op on an already-calibrated document.
- **An enhance INHERITS the calibration** rather than re-fitting it: the AI enhance calls
  `AstroImageDocument.InheritColorCalibration(original)`, because the enhanced raster has its own star
  list and the auto-retrigger would re-fit SPCC on deconvolved/denoised pixels and land a different
  triple, so a calibrated frame took on a NEW cast a moment after the enhance landed (the "adds
  another colour cast" report). Only the WB triple is inherited; background neutralisation is
  re-solved per document, since an enhanced background genuinely differs (the same share-only-the-WB
  rule the stacking plates follow).

Pinned by `ColorCalibrationToggleTests`.

## Two WB facts the viewer's manual WB sliders depend on

**(1) The stat scaling only makes sense for the AUTO calibration** (`ColorCalibration`); its whole job
is to keep the background neutral. A MANUAL WB multiplier that ALSO scaled the stats would be cancelled
by a per-channel auto-normalised stretch (Unlinked / linear), so the producer takes a separate
`shaderWhiteBalance` (= auto x manual) that goes to `StretchUniforms.WhiteBalance` while only the auto
WB scales the stats. A neutral manual triple leaves `shaderWhiteBalance == whiteBalance`, so the
auto-only path is bit-identical. This split is also why the two halves must stay separate rather than
being collapsed into one number: the auto half changes what an Unlinked stretch does with the
calibration.

**The sliders show the composed EFFECTIVE triple** (`auto x manual`, via
`StretchSolver.ComposeWhiteBalance` so the panel cannot drift from the render) and a drag solves back
for the manual factor; they showed the manual triple alone until then, so a calibrated image sat at
1.00/1.00/1.00 on the one control whose job is to report the white balance. Their travel is its OWN
constant (`[0.25, 4]`), never `GrayWorldWhiteBalance`'s `[0.5, 2]` clamp -- that bounds what the
*estimator* may return, and a real photometric fit lands outside it (R = 0.463), which the shared
constant silently rounded to 0.50.

**(2) WB is applied in the `StretchMode.None` (linear) path**, in the GLSL `else` branch + the CPU
`StretchedPixel` kernel (behind both `RenderStretchedRgba` and `RenderStretchedRgba16`) + `ConsoleImageRenderer` None branches. This is
load-bearing: a SER opens in linear mode (`ViewerController`), and the old None path was a pure
passthrough that ignored `WhiteBalance`, so WB (manual OR auto Calibrate/SPCC) did nothing until a
non-linear stretch was toggled on. The mono None path stays a straight passthrough (WB is meaningless
for one channel), mirroring the GLSL mono branch.

## Luma weights

They live in `StretchUniforms.LumaWeights` (Rec.709 / Rec.601 / Rec.2020 / SensorMatched via the
`LumaWeighting` enum, default Rec.709). The CPU `StretchLumaPixelCpu`, the GLSL Luma branch and
`StretchUniforms.ComputePostStretchBackground` all read from the uniform, never hardcode Rec.709
constants. `LumaWeighting.SensorMatched` resolves via `AstroImageDocument.ResolveLumaWeights` ->
`FilterCurveDatabase.TryComputeSensorLumaWeights` (integrates sensor QE x Sony CFA R/G/B over the
visible, normalises to sum 1); silently falls back to Rec.709 when the sensor model is not recognised.

Rec.709/601/2020 cover the standard broadcast/photometric weightings named directly in questions
like "can we retain more colour via Rec.2020"; `SensorMatched` goes further than either by deriving
the weights from the sensor's own QE x CFA response instead of a generic standard. Same Statistical
Stretch lineage as the rest of Luma mode -- see the provenance note above.

## Post-stretch normalize

When the caller passes `normalize: true` to `ComputeStretchUniforms`, the producer calls
`Image.PredictPostStretchMaxScale` (walks each channel histogram's top non-zero bin through the full
chain) and sets `StretchUniforms.NormalizeScale = 1/max`. CPU and GPU multiply by this scale after
curves + HDR but before the final clamp; single-pass, no GPU reduction needed. Default 1.0 = no-op.

## Test verification

`StretchTests_NewPipeline.cs` is the end-to-end test for the stretch + colour pipeline. It exercises
every input field the GPU shader cares about and writes TIFF + JPEG per case to the temp test-output
dir for visual regression. The companion `StretchTestBase.cs` adds per-channel float-value range +
AutoLevel quantum-range assertions to all four legacy stretch test files.

Pattern when extending tests: assert per-channel byte/float means stay inside `(epsilon, max-epsilon)`
to catch the channel-collapse regressions hit during the WB + shadow coordinate-space refactor.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Sky Map / FITS Viewer GLSL (pre-baked SPIR-V, no runtime shaderc) (from CLAUDE.md)

TianWen.UI.Shared's shaders are GLSL 450 files under `src/TianWen.UI.Shared/Shaders/*.vert|*.frag`,
**pre-baked to SPIR-V** (`Shaders/spirv/*.spv`, committed + embedded, loaded via `LoadShaderModule`) by
`tools/BakeShaders`; there is **no runtime shaderc** (SdlVulkan.Renderer 6.23 dropped
`Vortice.ShaderCompiler`; shaderc ships no android RID). Two rules: **edit a shader → re-bake → commit
the `.spv`** (`dotnet run --project tools/BakeShaders -c Release -- src/TianWen.UI.Shared/Shaders`;
**warning TWSH0001** flags a source whose SHA-256 is not the one the bake recorded in
`Shaders/spirv/sources.sha256` (commit it with the `.spv`), a source missing from it, or a missing
`.spv`, names the shader, and never fails; nothing in CI checks the `.spv`, so it is their only guard;
TWIC0001 is its twin for both icon recipes, against the `Recipe SHA-256` header line
`tools/bake-icons.ps1` writes into each table). **Both compare CONTENT, never modification times**: a
time check fired for ever on a clone that pulled a source edit the bake left byte-identical (#792), so
never bring a timestamp or a tolerance back; **ASCII only**, shaderc's
lexer rejects non-ASCII bytes even inside comments. The `stereoProject` GLSL is inlined into the three
`skymap_*.vert` files; restoring a single source is a deferred cleanup (#634).

`Image.StretchValue()` is the single source of truth for the scalar stretch math (normalize → subtract
pedestal → rescale → MTF). Don't reimplement it.

### Stretch Pipeline: CPU/GPU Mirror (from CLAUDE.md)

- **`StretchMode.Auto` (and `.Planetary`, resolved by the document from the frame's percentiles) is a UI
  intent, resolved before any `StretchUniforms` is built, never a shader mode**, and **every renderer must resolve through it, headless included** -- a literal
  `StretchMode.Linked` in `MasterPreviewRenderer` once bypassed the rule for line-selective filters and
  clipped red to zero on 5 of 139 gallery cards. Resolver, its inputs, and the measurements:
  this document.
