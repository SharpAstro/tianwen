# The atlas the app already has, instead of a link to the one on the web

**Status: P0 SHIPPED (PR #237, 2026-09-10); P4 + P4b(header) + P4c SHIPPED 2026-09-10; P1-P3, P5, P6
and the rest of P4b OPEN.** Raised by the user as *"Lets draft out what needs to be done to use the
actual atlas. Not the browser link."*, and the shape of the viewer half was settled by them once P0
was merged: *"P4c, but with horizon and take time from when we took the frame (this is optional if we
do not have the time or the site), use that new floating thing that is activated if the overlay + sky
mode is selected... grid + overlay become one button, where pressing O once is grid, second item is
grid + overlay, third one is the more advanced sky view. this works as we will show the toolbox that
gives more freedom once in this mode."* See [What shipped](#what-shipped-in-the-viewer) below.

Right-clicking a plate-solved pixel offers **"Open in sky atlas"** (`ImageContextMenu.cs:144`). It
builds a `SkyAtlasLink.For(...)` URL, posts `OpenUrlSignal`, and the host hands it to the shell
(`TianWen.UI.FitsViewer/Program.cs:526`, `TianWen.UI.Gui/Program.cs:225`) -- so clicking it leaves
the application and opens `sharpastro.github.io/tianwen/` in a browser. Both desktop hosts already
contain a full sky atlas. The GUI is looking at one in the next tab.

## Four findings that change what this work is

Each was read out of the code before writing, because each moves an item between "build it" and
"wire it".

1. **The host contract for the atlas is ONE method with three arguments.**
   `SkyMapTab<TSurface>.Render(PlannerState, RectF32, ITimeProvider)` (`SkyMapTab.cs:88`), plus the
   `Bus` and `Logger` setters the GUI assigns at construction (`VkGuiRenderer.cs:401`). Everything
   the map needs travels on `PlannerState`: `ObjectDb` (`PlannerState.cs:225`), the site, the
   proposals, the comets and the planning date. There is no GUI type in the signature. That is the
   whole reason this is a wiring job rather than an extraction.

2. **`VkSkyMapTab` moved into `TianWen.UI.Shared` on 2026-09-09** (`8ef381a2`, "belongs beside its
   pipeline, not in the GUI"), which is the assembly `tianwen-fits` already references. The map, its
   pipeline and its shaders are on the viewer's compile path **today**; nothing new has to be built
   or moved for the viewer to be able to name the type.

3. **The recipe for pointing the atlas at a link already exists, is complete, and is the part nobody
   would rediscover.** `Planner.razor:2082-2135` does three things in a required order: apply `t` to
   `PlannerState.PlanningDate` **before** the pointing (so the first frame is drawn at the right
   instant rather than jumping one frame later), call `SkyMapViewActions.SetView` (which owns the RA
   normalise, the Dec pole clamp and the FOV clamp), and then set
   `SkyMapState.ExternalViewPending = true`. That third step is invisible until it is missing:
   `SkyMapTab.Render` installs a HOME position on its first pass -- the site's LST at the visible
   pole -- and overwrites the pointing on the very next frame. The browser E2E is what caught it,
   *"nothing on either side of the URL could have caught it, because both ends were correct"*. It
   lives in a `.razor` file, which no `--include=*.cs` grep sees.

4. **The GUI half is nearly free; the viewer half is the actual project.** The GUI has
   `GuiTab.SkyMap`, a live `SkyMapState` (`VkGuiRenderer.cs:240`), and a `SkyMapSetViewSignal` whose
   handler is already route-only (`AppSignalHandler.SkyMap.cs:289`). Its two gaps are that the
   signal carries no TIME and that nothing switches the tab. The viewer, by contrast, is a
   **single-widget host**: `Program.cs` renders `imageRenderer.Render(controller.Source, state)`
   every frame and routes input straight to it. There is no mode, no second widget, no
   `AppSignalHandler`, no `PlannerState` and no site.

## What the viewer already has, and what it is missing

Checked rather than assumed, because the answer decides the size of P4.

| Needs | Viewer today |
|---|---|
| `ICelestialObjectDB` | **Present.** `AddAstrometry()` + an `AsyncLazy` that calls `InitDBAsync` (`Program.cs:157`), already handed to the context menu's object resolver |
| Star field / constellations / catalogs | **Present**, embedded in `TianWen.Lib`, which the viewer references |
| `milkyway.bgra.lz` | **Missing.** A GUI-local resource copied to output (`TianWen.UI.Gui.csproj:25`); the map degrades gracefully without it (`MilkyWayAvailable`), so this is one linked `None` item, exactly like the two fonts |
| `PlannerState` | **Missing.** A plain class with defaults whose `Bus` is optional, so constructing one costs nothing; the question is what goes IN it (see below) |
| Site latitude / longitude | **Missing, and the one real design question** |
| A signal router for what the map posts | **Missing.** `AppSignalHandler.SkyMap.cs` is 451 lines and GUI-shaped (planner pins, mount slews, solve-sync) |
| A way to show a second full-window widget | **Missing.** No tab strip, no mode |

## The overlay half is already there

Worth stating before the site, because it shrinks P4. The viewer **already** projects the object
catalog over a solved frame: `ImageRendererBase.RenderOverlays(state, wcs, db)` calls
`OverlayEngine.ComputeOverlays(layout, wcs, db, MeasureText, BaseFontSize)` and then
`OverlayEngine.PlaceLabels` (`ImageRendererBase.Overlays.cs:333-393`). So the host already holds the
DB, already resolves what is in a field, and already does collision-avoiding label placement.

What that does NOT carry over is the rest of a sky map: the whole-sky projection, the Tycho-2 star
field, constellation lines and figures, the planets, the comets, the milky way, and the GPU pipeline
that draws them. Those are `VkSkyMapPipeline` and are the reason P4 hosts the tab rather than
growing the overlay. **The useful consequence is different: the overlay path needs no site at all.**
It is pure WCS. So is every "where am I pointing, what else is in this field" question a photograph
raises.

## The shape: the sky BEHIND the image, on `O`

Not a second screen. `O` today toggles `ViewerState.ShowOverlays`
(`ImageRendererBase.Input.cs:314`), which draws catalog objects over the frame. The ask extends that
same key one step outward: **keep the photograph where it is and draw the sky it came from behind
it** -- milky way, constellations, the star field, the planets, and the horizon underneath, all at
the instant the shutter was open, with the image composited on top at its solved position, scale and
rotation.

This is a better shape than a mode switch, and it is the reason the site question is worth answering
at all:

- **It answers the question the photo actually raises.** Not "show me the sky" but "where in the sky
  is *this*, and what is around it". A separate atlas screen makes the reader rebuild that
  correspondence by eye; a composite states it.
- **The image is already in the right coordinate system.** A solved frame has a WCS; the map has a
  projection. Placing one in the other is projecting the frame's corners (tessellated, so the
  curvature at wide FOV survives) through `WCS.PixelToSky` and then through the map's own view
  matrix. No new astrometry.
- **Zoom becomes one continuous gesture** from the pixel to the constellation, which is what makes
  the milky way behind a widefield worth drawing at all.
- **It subsumes the atlas mode rather than competing with it.** Zoom out far enough and the frame is
  a small rectangle on a whole-sky view, which IS the atlas -- so P4 delivers both, and the context
  menu's "Show in sky atlas" becomes "zoom out to here" rather than a screen change.

What it costs beyond hosting the map: an image layer drawn INSIDE the sky pipeline (its own quad,
tessellated and WCS-projected, alpha over the sky), and a decision about what the chrome does while
zoomed out.

## The site question, which blocks less than it looks like

The site is needed for exactly one family of layers: the horizon and its ground, the Alt/Az grid and
the alt/az readouts. Equatorial mode with the horizon off is a complete, coherent atlas
with no site whatsoever, which is also what the link's own doc comment argues -- a link
*"deliberately carries NO SITE"* because only the horizon overlays are site-dependent and those
should be the recipient's own. **So the resolution chain below is a nicety, never a prerequisite,
and nothing in P4 waits on it.**

**1. The frame, and N.I.N.A. does write it (measured 2026-09-10).** `ImageMeta` already carries
`Latitude` / `Longitude` / `SiteElevation` from `SITELAT` / `SITELONG` / `SITEELEV`
(`Image.Fits.cs:328-330`), NaN when absent, and TianWen stamps the same three on its own captures
(`Image.Fits.cs:883-885`). Scanned 40 lights of the 10P/Tempel set (`SWCREATE = 'N.I.N.A. 3.2.0.9001
(x64)'`): **40 of 40 carry all three**, in decimal degrees, east-positive, plus a `SITENAME`. Two
committed test fixtures from unrelated January and February nights
(`TianWen.Lib.Tests/Data/2026-01-18_*.fits.gz`, `2026-02-15_*.fits.gz`) carry them too, which is the
control that matters: those have never been through the 2026-08-25 SITEELEV amendment that rewrote
525 headers, so the cards are N.I.N.A.'s own and not ours. No `OBSGEO-B/L/H` and no `LAT-OBS` /
`LONG-OBS` anywhere, so `SITE*` is the only spelling worth reading. Caveat: it is the *profile's*
site, not a fix -- the two fixtures disagree by 0.0006 deg (about 60 m) between sessions. Unmeasured
here: SharpCap and other capture software, since this machine holds no such frames.

