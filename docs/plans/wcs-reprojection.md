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

Decided by the owner on 2026-12-30: a normal stack stays as it is, cropped to what every light reaches, and `--mosaic`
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

### Brightness and seams

- **One scale.** A normal stack scales each light by its own sky, which holds where all of them show the same sky. In a mosaic a
  panel full of nebula would come out darker for it. The scale is that of the stars two lights have in common; between panels that
  do not touch, that of the catalogue's stars.
- **Heights** come from the blocks that two panels share (`BlockSurface`, `LocalSky`), solved for all panels together. Today's rule gives each
  light one height, the middle of its blocks, and says itself that sets of lights sharing under half of their blocks can leave an edge.
- **A panel fades out towards its edge**, over what it shares with the next one, so that what is left of a difference makes no line.

### Whom a light is judged by

Its own panel. A count of stars or a sky's brightness says little about a light when the others show another part of the sky.

### What comes out

One master for the mosaic, its maps, and a crop to all that any light reached, with what none reached marked as absent. `STACKSEC`
says "reached by any frame". A mosaic of 128 megapixels takes 15 GB as the drizzle works today; done in pieces, each with the lights that touch it,
it fits a card too.

### In this order

| Step | What | Checked by |
|---|---|---|
| M1 | Panels, the centre and the way to each panel, from star lists | made-up mosaics whose places are known: a ring round a centre, a strip, a panel that stands alone |
| M2 | The panels' plate solutions, the canvas, lights laid down in patches | stars of real lights against their place on the canvas; a normal stack to the bit |
| M3 | One scale, heights, fading | a real stack cut into panels, against the whole one |
| M4 | `--mosaic`: which lights belong to it, judging by panel, crop, maps, manifest, the workbench's setting | a made-up mosaic from files to master |
| M5 | In pieces, on a card | the same picture as in one piece |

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
drizzle when `frameCount >= DrizzleOptions.MinFrameCount` (CLAUDE.md, "Deep-Sky Stacking" section),
falling back to AHD + sigma-clip otherwise: below that count, coverage cannot be trusted, so the
pipeline switches to the ordinary registration-and-resample (pull-based, one continuous source per
frame) path instead.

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
- Neither changes the existing same-target stacking path (`DrizzleStrategy`/AHD+sigma-clip); this
  is additive, for the mosaic/wide-angle case only.
