# WCS-Driven Image Reprojection (undistort + mosaic stitching)

**Status: P1 STARTED 2026-12-30 as `tianwen stack --mosaic` (see "A mosaic is one stack"); P0 NOT STARTED.** Raised 2026-08-29, out of the [astropy-parity](astropy-parity.md) audit's
wide-angle-lens/large-mosaic discussion. `WCS.PixelToSky`/`SkyToPixel` (+ SIP) already exist as a
validated pixel<->sky mapping, built for astrometry and cataloging, but nothing in the pipeline
uses them *generatively*, to resample pixels. Two capabilities share this one plan because they
share the exact same underlying functions but differ in scope and in which resampling direction
(pull vs push) each needs.

## P0: single-frame undistort (de-SIP a frame)

Goal: given one solved frame (linear CD + SIP), produce an image whose own WCS becomes purely
linear (SIP zeroed) -- straight lines stay straight, with no dependency on any other frame.

- Needs only the pixel<->pixel SIP mapping; no sky/trig round-trip required (the sky center and CD
  matrix stay identical, only the distortion component is removed).
- Resampling must be **pull/inverse-warp**: for every output (linearized) pixel, apply the inverse
  SIP polynomial to find the corresponding input (distorted) pixel, then interpolate (bilinear at
  minimum; Lanczos/bicubic as an option) there. Never push/forward-splat a single, complete,
  continuously-defined source -- splatting only earns its keep when combining multiple *incomplete*
  sources (see the drizzle comparison below); on one complete frame it only risks unfilled output
  pixels, for no benefit.
- Reuses `SipPolynomial.Apply` exactly as-is; the new code is the resampling loop + interpolation
  kernel, not the math.

## A mosaic is one stack (`tianwen stack --mosaic`)

Part of #507. Decided by the owner on 2026-12-30: a normal stack stays as it is, cropped to what every light reaches, and `--mosaic`
takes in all lights and is cropped to the whole picture. This is P1 below in the stacker's own terms: the lights go
straight onto one canvas, as in a stack, and no panel is stacked and resampled first.

### Who lies where

The owner's three steps. They keep the number of matches low, which would be half a million if each of a thousand
lights were held against every other one.

1. **Panels.** A light is matched against the panels found so far, first against the one that the light before it fell
   into. One that shares most of its picture with a panel's first light belongs to it, by a normal registration; one that
   fits none starts a panel. Object names play no part: N.I.N.A. writes "Target Panel 3", and one mosaic of the
   owner's is filed under star names.
2. **The centre.** The panels' first lights are matched with each other, and the panel that shares most with the others is the
   mosaic's reference. What touches it is placed on it directly.
3. **The rest** is placed through a neighbour that has a place, the one it shares most with first, and by its plate solution
   where no neighbour has one: a panel may stand alone.

So 1,000 lights in 20 panels take about 1,190 matches of a few milliseconds each, and one plate solution (`MosaicPanels`).

### The exact place needs the sky

A light is flat and the sky is round. A shift, a turn and a scale, which is all that a normal registration finds, put a
panel right where it meets its neighbour and leave its far edge off (calculated for a sensor of 3,008 px of 3.76 um, the panel fitted
where the two overlap):

| Focal length | Panels apart | In common | Worst star off |
|---|---|---|---|
| 135 mm | 2.4 degrees | 50 % | 7 px |
| 135 mm | 3.8 degrees | 21 % | 15 px |
| 250 mm | 2.0 degrees | 23 % | 4 px |
| 400 mm | 1.3 degrees | 20 % | 2 px |
| 800 mm | 0.65 degrees | 20 % | 0.5 px |