**2. SOLVE it from the frame's own geometry, which works (measured 2026-09-10).** N.I.N.A. also
writes `CENTALT` / `CENTAZ` (the frame centre's altitude and azimuth) and `AIRMASS`, on every light
in the set. Altitude, azimuth and declination determine latitude through one equation of the
pole-zenith-star triangle:

```
sin(dec) = sin(lat) sin(alt) + cos(lat) cos(alt) cos(az)
```

which has a closed-form solution in `lat` (auxiliary-angle form, the second root discarded by the
azimuth component). The hour angle then falls out of `cos(dec) sin(H) = -cos(alt) sin(az)`, and
longitude is `H + RA - GMST(DATE-OBS)`. SOFA is already here for the last step (`SofaFunctions.Gmst06`,
`SiteContext`). **Run against 9 frames of the 10P set and scored on the `SITELAT`/`SITELONG` the same
headers carry: median error 0.15 deg in latitude and 0.18 deg in longitude, about 16 km.**

**The residual is a header self-consistency limit, not a limit of the maths.** The error is
systematic and decays as the target rises (871 arcsec down to 483 arcsec over five hours), which
looks like refraction until it is measured: recomputing the frame's alt/az from its own `RA`/`DEC`
card against the KNOWN site misses `CENTALT` by +755 arcsec reading the card as J2000 and by -518
arcsec reading it as JNow. Neither convention closes it, so the two cards simply do not describe the
same position to better than about 0.2 deg -- `RA`/`DEC` is what the mount reported, which is the
same reason CLAUDE.md ranks `OBJCTRA`/`OBJCTDEC` above it for a solve hint. The refinement to try
first is feeding the solve the frame's PLATE-SOLVED centre instead of the mount's card, which
removes the pointing-error half; not yet measured.

**0.15 deg is far better than this feature needs**, since the horizon's tilt and the milky way's
placement behind a photo are degree-scale questions. It is emphatically NOT good enough to be reused
as an observatory position for anything astrometric: it is a display site and should be typed as one.

**3. `DATE-LOC` against `DATE-OBS` gives the UTC offset**, hence longitude to about +/-7.5 deg
(+10 h on this set, and the solved longitude 145.0 sits where that predicts). Latitude stays unknown,
so this is a cross-check on (2) rather than a substitute -- but it is free and it is present on every
N.I.N.A. frame.

**4. The user's own profile is a WEAKER fallback than it looks.** `%LOCALAPPDATA%/TianWen/Profiles/<guid>.json`
does carry `SiteLatitude` / `SiteLongitude` / `SiteElevation` (verified here: -37.876389, 145.177778,
72), but the viewer carries no ACTIVE profile and there may be several, and a Store install of Astro
Photo Viewer is on a machine with no TianWen profile at all. So: read it only when exactly one
profile exists, and rank it BELOW the frame's own geometry, which is right for the frame in front of
the reader rather than right for this machine's owner.

**5. OS geolocation is deliberately NOT in the chain.** Windows `Geolocator` is a WinRT/COM call
under NativeAOT, needs a consent prompt and an MSIX location capability for the Store build, and
answers a different question anyway -- where the READER is, not where the PHOTOGRAPH was. A frame
shot from a dark site and opened at home would draw the wrong horizon with full confidence. Park it.

**6. Remember the last site, and let it be typed.** The floor, and what carries a site across files:
a frame that knows where it was seeds the view, and the next frame without one keeps that rather than
losing the horizon. The web build's declined-location fallback, and an address lookup that fills the typed
tier, are #705.

Falling out of all this: `SkyMapTab`'s no-site placeholder says *"Connect a mount to auto-seed, or
set the site manually in the Equipment tab"*, naming a tab this host does not have. It needs a
host-neutral wording, and in the viewer it should not appear at all, since no site now means
equatorial rather than an error.

## Keep the link, demote it

The current menu comment records that copying the link was the FIRST shape and was replaced because
*"it made the reader do the other half of the job"*. This is not a revert of that. The URL is how
you show the sky to **someone else**; the in-app atlas is how you look at it **yourself**, and the
right-click is overwhelmingly the second. So **"Show in sky atlas"** becomes the primary and acts
in-process, and **"Copy sky atlas link"** returns beneath it as the sharing affordance. A host with
no atlas of its own keeps opening the browser, which is what makes P2 shippable before P4 exists.

## Phasing

Tracked by #862, #863, #864, #865.

| # | What | Where | Risk |
|---|---|---|---|
| **P0 DONE** | `FloatingPalette<TSurface>` (DIR.Lib) + a palette on `SkyMapTab` itself carrying the ten layer toggles, the mode and the time / FOV controls. **Independent of every other phase and the first one worth doing**: it is the GUI atlas's first visible control surface and the web atlas's only reachable one. The DIR-level foundation (`Layout.Builder.Anchored` + the palette marks) is already in the pinned 8.15, so this generalises the PDF viewer's `ToolPalette` into DIR.Lib rather than starting one; the viewer inherits it free at P4 | DIR.Lib, `TianWen.UI.Abstractions` | Medium |
| **P1** | Hoist the pointing recipe out of Razor into `SkyMapViewActions.ApplyPointing(state, plannerState, raHours, decDeg, fovDeg, capturedUtc)` -- time first, `SetView`, `ExternalViewPending` -- and re-point `Planner.razor` at it. No behaviour change; the existing E2E is the guard | `SkyMapViewActions.cs`, `Planner.razor` | Low |
| **P2** | GUI: a `ShowInSkyAtlasSignal(ra, dec, fov, capturedUtc)` whose handler calls P1's helper and sets `ActiveTab = GuiTab.SkyMap`. Route-only, per the signal-handler rule | `GuiSignals.cs`, `AppSignalHandler.SkyMap.cs` | Low |
| **P3** | Menu vocabulary: the atlas entry posts a signal instead of carrying a URL, gated on a host-declared "I have an atlas" capability, with the browser link as the fallback item and the copy-link item beside it | `ImageContextMenu.cs`, `ImageRendererBase.ContextMenu.cs` | Low |
| **P4 DONE** | Viewer hosts `VkSkyMapTab`: the milky-way asset, a `PlannerState`, input routing, and the DB init kicked off without blocking the render thread. Ships site-free (equatorial, no horizon), so it does not wait on P4b | `TianWen.UI.FitsViewer` | **The bulk of it** |
| **P4b HALF** (header + remembered tiers shipped; the `CENTALT`/`CENTAZ` solve and the profile read are open) | `FrameSiteResolver` (pure, in `TianWen.Lib`, testable against the 10P headers): `SITELAT`/`SITELONG` -> solved from `CENTALT`/`CENTAZ` + centre + `DATE-OBS` -> single-profile read -> remembered -> typed, each answer carrying its provenance so the UI can say which. Turns the horizon and Alt/Az layers on | `TianWen.Lib`, viewer | Low |
| **P4c DONE** (as a rung of the context ladder, and WITHOUT the tessellated quad -- see below) | The composite: `O` draws the sky behind the frame, image on top, as a tessellated WCS-projected quad inside the sky pipeline; zoom is continuous from pixel to constellation | `TianWen.UI.Shared`, viewer | Medium |
| **P5** | Viewer signal subset: answer search / click-select / info-panel; deliberately do NOT offer pin, slew, planner or solve-sync. Decide whether this is a second small router or a shared one with the GUI's | `TianWen.UI.FitsViewer`, possibly `AppSignalHandler.SkyMap.cs` | Medium |
| **P6** | Web: the item applies the pointing in-process through P1's helper rather than navigating; the URL stays the shareable artifact it already is | `Planner.razor` | Low |

P1 through P3 are one sitting and leave the GUI complete. P4 and P5 are the viewer.

## What shipped in the viewer

**A ladder for the ANNOTATION, and the sky beside it rather than on top of it.** The toolbar's Grid
and Objects buttons became ONE button whose mark says which rung: `O` steps
`none -> grid -> grid + objects`, the rung DERIVED from the two layer flags rather than stored beside
them, so `G` -- which still toggles the grid alone -- moves the ladder with it instead of leaving the
button lit for a layer that is off. `Shift+O` and a wheel over the button walk it backwards. The
palette is what gives per-layer freedom once the sky is up.

**The sky itself was the ladder's fourth rung for one release and has its own button now**
(`ToolbarAction.SkyBackdrop`, the asterism mark, the `Y` key). It reads as one more step of the same
idea and is not: every rung annotates the photograph from the photograph's own solution, while the
backdrop puts a second view BEHIND it, takes the pan clamp off, raises its own layer palette and
re-points the star field. Riding the ladder cost it three ways, and all three came back as user
reports -- *"where's the sky?"*, then *"its still the tri-state overlay?"*:

- it took three presses of `O` to reach, turning on two annotation layers nobody asked for en route;
- it shared one button and one mark with three other meanings, so nothing on the bar said it existed;
- on an UNSOLVED frame the press did nothing whatever, in silence. The backdrop has to PLACE the
  photograph on the sky, so with no WCS it would draw the wrong part of it -- but a rung has nowhere
  to carry a precondition, so the refusal was invisible. The button is dim there with a tooltip
  saying to plate solve first.

**A gesture on the sky is stated on the sky (since 2026-09-22).** The backdrop's view is solved from
the frame's placement: the reference pixel goes where the quad draws it, through the map's
stereographic projection about the pane's centre. That is right and stays; what was wrong was
letting the drag and the wheel remain PIXEL gestures on the frame. The stereographic is
`2 tan(theta/2)` of the angle out, so a pixel of frame movement was worth `cos^2(theta/2)` of sky
under the pointer: half speed with the frame 90 degrees from the pane's centre, a sixth near the far
pole from an M31 frame, and the Southern Cross from a northern frame barely moved. Reported three
ways in one sitting: a slow pan near the SCP, a dampened zoom there, a touch pan near Crux that
"does not work". Now a drag keeps the sky position grabbed at the press under the pointer and a
wheel or pinch keeps the sky position under the cursor, exactly as the atlas does, and the frame's
pan is SOLVED from that (`SkyBackdropView.TryPlaceSkyPoint`, Newton on the two pan numbers with a
Jacobian off two one-pixel probes of `Solve`). The picture still cannot rotate, so the map's roll
remains the frame's rule rather than the atlas's north-up one; near the frame the solve IS the pixel
pan the viewer always did, so nothing changed where it was right. Measured on the M31 frame: six
800 px drags from Dec +41 to the pole moved the centre 19.8 degrees each, first and last alike, and
three wheel steps on the SCP marker with the frame 131 degrees away moved it 0.03 px. The same
sitting fixed the wheel at the floor: the pan-zoom controller clamped at ITS floor (0.01), not the
backdrop's, so every notch past the whole sky still shifted the pan for a zoom the layout then
refused and the sky slid sideways; the controller is now seeded with the backdrop's floor
(`SeedPanZoom`) and a notch there is the no-op it reports. Pinned by `ViewerSkyGridTests` (a drag
and a wheel far from the frame, a wheel at the floor) and `SkyBackdropViewTests` (the solve near and
113 degrees out, and its refusal at the antipode).

`ShowSkyBackdrop` is INTENT and `SkyBackdropActive` is capability, deliberately apart: an unsolved
frame remembers the request and honours it the moment a solve lands. `Y` because the sky's own
palette claims `G A H C B S O D E M` and `V` the moment the backdrop is up -- exactly when you would
reach for the key that switches it off -- and `Shift+O` is the ladder's reverse step. Pinned by
`ViewerSkyButtonTests` and `ViewerActionsTests.TheLadderNeverTouchesTheSkyBackdrop`.

**The photograph stays the master; the sky follows it.** The draft proposed drawing the image as a
tessellated WCS-projected quad INSIDE the sky pipeline. What shipped is the reverse and is far
smaller: `SkyBackdropView.Solve` reads the viewer's existing placement (zoom, pan, fit, crop) back
through the frame's own WCS and states the same view in the map's terms -- centre, roll, field of
view and handedness -- and the map draws under the image quad. Nothing about the image pipeline
changes and every existing gesture keeps working. The tessellation the draft wanted was for the
projection difference, which turns out not to need modelling (below).

**Measured against the frame's own header** (a 10P/Tempel drizzle master, 4114x2711 at 4.72"/px,
5.4 degrees across, driven live and read back through the inspector's new `skyCentre*` telemetry):

| | header | live | agreement |
|---|---|---|---|
| centre RA | 22.136114 h | 22.136064 h | 2.7 arcsec (0.57 px) |
| centre Dec | -30.315830 deg | -30.315138 deg | 2.5 arcsec (0.53 px) |
| field of view | 4.6993 deg | 4.7002 deg | 0.019 percent |
| roll | rotation 92.654 deg | -87.348 deg | exactly rotation - 180 |
| parity | det(CD) > 0 | not mirrored | consistent |

The half-pixel residual is the pixel-centre convention plus `CRPIX` not being exactly the image
centre. `SkyBackdropViewTests` pins the same claim in units nobody has to interpret: it projects the
frame's four CORNERS through the map's own projection and asserts they land where the image quad
draws them, under rotation, both parities, near the pole, panned and zoomed. Disabling the roll fails
7 of its 15 cases; asserting only the centre would fail none of them, which is why it asserts corners.
The live composite was then checked a second way, which is the one worth repeating on a new frame:
turn the map's own object layer on and both engines draw the same catalogue objects outside the
frame -- the image's overlay from its WCS, the map's from the view matrix -- and their markers
coincide.

**Three findings the draft did not have, each of which fails silently:**

- **A rotation cannot fix PARITY.** Roughly half of all light paths put east on the other side of the
  frame, and a star chart laid behind such a photograph is its mirror image however it is rolled --
  every star lines up along one axis and walks off along the other, which reads as a wrong plate
  solution rather than as handedness. `SkyMapState.MirrorView` negates the view's right axis AFTER
  the roll (taking `up` from a negated right would be a 180 degree rotation instead, leaving the
  handedness exactly as it was). A reflection is still ORTHOGONAL, so the projection maths is
  untouched: the inverse stays the transpose, which is what `UnprojectWithMatrix` assumes.
- **The cached image layer would blit OVER the sky.** It clears to opaque black across the whole
  pane, so everywhere the picture does not reach -- exactly where the sky is worth looking at -- the
  blit would paint it out. It stands down while the backdrop is on and says so in its own miss
  diagnostic (`the sky is drawn behind the frame`, readable from the inspector).
- **The two projections do not need reconciling.** A frame's WCS is gnomonic and the map is
  stereographic; they agree exactly at the view centre and separate by about `theta^2 / 4` of the
  distance out to a point `theta` away. That is a hundredth of a pixel at the corner of a
  one-degree frame and 1.85 px on a ten-degree one -- and it is only ever visible at the frame's
  BORDER, since the photograph is drawn opaque over everything inside it.

**The view is solved by PROBING, not derived from the CD matrix**: three `WCS.PixelToSky` calls (the
pane centre, one pixel right, one pixel up) answer all four unknowns, so the solver needs no opinion
about FITS conventions, matrix handedness or which way the map's east points, and a convention that
changes on either side moves both probes together. What it cannot express is a NON-CONFORMAL frame (a
sheared CD, or different column and row scales): the map's view is rigid, so such a frame matches
along the vertical and drifts along the horizontal. Real frames are square-pixel and shear-free to
well under a pixel, and one that is not is already drawn with the wrong aspect ratio by the image
quad.

**What `ViewDrivenExternally` turns off, and why each matters.** The home pass (which overwrites the
pointing on the first frame and again whenever the site changes), the roll servo (which walks a
matched rotation back to celestial north over about a second), and the map's own pan and zoom (which
would move the sky out from under the picture). Also the map's info strip and centre crosshair, which
the viewer's own status bar and content have already answered -- and which would be drawn UNDER the
photograph anyway. It is deliberately not a MODE: everything else about the map is identical either
way, and a mode invites a second answer for each of them.

**Site and time come from the frame, and degrade separately.** `FrameSiteResolver` (pure, in
`TianWen.Lib`, with `FrameSite` carrying provenance) reads `SITELAT`/`SITELONG`, remembers the last
site across frames so a folder walk does not lose the horizon on an arrow key, and reads an exact
`(0, 0)` as UNSET rather than as the Gulf of Guinea -- capture software writes the profile's site
whether or not anyone filled it in. `DATE-OBS` puts the planets, the comets and the horizon where
they were while the shutter was open (a missing one parses to year 1, so the test is for a plausible
instant rather than for a null). No instant means the wall clock; no site means no horizon and no
Alt/Az grid, and everything else is unchanged.

**Layer availability became honest, which the GUI needed too.** `SkyMapLayer.IsAvailable` was carried
by the milky way alone; the horizon and the Alt/Az grid now require a site
(`SkyMapState.SiteAvailable`, stamped per frame from the resolved `SiteContext`) and the mount
reticle requires a mount. The viewer is the host where all three are routinely absent, and an
unavailable layer is drawn dimmed and leaves its key UNHANDLED rather than swallowing it.

**The palette comes along without its key hints.** It doubles as the map's legend in a tab host,
where those ten letters are the only way to reach the layers; in the viewer every one of them already
means something else (`S` detects stars, `C` cycles the channel, `D` the demosaic), so a printed key
would be a row teaching a shortcut that does something quite different.

**Two things fixed on the way past.** The Objects button demanded an ALREADY-created object catalog
to be enabled at all, so a frame carrying its own WCS -- rather than one solved here, which warms the
catalog on the way -- could never reach the overlays: a disabled button cannot warm the database it
is waiting for. The rung now asks for the catalog itself, once, off-thread, from the render pass
rather than from each of the three inputs that can move the ladder. And the viewer's inspector now
reports `PaintedRegions()` rather than its own registered ones, because the renderer is a
`CompositeWidget` now and the palette's rows live on the map: without it an agent could see a panel
in a screenshot and had no way to address it.

### What the live review changed

Six rounds of driving it against a real frame, each of which moved a decision the desk could not
have settled:

**The sky's LINES cross the photograph; its IMAGERY stays behind it.** The first build drew the
whole map behind the frame, which is right for a star field and wrong for a constellation: a figure
line that stops at the frame's edge and resumes on the far side reads as two unrelated marks, and
the boundary you most want to place is the one running through your subject. The pass is now split
by KIND (`SkyMapDrawPhase.Backdrop` / `Lines`), not by convenience -- imagery (twilight ground,
milky way, star field, horizon fill) under, continuous geometry (figures, boundaries, the grid, the
horizon line, the meridian, Alt/Az) over, with each label riding with the thing it names. **Point
markers stay UNDER**, because the photograph shows those objects itself and a marker over a star it
is a marker FOR hides the evidence.