So the middle panel's first light is plate solved, and a panel's that stands alone. The solution holds the lens's own
bend as well (SIP), which is what registration has no model for (#454). **One serves for all that touch:** the sky is a sphere and one lens drew
every light, so a light's own solution follows from the stars that it has in common with a light whose solution is known (`MosaicSky.Solve`). A panel is only
turned and scaled for it, for the strip where two meet would say more than that badly; a panel's further lights share most of their picture with its first and
may be squeezed as well, as the air does low over the horizon. In the end each panel is placed on all that it touches, over and over, until they agree.

On made-up mosaics whose places are known, stars 0.2 px off at most, the farthest corner of any light lies 0.10 px off in a ring of seven panels at 135 mm with a
lens that bends by 0.3 %, and 0.14 px in a grid of twenty at 200 mm (`MosaicSkyTests`).

The canvas is flat about the middle of the central panel (TAN), with that panel's scale and turn, so its plate solution is known before the first light is added.

**A light is laid down in patches**, each with a shift, a turn, a scale and a shear of its own, so the drizzle keeps its
arithmetic, on the processor and on a card. Patches of 128 px leave the worst pixel 0.02 px off at 135 mm and 7.6 degrees from the
centre, and 0.07 px where the lens bends by 0.3 % as well; patches of 256 px 0.07 and 0.27. A normal stack is one patch, and stays the same to the bit (`LightPatches`).
Patches are added up in four turns, every second one along the rows and down the columns, so that those of a turn reach no cell in common: the processor takes several at a time, the card all of
them, and both come to the same sums to the bit.

### Panel by panel

Each panel is a stack of its own, in its own window of the canvas (`StackingPipeline.Mosaic.cs`): judged by itself, combined by itself, and with its own maps. **All of its panels are
drizzled or none is**: it is one picture, and what comes after (a deblur, a star remover) reads one grain and one shape of star off the whole of it. So where one panel has too few lights for a drizzle all are
demosaiced, and the log says which one it was; a drizzle that was asked for is refused then, as an ordinary stack's is. All windows lie on the canvas's own pixels, so nothing is resampled when the panels are put together. What the whole session says stays the whole session's:
the dew on the sensor, how much larger the lens draws a colour.

**Every night has its own masters.** The panels of a mosaic are seldom of one night. The one this was built for has 21 of them from thirteen months, two at f/3.2 and the others at f/2.8, one with twice the gain and one with four
times the exposure. A lens a third of a stop wider leaves the corners darker, so one flat for all of them would be wrong for some, and one dark for all of them as well. So each night and camera setting takes the dark,
the flat and the bias that an ordinary stack of its lights alone would take (`StackCalibration.ChoicesFor`): the dark by exposure, gain and temperature, the flat by filter, telescope and the days between them. The log
names them night by night, and the workbench's Calibrate step lists them so. The f-number counts too, by the folder's name before the card (`FocalRatio`): the photos of those two panels say 2.8 like all the others, because the capture program was never told.

**A night of its own is a part of its own.** A stack scales each light by its own sky, which is as bright as the Moon, the exposure and the gain make it. In one stack of a dark night and a moonlit one a star comes out between
what the two say, and where the second one was framed a little differently the picture changes its brightness along a line. So the lights of a panel are divided by night and camera setting where there are enough of them,
as many as a drizzle needs (`--drizzle-min-frames`, 5 by default) or 30 for a demosaiced stack, whose clip finds a trail in one of so many. Where the stack chose the drizzle itself and one such night was not moved
enough from light to light to be drizzled alone (`DrizzleStrategy.IsPoorlyFed`: too much of it would hang on one photosite, or a pixel's red and blue would come from too far beside its middle), its panel stays one stack. The parts are joined like panels: brought to one brightness by their stars, each counting by how sure it is,
and fading out towards its own edge. On a drawn sky whose second night has the Moon, three times the starlight and six times the sky, the stars that this night alone shows come out 0.59 times as bright as the others in
one stack, and 1.005 times as a part (`MosaicStackTests`). Smaller sets stay together, or go with the largest one. Where there is not the memory for that many stacks a panel is one stack, and the log says so.

**A panel lies on its best light** and not on the one that came first, which a night often begins badly with (`MosaicPanels.Layout.OnTheirBest`).

**A light is judged beside those of its own panel that were exposed alike.** A count of stars or how patchy a sky is say little about a light when the others show another part of the sky, and a panel had a night of its own.
Half the exposure shows fewer stars, and is no worse for it. How far off is
usual the panel's own lights say, and beside them all panels together, which count for as much as twenty of its own (`FrameQualityFilter.Filter`): five lights by themselves cannot say it, and many can, for whom another night
may have been too calm a measure ([stacking.md](stacking.md), section R). Each number is held against the middle one of the *other* lights of its panel, for one that helps to say what is
usual looks more usual than it is. On made-up mosaics of seven panels with five lights each the gate leaves out 0.4 % of the good lights this way, 5 % with each panel judged by itself, and 6 % as if all showed one sky,
a panel with bad air among them. How bright the sky was is the night's, whatever it showed.

### Brightness and seams

A stack scales each of its lights by that light's own sky, colour by colour. So a panel's stack comes in units of its own sky, and one full of nebula is darker than its neighbours for it. `MosaicJoin` puts that right,
for all panels at once, by least squares:

- **One scale.** A star is as bright in one panel as in the next. Of the stars that two panels show, at least 5 and at most 1,000, the light within 2.5 times a star's width is added up at the very same pixels in
  both, and the middle one of the ratios says how much brighter one panel comes than the other. A star that touched the ceiling in any light is not asked.
- **Heights** come from the sky that two panels show, in the canvas's squares of 64 px: a height for each panel, a slope along both sides, and a bowl, for a flat that does not quite fit leaves the corners darker or
  brighter all round.
- **One thing the overlaps cannot tell.** Where every panel has corners a little dark, slopes that grow from panel to panel fit them to each other just as well as a bowl for each, and make one deep bowl of the whole
  picture, deeper with the square of its size. No sky tilts panels so and flats like that are common, so a slope is dearer than a bowl. With corners 3 % dark in each of six made-up panels the corners of the picture
  stand 0.2 to 0.3 % lower for it, where slopes alone left them 3.7 % lower.
- Where none of a panel's lights reached there is no data. A stack that is not drizzled holds nought there, and taken for a dark sky that tilted the whole picture by 1 %.
- The middle panel keeps its brightness and its height. A panel that touches none keeps its brightness, and gets the middle one's height. (The catalogue's stars would say its brightness better. Not done.)
- **A panel fades out towards its edge**, over 256 px, and counts by how sure it is of a pixel: as many lights as it has there, by what one of them says. So what is left of a difference makes no line, and the
  picture's standard error stays right where panels meet.

The log says of each panel, or part of one, by how much its corners were raised, which is what its flat left missing, and how far its sky still stands off its neighbours' in the worst of ten places: 0.1 to 0.15 % on made-up
panels, one with corners 5 % dark among them (`MosaicJoinTests`).

On made-up panels that came 0.76 to 1.34 times as bright as each other, the scale is right to 0.16 %. The highest step between two neighbouring squares of 20 px is 0.0019 of a sky of 0.5, about its noise, where the
panels simply laid over each other leave 0.029 to 0.037. The picture is off by what its standard error says, 0.0026 where one panel shows it and 0.0021 where two do (`MosaicJoinTests`).

From files to picture (`MosaicStackTests`): three panels of the real sky in Vela, drawn from the catalogue through a 60 mm lens that bends by 0.2 %, one of them through haze. By the finished picture's own plate solution
the middle star lies 0.05 px off and 95 % of 195 within 0.16; the stars that only one panel shows are as bright as the others' to 0.6 %, and the sky is as high to 0.7 %, in squares of 40 px. That holds
whether the lights are drizzled or demosaiced.

A real night cut up: 32 photos of 9 megapixels, each cut into four that share 392 px with their neighbours, stacked as a mosaic, and uncut as usual. Both were drizzled.

| Mosaic against the uncut stack | |
|---|---|
| The sky, in squares of 32 px | 0.01 % apart in the middle, 98 % of them within 0.02 %; a pixel's noise is 0.22 % |
| Places of 5,000 stars | 0.12 px apart in the middle, 95 % within 0.38 |
| Brightness of the stars, panel by panel | the same to 0.5 % |
| Grain | 3 to 6 % finer |
| Time, with a GTX 1070 | 30 seconds against 28 |

No seam shows, neither in the pictures side by side nor in the map of their difference. One outermost corner lies half a pixel off, and that is the cut's doing: the middle of the lens lies at a corner of each piece, where a
mosaic takes it to lie in the middle of every light.

### What comes out

One master for the mosaic with its maps, and its canvas's plate solution in the header. Nothing is cropped off: a crop to the largest full rectangle would cut whole panels away. `STACKSEC` names all of it and
`ALIGNMNT` says `Mosaic`, by which the viewer opens it whole too (`Image.CoverageCropRectangle`). The empty corners have no data. Its manifest says that it is a mosaic's, and no other stack is built from it.

- **Who belongs to it.** `--mosaic` makes one group of the lights that share a camera, a frame size and a filter, whatever object they name and whatever exposure, gain and temperature they have, and names it by what those names have in common ("Vela SNR" of "Vela SNR
  panel 1" and "Vela SNR panel 2"; `mosaic` where they have nothing in common).
- **What is left out, and said:** a light with too few stars; a light that shows its stars twice and lies on no panel; a panel of which one light is left, for a stack needs two; panels that touch none of the others and have no plate solution, or lie so far away that the
  canvas would be mostly empty (six times what the panels cover), which is what two targets in one folder look like.
- **Without a plate solution** (no star catalogue, or no match) the panels are laid side by side as if the sky were flat, with a warning. Photos that do not say where they point have one all the
  same: their stars say it (`plate-solver-performance.md`, "G.").
- A mosaic refuses a comet, starless lights, a split at the meridian and a manifest (`StackingOptions.MosaicRefusal`).

The panels' stacks lie in memory until they are joined: 44 bytes for each of their pixels and as many for each of the canvas's, 0.4 GB for a panel of 9 megapixels and 14 GB for a mosaic of 20 that share a
quarter with each neighbour. Where that does not fit the stack says so before it begins.

### In this order

| Step | What | Checked by |
|---|---|---|
| M1 | Panels, the centre and the way to each panel, from star lists | made-up mosaics whose places are known: a ring round a centre, a strip, a panel that stands alone |
| M2 | The panels' plate solutions, the canvas, lights laid down in patches | stars of real lights against their place on the canvas; a normal stack to the bit |
| M3 | One scale, heights, fading | made-up panels whose sky and stars are known |
| M4 | `--mosaic`: which lights belong to it, judging by panel, crop, maps, manifest, the workbench's setting | photos of the real sky, drawn from the catalogue through a made-up lens, from files to master (`MosaicStackTests`) |
| M5 (#3050) | The panels' stacks on disk until they are joined, so that memory for one of them and for the picture is enough | the same picture |

M1 to M4 are built (2026-12-30). A panel is drizzled on a graphics card as any stack is, which M2 taught the card, so what M5 leaves is memory alone.

## P1: multi-frame reprojection onto a shared WCS (mosaic stitching)

The general case, as it was written before "A mosaic is one stack" above, which is how the stacker does it.

Goal: combine N frames with *different* pointings (the true wide-angle/mosaic case, not
same-target stacking) onto one output canvas.

- For every canvas pixel: `PixelToSky` on the output WCS -> `SkyToPixel` on each input frame's own
  WCS to find where to sample -> interpolate -> blend/coadd (weighted by, e.g., inverse-variance or
  a feathered edge weight).
- This is the Montage/SWarp/`reproject`-style approach. Unlike this repo's existing stacking
  registration (frame-to-frame star-quad matching, deliberately independent of any WCS -- see
  CLAUDE.md's comet-integration notes: "registration ... never needed to know where the sky was"),
  this explicitly *needs* every input frame's own solved WCS, so it depends on P0's plate-solve
  quality and, for genuinely wide fields, on the WCS-projection-expansion gap
  ([astropy-parity.md](astropy-parity.md) ranked gap 3).
- **Open question, settle before implementing:** does TianWen want to own general-purpose
  flux-conserving reprojection, or is a simpler feathered blend adequate for the wide-angle/panorama
  use case (as opposed to precision photometric mosaicking)? Area-weighted, drizzle-grade flux
  conservation is a materially bigger undertaking than a feathered blend.

## Relationship to drizzle -- a different, deliberate choice of direction

`DrizzleStrategy.cs`/`DrizzleKernel.cs` (`Imaging/Stacking/`) is, confirmed by its own code, a
**push/forward-splat** algorithm: each input pixel is dropped as a `pixfrac`-sized footprint onto
the output grid, and a coverage map ("Coverage map doubles as the rejection map: per-channel
weight", `DrizzleStrategy.cs:271`) is accumulated alongside the flux and normalized (divided) at
the end. This is the *opposite* of the "always pull, never push" rule stated for P0/P1 above, and
deliberately so: drizzle's job is fundamentally different from resampling one complete image. It
combines many individually undersampled, sub-pixel-dithered frames, wants exact area/flux
conservation across that combination, and its "holes" (regions of partial or zero coverage) are the
honest, correct answer when the dither pattern does not provide enough coverage at the chosen
`pixfrac`/output scale -- not a defect to engineer away. That is precisely why the caller only picks
drizzle when there are at least `DrizzleOptions.MinFrameCount` frames and they feed its cells well
enough (`DrizzleStrategy.IsPoorlyFed`; [stacking-render-pipeline.md](../architecture/stacking-render-pipeline.md)):
otherwise coverage cannot be trusted, so the pipeline switches to the ordinary registration-and-resample
(pull-based, one continuous source per frame) path instead, which demosaics by held MHC
(`StackingOptions.DefaultDebayer`) and sigma-clips.

P0/P1 above resample a *single* already-complete source (an undistorted frame, or a finished master
being placed onto a mosaic canvas) rather than combining many incomplete ones, so pull is correct
and push would only introduce artificial holes for no benefit.

## Why this is not common in consumer astrophotography software

It is not that no software does this. SWarp (Astromatic), Montage, `reproject` (Astropy-affiliated)
and STScI's own AstroDrizzle all use exactly this WCS-driven pull-warp/reprojection mechanism, and
drizzle's own footprint mapping (above) is itself built on top of a WCS/distortion model in
professional pipelines. It is specifically **consumer single-target stacking tools** (PixInsight's
core stacking process, Siril, DeepSkyStacker, N.I.N.A.'s own stacking) that skip it, because for
same-pointing multi-sub combination: (a) direct star-quad/feature registration between frames is
cheaper than plate-solving every sub, (b) it works on subs that would not independently solve well
(few stars, low SNR) as long as they share features with a reference frame, and (c) at typical
narrow-field FOV, TAN+SIP and a plain affine/polynomial registration converge to the same answer
anyway, so there is no accuracy reason to pay for the heavier path. The WCS-reprojection route only
earns its keep once frames have genuinely different pointings (mosaics) or come from different
sessions/optics entirely -- exactly the wide-angle/mosaic case this plan targets -- and consumer
users typically handle that today by reaching for a *separate* dedicated tool (a panorama stitcher,
or a manual multi-step PixInsight mosaic script) rather than their main stacking engine. TianWen
having one pipeline that can do both -- quad-match for same-pointing stacking (already shipped) and
WCS-reprojection for cross-pointing mosaic assembly (this plan) -- would be unusual among consumer
tools.

## Dependencies / sequencing

- P0 depends on nothing new; it is a resampling loop over existing `SipPolynomial` math.
- P1 depends on P0's interpolation kernel, on solved-WCS quality for every tile (not just a
  reference frame), and, for wide fields, on expanding `WCS` beyond TAN
  ([astropy-parity.md](astropy-parity.md) ranked gap 3).
- Neither changes the existing same-target stacking path (drizzle through `DrizzleStrategy`, else
  held MHC and sigma-clip); this is additive, for the mosaic/wide-angle case only.