**One grid switch, two grids, and geometry picks which -- the third arrangement, not the first.**
The first put a second checkbox in the palette, so turning "grid" off showed MORE grid (the fine
per-pixel one going away, the map's coarse one appearing behind it), which is correct and
unreadable. The second removed the palette's row, which left a layer that answered its key and
appeared nowhere, on the panel whose whole purpose is to make the layers visible. What shipped is
ONE switch with two faces: the ladder and `G` write the viewer's flag, the palette's Grid row writes
the map's, and whichever moved since the last frame wins (`_lastSkyGridFlag`). Which grid then
DRAWS is not a choice at all.

**That handover is at 20 degrees FROM THE TANGENT POINT, and the pole is why it exists.** The frame's
grid is drawn on the frame's own TANGENT PLANE, and a tangent plane cannot represent a point 90
degrees away: near the south celestial pole the meridians swept past it instead of converging, which
is what the live review caught. `PaneGridMaxTangentAngleDeg = 20.0`, compared against
`SkyBackdropView.MaxTangentAngleDeg` -- how far the pane's furthest corner lies from the frame's
reference pixel -- hands over to the map's spherical grid before that can happen. **The bound is a
judgement, not a measurement**: the gnomonic-stereographic separation is about 0.8 percent of the
distance out at 10 degrees and 7 percent at 30, so 20 is where a whole-pane grid stops being worth
its error. One constant if it proves wrong in use. What the reader sees at the handover is a change
of DENSITY, which is honest -- they are grids of different things -- while the COLOUR is now one
definition (`SkyMapColors.GridLine`, read by both GPU backends and
`image.frag`) and no longer changes with it.

**The first version of that gate read a FIELD OF VIEW, and that is the whole bug.** It asked the map
for `State.FieldOfViewDeg`, which is the map's own projection parameter and says nothing about how far
past its reference the FRAME's deprojection is being extrapolated -- so the frame's tangent-plane grid
went on drawing at a view with the south celestial pole on screen. Reported as *"at 10 percent, grid
looks okay, at 12 percent, not"*, where the good one was the map's spherical grid and the bad one the
tangent plane; measured, the tangent angle at that zoom is over 60 degrees while the nominal field is
a small fraction of it. The measure is computed IN the tangent plane (`theta = atan(r * scale)`, exact
for a gnomonic projection, monotonic in r, cannot wrap) rather than by deprojecting the pane's corners
through the WCS -- **asking the WCS about a corner far outside the sensor is the very extrapolation
the gate exists to catch**, so a guard built on it would share the failure. Default
`double.PositiveInfinity` until a solve has run, because the spherical grid is correct everywhere and
is therefore the safe default of the two. Pinned by four cases in `SkyBackdropViewTests`, including
monotonicity across nine zooms and the NaN answer for a frame with no usable scale.

**A grid's labels read the SAME solution as its lines: the tangent plane, never the SIP-corrected one (#1994).** The grid
shader is given CRPIX, CD and the reference sky point and nothing else, so its lines, which the pane-wide pass carries across
the frame's edge into the backdrop, are the frame's tangent-plane grid. The labels at the picture's edge were placed through
`WCS.PixelToSky`, which applies the SIP polynomial, so on a distorted frame each named a declination its line was not on, by
the distortion at the edge (a few px at the test's declinations with about 20 px of distortion at the edge). **The larger
part of the owner's roughly constant 57 px was the label TEXT, not the transform**: `FormatDecLabel` and `FormatRALabel`
floored the minutes of a value like -29.9 deg (0.9 x 60 = 53.99999) and printed `-29d53'` on the line that is `-29d54'`, one
whole arcminute (50 px at 132 % on the test's field) from the line it names; both now round the total seconds to the label's
precision before splitting into units (they are `EquatorialGridSpacing.DecLabel` and `RaLabel` since 2026-12-25, where the lines and
the labels get their one spacing: `polar-alignment.md`, "The grid at a pole"). The map draws no Dec labels
of its own while the pane-wide grid holds (`SuppressOwnGrid`), so there was never a second grid, only the labels disagreeing
with the lines they name. `RenderGridLabels` now goes through `ImageRendererBase.GridWcs`, the one statement of what the
shader draws; a backend that gives its grid the distortion owes the labels the same solution. Past the tangent handover the
map's spherical grid draws instead and is rigid, so it meets the frame's grid only where the frame has no distortion, which
is a limit of the map's view and not a transform in disagreement. Pinned by
`ViewerSkyBackdropAgreementTests.GridLabelsSitOnTheLinesThatContinueIntoTheBackdrop` at DPI 1 and 1.5 (two declinations
leave the picture through its right edge, each within 1 px of its line; it fails with the fix reverted, 51.8 px).

**A pane-wide grid needs its own shader mode, and its own UBO slot.** `image.frag` gained a
`gridMode == 2` branch that returns the grid alone on transparent black, drawn as a second pass over
the whole pane rather than the image quad; `StretchUboSlots` went to 3 because a Vulkan UBO is read
at EXECUTE time, so two draws sharing a slot both get the second one's uniforms.

**The zoom flip was the solver extrapolating outside the sensor.** Zooming out far enough made the
sky snap to a mirrored orientation. The probes were being taken at the PANE centre, which at a
wide-enough zoom is far outside the frame, where a gnomonic deprojection wraps past 90 degrees and
comes back with a direction on the other side of the sky. They are taken at `CRPix` and one pixel
either side now -- always inside the sensor, whatever the view does -- and the view is fitted as a
rigid rotation through those three points. **The first regression test for it passed against the
sabotaged code**, because zooming about the frame's centre keeps the probe on top of the answer; it
zooms about a fixed off-centre anchor now and fails at 8 percent on the old probe.

**The "?" panel is a menu.** It had grown to about 35 rows, which runs off a laptop screen -- and
the one panel someone opens when the viewer has misbehaved is the worst one to have running off the
bottom. The root is now nine rows with marks, drilling into *Keyboard shortcuts* and *AI
enhancement*, each page's row 0 being the way back so the handler needs no per-page bookkeeping.
**The re-open has to be DEFERRED by a frame**: the dropdown closes itself after its selection
callback returns, so opening the next page from inside that callback is undone a moment later and
the panel simply vanishes.

**Two smaller ones from the same session.** The palette's default position is derived from the
histogram's own metrics rather than a constant, because it opened on top of it; and the context
menu's "Open in sky atlas" says "(web)", because in a viewer that now draws the sky itself, an entry
that opens a browser owes the reader that word.

**Four more from a second sitting at the same frame, of which three were only visible from the
arranged geometry rather than from any screenshot:**

- **The EQ grid has ONE colour because it now has one definition.** `SkyMapColors.GridLine`
  was already canonical -- both GPU backends read it, the CPU renderer held a duplicate literal of the
  same numbers -- and `image.frag` was the outlier with a cyan of its own, so the 20 degree handover
  changed colour as well as density. The shader reads it from the UBO now, written there
  unconditionally rather than passed as a parameter: it is not a per-draw choice, and a parameter is
  something a caller can forget.
- **The pan lets go of the frame while the sky is behind it.** The clamp confined the frame to cover
  the pane zoomed in and sit inside it zoomed out, which is right for a picture on a background and
  wrong for a picture on the SKY -- it is what stops the sky beside the photograph being brought to
  the middle of the pane. Free only while `SkyBackdropActive`, i.e. while the backdrop is DRAWN and
  not merely switched on, so an unsolved frame keeps the confined pan instead of turning loose over
  blank ground. An intermediate version that kept a quarter of the frame on screen was tried and
  rejected by the user on sight: it still reads as clipped, only later.
- **"The top bar is flickering" was a relabelling button dragging the run sideways.** The toolbar is
  packed left to right, so a button whose label changes width shoves every button after it along, and
  Zoom relabels continuously as the wheel turns ("Fit", a ratio, a percentage). Measured from two
  inspector snapshots one zoom apart: Zoom 107.1 -> 133.5 px, with AutoCrop, Overlays, Stars and
  Enhance each moving by exactly that 26.4 px. Zoom and Enhance reserve their widest label now. **Not
  a damage-tracking bug**, which is where this looked like it was going -- the per-swapchain-image
  damage that made P15's tooltip read as a flicker is a real mechanism and was the wrong suspect here.
  The tests say which cases have teeth: with the reservation removed only "800%" and "1:16" move the
  run, while "Fit", "51%" and "1:4" all measure the same, so a suite of three-character zooms would
  have passed straight over it.
- **A share link about an OBJECT names it.** The menu knew "NGC 7204A" and the link carried
  ra/dec/fov/t alone, so the atlas opened on the right sky with nothing picked out of it. Writer-side
  only -- the web build already parses `object=` and re-tries the resolve as the catalog and the comet
  set arrive. The token is the DESIGNATION falling back to the name (a catalogue number is what the
  search resolves unambiguously), and `EscapeObjectToken` moved onto `SkyAtlasLink` because that class
  is where the link's vocabulary is defined for both ends and the web had grown its own copy of the
  keep-the-slash-literal rule.

**Open questions the draft listed, as answered by what shipped:** the sky FOLLOWS the file (site and
instant are restated per frame, with the site remembered when a frame does not carry one); the chrome
does NOT change when the view zooms out past the frame (the toolbar and histogram keep describing the
image, and the map's own chrome stands down instead); Grid and Objects DID lose their separate
buttons, which is what paid for the third rung. Search in the viewer (P5) is still open.

**What is left here:** P4b's geometric solve from `CENTALT`/`CENTAZ` and its single-profile read (the
header tier covers every N.I.N.A. and TianWen frame measured, so this is for third-party captures);
P1-P3, which are the GUI half and unblocked; P5's signal subset; and P6's web build. First-open cost
measured on this machine: a 45 ms seed build plus a 654 ms async Tycho-2 build off-thread, 6 ms of it
on the render thread to swap -- the map's own existing behaviour, not new.


### Deferred from the 2026-09-10 sitting (HIGH PRIORITY)

Everything raised while driving the shipped backdrop that was deliberately NOT built, recorded here so
the next pass starts from the findings rather than from the screenshots. The user's instruction on
locking the release scope was *"as long as we track everything we skipped in a plan, with high prio"*.

- ~~**P5's click-select**~~ / ~~**hover versus click**~~ -- **CLICK, chosen by the user 2026-09-10, and
  SHIPPED.** *(Amended 2026-09-20: the atlas now HIGHLIGHTS on hover as well, and this decision is
  untouched by it. The question settled here was which gesture SELECTS, and the answer is still the
  click. What the answer left open was that, on a field of overlapping markers, nothing told you
  which object a click would take, so finding out meant clicking and reading the panel -- which is
  what the 2026-06-08 self-note "sky atlas bug: obj selection" turned out to be. The wash says it
  before the press and changes nothing about the press. Both come from one resolver,
  `SkyMapSearchActions.TryResolveHit`, so the highlight cannot name an object the click would not
  take; see `SkyMapTab.Hover.cs`.)* *(Amended 2026-09-22: the wash takes the hovered object's OWN
  SHAPE. It was a disc of the hit radius clamped to 36 px, which over M31 read as a mark on the
  galaxy rather than the galaxy lit, and the bigger the object the less of it the wash said. The
  hover target now carries the object's type and shape, looked up once at resolve time, and the
  wash is the same ellipse the selection ring and the [O] outline draw for it, from the one solver
  `SkyMapTab.TrySolveShapeEllipse`, filled through the abstraction's affine fill. The disc stays for
  a shapeless object and for a star. And the FITS viewer has the same wash now, which it never had:
  `ViewerState.HoverObject`, resolved through the click's own chain `ResolveObjectAt` (marker,
  label, catalogue, then the map beside the picture) and ringed by the selection's own solver
  `SolveObjectRing`, so the wash under the pointer is the ring a click there would draw. The viewer
  budgets a resolve per four pixels of travel and repaints only when the answer changed, because it
  repaints only what a move changed; a declared region, the object panel and its links first, claims
  the pointer and no wash resolves through it. Pinned by `SkyMapHoverAndPictureTests` and
  `ViewerObjectSelectionTests`.)* *(Amended 2026-09-28: the resolver picks in two tiers. An object
  that CONTAINS the pointer -- on its drawn marker, 12 px from the centre, or inside its drawn ellipse --
  beats one the pointer is only near, and the smallest drawn footprint wins among them; the 20 px
  tolerance applies only when nothing contains the pointer. Nearest-centre-within-20-px let every
  cluster in the LMC claim a disc of the galaxy around it, so a sweep flipped the wash at each one; a
  120 ms settle hid that by delaying every answer, and the atlas felt sluggish for it. The settle is
  gone. Pinned by `ASmallObjectInsideABigOneTakesThePointerOnlyOnItsMarker`, whose 16 px case fails
  against the old rule.)* `FindObjectAt` (`ImageRendererBase.ContextMenu.cs`) already resolved the nearest
  catalogued object at a pixel from the frame's own WCS and `DeepSkyCoordinateGrid`, with an FOV-scaled
  tolerance, and had been wired to right-click ALONE for weeks: what was missing was downstream, since
  the viewer had no notion of a SELECTED object and so nowhere for a left click's answer to go. It
  needs no sky map -- the resolver is WCS plus catalogue -- so it works at every rung of the ladder.
  - **`ViewerState.SelectedObject`** (a `ViewerObjectSelection`) is the missing half: name,
    designation, the OBJECT's own coordinates, and the identification stack, all resolved ONCE at the
    click. The highlight, the info panel and the atlas link then agree by construction, none of them
    touches the catalogue on the render thread, and a selection survives the catalogue becoming
    unavailable afterwards.
  - **It fires on the tap RELEASE, never the press** (`_pressToSelect`, `TapSlopPx = 4`), because a
    press on the picture is the start of a pan: on the press, every drag would select whatever was
    under the finger. Same tap-on-release model the file list uses.
  - **Dismissal has two routes**: a click on empty sky, and Escape -- which clears the selection
    BEFORE it means quit, and is itself preceded by any open dropdown, since that claimed the
    keyboard by painting. A selection is not a keyboard claimant (it paints no panel), so the Escape
    branch has to know about it; that asymmetry is what `ViewerEscapeTests` now pins.
  - **The ring draws with the OVERLAY OFF** and carries the name, because a click resolves an object
    at every rung and a selection that draws nothing cannot be told from a click that missed. Two
    concentric rings in `UiPalette.Accent` -- a pair so it cannot read as a marker, and the accent so
    Night mode gets a ring with no blue in it.
  - **The ring is where it is through `WcsAnnotationLayer.ImageToScreen`, like every other WCS-drawn
    thing, and that took a second fix (2026-09-11).** The ring shipped with the same private `- 1` the
    catalogue markers had carried since March, kept deliberately so it stayed concentric with them;
    measured against the star overlay, which draws the picture's own detected centroids, both were
    1.5 image pixels off the star (12 screen pixels at 8:1). It was the unswept half of the 2026-09-05
    CRPIX fix: ten consumers, a GPU shader and one compensating test, none of which that fix could
    reach. One rule now, one origin (the placement, so a display crop moves every overlay with the
    quad), pinned against the picture's own quad rather than against the rule. The whole account is in
    [plate-solver-performance.md](plate-solver-performance.md), beside the CRPIX fix it completes.
  - **The selection gets its OWN atlas entry** rather than re-pointing the positional one. The
    existing entry opens the atlas at the pixel that was right-clicked; quietly aiming it elsewhere
    whenever a selection exists would make a positional action mean different things depending on
    state. Both are offered, each labelled with what it acts on, and the selection's is skipped when
    the click resolved that same object.
  - **A real defect fell out of writing the tests: the resolver named objects the overlay never
    draws.** Its own remarks claimed it "can only ever name something the overlay would have drawn",
    and it applied no TYPE gate -- so a click on the middle of M42 answered **HH 1146**, a Herbig-Haro
    object (`ObjectType.HerbigHaroObj` is in neither `IsExtendedObjectType` nor `IsStarType`, exactly
    like the star-forming regions the overlay filters out on purpose). Fixed with the overlay's own two
    predicates, asked from the same class. It reached the right-click menu too, which had been naming
    them since P28.
  - **What that investigation measured, worth keeping:** M42's core holds NGC 1976, HIP 26221 and
    HD 37022 (the last two being one star) within **0.2 arcseconds** of each other, plus five HH
    objects inside 12 arcseconds -- while a click quantises to a whole image pixel (2 arcseconds at
    2"/px). So at the centre of a bright nebula "nearest centre" is decided by the rounding, and a
    click there can legitimately answer the embedded star rather than the nebula. **The catalogue
    search ignores EXTENT by design** (an object's shape is not consulted), which is why the test
    fixture is M51 -- nearest other drawn object 265 arcseconds, an order of magnitude outside the
    tolerance -- and why M42 is the right fixture for the type-gate case and the wrong one for
    everything else.
  - **With the overlay ON, what is DRAWN is asked first (2026-09-12,
    [viewer-prerelease-fixes.md](viewer-prerelease-fixes.md) P34):** the marker enclosing the tap,
    then the label under it, then the catalogue search above -- which now walks every grid cell the
    tolerance reaches rather than the one under the tap. A tap on a label used to answer whichever
    centre was nearest the letters (a neighbour three times in seven on the 10P master, nothing
    once), and the ring's name landed on the overlay's own label for the same object. The selected
    object's overlay label now steps aside for the ring's name, whose box is reserved.
  - **Decided (owner, 2026-10-27, #709): the catalogue search applies the overlay's MAGNITUDE cutoff.**
    A catalogue click names only what the overlay draws at that field of view, through
    `OverlayEngine.GetExtendedMagCutoff` / `GetStarMagCutoff` (with the constellation-figure floor, and
    `OverlayEngine.PassesMagnitudeCutoff` saying which objects with no magnitude pass) at the SAME field
    the overlay's gather uses (`OverlayEngine.ViewFieldArcmin`); the hover wash and the right-click menu
    share the resolver, so they take it too. Pinned by
    `ViewerObjectSelectionTests.ATapNeverNamesAnObjectFainterThanTheFieldsCutoff` and
    `ATapNamesAStarOfUnknownBrightnessOnlyOnANarrowField`.
    Clicking a STAR is a different resolver (below), which takes no cutoff.
- ~~**Clicking a STAR is a different resolver.**~~ **DONE 2026-10-27 (#708).** The frame's stars
  (`IPreviewSource.Findings.Stars`) are DETECTED CENTROIDS, not catalogue entries, so it is a
  nearest-centroid search over the star list, not `FindObjectAt`: `StarList.NearestAt`, measured in IMAGE
  pixels off the star's own HFD (radius HFD/2, floored at `StarList.MinHitRadiusPx`), so the answer
  is the same at every zoom and takes no magnitude cutoff (#709). The result is `ViewerState.SelectedStar`
  (exclusive with `SelectedObject`, ringed at its centroid, cleared by Escape, an empty-sky tap or Close),
  and it shows a floating panel (`StarInfoPanel`, painted by `RenderStarPanel` where the object panel
  paints, in its palette and with its Close) of HFD, FWHM, SNR, ellipticity, flux, local background,
  centroid and, only with a WCS, RA/Dec. The panel is one declared tree (`StarInfoPanel.Build`, floated
  by `Layout.Builder.Anchored`; its height is the engine's measurement). The click and the hover wash
  share ONE precedence, `ResolveClickTargetAt` (marker, label, detected star, catalogue, backdrop), so
  while a click would take a star no catalogue object is washed. Pinned by `ViewerStarSelectionTests`,
  `ViewerStarSelectionPanelTests` (the rows) and `ViewerE2ETests.ATapOnADetectedStarShowsItsPanelAndClosePutsItAway`
  (DPI 1 and 1.5).
- ~~**No info panel for a viewer selection.**~~ **DONE 2026-09-11**, in two steps raised by the user in
  one sitting: *"the GUI sky atlas has clicking on extended objects + labels etc + a dedicated info
  panel, why don't we have that here?"*, then, once the shape of the answer was in view: *"see if we
  can put this into shared, with optional extra stuff like PanelDisplayOptions.PinButton etc?"*
  - **The panel's content is shared with the atlas (`ObjectInfoPanel`, `TianWen.UI.Abstractions`); its
    placement is not.** Every row's text, which buttons exist, and their sizing all live in one static
    class the atlas's `SkyMapTab.Search.cs` and the viewer both call into with their own rects and
    colours -- the split is deliberate, because the atlas floats its panel bottom-left over a
    whole-sky projection and the viewer puts it over a photograph, so the geometry is legitimately
    per-host while the strings and the row logic are not. An action is a CALLBACK
    (`PanelActions.Goto`/`ViewInPlanner`/... ), never a flag, so a host that wires none of the mount
    actions gets a panel that simply has no mount buttons on it -- the viewer passes only `Close` and
    its links. (Open-in-atlas was a button here until 2026-09-18; it is the `AtlasUrl` link now, beside
    the Wikipedia one, because both leave the app.) Equivalence for the atlas was checked ARITHMETICALLY (the design text-block height,
    row count and button widths matched line for line) rather than assumed, since the whole point of
    the move was that a shipped panel changes nothing a user can see.
  - **The viewer's own `ViewerState.SelectedObject` is now a `SkyMapInfoPanelData`, not a bespoke
    `ViewerObjectSelection`.** The two used to sit side by side, and every field on the bespoke record
    (name, designation, RA, Dec) duplicated one already on the panel's own payload -- exactly the kind
    of drift risk the panel hoist itself was built to avoid, just one layer further out. The one thing
    `ViewerObjectSelection` had that the panel payload does not -- an "identification stack" printed as
    several lines -- turned out to be unneeded: `CelestialObject.DisplayName` already falls back to the
    canonical designation with no common name, so `SkyMapInfoPanelData.Name` alone is what the ring
    label and the panel title both wanted. The atlas-token rule ("designation, falling back to name")
    that lived on the retired record AND, separately, inline in `ImageContextMenu` is now
    `SkyAtlasLink.TokenFor` -- one rule, in the one class that already owns the rest of the token
    vocabulary (including its escaping).
  - **The user chose "the capture instant" for Alt/Az and rise/transit/set** over "now": *"'Where was
    it when you shot this' -- reads off DATE-OBS, matches everything else in the panel, and is the
    question a photograph asks... Omitted entirely when the header carries no site."* Both the site
    (`FrameSiteResolver.FromHeader`) and the capture time (`FrameSiteResolver.CapturedAt`) are read
    ONCE, at the click, in `ImageRendererBase.BuildSelectionPanelData` -- never re-solved off a live
    clock, which is right for the sky backdrop's horizon and wrong for a still photograph's "where was
    it". **Either being unknown disables BOTH rows, not just the one that is missing**: an Alt/Az with
    no honest instant to answer for is not more honest than an omitted one, and `SiteContext`/
    `RiseTransitSetHelper` both fail SILENTLY on a NaN site (a false return, never an exception) rather
    than reporting the gap -- so the render code reads `SkyMapInfoPanelData.AltDeg` being NaN back as
    the one reliable signal that neither was answerable, rather than re-deriving the same test a second
    time from the header. Pinned with an INDEPENDENT altitude formula (not a literal, which would drift
    the moment the catalogue's coordinate for the fixture object is refreshed) in
    `ViewerObjectSelectionTests.WithASiteAndACaptureTimeTheSelectionCarriesAltAzAtThatInstant`, and
    verified by sabotage: forcing the site/time gate to `false` unconditionally fails exactly that one
    test and no other.
  - **The docked info panel's old "Selection" section is gone.** Everything it printed (an
    identification stack) is now the floating panel's job, with room for what the strip never had
    (Alt/Az, rise/transit/set, a footnote naming the capture instant).
  - ~~**A click on the panel's BLANK area was not swallowed.**~~ **DONE 2026-09-11, in BOTH hosts
    together.** Only the buttons and the close X registered a clickable region, so a press anywhere
    else on the panel reached whatever was behind it -- a re-selected map object in the atlas, a
    cleared selection in the viewer, indistinguishable from a click that missed. Each panel's
    background/border fill is now ONE no-op `Clickable` (`"InfoPanelBackground"` on the atlas,
    `"SelectionPanelBackground"` on the viewer) covering the whole panel, registered BEFORE the
    button/close `RenderLayout` calls so those still win where they overlap it -- the region only
    ever catches a press the buttons did not. `SkyMapInfoPanelClickTests` (atlas, via
    `HitTestAndDispatch` directly) and `ViewerObjectSelectionTests.APressOnThePanelsBlankAreaDoesNot-
    ClearTheSelection` (viewer, end to end through the real input dispatch) both pin it, and both were
    verified by sabotage: removing the `Clickable` reproduces the reported symptom exactly (the
    viewer's `SelectedObject` reads back `null`) and fails only that one test.
  - **Review pass, 2026-09-11.** Four things the hoist left behind, fixed together.
    - **The panel's BOX now comes from the same place its content does.** `DrawInfoPanel` still
      carried `348f` wide and `205f`/`250f` tall as literals while `ObjectInfoPanel` computed its own
      for the viewer, and a third copy sat in the atlas's click test -- which is precisely the drift
      the hoist existed to close: a row added to the shared panel would have grown the viewer and left
      the atlas with a box sized for rows it no longer had. All three now ask
      `ObjectInfoPanel.DesignWidth` / `DesignHeight`. **This is a visible change to the atlas panel**,
      and the only one: the literals carried about 57 design units of dead space below the text (86
      with a sparkline), so the panel's bottom edge stays where it was and its top comes down to meet
      the content. Nothing about what it says or where its buttons sit moved.
    - **A chromeless host draws no floating panel** (`ViewerState.HideChrome`, the same gate the
      status bar, the dropdowns and the tooltip already use). The docked section this replaced was
      suppressed in the live-session / polar-align / guider previews by their own
      `ShowInfoPanel: false`, and the floating one inherited no such gate -- it held only by accident
      of those hosts not routing input to the embedded viewer (`GuiderTab.HandleInput` returns false)
      and of `ForAnnotatedExport` building a fresh state that never copies `SelectedObject`. Now it is
      a rule rather than a coincidence, pinned by `AChromelessHostDrawsNoFloatingPanel`.
    - **Neither panel climbs out of the top of its host rect.** Nothing clips either one (both draw
      after the content's clip is closed), so in a pane shorter than the panel it has to overflow
      somewhere, and the clamp only chooses which end is lost: the button row off the bottom rather
      than the object's NAME off the top, which is the row the panel exists for and the one the ring
      on the picture is silently agreeing with. Pinned by
      `AShortPaneKeepsThePanelsTopInsideTheImageArea`.
    - **The atlas click test names the region it expects.** It asserted only `ShouldNotBeNull`, which
      any region claiming that pixel satisfies; it now asserts `"InfoPanelBackground"`, matching its
      own sibling case. Each of the three behavioural changes above was sabotage-verified separately:
      removing it fails exactly its one test and no other.
  - ~~**The selection ring is always the two-circle fallback in the viewer.**~~ **DONE 2026-09-11.**
    `ImageRendererBase.TryDrawSelectionShape` rings an extended object with its own projected ellipse
    and only a star or a shapeless entry now falls through to the circles. Every input is the one the
    `[O]` overlay already uses for that same object -- `OverlayEngine.ChooseMarkerKind` for whether an
    ellipse is owed at all, `layout.Zoom / (WCS.PixelScaleArcsec / 60)` for the arcmin-to-pixel
    conversion, `OverlayEngine.ComputeScreenPA` for the angle -- which is what makes the ring
    CONCENTRIC with the outline drawn underneath it rather than approximately on it, and is why
    nothing here re-derives the shape from the CD matrix: the overlay probes the WCS and so does this.
    Three decisions worth keeping:
    - ~~**Still a pair.**~~ **One ring since 2026-09-22.** It was kept a pair (the outer a UNIFORM
      scale of the inner, because a constant pixel offset rounds an edge-on galaxy off) so that
      "selected" would mean one thing on the surface, and the uniform scale is exactly why it could
      not work: the rings sit 4.5 px apart along the major axis and 4.5 times the axis ratio apart
      along the minor, 1.6 px on M31, less than the strokes, so the pair fused into one line along the
      sides and split into two at the ends. Measured on the first anti-aliased build, which is what
      made it legible. A shaped object now gets one ring stroked 3 px (the pair's combined weight,
      `ShapedSelectionStrokePx`); a star keeps its circle pair, where uniform scale and constant
      offset are the same thing. The atlas already drew its own selection as one ring, so this is
      the parity the pair was meant to be.
    - **The classifier gate is load-bearing.** A star can carry a stray or cross-linked shape
      (Antares sits inside the rho Ophiuchi complex) and must still ring as a star. Asking the same
      `ChooseMarkerKind` the overlay markers ask is what keeps the two answers the same one.
    - **`SelectionMinSemiMajorPx` and `SelectionSlack` moved to `OverlayEngine`**, beside the
      pinned-halo geometry and for the reason that block already gives: the user meets both surfaces
      in one session, and a selection that changes size or tightness depending on which host drew it
      is not one marker. The atlas reads them now instead of its own copies.
    Pinned by `ViewerObjectSelectionTests.TheRingTracesAnExtendedObjectsOwnEllipse`, which reads
    M51's major/minor out of the DATABASE and asks the ring to match (a literal would rot on the next
    OpenNGC refresh, and could not tell a marker that traces the shape from one that merely happens
    to be elliptical -- the catalogue holds 13.71' x 11.67', not the 11.2' x 6.9' the popular figure
    quotes), and by `AStarKeepsTheCircularRingEvenCarryingAShape`, which builds the selection
    directly rather than clicking for one so it tests the RULE and not today's cross-links.
- ~~**Constellation stars appearing at wider fields.**~~ **DONE 2026-09-10.** Whether a star is drawn
  at all is `OverlayEngine.GetStarMagCutoff(fovArcmin)` -- mag <= 1.0 above 5 degrees, 2.5 at 2-5, 4.0
  at 1-2, 5.5 at 0.5-1, 7.0 below -- so tau PsA at about mag 4.9 needed the field under one degree
  before it appeared at all, which is what *"esp. the ones in the constellation should certainly
  trigger earlier"* was about. A constellation-figure star now takes an
  `OverlayEngine.FigureStarMagCutoff = 5.0` **floor** instead, resolved through
  `ConstellationFigures.AllFigureStarHipNumbers` (the roughly 1000 stars the figure polylines are
  drawn through, which the sky map already uses for its bright-star seed).
  - **A floor, not a waiver, and not an assignment.** Waiving the cutoff would put all thousand in a
    wide view; assigning 5.0 would DARKEN a 100 percent view, hiding stars that are on screen today.
    5.0 keeps the stars a figure is read by (about 1600 over the whole sky) and leaves every narrower
    tier alone, since all of them already admit fainter stars than the floor.
  - **It is the DRAW gate, not the label tier**: making figure stars appear earlier was the ask,
    making them show a five-line stack earlier was not.
  - **The membership test goes through the CROSS-REFERENCES**, because the figure set is keyed by HIP
    number while a candidate arrives under whatever catalogue it was found in -- the same star is HIP
    109422, HR 8447 and HD 210302. The HIP numbers are packed into indices once, statically.
  - **The failure mode this could have had is SILENCE**, so the test for it uses an independent
    oracle. A wrong packing would leave a set matching nothing, every star would take the plain tier,
    and the overlay would simply look as it did before with nothing red. `OverlayEngineTests` asserts
    membership against the `CatalogIndex` enum's own hand-written literals (HIP 4427 in Cassiopeia's
    W, HIP 16537 in Eridanus, HIP 25281 in no figure), an encoding this code did not produce.
    Sabotaging the packing fails three tests; sabotaging the floor fails the wide-field one alone.
  - **STILL OPEN, and the user left it open on purpose:** *"or maybe only for the ones in the image?
    not quite sure"*. The floor currently applies to every figure star the view reaches, in the frame
    or beside it on the sky behind. Restricting it to in-frame stars is a one-line change (the
    `inFrame` flag is already computed on the candidate a few lines below), and it is the more
    conservative of the two -- a photograph's field holds few figure stars, so the label count barely
    moves. **This wants an eyeball at a wide zoom before either is called right**, along with whether
    5.0 is the number.
- **Trimming the identification stack itself.** Five lines (tau PsA / 15 PsA / HIP 109422 / HR 8447 /
  HD 210302) is correct and probably more than a reader wants; the Bayer name plus one catalogue
  number may be the right full-zoom label, with the rest left to the right-click menu and the info
  panel. Raised by the assistant, not decided by the user. The in-frame gate shipped instead, which
  removes the stack where it was pure decoration without answering this.
- **Matching the two grids' DENSITY at the handover -- NOT outstanding, on the user's own look.** The
  colour is now one definition, so what still changes across the handover is density (the frame's fine
  per-pixel grid, the map's coarser spherical one). It is honest -- they are grids of different things
  -- and after the tangent-angle fix the user looked at the handover and said *"looks good"*, which is
  the only evidence that could settle it. Kept written down because the option remains a one-line
  change (the map's grid taking the viewer's spacing) if it ever reads as a seam.
- **`PaneGridMaxTangentAngleDeg = 20.0` is a judgement, not a measurement.** It comes from the
  gnomonic-stereographic separation being about 0.8 percent of the distance out at 10 degrees and 7
  percent at 30. If it hands over too early or too late in use, it is one constant. (What the bound is
  MEASURED AGAINST is no longer a judgement -- see the tangent-angle section above.)
- ~~**The pan gate has no test.**~~ **DONE 2026-09-10** (`ViewerSkyPanTests`, three cases). **The
  blocker recorded here was wrong**: `AstroImageDocument.Wcs` is `private set`, but
  `AdoptImageAsync(image, algorithm, wcs, ...)` takes the WCS as a parameter, so an in-memory frame
  with a CD matrix needs no synthetic FITS at all -- the stand-up is a plain `SkyMapTab<RgbaImage>`, a
  `FakeTimeProviderWrapper`, `SharedCatalogDB` and that document. **The case worth having is the third
  one, which neither report would have asked for**: the sky switched ON over an UNSOLVED frame, where
  nothing is drawn behind the picture and the clamp must therefore stay. Sabotaging the gate three ways
  confirmed the split -- always-clamp kills only the free-pan case, no-clamp kills the other two, and
  the naive `ShowSkyBackdrop` gate kills the unsolved-frame case ALONE, which is exactly what that
  third test is for.
- **The enhance colour cast is NOT tracked here**: it is a viewer defect with nothing to do with the
  atlas, and it is [`viewer-prerelease-fixes.md`](viewer-prerelease-fixes.md) P30, **fixed
  2026-09-10**: `Auto` resolved to Unlinked over a background-extracted frame whose channels already
  agreed, so three curves were fitted to the noise between them; the resolver now measures that
  agreement (`ChannelsAlreadyAgree`) and keeps Linked. (An earlier version of this line described the
  stacking renderer's literal-`Linked` incident from CLAUDE.md instead, which is a different bug in a
  different renderer.)

## What bites

- **RA travels in DEGREES in a link and in HOURS everywhere else.** Settled once on `SkyAtlasLink`,
  with a test. The hoisted helper takes HOURS; do not re-open the question at a third call site.
- **`ExternalViewPending`, never `Initialized`.** The flag's own remarks explain why setting
  `Initialized` from outside does not work: the home pass also fires whenever the site differs from
  the one it last homed for, and that comparison starts against `NaN`.
- **The time is applied before the pointing**, and it is not optional for a moving target: a link to
  a planet, the Moon or a comet points at nothing at all without it. A host that jumps the atlas to
  a capture instant owes an obvious way back to live.
- **A viewer mode is not a GUI tab.** CLAUDE.md's six-place checklist (`GuiTab`, `TabOrder`,
  `TabChrome`, the Ctrl+letter map, two `VkGuiRenderer` switches, the order test) is the GUI
  sidebar's. The viewer has no sidebar and none of it applies.
- **First open is not free.** The viewer's catalog init is lazy, and the map builds its star buffer
  and milky-way texture off-thread on first sight; `docs/todo/ui.md:544` already records an ~800 ms
  first-open stall for the GUI's atlas. Nothing here may block the render thread.
- **Two `NeedsRedraw` flags.** The map has its own (`SkyMapState.NeedsRedraw`) and the GUI's frame
  gate reads both (`TianWen.UI.Gui/Program.cs:454`). A viewer that gates redraws on `ViewerState`
  alone will render a frozen atlas.

- **The sky's controls belong on a FLOATING PALETTE that appears with it -- and the SHIPPED atlas
  needs it more than the viewer does.** `SkyMapState` carries eleven `Show*` toggles, **ten of which
  are bound to a bare letter key and to nothing else**: `G` grid, `H` horizon, `B` boundaries, `C`
  figures, `S` milky way, `A` Alt/Az grid, `O` objects, `D` dark nebulae, `M` mount overlay, `E`
  comets (`SkyMapTab.cs:1367-1410`). **Correction to the first draft of this doc, found by running
  it:** there IS a legend, a bracketed key list crammed into the status strip beside the coordinates
  (`SkyMapTab.cs:1007`). It states the letters and nothing else -- **never which layers are ON, and
  never clickable** -- so it is a hint, not a control. The clickable things in the whole map remain
  object labels, the search overlay and the info panel's own buttons. **And because `SkyMapTab` is
  renderer-agnostic and the web build hosts the same class, on a phone those ten layers are not
  merely undiscoverable but UNREACHABLE**, there being no keyboard to press and nothing to tap. That
  is what makes the palette the fix for a shipped gap rather than a viewer nicety, and it is why it
  is P0: it belongs on `SkyMapTab` itself, so the GUI and the web get it now and the viewer inherits
  it at P4. In the viewer it additionally keeps the top bar describing the IMAGE, which is what a top
  bar there is for. The status strip's key list is then one legend too many, so it yields to the
  panel and reappears when the panel is put away -- which is also the only place that can say how to
  bring it back. The precedent is Drawboard's PDF viewer (`../../drawboard/pdf-viewer`,
  `PdfViewer.Abstractions/View/ToolPalette.cs`): `ToolPalette<TSurface> : PixelWidgetBase<TSurface>`,
  627 lines on the same DIR.Lib primitives this repo uses -- `Layout` trees, `Layout.IconKind` marks
  -- giving a grip-dragged palette that docks left / right / top, re-clamps itself into the content
  area every frame (so a sidebar toggle or a resize shoves it back rather than stranding it), does
  its own zone hit-testing and tooltips, and animates the dock.
  **Its coupling to that app is exactly three seams**: the item list, an icon switch over the tool
  enum, and a `UserPreferences` for placement. Everything else is generic, so the right home is a
  `FloatingPalette<TSurface>` in DIR.Lib taking items, check states and a placement read/write pair.
- **The DIR-level half of that is ALREADY HERE, and features flow between the two libraries by
  established practice.** The two clones are different remotes (`SharpAstro/DIR.Lib`;
  `DrawboardLtd/DeviceIndependentRenderingLibrary`, which the PDF viewer references through its
  `lib/` junction) but the fork carries the SharpAstro clone as its `upstream`, and the palette's
  foundation exists on both sides under one title -- *"a node can float inside a rect, and two marks
  for a tool palette"* (`a063cb0` here, 2026-08-25; `acfdc0d` there). `Layout.Builder.Anchored`
  (dock side, offset along the edge, and the clamp, all owned by the arrange pass) is byte-identical
  at the same line numbers in both, the `IconKind` sets diff empty, and `a063cb0` is an ancestor of
  the 8.15 commit -- **so TianWen already has all of it at its current `8.15.*` pin.** P0 therefore
  needs NO DIR.Lib release for its foundation. What is left is the widget itself, which today lives
  in the PDF app rather than in the library: generalising it into DIR.Lib is the move, and both apps
  then take it from there rather than keeping two.
- **The viewer has no preferences store at all today**, so the palette's third seam has nowhere to
  land yet: placement, dock edge and which layers were on all want one. The GUI and the web have
  their own persistence and do not.
- **A palette of toggle buttons also RETIRES the checklist problem.** Each button is independently
  lit or not, which is what layers are, so `OpenDropdown`'s radio-only semantics stop being a
  blocker and the dropdown below is only needed if the palette is not built.
- **The overlay button becomes a dropdown and `O` becomes its cycle key, which is the house pattern
  -- but overlays are LAYERS, not a choice.** The toolbar already opens ten dropdowns
  (`ImageRendererBase.Toolbar.cs`), three of them paired with a cycle key (`C` channel, `D` debayer,
  `T` stretch link), so a menu button with a key beside it needs no invention. What does need care is
  that every one of those selects ONE value from a set, while `Objects` (`ToolbarAction.Overlays`,
  group 4) sits beside `Grid` and `Stars` as three INDEPENDENT toggles, and the sky-behind makes
  four: sixteen states, which no cycle key traverses. So the two affordances mean different things.
  **The dropdown is a checklist** (each layer toggled on its own, all four visible and discoverable);
  **`O` cycles an ordered set of PRESETS by how much context** -- `none -> objects -> objects + sky
  -> all` -- never the layers themselves. `G` and `S` keep their own keys: the dropdown is the
  discoverable surface, the keys stay the fast path.
- **`OpenDropdown` cannot render a checklist today.** Its signature is labels plus an optional
  `selectedIndex`, i.e. radio semantics, with no per-item check state and no disabled items. The
  checklist needs both, because the items are not equally available: `Objects` already gates on
  `document?.Wcs is { HasCDMatrix: true }` and a created DB (`Toolbar.cs:823`), the sky needs the
  same WCS plus an instant, and the horizon needs a site that may not exist. A greyed item that says
  why is the difference between "this frame cannot do that" and "this feature is broken".
- **A layer toggle and the zoom-out continuum must not fight.** Once P4c makes zoom continuous, the
  sky is necessarily visible when the view is wider than the frame, whatever the checkbox says -- and
  a box reading "off" while the milky way is plainly on screen is a bug report. State it once: the
  checkbox means *draw the sky behind the frame at ANY zoom*; past the point where the view exceeds
  the frame, the sky is drawn regardless, because there is otherwise nothing to look at.
- **An inferred site must SAY it is inferred.** A horizon drawn from a solved site is right to about
  a sixth of a degree and a horizon drawn from `SITELAT` is right to metres, and nothing on screen
  distinguishes them. The resolver returns provenance with the answer, and the readout names it.
- **Never promote a display site to an astrometric one.** 0.15 deg is fine for a horizon and useless
  for an ephemeris; the solved value must not reach a comet track, a topocentric correction or a
  written header.

## Open questions

- **Search in the viewer?** F3 is most of what makes the atlas useful on its own, and it is also the
  largest slice of P5.
- **What happens to the chrome when the view zooms out past the frame?** The toolbar and histogram
  describe an image that is now a rectangle in the corner. Fade, keep, or switch.
- **Does the sky follow the file?** Re-point and re-time on every new document, or hold the view.
  Probably follow, since the sky is context FOR the frame -- but a file-list walk would then re-home
  the view on every arrow key.
- **Do `Grid` and `Stars` lose their toolbar buttons when they join the dropdown?** Folding four
  toggles into one button reclaims two slots and costs a click for two layers that are currently one.
  The keys stay either way.

## The ground (2026-11-25)

**You cannot look through the ground.** While the horizon layer is drawn and the site is known, the ground
is OPAQUE (it was a brown wash at 45 to 88 percent, with everything under it dimmed to 35 percent and
still clickable), and what is under it is not there:

- the stars and the Milky Way are culled or covered; the RA/Dec grid, the Alt/Az grid, the meridian and
  the ecliptic stop at the horizon, and a grid label whose line meets the edge of the view under the
  ground is not drawn;
- constellation names, planets, comets, shower radiants, catalogue objects and planned targets under it
  are not drawn, and **answer neither the hover nor the click**. The resolver asks each OBJECT, never
  the pointer: an object just above the horizon is drawn whole, the half of its marker that hangs
  below the line included, and a pointer there is on it;
- **constellation boundaries and figures are the one exception**, traced on the ground at 35 percent of
  their alpha, and the horizon line and the mount's sensor outline are drawn whole.

What a line layer keeps below the horizon is one factor per layer, `SkyMapGpuGeometry.BelowHorizon`
(`Hidden`, `Faint`, `Whole`): a push constant on the Vulkan line pipeline, a pipeline of its own per
factor on WebGL, whose custom pipelines take one colour per draw and nothing more. The fill is skipped
altogether in a view wholly above the horizon (`SkyMapState.ViewReachesBelowHorizon`), where its
full-window pass would discard every pixel it shades. There is no ground in a backdrop view (the
orrery's stars at infinity).

A line whose segment has one end culled near the view's antipode is not dropped by the clipper: it was
drawn as a stray line from its other end towards the culled vertex's out-of-volume position, straight
across the view, one level dark and unnoticed until a test held the grid to drawing NOTHING on the
ground (`SkyMapHorizonCullGpuTests`). `skymap_line.vert` marks a culled vertex (`vProjected`) and the
fragment stage discards the segment.

## The search and the labels (2026-12-28)

Two reports from the web atlas in one evening: "Seagull" and "Thor's Helmet" found nothing, and round the Hyades a heap of names lay on
one spot.

**The search.**

- It runs at every letter, from the second on, on every host (`SkyMapSearchInteraction`, `SkyMapSearchActions.FilterResults`). The two
  names were not in the catalogue: where they come from now, and which of them the map writes, is
  `docs/plans/object-imagery.md`, "The names people use".
- **An empty list says why it is empty**: nothing typed yet, a catalogue still loading, or nothing found. "Type to search catalog..."
  stood there for all three, so the search looked as if it had not run.
- **The index is built from a loaded catalogue only** (`ICelestialObjectDB.IsInitialized`). The window can be open before that, and an
  index of the few entries there were by then would have stayed for the session.
- **A row says the object's own name where one fits as well** as the name that was found: "horse" finds the "Horsehead Nebula", not the
  "Horse head nebula", which comes first by the alphabet.
- **A name is found by any part of it, at every letter** (`SkyMapSearchState.Names`). It was only where nothing BEGAN with the same
  letters, so one name could hide a hundred: with "Galaxy Cen A" in the catalogue, "galaxy" would have listed that and no other. The
  designations are too many for this and are still looked through only where nothing begins with what was typed. (Of 259,000 entries
  6,300 are names. A search costs 0.2 to 1.7 ms on a desktop, and 4 to 7 ms where the designations are looked through.)
- **An apostrophe may be curly, or left out.** The index is compared letter by letter, so "cats eye" found nothing. A query's
  apostrophes are straightened, and names are compared without them.

**The labels.**

- **Every host places them by `OverlayEngine.PlaceMapLabels`.** With few objects in view a label looks for a free side of its object; in
  a crowded view it keeps its own side, so that it does not jump about under a pan, and gives way where a more important one stands.
  **No label is drawn over another in either.** The desktop had the choice and the browser only the second way, which until then drew
  every label at its side whatever stood there.
- **An object's name gives way to a planet's, a comet's and a radiant's** (`SkyMapTab.LabelReservations`), which are drawn before it and
  look at nothing: "Uranus" stood on "IC 2016" in the same view. The names of the constellations and the grid's numbers are a dim
  ground under all of them and stay as they are.
- **The host's selection is placed first** (`placeFirst`, `SkyMapState.HostSelection`): the viewer draws no name beside the ring of
  an object the map names, so that label does not give way to a more important one.
- **A label begins outside its marker.** The circle and the cross grow with the screen's density, and the gap did not: at 175 % a name
  began inside its circle.
- **A star of unknown brightness counts as a faint one** where no star catalogue lists it (`OverlayEngine.PassesMagnitudeCutoff`, asked by
  the atlas, the viewer's overlay and the pointer). An object without a magnitude passes at every field, which is right for a large
  nebula and put the infrared star behind a jet of Lynds 1551 on a map twenty degrees wide, where a star has to be of the first
  magnitude. 821 entries, most of them stars that an observer once took for a nebula and that kept their NGC or IC number, wait
  now for a field under half a degree. A star of a star catalogue whose row lacks the number counts as magnitude 5 since 2026-12-29
  (below).

## Fewer names zoomed out (2026-12-29)

Reported by the owner: "we need to revisit on how many object names we show, it should collapse faster when zooming out". A map had room
for 80 names (`OverlayEngine.MaxOverlayLabels`) at every zoom, and used it: 90 degrees about Hercules, on 1400 by 900 pixels, had 80, and 47
of them were bare numbers (NGC 7082, NGC 6633, "nu.02 Sco"), while the North America Nebula came after them all, for nobody gave it a
magnitude. Four rules, all in `OverlayEngine.PlaceMapLabels` and what it is given, so every host has them:

- **The room shrinks with the field** (`MapLabelLimits.For`): 80 names up to 10 degrees, then 49 at 20, 37 at 30, 23 at 60, 17 at 90 and
  11 over the whole sky. A pane smaller than 1400 by 900 design units names fewer at every zoom, narrow fields too (by the square
  root of its area: a phone has 8 at 90 degrees), and being lower it also drops small bare numbers earlier. A larger one names no
  more than 80. There is no step in it, so names go one at a time, the least important first, and come back in the same order.
- **A bare number is written only where the object can be seen**, six design units across (`OverlayItem.NumberedArcmin`). An object without
  a size counts as five arcminutes. A name, a Messier number and a star's label are not asked for a size.
- **A name outweighs a number** (`ComputeLabelPriority`): ten points for a name, three for a Messier number, none for a designation that
  SIMBAD lists among the names ("LDN 1448-mm", `CelestialObject.HasProperName`). It was six for any of them. An object without a magnitude
  counts by its size, for the great nebulae are the ones without.
- **One name serves two objects side by side**: "Eagle Nebula" stood at the nebula and at the cluster in it. Where the label has a second
  line with the number, both are written.

Only an object in the pane is named. The items hold what lies up to a hundred pixels beside it too, whose circles may reach in, and on a
phone those are half of all. And no name is cut off at the edge: where its own side would be, it stands on the other.

An object without a name goes by its Messier number where it has one, as its panel's title already did: "M21", not "NGC 6531". A pinned
target is always named, and takes nobody's place; the host's selection is placed first, as before. The 183 stars of the Bright
Star Catalogue whose row lacks a magnitude ("49 Leo", "10 Vir") were named over half the sky and count as magnitude 5 now.

**A written name opens the object it names** (`SkyMapClickSelectSignal.Named`), on the desktop, in the browser and in the viewer. The
name's click used to go out as a click at the middle of its marker, where the smallest thing wins: "Tadpoles Nebula" opened Sh2-236,
half an arcminute beside its middle. A click on the marker itself still takes the smallest object drawn there, but never an entry for the
same object from another catalogue, nor a star that is no nearer.

**An association of stars is no star** (`ObjectType.IsStar`), though SIMBAD's code for it has the star sign ("As*"). Held to the brightness
a star needs, M24 and the Coathanger, the only two bright ones, were on no map wider than two degrees, a click there opened a star of
theirs, and the planner never proposed them.

`TheNamesThinOutAsTheMapIsZoomedOut` draws both panes at four fields from the real catalogue.

**An object of unknown size is a dot zoomed out, and a ring close in** (`OverlayCandidateMarker.Circle.RadiusPx`). SIMBAD has no size for
1,046 of our 1,352 nebulae, and each was a ring of sixteen pixels in every view, so a thousand rings covered the Milky Way where every
object of known size was a dot. The owner, looking at the captures: "lets draw them thinned out instead of assuming an arbitrary size".
From some twenty degrees of field on the ring shrinks, and at ninety it is a dot like the others. It has the colour of its kind either
way, and answers the pointer as before. A pinned target keeps its ring, inside its halo.

## Hover highlight: rules in full (moved from CLAUDE.md)

**A hover highlight and the click MUST come from one resolver, or they will disagree.**
`SkyMapSearchActions.TryResolveHit` is the search; `SelectObjectByClick` turns it into an info panel
and `ResolveHoverAtScreenPoint` into a `SkyMapHoverTarget` (`SkyMapTab.Hover.cs`). Two hit tests
written the same way is how a wash over one object and a panel about another happens, which is worse
than no wash. **Hover does not honour Ctrl** -- the modifier is read at the press, and a hover carries
none, so guessing is wrong exactly where it matters (picking a star out of a nebula). This is a
HIGHLIGHT, not hover selection: the click still selects (`docs/plans/in-app-sky-atlas.md`, 2026-09-10).

- **The wash is one `Renderer.FillEllipse`**, which all three renderers implement natively, so it needs
  no instance stream, no cache key and no shader. **It is the object's OWN ellipse** (since 2026-09-22,
  the same solver as the selection ring; a disc only for a shapeless object or a star), and **the FITS
  viewer has the same wash** through its click resolver (`ViewerState.HoverObject`, budgeted by pointer
  travel, never through a declared region). **Drawn FIRST of the annotation layers**, which is
  what makes a pointer resting over the search modal or the layer palette harmless with none of them
  claiming the pointer: the sky behind resolves, the wash paints under the panel covering it.
- **Only a CHANGED answer asks for a frame** (another object, or onto or off one), and a MOVE resolves
  at most once per `HoverResolveMinInterval` (8 ms) on the app clock, a frame on its way or not. **No
  move is dropped**: where the pointer IS stays on record, and the host's redraw check settles what the
  bound left owed (`IPointerMoveChange.SettlePointer`), which the loop asks right before every frame. So
  a frame shows the object under the pointer as of that frame, and a pointer come to rest is resolved
  where it rests. Until 2026-11-25 a changed answer held every later move back until its frame had
  painted and the held moves were discarded: the highlight was 13 updates a second and could rest on an
  object the pointer had left (`docs/plans/damage-based-repaint.md`, "The frames were cheap and the
  schedule was not"). Every resolve used to ask for a frame, so every pointer move repainted the whole
  atlas at display rate and a hover that changed nothing held the Adreno at up to 70 percent (2026-09-23).
  Assert with `HoverFrameRequests`, never `NeedsRedraw`, which a render sets for reasons of its own.
  **A crowded field is settled by the RESOLVER, never by delaying the answer** (2026-09-28). An object
  CONTAINS the pointer when the pointer is on what is drawn for it: within `MarkerHitRadiusPx` (12 px) of
  its centre, or inside its drawn ellipse. The smallest drawn footprint that contains it wins, and only
  when nothing does is the forgiving 20 px near tolerance used. A 120 ms settle once hid the flicker the
  older nearest-centre rule caused (every cluster claimed a 20 px disc of the LMC around it), and it made
  every hover on the atlas feel sluggish; it is gone, with its delayed-frame hooks on both hosts.
  **An object that fills the view is hovered but not washed.**
  The resolve cost itself, measured by
  `SkyMapHoverResolveBenchmarks` (Release, win-arm64, re-measured 2026-09-28): over an OBJECT ~27 us at
  any zoom, over bare STAR FIELD 170 us at 1 degree and 153 at 10, falling to ~17 us by 60, and **0 B on
  every row** (389 us / 225 KB before the fixes below; 9, 157, 134 and 1.7 us on 2026-09-20, the growth
  since not yet attributed). **The gap is WHETHER THE STAR PASS RUNS, not a
  per-star cost that varies with zoom** -- the nine index cells come from the unprojected pointer
  and are identical at every zoom, holding 1094 candidates whatever the FOV. **The DSO pass
  short-circuits it and floors its hit test at a FIXED 20 SCREEN PX**, whose sky footprint runs
  0.020 deg at 1 degree FOV to 4.200 at 170, so it reaches something catalogued only when zoomed
  out. `EffectiveMagnitudeLimit` is the minor term and runs the OTHER way (1 degree is dearer than
  10 over the same cells). **The star pass reads a Tycho-2 candidate through `TryGetTycho2Star` and
  looks up only the WINNER in full**: a `CelestialObject` names its constellation by precessing the
  star to B1875, which a hit test never reads, and that plus `ToCatalogAndValue`'s base91 decode
  was 320 of the 389 us and 197 of the 225 KB. Both are allocation-free now (`PrecessRadians`, the
  span `Base91.DecodeBytes`), which every catalogue lookup in the program inherits;
  `Tycho2LiteLookupParityTests` walks the whole catalogue to pin that the two lookups read the same
  star. **A cell is walked through `IRaDecIndex.EnumerateCell`, never the indexer, on a per-frame
  path**: the indexer built a `List` of the cell's Tycho-2 stars, a wrapper and an iterator per cell
  (the last 27.6 KB of a resolve), the struct (`RaDecCell`) scans the same regions as the caller
  advances and allocates nothing, and `RaDecCellEnumerationTests` holds the two equal for every
  cell of the sky against the catalogue bucketed independently, which is how the blob's 254
  duplicate identifiers (skipped by the baker since #396) and its one unaddressable star were
  found (`docs/known-limitations.md`).
  **Three corrections worth keeping: a Debug timing was
  ~5x pessimistic and blended the two paths; the cliff was attributed to the magnitude limit by
  reading the code; and a test-host Stopwatch ranked terms by JIT order. Attribute with
  `SkyMapHoverResolveCostProbe` (`TIANWEN_HOVER_PROBE=1 DOTNET_TieredCompilation=0`).**
- **The target is dropped when the view moved**, compared at DRAW time against the view it was
  resolved for, never cleared at each of the five call sites that move the view.
- **`ShowOnlyObjectsWithPicture` ([O]'s `I` sub-setting) goes through `OverlayEngine.PassesLayerFilter`,
  and so do the [O]/[D] gates.** Three callers: the desktop's background gather, the browser / offline
  primitive path, and the CLICK resolver -- the last must ask it or a filtered-out object stays
  selectable through apparently-empty sky. It does NOT reach the dark-nebula layer, which [O] does not
  govern (the predicate's [D] branch says why; four comments said the opposite until 2026-09-20), a
  pinned landmark survives it, and **it is in BOTH gather cache keys** because it strips the CACHED
  list.
