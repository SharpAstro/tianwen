# Planetary restoration by measurement

**Status: PARTIAL: R0 to R8 done; R9 read 2026-10-13 (no learned stage adopted; at a real capture's sampling the shipped gains are twice the truth's error, which learned gains recover on its twins but cannot yet reach the real master, #1552)** (written 2026-09-28, the user's request; R0 2026-09-29: the survey, the FITS video conversion and the tracked lossless crop; R1 2026-09-29: the ephemeris, the limb fit, which telescope; R2 2026-09-29: rendered truth, T1 passed, and a synthetic capture that matches the real one on the disk, its kill line firing on the sky's finest bands; R3 2026-09-30: the metrics, the limb's undershoot validated, the halves' agreement not, pending R7's blur; R4 2026-09-30: per frame, the Laplacian ranks an 8-bit capture's frames near chance and the mid bands rank them well, on the twin and truth-free on the real capture, the choice waiting on open question 4 and the per-point half on #1071; R5 part 1 2026-09-30: phase correlation places 8-bit frames and points three times worse than a plain one, every stack better plain (#1074), and the real capture's warp visible only plain; part 2 2026-09-30: the dewarp cannot follow this capture's warp, 0.6 px over 10 px, the mesh the stack applies recovering 0 to 3 % of it, and the kill line fires; part 3 2026-09-30: the bilinear kernel is the stack's blur, sinc^2 in transfer, and Lanczos-3 lifts band 1 10 to 12 % (#1086), a correlation's peak is climbed rather than fitted by a parabola, a stacked reference rescues phase correlation, and the three-cornered hat compares registrations with no truth where the twin clears the triple, which AutoStakkert's track and our limb fit, both reading the outline, never do; the literature behind what comes next is `docs/architecture/planetary-literature.md`, its follow-ups #1081 to #1085; R5a 2026-09-30: a colour twin of 2024-12-15's Uranus-C capture, calibrated per colour, on which Bayer drizzle to the sensor grid beats the demosaic above a plane's Nyquist and nothing past the sensor grid pays, the adoption #1091 and a smaller drop #1092; on the way, a camera's corrupted readout frame kept out of every grade, and an alignment point's patch cut at the exact global shift; R6 part 1 2026-09-30: the spheroid's projection both ways and a de-rotation that carries the albedo, finished stacks carried to one epoch leaving 0.46 of the difference at 11 minutes, north decided by the stacks' agreement; part 2 2026-09-30: every frame carried to a run's middle inside the stacker on every path, a night's captures joined in time order, the disk fitted on a stack and north decided by the run's quarters, the 16-minute run's halves left at 0.45 of their difference, and two stacks of one camera moved onto each other with one north; part 3 2026-09-30: the belts' latitudes against OPAL within half a degree in five stacks of six, one edge, the SEB's north, north of OPAL's in all six, and a night's drift below what two stacks of one night agree on, about half a pixel, so the winds are not decided; R6 is done; R7 part 1 2026-10-01: the spectral ratio, which finds the free air on the twins once an 8-bit sky's noise is its own pixels' spread, sees the still layer, cannot tell a warp from the seeing over the band the noise leaves, and so claims no r0 for the real capture, whose warp is not the twin's; part 2 2026-10-01: the stack's blur is its lucky frames' own within 0.33 to 0.43 px, and the limb fit's kernel, its halo at its model's bound, reads the finest two bands 17 to 39 % too blurred; part 3 2026-10-01: the limb reads the TOTAL blur, diffraction included, within 6 % in bands 2 to 4 once the twin's diffraction-limited truth is not what it is set against, band 1 uncertain by a fifth, and the SEB's north edge is not moved by the blur; part 4 2026-10-01: `planetary inverse`, Richardson-Lucy with the limb's kernel over diffraction misses the oracle, restoring bands 2 to 4 about 4 % past the truth with 7.6 times the oracle's undershoot, and band 1 is the kernel model's tail, which no edge here measures, #1120; R8 part 1 2026-10-01: `planetary ceilings`, the twins' per-frame PSFs written by `planetary degrade --psf-truth`: one gain per a trous band reaches the best isotropic filter only when the gains are fitted JOINTLY, an exact 2-D kernel is worth 13 to 21 % more, and weighting each frame per frequency only 2 to 4 % on the kept frames; part 2 2026-10-01: `planetary inverses`, three regularised inverses set to one band 3: Richardson-Lucy and L1-L2, their sky held at zero, leave 0.15 or less of the Wiener's limb undershoot, a single Gaussian rings less than the measured kernel rather than more, and the Wiener held to band 3 by one scale on a power-law prior does worse than the stack it restores, Richardson-Lucy alone nearing part 1's ceiling; part 3 2026-10-01: `planetary gains`, wavelet gains derived from the stack's own power, its halves' noise, the kernel and the limb fit's disk come within 3 to 11 % of the per-band ceiling with the true kernel and beat every preset, which rings a sixth to a third of the disk below the sky; with the limb's kernel they fail on the calibrated twin, its finest bands being the model's tail (#1120), so R9's condition is not met on this evidence; follow-up 1 2026-10-01: `planetary ringing`, a linear filter that lifts a band past the truth rings every time and a steep cut rings without lifting anything, a floor at the sky stops both, and AutoStakkert's sharpening is a fixed filter that suits this capture's blur, with no ring cure of its own; follow-up 2 2026-10-01: `planetary dering`, the limb as its own channel takes the presets' ring under 0.015 of the disk and their limb profile 11 to 64 times truer, and derived gains held to a non-negative composite through the limb's own kernel reach 0.713 on the calibrated twin, the best yet from the capture alone; R7a 2026-10-02: `planetary ghost`, the ASI290MM's shell is an elongated smear or double image along one axis of the 2022 alt-az mount, in L only, fitted as an elliptical copy beside a free round glow and taken out from 10 px past the limb, its non-round part to 12 to 14 %; inside 10 px every filter's blur is elongated along the same axis, for step 3's kernel, #1139; follow-up 3 part 1 2026-10-02: `planetary finest-band`, the limb's oversampled edge reads the finest band at 0.3 cycles a pixel within 0.011 of the oracle where the limb fit's kernel said a fifth of it, though 0.05 to 0.06 low at 0.2, and the real capture's finest band is 0.21 where the kernel said 0.007; another year's spectrum is killed by the belts below 0.2 cycles a pixel; part 2 2026-10-02: a physical kernel (Fried's seeing, a Gaussian, a halo) fitted to the edge misses the oracle at 0.3 by 0.06 to 0.09, and R8's gains through the edge or it, within 24 to 43 % of the true kernel's (claimed 15 %), now improve the stack where (b')'s made it twice as bad, the real capture's finest gain 19 down to 5; the kernel past 0.3 cycles a pixel is step 4's, #1140; follow-up 4 part 1 2026-10-02: `planetary finest-band --moons`, the Galilean moons being in 2022-09-03's field after all, a moon reads the kernel's shape and its directions to 0.45 cycles a pixel but not its level, its halo lying past any square the planet's glow allows, the claims failing on every twin by that normalisation; on the real capture the moons blur with their distance from the disk, tilt anisoplanatism, so Europa only bounds the disk's kernel; and every stack's kernel is wider along the planet's equator, where only the limb places a frame; part 2 2026-10-02: `planetary elongated`, an elongated kernel off the limb's edge in two sectors fails, the polar limb too poor an edge and the oracle along the equator starved of the planet's power past 0.4 cycles a pixel, so the kill line fires on every twin; part 3 2026-10-02: torchmfbd as a reference (`planetary lucky-frames`, `planetary score`) restores the twins 10 to 27 % past the stack but far short of the true kernel's gains, its PSFs the diffraction limit on these undersampled frames, so no port is earned and the defocused burst is a bench item, #1155). Milestone `planetary-restoration`: R0 #1048, R1 #1049, R2 #1050, R3 #1051, R4 #1052, R5 #1053, R6 #815, R7 #1054, R8 #1055, R9 #1056 (conditional).

The user asked for what the deep-sky training effort does, done for planetary lucky imaging:
- which frames are usable;
- how to set the alignment points and the warp;
- how to find the wavelet gains, and how to penalise ringing;
- how to deblur a stack by learning its blur from the lucky frames and inverting it;
- how to derotate by measuring the bands;
- how to dewarp by taking the median of several feature centroids;
- where to find sharp spacecraft and Hubble imagery to aim at.

The request is explicit that this is about the **methodology, not a model**: first principles and meticulous measurement against a truth we trust. A learned stage enters only where the measurements show a classical method has run out (R9).

This plan builds on [planetary-stacking.md](planetary-stacking.md), which already has most of a lucky-imaging stacker:
- frame grading and global phase-correlation alignment;
- feature-placed alignment points with a displacement-mesh dewarp;
- per-point best-of weighting, Bayer drizzle, and a-trous wavelets.

What that plan lacks is exactly what this one is about. It has no truth to tune against: the parameter study behind the AUTO mode (#817) was judged "by eye, or against a known truth, and never by a Laplacian score". It also has no measured blur, and no deconvolution.

## Why this is not the deep-sky training, and what it keeps

**What it keeps** (`model-training-roadmap.md` section 5, `deconvolver-training.md`):
- Every rule of measurement: pre-registered predictions and kill lines, seeded runs, comparison at a matched operating point, and an external truth for every internal metric.
- The C# tool builds the data and does the measuring; Python plots or trains, never measures.
- Ring and skirt metrics measured against a null of the input's own.
- The Richardson-Lucy oracle with the exact kernel as the ceiling: anything that beats it is fabricating.

**What differs:**
- **No stars.** Every deep-sky blur and ringing metric reads star profiles. A planet has a limb, belt edges and moons, so every metric is rebuilt on those (R3).
- **A hard ceiling that is known in advance.** The aperture's diffraction cutoff `fc = D / lambda`. Nothing real exists above it, so power a restoration adds there is fabricated by definition.
  - **The 10 inch Newtonian** (254 mm): at 550 nm, `lambda / D` is 0.45 arcsec, so it is fully sampled at 0.22 arcsec a pixel and finer. Every coarser session is undersampled, which is where drizzle earns its place.
  - **The 102 mm Maksutov:** `lambda / D` is 1.11 arcsec, so it is fully sampled up to 0.56 arcsec a pixel.
  - **A free noise measurement:** where a capture samples finer than its cutoff, the band between the cutoff and Nyquist holds only noise. Coarser captures have no such band and measure noise from frame differences instead.
- **The truth is a spacecraft map, not a longer exposure.** Deep-sky truth came from deeper masters and Gaia. Here it is a Hubble or Cassini map rendered at the capture's geometry (T1), so the rendering itself must be validated (R1, R2).
- **The planet moves.** Jupiter turns 0.605 degrees a minute (System III). At the central meridian of a 45 arcsec disk that is 0.24 arcsec a minute, about 0.8 px a minute at 0.31 arcsec a pixel. A 16-minute run smears by 12 px. Dewarping by the median of feature positions (the user's idea) is therefore only sound in a derotated frame, or over a window short enough that rotation stays under the tolerance (R5, R6).

## The corpus (read-only survey, 2026-09-28)

Read header-only from `D:/SharpCap Captures` and `D:/Astro-Pics`. Nothing is ever written there.

| Target | Best raw material | Other material |
|---|---|---|
| Jupiter | Uranus-C (IMX585) 2024-12-15: 441,558 frames of 320x240 RGGB8, timestamped, about 445 fps, 2.2 ms. ASI462MC 2021-12-16: 45,403 frames of 320x240 RGGB8. ASI462MC 2021-08-19: 7,695 raw full-frame 1936x1096 (in 7z). Uranus-C 2025-01-02: 60,000 frames of 640x480. | 2022 PIPP crops (200x200, about 690,000 frames); 2022-09-03 LRGB mono FITS sequences, ASI290MM, 52,741 frames with per-frame DATE-OBS |
| Saturn | ASI462MC 2021-12-16: 45,537 raw frames (544x548 and 320x240). 2022-10-09: 5,271 raw frames at 250 fps. | ASI290MM mono LRGB 2022-08-27 (162,000 frames, partly in 7z); 2021 full-frame raw in 7z |
| Mars | Uranus-C 2025-01-02: 100,000 frames of 320x240 and 640x480, 1 ms | none |
| Moon | ASI585MC Pro 2024-09-17: 200 frames of 3840x2160 RGGB16 | 2021-05-26 eclipse (ASI294MC, 145 GB in 7z); 2022-11-08 eclipse as PIPP TIFFs only |
| Sun | Uranus-C 2023-04-20: 12,122 frames of 1600x1200 RGGB16, white light, 0.118 ms | ASI183MM 2023-01-07 mono16 (in 7z, no timestamps) |
| Venus | ASI294MM and ASI290MM mono, 2021 and 2023 | none |

- **Image scale** comes from the Jupiter disk in the stacks: 0.21 to 0.52 arcsec a pixel, an effective focal length of 1.16 to 2.8 m. **No capture records the telescope.** The user, 2026-09-28:
  - Most sessions are a **Saxon DeepSky 10 inch collapsible Dobsonian**, a truss Newtonian: 254 mm, 1200 mm, f/4.7, a parabolic primary and a 58 mm secondary (a 23 % linear obstruction), before 2023 on its Dobsonian base, untracked or on an equatorial platform that is not precise (the owner, 2026-09-29). Often with a **Celestron Omni 4-element 2.5x Barlow at a varying working distance**.
  - Some are the **Skywatcher Skymax 102 Maksutov** (102 mm, 1300 mm, f/12.74), bought November 2021, never with a Barlow and always on a driven equatorial mount (the owner, 2026-09-29).
  - A Barlow's magnification changes with its distance to the sensor, so each session's effective focal length is MEASURED by the disk fit (R1), never taken from the nominal 2.5x.
  - At 1.16 to 1.45 m the disk size cannot tell the 10 inch at prime focus from the Maksutov, which R1 settles from the data.
- **References already on disk, for comparison and geometry, never as truth:**
  - AutoStakkert!3 outputs, with `.as3` session files recording every frame's global offset and the alignment-point grid: a ready registration comparison for R5.
  - WinJUPOS `.ims` measurement files and derotated composites for the 2022 Jupiter sessions: an external check of the disk fit and central meridian for R1 and R6.
  - RegiStax wavelet settings.
- **Excluded:**
  - `2023/FC/Jup/020723` is FireCapture's DummyCam, synthetic.
  - Duplicate SERs and AVIs.
  - PIPP outputs wherever a raw original exists: they are cropped and sometimes frame-filtered (PIPP dropped 964 of 1,592 frames from one Jupiter SER).
  - Eclipse sets, for anything but their own study.
  - `2022/Saturn/21_42_31`, which may be Jupiter mislabelled; check before use.

## The truth ladder

Every phase is judged on the highest rung it can reach, and a metric used on a lower rung must first have been validated on a higher one.

### T1 Rendered truth: a sharp map at the capture's geometry

- **Sources:**
  - Hubble OPAL global maps (MAST HLSP `opal`, CC BY 4.0, doi 10.17909/T9G593): Jupiter 2015 to 2025, Saturn 2018 to 2025, about 10 filters a year.
  - Hubble WFCJ (HLSP `wfcj`, CC BY 4.0, doi 10.17909/T94T1H): about 25 Jupiter dates 2016 to 2020, including navigated disk frames.
  - Cassini ISS global maps (Li et al. 2023, PDS4) for Saturn.
  - For the Moon: LRO LROC WAC with a LOLA and Kaguya DEM, from PDS only (the LROC website's products are copyrighted).
- **The render** projects the map onto the oblate disk at the capture's central meridian, sub-observer latitude, axis position angle, phase and scale (R1). It then applies the aperture's diffraction transfer function, so the truth is **what this telescope could have shown in perfect seeing**, never more.
- **What it is truth for:** the restoration pipeline, run on a synthetic capture made from it (R2). **What it is not:** a pixel truth for a real night. OPAL is one date a year and the features drift, so a real capture is compared with it only for geometry and statistics (belt latitudes, the limb), never pixel by pixel.

### T2 A capture's own consistency: split halves

With no truth, two independent stacks of the same capture (disjoint frame sets, the same method) must agree on everything real. Their difference, per wavelet band, is the noise the method leaves, and any structure one half has and the other lacks is not signal. This is the truth-free rung every real-capture measurement uses, validated against T1 on synthetic captures first (R3).

### T3 Outside references for geometry

- WinJUPOS measurements of the user's own captures: disk outline and central meridian.
- The JPL Horizons ephemeris.
- OPAL's belt latitudes, which are stable from year to year where the longitudes are not.

## R0 The corpus as a registry

**Issue:** #1048.

- **What:** a `tianwen planetary survey` verb.
  - It records every capture's header: size, frames, colour, depth, timestamps, camera, the SharpCap settings.
  - It adds the disk scale from R1, the exclusions above, and a stable identifier per capture.
  - It writes one manifest in the scratch root. It never writes beside the source.
- **Why a verb:** the rule is one job, one tool. The survey's numbers feed every later phase, and a Python parser beside the C# SER reader would be a second answer to "how many frames".
- **A crop of our own** (`tianwen planetary crop`), because several raw captures are the whole sensor with a small disk in it:
  - Jupiter 2021-08-19: 1936x1096, 16.3 GB.
  - Saturn 2021: 1936x1096, about 47 GB plus a 29.8 GB AVI.
  - Venus 2021-11-08: 4232x4232, 53.7 GB.

  The crop is a fixed-size window tracked on the disk, 15 to 20 times smaller than the source. Unlike the PIPP outputs in the corpus, it:
  - keeps every frame (PIPP silently dropped frames);
  - keeps the window's origin even, so the Bayer phase is the source's;
  - keeps the timestamps;
  - records each frame's window origin beside the SER, so the absolute image motion R2 measures survives the crop.

  The crop happens in scratch and the source is never touched. **The originals are kept** (the user, 2026-09-29, a terabyte having been freed on `D:`): a crop is a WORKING copy, and what it buys is speed. `D:` is a USB hard disk (WD Elements, 4.6 TB), `C:` an NVMe SSD (Samsung 970 EVO Plus, 1 TB, 265 GB free), and every later phase reads its captures many times over, so the crops live on the SSD, under `C:/temp/tianwen-scratch/planetary/crops`, beside the training scratch.
  - **Verbatim, because a working copy must say what its source said.** The crop is `SerReader.CropTo` (SER.Lib 1.2): the source's own header bytes with only the width and height changed, and the trailer, plus anything after the frames, byte for byte. The first crop went through `SerWriter`, which writes a new header: its pixels and decoded timestamps matched, but the header's local start time had become the first frame's UTC, so a 2021 Sydney capture had lost its time zone, and a trailer in local time would have been re-encoded. The verify compares the header and the trailer as bytes, never as the timestamps they decode to.
- **Archives:** a 7z member is unpacked one at a time into scratch, cropped, and its unpacked copy deleted.
- **FITS videos become SERs** (`tianwen planetary convert`). SharpCap saved the 2022-09-03 Jupiter LRGB captures one FITS file a frame, which was an accident (the user, 2026-09-29), so each is converted into the SER it should have been, and every later phase reads one format. The samples are the files' own, the trailer holds each frame's DATE-OBS (its exposure start) to the tick, and a sidecar keeps what a SER header cannot: the file of every frame and the first frame's cards. The SER is compared with the files' BYTES and their DATE-OBS text, not with what TianWen's FITS reader made of them, before it is kept.
  - **The check found a FITS.Lib bug on the way:** its DATE-OBS writer dropped a millisecond's leading zeros (43 ms written `.43`, read as 430) and its parser cut the fraction to the millisecond. Fixed in FITS.Lib 6.3; `docs/known-limitations.md` has the files already written.
- **Which FITS folders are videos:** a count of files cannot tell one from a night of deep-sky subs, since both come in hundreds. Lucky imaging is short exposures at a high rate, so the survey takes a folder of 500 or more frames only when its DATE-OBS span shows at least 5 frames a second, or, with no times, its frames say they are sub-second exposures. Measured on the corpus (2026-09-29):

  | Folder | Frames | Rate | Exposure | |
  |---|---|---|---|---|
  | 2022-09-03 Jupiter L, R, G, B (SharpCap) | 12,951 to 13,554 each | 216 to 226 fps | 4 ms | video |
  | 2021-05-26 Moon (PIPP) | 2,000 and 3,059 | 17.2 fps | | video, flagged `pipp` |
  | 2021-02-11 ASI462 bias | 1,001 | 44.9 fps | 32 us | video, flagged `calibration` |
  | 2022 Saturn Nebula flats | 600 | 2.1 fps | 150 ms | not a video |
  | 2021 NGC 3521, 2024 eta Car subs | 646, 861 | 0.12, 0.09 fps | 8 s, 10 s | not a video |
  | 2021 M42 processed | 1,205 | no times | none stated | not a video |

  A bias or dark video is KEPT and flagged `calibration` (by its frame type, or a folder named for one: SharpCap's bias frames carry no type), because it is the camera's own noise, which R2's camera model measures read noise from.
- **Space:** the scratch root is `D:/Astro-Dataset/planetary` (the user, 2026-09-28: wherever there is more space), which holds the manifest and each archive member while it is unpacked; the crops go to the SSD (above). Every writing verb keeps **109 GB free** on the drive it writes (`--keep-free`). It checks before each unpack and each write, refuses in words rather than filling the disk, and never carries a budget as a constant: it asks the drive.
- **Done when:**
  - The manifest lists every capture in the corpus table with the same counts, and a re-run on unchanged files is byte-identical.
  - Every FITS video is a SER whose samples and times are its files', read back from the files.
  - A crop, read back, equals the source's window pixel for pixel on every frame, and has the source's frame count and timestamps.

## R1 Geometry: the disk fit and the ephemeris

**Issue:** #1049 (with #815, whose physical-rotation layer and limb fit it builds).

- **First principles:** the planet's orientation comes from the ephemeris and is never measured:
  - the central meridian in Systems I, II and III, the sub-observer latitude and the axis position angle (Meeus chapter 43, cross-checked against Horizons);
  - the phase;
  - the flattening (Jupiter 0.0649).

  The image supplies only the disk's centre and scale: a sub-pixel fit of the limb to an oblate ellipse under a limb-darkening law, never the centre of mass, which a bright belt or the Great Red Spot moves. This is the physical-rotation layer and the limb fit #815 already asks for, shared.
- **Part 1, the ephemeris: done** (`PhysicalEphemeris`, 2026-09-29). Built from the IAU WGCCRE 2015 rotation models (Archinal et al. 2018: the pole and System III in the ICRF) and VSOP87 positions, light-time corrected, rather than Meeus's chapter 43 formulas, which are the check. Jupiter's Systems I and II are their defined rates, 877.900 and 870.270 degrees a day. Saturn has System III; Mars and the rest wait for the phase that needs them. Measured against JPL Horizons at the corpus's ten session times (`PhysicalEphemerisTests`, the fixture `horizons-physical-ephemeris-2026-09-29.txt`):
  - Sub-observer latitude and pole angle within 0.0025 degree, phase within 0.009, diameter within 0.0001 arcsec.
  - The central meridian is a constant 0.0024 degree below Horizons for Jupiter (0.0019 for Saturn) and the sub-solar longitude 0.0050 (0.0036). The offset scales with the planet's orbital speed: Horizons' aberration by the planet's own motion, not modelled, a thousandth of an arcsecond at the disk's centre.
  - **The pole angle is referred to the true pole of DATE**, as Horizons' NP.ang and Meeus's P are. Referred to the ICRF's it was 0.15 degree off in 2024: precession turns the sky's north by about 0.006 degree a year, times sin RA / cos Dec.
  - **Against WinJUPOS** (12.1.2, its `.ims.xml` beside each 2022 stack, 12 image times on two nights): all three systems within 0.019 degree and the Earth's declination within 0.007, WinJUPOS a consistent 0.013 below (about 1.4 s of rotation, its own timing convention). The only outside check of Systems I and II at the corpus's times.
  - **Meeus's central meridians are corrected for phase** (the middle of the lit disk, 57.3 sin^2(i/2) toward the Sun). Ours are the geometric meridian, as Horizons' and WinJUPOS's are: example 43.a agrees within 0.1 degree once his correction is added, and is 0.42 and 0.49 degree off without it.
- **WinJUPOS's measurements** (decoded 2026-09-29): the binary `.ims` holds the image's JD, the site, the image size, the disk outline (centre and equatorial radius in pixels, the centre 0.5 px from the XML's by a pixel-centre convention) and the rotation angle in radians; its `.ims.xml` companion adds the central meridians in all three systems and the Earth's planetocentric declination, which checked the ephemeris above. The outline is the check of the LIMB FIT (part 2). Its own spread is the yardstick: the hand-set and the refined (`_opt`) outline of one image differ by 0.03 to 0.2 px in centre and 0.07 to 0.1 px in radius.
- **Part 2, the limb fit** (`PlanetaryLimbFit`, `tianwen planetary limb`, 2026-09-29). A forward model fitted to the pixels around the limb by Levenberg-Marquardt (`Stat/LevenbergMarquardt`, shared with R2 and R7): an oblate disk of the ephemeris' apparent axis ratio, Minnaert-darkened (brightness mu0^k mu^(k-1)), lit at the ephemeris' phase from either end of the equator (both fitted, the better kept), blurred by a Gaussian PSF, plus sky. Coarse to fine: a disk over 40 px in radius is fitted binned first. Its start is its own: the region a quarter of the way from sky to disk, its binary centroid and the radius its area gives. `PlanetaryDisk.BoundingBox`'s mean-plus-three-sigma threshold passes only a stack's bright middle (a disk filling a fifth of the frame) and started the real stacks at half the radius.
  - **On synthetic truth** (rendered by the test's own code, pre-registered): the model's own PSF recovers centre, radius and axis exactly; under a Moffat PSF the model does not have, the centre is within 0.003 px and the radius 0.185 px (0.31 %) large; at a 10 degree phase the modelled centre is within 0.001 px, and **a fit that ignores the phase is 2.7 px off**. The phase's brightness asymmetry is first order in the angle, the terminator's bite only second, so the phase is always modelled.
  - **Against WinJUPOS's outlines: the pre-registered test FAILED.** It asked for the centre within 0.2 px and the radius within 0.5 %.

    | Session | Phase | Stacks | Centre (fit - WinJUPOS) | Radius | Axis vs 90 - rotation |
    |---|---|---|---|---|---|
    | 2022-09-03, R 74 px, sigma about 1 px | 5.06 | L, R, G, B | dx +0.03 to +0.38, dy +0.82 to +1.07 px | L -0.51, R +0.36, G +0.23, B -3.85 % | 1 to 2.5 degrees |
    | 2022-09-29, R 183 px, sigma 7.7 px | 0.68 | five | dx +0.13 to +0.33, dy +0.32 to +0.47 px | +1.39 to +1.70 % | 0.5 to 1.2 degrees |
  - **Why the miss is WinJUPOS's outline, not the model, as far as the data can tell** (the decision is left to T1, below):
    - Scanning the phase angle from 0 to 10 degrees, the fit's residual is least at 5 to 6 degrees on L, R and G: the ephemeris' 5.06, found by the images alone. WinJUPOS's centre is where the fit lands at about 2 degrees, as if its outline under-corrected the phase by half. On 2022-09-29 the smaller phase leaves a smaller offset, again along the Sun's direction.
    - The radius disagreement grows with the blur: within 0.5 % where the edge's sigma is about a pixel, 1.4 to 1.7 % larger where it is 7.7 px. An outline set by eye marks the visible edge, which lies inside the unblurred limb by a fraction of the blur; the Moffat-wing bias the synthetic test measured accounts for about 0.6 px of the 3 px there.
    - About 0.4 to 0.5 px along the POLE direction on 2022-09-03 is not the phase's (the Sun lies along the equator). Jupiter's darker polar regions, which a uniform-albedo disk does not have, are the hypothesis.
    - The blue stack (sigma 3.2 px, k 0.67) is the one radius outlier, 3.85 % small: blurrier, and fitted with a flatter limb darkening.
  - **The decider was T1, R2's first step, and it passed** (#1050, R2 part 1 below): an OPAL map rendered at 2022-09-03's geometry (belts and dark poles included), blurred, and fitted with this same code, the rendered geometry known exactly. Against the plan's numbers (centre within 0.2 px, radius within 0.5 %) the fixed fit lands within 0.05 px and +0.17 to +0.44 %. T1 also found four faults in the fit, now fixed, and with them the miss against WinJUPOS shrank to one sign per session, the pattern of an outline set by hand.
- **Which telescope, from the data:** the two apertures differ 2.5 times, and the sharpest frames show it.
  - The averaged power spectrum of a capture's best frames falls to its noise floor at the aperture's cutoff, `D / lambda`, or before it, and the cutoff times the measured scale gives `D` or a bound on it (`PlanetaryPowerSpectrum`, `ApertureCutoff`).
  - The Newtonian's spider vanes add diffraction spikes, a four-fold pattern in the stack's halo, that the Maksutov lacks (`SpiderSignature`).
  - The pupil the T1 render uses follows from this. The Newtonian is 254 mm with a 58 mm secondary (0.23 of the aperture, from the specification) and a four-vane spider. The Maksutov is 102 mm with its secondary spot, whose size is still to be confirmed. Both are checked against the transfer function's mid-frequency dip.
  - **What the spectrum can decide, from the optics alone** (worked out 2026-09-29, before any capture's spectrum was read). The cutoff is `D / lambda`, at the short edge of the passband, where the last power comes from. For ruling the Maksutov out it is reckoned at **400 nm in every plane**: the shortest any plane passes behind a UV/IR cut, since a Bayer dye leaks a little short light and a cutoff reckoned at the dye's nominal edge would let a Maksutov look larger than it is. A Bayer capture's colour planes are sampled at twice the sensor pitch, and the floor is read in each plane's corners, from 0.6 cycles a pixel outwards. So the Maksutov can be ruled out only where 1.15 times its 400 nm cutoff falls short of the corners: a mono capture up to **0.42 arcsec a pixel**, a Bayer one up to **0.21**. At prime focus (0.41 to 0.52) that leaves only mono captures, and a colour capture there, the very case the disk size cannot settle, is left to the spider.
  - **The method, checked on synthetic captures first** (`ApertureFromSpectrumTests`, `OpticsPrimitiveTests`; Kolmogorov phase screens with subharmonics through each pupil, 1,500 frames, r0 8 cm at 550 nm):

    | Capture | Measured cutoff (truth) | Lower bound on D | Maksutov |
    |---|---|---|---|
    | Maksutov, 0.4"/px | 0.297 (0.360) c/px | 84 mm | not ruled out |
    | Newtonian, 0.4"/px | 0.484 (0.896, past the corners) | 137 mm | ruled out |
    | Newtonian, 0.15"/px | 0.281 (0.336) | 213 mm | ruled out; the Newtonian never |

    - **A measured cutoff is where the signal sinks into the noise**, a matter of the capture's signal to noise before it is one of the pupil. At 150 frames both pupils came back at the same 0.25 cycles a pixel. So it is a LOWER bound, never above the pupil's, and "within 15 % of the pupil" was the wrong thing to pre-register: the Maksutov came back 18 % low even at 1,500 frames.
    - **Pooling the rings past the Maksutov's cutoff** was tried instead and is weaker (3.2 and 4.5 standard errors where the bound says plainly 137 and 213 mm): the noise-only rings near the corners carry the smallest errors and swamp the few with signal.
    - **The spider at a real disk's size is unmistakable:** 794 for a Newtonian (at 34.9 degrees, its vanes at 35), 0.67 for its obstruction without the vanes and 0.96 for the Maksutov, with Jupiter's 23" radius at 0.4"/px in a 256 px frame. At a 6" disk the same statistic read 0.6: the halo that close to the disk swamps the spikes.
    - **Two traps the synthetic check found in itself.** A plain FFT phase screen was 28 % short of Kolmogorov's structure function at 4 cm, since scales larger than the screen tilt every separation; subharmonics bring it within 15 %. A small render grid wraps the disk's halo around its edges, and the four periodic copies print a four-fold pattern aligned with the grid (a Maksutov read 73). The stack is therefore rendered once as the ensemble mean (the pupil under Fried's tilt-removed long-exposure transfer function) on a grid four times the frame.
  - **The spider, from the stack's halo:** the azimuthal harmonics of the stack in a full annulus from 1.3 disk radii to the nearest frame edge (a full annulus, since a rectangle's corners reach farther out along its diagonals and would print a four-fold pattern of their own). The statistic is the mean power of harmonics 4 and 8 over the mean power of 3, 5, 6, 7, 9, 10 and 11. Harmonics 1 and 2 are left out: an off-centre disk and its oblateness make them. Saturn is left out altogether, for its rings.
- **Measured against T3:**
  - WinJUPOS's `.ims` outlines and central meridians for the same 2022 Jupiter stacks.
  - Belt-edge latitudes on the projected map against OPAL's, in planetographic latitude as JUPOS uses: `tan(phi_g) = (a/b)^2 tan(phi_c)`, about 3.8 degrees apart at 45 degrees.
- **Pre-registered:**
  - The disk centre agrees with WinJUPOS within 0.2 px, the equatorial radius within 0.5 % and the central meridian within 1 degree.
  - The belt-edge latitudes agree with OPAL's within 1 degree. **Moved to R6** (#815), which builds the projection onto the spheroid that the latitudes are read on.
  - Every session's measured cutoff falls within 15 % of 254 mm or of 102 mm, which classifies it, and the spider cross appears in exactly the sessions classified as the Newtonian.
  - **Revised 2026-09-29, after the synthetic check and before any real capture was read** (the cutoff criterion above failed it):
    - The measured cutoff is the highest frequency at which two neighbouring rings each stand 3 standard errors above the corner floor, the errors taken over frames. Read as a lower bound on D at 400 nm, a bound above 117 mm (102 plus 15 %) rules the Maksutov out. Nothing in the spectrum confirms the Maksutov: a bound below 117 mm may be a Newtonian whose power sank into the noise.
    - The spider: a statistic above 10 is a spider (the Newtonian), below 3 is none (the Maksutov), and in between, or with no full annulus in the frame, is inconclusive.
    - A session is the Newtonian if either says so and the other does not contradict it, and the Maksutov only if the spider is absent and no plane rules it out. A spectrum ruling the Maksutov out beside a spider-less halo is a CONFLICT, reported rather than settled.
    - Only Jupiter: the ephemeris covers Jupiter and Saturn, and Saturn's rings defeat both the limb fit and the annulus.
    - **Added after the FIRST real session, and able only to withhold a verdict:** a spider-less halo is evidence only where fewer than half of the annulus' raw samples sit at their frame's black level. The first session read (2021-12-16 11:11, ASI462MC at offset 0 and gain 130 in RAW8, the disk peaking at 73 ADU) had 90 % of its annulus at exactly 0, and 98 % from 1.9 to 2.2 radii: a clipped sky, where a spike worth a fraction of an 8-bit step never registers. The synthetic check had no quantisation, which is how the rule came to have the blind spot. The gate can turn a "Maksutov" into "undecided" and nothing else.
  - **What the real captures said, and the revisions they forced (2026-09-29).** Fourteen Jupiter captures, the best 2,000 frames of each (`tianwen planetary aperture`):

    | Night | Camera | Scale | Spider (annulus width) | Verdict |
    |---|---|---|---|---|
    | 2021-12-16, 3 captures | ASI462MC | 0.415 to 0.427"/px | 11:11 clipped (94 % at black); 11:37 0.8 (56 px); 11:43 0.0 (23 px) | undecided; the Maksutov by the owner's dates |
    | 2022-09-03, L R G B | ASI290MM | 0.482 to 0.499"/px | L 9.6, R 18.3, G 10.6, B 2.4 (29 px) | Newtonian |
    | 2022-09-29 ("2x" folder) | ASI462MC | 0.403"/px | 0.1 (18 px, a PIPP crop) | undecided; the Newtonian by the Barlow |
    | 2022-10-09 | ASI462MC | 0.312"/px | no full annulus in the frame | undecided; the Newtonian by the Barlow |
    | 2024-12-15, 3 captures | Uranus-C | 0.493 to 0.511"/px | 16.5, 30.9, 34.3 | Newtonian |
    | 2025-01-02, 2 captures | Uranus-C | 0.192"/px (the Barlow) | 18.2, 11.5 | Newtonian |

    - **The Maksutov verdict is withdrawn: "below 3 is none" failed on a capture of known telescope.** 2022-09-03's four captures came minutes apart through one Newtonian, and its Blue read 2.4 with Jupiter near the frame's edge, an annulus only 29 px wide. The user adds that the ASI462MC was on the Newtonian too, and that most sessions are. So the verdict is one-sided: a spider above 10, or a frames' cutoff past 117 mm, says Newtonian, and nothing in these data says Maksutov. A capture with neither is undecided, and the CONFLICT case goes with the Maksutov verdict. What would confirm the Maksutov lies outside the data: the dates the user owned it.
    - **The misses have narrow annuli.** Every spider-less capture on an unclipped sky but one had an annulus under 30 px wide (a disk near the frame's edge, or a PIPP crop). The exception is 2021-12-16 11:37, 56 px wide on a sky at 9 ADU, and that night was the Maksutov (below).
    - **The image scale is a fingerprint only at prime focus.** The 10 inch alone is 1200 mm, 0.498"/px at the three cameras' common 2.9 um pitch, and both prime-focus nights measure 0.487 to 0.511, within the limb fit's 2 %. Other sessions used the 2.5x Barlow at a varying working distance, whose magnification varies with it.
    - **What the owner knows settles two more (2026-09-29): the Maksutov never had a Barlow and was always on a driven equatorial mount**, while the Newtonian before 2023 was on its Dobsonian base, untracked or on an equatorial platform that is not precise. So a session taken through the Barlow is the Newtonian: 2022-09-29 (its folder is "Jupiter 4ms 2x RGB") and 2022-10-09 (1.92 m, half again the Maksutov's 1.3 m). The two columns above keep the data's own verdict apart from the owner's.
    - **2021-12-16 is the Maksutov: the owner bought it in November 2021**, a month before, and the data agree on every count below. It was tracked (the disk creeps about 0.5 px/s through the 88 s of 11:11, with one 6 s bump of 50 px; untracked it would cross the 320 px window in about 9 s), which either mount could do. Its 1.40 to 1.44 m is 8 to 11 % past the Maksutov's nominal 1300 mm (f/12.74), which back focus gives a Maksutov, since it focuses by moving its primary, and which is well past the limb fit's 2 % on the scale. And 11:37's annulus is 56 px wide on a sky at 9 ADU, where every Newtonian night reads 10 to 34, and it reads 0.8. The field's rotation cannot help: Jupiter was 5 hours west and 14 to 20 degrees up, where an alt-az field turns only 0.6 degree over the three captures, and the limb fit's axis moved 4.4 degrees between two captures of 2024-12-15 tracked to 5 px. So the spider test's one negative on a wide annulus over an unclipped sky was right, and its misses are all narrow annuli, which is the power the next revision of the statistic has to state.
    - **The spider statistic was made robust after the real halos were LOOKED at, before the verdicts were read.** Three moons in 2022-09-03's annulus put power into every harmonic and read 0.4 beside a four-armed pattern plain to the eye. The z-score per ring, the median per angle bin, the profile read at each pixel's own radius (the square grid's own four-fold) and elliptical rings in the disk's shape (an oblate disk's own four-fold) came out of that, each pinned by a synthetic test. Its thresholds stay those of the synthetic check, never tuned to the real statistics.
    - **The halves' shared detail (T2) is reported, never decided on.** The two half-stacks share the sensor's fixed pattern, which reads as detail both hold: 2022-09-03's luminance "ruled the Maksutov out" by the detail alone, at 118 mm against a 117 mm line.
  - Kill line: a miss means the limb model is wrong (limb darkening, the flattening, or the sky background), and no later phase uses the geometry until it is fixed. A cutoff matching neither aperture means the scale is wrong, or a third telescope, which the user is asked about.

### The limb fit's cost (#1106)

**Done** (2026-10-03). A cold `PlanetaryLimbFit.Fit` took 10 to 23 s on a real master (Release), and the best stack paid two after stacking: one in the sharpening, one in the score it prints. A probe of each search gave the reason:
- **The searches do not waste iterations:** each converged in 11 to 34.
- **The model is the cost:** one evaluation renders the disk supersampled over the annulus's box and blurs it twice, 7 to 15 ms on a 49 px disk and 39 ms at full scale on an 81 px one, and a cold fit makes about 1,000 of them over its four searches.

**What changed, with the same bits** (`DiskModel.Evaluate`):
- each evaluation renders, blurs and reads back its rows in parallel bands;
- the column pass adds whole rows a tap at a time;
- a cold fit's searches run at once, the best still chosen in their order.

Every output gathers into its own cell with its taps summed first to last, so nothing changes order:
- the probe printed every parameter of every search to the last digit unchanged on three real masters;
- T1's three renders read exactly the numbers above;
- `planetary sharpen` wrote byte-identical masters for 2022-09-03 Red and 2022-10-09.

| | Before | After |
|---|---|---|
| A cold fit, 2022-09-03 Red (49 px) | 9.3 s | 1.8 s |
| A cold fit, 2022-10-09 (81 px, binned then refined) | 18.4 s | 3.2 s |
| A cold fit, 2024-12-15 Uranus-C (48 px) | 10.4 s | 2.5 s |
| `planetary sharpen`, 2022-09-03 Red | 44.1 s | 5.7 s |
| `planetary sharpen`, 2022-10-09 (three channels) | 81.3 s | 13.3 s |
| `planetary stack` after the stack, 2022-10-09 | 49.6 s | 10.1 s |

The fits include the process's start. The row-ordered column pass was kept on an alternated A/B of five runs each (medians 3.17 against 4.13 s on 2022-10-09, 1.81 against 2.14 s on Red). The issue's other candidates (a binned coarse fit for small disks too, fewer searches where the caller decides one, a cap on the clearly worse ones) each change the fit and would need T1 again, so they were not taken. `AFitIsTheSameFitEveryTimeThoughItsRowsRunAtOnce` pins that the parallel evaluation cannot change a fit.

## R2 Rendered truth and a seeing model calibrated on the capture

**Issue:** #1050.

- **What:** `tianwen planetary render-truth` produces T1 for a capture's geometry. `tianwen planetary degrade` then turns it into a synthetic SER with the capture's own seeing, optics and camera:
  - **Tip-tilt:** the global shift series, measured by `GlobalAligner` on the real capture (plus R0's crop origins), with its spectrum and frame-to-frame correlation. At 445 fps, frames 2.2 ms apart share seeing.
    - The series is two motions: the mount's, smooth and slow (tracking error, or drift), and the seeing's, fast. The smooth part is fitted and removed before the seeing's is measured, and reported as the mount's.
    - The mount changed between sessions: the 10 inch was used on its Dobsonian base and later taken off it (the user, 2026-09-28; 2024-12-15 is after). The measured drift says which mount each session had, rather than assuming it.
  - **Local warp:** the field's amplitude, spatial correlation length and temporal correlation, measured from alignment-point tracks (R5).
  - **Blur:** a per-frame blur distribution fitted to the real capture's quality distribution, as Kolmogorov phase screens through the aperture (aotools and HCIPy are the reference implementations to learn from).
  - **Camera:** the Bayer mosaic, the 8-bit or 16-bit quantisation, read noise and shot noise at the measured gain.
- **First principles:** the synthetic capture is useful only where it is statistically the real one, as the deep-sky noise injection had to match the real band ratio (`reference_injected_noise_shape_calibration.md`). Every term is measured on the real capture, never carried as a constant.
- **Pre-registered:**
  - The synthetic capture matches the real one within 10 % on five statistics: the global shift RMS, the warp correlation length, the quality distribution's shape (its percentiles), the per-band noise, and the lag-1 frame correlation.
  - Kill line: a statistic outside that band means a physical term is missing, and the synthetic capture is not used to choose any parameter until it matches.

### R2 part 1: the render, and T1

**Done** (2026-09-29).

- **The map:** `PlanetMap` reads a global map in OPAL's conventions: planetographic latitude, north in the first row, west longitude with the left edge at 0 and decreasing to the right, 10 samples a degree. Checked on the 2022 map: its Great Red Spot reads at 23 degrees south. OPAL's maps are Minnaert-flattened, and each filter's k is in the readme (F631N 0.999 in 2022 and 2024).
- **The render:** `PlanetaryRender` casts a ray per sample onto the ephemeris' oblate spheroid at the capture's geometry, reads the map at the point hit, and puts back the map's limb darkening, lit from the sub-solar point (`PhysicalEphemeris.SunOnTheDisk`, whose phase angle agrees with the ephemeris' to the thousandth of a degree). Through a telescope it renders at a scale fine enough for the pupil's cutoff, convolves with the pupil's PSF, and bins to pixels. It is pinned against formulas of its own, never against the limb fit: the outline's area to 0.005 %, a meridian and a latitude circle to a hundredth of a pixel, the phase's side, the flux kept through diffraction, and Airy's encircled energy.
- **The verb:** `tianwen planetary render-truth --map --utc` renders at an image's disk (`--like`) or a given one, optionally through a Moffat seeing, at an output scale (`--upsample`, R5a), and with `--fit` reports the limb fit's error against the geometry rendered.
- **T1, the limb fit on a rendered Jupiter** (R1's decider). A synthetic Jupiter with belts, dark poles and a red spot, at 2022-09-03's geometry, through the Newtonian's pupil and a Moffat seeing the fit's model does not have:

  | Seeing (FWHM, beta) | Centre error | Radius error |
  |---|---|---|
  | 3 px, 3 | 0.05, 0.03 px | +0.36 % |
  | 6 px, 3 | 0.04, 0.04 px | +0.29 % |
  | 6 px, 2 | 0.04, 0.05 px | +0.31 % |

  And OPAL's 2022 F631N map itself, rendered at the same geometry through Moffat seeing of 3, 5 and 7 px: the centre within 0.04 px, the radius +0.44, +0.19 and +0.17 % large. **It passes the pre-registration** (centre within 0.2 px, radius within 0.5 %).

  These renders cut the pupil's diffraction wing short. With it in full (#1213) the synthetic Jupiter's (6 px, beta 2) case reads +1.33 %, on
  the fit's far halo branch, and is skipped; OPAL's map stays inside the rule (-0.41 to +0.44 % over 3 to 7 px). See
  "The limb fit's two branches under a broad wing", #1221.
- **What T1 found wrong in the limb fit, and fixed** (`PlanetaryLimbFit`):
  - A cell the limb crosses was lit by its centre alone, so the model jumped and the search stalled in a worse minimum on a phased disk (2.4 % small where the truth fitted to 0.2 %). A cell is now lit by the fraction of it inside the limb.
  - A uniform albedo read the dark polar regions as a smaller disk. The albedo is now a smooth function of latitude, with an odd term for the hemispheres' difference, counted from the observer's latitude.
  - The Sun was put on the equator, where on 2022-09-03 the lit side is 5.2 degrees off it, which moved the centre 0.14 px along the axis. The tilt comes from the ephemeris, and both ends of the axis are tried.
  - A single Gaussian blur against seeing's Moffat wings and the diffraction rings left the radius 0.4 to 0.7 % large. The blur now has a wider second Gaussian, a nuisance term: in every T1 case it holds half the light (its bound) at 1.9 to 57 times the core's width, a pedestal rather than a measured PSF. Its width was first bounded at 8 times the core's, which held a beta-2 Moffat at both bounds and moved the radius to +0.61 %; the bound is 64.
- **Against WinJUPOS again, with the fixed fit:** R1 missed its outlines by up to 1 px and 1.7 %; the fixed fit misses them by:

  | Session | dx | dy | dR |
  |---|---|---|---|
  | 2022-09-03, the Red, Green, Blue and luminance stacks | -0.21 to -0.39 px | +0.53 to +0.82 px | -0.91 to +0.27 % |
  | 2022-09-29, five RGB stacks | +0.44 to +0.66 px | -0.04 to -0.21 px | +0.14 to +0.84 % |

  Each session's offset has one sign across its stacks, and the stacks are wavelet-sharpened, which rings at the limb. An outline WinJUPOS's user sets by hand once a session fits that pattern; the fit's own error on a rendered Jupiter is a tenth of it. So the residual is WinJUPOS's, and R1's question is closed on T1.
  Re-opened (#1221): through the full diffraction wing the fit's own error reaches +1.33 % on one T1 case, as large as these residuals.

### R2 part 2: the synthetic capture

**#1394, decided: the statistics register plainly** (the owner, 2026-10-11). They registered whitened (R2's calibration), and on a large disk the
whitened global aligner jumps between wrong peaks: on the EdgeHD Jupiter it read an aligner's error of 2.38 px where plain read
0.15, and the mount drift a twin replays comes from it (#1388). Measured against the rules set on #1394 (2026-10-11, one build,
each arm measuring the real capture afresh and making its twin):

| | aligner's error against the limb, real | the twin's disk motion by the limb, over the real |
|---|---|---|
| 2022-09-03 Red, 3,000 frames, whitened | 0.708 px | 0.898 |
| the same, plain | 0.114 px | **0.897** |
| EdgeHD 678MC Jupiter, 300 frames, R / G / B, whitened | 3.63 / 1.49 / 1.71 px | 1.019 / 1.017 / 1.018 |
| the same, plain | 0.151 / 0.154 / 0.211 px | 0.917 / 0.922 / 0.918 |

- **Rule 1 holds on both:** plain's aligner is 5 to 24 times nearer the limb than whitened's.
- **Rule 2 fails as written on Red, by 0.3 points** (0.897 against the 10 % bar), and holds on the EdgeHD (8 % low).
  - Whitened reads 0.898 on Red too, so the Red twin's disk motion is the twin's calibration and not the registration. That
    calibration has moved since R2.
  - On the EdgeHD, whitened's 1.02 is the twin replaying the aligner's failures as the mount's drift.
- So rule 3 did not fire, and the owner made plain the default: `CaptureStatisticsOptions.WhitenedCorrelation` is false, so
  `degrade`, `seeing` and `twin` all register their statistics plainly, and `--whitened-correlation` on each reads them as R2's
  calibration did. #1394 closes with it.
- **Open: #1486, the limb's edge width is read at the limb fit's start.** On frames that never move, whitened registration read 0.1 px of
  shift and widened the edge 0.03 px; plain reads 0.0004 px and leaves it as it is (`TheLimbsEdgeWidthIsTheBlursForAUniformDisk`). The
  same test showed the statistics read the edge at `PlanetaryLimbFit.Start`'s radius, 31.3 px on a 30 px disk, so 4.90 px where the
  true disk reads 5.09. The start's radius moves with the blur, so the statistic mixes the two; reading it at the fitted limb moves every
  twin-against-capture number, so it waits on rules and a re-measure.

**#1409 F6b, measured: the statistics' frame grade stays the Laplacian, the gradient an option** (the owner, 2026-10-11: "only if it doesn't
degrade other things"). The statistics grade frames with the Laplacian (the reference, the best tenth, the quality's spread), the stack
with the gradient, and R4 read the Laplacian near chance on 8-bit frames. `CaptureStatisticsOptions.QualityEstimator`, `--quality
gradient|laplacian` on `degrade`, `seeing` and `twin`; a saved statistics file is keyed on it. Rules set on #1409 first; one build,
each arm measuring the real capture afresh and making its twin, on R2's Red, #1281's EdgeHD Jupiter and S3's Saturn:

| | best tenth's edge width, real, L to G | fitted mismatch, capture mean, L to G | matched rows, L to G |
|---|---|---|---|
| 2022-09-03 Red | -4.6 % | 0.601 to 0.562 | 8 to 10 |
| EdgeHD Jupiter, R / G / B | -4.8 / -6.3 / -5.8 % | 0.556 to 0.546 (R alone +47 %) | 32 to 30 |
| Saturn 2022-10-09, R / G / B | -5.1 / -15.4 / **+8.1 %** | 0.388 to 0.283 | 22 to 23 |

- **Rule 1 fails on Saturn's blue**, 8.1 % wider where 2 % was allowed; the six other channels' best tenths are 4.6 to 15.4 % sharper.
- **Rule 2 fails**: seven rows matched under the Laplacian no longer do (mostly halo annuli), though the means fall on all three captures.
- **The gradient picks one sharpest frame across a capture's colours** (Saturn: 2288, 2176, 2175), where the Laplacian picks frames
  hundreds apart (2111, 845, 338). The twins were calibrated under the Laplacian, so making the gradient the default means refitting them
  first and reading these rules again.

**Done** (2026-09-29), the kill line firing on the sky's finest bands (below). `tianwen planetary degrade <capture> --map --output` measures the real capture, makes the synthetic one, measures it the same way and prints the comparison; `tianwen planetary seeing` measures any capture alone.

- **How a synthetic frame is made** (`PlanetaryDegrade`):
  - The map, rendered on the spheroid at the capture's geometry without diffraction, sampled finely enough for the pupil's cutoff at the filter's wavelength (2 samples a pixel for Red on 2022-09-03), and rendered afresh every 2 s as the planet turns.
  - Through the pupil and a phase screen that evolves from the last frame's (`EvolvingPhaseScreen`): each mode and subharmonic is carried by the wind and partly renewed (Srinath et al. 2015). Its structure function matches the static screen's, and with nothing renewed it is the same air moved on. An outer scale (von Karman) takes from the structure function as Tokovinin's first order says (`PlanetaryDegradeTests`).
  - Integrated over the exposure: the pupil's window slides across the same screen in steps of at most a centimetre while the shutter is open (9 cm in 4 ms at 22 m/s). An instant's full-contrast speckle jittered the aligner and every frame-to-frame statistic.
  - The disk moves by the screen's own tilt, on the real capture's slow drift (its one-second running mean, the mount's). Replaying the real capture's measured shifts instead was the first design, and counted the aligner's error twice: once in the replayed shifts and again when the synthetic capture was measured.
  - Optionally, a telescope's own defocus (Zernike, RMS nm), a layer of turbulence at the telescope with its own r0, outer scale and drift, and a local warp that moves surface brightness without changing it (a lossless screen keeps the radiance; a Jacobian, tried, was both unphysical and printed its grid into the frames).
  - Binned to pixels and read out: Poisson electrons, read noise, the offset, rounded and clipped to 8 bits.
  - The telescope's wide scatter: a share of each frame's light spread over the whole fine window by a kernel (1 + (r / core)^2)^(-3/2), past the PSF grid's reach, entering the frame's transfer function beside its PSF.
  - The camera from the real frames, fitted through the 8-bit rounding pixel by pixel (`PlanetaryCaptureStatistics.SkyByPixels`, below): the offset the sky's level 2.5 to 3.5 radii from the disk; the read noise the far sky's frame-to-frame noise (0.175 ADU); the gain from the finest band's noise on the disk (32 e-/ADU, which the capture's own SharpCap settings confirm: gain 50 on an ASI290MM is about 2 e- a 12-bit ADU, sixteen times that in 8 bits). A photon transfer from consecutive frames' differences was tried first and read the seeing's changes rather than shot noise: no slope at all.
  - Written beside the SER: the truth at the reference frame's time (FITS, in the frames' ADU) and each frame's shift and Strehl ratio, the truth R4 grades frames against.
- **Not modelled:** the blur varying over the disk (one PSF a frame, only the warp varies), the camera's fixed pattern, and the filter's width (one wavelength).
- **The five statistics, defined in code before any synthetic capture was measured** (`PlanetaryCaptureStatistics`, one routine for both captures):
  1. **The shift's seeing RMS:** every frame's shift against the sharpest frame (`GlobalAligner`), less a centred one-second running mean (the mount's part, reported as its straight-line rate and its wander about that line), RMS per axis.
  2. **The warp's correlation length:** alignment points whose whole patch lies on the disk, matched on means of consecutive frames after the global shift; each point's own mean and each frame's mean over its points taken out; the correlation of two points' displacements against their separation, and where it falls to 1/e.
  3. **The quality distribution's shape:** the grader's Laplacian score of every frame, its 5th, 25th, 75th and 95th percentiles over its median.
  4. **The per-band noise:** consecutive frames whose relative shift is within a fifth of a pixel of whole, differenced after that whole shift; a trous bands 1 to 4 of the difference, their RMS over the sky (1.3 to 1.6 radii) and their clipped RMS over the disk (inside 0.8), over the square root of two.
  5. **The lag-1 correlation:** of consecutive frames' quality scores.
- **Added as the comparisons needed them:** the flux's variation over quarter seconds and frame to frame; the limb's edge width in the aligned means; the limb fit on the aligned means (its Minnaert k is the planet's, its blur the capture's) and on single frames (every fourth, each where its shift put its disk: the disk's own motion, the aligner's error against it, each frame's blur); the halo, annulus by annulus over the local sky; and the camera's sky levels and noise, each fitted through the rounding pixel by pixel. `--real-statistics` keeps a capture's statistics in a file, versioned so a stale one is measured again.
- **What 2022-09-03's Red capture says** (ASI290MM, 8 bits, 4 ms, 216 fps, 12,990 frames over 60 s, a disk 49 px in radius at 0.497"/px):
  - The aligner reads 1.15 px (0.57") RMS per axis of seeing; the imprecise platform drifts the disk 1.15 px/s and it wanders 4.9 px about that line. By the limb, most of the 1.15 is the aligner's own error (below).
  - **The warp is not measurable in it.** On single frames, and on means of 4, 8 and 16, the points' displacements correlate with nothing beyond the overlap of neighbouring patches, and read 0.6 to 0.8 px RMS. The first attempt took points across the limb and on the moons, 222 px apart over a disk 98 px across, which follow the edge or the moon rather than the warp; only points wholly on the disk are kept.
  - **The Laplacian score is mostly noise here:** its 5th to 95th percentiles span 0.96 to 1.04 of its median, and consecutive frames' scores correlate at 0.07. That is R4's hypothesis seen on a real capture.
- **Calibrating on the capture's first 3,000 frames** (`--frames 3000`, 12 s; `--real-statistics` keeps the real capture's measurement, `PlanetaryCaptureStatistics.SaveAsync`). What the trials found, in the order they found it:
  1. **Replaying the real shifts counted the aligner's error twice**: once in the shifts replayed, and again when the synthetic capture was measured. The disk now moves by the screen's own tilt, on the real capture's one-second running mean (the mount's drift).
  2. **An instant's PSF is too speckled**: its full-contrast speckle jittered the aligner and every frame-to-frame statistic. The PSF is integrated over the 4 ms exposure.
  3. **The Laplacian carries no seeing on this capture**, so the limb's edge width was added: the level just inside the limb over the steepest fall, in the mean of every frame aligned and in the best tenth's. The real capture's lucky tenth is barely sharper (7.28 px against 7.37) where seeing alone made the synthetic one 5 % sharper.
  4. **A static defocus is ruled out**: 150 nm RMS matches the limb, but the frames' truth moves 0.79 px while the aligner reads 2.39 (5.25 at 250 nm), where the real capture reads 0.96. Defocus puts zeros in the transfer function inside the sampled band, where the phase correlation's whitening then weighs noise as much as signal.
  5. **The limb fit on the aligned means separates the planet from the blur**: Minnaert k 1.050 real against 1.033 synthetic, so the rendered limb is right, while the blur's core is 1.58 px in the real best tenth against 0.75 in the synthetic one.
  6. **The aligner's shift is two things, and on this capture the error is the larger**. Fitted alone on single frames, the limb lands on a synthetic capture's truth to 0.04 px RMS where the aligner is off by 0.45 (0.019 against 0.115 in the statistics' own test). By the limb, the real disk moves 0.58 px RMS per axis, not the 0.96 the aligner reads; the aligner errs by 0.71. The first "match" at r0 5 cm was two different mixtures: the synthetic moved 0.81 px and erred 0.41.
  7. **The real frames are blurrier and move less**: what turbulence at the telescope does (the tube's air, the mirror's boundary layer), whose outer scale is about the tube's, so it blurs without moving the disk (`ALayerAtTheTelescopeBlursWithoutMovingTheDisk`: a like loss of peak for 6 % of the free air's tilt). With it drifting (0.5 to 1 m/s), the sky's finest bands rose 1.2 to 1.9 times and the frame-to-frame flux doubled: the real capture has no flickering halo. Held still, the flux and the lag-1 match.
  8. **The camera's terms were wrong twice.** They were read in the ring beside the disk, whose light the synthetic capture then added again, and they were read off an 8-bit sky's rounded values. Such a sky reads one or two values (the far sky 17 in 92 % of its samples, 16 in 8 %), whose mean is not the level and whose spread the mean alone sets. They are now fitted through the rounding (`PlanetaryDegrade.RoundedGaussianFit`) in the far sky, three radii and more out with moons left out: a level of 16.80 ADU and a read noise of 0.21. The ring gives the same noise under 0.25 ADU of halo, where the rounded moments had given 17.00 and 0.19, and the far sky's 16.92 and 0.27.
  9. **A warp is bounded, not measured**: the alignment points read 0.79 px RMS on the real capture and 0.67 to 0.78 on synthetic ones with no warp at all. A warp of 0.35 px with a 20 px correlation tripled the frame-to-frame flux (0.37 % against 0.12 %), because a lossless screen keeps the radiance and a warp whose divergence does not cancel over the disk changes its light; the real capture's steady flux leaves no room for it.
  10. **The telescope scatters light past the PSF grid's reach.** The real sky stands 0.43, 0.15, 0.08 and 0.03 ADU over the local sky at 1.15 to 1.3, 1.3 to 1.6, 1.6 to 2.0 and 2.0 to 2.5 radii (`CaptureStatistics.Halo`, fitted through the rounding pixel by pixel), where the synthetic sky stopped dead at 1.65 radii: the PSF grid of 128 fine samples reaches 32 px. A wide scatter kernel over the whole window, 5 % of the light with a 5" core (`--scatter`, `--scatter-core`), matches the first two annuli.
- **The calibrated twin** (free air r0 8.5 cm at 500 nm, outer scale 4 m, 22 m/s; a still layer at the telescope, r0 2.7 cm, outer scale 0.25 m; 5 % scattered with a 5" core; 4 ms; no warp, no defocus), measured on three seeds:

  | Statistic | Real | Synthetic, 3 seeds | Ratio | Seed spread |
  |---|---|---|---|---|
  | **Shift's seeing RMS** (the aligner's) | 0.963 px | 1.069 px | 1.11 | 0.22 px: within noise |
  | **Warp correlation length** | at most 9 px | at most 3 to 9 px | | bounded in both, measured in neither |
  | **Quality p5, p25, p75, p95 over the median** | 0.963, 0.985, 1.016, 1.039 | 0.964, 0.985, 1.016, 1.039 | 1.000 to 1.001 | |
  | **Quality lag-1** | 0.082 | 0.049 | 0.59 | 0.033: within noise |
  | **Noise, disk bands 1 to 4** | 1.116, 0.265, 0.147, 0.131 ADU | 1.103, 0.264, 0.141, 0.109 ADU | 0.99, 0.99, 0.96, 0.83 | band 4 0.022: within noise |
  | **Noise, sky band 4** | 0.044 ADU | 0.041 ADU | 0.94 | |
  | **Noise, sky bands 1 to 3** | 0.078, 0.018, 0.009 ADU | 0.119, 0.027, 0.012 ADU | 1.52, 1.50, 1.38 | **outside, 11 to 42 spreads** |
  | The disk's motion by the limb | 0.582 px | 0.528 px | 0.91 | 0.003 px |
  | The aligner's error against the limb (seed 1) | 0.708 px | 0.722 px | 1.02 | |
  | Limb edge width, every frame and best tenth | 7.37, 7.28 px | 6.87, 6.77 px | 0.93, 0.93 | 0.18, 0.16 px |
  | Single frames' edge width, p10, p50, p90 (seed 1) | 5.11, 5.39, 5.63 px | 5.01, 5.20, 5.38 px | 0.98, 0.97, 0.96 | |
  | Minnaert k (the mean's limb fit) | 1.050 | 0.979 | 0.93 | |
  | Halo over the local sky, 1.15 to 1.3 and 1.3 to 1.6 radii | 0.434, 0.155 ADU | 0.438, 0.142 ADU | 1.01, 0.92 | |
  | Halo, 1.6 to 2.0 and 2.0 to 2.5 radii | 0.082, 0.029 ADU | 0.044, 0.018 ADU | 0.53, 0.61 | |
  | Flux, over quarter seconds and frame to frame | 0.92, 0.12 % | 0.93, 0.14 % | 1.01, 1.19 | frame to frame 0.02 %: within noise |
  | Camera: the far sky's level and noise, the local sky's level | 16.747, 0.175; 16.772 ADU | 16.770, 0.173; 16.776 ADU | | |

  The five pre-registered statistics in bold; the rest were added as the comparisons found what the five could not tell apart. A seed's spread is the synthetic capture's own sampling noise, which the real value has as well, so a ratio outside 10 % that sits within about two of them is no evidence of a missing term.

- **The verdict, against the pre-registration:**
  - Every statistic of the disk matches, inside 10 % or within its own sampling noise: its motion, its blur (single frames and aligned means), the quality's shape, all four bands of its frame-to-frame noise, its flux, and the halo out to 1.6 radii.
  - **The kill line fires on the sky's three finest bands**: the ring 1.3 to 1.6 radii from the disk flickers about 0.10 ADU more between frames in the synthetic capture than in the real one, which is exactly camera noise at its level (it flips 1.5 % of the time, what a noise of 0.17 ADU at 16.93 gives). What it is not: the free air's PSF (held still, the synthetic ring was unchanged), the camera's terms (they agree to 0.02 ADU in level and 0.002 in noise), or banding (rows through the disk read 0.006 ADU lower than the rest, columns 0.016 higher). The real ring flips as if its 0.15 ADU of halo carried no shot noise, and what the model lacks there is not yet found.
  - So, as pre-registered, no parameter is chosen on the synthetic capture yet. Whether a parameter measured on the disk alone (every one R3 to R8 names) may be chosen on it while the sky's finest bands stay unmatched is put to the user in #1050.
  - **The pre-registration named no sampling error.** At 3,000 frames the lag-1 wanders 67 % from one seed to the next and the aligner's shift 20 %, so a 10 % band on them tests nothing. From here on a statistic is read against its spread over seeds (`--seed`), which the trials above had not done until the last three.
- **Not modelled:** the blur varying over the disk (one PSF a frame, only the warp varies), the camera's fixed pattern, the filter's width (one wavelength), and whatever keeps the real sky's ring from flickering.
- **Found for the later phases:**
  - **R4, R5:** on a disk, the limb fit registers a frame ten times better than the phase correlation (0.04 against 0.45 px on the truth). A frame's global alignment by its limb is the first thing R5 measures.
  - **R4:** the Laplacian score is noise on this capture (its 5th to 95th percentiles 0.96 to 1.04 of the median, its lag-1 0.08), as the plan's hypothesis has it.
  - **R7:** the real capture's blur is mostly static (a still layer at the telescope and a wide scatter), which a deconvolution can measure once, from the stack; the scatter's 5 % is light R7's inverse must not try to put back as detail.
  - **The ASI462MC's captures** need their own camera terms; dark video at the captures' settings (RAW8, high speed, 4 ms, offset 53, gain 121 and 170) would pin them, and the camera is on hand.

## R3 Metrics, validated against the truth

**Issue:** #1051.

Each metric lives in Lib and is shared by the CLI verb and the stack itself (`tianwen planetary measure`).

- **Fidelity against T1, per wavelet band:** the transfer the pipeline recovered in each band (recovered over true amplitude) and the error it left. This is the MTF of the whole pipeline, and what every parameter is chosen on.
- **Ringing:**
  - The limb's radial profile against the truth's.
  - An undershoot outside the limb below the sky background, in MAD units, against the input's own null (the deconvolver's `ring_excess`, rebuilt on the limb).
  - Overshoot across belt edges.
  - The Gibbs reference is about 9 % for a hard spectral cut.
  - Marziliano's edge-ringing metric and a slanted-edge overshoot are the published forms to compare with.
- **Fabrication:** power above the diffraction cutoff against the input's. A restoration may not raise it.
- **Truth-free versions for real captures:** split-half agreement per band (T2), the limb undershoot, and cutoff power where the capture samples the cutoff.
- **Pre-registered:** each truth-free metric must rank candidate stacks as the truth-based metric does on the synthetic captures (Spearman at least 0.8) before any conclusion on a real capture rests on it. The Laplacian score, which rises with noise, is not a metric of the result anywhere in this plan.

### R3 results

**Done** (2026-09-30): the limb's undershoot passes; the halves' agreement fails and waits on R7's measured blur.

- **The metrics** (`PlanetaryMetrics`; `tianwen planetary measure <capture> --truth`):
  - Every plane is normalised to a sky of 0 and a disk mean of 1. It is registered onto one disk (the truth's) by the limb fit, and moved by the Fourier shift theorem, exact for a band-limited plane where interpolating blurs the finest band. Distances are counted in radii of the ellipse (`MetricDisk`), so Jupiter's polar limb, 6.5 % inside its equatorial one, is limb and not sky.
  - **Fidelity** per a trous band inside 0.9 radii: the transfer (the least-squares gain of the stack's band on the truth's) and the error left (the difference's RMS over the truth band's).
  - **The halves' agreement** per band: two stacks by the same method from every other frame (`PlanetaryFrameSubset.Half`), their correlation, the power both hold, and the noise.
  - **Ringing:** the limb profile's undershoot below the sky just outside it, and the profile's RMS against the truth's over 0.8 to 1.2 radii. The undershoot is counted in the disk's brightness. Counted in the sky's noise, as this section first had it, one sharpening read 840 to 5,700 sky sigmas as the frames stacked went from 60 to 3,000, because the sky's noise fell while the ring stayed.
  - **Fabrication:** the power past the cutoff, where the grid samples it. It does not at 2022-09-03's prime focus, whose cutoff of 1.1 cycles a pixel lies past Nyquist.
- **The validation**, on 2022-09-03's calibrated twin (R2, the first 3,000 frames): 18 candidates, keeping 2, 5, 10, 20, 50 and 100 % of the frames, each with no sharpening, `PlanetaryDefault` and `Combo`, stacked with alignment points, each with its two halves.

  | Preset | Fidelity error, bands 1 to 5 (keep 5 %) | Transfer, band 3 | Limb undershoot | Limb profile error |
  |---|---|---|---|---|
  | None | 0.80, 0.54, 0.27, 0.11, 0.03 | 0.78 | 0 | 0.037 |
  | `PlanetaryDefault` | 0.93, 0.71, 0.64, 0.52, 0.20 | 1.52 | 0.21 of the disk | 0.143 |
  | `Combo` | 0.92, 0.65, 0.40, 0.31, 0.12 | 1.30 | 0.15 of the disk | 0.104 |

  | Truth-free metric against its truth-based one | Spearman over the 18 |
  |---|---|
  | The limb's undershoot against the limb profile's error | **+0.95** |
  | The halves' correlation against the fidelity error, bands 1 to 5 | -0.65, -0.40, +0.21, +0.32, +0.42 |

- **The limb's undershoot passes** the pre-registration, and may judge ringing on a real capture.
- **The halves' agreement fails it**, and no conclusion on a real capture rests on it (the kill line).
  - Its correlation measures noise and nothing else. It rises with the frames stacked (0.60 to 0.98 in band 1) and is blind to a per-band gain, which scales both halves alike. What separates the candidates here is the sharpening, which it cannot see.
  - A truth-free fidelity needs the blur the pipeline left. With R7's measured PSF, the truth's power in a band follows from the power both halves hold, and the error from the noise between them. The halves' agreement is revisited there.
- **Found for R4 and R8:**
  - **R4:** frame selection barely moves the fidelity on this twin. From 2 % of the frames to all of them, band 1's error goes from 0.806 to 0.813 and band 4's transfer from 0.930 to 0.928, because its blur is mostly static (R2: a still layer at the telescope and a wide scatter).
  - **R8:** both presets over-sharpen this capture. `PlanetaryDefault` returns 1.5 times the truth in band 3, leaves more than twice the error of no sharpening there, and rings a fifth of the disk's brightness below the sky; `Combo` does less of each. R8 derives the gains from the measured blur and noise instead.

### R3 a master's own numbers, out of Python

**Issue:** #1367. The keep study (#1349) and the aperture target (#1366) measured with Python where our own code should have. Each of those measures is now a verb on the routines the stack and the sharpening use:

- **`planetary compare` with one master is that master's report**, and `--json` writes it (`PlanetaryPictureReport`). Each channel gets:
  - its limb (centre, radius, north);
  - the sky's noise in each a trous band past 2.5 radii and the grain (`PlanetaryPicture.SkyBandNoise`, `Grain`);
  - with a telescope, the limb's edge over the pupil's own transfer at 0.1, 0.2 and 0.3 cycles a pixel (`PlanetaryFinestBand.MasterEdge`) and the pupil's cutoff;
  - the sky level and disk scale that turn its disk units back into the file's.
- **The sky's bands are read with its plane taken out first.** The transform mirrors the frame at its edges, which folds a gradient into a kink that the coarse bands read as noise. On a 256 px frame a gradient of 0.01 read band 4 a tenth high, and the sky past 2.5 radii lies mostly near the edges.
  - Read so, white noise gives Starck's 0.889, 0.200, 0.086 and 0.041 to within 2 % on a 512 px frame (`PlanetaryPictureTests`).
  - On the 2026-10-07 Saturn's deep and pair masters, band 1 reads `skynoise.py`'s figure to within 0.1 % on all six channels.
- **The grain is over the globe's level above the sky.** The keep study divided by the raw level, pedestal included, so these figures are 11 to 21 % higher on those masters (their sky sits at 0.065). The ratio between two masters is the same either way (1.107 against 1.106), so the keep study's trade-offs stand.
- **The edge reads a diffracted render within 0.05 of one to 0.3 cycles a pixel, and a known seeing within 0.02 to 0.2.**
  - Its reference first took no detector's pixel and read the render 5 to 10 % short at 0.3; #1468 mended that (R8 follow-up 3's results).
  - A small disk's stack is mostly noise at 0.3 (0.121 against a seeing's 0.166 on a 40 px disk), so a stack's 0.3 is printed, not concluded from.
  - On the composed Saturn masters it reproduces #1352's seam-inflated edge (0.38 at 0.3 on the deep master).
- **`planetary pupil`** prints a telescope's diffraction transfer at fractions of its cutoff and the gain that undoes it under each Wiener floor (`PlanetaryFinishing.PupilTransfer`). For a clear 254 mm, 23 % obstructed pupil it gives #1366's table within 0.003: 0.839, 0.614, 0.426, 0.361, 0.299, 0.199 and 0.110 at 0.1 to 0.8 of the cutoff.
- **The survey's manifest (version 4) carries each capture's exposure and gain** (`CaptureRecord.ExposureMs`, `Gain`, `PlanetaryCorpus.ExposureAndGain`) beside the frame rate its timestamps already gave.
  - They are read off the 39 settings files the corpus holds: SharpCap's `Exposure` and `Gain`, or `Analogue Gain` for a Player One camera; FireCapture's `Shutter` and `Gain`.
  - An exposure without its unit is not read.

## R4 Which frames to keep

**Issue:** #1052 (feeds #817).

- **First principles:** a frame is worth stacking, in a region, by how much true detail it carries above its noise in the bands that matter. On a synthetic capture that is known exactly: each frame's local transfer against T1, per alignment point and band.
- **Measured:**
  - Every candidate estimator ranked against the true per-frame, per-point quality on the synthetic captures: `LaplacianEnergyEstimator`, `GradientEnergyEstimator`, the planned FFT high-band estimator, local correlation with the reference stack, and each of them noise-debiased.
  - The debiasing uses noise measured above the cutoff where the capture samples it, else from frame differences.
  - The keep fraction then comes from the measured trade between the stack's noise (falling with more frames) and its transfer (falling with worse frames), per band, at matched noise.
- **Pre-registered:**
  - On 8-bit captures a noise-debiased high-band estimator ranks frames closer to true quality than the Laplacian (a Spearman gap of at least 0.1).
  - The measured optimal keep fraction lands inside the parameter study's flat 5 to 25 % region.
  - Kill line: if the gap is not there, the Laplacian stays and the plan says so.

### R4 results

**Adopting it:** #1072, waiting on open question 4. **Measured per frame** (2026-09-30): the Laplacian ranks an 8-bit capture's frames barely better than chance, the mid bands rank them well, and a good ranking reaches the stack. The per-point half waits on a twin whose blur varies over the disk (below). Nothing is adopted on the twin until open question 4 is answered.

- **The tool** (`tianwen planetary grade`):
  - **Every frame is scored by each estimator** on the disk's box, as `FrameGrader` does:
    - the Laplacian and the gradient;
    - `FftHighBandEstimator` in four bands matched to the a trous bands 1 to 4 (fft1 0.25 to 0.5 cycles a pixel, down to fft4 0.03 to 0.06), each raw and debiased by the noise read off the frequency plane's corners;
    - the **reference gain**: the frame's least-squares gain in each a trous band on the stack of every frame.
  - **With a truth, every frame is also scored by its true transfer** in each band, and by the Strehl `planetary degrade` recorded. The frame is registered onto the truth by `CorrelationRegistrar`: a cross-correlation that is not whitened, its peak climbed by Newton's method, 0.002 px on a test disk.
  - **A transfer is a least-squares gain, so the frame's noise does not bias it.** That is what makes it a per-frame truth on an 8-bit frame, and the reference gain its truth-free twin.
  - **Each selection is then stacked at the same frame counts.** Registered onto the truth by the correlation, only the selection differs; stacked by the stacker's own aligner, the pipeline's loss shows too.
- **Ranking the twin's 3,000 frames**, Spearman against the true transfer, and each score against itself one frame on. In brackets, the range over its three 1,000-frame segments:

  | Estimator | Transfer, band 1 | Transfer, band 2 | Transfer, band 3 | Strehl | Lag 1 |
  |---|---|---|---|---|---|
  | Laplacian | +0.21 (0.16 to 0.25) | +0.19 (0.15 to 0.22) | +0.16 (0.10 to 0.20) | +0.18 | +0.01 |
  | fft1, debiased | +0.08 | +0.07 | +0.06 | +0.08 | 0.00 |
  | Gradient | +0.83 (0.81 to 0.85) | +0.87 (0.86 to 0.88) | +0.86 (0.83 to 0.87) | +0.80 | +0.31 |
  | fft3, raw or debiased | +0.78 | +0.89 (0.88 to 0.89) | +0.89 (0.88 to 0.90) | +0.66 | +0.27 |
  | Reference gain, band 2 | +0.90 | +0.99 | +0.94 | +0.75 | +0.31 |
  | The true transfer, band 2 | +0.92 | 1 | +0.92 | +0.78 | +0.30 |

- **The real capture, with no truth** (2022-09-03 Red, the same first 3,000 frames), each estimator against the reference gain:

  | Estimator | Ref. gain, band 1 | Ref. gain, band 2 | Ref. gain, band 3 | Lag 1 | Lag 10 |
  |---|---|---|---|---|---|
  | Laplacian | +0.12 | +0.11 | +0.09 | +0.08 | +0.01 |
  | Gradient | +0.71 | +0.86 | +0.91 | +0.91 | +0.42 |
  | fft3, debiased | +0.77 | +0.92 | +0.85 | +0.89 | +0.27 |
  | Reference gain, band 2 | +0.88 | 1 | +0.92 | +0.94 | +0.35 |

- **What ranks and what does not:**
  - **The Laplacian ranks the frames barely better than chance**, on the twin and on the real capture alike, and its score is white from one frame to the next where every measure of the seeing is coherent. At 8 bits a frame's finest scale is its noise, and so is a score read there: fft1, the finest FFT band, behaves the same.
  - **The mid bands rank.** The gradient (Sobel is a smoothed derivative) and fft3 (0.06 to 0.12 cycles a pixel) reach +0.87 to +0.89 against the true transfer in bands 2 and 3. The reference gain ranks best, +0.99 in its own band, and needs no truth: it is the true transfer read against the stack instead.
  - **Debiasing changes nothing here.** Raw and debiased FFT bands rank alike (fft3 +0.89 both), because the twin's brightness and noise are steady and the corners take the same from every frame. It can matter only where a frame's noise changes against its brightness: transparency, a gain change.
  - **The real capture agrees, with no truth at all.** The gradient, fft3 and the reference gain rank its frames alike (0.85 to 0.92 in band 2), and each is coherent over about ten frames (lag 1 0.89 to 0.94), as the seeing is at 250 frames a second. The Laplacian agrees with none of them (at most +0.12), and its lag 1 is 0.08.
- **The stacks**, registered onto the truth so only the selection differs. The fidelity error by band, at the keep that minimises it among 2, 5, 10, 20, 50 and 100 %:

  | Selection | Band 1 | Band 2 | Band 3 | Best keep, band 1 |
  |---|---|---|---|---|
  | Every frame (3,000) | 0.746 | 0.512 | 0.251 | |
  | Every n-th frame, any count (no selection) | 0.746 | 0.506 | 0.249 | 100 % |
  | Laplacian | 0.723 | 0.496 | 0.246 | 20 % |
  | Gradient | 0.649 | 0.433 | 0.225 | 5 % |
  | fft3, debiased | 0.660 | 0.435 | 0.224 | 5 % |
  | Reference gain, band 2 | 0.645 | 0.422 | 0.223 | 5 % |
  | The true transfer, band 2 (the oracle) | 0.640 | 0.420 | 0.224 | 5 % |

  - **A good selection reaches the stack.** At 5 %, band 1's transfer rises over no selection by +0.118 ± 0.012 with the gradient and +0.120 ± 0.013 with the reference gain (the three segments' spread), about 40 % of its value; band 2's by +0.064 ± 0.005 and +0.073 ± 0.008. The Laplacian's rises by +0.028 ± 0.011 and +0.014 ± 0.009.
  - **This is why R3 found that selection barely moves the fidelity**: its selections were the Laplacian's. What R3 read as a static blur was mostly a selector near chance.
  - **The stacker's own aligner costs as much again.** Every frame stacked by it leaves band 1's error at 0.805 against 0.746 registered onto the truth (band 2: 0.549 against 0.512). That is R5's.
  - **The optimal keep differs by band**, measured from 0.33 % to 100 % (10 to 3,000 frames) with the reference gain's selection:
    - band 1, the finest and the one the noise limits, is best from 5 to 10 % (150 to 300 frames), a flat bottom (0.645, 0.648), rising to 0.700 at 1 % and 0.692 at 50 %;
    - band 2 is flat from the best 10 frames to the best 60 (0.419 to 0.422) and rises slowly beyond (0.430 at 5 %, 0.451 at 20 %);
    - bands 3 and 4 are best from the fewest frames and move by less than 0.01 anywhere below 20 %.
  - **So one keep is a compromise.** At 5 % band 1 is at its best and band 2 gives up 0.011 of error. A stack whose coarse bands came from fewer frames than its finest would take each band's best: for R8, which sets the gains per band (#1055).
  - **A keep is a count of frames, not a fraction.** The noise that sets band 1's optimum falls with the frames stacked, so a longer capture keeps a smaller fraction.
- **The pre-registered claims:**
  - **A noise-debiased high-band estimator ranks the frames closer to their true quality than the Laplacian, by at least 0.1: it does, by 0.7** (fft3-debiased +0.89 against +0.19 in band 2, every segment above +0.88 against every one below +0.23). The debiasing is not why; the band is.
  - **The optimal keep lands inside 5 to 25 %: for the band that decides it, at its lower edge.** Band 1's is 5 to 10 %; the coarser bands' lie below 1 % but hardly depend on it. The twin's frames also differ less than the real capture's (below), which moves the real optimum toward fewer frames, not more.
  - **The kill line does not fire**, so the Laplacian does not stay by default. Which estimator replaces it, and at what keep, is chosen on the twin, so it waits on open question 4 (#1072); the real capture's agreement above is the evidence that does not.
- **Found for R2:** the twin was calibrated on the quality's spread and its lag 1 as the Laplacian read them, and both runs now show that reading to be noise (0.082 real, 0.013 synthetic). Read by the reference gain instead, the twin matches the real capture on neither:
  - **The real frames differ more.** Band 2's reference gain, p5 to p95 over its median, spans 0.87 to 1.10 on the real capture and 0.91 to 1.06 on the twin. The twin therefore understates what selection can gain on the real capture, not overstates it.
  - **The real quality is coherent for about ten frames** (lag 1 0.94, lag 10 0.35), the twin's for one or two (lag 1 0.31). Its free air, at 22 m/s, turns the quality over far faster than the sky did. A ranking of single frames does not care; anything that follows the seeing from frame to frame does.
  - Both are tracked with the per-point twin (#1071).

#### R4 per-point quality needs a twin whose blur varies over the disk

**Issue:** #1071. **Parked 2026-10-02**: the layered twin and the per-point tools are built, the calibration part way (below).

`PlanetaryDegrade` applies one PSF to a whole frame, and the calibrated twin has no warp. On it, a point's quality is its frame's up to noise, and no per-point estimator can be ranked. The alignment-point stack weights each pixel by `FrameSharpnessMap`, a smoothed Sobel energy (the family that ranks frames well), and each frame by the Laplacian's score (which does not). Measuring the per-point half needs:
- the free air at an altitude, so points a few arcseconds apart look through different parts of it, calibrated against the real capture's warp (R2: 0.787 px RMS a point, its correlation length at most 9 px);
- the quality's spread over the frames and its coherence from one to the next matched to the real capture's, both read by the reference gain.

**How it is built and measured, set down 2026-10-02 before anything is built:**
- **Part 1, the layer (`planetary degrade --high-r0 --high-altitude --high-wind --high-outer-scale`).** A third screen, the free air at an
  altitude h, beside the free air at the pupil and the still layer at the telescope, which stay as they are (every point of the disk
  sees them alike). A point of the disk at angle theta from the disk's centre looks through it shifted by h theta, so its PSF differs
  from its neighbour's once h times their separation nears the aperture.
  - **The PSF at a grid of field points** (`--field-grid`, 6 px by default, so every other point is a 12 px alignment point) over
    the disk and the PSF's reach, each integrated over the exposure as today's is, through the high screen at its own footprint and the
    two common screens.
  - **Each point's PSF split in two:** its tilt, which is the warp (interpolated smoothly between the points and applied as the warp is
    today, a lossless screen keeping the radiance), and its tilt-removed blur, whose images are blended by the points' tent weights
    (the interpolated-PSF model of Nagy and O'Leary 1998). Blending PSFs that carry their tilts would put two peaks where one moved.
  - **Recorded beside the capture** (`<capture>.field`): every frame's tilt at each field point and the point's true quality in
    each band (below), the per-point truth. A grid of PSFs a frame would be some 90 MB, so what part 3 reads is computed as the frame
    is made.
  - With no high layer the frames are made exactly as today, sample for sample (a test pins it); `--warp-rms` and the layer are
    exclusive, the layer's tilts being the warp.
  - Tested: two points' tilts decorrelate with their separation as the footprints' overlap says (a point's own tilt at zero
    separation, near none once h times the separation passes the aperture); and a frame's tilt-removed blur varies over the disk only
    with the layer on.
- **Part 2, the calibration**, on 2022-09-03 Red's first 3,000 frames, from the calibrated twin with its free air split between the
  pupil and the altitude, every statistic read against its spread over three seeds:
  - the disk's motion by the limb (real 0.582 px), as today;
  - the warp read plain (R5 part 1's statistic): its RMS a axis (real 0.372), lag 1 (0.173) and correlation at 9 px (+0.01);
  - the reference gain's spread in band 2, p5 to p95 over its median (real 0.87 to 1.10), and its lag 1 (0.94) and lag 10 (0.35);
  - and the rest of R2's table as the calibrated twin matches it (the limb's widths, the noise, the flux, the halo).
- **Part 3, the per-point measurement (`planetary grade --points`):**
  - **A point's true quality** in an a trous band is its tilt-removed PSF's transfer over the diffraction limit's, weighted over the
    band's frequencies by the truth's power in a 16 px patch about the point: the least-squares gain a noise-free frame's patch would
    have against the truth's there, which is how R4 defined a frame's.
  - **The points** are the twin's own field points every 12 px (the stacker's alignment-point spacing) whose 16 px patch lies wholly
    on the disk, so the truth is read where it was computed and never interpolated.
  - **Each estimator ranked against it**, Spearman over the frames at each point, the median over points: `FrameSharpnessMap`'s
    smoothed Sobel energy at the point (what the alignment-point stack weights by today), the gradient on the patch, fft3 on the
    patch, the reference gain on the patch (against the stack of every frame), and the frame's own whole-disk gradient (the per-frame
    selection R4 measured) as the baseline.
  - **Then stacked:** each point's best frames by the patch's reference gain against the whole frames' best by the gradient, at the
    keeps 5, 20 and 50 %, registered onto the truth, scored by band.
- **Pre-registered:**
  - **The share of a point's band 2 true quality that is its own** is at least 20 % on the calibrated layered twin: with each point's
    mean over the frames taken out (its patch's own contrast), the variance left once each frame's mean over the points is taken out
    too, over the variance before it, over all frames and points. Kill line: under it, a point's quality is its frame's on this capture's seeing, the stacker weights per
    frame, and per-point weighting is noise.
  - The reference gain on a patch ranks a point's frames at least 0.1 above the frame's whole-disk gradient (median Spearman).
  - `FrameSharpnessMap` ranks within 0.05 of the gradient on the patch (both smoothed Sobel energy).

##### R4 per-point: where it stands (2026-10-02, parked)

**Parked** on 2026-10-02 for the enhanced pipeline (the user's goal that day): parts 1 and 3's tools are built, part 2's calibration is
part way, and the claims are not yet read. Until they are, the alignment-point stack's per-point weighting is not a default.

- **Part 1, the layer, done** (`planetary degrade --high-r0 --high-altitude --high-wind --high-outer-scale --field-grid`,
  `PlanetaryDegrade.Layered`, `SyntheticFieldFile`):
  - Without the layer every frame is made as before, byte for byte (a 64-frame twin with every feature on, before and after).
  - At no altitude the layered path makes the one-PSF frames up to one ADU (`ALayerEveryPointSeesAlikeMakesTheOnePsfFrames`).
  - Two points' tilts correlate as von Karman theory says for their footprints' separation: 0.754, -0.293 and -0.082 at 6.25, 25 and
    50 cm on a 1 m outer scale, against 0.775, -0.276 and -0.151 (`APointsTiltDecorrelatesFromAnothersAsTheirFootprintsPart`).
  - A 3,000-frame twin takes about an hour (773 lit points a frame, 10 ms for each PSF and 8 for its blur): built where the pupil
    transmits, its rows only transformed, each lit point's object patch transformed once a render.
- **Part 3's tools, done** (`planetary grade --points`, `PlanetaryPointQuality`, tested), and run only on a 64-frame smoke twin, which
  measures nothing.
- **Part 2, the calibration so far** (2022-09-03 Red's first 3,000 frames; one seed each, against the real capture):

  | Twin | Pupil wind | Still layer renews | High layer | Band 2 reference gain, p5 to p95 over its median; lag 1, 2, 10 | Warp RMS, lag 1 | Disk's motion by the limb |
  |---|---|---|---|---|---|---|
  | real | | | | 0.868 to 1.103; 0.944, 0.852, 0.346 | 0.399, 0.151 | 0.583 px |
  | one PSF | 3 m/s | never | none | 0.899 to 1.065; 0.888, 0.752, 0.097 | | 0.484 |
  | one PSF | 6 m/s | never | none | 0.898 to 1.072; 0.781, 0.502, 0.087 | | 0.517 |
  | one PSF | 3 m/s | 150 ms | none | 0.882 to 1.113; 0.903, 0.802, 0.322 | | 0.523 |
  | one PSF | 3 m/s | 400 ms | none | 0.879 to 1.103; 0.924, 0.839, 0.455 | | 0.507 |
  | layered A | 2 m/s | 200 ms | 13 cm at 10 km, 15 m/s | 0.901 to 1.094; 0.916, 0.838, 0.363 | 0.428, 0.069 | 0.519 |
  | layered B | 2 m/s | 200 ms | 10 cm at 10 km, 10 m/s | 0.906 to 1.086; 0.912, 0.831, 0.353 | 0.434, 0.107 | 0.521 |

  - **No wind gives the real quality's coherence; the still layer renewing in place does** (`--local-renew-ms`, about 200 ms). Frozen
    flow at the pupil leaves band 2's lag 10 near 0.09 at 3 or 6 m/s against the real 0.35, and widens the coarse bands' spread too
    little; renewing the layer at the telescope over 150 to 400 ms brackets both, with the frame-to-frame flux unchanged.
  - **The high layer's warp turns over faster than the real one** at 10 to 15 m/s (lag 1 0.07 to 0.11 against 0.151), at about the
    real RMS (0.43 against 0.40); the disk moves 11 % too little in every trial.
  - Both layered twins match the limb's widths within 1.5 %, and the halo and sky terms as R2's twin did (the sky's finest bands and the
    outer halo stay R2's open items).
  - Two more trials were running when it was parked (the high layer 12 cm at 6 and 4 m/s, the pupil's outer scale 8 m); their logs are
    `layered/cal/trialC.log` and `trialD.log` in the planetary scratch. Then three seeds of the closest, and part 3 on it.

##### R4 per-point keep, Strata's Warp+ (#1350)

**Issue:** #1350. **Built 2026-10-08 as an option** (`PlanetaryStackOptions.PointKeep`, `planetary stack --point-keep K`,
`PlanetaryPointKeep`): the candidates are the frames the global keep selects; each alignment point scores every candidate by its 32 px
patch's reference gain in a trous band 2 against the stacked reference (`PlanetaryPointQuality.BandGain`, read through the frame's own
mesh), and keeps its best K of them; a frame is folded with a weight a pixel that is the share of the nearby points (a tent reaching one
point spacing, so between neighbours only) that kept it, and every candidate counts where no point reaches. Two passes over the candidates: score, then fold.
`--keep 1 --point-keep K` is Warp+. With every candidate kept it stacks as the plain keep does (`PlanetaryPointKeepTests`).

- **Rule 1, on the layered twin (trial C, 3,000 frames, as stacked against the truth): fails.** At a matched number of frames a point,
  band errors 1 to 4 summed:

  | K | frame keep (`--keep K`) | point keep (`--keep 1 --point-keep K`) | point over frame | time, frame / point |
  |---|---|---|---|---|
  | 0.05 | 0.749, 0.494, 0.241, 0.096 (1.581) | 0.773, 0.521, 0.247, 0.096 (1.637) | +3.5 % | 39 / 124 s |
  | 0.10 | 0.753, 0.507, 0.247, 0.099 (1.606) | 0.780, 0.532, 0.253, 0.099 (1.664) | +3.6 % | 52 / 349 s |
  | 0.25 | 0.777, 0.531, 0.258, 0.103 (1.670) | 0.795, 0.549, 0.263, 0.103 (1.709) | +2.3 % | 144 / 315 s |

  Worse at every K, in bands 1 to 3, at 2.2 to 6.7 times the time. It is part 3's finding seen through the stacker's own registration: a
  point's quality is partly its own (27.4 %), but the best local score on an 8-bit patch ranks a point's frames worse than the frame's
  whole-disk gradient (+0.46 against +0.73), so each point keeps frames the frame's ranking would have left out.
- **Why it failed where Strata's worked, measured** (the owner's question; `planetary grade --points` on trial C with the true registration,
  extended with a Lanczos-3 cut, the phase test, a pooled score and two oracles; hypotheses set on #1350 before measuring). Band errors 1 to
  4 summed:

  | keep | point, bilinear gain | point, Lanczos-3 gain | point, pooled ranks | point, ORACLE | frame, gradient | frame, ORACLE |
  |---|---|---|---|---|---|---|
  | 5 % | 1.634 | 1.629 | **1.609** | 1.629 | 1.634 | 1.613 |
  | 10 % | 1.668 | 1.664 | **1.649** | 1.663 | 1.663 | 1.646 |
  | 20 % | 1.712 | 1.709 | **1.698** | 1.710 | 1.714 | 1.698 |
  | 50 % | 1.790 | 1.788 | **1.782** | 1.791 | 1.794 | 1.785 |

  - **The regime, mostly:** the per-point ORACLE (each point keeping its best by its true quality) loses to the frame oracle at every keep.
    Strata measured one lunar capture, 3856 x 2180 with 2,816 points, a field many isoplanatic patches wide, where a frame-wide ranking is a
    poor proxy for local seeing; a planet's disk sits inside one or two.
  - **Our blend, half of the stacker's loss:** the tents reached the mesh's 48 px with points 24 px apart, a vote of about a dozen points'
    sets. Reaching one spacing, rule 1's point keep loses 1.6, 1.9 and 1.2 % (was 3.5, 3.6 and 2.3) at K 0.05, 0.10 and 0.25.
  - **Not the cut's sub-pixel phase** (the score against bilinear's transfer at the frame's offset: median Spearman +0.024; Lanczos-3 ranks
    +0.007 better), **nor the measure** (rule 1's point keep reads 0.79 to 0.91 of the frame keep's Laplacian contrast in 16 px tiles,
    Strata's measure).
  - **A pooled score pays a little** (the frame's gradient rank plus the point's local rank, equal weights): the best non-oracle arm at every
    keep, 0.7 to 1.5 % under the frame keep, short of the 1 % at two keeps pre-registered.
- **Rule 2, on the owner's 2026-10-07 Saturn session against set 10** (`planetary judge`), read at #1349's 10 % keep from the best quarter
  (`--keep 0.25 --point-keep 0.4`), on the tents reaching one spacing: on #1350.
- **The owner closed #1350 on this (2026-10-11):** the point keep stays an option.

#### R4 keeps are scored after restoration

**Issue:** #1083 (the literature: `docs/architecture/planetary-literature.md`, theme A). **Done 2026-10-02**: once sharpened, the best
keep is about half the frames on every twin, where the raw stack's is 5 to 10 %; per-frequency selection and Fourier burst accumulation earn
nothing to adopt (results below; the keep is #1072's).

R4's keeps minimise the error of a raw stack, and a raw stack's band 1 error is mostly the blur R8 is there to remove. Decomposed from R4's own numbers (theme A section 1.4, derived), band 1's error^2 at a 5 % keep is about 0.34 transfer deficit, 0.06 a residual that does not average down, and 0.015 frame noise. So the keep is chosen where it is used:
- R4's selections, per-band matched weights (each frame by its transfer) and a Fourier burst accumulation exponent sweep (Delbracio and Sapiro 2015), each scored after an oracle per-frequency Wiener, then after R8's gains;
- the oracle ceiling of per-frequency selection (Garrel, Guyon and Baudoz 2012; Mackay 2013) from the twin's noise-free frames, warp on and off, before anything is built.
- **Pre-registered:** band 1's best keep moves from 5 to 10 % to half the frames or more; the ceiling of per-frequency selection is under 15 % in band 1's transfer on this twin, whose frames vary little (D/r0 about 3), where the literature's large gains came from D/r0 of 7 to 30.
- **How it is measured, set down 2026-10-02 before anything was built** (`tianwen planetary keeps`, on R8 part 1's `MultiFrameBound`):
  - **The twins:** the calibrated one and the one without its still layer (R8 part 1's, each with every frame's PSF), and the warped one
    (0.65 px over 10 px) made again with its PSFs, for "warp on". The first 3,000 frames, a 256 px window.
  - **The keeps:** 1, 2, 5, 10, 20, 50 and 100 % of the frames, ranked by the gradient as the stacker ranks them. Each is summed at the
    frames' true shifts and scored twice: as it is, and restored by the oracle Wiener with its own exact transfer (R8 part 1's 5a). Then
    `planetary gains --keep` at the same keeps scores the stacker's own stack after R8's derived gains through the true kernel.
  - **Matched weights:** every frame weighted per frequency by the magnitude of its true transfer, and restored the same way.
  - **Fourier burst accumulation:** every frame weighted per frequency by the magnitude of its own spectrum to the power p, p = 0, 1, 2,
    4, 8 and 11 (Delbracio and Sapiro 2015; p = 0 is a plain average), the weights normalised per frequency, restored by the oracle
    Wiener with the weighted sum's own transfer.
  - **The ceiling of per-frequency selection:** in band 1's frequencies (0.25 to 0.5 cycles a pixel), the mean magnitude of the true
    transfer of the best 5 % of frames chosen afresh at each frequency, over that of the best 5 % by the gradient. Noise-free by
    construction: it reads the transfers, never a frame.
  - **Read against the claims:** band 1's error at each keep, raw and restored, its best keep; and the ceiling's excess over one.

##### R4 keeps after restoration: results (2026-10-02)

**Measured** with `tianwen planetary keeps` on the three twins (3,000 frames each, every frame's PSF known), and `planetary gains --keep`
at the same keeps on the stacker's own stack. A second run of `planetary keeps` reproduced every row.

- **Band 1's error at each keep, the frames summed at their true shifts** (ranked by the gradient), raw, then restored by the oracle
  Wiener with the sum's own transfer:

  | Twin | | 1 % | 2 % | 5 % | 10 % | 20 % | 50 % | 100 % |
  |---|---|---|---|---|---|---|---|---|
  | calibrated | raw | 0.699 | 0.668 | **0.655** | 0.659 | 0.672 | 0.702 | 0.752 |
  | | restored | 0.500 | 0.439 | 0.362 | 0.307 | 0.261 | 0.217 | **0.206** |
  | without its still layer | raw | 0.400 | 0.324 | 0.284 | **0.274** | 0.282 | 0.313 | 0.384 |
  | | restored | 0.331 | 0.272 | 0.211 | 0.178 | 0.152 | 0.132 | **0.127** |
  | warped | raw | 0.833 | 0.794 | 0.783 | **0.779** | 0.782 | 0.797 | 0.823 |
  | | restored | 0.672 | 0.617 | 0.567 | 0.529 | 0.504 | 0.480 | **0.473** |

- **The stacker's own stack** (`planetary gains --keep`), band 1's error and in brackets the four bands' sum: as stacked, after R8's gains
  through the true kernel, and after them through the limb's edge (follow-up 3's kernel, the one a real capture can measure):

  | Twin | | 1 % | 2 % | 5 % | 10 % | 20 % | 50 % | 100 % |
  |---|---|---|---|---|---|---|---|---|
  | calibrated | stack | 0.683 (1.430) | 0.658 (1.412) | **0.651** (1.415) | 0.657 (1.432) | 0.670 (1.460) | 0.699 (1.515) | 0.748 (1.613) |
  | | true kernel | 0.634 (0.843) | 0.583 (0.760) | 0.499 (0.649) | 0.436 (0.578) | 0.398 (0.533) | **0.386** (0.528) | 0.445 (0.600) |
  | | the edge | 0.710 (1.029) | 0.691 (0.989) | 0.627 (0.916) | 0.564 (0.853) | 0.510 (0.791) | **0.387** (0.601) | 0.485 (0.762) |
  | without its still layer | stack | 0.384 (0.599) | 0.322 (0.533) | 0.293 (0.511) | **0.288** (0.512) | 0.296 (0.530) | 0.325 (0.581) | 0.388 (0.686) |
  | | true kernel | 0.369 (0.462) | 0.299 (0.370) | 0.235 (0.289) | 0.205 (0.250) | 0.185 (0.225) | 0.171 (0.208) | **0.167** (0.204) |
  | | the edge | 0.385 (0.528) | 0.315 (0.447) | 0.252 (0.377) | 0.224 (0.347) | 0.203 (0.323) | 0.188 (0.306) | **0.178** (0.301) |
  | warped | stack | 0.816 (1.650) | 0.785 (1.614) | 0.776 (1.616) | **0.773** (1.622) | 0.778 (1.636) | 0.791 (1.668) | 0.817 (1.736) |
  | | true kernel | 1.038 (1.405) | 1.034 (1.323) | 0.919 (1.160) | 0.770 (0.981) | 0.661 (0.864) | **0.558** (0.757) | 0.559 (0.782) |
  | | the edge | 0.940 (1.382) | 0.931 (1.321) | 0.828 (1.179) | 0.711 (1.042) | 0.593 (0.906) | **0.481** (0.720) | 0.495 (0.751) |

- **Weighting every frame per frequency instead of keeping some**, each restored by the oracle Wiener with its own transfer, band 1's
  error and the sum:

  | Twin | Every frame, plain | Matched weights | FBA p = 1 | p = 2 | p = 4 | p = 8 | p = 11 |
  |---|---|---|---|---|---|---|---|
  | calibrated | 0.206 (0.234) | **0.191** (0.219) | 0.381 (0.526) | 0.630 (0.892) | 1.000 (1.455) | 1.097 (1.776) | 0.944 (1.663) |
  | without its still layer | 0.127 (0.143) | **0.125** (0.141) | 0.291 (0.362) | 0.508 (0.635) | 0.865 (1.086) | 1.107 (1.462) | 1.029 (1.442) |
  | warped | 0.473 (0.656) | 0.466 (0.649) | **0.400** (0.524) | 0.433 (0.659) | 0.640 (1.112) | 0.879 (1.722) | 0.859 (1.850) |

  FBA's p = 0 is the plain average and reads as it, row for row.
- **The ceiling of per-frequency selection** in band 1, the best 150 frames at each frequency: over the 150 the gradient kept, as
  pre-registered, 1.220, 1.091 and 1.311 on the calibrated twin, the one without its still layer and the warped one. **Post hoc, not
  pre-registered:** over the 150 whole frames whose true band 1 transfer is highest, 1.132, 1.045 and 1.132.
- **The claims, as pre-registered:**
  - **Band 1's best keep moves from 5 to 10 % to half the frames or more: it holds on every twin and every reading.** Restored by the
    oracle, every frame helps (100 % everywhere); on the stacker's own stack after R8's gains, the best keep is half the frames (calibrated,
    warped, where 100 % ties) or all of them (without its still layer), through the true kernel and through the edge alike. Unrestored,
    the best stays at R4's 5 to 10 %.
  - **The ceiling of per-frequency selection is under 15 %: it holds only on the twin without its still layer** (9.1 %), and fails on
    the calibrated twin (22.0 %) and the warped one (31.1 %).
- **What the numbers say:**
  - **The keep belongs to the sharpening.** A raw stack keeps few frames because its band 1 is mostly blur, and each frame added
    blurs it more; restoration divides the blur out, and then every frame lowers the noise it has to lift. Through the edge, the kernel
    a real capture can measure, half the frames leave a third less error than 5 % on every twin (sums 0.601 against 0.916, 0.306 against
    0.377, 0.720 against 1.179).
  - **The stacker's own stack is best at half the frames where the true-shift sum improves to the last**: the worst half costs the
    stacker something the true shifts do not, which this does not separate (its registration of the worst frames is R5's).
  - **The ceiling is mostly the gradient's ranking.** Over the truly sharpest whole frames, choosing afresh at each frequency gains
    4.5 to 13.2 %; the rest of the pre-registered excess is frames the gradient ranked wrong, twice as many on the warped twin.
  - **And a ceiling of transfer is not a gain in a restored stack.** Matched weights, which read each frame's true transfer at every
    frequency, leave 1 to 7 % less band 1 error than every frame summed plainly, because the restoration already takes every frame.
  - **Fourier burst accumulation over-restores where the transfer is exact.** Its weights read each frame's own spectrum, noise
    included, so the weighted sum holds more than the weights' average of the frames' transfers says, and a Wiener built on that
    average lifts band 1 past the truth (1.22 and 1.18 at p = 1) and doubles its error. On the warped twin the PSFs leave the warp out,
    the plain restoration stops at 0.62 of band 1, and the same overshoot fills part of it: p = 1 is that twin's best row (interpretation:
    a missing blur compensated, not a selection that gains).
- **What it leaves:** the keep for a sharpened stack is about half the frames, and setting it is #1072's, which still waits on open
  question 4 (the keep is measured on the twins). Per-frequency selection and FBA earn nothing to adopt. #1083 closes with this.

## R5 Alignment points and the dewarp

**Issue:** #1053 (feeds #817).

- **First principles:**
  - The warp field has a spatial correlation length set by the seeing (the isoplanatic angle, typically a few arcseconds). Alignment points spaced wider than half of it cannot follow the field.
  - A patch needs enough texture for its correlation to peak cleanly; the features' contrast over noise decides that.
  - Both are measured per capture, never set as a constant 24 px spacing and 32 px patch.
- **The user's centroid idea,** stated to be tested: a feature's true position is the median of its positions over many frames, since the seeing's tip and tilt average out.
  - Warping every frame so its features land on those medians removes the distortion of any single reference frame.
  - The medians are taken in a derotated frame (R6), or over a window whose rotation smear stays under 0.25 px.
  - The candidate references: the best frame, the stack, and the medians, iterated (stack, re-measure, stack).
- **Measured on the synthetic captures, whose true warp is known:**
  - the residual displacement RMS after the dewarp;
  - the stack's transfer per band;
  - bilinear against Lanczos-3 resampling in the mesh warp (bilinear costs about 1 px FWHM in quadrature, `reference_stack_blur_read_the_warped_frames.md`);
  - our alignment against AutoStakkert's `.as3` offsets and grid on the same real capture (T2 comparison, never truth).
- **Pre-registered:**
  - At 0.31 arcsec a pixel and finer, the measured warp correlation length is shorter than twice the default 24 px spacing.
  - The median reference cuts the residual warp RMS by at least 20 % against the best-frame reference.
  - Kill line: if not, the parameter study's finding that AP count barely matters stands, now with a measurement behind it.

### R5 results, part 1: the registration and the warp it can see

**Measured** (2026-09-30) on 2022-09-03's twin with a known warp injected (`planetary degrade --warp-rms` 0.25, 0.5 and 1.0 px, its default length and frame-to-frame correlation, otherwise the calibrated twin), and on the real capture. **Adopting plain correlation:** #1074. Part 2 (the median reference, and a dewarp that can follow the warp) is still #1053's.

- **The registration follows the noise.** The global aligner and the alignment points register by phase correlation, which weights every frequency alike; on a single 8-bit frame the finest frequencies are noise, and whitening hands them the peak.
  - **A controlled test, not the twin** (`AlignmentPointMatchingTests`): a banded disk at the twin's level and noise (47 ADU over the sky, 1.25 ADU a pixel, rounded), moved by a known sub-pixel shift. A 16 px patch is placed to **1.11 px RMS a axis whitened, and 0.35 px by a plain cross-correlation**, which is also the maximum-likelihood shift under white noise.
  - `PhaseCorrelation` takes `whiten: false` (the tile's mean under the window taken out first); `GlobalAligner`, `AlignmentPointMatcher`, `PlanetaryStackOptions` and `CaptureStatisticsOptions` carry it, whitened by default until #1074.
- **Every stack is better registered plain**, keep 5 % (150 frames), the fidelity error in bands 1 and 2:

  | Warp injected | Global, whitened | Points 12 px, whitened | Global, plain | Points 12 px, plain | Points 12 px, plain, no per-point weight |
  |---|---|---|---|---|---|
  | None | 0.796, 0.534 | 0.791, 0.531 | 0.764, 0.513 | 0.751, 0.500 | 0.760, 0.508 |
  | 0.25 px | 0.815, 0.548 | 0.809, 0.544 | 0.786, 0.528 | 0.770, 0.514 | 0.777, 0.520 |
  | 0.5 px | 0.842, 0.577 | 0.835, 0.574 | 0.809, 0.541 | 0.803, 0.533 | 0.807, 0.538 |
  | 1.0 px | 0.931, 0.705 | 0.917, 0.695 | 0.877, 0.605 | 0.872, 0.600 | 0.875, 0.599 |

  - **Plain wins at every warp and in every band**, 0.03 to 0.05 in band 1. Most of it is the global aligner's: whitened, it is 0.45 px off the synthetic truth (R2).
  - **The alignment points add little over a global stack**, 0.005 to 0.014 in band 2 plain, the same with no warp at all. There they only refine the global aligner's own error.
  - **The dewarp cannot follow the warp yet.** A 1 px warp costs band 2 0.10 of error (0.500 to 0.600, plain) and the points win back almost none of it. Each frame's match is as uncertain as the warp is large; part 2 is a dewarp that pools each point's displacement over the frames the warp stays coherent for.
  - **Spacing:** plain, 12, 24 and 48 px stack alike (band 2 0.500, 0.503, 0.502 with no warp). Whitened, a wider spacing is worse (0.531 to 0.582), fewer noisy points leaving the mesh less to average.
- **The warp statistic sees a warp only plain**, with the same points (16 px patches 12 px apart; `planetary seeing` once read with 32 px patches, which leave two points on this disk, and now takes the one default `planetary degrade` does):

  | | No warp | 0.25 px | 0.5 px | 1.0 px | The real capture |
  |---|---|---|---|---|---|
  | Whitened, RMS a axis | 0.745 (seed 2: 0.754) | 0.762 | 0.789 | 0.797 | 0.787 |
  | Plain, RMS a axis | 0.300 | | 0.347 | 0.487 | **0.372** |
  | Plain, lag 1 | 0.012 | | 0.118 | 0.281 | **0.173** |

  - Whitened, the statistic is the matching's noise: 1 px of warp moves it by 0.04. R2 calibrated the twin's warp on that reading, so the twin has none.
  - Plain, the warp shows, and **the real capture has one**: coherent from one frame to the next (lag 1 0.173, where the no-warp twin reads 0.012), between the 0.5 and 1 px twins. Part 2 calibrates the twin's warp on this reading.
  - Plain, the statistic reads about 0.4 of the warp injected (0.39 px over the no-warp twin's in quadrature at 1 px), what the frame's mean over its points and a 16 px patch's averaging leave of a field 20 px long.
- **For R4:** R4's pipeline stacks lost against the stacks registered onto the truth by the global aligner's error, and a global stack registered plain gains 0.02 to 0.10 of band 2's error back (above). Its error in pixels, plain, is part 2's to measure.

### R5 results, part 2: the dewarp cannot follow this capture's warp

**Measured** (2026-09-30) on 2022-09-03's twin with its warp calibrated plain, against the true warp `planetary degrade` now records beside a capture (`<capture>.warp`). **The kill line fires for this capture:** the alignment points, their spacing, pooling and the reference geometry make no measurable difference; the parameter study's finding stands, now with a measurement behind it. Bilinear against Lanczos-3 resampling and the comparison with AutoStakkert's alignment are part 3, still #1053's.

- **The twin's warp, calibrated on the plain statistic** (read plain, R5 part 1), one parameter at a time:

  | | Real | 0.65 px, 20 px long | **0.65 px, 10 px long** |
  |---|---|---|---|
  | RMS a axis | 0.372 | 0.355 | 0.364 |
  | Lag 1 | 0.173 | 0.194 | 0.215 |
  | Correlation at 9 px | +0.01 | +0.13 | +0.05 |

  The 10 px twin is the calibrated one. Its lag 1 reads a little high: the real warp turns over a little faster from frame to frame than the twin's (its correlation 0.9 a frame).
- **The tools:**
  - **Pooling** (`PlanetaryStackOptions.WarpPoolFrames`): every frame's points are read first, in capture order (`AlignmentPointTracks`). A frame's warp is each point's averaged over the frames either side, since a warp stays coherent for a few frames while one frame's match is as uncertain as the warp is large.
  - **The median geometry** (`MedianGeometry`, the user's centroid idea): each point's median warp over the capture is taken out, so the stack lands where a feature lies on average, not where the reference frame's own warp put it.
  - **The mesh's reach** (`MeshInfluence`) and `planetary measure --pool --geometry --mesh-spacing --mesh-influence`.
  - **`tianwen planetary dewarp`**: the points read as the stacker reads them, against the recorded warp. It reports both the points' reading and the mesh the stack applies, sampled every 4 px over the disk they cover.
- **What the dewarp recovers of the calibrated twin's warp** (3,000 frames, px RMS a axis; the warp left undewarped is 0.83 over the disk on the reference geometry, 0.60 on the median):

  | Grid | The points' reading | The mesh the stack applies | Pooled over 1 to 4 frames |
  |---|---|---|---|
  | 32 px patches, 12 px apart; 24 px nodes, 48 px reach | 16 % of the warp (0.67, 0.72) | **1 %** (0.82, 0.83) | at most 3 % more at the points, nothing in the mesh |
  | 16 px patches, 8 px apart; 8 px nodes, 12 px reach | 11 % (0.82, 0.79) | **3 %** (0.79, 0.82) | nothing |

  - The 1 px twin: the points read 15 to 19 %, the finer grid 8 to 9 %.
  - **Two limits, one for each patch size.** A 32 px patch averages over a warp that varies over 10 px; a 16 px patch is too noisy to place, and pooling does not rescue it, so noise is not the only limit. The mesh then blends the points over its reach and keeps almost nothing.
- **The stacks agree**, keep 5 %, plain, band 1's error:

  | Warp | Global | Points 12 px | Pooled 1, 2, 4 | Median geometry | Fine grid, pooled 0 to 4 |
  |---|---|---|---|---|---|
  | Calibrated | 0.832 | 0.825 | 0.826 (pooled 2) | 0.820 to 0.822 (the 20 px twin) | 0.827 to 0.828 |
  | 1 px | 0.877 | 0.872 | 0.871 to 0.872 | 0.871 to 0.872 | |
  | None | 0.764 | 0.751 | 0.756 to 0.757 | 0.753 | 0.756 to 0.757 |

  - Every dewarp is within 0.005 of every other. The points beat a global stack by 0.005 to 0.013 only by refining the global aligner's own error; pooling costs a little with no warp, averaging away corrections that were real.
- **The pre-registered claims:**
  - **The warp's correlation length is shorter than twice the default 24 px spacing:** at 0.49"/px as well, not only 0.31"/px and finer. It is 9 px or less on the real capture, read plain, the twin's calibrated at 10.
  - **The median reference cuts the residual warp by at least 20 % against the best-frame reference: it does not.** Against the truth's own geometry the points' reading is 0.513, 0.555 px on the median geometry and 0.570, 0.592 on the reference frame's, 8 % less; the mesh the stack applies moves neither.
  - **The kill line fires.** The warp, 0.6 px RMS over 10 px, stays in every stack as blur, which R7's measured PSF has to carry. A capture whose warp varies over more than a patch, finer scales and larger disks, is where the dewarp would be tested again.

### R5 results, part 3: the resampling kernel, the peak, the reference and AutoStakkert

**Measured** (2026-09-30) on 2022-09-03's twins (the calibrated warp, and none) and its real capture, beside AutoStakkert 3.1.4's session file of the same capture. Stacks at keep 5 %, plain correlation, no sharpening; bands 1 and 2 as transfer / error. The literature behind the follow-ups: `docs/architecture/planetary-literature.md`. **R5 closes here**; what the literature ranks next is below.

- **The resampling kernel is the largest lever part 2 left.** A stack of frames resampled bilinearly at sub-pixel phases spread evenly is convolved, on average, with the bilinear triangle, whose transfer is sinc^2 an axis: 0.81 at 0.25 cycles a pixel, 0.41 at Nyquist. Lanczos-3's stays at 1.0 to 0.3 cycles a pixel (`PlanetaryResamplingTests` pins both). `PlanetaryStackOptions.Interpolation`, `planetary measure --interpolation`:

  | Stack | Calibrated, bilinear | Calibrated, Lanczos-3 | No warp, bilinear | No warp, Lanczos-3 |
  |---|---|---|---|---|
  | Global | 0.193 / 0.833, 0.498 / 0.559 | 0.215 / 0.817, 0.513 / 0.542 | 0.262 / 0.764, 0.537 / 0.513 | 0.294 / 0.740, 0.551 / 0.497 |
  | Points 12 px | 0.207 / 0.824, 0.508 / 0.547 | 0.217 / 0.819, 0.514 / 0.540 | 0.280 / 0.752, 0.548 / 0.502 | 0.295 / 0.742, 0.554 / 0.494 |

  - **Pre-registered** from the two kernels' transfer weighted over each band by the stack's spectrum: band 1's transfer 12 to 39 % higher, band 2's 5 to 8 %. **Measured:** 10 to 12 % on a global stack, 2 to 3 % in band 2, under the low end. What the seeing leaves of band 1 sits at the band's low end, where bilinear costs least.
  - **Band 1's error falls 0.014 to 0.024** on a global stack: more than every dewarp of part 2 (0.005), and as much as plain correlation won in part 1.
  - **A global stack resampled by Lanczos-3 matches the points' stack.** Much of what the points seemed to add over a global stack was the bilinear blur, which the mesh path suffers less.
  - **The clamp changes nothing on a planet**: `Lanczos3Clamped` equals `Lanczos3` to the digit on both twins, since a smooth disk trips it nowhere.
  - **The real capture shows no ringing** (the limb undershoot stays 0). Its halves' band 1 agreement falls (0.751 to 0.626 on a global stack): the band's noise passed with its signal, which R3 found that metric sees where it cannot see the blur.
  - **Adopting Lanczos-3** as the default changes every user's stack, the user's call: #1086, with the stacked reference below.
- **A correlation's peak is climbed, never fitted by a parabola.** A disk's autocorrelation peaks in a rounded cone, and the parabola through three samples locks toward the whole pixel.
  - On a banded disk whose belts run along x, so that the limb alone places x, the plain global aligner misplaced frames by 0.198 px RMS with no noise at all, 0.272 with the twin's (0.040 and 0.052 across the belts).
  - Climbed by Newton's method on the Fourier-interpolated surface (R4's registrar's climb, now `PhaseCorrelation.ClimbPeak`, shared): 0.070 and 0.123 (0.009 and 0.029). What remains with no noise is not yet attributed; the window, which stays put while the disk moves under it, is the suspect.
  - The twin's stacks do not move (band 1 0.193 / 0.833 against 0.195 / 0.832): its texture places frames along the belts as well, so the fixture is the worst case. A 16 px patch reads 0.36 px as before, the literature's prediction for a textured patch (theme B, section 2.3). The whitened path is untouched.
- **A stacked reference** (`PlanetaryStackOptions.ReferenceFrames`, AutoStakkert's choice, one of R5's three candidate references):
  - On the banded fixture it helps once the climb has taken the estimator's own bias out: 0.116, 0.033 px against the best frame, 0.085, 0.026 against a stack of 40.
  - On the twin, against the recorded motion: plain 0.201, 0.225 px against the best frame and 0.194, 0.218 against a stack of 300; whitened 0.968, 1.120 and 0.546, 0.687. The stack rescues phase correlation and barely moves a plain one.
  - The twin's stacks do not move (within 0.001). A 0.2 px registration error costs band 1 about 5 % of its transfer, where the warp's 0.6 px costs 36 % (a Gaussian misregistration passes exp(-2 pi^2 sigma^2 f^2)).
- **Registrations compared with no truth** (`tianwen planetary registration`): every frame registered several ways, each pair's difference being the sum of their errors, and the three-cornered hat (`ThreeCorneredHat`, Gray and Allan 1974) splitting any three into each one's own.
  - **The hat is checked on the twin against its recorded motion:**

    | Registration | Its error against the truth, px RMS x, y |
    |---|---|
    | Plain, the best frame | 0.201, 0.225 |
    | Plain, a stack of 300 | 0.194, 0.218 |
    | Whitened, the best frame | 0.968, 1.120 |
    | Whitened, a stack of 300 | 0.546, 0.687 |
    | The limb fit, every fourth frame | 0.243, 0.232 |

  - **It is silently wrong where two errors are shared.** Plain correlation and the limb fit differ by 0.281, 0.245 px against the 0.315, 0.323 their truths add to (a shared error correlated about 0.2), so the triple with the whitened stack reads plain at 0.085 against its true 0.201 and nothing in the answer says so (`RegistrationComparisonTests` pins the case). So a triple is believed only where the twin clears it.
  - The limb fit is no better than plain correlation (0.24 against 0.20 px). R2's 0.04 px was its formal error, not its real one.
- **AutoStakkert on the same capture** (`AutoStakkertSession` reads the `.as3`; its session of 2022-09-04 for 2022-09-03's Red, on PIPP's centred copy of the 12,990 frames):
  - **What it did:** the frames graded by gradient, noise-robust level 6 (a pre-blur, R4's finding that the raw Laplacian is noise); registered against a stack of the best 8,572; 41 points at three scales (26 of 24 px, 14 of 32, one of 72); drizzle 1.5x.
  - **Its planet track and our limb fit agree to 0.118, 0.071 px**: both read the outline, so the hat cannot split them, and solves AutoStakkert's variance below zero.
  - **Plain correlation against a stack of 1,000 differs from its track by 0.367, 0.371 px, and frame to frame by only 0.283, 0.249** (each difference less its mean over 25 frames either side, `RegistrationComparison.FastDifferenceVariance`). The fast part is what the twin predicts (its plain correlation and limb fit differ by 0.248, 0.208 frame to frame, which the twin's truth splits as 0.20 and 0.24 px of error each). The slow 0.23 to 0.28 px the twin does not have is the texture moving against the limb: Jupiter's rotation moves the texture 0.53 px a minute at the centre while the limb stays, over a 60 s capture.
  - **On the real capture the reference matters, as it did not on the twin.** Against AutoStakkert's track, independent of both, the best-frame reference differs frame to frame by 0.396, 0.661 px and a stack of 1,000 by 0.283, 0.249: the best frame's registration error variance is larger by 0.077 and 0.375 px^2. The twin's frames differ too little for a bad reference to show (its two references differ by 0.05 px); the real best frame is the Laplacian's pick, which R4 found picks noise. Adopting a stacked reference: #1086.

#### R5 follow-ups the literature ranks

- **#1081:** every frame re-measured against the stack on the median geometry, with points 4 px apart and a matched interpolator (a 4 px reach, and a kriging with the warp's covariance). Part 2 changed spacing, reach and reference one at a time; Hardie et al. 2021's model says only all three together pay, 15 to 22 % of the warp recovered against 3 % today.
- **#1082:** an efficient point estimator judged against its Cramer-Rao bound (the maximum-likelihood weight, a square-difference match with a 2-D quadratic fit, correlation surfaces pooled over frames).
- **#1086:** Lanczos-3 and a stacked reference as the planetary defaults, the user's call.

#### #1081: dense points, the stack's geometry and kriging, together

**Pre-registered** (2026-10-03), on 2022-09-03 Red's calibrated twin (`c065l10`: a warp of 0.65 px RMS an axis, falling to 1/e over
10 px), 3,000 frames, plain correlation against a stack of the best 1,000 (the defaults since #1086), on the median geometry:

- **What is measured** (`tianwen planetary dewarp --max-ap --krige-rms --krige-length`):
  - a point's reading against the true warp at the point and averaged over its patch's window (the slope, and the error about it:
    the point error proper);
  - what three ways of carrying the readings to the disk leave of the warp, scored on the odd frames: the stack's blend on 4 px
    nodes with a 4 px reach, a kriging with the twin's own covariance and the measured point error, and the best linear weights of
    the readings near each place, fitted against the truth on the even frames;
  - then a second pass, every frame re-measured against the stack the first pass made, and the stacks scored by
    `planetary measure`.
- **Predicted** (#1081, Hardie et al. 2021's filter model, `docs/architecture/planetary-literature.md` theme B): the 16 px point
  error falls from 0.35 toward 0.25 px against the stack; the field recovers 11 to 19 % of the warp with the 4 px blend and 15 to 22 %
  with kriging, against 3 % in part 2; a second pass adds under a fifth of the first's gain.
- **Falsified if** the point error stays at 0.35 against the stack (then it is bias, and #1082's estimator is where the gain is), or
  kriging at 4 px stays at 3 % (then the loss is in how the field is applied).
- **Added before the run:** the best linear weights bound every linear interpolation of these readings. If they too recover under
  10 %, the readings are the limit and no interpolator pays.
- **Found before the run: part 2's fine grid was 64 points.** `PlanetaryStackOptions.MaxAlignmentPoints` (64) capped every grid,
  and neither `planetary dewarp` nor `planetary measure` could raise it, so "16 px patches 8 px apart" was 64 points of a possible
  137, and 4 px apart was 64 too. Re-measured on today's code (a stacked reference since #1086, patches cut at the exact shift since
  R5a), the mesh recovers 0 % of the warp at 32 px patches 12 px apart, 2 % at 64 points 8 px apart, and **4 % with all 137**.
- **The stacks, set down after the readings were measured and before any stack ran:** keep 5 %, plain correlation, Lanczos-3, no
  sharpening, on the median geometry, scored by `planetary measure` against the twin's truth. A mesh stack (`ap-flat`) of 16 px
  patches 4 px apart on 4 px nodes with a 4 px reach, its points' residuals scaled by the gain the dewarp fitted
  (`PlanetaryStackOptions.MeshGain`), must beat both the global stack and the same mesh at a gain of one by more than 0.005 in
  band 1's error, part 2's spread among every dewarp. If not, the warp it recovers does not reach the stack.

**Measured** (2026-10-03). **Dense points pay in the stack (band 1's error 0.776 against 0.796 for a global stack and 0.797
for today's grid); the gain the dewarp fits does not, nor does a second pass, nor kriging as specified.** The readings are the
limit, and not by noise: a point's plain correlation shrinks the warp it reads.

- **A point reads a sixth of the warp it sees.** Against the true warp averaged over its own window, a reading's slope is 0.16 at
  16 px patches (the window a Gaussian of 2.1 px), 0.30 at 32 px and 0.43 at 64 px, with an error about that slope of only 0.15 to
  0.19 px. The readings are precise and strongly shrunk, not noisy:
  - **The shrink is the estimator's, noise or no noise.** On a banded disk moved by a known rigid shift, with no noise at all, a 16
    px patch reads 0.54 of it (`AlignmentPointMatchingTests`): both patches are Hann-windowed where the point is, and the windows'
    own correlation, which peaks at no shift, pulls the reading toward zero wherever the texture under it is smooth. On the twin,
    against a reference the warp has blurred, the pull is three times stronger.
  - **Shifting the window undoes the shrink and costs more than it gains.** Cutting the moving patch again where the shift read so
    far puts it lifts the slope from 0.55 to 0.80 over three passes (0.85 over six), but the error against the truth rises from
    0.31 to 0.39 px: the shrunk reading is a shrinkage estimator, already nearer the truth in mean square. #1082's estimators are
    where any gain in the readings lies.
- **What carrying the readings to the disk leaves of the warp** (on the median geometry, scored on the odd frames):

  | Grid | Blend | The blend times one gain | Kriging, errors independent | Kriging, errors overlapping | The best linear weights |
  |---|---|---|---|---|---|
  | 16 px patches 4 px apart, 494 points | 9 % | 17 % (2.99, 3.31) | 2 % | 15 % | 29 % |
  | 32 px patches 8 px apart | 5 % | 9 % | 12 % | 19 % | 27 % |
  | 16 px patches 8 px apart, 137 points | 4 % | | 11 % | | 22 % |
  | 64 px patches 8 px apart | 6 % | | 1 % | | 23 % |

  - The best linear weights are fitted against the truth on the even frames: no linear interpolation of these readings does
    better, and they recover 29 %, three times the blend. **The readings are not the hard limit**: the blend of shrunk readings can
    recover little more than the shrink.
  - **Kriging as specified fails at 4 px** (2 %): patches 4 px apart share three quarters of their pixels, so their errors are
    correlated, which the model took as independent. With the errors correlated as the windows overlap it recovers 15 to 19 %, in
    the predicted range.
- **The verdicts on the pre-registration:**
  - **The point error is not 0.35 falling toward 0.25.** It is 0.15 px about a slope of 0.16: bias, not noise, so the falsifier's
    branch holds (the estimator, #1082, is where the readings could gain).
  - **The field's recovery:** the 4 px blend 9 % (predicted 11 to 19 %), the blend times one gain 17 %, kriging with overlapping
    errors 15 to 19 % (predicted 15 to 22 %). **Kriging at 4 px as first specified stays at 2 %, so that falsifier fires**, and its
    cause is the error model, not how the field is applied.
  - **The ceiling** (added before the run): 29 %, above 10 %, so the readings are not the limit of a linear interpolation.
  - **A second pass adds nothing:** matching against the stack the first pass dewarped (`PlanetaryStackOptions.RemeasureAgainstStack`)
    reads a slope of 0.151 against 0.149 and recovers what the first did, and its stack is band for band the first's (0.254 / 0.776).
    The reference is already a stack of 1,000 (#1086), and a dewarp that recovers a tenth of the warp moves it by too little.
- **The stacks** (keep 5 %, band 1 transfer / error):

  | Stack | Calibrated twin (0.65 px, 10 px) | No warp | 1 px twin (20 px) |
  |---|---|---|---|
  | Global | 0.233 / 0.796 | 0.334 / 0.693 | 0.173 / 0.853 |
  | Today's grid (32 px patches 24 px apart, 64 points) | 0.231 / 0.797 | 0.335 / 0.692 | 0.176 / 0.851 |
  | Dense (16 px patches 4 px apart, 494 points, 4 px nodes and reach) | **0.254 / 0.776** | 0.333 / 0.695 | **0.220 / 0.811** |
  | Dense, the dewarp's gain (3.15) | 0.247 / 0.787 | | |
  | Dense, a second pass | 0.254 / 0.776 | | |

  - **The pre-registered stack rule fails:** at the dewarp's gain the dense stack beats a global one by 0.009 but loses to itself at
    a gain of one by 0.011. The gain that leaves the least warp at the points is not the one that makes the sharpest stack.
  - **Post hoc, labelled so:** the gain on each residual's departure from the points' mean only, the mean kept as read (the variant
    `MeshGain` now is), reads 0.248 / 0.786 at 3.15 and 0.263 / 0.771 at 2. A gain chosen by trying gains on the twin it is judged
    on is not evidence, so `MeshGain` stays an option at one.
  - **Dense points are the finding:** 0.020 better in band 1's error than a global stack on the calibrated twin, four times part 2's
    spread among every dewarp, where today's grid matches the global stack. With no warp they cost 0.002, within the spread. On the
    1 px twin, a warp correlated over 20 px, they gain twice as much: 0.042 against the global stack, 0.040 against today's grid.
  - **Adopting them as the stack's default is #1195**, judged as #1072, #1074 and #1086 were: on the real captures #1159 validated,
    by eye, and with what a mesh of 500 points on 4 px nodes costs a stack in time.

##### #1195: dense points on the real captures

Measured 2026-10-05 on the four colour captures that carry another program's result, with `planetary judge` (#1250). Each capture was
stacked at the defaults and again with the dense grid (`--ap-patch 16 --ap-spacing 4 --max-ap 100000 --mesh-spacing 4
--mesh-influence 4`), everything else equal, the same binary. The stack now says how many points it followed.

**Dense against today's grid:** the dense master's gain over the default's on what both hold, read on the default's grid. Correlation is
0.986 to 1.000 in every band, so the two are one picture.

| Capture | Points, default to dense | Stack time, default to dense | Dense's gain, band 1 / 2 / 3 |
|---|---|---|---|
| 12" SCT + ASI224MC Jupiter 2022-09-10 | **64 (the cap)** to 1,616 | 306 to 558 s | +1.1 % / +3.2 % / +1.2 % |
| EdgeHD 11 + ASI678MC Jupiter 2023-11-11 | **64 (the cap)** to 2,559 | 406 to 1,515 s | -4.1 % / +2.2 % / +1.0 % |
| EdgeHD 11 Saturn 2022-10-25 | **13** to 238 | 191 to 338 s | -0.5 % / +1.0 % / +0.4 % |
| 16" Meade Saturn 2023-10-10 | **3** to 40 | 181 to 183 s | -6.6 % / +0.4 % / 0.0 % |

- **Dense pays at most 3 % in band 2, and loses up to 7 % in band 1, at 1.8 to 3.7 times the stack's time.** The twins promised more
  (band 1's transfer +10 %). Against each capture's own `_stack`, the ASI678 Jupiter's band 2 goes from 1.099 to 1.123.
- **By #1195's own rule it is not adopted as the default.** The limb's undershoot is zero both ways, and by eye, sharpened side by side
  on the 12" SCT Jupiter, the two are hard to tell apart. The options stay for anyone who wants them, and #1082's square difference,
  which goes with the dense grid or not at all, stays an option too.
- **What the counts found matters more (#1253):**
  - **Today's grid is capped:** both large Jupiters follow exactly 64 points, so the spacing never decides.
  - **Saturn gets 3 to 13 points:** a cell keeps a point only where its gradient reaches a fifth of the region's strongest, which on
    Saturn is the limb and the ring edges, so the 16" Saturn's stack is effectively global. The dense grid lifts it only to 40, where the
    12" SCT Jupiter's disk, twice its radius, takes 1,616.
  - Points placed over the whole planet by each patch's own contrast were the dewarp left to try, Saturn first (#1253, below).

##### #1253: points over the planet

`--ap-placement overplanet` (`PlanetaryPointPlacement.OverPlanet`, `FeatureDetector.DetectOverPlanet`) places the points by three rules:
- **The planet:** the planet is every pixel above its sky by 8 % of its peak (the frame's 10th and 99.9th percentiles), rings included.
  A point may sit only where the 9 px square about it lies on the planet, so none sits on the outer limb, where a patch floats along the edge.
  - Requiring a cell's whole 24 px square on the planet was too strict: a split-CFA plane's Saturn, 25 px in radius, kept one point.
- **The threshold:** a cell keeps its strongest gradient when that stands 8 times above what the frame's own noise gives a Sobel
  gradient, the noise read off the sky's pixel-to-pixel differences.
- **The cap:** the stack says when the cap binds ("64 alignment points of 85, capped").

On a ringed Saturn rendered with a stack's noise (`PlanetaryPointPlacementTests`), the fifth of the strongest gradient places 39 points and
none on the globe, every one on a ring edge or the limb. Over the planet, 29 are placed, 7 on the globe and none on the outer edge.

**On the real captures it changes nothing measurable.** Today's rule against points over the planet, at the defaults otherwise:

| Capture | Points, today to over the planet | The stacks, correlation and gain over bands 1 to 4 |
|---|---|---|
| 16" Meade Saturn | 3 to 26 | 0.997 to 1.000; globe within 0.5 % in bands 2 to 4, band 1 -2.8 %; rings band 1 +2.3 %, band 2 +1.2 % |
| EdgeHD 11 Saturn | 13 to 10 | 1.000; within 1.6 % everywhere |
| 12" SCT Jupiter | 64 of 67 (capped) to 57 | 1.000; within 0.7 % |
| EdgeHD 11 + ASI678MC Jupiter | 64 (capped) to 64 of 85 (capped) | (counted, not stacked both ways) |

So the points' placement is not what limits a real capture's stack. That is R5 part 2's finding again, from the other side: a seeing warp
that varies over less than a patch cannot be followed by any patch, wherever it is put. `OverPlanet` stays an option and today's rule the
default, by #1195's own rule (no gain is no reason to change every stack).

##### #1412 F3: the mesh's own shrink

The registration review (#1412, finding F3) asked whether the mesh shrinks each point's reading a second time. A node blends the points as
`global + Σwᵢrᵢ / (Σwᵢ + 0.25)`, with Gaussian weights reaching 48 px over points 24 px apart. Both the `+0.25` and the 48 px reach were
suspects. `PlanetaryStackOptions.MeshRegularization` (`--mesh-regularization` on `planetary stack`, `measure` and `dewarp`; 0.25, unchanged)
made the first measurable. Rules were posted on #1412 before the runs; measured 2026-10-11 on six twins at today's grid:
- the two mono R5 twins, `c065l10` and `w10`;
- the colour Jupiter twin `uc-g4`, two seeds;
- the Saturn twin `sat-p5`, two seeds.

**What the mesh applies** (`planetary dewarp --pool 0`: the share of the TRUE warp removed over the disk, median geometry):

| Twin | Points | At the points | Mesh, today | Regularisation 0.01 | Reach 24 px |
|---|---|---|---|---|---|
| `c065l10` (0.65 px over 10 px) | 18 | 18 % | 0.5 % | 0.5 % | 1.4 % |
| `w10` (1 px over 20 px) | 18 | 19 % | 1.4 % | 1.4 % | 4.2 % |
| `uc-g4`, `uc-g4s2` | 4 | -3 %, -4 % | 0 % | 0 % | -0.1 %, -0.2 % |
| `sat-p5`, `sat-p5s2` | 6 | -2 %, -1 % | 0 % | 0 % | 0 % |

- **The `+0.25` is not a second shrink.** Between points Σw is about 25, so it costs a percent, and dropping it moves nothing on any twin.
- **The reach is the dilution.** The points recover 18 to 19 % of the mono twins' warp where they sit; a 48 px blend of 18 points applies 0.5
  to 1.4 % of it over the disk. A reach equal to the spacing applies 1.4 to 4.2 %.
- **On the colour twins the few points read the warp worse than nothing**, so no blend can help there.

**What it does to the stack** (`planetary stack --truth`, the reach at 24 px against 48): every twin's unsharpened master is the same, band for
band and colour for colour, to within 0.001 to 0.005. The adoption rule asked for 0.005 on three twins, and one reached it. The 48 px reach
stays the default: a warp correlated over 10 to 20 px is not followed by points 24 px apart, however their readings are blended. That is
#1253's finding again, from the mesh's side, and why dense points paid on these twins with the reach at their own 4 px spacing (#1081, #1195).

**The sharpened masters moved where the stacks did not.** On `sat-p5s2` the derived gains went from 11.41, -1.89, 1.42 to 16.98, -4.82, 2.15
for bands 2 to 4 between stacks agreeing to 0.001, and band 2's sharpened error rose by 0.18 to 0.26 in every colour. That is the derivation's
own sensitivity, not the mesh's (#1498), and the reason an A/B between near-identical stacks reads the unsharpened masters first.

#### #1082: an estimator for the points, against its bound

**Pre-registered** (2026-10-03), on the same twins as #1081 (the calibrated 0.65 px warp over 10 px, the 1 px warp over 20 px), plain
correlation against a stack of the best 1,000 (the default), 16 px patches 4 px apart with every point, on the median geometry:

- **What is measured** (`PlanetaryStackOptions.PointEstimator`, `planetary dewarp --estimator`), each estimator's reading against the
  true warp averaged over what it sees (its window for a correlation, its box for a square difference): the slope, the error about it,
  and the RMS against that truth, which is what a dewarp applies; then the stacks.
  - **plain:** today's Hann-windowed cross-correlation, its peak climbed;
  - **weighted:** the same with the cross-spectrum weighted by the maximum-likelihood weight for a reference of N frames (Hannan and
    Thomson's coherence weight; Knapp and Carter 1976), each frame's noise read from its own patch's spectral floor;
  - **sdf:** Loefdahl 2010's square difference, the frame's patch against a reference 3 px larger each side, both mean- and
    plane-subtracted and unwindowed, its minimum placed by a 2-D quadratic fit;
  - **the bound:** Pham et al. 2005's Cramer-Rao bound for each point's patch, from the reference's gradients and a frame's noise.
- **Predicted:**
  - **weighted ties plain** (within 5 % of its RMS). The issue's 10 to 25 % assumed two noisy images; against a reference of 1,000
    frames the maximum-likelihood weight is a constant wherever the stack holds signal, which is plain correlation. This revision is
    made before the run, from #1086 having made the reference a stack.
  - **sdf removes the shrink:** its slope against its box's truth at least 0.8 on a clean rigid shift (plain: 0.54) and on the twin
    at least twice plain's 0.16, and its RMS against its truth 10 to 30 % below plain's (Loefdahl).
  - **The bound:** plain's error about its slope, divided by its slope (its noise as an unbiased estimator), is at least twice the
    bound; if within 1.2 times, no estimator can pay.
- **Adopted only if** an estimator's dense stack beats plain's dense stack by more than 0.005 in band 1's error on both warped twins.
  Item 4 of the issue, correlation surfaces averaged over frames, is left: R5 part 2's pooling of readings over 1 to 4 frames moved
  nothing, and a surface pooled over the same frames carries the same information.

##### #1082 results

Measured 2026-10-03 (`synthetic/r5/i1082`: `dewarp2-*.log`, `stack-*.log`), the dense grid on both twins. A reading's unbiased error is
its error about its slope over that slope; the bound is Pham's, the inverse of a point's Fisher information from the reference
patch's gradients over its box and the noise a frame's patch carries, read off 60 frames by its windowed spectrum's white floor (median
over ln 2) and RMS over the points (`AlignmentPointMatcher.Bound`, `PatchNoise`; 0.139 and 0.204 px across and down on the calibrated
twin, 0.144 and 0.210 on the 1 px twin).

| Twin | Estimator | Slope over its window or box | Unbiased error, times the bound | Mesh against no dewarp | Dense stack, band 1 error |
|---|---|---|---|---|---|
| calibrated (0.65 px over 10) | plain | 0.159 | 7.3, 4.6 | +8 % | 0.776 |
| | weighted | 0.159 | 7.3, 4.6 | +8 % | 0.776 |
| | square difference | 0.881 | 8.1, 7.3 | -27 % | **0.769** |
| 1 px over 20 | plain | 0.126 | 11.2, 6.4 | +10 % | 0.811 |
| | weighted | 0.126 | 11.2, 6.4 | +10 % | 0.811 |
| | square difference | 0.910 | 7.0, 6.6 | +13 % | **0.771** |

On the clean banded disk with a noiseless reference and 8-bit frames (`AlignmentPointMatchingTests`): plain 3.0 times the bound
(slope 0.53), weighted identical, the square difference 1.06 times it (slope 1.01; 1.00 with no noise); the noise a patch is read to
carry was 1.684 against 1.646 put in.

- **Weighted ties plain: holds, exactly.** The readings and the stacks agree to the third decimal. Against a reference of 1,000
  frames the maximum-likelihood weight is a constant wherever the reference holds signal; it would differ only where the reference
  itself is noise, which the plain cross-spectrum already weighs by the reference's own small power.
- **The square difference removes the shrink: the slope holds, the RMS does not.** Slope 1.00 on the clean rigid shift and 0.88 and
  0.91 on the twins, six times plain's; but its readings scatter by about a pixel (points 1.01, 1.35 px against plain's 0.52, 0.56 on
  the calibrated twin), the prediction of 10 to 30 % below plain's RMS fails, and its mesh leaves more warp than none there. The
  suspect is a minimum at the edge of its ±3 px search, returned unrefined: #1207.
- **The bound: holds, and the gap is the twin's.** Plain is 4.6 to 11.2 times it on the twins, so an estimator can pay in principle.
  On the clean disk the square difference reaches it (1.06 times), so the 7 to 8 times on the twins is not its statistics: a twin's
  frame is blurred unlike its stacked reference, and its warp varies across a 16 px patch (correlated over 10 to 20 px), neither of
  which the bound's rigid shift of one image knows.
- **The stack rule: the square difference passes, on the dense grid only.** It beats plain's dense stack by 0.007 and 0.040 in band 1's
  error on the two twins, though its mesh leaves more warp on the calibrated one: the stack keeps 5 % of the frames and the dewarp
  scores all of them. On today's grid it loses (0.803 against plain's 0.797). So it is adopted with the dense grid or not at all,
  which #1195 decides on the real captures; `PlanetaryStackOptions.PointEstimator` stays `Correlation` until then.

### R5a Drizzle, where the sampling calls for it

**Issue:** #1064.

- **First principles** (the user's question, 2026-09-29). The 10 inch passes detail up to `D / lambda`, 2.24 cycles a pixel per arcsecond of pixel scale at 550 nm, and a grid samples only to 0.5 cycles a pixel; past that the detail aliases, and only drizzle, fed by the frames' sub-pixel shifts, can win it back. A Bayer plane samples at twice the pitch.

  | Capture | Scale | Pupil's cutoff on the sensor grid | On a Bayer plane |
  |---|---|---|---|
  | 2022-09-03, ASI290MM, prime focus | 0.49"/px | 1.10 c/px | (mono) |
  | 2024-12-15, Uranus-C, prime focus | 0.51"/px | 1.14 c/px | 2.3 c/px |
  | 2022-09-29, ASI462MC, Barlow | 0.40"/px | 0.90 c/px | 1.8 c/px |
  | 2022-10-09, ASI462MC, Barlow | 0.31"/px | 0.70 c/px | 1.4 c/px |
  | 2025-01-02, Uranus-C, Barlow | 0.19"/px | 0.43 c/px (sampled) | 0.86 c/px |
  | 2021-12-16, Maksutov | 0.42"/px | 0.37 c/px (sampled) | 0.75 c/px |

  In ordinary seeing the pupil is not what limits, the frames are: R1 measured the best frames' averaged spectrum reaching 0.4 to 0.6 cycles a plane pixel on the colour nights and about 0.5 a pixel on the 2022 mono night, which is at the grid's limit and so aliased. The predictions: Bayer drizzle to the sensor grid pays on every colour capture; 1.5x past the sensor grid pays only at prime focus, where the pupil reaches 1.1 cycles a pixel, and only on nights whose frames carry signal past 0.5 cycles a pixel of the sensor grid; 3x would need signal past 0.75 and, in ordinary seeing, only costs noise; at 0.19"/px nothing past the Bayer drizzle pays.
- **The truth for a drizzled stack is rendered at its output scale** (`tianwen planetary render-truth --upsample 1.5`), never a resampled copy of the capture-scale truth, so a drizzle is scored on the grid it produced.
- **Measured on R2's synthetic captures:** a plain stack resampled to the output grid (Lanczos-3), Bayer drizzle to the sensor grid, and drizzle at 1.5x and 3x, each against the truth at its output scale, per band and at matched noise (R3's metrics); on the real captures, the split-half detail (T2) per band.
- **Pre-registered:**
  - Bayer drizzle to the sensor grid beats the demosaic above a plane's Nyquist on every colour capture.
  - 1.5x beats the sensor grid only where the frames' measured cutoff passes 0.5 cycles a pixel of the sensor grid.
  - 3x does not beat 1.5x at matched noise in ordinary seeing.
  - **Added 2026-09-30, before any drizzle was measured** (theme C of the literature): a Gaussian misregistration of sigma passes exp(-2 pi^2 sigma^2 f^2), so the 0.6 px warp R5 could not follow passes 0.64 of the signal at 0.25 cycles a pixel, 0.17 at 0.5 and 0.018 at 0.75, the band a 1.5x drizzle adds. On 2022-09-03 and every capture with a warp like it, 1.5x does not beat the sensor grid, while Bayer drizzle to the sensor grid, recovering 0.25 to 0.5 cycles a pixel on a colour plane, still can.
  - Kill line: a drizzle that wins where the frames' cutoff stays under the input grid's Nyquist is fabricating detail, the RL oracle's rule, and the metric is checked before anything is concluded.
  - **Added 2026-09-30 for 2024-12-15's Uranus-C twin, before its first drizzle was stacked.** R1 measured the colour nights' best frames to 0.4 to 0.6 cycles a plane pixel, 0.2 to 0.3 a sensor pixel: past a plane's Nyquist, under the sensor grid's. So on the twin, each colour against its own truth:
    - (a) Bayer drizzle to the sensor grid beats the demosaic in band 1 (0.25 to 0.5 cycles a pixel) by transfer, the demosaic's interpolation being the loss it avoids, and gives back no more than a little of it in error to its extra noise;
    - (b) a 1.5x drizzle beats the 1x drizzle resampled to 1.5x (Lanczos-3) in no band;
    - (c) 3x beats 1.5x in no band.
    - Each is compared on the grid the finer stack makes, since a wavelet band is counted in output pixels: band 1 at 1.5x is 0.375 to 0.75 cycles a sensor pixel.

### R5a results: the colour twin, and two bugs the real capture found

**Measured** (2026-09-30) on 2024-12-15's Uranus-C capture at 12:36:43 UTC (320 x 240 RGGB, 8 bits, 444.7 frames a second, the first 3,000 frames) and its calibrated colour twin.

- **The colour twin** (`planetary degrade` on a colour capture, `--bayer-maps` OPAL 2024d's F631N, F502N and F395N, Minnaert k 0.999, 0.950, 0.850; `planetary seeing --plane r|g|g2|b`; `CfaPlaneStream`):
  - each photosite colour measured on its own plane, with its own levels, its own gain, and a truth at its own wavelength, where its own disk is;
  - **one atmosphere for three colours is more than one seed**: the screen is drawn at the finest pupil spacing and the largest size any colour needs, and each colour's pupil reads it at its own spacing (`DegradeOptions.ScreenSpacingM`);
  - **the dispersion is measured, not modelled**: the four planes stacked on one registration, each colour's limb against green's in the same stack. Red lies 0.39, 0.85 sensor px from green and blue 0.56, 1.16 the other way, 1.1" red to blue at an altitude of about 34 degrees;
  - **each colour's gain is its own**: the camera applies its white balance as a digital gain before its 8 bits, so red reads 14.5 e-/ADU, green 15.4 and blue 11.4. Green's gain for all three gave blue's twin 0.86 of its real noise.
- **A glitch frame poisoned every reading of the real capture.** Four frames of its 30,000 (2102, 10806, 16845, 22543) carry their top two to four sensor rows at 255 right across, over a sky of 6. That line is the sharpest thing a Laplacian sees, so frame 2102 was every colour's best:
  - every stack of those frames was registered against it and weighed it highest;
  - the capture statistics took it for their reference, and its line pulled the disk's first estimate 6 plane px off, a quarter of the radius, which moved every ring read around the disk (the halo, the sky, the alignment points' reach, so the real planes matched no points at any patch size);
  - in blue, whose photosites the rows also cover, the aligner read it 62 px off, which alone doubled the seeing's reading.
  - **The fix:** `FrameGrader.IsCorruptReadout`, a band of rows at full scale ending abruptly in a mostly dark row (so an overexposed Moon, whose saturated rows fade, is never one), scores zero in the batch stacker, the live one and the capture statistics; the statistics keep such a frame out of their reference, means, sampled limbs and quality distribution, and take its shift and light from its neighbours.
- **An alignment point's patch was cut at the ROUNDED global shift.** A point's residual then had to carry the shift's own fraction as well as the warp, and along the belts, where a 16 px patch holds nothing to place it by in x, it locked to the whole pixel, and so did every frame's mesh.
  - A mesh stack was misregistered by up to half a pixel along the belts. A 3x Bayer drizzle, which needs the frames' offsets spread over the pixel to fill each colour's grid, left 17 % of red's and blue's disk empty, every empty cell in one column of the red photosite's 6 px repeat (band 1's error read 87).
  - **The fix:** `PlanetaryTile.ExtractLumaAt` cuts a frame's patch at the exact sub-pixel shift (separable Lanczos-3, a whole-pixel centre bit for bit the old patch), and the mesh is built on the exact shift. On a disk whose belts run along x only, moved (0.4, 0.3), the mesh read 0.071, 0.235 px plain and 0.123, 0.136 whitened before, and 0.399, 0.299 and 0.434, 0.278 after (`AMeshKeepsTheGlobalShiftsFractionWhereAPatchCannotPlaceIt`).
- **The calibration, one step at a time, against the real capture's statistics with both fixes in** (each colour's ratio of twin to real):

  | Twin | r0 at 500 nm | Warp | Gain | Seeing's motion | Single frames' blur (median) | The aligner against the limb |
  |---|---|---|---|---|---|---|
  | 1 | 8.5 cm (2022-09-03's) | none | green's | 0.58 to 0.59 | 0.60 to 0.67 | 0.46 to 0.59 |
  | 2 | 5.0 cm | none | green's | 0.87 to 0.88 | 0.71 to 0.93 | 0.51 to 0.56 |
  | 3 | 4.3 cm | 0.45 px | green's | 0.99 to 1.01 | 0.82 to 1.00 | 0.78 to 0.82 |
  | 4 | 4.3 cm | 0.62 px | green's | 1.01 to 1.03 | 0.98 to 1.02 | 0.94 to 1.03 |
  | **5** | **4.3 cm** | **0.62 px** | **each colour's** | **1.02 to 1.03** | **1.01 to 1.06** | **1.00 to 1.03** |

  - The warp's own statistic cannot calibrate on these planes: a disk 24 px in radius holds 8 to 13 points 8 px apart, and taking each frame's mean over so few strips out most of a warp correlated over 10 px, leaving a noise floor of 0.12 to 0.25 px with no warp at all. The aligner's error against the limb, which the warp moves, stands in for it, and the single frames' radius RMS agrees. The 0.62 px it asks for is R5's 0.65 on 2022-09-03, the same telescope and site.
  - **Twin 5 and its second seed** agree within 10 % on every colour's motion, blur, edge width, limb, halo, quality and finest noise, each other within a few percent. Outside the band: the quality's lag 1 (1.25 to 1.7, where its seed spread at 3,000 frames is 67 %), red's sky noise beside the disk (0.80) and the flux's frame-to-frame RMS (2.4 to 2.8: the degrader's warp moves surface brightness without its Jacobian, a gain jitter of 0.2 % that no resolution measure sees).
  - **The limb fit cannot tell north from south a week from opposition** (a phase of 1.8 degrees), so the twin's north angle turned over from 90 to 265 degrees between runs. Nothing here depends on it; R6's de-rotation does.

#### R5a drizzle against the demosaic

**Measured** on twin 5 and its second seed (`planetary measure --drizzle 1,1.5,3`, 3,000 frames, plain correlation, no sharpening), each colour of each stack against its own colour's truth, and each finer stack against the truth rendered at its own scale. Band 1 (0.25 to 0.5 cycles an output pixel) as transfer / error, keep 5 %, global stacks; the two seeds side by side:

| Stack | Red | Green | Blue |
|---|---|---|---|
| Demosaiced, bilinear (the default) | 0.103 / 0.936, 0.119 / 0.923 | 0.126 / 0.893, 0.139 / 0.881 | 0.091 / 0.927, 0.097 / 0.923 |
| Demosaiced, Lanczos-3 | 0.124 / 0.925, 0.146 / 0.911 | 0.147 / 0.875, 0.168 / 0.857 | 0.105 / 0.917, 0.115 / 0.911 |
| **Bayer drizzle to the sensor grid** | **0.148 / 0.892, 0.161 / 0.894** | **0.152 / 0.868, 0.180 / 0.843** | **0.111 / 0.909, 0.135 / 0.888** |
| On the 1.5x grid: the sensor-grid drizzle resampled | 0.091 / 0.938, 0.091 / 0.963 | 0.093 / 0.922, 0.110 / 0.907 | 0.066 / 0.951, 0.084 / 0.935 |
| On the 1.5x grid: drizzle at 1.5x | 0.096 / 1.002, 0.091 / 1.016 | 0.096 / 0.928, 0.112 / 0.916 | 0.067 / 0.966, 0.086 / 0.952 |
| On the 3x grid: the sensor-grid drizzle resampled | 0.047 / 0.986, 0.040 / 1.013 | 0.045 / 0.967, 0.053 / 0.962 | 0.029 / 0.986, 0.040 / 0.980 |
| On the 3x grid: drizzle at 3x | 0.056 / 1.236, 0.040 / 1.245 | 0.050 / 1.028, 0.054 / 1.021 | 0.031 / 1.074, 0.043 / 1.066 |

- **(a) holds: Bayer drizzle to the sensor grid beats the demosaic above a plane's Nyquist.** Band 1's error falls 0.018 to 0.044 against the default bilinear demosaic, and 0.007 to 0.033 against a Lanczos-3 one, in every colour on both seeds (the seeds move a stack by up to 0.02, but never the sign of a difference within one); keep 20 % reads the same (0.005 to 0.034 against Lanczos-3). It is measured against the truth, so the kill line's fabrication does not arise.
  - **It costs the lower bands against Lanczos-3**: a drop of a whole pixel (pixfrac 1) blurs as a bilinear kernel does, so bands 2 and 3 lose 0.007 to 0.018 of error to a Lanczos-3 demosaic, while still beating the bilinear one in band 2 (0.609 against 0.636 in red).
  - **The alignment points change nothing** (every drizzle and demosaic within 0.002 of its global stack), as R5 found for this warp.
- **(b) holds: 1.5x beats the sensor-grid drizzle resampled to 1.5x in no band.** Band 1's error is 0.006 to 0.064 worse (the finer grid's noise), bands 2 and 3 within 0.002. The theme C prediction stands: with 0.62 px of warp, 1.5x does not beat the sensor grid.
- **(c) holds: 3x adds nothing past the sensor grid.** Against the sensor-grid drizzle resampled to 3x it loses bands 1 and 2 (band 1's error 1.02 to 1.25, more error than the band holds signal) and gains 0.003 to 0.005 in band 3, which is the comparison's own Lanczos-3 resampling (its transfer falls toward 0.9 at the frequencies that band covers), not detail. It was compared with the resampled sensor grid, not with 1.5x.
- **The split-half detail (T2) of the real capture is not reported**: R3 found the halves' agreement ranks noise, never the blur, so it cannot judge a stack until R7's measured PSF.
- **What it asks of the stacker, the user's call** (#1091): Bayer drizzle to the sensor grid for a colour capture wins the finest band a colour plane cannot sample and loses a little below it to a Lanczos-3 demosaic, so the choice is tied to #1086's Lanczos-3. A smaller drop (pixfrac under 1), which should keep drizzle's band 1 without its bilinear blur below, was measured on the same twin (#1092): half a photosite is now drizzle's default, though the stacks barely moved ("A drizzle drop under a photosite (#1092)").
- **Judged once sharpened, the demosaic stays the colour default** (2026-10-03, #1159's pre-registered judgement on the same twin, each master sharpened as the pipeline sharpens; in full in "A colour master's finest band", below).
  - **The first run favoured drizzle**, by summed error over bands 1 to 4 and the three colours: 5.79 and 4.58 against the demosaic's 6.31 and 7.05.
  - **That margin was band 1's alone**, and band 1 was broken in both arms: its derived gain (12 to 20) left it worse than the unsharpened stack in every colour, and lifted the CFA's residue into a 2-pixel lattice, which drizzle shows as much as the demosaic does.
  - **With the finest band kept as stacked on a colour master (#1187)**, both arms improve by a third, and drizzle no longer wins on both seeds: 4.49 against the demosaic's 4.37 on seed 1, 4.45 against 4.67 on seed 2.
  - **R5a's band 1 advantage does not survive into the sharpened master.** The default stays the Lanczos-3 demosaic; `planetary stack --drizzle 1` remains for anyone who wants it.

## R6 De-rotation

**Issue:** #815 (planetary-stacking.md's phases 10 and 11, measured here).

- **What:** the phases #815 plans, on R1's geometry.
  - 6a: each frame reprojected to the capture's mid epoch before stacking.
  - 6b: finished stacks and colour channels to a common epoch.
  - Each reprojection runs through the oblate spheroid in longitude, never a flat image rotation.
  - The image's north comes from somewhere other than the limb fit near opposition: its sun side decides north from south, and a week from opposition (a phase of 1.8 degrees) the fit turned it over by 175 degrees between runs of one capture (R5a). The rendered truth matched at both orientations, or the camera's recorded rotation, settles it.
- **Measured:**
  - Two stacks from the two halves of one long run (the 16-minute, 441,558-frame Jupiter run), derotated to one epoch, must agree better than the same pair without derotation.
  - WinJUPOS's own derotated composites of the 2022 captures are the external comparison.
  - What remains after derotation is physics, not error: zonal winds against System III, and the Great Red Spot's drift. It is measured and reported, never fitted away.
- **The user's "measure the bands":** belts are the check on the geometry (R1). The rotation itself comes from the ephemeris, since belts move with their own winds and would bias a rotation fitted to them.
- **Pre-registered:**
  - R1's belt check, moved here with the projection it needs: the belt-edge latitudes on the projected map of the 2022 Jupiter stacks agree with OPAL's within 1 degree, in planetographic latitude.
  - Derotation cuts the half-to-half belt difference RMS by at least half on the 16-minute run.
  - **Added 2026-09-30, before the first pair of 2024-12-15's stacks was compared** (`planetary derotate`, single-file stacks of 3,000 frames each, 6.7 s): without de-rotation the difference grows with the gap (3.3 degrees of rotation at 5.4 minutes, 6.6 at 11, 18.8 at 31); de-rotated, what is left is the two stacks' own noise and seeing, about the same at every gap. So the 11-minute pair meets the half and the 31-minute pair beats it clearly. Jupiter's fastest jet drifts about 0.008 degrees a minute against System III, a quarter of a degree over 31 minutes, too little to show.
  - **Added 2026-09-30, before part 2 (6a) was measured** on a twin or the real run; the unit tests' synthetic captures had been stacked:
    - **The twin**: R5a's colour twin of 12:36:43 (`uc-g4`'s recipe, seeds 1 and 2) with its 3,000 frames spread over 16 minutes (`planetary degrade --span-minutes 16 --truth-at middle`), scored against the truth at its middle; keep 5 %, global, plain correlation, Lanczos-3, demosaiced, green. As taken, the disk's middle moves 2 sub-plane pixels either side of the epoch, so band 3's error rises above 0.5 and band 4's above 0.3 (`uc-g4` itself: 0.35 to 0.37 and 0.17 to 0.18 over the two seeds). Every frame de-rotated, both come back within twice that seed spread: band 3 at most 0.39, band 4 at most 0.20. On `uc-g4` (6.7 s, 0.07 degrees) de-rotated and as taken agree within 0.005 in every band.
    - **The run**: 12:52:23 to 13:08:55, twelve captures and 311,558 frames at one gain, halved at its middle, 8 minutes (5 degrees) between the halves' middles; keep 5 %, global. Each half stacks about 7,800 frames, so its noise is well under part 1's 150-frame pairs' and the rotation dominates: finished stacks carried to one epoch (6b) and every frame carried to the run's middle (6a) each leave at most half the difference as taken (the plan's claim), 6a within a tenth of 6b or better. The whole run stacked with every frame de-rotated has more power than as taken in bands 1 to 3: the same frames and the same noise, and the rotation's smear gone.
    - **North**: the run's first and last quarters agree better with the limb fit's north than turned over, as every pair in part 1 did.
  - The residual drift profile matches the known zonal wind profile's shape.
  - **Added 2026-09-30, before any belt was read** (part 3, `tianwen planetary belts`):
    - **The profile**: a stack's zonal albedo in 0.25-degree bins of planetographic latitude, from the pixels within 40 degrees of its central meridian whose emission cosine is above 0.5, each divided by Minnaert's lighting with the limb fit's k. OPAL's is the zonal mean of the map nearest in time, blurred in latitude by the stack's own limb PSF. A belt edge is an extremum of the profile's latitude derivative (smoothed over 0.75 degrees), between 40 S and 40 N, at least a fifth of the strongest.
    - **The stacks**: 2022-09-03's Red (against OPAL's 2022 F631N map of 12 November, 70 days later); 2022-09-29's 46-minute run and 2022-10-09's 21-minute run, every frame de-rotated (red against F631N; 44 and 34 days); and 2024-12-15's 16-minute run (red against the 20 November 2024 F631N map, green against F502N; 25 days).
    - **The claims**: every edge found in both lies within 1 degree of OPAL's (the plan's), and the best single latitude offset between the two derivative profiles is within 0.5 degrees. Belts move over weeks, so one edge alone beyond a degree is weather as much as geometry; the offset is the geometry's.
  - **Added 2026-09-30, before any drift was read** (part 3, `tianwen planetary drift`), after the first belts (2022-09-03 and 2022-10-09) and before the drift verb had run on anything real:
    - **The measurement**: a run's first and last thirds, each stacked with every frame carried to its own middle, projected onto planetographic latitude and System III longitude at their own instants, and each 0.25-degree row's shift along longitude between them, averaged in 2-degree bands and read as the eastward wind over the time between the thirds' middles.
    - **The truth**: OPAL publishes maps, not winds, so the one published number used is Tollefson et al. 2017 (Icarus 296): the North Temperate Belt jet, the strongest eastward jet, at 23.5 to 24 N planetographic, 144 to 160 m/s against System III. Over 2022-09-29's 46 minutes (thirds' middles about 31 minutes apart) that is about 0.24 degrees of longitude, 0.3 px of an 80 px disk.
    - **The floor**: the red and the green channels read the same winds with their own noise, so half the RMS of their difference over every band is each one's error.
    - **The claims**: on 2022-09-29, if the floor is under 50 m/s, the strongest eastward wind between 15 and 35 N lies within 2 degrees of 24 N and reads 100 to 220 m/s, in both channels; with the floor above 50 m/s the run cannot decide the plan's claim, and says so. On 2024-12-15's 16 minutes (thirds 11 minutes apart, 0.09 degrees at the jet) the floor is above the jet: nothing is claimed there but the floor.

### R6 results, part 1: finished stacks carried to one epoch (6b)

**Measured** (2026-09-30) on 2024-12-15's Uranus-C session: single-file stacks (the first 3,000 frames, keep 5 %, plain correlation, Lanczos-3), each at its file's middle, compared inside 0.9 radii of the later one's disk, each on its own disk level. The pairs were measured again after part 2 found that two stacks of one camera moved onto each other with each its own fitted north are turned by the fits' difference as well; both now take the second's (0.4 degrees apart on the 11-minute pair, more on the short ones), and the table is the second measurement. Part 3, below, has the belt latitudes against OPAL and the drift a night can show.

- **The geometry both ways** (`PlanetaryProjection`): a pixel to the planetographic latitude, west longitude and lighting it sees, and a latitude and longitude back to a pixel. `PlanetaryRender` casts its rays through it, the same arithmetic, so every render is unchanged.
- **A de-rotation carries the ALBEDO** (`PlanetaryDerotation`): each output pixel's latitude and longitude at the target instant, found where they lay at the source instant and sampled there by Lanczos-3, divided by Minnaert's lighting where it was and multiplied by the lighting where it goes, with the limb fit's k. On a map rendered ten minutes apart, 0.0706 RMS falls to 0.00044; carried as brightness, 46 % of it went.
- **A pixel is de-rotated only from a source inside 0.9 radii** (`Derotation.Covered`). Nearer the limb a stack is its seeing-blurred edge, not Minnaert's law, and over 31 minutes the side the rotation turns into view read its sources out there: relit samples reached 195 times the stack's peak and the de-rotation doubled the difference (1.83 of none) before the limit.
- **North is decided by the agreement, and the limb fit's was right on every pair** (`tianwen planetary derotate`); turned over, the planet turns backwards and every pair gets worse (1.23 to 1.59 of none).
- **The pairs**, over the pixels the de-rotation covers:

  | Pair | Apart | Rotation | Not de-rotated | De-rotated | Of none |
  |---|---|---|---|---|---|
  | 13:02:24 and 13:07:47 | 5.38 min | 3.25 deg | 0.01074 | 0.00675 | 0.628 |
  | 12:56:44 and 13:02:24 | 5.67 min | 3.43 deg | 0.01068 | 0.00602 | 0.564 |
  | 12:56:44 and 13:07:47 | 11.05 min | 6.68 deg | 0.01719 | 0.00784 | **0.456** |
  | 12:36:43 and 13:07:47 | 31.06 min | 18.78 deg | 0.02855 | 0.01934 | 0.678 |

  With each stack's own north the first measurement read 0.727, 0.676, 0.463 and 0.677: the short pairs gained most, their fits' difference being the larger share of their rotation.

- **The pre-registered claims:**
  - **The difference without de-rotation grows with the gap**: it does, 0.011 to 0.029.
  - **De-rotated, what is left is the same at every gap**: 0.0060 to 0.0078 for the three pairs that share their camera's settings. The 31-minute pair's 0.019 is not the rotation: its earlier capture was taken at an analogue gain of 215 against 263 (4.8 dB less, its stack peaking at 0.41 of full scale against 0.71) and 2.9 degrees warmer, so the two stacks differ in what the camera made of them.
  - **The 11-minute pair meets the plan's half**: 0.456. **The 31-minute pair beats it clearly: it does not** (0.678), for the camera's reason above; a pair 31 minutes apart at one gain would say more, and this session has none.

### R6 results, part 2: every frame carried to the run's middle (6a)

**Measured** (2026-09-30) on 2024-12-15's 16-minute run at one gain, 12:52:23 to 13:08:55: twelve captures joined in time order (`PlanetaryFrameSequence`), 311,558 frames. Every stack keeps 5 %, global, plain correlation, Lanczos-3. `PlanetaryStackOptions.Derotation` carries each frame to the run's middle, on the global, alignment-point and Bayer drizzle paths; `tianwen planetary stack --derotate` stacks a run so, and `tianwen planetary derotate-run` measures it.

- **How a frame is carried** (`FrameDerotator`): the de-rotation to the epoch is a per-pixel field (`DerotationField`, part 1's rule and arithmetic) beneath the frame's registration in the displacement mesh the stack resamples it by, each sample relit as it lands; alignment points are cut where the rotation and the shift put them, and a drizzle's forward map takes one fixed-point step over the field, each raw sample relit before it is scattered. Every frame is registered against the reference turned to its own instant (every 10 s), so a whole-disk correlation never splits the difference between the belts and the limb.
- **The disk comes from a stack of the best frames as taken, never one frame.** The limb does not turn with the planet, and one 8-bit frame's fit put north anywhere from 260.5 to 268.2 degrees on three of 12:56:44's best frames (a stack of 150: 263.8), which tilts every frame's rotation by the error. It is one cold limb fit a stack, about 2 to 3 s since #1106 ("The limb fit's cost", under R1).
- **North is decided by the capture**, as part 1 decided it by two stacks: the best frames of the run's first and last quarters, the earlier carried to the later's instant both ways round (`PlanetaryNorthDecision`). On a synthetic capture one frame's fit had it turned over.
- **The first pass found two faults**, both fixed before the numbers below. Each half took its north from its own best frame (263.7 and 266.6 degrees), and the halves were moved onto each other with each its own: the 2.9 degrees between them turned the image, and alone put the de-rotated halves 0.018 apart, 1.56 of as taken. Two stacks of one camera now share one north, in this verb and in part 1's.
- **The halves**, split at the run's middle (13:00:39.2) into 131,558 and 180,000 frames, 8.56 minutes apart as taken, over the 5,620 pixels inside 0.9 radii all three ways cover:

  | Halves | Difference | Of as taken |
  |---|---|---|
  | As taken | 0.01176 | 1 |
  | Finished stacks carried to one epoch (6b) | 0.00548 | 0.466 |
  | The same, north turned over | 0.02043 | 1.738 |
  | Every frame carried to the run's middle (6a) | 0.00533 | **0.453** |

- **The whole run**, 15,578 frames, each wavelet band's power inside 0.8 radii with every frame de-rotated against as taken, the same frames and so the same noise: 1.095, 1.037, 1.005, 1.001 and 1.000 in bands 1 to 5. Band 1 is mostly noise at 8 bits, and a resample through a field that varies across the disk smooths the noise a little less than a pure shift, so its 9.5 % is not all detail; bands 2 and 3 are the planet's.
- **The twin**: R5a's colour twin of 12:36:43 with its 3,000 frames spread over 16 minutes (`planetary degrade --span-minutes 16 --truth-at middle`), and R5a's own at 6.7 s as the control; green's error by band against the truth, global, demosaiced:

  | Twin | Stacked | Band 1 | Band 2 | Band 3 | Band 4 |
  |---|---|---|---|---|---|
  | 16 min, seed 1 | as taken | 0.884 | 0.631 | 0.366 | 0.173 |
  | | de-rotated | 0.871 | 0.618 | 0.362 | 0.173 |
  | 16 min, seed 2 | as taken | 0.861 | 0.587 | 0.337 | 0.165 |
  | | de-rotated | 0.853 | 0.579 | 0.335 | 0.165 |
  | 6.7 s, seed 1 | either | 0.875 | 0.622 | 0.365 | 0.177 |
  | 6.7 s, seed 2 | either | 0.857 | 0.590 | 0.349 | 0.172 |

  The alignment points and the drizzle move the same way, by the same amounts (bands 1 and 2 down 0.007 to 0.013 in all eight, band 3 down 0.002 to 0.005, bands 4 and 5 within 0.001). The twin does turn: its halves, 75 frames each, differ by 0.013 and 0.011 as taken, and north turned over puts them 1.68 and 1.84 of that apart. Against this seeing its turn costs little.
- **The pre-registered claims:**
  - **The twin as taken, band 3 above 0.5 and band 4 above 0.3: it is not** (0.34 to 0.37, and 0.17): the prediction was wrong, and the twin says why. Sixteen minutes smear the middle of the disk by about 4 sensor pixels, but the stacks sit 0.067 RMS from a diffraction-limited truth, most of it the seeing's blur, and the rotation changes a stack by 0.006.
  - **The twin de-rotated, band 3 at most 0.39 and band 4 at most 0.20**: it is, and a little better than as taken in bands 1 to 3.
  - **On `uc-g4` (6.7 s), de-rotated and as taken within 0.005 in every band**: within 0.001.
  - **The run's halves, 6b and 6a each at most half of as taken**: 0.466 and 0.453. **6a within a tenth of 6b or better**: better, by 3 %.
  - **The whole run de-rotated has more power in bands 1 to 3**: it does (1.095, 1.037, 1.005).
  - **North, the quarters agreeing better with the limb fit's than turned over**: they do, in both halves and the whole run (0.0087 against 0.0181, 0.0047 against 0.0172, 0.0124 against 0.0279), all at 264.1 degrees.

### R6 results, part 3: the belts against OPAL, and what a night's drift can show

**Measured** (2026-09-30). `tianwen planetary belts` stacks a capture, or a run with every frame de-rotated, reads its zonal profile (`PlanetaryBelts`) and compares its belts' edges with OPAL's, blurred by the stack's own limb PSF. `tianwen planetary drift` stacks a run's first and last thirds, each carried to its own middle, projects both onto planetographic latitude and System III longitude (`PlanetaryZonalDrift`) and reads each band's shift between them as a wind. Two options measure the measurement: `--truth` renders OPAL's map, still, at both stacks' disks and instants and reads it the same way, and `--same-instant` stacks the captures beginning in the run's middle third alternately, both carried to one instant. Every stack keeps 5 %, global, plain correlation, Lanczos-3.

- **The belts**, stack minus OPAL in planetographic degrees (SEB and NEB are the South and North Equatorial Belts, s and n their south and north edges; a dash where the stack has no edge of the same sense within 4 degrees):

  | Stack | OPAL map, days after | Offset | SEB s | SEB n | NEB s | NEB n | 33 to 34 N | Within 1 deg |
  |---|---|---|---|---|---|---|---|---|
  | 2022-09-03 red, one capture, 12,990 frames | F631N, 70 | +0.18 | +1.16 | +0.24 | +0.18 | -0.47 | +0.92 | 4 of 8 |
  | 2022-09-29 red, 46 min, 540,651 frames | F631N, 44 | **+0.55** | -0.97 | +0.71 | +0.97 | +0.62 | - | 4 of 5 |
  | 2022-09-29 green | F502N, 44 | +0.08 | -1.02 | +1.74 | +0.52 | -0.19 | -0.85 | 3 of 5 |
  | 2022-10-09 red, 21 min, 147,032 frames | F631N, 34 | -0.37 | -0.34 | +1.93 | -1.54 | -0.38 | - | 2 of 5 |
  | 2024-12-15 red, 16 min, 311,558 frames | F631N, 25 | +0.00 | -0.33 | +2.59 | +0.07 | -0.44 | +0.23 | 5 of 6 |
  | 2024-12-15 green | F502N, 25 | -0.25 | -0.88 | +1.17 | -0.49 | -0.68 | +0.24 | 4 of 6 |

  2022-09-03's stack, the sharpest (a limb PSF of 1.84 degrees against 2.3 to 3.0), is not de-rotated; north is the end of its axis the map correlates with (0.852 against 0.217 turned over), and its map shows three weaker edges it does not (31 S, 25 S and 12 S). In 2024 the NEB's north edge lies at 20.8 N, and the map has an edge at 27 S (red +0.04, green none). 2022-09-29's green is beside the plan's list: the same frames read against the other filter's map.
- **The pre-registered claims:**
  - **The best single offset within 0.5 degrees**: five stacks of six (0.00 to 0.37). 2022-09-29's red misses at +0.55, and its green, the same frames, reads +0.08. The projection puts a latitude where the planet does to about half a degree.
  - **Every edge within 1 degree of OPAL's: in no stack.** One edge carries most of the miss. The SEB's north edge, which faces the equator, lies north of OPAL's in all six stacks (+0.24 to +2.59). The SEB's south edge lies south in five (-0.33 to -1.02), so in five of the six the stack's SEB is 1.7 to 2.9 degrees wider than OPAL's. The exception is 2022-09-03, the one capture not de-rotated and 70 days from its map, where the SEB is 0.9 narrower.
- **Why is not settled.** Three candidates:
  - The belts change over the 25 to 70 days between a stack and its map.
  - OPAL's zonal mean covers every longitude, where a stack sees 80 degrees of them.
  - Every stack shows every edge weaker than its map, at 0.24 to 0.91 of the map's slope (the SEB's north edge 0.24 to 0.73). So the stacks' blur is wider than the limb PSF the map was blurred by, and a wider blur moves a weak edge further than a strong one. R7 measures that blur, and re-reading these belts with it is added to R7's claims.
- **The drift**: RMS over the 2-degree bands within 30 degrees of the equator, in pixels along a circle of latitude on the disk and as a wind. Nothing here is noise in the ordinary sense, and nothing is the planet: the twins turn with System III alone, with no wind at all.

  | Stacks compared | Frames | Apart | Red | Green | The still map |
  |---|---|---|---|---|---|
  | 2022-09-29, first and last thirds | 6,759 and 10,890 | 33.3 min | 0.47 px, 274 m/s | 0.39 px, 229 m/s | 70 m/s |
  | 2022-09-29, alternate captures of the middle third, at one instant | 5,260 and 4,505 | none | 0.24 px | 0.19 px | 0.29 deg |
  | 2024-12-15, first and last thirds | 3,578 and 6,173 | 11.0 min | 0.50 px, 1,130 m/s | 0.30 px, 669 m/s | 92 m/s |
  | R6 part 2's 16-minute twins, first and last thirds, seeds 1 and 2 | 50 and 50 | 10.7 min | | 0.45 and 0.44 px, 1,050 and 1,037 m/s | 90 and 80 m/s |

  The North Temperate Belt's jet, 150 m/s at 24 N, moves 0.26 px on 2022-09-29's disk over its 33 minutes and 0.07 px on 2024-12-15's over 11.
- **The pre-registered claims:**
  - **2022-09-29, with its floor under 50 m/s, the strongest eastward wind between 15 and 35 N within 2 degrees of 24 N at 100 to 220 m/s in both channels.** The floor, half the RMS of red less green over every band, is 69 m/s (58 within 30 degrees): above 50, so by its own rule the run cannot decide the claim, and says so. For what it is worth, that wind reads 525 m/s at 28.9 N in red and 544 at 26.9 N in green.
  - **2024-12-15, the floor above the jet**: 501 m/s over every band, as predicted.
- **The floor misses the error, and the error is the stacks'.** 2022-09-29's red and green agree to 58 m/s, and both read the equator at -315 to -514 m/s, where the Equatorial Zone blows about 100 m/s EASTWARD. The error is achromatic, which a red-green difference cannot see. Where it comes from:
  - **Not the projection or the correlation**: OPAL's map, still, reads 70 m/s over the same bands, about 0 at the equator.
  - **The stacks themselves**: two stacks of different captures carried to ONE instant already disagree by 0.19 to 0.24 px, both channels alike (0.42 and 0.37 px at 13 N). By 33 minutes apart that is 0.39 to 0.47 px, and the twins, a planet with no wind at all, read 0.45 px at 11 minutes.
  - **Weak texture adds more**: where a row has little of it (20 to 40 N, and south of 37 S), the still map itself reads up to 0.9 degree, and the correlation's peak there is set by whatever small difference the two images have.
  - So two stacks of one night differ in their local geometry by about half a pixel, more than a jet moves over any run in this corpus. A wind is read from features' longitudes over days to months (WinJUPOS's drift charts); this plan does not measure winds.
- **The plan's other R6 claims.** "The residual drift profile matches the known zonal wind profile's shape" is not decided by these captures, for the reason above. WinJUPOS's only de-rotated images on disk are 2022-09-03's LRGB composites: four channel stacks over 4.6 minutes, each coloured under L's luminance, so a difference channel by channel would measure the composition, not the de-rotation. The geometry a de-rotation rests on, the central meridians and the disk, was checked against WinJUPOS in R1 (within 0.019 degree).

## R7 The blur, measured twice, and its inverse

**Issue:** #1054.

- **First principles:** a stack is the true scene convolved with a residual blur (seeing left after selection and dewarp, the optics, the resampling). The user's idea measures that blur from the lucky frames: the sharpest frames, dewarped, carry less of it, so the kernel `K` with `stack = K * lucky` is the stack's extra blur. It is estimated as a cross-spectrum over many patches, `K(f) = S_stack(f) S_lucky*(f) / (|S_lucky(f)|^2 + noise)`, radially averaged. This is a single-kernel case of multi-frame blind deconvolution (Hirsch et al. 2011, MOMFBD).
- **Measured twice, independently:**
  - (a) The lucky-against-stack kernel above.
  - (b) The limb's edge spread function: the disk's outer edge, modelled with its limb darkening and convolved with a PSF, fitted to the stack. This is the planetary slanted edge.
  - Where a Galilean moon is in the field, its known disk (from the ephemeris) is a third probe.
  - On the synthetic captures the true residual kernel is known.
- **The inverse:**
  - Richardson-Lucy and Wiener with the measured kernel, capped at the diffraction cutoff.
  - Scored against T1 with R3's fidelity, ringing and fabrication metrics.
  - The ceiling is the RL oracle with the TRUE kernel: a result beating it is fabricating.
- **Pre-registered:**
  - The two kernel estimates agree within 10 % in FWHM on the real captures, and each lies within 10 % of the true kernel on the synthetic ones.
  - RL with the measured kernel reaches at least 80 % of the oracle's per-band gain without failing the ringing gate.
  - Kill line: estimates that disagree mean the model of one probe is wrong. The deep-sky deconvolver's tolerance was measured at about 10 % (E7.1), which is why the kernel must be measured, not guessed.

### R7 revised before measurement: a static blur cancels out of a ratio of frames

**Issue:** #1084. Revised 2026-09-30, before either probe was run, from theme C of the literature (`docs/architecture/planetary-literature.md`).

- **Why the first pre-registration cannot hold.** If a frame is S T_i O, a static blur S and a varying T_i, then the lucky frames against the stack are T_lucky / mean T: S has cancelled. Probe (a) therefore sees only the stack's EXTRA blur over its lucky frames, while probe (b), the limb, sees the total, the still layer and the scatter the twin says dominate. The real capture's lucky tenth is only 1 % narrower at the limb than every frame (7.28 px against 7.37). The two cannot agree within 10 %, whatever the kernels.
- **Measured three ways instead:**
  - the spectral ratio, abs(mean F)^2 / mean abs(F)^2 over the frames (von der Luehe 1984), which gives r0 of the varying air from the resolved disk, truth-free and blind to the static part as (a) is;
  - (a), the lucky frames against the stack, the stack's extra blur;
  - (b), a joint fit of the limb AND the halo, the total: fitted apart they trade the core against the wing (Wedemeyer-Boehm 2008, Hinode's PSF from a Mercury transit). The twin's scatter has the transfer exp(-2 pi a f) with a = 10 px, which lifts bands 1 to 3 by only 1.053 once inverted.
- **Pre-registered, replacing the agreement above:**
  - the spectral ratio's r0 matches the twin's free air (8.5 cm at 500 nm) within 15 % and ignores the still layer;
  - (a)'s width is under 0.3 of (b)'s on the twin and the real capture;
  - (b) composed from (a), the still layer and the scatter matches the twin's true kernel within 10 %, and on the real capture (b) is the kernel R7's inverse uses.
  - The oracle ceiling and the ringing gate stand as written.
  - **Added 2026-09-30, before part 1 (the spectral ratio) was built or measured** (`tianwen planetary spectral-ratio`):
    - **The measurement**: every frame registered by a plain correlation against the capture's sharpest, a window about the disk tapered to the sky, and each ring's ratio of the frames' mean spectrum squared (from the cross-frame terms alone, so the noise drops out of it) to their mean power less the camera's noise.
    - **The theory**: the same ratio of the twin's own seeing model (`planetary degrade`'s screens, exposure and pupil, one code for both), with the free air alone, its r0 fitted over the rings where the frames' power is at least four times the noise.
    - **The claims**:
      - On the calibrated twin (`red-3k-final`: 3,000 frames, free air 8.5 cm at 500 nm, a still layer of 2.7 cm, no warp): 8.5 cm within 15 % (7.2 to 9.8).
      - The same twin made without its still layer: within 5 % of the first.
      - On the real capture it was calibrated on (2022-09-03's Red, the same 3,000 frames): within 20 % of 8.5 cm (6.8 to 10.2), the twin's calibration being right.
      - The twin with its warp calibrated (`c065l10`, 0.65 px) is measured to show what an uncorrected warp costs the ratio, and nothing is claimed for it.
    - **Added 2026-10-01, after the claims above failed and the method was corrected on the twins, before the corrected method was run on the real capture**. The sky's noise now comes from its own pixels' spread from frame to frame, and the fit may take a warp's factor exp(-4 pi^2 s^2 f^2).
      - The twins, where the truth is known:
        - the one without its still layer reads 8.99 cm;
        - the calibrated one reads 9.06 with the still layer in the theory, and 5.71 without it;
        - the warped one cannot tell its warp from the seeing: fitting both takes r0 to the grid's end and the warp to 0.74 px.
      - Predicted for 2022-09-03's Red:
        - its corrected ratio lies within 0.03 of the warped twin's at every ring fitted, the two sharing their warp by R5's calibration;
        - fitting seeing and warp together is as degenerate there, so no r0 is claimed for the real capture.
  - **Added 2026-09-30 from R6 part 3, before either probe was run**: R6's belts re-read against OPAL blurred by (b) instead of the limb fit's PSF bring the SEB's north edge within 1 degree of OPAL's in at least four of R6's six stacks. If they do not, the edge's miss is not the blur, and the belts' own change over weeks is what is left.
  - **Added 2026-10-01, before part 2 (probes (a) and (b)) was built or measured** (`tianwen planetary blur`):
    - **The stacks**: each capture's 3,000 frames graded by the gradient (R4; the Laplacian ranks 8-bit frames near chance, so its best are not the lucky ones), stacked global, plain, Lanczos-3.
      - The lucky frames are the best 1 %, split alternately by rank into two halves, L1 and L2.
      - The stack, S, is the frames ranked 1 to 5 %, so no frame of S is lucky and the noise of neither enters the other's cross terms.
    - **Probe (a)**: in each a trous band inside 0.9 radii, S's transfer over the lucky frames', the cross term of S with L1 over that of L1 with L2 (all three registered onto S, normalised).
    - **Probe (b)**: the limb fit on S, its core and its Gaussian halo fitted together (R1's fit), read as band transfers by blurring the twin's truth with that PSF.
    - **The truth**, on the twins: S's transfer against its truth in each band (R3's fidelity).
    - A kernel's **width** is the Gaussian sigma whose band transfers fit its own best.
    - **The claims**, on the calibrated twin (`red-3k-final`), the warped one (`c065l10`) and 2022-09-03's Red:
      - (a)'s width is under 0.3 of (b)'s, on all three.
      - On the twins, (b)'s transfer lies within 10 % of the truth's in bands 1 to 4. The plan's "(b) composed from (a), the still layer and the scatter" is read on the twins as: the lucky frames' own transfer against the truth, times (a), within 10 % of S's against the truth in bands 1 to 4. The still layer and the scatter are what the lucky frames' own kernel holds.
  - **Added 2026-10-01, after part 2 found (b)'s halo at its bound, before part 3's kernel was built or measured** (`tianwen planetary blur`, again):
    - **The kernel**:
      - The limb fit's geometry is kept: centre, radius, axis, limb darkening and zonal albedo, rendered sharp by the fit's own model.
      - The blur is refitted with a Gaussian core CONVOLVED with the scatter's shape, a delta and a wing (1 + (r/a)^2)^(-3/2): transfer exp(-2 pi^2 s^2 f^2) ((1 - h) + h exp(-2 pi a f)).
      - It is fitted over 0.8 to 2 radii, where the scattered light shows in the sky and the limb fit's annulus stopped at 1.2.
    - **The claims**:
      - On both twins, its band transfers lie within 10 % of the truth's in bands 1 to 4, where (b)'s missed by 17 to 39 % in bands 1 and 2.
      - On 2022-09-03's Red it is reported, the kernel the inverse will use.
  - **Added 2026-10-01, before part 4 (the inverse) was built or measured** (`tianwen planetary inverse`), after part 3 found that a limb kernel is the total blur, diffraction included:
    - **The stack**: 2022-09-03's calibrated twin, its 3,000 frames graded by the gradient, the best 5 % stacked global, plain, Lanczos-3, normalised and registered onto the truth.
    - **The kernels**, each an isotropic transfer on the grid:
      - the oracle: the stack's own transfer against the truth, ring by ring (the cross spectrum over the truth's power, which the stack's noise leaves unbiased);
      - the measured: part 3's (b') divided by the pupil's own diffraction transfer, and (b) the same way beside it.
    - **The inverse**: Richardson-Lucy in the Fourier domain, up to 40 iterations with each kernel. The oracle's count is where its fidelity error, summed over bands 1 to 4, is least, and every measured kernel is read at that count.
    - **The claim**, R7's: RL with (b') reaches at least 80 % of the oracle's gain in each of bands 1 to 4, a band's gain being what its transfer rises by over the stack's, without failing the ringing gate.
      - The gate: a limb undershoot (R3) no deeper than the oracle's by more than a quarter, and under 0.05 of the disk.
      - R3's fabrication metric cannot be read here: the cutoff lies past Nyquist.
    - **Reported beside it**: (b) the same way; a Wiener filter with (b') at the band 3 transfer the oracle's RL reaches; and on 2022-09-03's Red, RL with its (b') at the oracle's count, its undershoot the one truth-free check.

### R7 results, part 1: the spectral ratio

**Measured** (2026-09-30 and 10-01) with `tianwen planetary spectral-ratio` (`PlanetarySpectralRatio`), each capture's first 3,000 frames.
- **The measurement**: every frame registered plain against the mean of all of them, where the pre-registration said the sharpest frame (an 8-bit frame is too noisy a reference, R5). Then a 256 px window about the disk, tapered to the sky, and ring by ring the frames' mean spectrum squared, from their cross terms, over their mean power less the noise.
- **The theory**: the twin's own seeing (`SeeingPsfSequence`), each PSF registered on its centroid. `planetary degrade` now makes its frames through that same class; a 128-frame twin with the still layer, warp and scatter on came out byte for byte the same.
- **The fit**: r0, over the rings whose power is four times the noise.

- **As pre-registered** (the camera model's noise, the free air alone):

  | Capture | Ratio at 0.10 c/px | Fitted r0 at 500 nm |
  |---|---|---|
  | Calibrated twin (free air 8.5 cm, still layer 2.7 cm) | 1.02 | 40 cm, the grid's end |
  | The same without its still layer | 1.01 | 40 cm |
  | The calibrated twin with its warp (0.65 px) | 0.83 | 2.67 cm |
  | 2022-09-03's Red | 0.85 | 2.57 cm (2.98 with the still layer in the theory) |

  **All three claims fail.** The ratios say why:
  - Over one on the unwarped twins: the noise was taken off 20 % too high. The camera model gave an 8-bit sky the rounding's twelfth of an ADU squared, but 2022-09-03's sky rounds to one value nine times in ten and spreads half as much, and the sky is 88 % of the window.
  - The rings above the noise end at 0.12 to 0.16 cycles a pixel, where 8.5 cm lowers the ratio only to 0.98.
  - A warp the registration leaves takes the ratio down by its own factor.
- **Corrected, on the twins first** (the sky's noise from its pixels' own spread from frame to frame, and the fit free to take a warp's factor exp(-4 pi^2 s^2 f^2)). The real capture's prediction was then added before it was run. r0 at 500 nm, and the warp per axis:

  | Capture | Free air alone | Free air and warp | Still layer in the theory | Still layer and warp |
  |---|---|---|---|---|
  | Calibrated twin | 5.71 cm | 5.84 cm, 0.05 px | **9.06 cm** | 9.70 cm, 0.06 px |
  | Without its still layer | **8.99 cm** | 9.85 cm, 0.06 px | 22.3 cm | 29.8 cm, 0.07 px |
  | With its warp (0.65 px) | 2.54 cm | 40 cm (the end), 0.74 px | 2.98 cm | 40 cm, 0.74 px |
  | 2022-09-03's Red | 2.45 cm | 3.08 cm, 0.56 px | 2.82 cm | 3.85 cm, 0.58 px |

- **What it found:**
  - **The ratio sees the still layer**, which the pre-registration said it ignores. A still PHASE in the pupil adds to the air's before the PSF forms, so it is not a static blur S multiplying each frame's transfer, and it does not cancel. Only a static convolution does: the scatter, the pixel. With the still layer left out of the theory the calibrated twin reads 5.71 cm; with it, 9.06.
  - **The warp cannot be told from the seeing over the band the noise leaves** (to 0.12 cycles a pixel on these 8-bit frames). Fitting both on the warped twin takes r0 to the grid's end and puts all of the fall in a warp of 0.74 px, against a true 0.65.
  - **The real capture is not the warped twin.** Its corrected ratio stands 0.04 to 0.11 above the twin's between 0.04 and 0.09 cycles a pixel and falls later (the pre-registered 0.03 fails). The twin's warp, a field correlated over 10 px, moves detail at scales of 10 to 25 px more than the real capture's does. The ratio cannot say whether the difference is in the warp's spectrum or in the seeing.
  - So **no r0 is claimed for the real capture**. The spectral ratio measures the free air only on frames whose warp is followed, which R5 found this capture's is not, or on a capture without one.

### R7 results, part 2: the lucky frames against the stack, and the limb's kernel

**Measured** (2026-10-01) with `tianwen planetary blur`, each capture's first 3,000 frames graded by the gradient. The lucky 30 are split into two halves of 15, and the stack is the next 120 (global, plain, Lanczos-3). Band transfers are read inside 0.9 radii, in R3's bands.

| | Calibrated twin | Warped twin | 2022-09-03's Red |
|---|---|---|---|
| The limb fit on the stack | core 0.96 px, halo 49.9 % of 4.65 px | core 1.19 px, halo 49.9 % of 4.66 px | core 1.19 px, halo 49.9 % of 4.48 px |
| (a)'s width | 0.371 px | 0.332 px | 0.432 px |
| (b)'s width | 2.027 px | 2.303 px | 2.530 px |
| (a) over (b) | **0.183** | **0.144** | **0.171** |
| The true kernel's width | 1.362 px | 1.733 px | |

| Band | (a), twin / warped / real | (b) over the truth, twin / warped | The lucky frames' own times (a), over the truth |
|---|---|---|---|
| 1 | 0.953 / 0.985 / 0.919 | **0.610** / **0.675** | 1.029 / 1.025 |
| 2 | 0.983 / 0.978 / 0.993 | **0.827** / **0.834** | 1.008 / 0.998 |
| 3 | 0.997 / 0.991 / 1.001 | 0.935 / 0.929 | 1.002 / 0.999 |
| 4 | 0.999 / 0.998 / 1.000 | 0.988 / 0.985 | 1.000 / 1.002 |

- **The pre-registered claims:**
  - **(a)'s width under 0.3 of (b)'s: it is, on all three** (0.14 to 0.18). The stack of the frames ranked 1 to 5 % is blurrier than its lucky frames by 0.33 to 0.43 px of equivalent Gaussian, and within 2.5 % of them from band 2 on. The lucky frames' own blur is nearly all of the stack's.
  - **(b) within 10 % of the truth in bands 1 to 4: it is not.** In bands 1 and 2 it reads 0.61 to 0.83 of the true transfer; in bands 3 and 4 it holds (0.93 to 0.99).
    - The limb fit's halo sits at its model's bound on all three captures: 49.9 % of the light, the most its two Gaussians allow.
    - The edge wants more of the light in the wing than the model can put there, so the kernel reads the fine bands blurred by 17 to 39 % more than they are.
    - Its equivalent Gaussian is 1.5 and 1.3 times the truth's.
  - **The lucky frames' own transfer times (a), within 10 % of the stack's: it is, within 3 % in every band on both twins.** The stack's blur is the lucky frames' own blur, with the still layer and the scatter inside it, plus (a)'s small remainder.
- **What it leaves the inverse**: taken as fitted, (b) would boost bands 1 and 2 by 1.2 to 1.6 times more than the blur calls for. The twin's scatter follows (1 + (r/a)^2)^(-3/2), which no pair of Gaussians follows. So part 3 fits the limb's kernel with a wing it can widen, checks it on the twins the same way, and only then inverts.

### R7 results, part 3: the limb reads the total blur, diffraction included

**Measured** (2026-10-01) with `tianwen planetary blur` on part 2's stacks.
- **(b')** is `PlanetaryLimbKernel`: the limb fit's geometry kept and rendered sharp by the fit's own model (`PlanetaryLimbFit.SharpModel`), and the blur refitted over 0.8 to 2 radii as a Gaussian core convolved with a delta and the scatter's wing.
- The fit recovers a known kernel of that shape: a 1.1 px core and 12 % in a 9 px wing came back as 1.105 px and 12.0 % in 8.74 px.

| | Calibrated twin | Warped twin | 2022-09-03's Red |
|---|---|---|---|
| (b'): core, and the wing's share and scale | 1.09 px, 83 % at 1.43 px | 1.47 px, 81 % at 1.39 px | 1.64 px, 78 % at 1.18 px |
| (b') over the truth, bands 1 to 4 | 0.40, 0.76, 0.91, 0.94 | 0.43, 0.75, 0.90, 0.94 | |

- **The pre-registered claim, (b') within 10 % of the truth in bands 1 to 4: it is not**, and it reads worse than (b). The fit did not use its wing for a wide scatter: it put four fifths of the light in a wing of a = 1.4 px, a second core.
- **Why both kernels miss, found afterwards.**
  - The twin's truth is rendered through the telescope's diffraction limit, while a limb kernel is fitted against a sharp disk. So the kernel is the stack's TOTAL blur, and the truth's transfer leaves the diffraction out. The comparison the claims set up was between two different things.
  - Rendered again without diffraction (`planetary blur --map`), the same scene gives the stack's total true transfer, and diffraction's own is 0.546, 0.822, 0.946 and 0.984 in bands 1 to 4.

  | Band | Total true, twin / warped | (b) over the total | (b') over the total |
  |---|---|---|---|
  | 1 | 0.188 / 0.118 | 1.22 / 1.47 | 0.81 / 0.94 |
  | 2 | 0.475 / 0.430 | 1.04 / 1.06 | 0.95 / 0.95 |
  | 3 | 0.765 / 0.760 | 0.99 / 0.99 | 0.97 / 0.96 |
  | 4 | 0.920 / 0.921 | 1.01 / 1.00 | 0.95 / 0.95 |

  Against the total, both kernels read bands 2 to 4 within 6 % on both twins. Band 1 is where they part: (b) 22 to 47 % too sharp, (b') 6 to 19 % too blurred. So what the limb measures is the total blur, and a kernel for restoring toward the diffraction limit is the limb's divided by the pupil's own transfer, which is known.
- **R6's belts re-read with (b), as R6 part 3 asked** (`tianwen planetary belts --kernel limb`: OPAL's map blurred by the limb fit's core AND halo, where R6 took the core alone). The SEB's north edge, stack minus OPAL:

  | Stack | R6, the core alone | R7, the core and the halo |
  |---|---|---|
  | 2022-09-03 red | +0.24 | +0.36 |
  | 2022-09-29 red | +0.71 | +0.72 |
  | 2022-09-29 green | +1.74 | +1.75 |
  | 2022-10-09 red | +1.93 | +1.93 |
  | 2024-12-15 red | +2.59 | +2.59 |
  | 2024-12-15 green | +1.17 | +1.17 |

  **The claim, within 1 degree in at least four of the six: two**, as before.
  - On five stacks the halo the limb fit finds is 49 to 56 degrees of latitude wide, which only lowers the map's contrast and moves no edge.
  - So by the claim's own terms the edge's miss is not the blur the limb sees, and the belts' own change over the weeks between a capture and its map is what is left.

### R7 results, part 4: the inverse with the measured kernel

**Measured** (2026-10-01) with `tianwen planetary inverse` (`PlanetaryInverse`).
- **The stack**: each capture's best 150 of 3,000 frames by the gradient, stacked global, plain, Lanczos-3, registered onto the truth.
- **The kernels**:
  - the oracle, read ring by ring against the truth;
  - (b') and (b), each divided by the Newtonian pupil's own transfer at 650 nm, kept at most one and zero past the cutoff.
  - `PlanetaryInverse.Diffraction` gives a clear pupil 0.395 at half its cutoff, where the textbook gives 0.391.
- **The inverse**: Richardson-Lucy in the Fourier domain, every kernel read at the count where the oracle's error, summed over bands 1 to 4, is least: 8 steps of 40 on the calibrated twin, 9 on the warped one.

| The kernel at 0.1, 0.2, 0.3 cycles a pixel | Calibrated twin | Warped twin | 2022-09-03's Red |
|---|---|---|---|
| The oracle | 0.54, 0.37, 0.28 | 0.50, 0.26, 0.11 | |
| (b') over diffraction | 0.48, 0.18, 0.05 | 0.42, 0.09, 0.01 | 0.43, 0.08, 0.01 |
| (b) over diffraction | 0.51, 0.36, 0.19 | 0.46, 0.25, 0.08 | 0.47, 0.26, 0.09 |

Band transfers against the truth, the calibrated twin / the warped one:

| Band | The stack | RL, the oracle | RL, (b') | RL, (b) | Wiener, (b') |
|---|---|---|---|---|---|
| 1 | 0.383 / 0.259 | 0.788 / 0.533 | 0.708 / 0.472 | 0.755 / 0.520 | 1.347 / 0.677 |
| 2 | 0.601 / 0.550 | 0.991 / 0.930 | 1.029 / 0.961 | 0.995 / 0.944 | 1.186 / 1.094 |
| 3 | 0.815 / 0.811 | 1.028 / 1.025 | 1.040 / 1.052 | 1.024 / 1.031 | 1.028 / 1.025 |
| 4 | 0.936 / 0.938 | 1.018 / 1.016 | 1.040 / 1.041 | 0.990 / 0.993 | 1.032 / 1.024 |
| Of the oracle's gain, bands 1 to 4 | | 1 | 0.80, 1.10, 1.06, 1.27 / 0.78, 1.08, 1.13, 1.32 | 0.92, 1.01, 0.98, 0.66 / 0.95, 1.04, 1.03, 0.71 | |
| Error, bands 1 to 4 (calibrated twin) | | 0.472, 0.114, 0.038, 0.020 | 0.463, 0.131, 0.048, 0.041 | 0.420, 0.128, 0.057, 0.022 | 0.762, 0.312, 0.046, 0.034 |
| The limb's undershoot | 0.0000 / 0.0000 | 0.0011 / 0.0010 | 0.0084 / 0.0076 | 0.0000 / 0.0000 | 0.0082 / 0.0075 |

The Wiener filter is set to the band 3 transfer the oracle's RL reaches (noise-to-signal 0.0077 and 0.0145).

- **The claim, RL with (b') at 80 % of the oracle's gain in each of bands 1 to 4 without failing the ringing gate: it fails, on the gate on both twins and in band 1 on the warped one.**
  - Band 1 reaches 0.80 and 0.78 of the oracle's gain.
  - Bands 2 to 4 overshoot: 1.06 to 1.32 of the oracle's gain, transfers of 1.03 to 1.05, past the truth.
    - Part 3 read (b') 5 % too blurred in bands 2 to 4 against the total, and a restoration by it lands about that far past the truth.
    - This is the deep-sky deconvolver's tolerance (about 10 %, E7.1) seen from the other side: a kernel too wide by a few percent restores past the truth by as much.
    - Band 4's error doubles (0.041 against 0.020).
  - The gate: the limb's undershoot is 0.0084 and 0.0076, 7.6 times the oracle's, against a quarter more allowed. It is under 0.05, below 1 % of the disk.
- **Reported beside it:**
  - **(b) passes the gate** (no undershoot) and reaches 0.92 to 1.04 of the oracle's gain in bands 1 to 3, but 0.66 and 0.71 in band 4.
    - Band 4's gain is a ratio of small numbers: the oracle's own RL ends 1.8 % past the truth there and (b) 1 % short of it.
    - (b)'s band 1 error is the lowest of the three (0.420 against the oracle's 0.472). RL with the true kernel, at the count that is best summed over the bands, raises band 1's noise the most, so the oracle is a ceiling on the gain, not on each band's error.
  - **Wiener with (b')**, at the oracle's band 3, takes band 1 to 1.35 on the calibrated twin: a flat noise-to-signal lifts the finest band's noise past the truth (error 0.762), and its undershoot is the same as RL's with (b').
  - **2022-09-03's Red**, RL with its (b') at 8 steps: core 1.58 px, 78.5 % in a 1.18 px wing. It lifts bands 1 to 4 by 1.58, 1.51, 1.24 and 1.09 over the stack, and the limb's undershoot from 0 to 0.0048, less than on either twin.
  - **No Galilean moon is in this capture's 800 x 600 field**: nothing past 1.6 radii stands more than 3 ADU over the sky in a mean of 200 frames, where the disk peaks at 75. The plan's third probe has no capture here (#1120). **Wrong** (R8 follow-up 4): Europa, Ganymede and Io are all in it, 1.95, 3.52 and 5.10 radii out.
- **What it found:**
  - **The finest band is the kernel's MODEL, not the data's.**
    - At 0.3 cycles a pixel the true kernel over diffraction passes 0.28 on the calibrated twin. (b') passes 0.05 there, and (b) 0.19.
    - A Gaussian core falls as exp(-f^2), and both models put one there; the stack's own blur falls more slowly.
    - The edge fixes the kernel where it carries signal (bands 2 to 4, part 3) and the model's shape extrapolates the rest.
  - **At a fixed count, RL restores a low transfer slowly.** (b') is the lowest kernel in band 1 and restores it the least. The count acts as a filter on the kernel itself, so a kernel too low in a band under-restores it rather than ringing there. The ringing came from bands 2 to 4, restored past the truth.
- **What it leaves:**
  - R7's inverse with the measured kernel falls short of its claim. The limb gives the stack's blur within about 5 % in bands 2 to 4, an inverse with it overshoots them by as much, and band 1's transfer is what no edge model here constrains.
  - R8 (#1055) takes H per band: from the limb over diffraction in bands 2 to 4, while band 1's is the open term. The oracle's 0.28 against the models' 0.05 to 0.19 at 0.3 cycles a pixel is its size, and a near-point probe (#1120) is how it could be measured.

### R7a A ghost in the camera train, fitted and subtracted

**Issues:** #1061; the check at the telescope, #1062 (bench).

- **Found 2026-09-29** in the halos R1's spider test was measured in: the ASI290MM mono stacks of 2022-09-03 carry a faint, sharp-edged, lopsided shell around Jupiter, not aligned with the belts. What is known:
  - **It is in the raw frames, not the stacking.** Re-stacked on each frame's disk centroid it is unchanged, and the user has seen such shells in AutoStakkert's stacks.
  - **It rides with Jupiter.** The planet drifted about 100 px across the sensor during the luminance capture and the shell stays sharp in a stack aligned on the planet. So it is Jupiter's own light, not stray light through the open truss, which would stay put on the sensor.
  - **It depends on the filter:** strongest in L, clear in R, faint in G and B. A collimation error in the mirrors would look the same through every filter.
  - **Only this camera has shown it so far.** The ASI462MC and Uranus-C Jupiter stacks have round halos. The same ASI290MM's Venus of 2023-06-12 shows an offset copy of the planet. Nothing permanent in the telescope is the difference: the Uranus-C night of 2024-12-15 is the same Newtonian at the same prime focus (its spider reads 16 to 34 in R1, at 0.49 to 0.51"/px), and shows no shell. What changes from night to night, its collimation, remains (below). The fit decides, since a median of the sky by distance from the limb cannot, the seeing halo and the image scale changing from night to night.
  - **Its size:** the shell reaches 20 to 25 px past the limb, a blur circle about 130 um across. In the f/4.7 beam that is a focus error of about 0.6 mm, which a reflection between surfaces about 0.3 mm apart gives (the sensor and its cover glass). A hypothesis, which #1062 tests at the telescope.
  - **Or collimation** (the user, 2026-09-29). A tilted mirror gives coma, a flare fanning out to one side with a bounded end, which laid over a disk is a lopsided halo with an edge. It rides with the planet, and it belongs to a NIGHT, since a truss Newtonian's collimation changes each time it is set up, which would explain the clean Uranus-C night on the same telescope as well as the camera would. Two things tell it from a reflection. Coma is part of the blur, so it smears the planet's own limb on the flare's side, where a reflection leaves the limb sharp; the unexplained 0.4 to 0.5 px of R1's limb fit on this night is the lead to follow. And it is removed differently: a reflection is ADDED light, subtracted as a fitted copy, while coma is an asymmetric KERNEL, removed by R7's deconvolution with the kernel measured, never by a subtraction. The fit therefore tries both, the copy and an asymmetric kernel, and the residual beyond and at the limb decides. The filter ranking weighs against coma (a mirror's geometry is the same through every filter) but was read by eye, and the fit measures it.
  - **Saturn on the same camera, 2022-08-27, has a glow but not a shell.** Beyond the rings the sky is the same in L, R, G and B to within 15 % at every distance out (about 0.16 % of the planet's peak at 20 to 40 px), it falls smoothly with no edge, and so it does not rank by filter as the Jupiter shell does. It is the "second ring" the user has seen in stretched Saturn stacks. A glow the same through every filter is neither the filters nor the atmosphere (a seeing halo shrinks toward the red), which leaves scatter in the optics. So two things can be present at once, a sharp shell that depends on the filter and a broad glow that does not, and the model needs a term for each.
  - **A sky clipped at black proves no absence here either**, the spider test's lesson again. The ASI462MC Saturn of 2021-12-16 peaks at 9 ADU of 255 with 97.5 % of its pixels at 0, so it cannot show a glow, and it was the wrong comparison. The fit is gated the way the spider is, on the share of the annulus at black.
- **The model, as the comet work separated a comet from its stars:** the ghost is a copy of the planet itself, scaled, shifted, and blurred by a defocus disk: three or four numbers per channel.
  - Beside it, a broad glow: the planet convolved with a smooth, round, falling kernel (a power law in distance is the usual shape of scatter off dust and micro-roughness). Without that term the copy absorbs the glow and reads a ghost where there is only scatter.
  - They are fitted beyond the limb, where the ghost and the glow are alone.
  - The fitted copy is subtracted everywhere, the disk included. Masking beyond the limb alone would hide the shell and leave its copy on the disk.
  - It precedes the blur measurement above, whose kernel would otherwise carry the ghost.
- **Pre-registered:**
  - On a synthetic stack with a ghost of known strength, offset and defocus injected, each comes back within 10 %, and the subtraction leaves no shell above the halo's noise.
  - On the real 2022-09-03 stacks the residual beyond the limb shows no shell, and the fitted strength ranks L above R above G and B.
  - On the Saturn stacks of 2022-08-27 the glow term is the same in the four filters within 15 %, and the copy's strength is small beside it.
  - On the Uranus-C stacks of 2024-12-15, the same Newtonian at the same focus, the copy's strength is small beside the ASI290MM's: the shell is not a permanent feature of the telescope (the camera train's, or that night's collimation).
  - Coma or reflection: the model that leaves the smaller residual at the limb and beyond it on 2022-09-03 names the cause, and that cause decides whether the shell is subtracted (a copy) or handed to R7's kernel (coma).
  - Kill line: a ghost whose fit changes across a capture (a reflection that moves) is not one copy, and the model is revised before anything is subtracted.
- **Clarified 2026-10-01, before it was built or measured** (`tianwen planetary ghost`; taken up after R8's follow-ups 1 and 2, before follow-up 3, whose limb kernel on 2022-09-03's Red would carry the shell):
  - **The stacks**: each capture stacked as R7 part 4's are (the best 5 % by the gradient, global, plain, Lanczos-3), every frame, the whole frame kept (the PIPP crops are 200 to 320 px). A colour capture is read per plane of its master.
  - **The plane**: the sky at zero (the median of an 8 px border), the object's 99.5th percentile at one.
  - **The copy's source**, P: the stack where it stands above 2 % of that peak, the planet and Saturn's rings alike.
  - **The model**: a constant sky; the ghost, a times P through a uniform disk of radius rho, moved by (dx, dy); and the glow, b times P through (1 + r)^-q, unit sum. Fitted by Levenberg-Marquardt over every pixel at least 3 px outside P's mask, the border band left out.
  - **Coma, the alternative**: c times P through a flare, a uniform line from the centre of length L at angle theta, in the ghost's place, with the same glow and sky. The model with the smaller residual over the 6 px just outside the mask, and over the rest, names the cause.
  - **"No shell"**: in rings 2 px wide from 3 to 40 px outside the mask, the full model's residual has a mean within three standard errors of zero in every ring.
  - **The synthetic**: R7 part 4's stack of the calibrated twin, which has the twin's scatter but no ghost, with a ghost added at a = 0.02, (dx, dy) = (5, -3) px and rho = 18 px. Recovered within 10 % in a and rho and within 1 px in the shift, and the twin itself, with nothing added, fits a ghost under a tenth of that.
  - **The kill line, made concrete**: the first and second halves of a capture's frames, stacked and fitted apart, agree within 10 % in a and rho and within 1 px in the shift.
- **Revised 2026-10-01, after the clarified model failed its synthetic, before the runs that decide the revision** (each failure below was read on the calibrated twin; the real fits of the first model were seen and are not read):
  - **The clarified model failed at once.** The twin, which has no ghost, fitted a copy of 0.84 of the planet, unshifted, rho 7 px: the copy stood in for the planet's own blurred limb below the 2 % threshold, which the source cuts off and which fills the first pixels past it. The injected ghost came back as 0.59 at (0.5, -0.2) px.
  - **Four revisions failed on the twin too.** A glow with a free core (the twin fitted -0.0245); a glow free to take any round shape (0.28, shifted 1.2 px); an elliptical copy beside two power laws (-0.0061, and the power laws cancelling at their bounds); the same from 8 px out (-0.0021, close, but the pre-registered round ghost came back 21 % strong and 16 % small). Each says the same: **no round glow tells a copy's round part from scatter.** A glow free enough to fit the twin's halo takes the copy's round part, and what is left fixes the copy's strength only together with its shift or its shape.
  - **What the stacks show once their round part is taken out** (post hoc, read by eye first, the user's lead that the 2022 Newtonian was on an alt-az mount and the 2024 and 2025 nights on an equatorial one): the quadrupole of what is not round, by band of distance past the limb (1e-4 of the peak):

    | stack | 1-3 px | 3-6 | 6-10 | 10-15 | 15-20 | 20-30 | axis |
    |---|---|---|---|---|---|---|---|
    | calibrated twin | 1.9 | 2.4 | 0.9 | 0.3 | 0.1 | 0.2 | |
    | 2022-09-03 L | 17.8 | 18.6 | **24.8** | **23.2** | **10.0** | 2.6 | 117 to 130 deg |
    | 2022-09-03 R | 23.9 | 25.3 | 5.9 | 0.9 | 0.8 | 1.2 | 109 to 128 deg |
    | 2022-09-03 G | 17.7 | 9.6 | 1.5 | 0.9 | 1.4 | 2.0 | 107 to 129 deg |
    | 2022-09-03 B | 15.1 | 9.0 | 1.5 | 1.0 | 1.5 | 2.3 | 101 to 120 deg |
    | 2024-12-15 Uranus-C, plane 0 (equatorial) | 0.9 | 1.8 | 2.0 | 2.2 | 1.5 | 1.0 | |

    Every 2022 filter's blur is elongated against the limb along one axis on the sensor, and the equatorial night is round. It is not dispersion (R carries it as L does, where dispersion is worst in B), so a mount moving along one axis is the likelier cause, and it is blur, for a kernel to take, never a subtraction. **Only L carries it out to 20 px: that is the shell**, along the same axis, the same in both halves of the capture (24.8 against 23.6 and 25.2 at 6 to 10 px). There is almost no dipole, so the copy is not moved: an elliptical copy, or a smear along one axis, is the model. And the pre-registered synthetic (a = 0.02, rho = 18 px) was about fifty times fainter than this shell beyond 8 px, under the twin's own structure.
  - **The model (revision 6)**: a copy of the planet through a uniform ELLIPTICAL disk (semi-major axis, axis ratio down to 0.05, angle, shift), beside a free ROUND glow (tents in radius, solved linearly) and the sky, fitted from 8 px past the planet and 10 px clear of its moons (the planet is the largest piece of the object; the moons lie along the equator, so their surroundings read as a quadrupole). **What is taken out is the copy's NON-ROUND part beyond the planet** (the copy less its mean at each distance), the shell: its round part cannot be told from scatter, and on the disk a copy spread over tens of pixels only scales it. The copy's strength is fixed only together with its shape and is not read.
  - **Pass, read on the shell's quadrupole by band, 6 to 20 px past the limb**:
    - the twin, plain: its fitted shell under a tenth of L's in every band;
    - the twin with L's own fitted copy injected: the fitted shell within 10 % of the injected one's in every band where that exceeds 5e-4, its axis within 5 degrees, and the twin's quadrupole after the removal within twice the plain twin's;
    - the kill line: L's halves' shells within 10 % in every band and their axes within 5 degrees;
    - a shell is PRESENT only where the copy lowers the fit's RMS by more than a tenth from the glow alone and, where halves are fitted, they pass the kill line. Prediction: L only, among 2022-09-03's four; none on the Uranus-C night; the ranking L > R > G, B as the shells' 6 to 15 px quadrupole;
    - the removal: L's quadrupole from 6 to 20 px falls under a quarter of what it was;
    - Saturn 2022-08-27 is read but not judged: the rings below the threshold are elongated and outside the source, so a copy will lie along them.
- **Revision 6 read, 2026-10-01: it fails two of its criteria, and the failures name the fix** (the shell's quadrupole in 1e-4 of the peak, bands 6 to 10, 10 to 15 and 15 to 20 px):
  - Passed: the plain twin's shell (0.4, 0.0, 0.0 against L's 44.8, 26.4, 11.5); L's kill line (its halves' shells 45.1 and 44.0, 26.4 and 26.2, 11.4 and 11.6, axes 119 to 121 degrees); L as the only 2022-09-03 shell present (the copy halves its RMS, 0.00012 against 0.00023; R's, G's and B's leave it as it was, and R's halves disagree); the ranking.
  - Failed: L's own copy, injected into the twin, came back as a copy almost exactly (0.0541 against 0.0547, radius 35.0 against 36.0, the same axis ratio and angle), but its removal left the twin's 6 to 10 px quadrupole at 3.8, twice the plain twin's 2.0 being the bound, turned through 90 degrees: over-subtracted. L's own removal took its 10 to 20 px quadrupole from 23.7 and 10.0 to 2.7 and 1.6 but its 6 to 10 px only from 24.4 to 21.1, turned through 90 degrees.
  - Failed, the prediction: Uranus-C's copy lowered its RMS by a third, so a "shell" is present by the rule, but its quadrupole is 2e-4, a tenth of the twin's own: it fits something lopsided there, not L's shell.
  - **Why**: L's shell rises from the limb and then falls (its quadrupole 18.6, 24.4, 23.7, 10.0 from 3 to 20 px), where a filled smear's falls from the limb (59, 45, 26, 11), so the copy fitted beyond 8 px is too strong nearer. A defocused Newtonian pupil is an ANNULUS, the secondary's shadow in it (the user's suggestion that it looks like the secondary), and a hole moves a copy's light out from the limb. And the moons were in the copy's source: the fitted smear drew each moon as a streak the data does not have, and its removal a dark line.
- **Revision 7, before the runs that decide it**: the copy is of the planet alone, and its disk an elliptical annulus with a hole fitted between 0 and 0.9 of its size. The pass criteria are revision 6's, with the injected shell now read directly (`planetary ghost --inject` prints it), not as the stack's quadrupole less the plain twin's.
- **Revision 7 read, 2026-10-01**: L fitted NO hole (0.00; its halves 0.90 and 0.39, their shells still within 3 %), so the annulus is not what L's shell wants, and it goes. The injected shell came back within 2 % in every band (35.7 against 36.0, 19.2 against 19.3, 7.0 against 7.1, axes equal), yet the twin's quadrupole after the removal read 3.3 at 6 to 10 px, against the plain twin's 1.0. **That residue is the read, not the removal**: the ghost moves the planet's 2 % edge out along its axis, so the round mean is taken about a longer edge, and the planet's own steep tail then reads as a quadrupole across it (the stack with the ghost read 32.5 where the ghost alone read 36.0 and the twin 1.0). A removal is therefore judged against the plane BEFORE the ghost read through the same source, which the verb now prints. And L's removal still overshot inside 8 px, where its copy was never fitted.
- **Revision 8, before the runs that decide it**: the copy's disk is elliptical and filled again; the shell is taken out only where the copy was fitted, from the margin out, falling to nothing over the 4 px inside it (`PlanetaryGhost.Shell`); nearer the limb every 2022-09-03 filter's own blur is elongated, which is the kernel's to take. The pass criteria are revision 6's, the injected twin's removal read against the twin before the ghost through the same source.
- **Revision 8 read, 2026-10-01: every criterion but one passes.** The plain twin's shell is under a tenth of L's; L's own copy injected into the twin comes back within 1 % in every band (36.3 against 36.0, 19.2 against 19.3, 7.0 against 7.1, axes equal), and its removal leaves the twin as it was before the ghost (2.5, 0.9, 0.6 against 3.6, 1.0, 0.7 through the same source); L's halves agree within 3 % and 2 degrees; L alone of 2022-09-03 carries a shell, and the ranking holds (6 to 15 px: L 36, R 9.3, G 2.4, B 1.4). L's removal takes 10 to 15 px to 12 % and 15 to 20 px to 14 %, **but 6 to 10 px only to 58 %, turned through 90 degrees**: still over-subtracted there. And the Uranus-C night is "present" by the RMS rule, its copy lowering the RMS a third while its quadrupole is 2e-4, a tenth of the twin's own structure: the rule was too loose, and Uranus-C has no shell like L's.
  - **Why the one failure**: L's own shell, the edge's bias allowed for (about 4.5 at 6 to 10 px, as on the injected twin), reads about 29, 25 and 10 in the three bands, FLAT out to about 15 px and then falling; one smear puts 46, 27 and 11 there, falling from the limb. Two copies either side of the centre give a flat shell out to their separation: the "defocused double image" the user first described, or a mount that shakes and lingers at its turning points.
- **Revision 9, before the runs that decide it**: the copy may be two halves either side of its centre along the disk's axis (`Separation`, zero for one copy, which is revision 8). The pass criteria are revision 8's.
- **Revision 9 read, 2026-10-02**: L preferred two compact copies, 25.8 px either side of the planet along 120 degrees (each a line 6.6 px long), to one smear: a double image, the user's first description, at an RMS of 0.00011 against 0.00012. But its halves fell one to each description (the first a smear of 34.8 px, the second two copies 26.1 px apart), their shells within 10.7 % at 6 to 10 px, past the kill line's 10 %, and within 1.5 and 0.9 % beyond; L's removal at 6 to 10 px improved only to 48 %. The data does not tell one smear from two copies, so the fit keeps one (revision 8), and a split copy stays something `--inject` can make.

#### R7a results

**Issues:** #1061 (this); the check at the telescope, #1062 (bench); the 2022-09-03 kernel's elongation, step 3 (#1139).

- **Adopted: revision 8.** `tianwen planetary ghost` fits a copy of the planet through a uniform elliptical disk beside a free round glow and the sky, from 8 px past the planet and clear of its moons, and takes out the copy's NON-ROUND part from the fit's margin out (`PlanetaryGhost.Shell`, `--removed`). Its pass criteria, judged as written:

  | criterion | read | |
  |---|---|---|
  | the plain twin's shell under a tenth of L's | 0.4, 0.0, 0.0 against 45.6, 26.5, 11.2 | pass |
  | L's own copy in the twin comes back within 10 % and 5 degrees | 36.3, 19.2, 7.0 against 36.0, 19.3, 7.1, axes equal | pass |
  | the twin after the removal within twice its state before the ghost | 2.5, 0.9, 0.6 against 3.6, 1.0, 0.7 | pass |
  | L's halves within 10 % and 5 degrees | 45.9 and 44.7, 26.5 and 26.3, 11.1 and 11.4; 117 to 121 degrees | pass |
  | a shell present on L only of 2022-09-03 | L halves its RMS (0.00012 against 0.00023), R, G and B change it under 4 % | pass |
  | the ranking L > R > G, B (6 to 15 px) | 36, 9.3, 2.4, 1.4 | pass |
  | L's removal under a quarter, 6 to 20 px | 6 to 10 px 58 %, turned through 90 degrees; 10 to 15 px 12 %; 15 to 20 px 14 % | **fails 6 to 10 px** |
  | none on the Uranus-C night | its copy lowers the RMS a third, its quadrupole 2e-4 | **fails the rule**, not L's shell |

  (The shell's quadrupole by band of distance past the limb, 1e-4 of the peak, bands 6 to 10, 10 to 15 and 15 to 20 px.)
- **What it was**: an ELONGATED shell along 120 degrees on the sensor (from +x toward +y), centred on the planet, out to about 20 px past the limb, in L of 2022-09-03 only, the same in both halves of the capture. The 2022 Newtonian was on an ALT-AZ mount; the same Newtonian on an equatorial mount in 2024 and 2025 shows no shell (the Uranus-C night's quadrupole is the twin's). Every 2022-09-03 filter's blur is also elongated along the same axis next to the limb (1 to 6 px). A reflection between the sensor and its cover glass, the hypothesis R7a began with, would be a round defocused copy; this is a smear or a double image along one axis of the mount, the shape of a mount that shakes along one axis and lingers at its turning points, or of an image doubled along it. #1062 checks it at the telescope.
- **Removed, from 10 px out**: L's shell falls to 12 % at 10 to 15 px and 14 % at 15 to 20 px of what the stack read, and the stack's halo is round at a normal stretch and at ten times one. **Not removed, inside 10 px**: no copy fits L's non-round part there (one smear and two copies both overshoot it, by about half), and it is where every filter's own blur is elongated, which is the kernel's to take: the 2022-09-03 kernel step 3 (#1139) reads off the limb must be ELONGATED along 120 degrees, or it carries this into every restoration of that night.
- **Five measurement lessons, each found by a failure here**:
  - **A round glow cannot tell a copy's round part from scatter.** Any glow free enough to fit a real halo takes it, so a copy's strength is fixed only together with its shape; read and take out what is NOT round.
  - **The source's 2 % cut is a near tail the source does not have.** A copy or a glow fitted inside the planet's own blurred limb stands in for it (0.84 of the planet, on a twin with no ghost); fit from where it has died away (8 px here).
  - **A non-round read about the 2 % edge is biased by anything that moves that edge**: a ghost pushes it out along its axis, and the planet's steep tail then reads across it (3.5 at 6 to 10 px for a shell of 36). Compare a removal against the plane before the ghost read through the SAME source.
  - **The moons are on the equator**: keep their surroundings out of every fit and read, or they are a quadrupole of the planet's halo, and keep them out of the copy, or its smear draws each as a streak.
  - **A synthetic sized by guess can be invisible.** The pre-registered ghost (0.02 of the planet, 18 px) left under 2e-4 beyond 8 px, fifty times fainter than L's shell; inject the real capture's own fitted copy.

## R8 Wavelet gains from the measured blur and noise

**Issue:** #1055 (the wavelet half of #817).

- **First principles:** sharpening is an inverse filter. The gain that minimises error at a band with transfer `H` and signal-to-noise `S/N` is Wiener's, `H / (H^2 + N/S)`, applied per a-trous band. `H` comes from R7's kernel, and `N` per band from the split-half difference (T2).
  - **From R7 part 4 (2026-10-01):** the limb's kernel over diffraction gives `H` within about 5 % in bands 2 to 4. Band 1's is the kernel model's tail, 0.05 to 0.19 at 0.3 cycles a pixel against the twins' true 0.28, so band 1's gain rests on a term no edge here measures (#1120).
- **Measured:**
  - The derived gains against every preset (`PlanetaryDefault`, `Bandpass`, `Combo`) at matched noise, on T1 fidelity and R3's ringing gate.
  - On the real captures, the split-half metrics against AutoStakkert's and RegiStax's results as comparisons.
  - This is the AUTO mode's wavelet half (#817), measured rather than chosen by eye.
- **Pre-registered:**
  - The derived gains beat every preset at matched noise on per-band fidelity and pass the ringing gate.
  - Kill line: if a preset wins, the Wiener model is missing a term, most likely the resampling blur or the noise's colour; find which.
  - **Added 2026-10-01, before the derived gains were built or measured** (`tianwen planetary gains`, after #1085's ceilings and inverses):
    - **The stacks**: R7 part 4's (the best 150 of 3,000 by the gradient, global, plain, Lanczos-3), on the calibrated twin and the one without its still layer, scored against their truths, and on 2022-09-03's Red. Each comes with its two halves (every other frame of the 150, `PlanetaryFrameSubset.Half`), and everything is read in a 256 px window about the disk.
    - **The derived gains**: six a trous layers like the presets, the residual left at 1, no thresholds.
      - The noise N(f), ring by ring, from half the halves' difference, so it carries its colour (the resampling's included).
      - The stack's power P_S(f), ring by ring, and the kernel H(f) over the pupil's diffraction.
      - The Wiener filter they give with no model of the object: W(f) = (1 - N/P_S)+ / H, the object's power being what the stack holds over its noise, divided by the blur, and zero where H is under 0.02 (part 2's cut).
      - The six gains fitted JOINTLY (part 1) to W over every Fourier coefficient of the window, each weighted by the stack's power there. Under this model that weight makes the fit the gains' least expected error, so there is no knob.
      - With two kernels: (b') over diffraction, and the twin's true ring transfer (`PlanetaryInverse.Measure`, R7 part 4's oracle), so that a miss can be told the kernel's from the method's.
    - **The presets**, `PlanetaryDefault`, `Bandpass` and `Combo`, each two ways:
      - as shipped, gains and thresholds;
      - at matched noise: thresholds dropped and each gain moved to 1 + a(g - 1), with a set by bisection so that the halves' half difference, filtered by them, has the RMS inside 0.9 radii that it has filtered by the derived gains with (b').
    - **Scored** by R3's band transfer and error in bands 1 to 4 against the truth, and by the limb's undershoot. Part 1's jointly fitted per-band oracle and part 2's Richardson-Lucy with (b') are reported beside them.
    - **The claims**, the plan's made concrete, on both twins:
      - The derived gains with (b') leave less error, summed over bands 1 to 4, than every preset at matched noise and as shipped.
      - They pass the ringing gate: a limb undershoot at most 1.25 times the jointly fitted oracle's, or 0.001 of the disk if that is larger.
      - With the twin's true kernel they come within 10 % of the jointly fitted oracle's summed error. With (b') they come within 25 %, the miss in band 1, where (b') is its model's tail (R7 part 4).
      - The kill line, the plan's: if a preset wins at matched noise, the model is missing a term. The noise's colour is checked by deriving the gains again with a white N (`PlanetaryInverse.WhiteNoise`), reported beside.
    - **The real capture**: its rises over the stack and its undershoot, beside the presets' at matched noise.
      - The halves' agreement cannot judge it (R3's kill line), so the limb's undershoot is its one truth-free score.
      - AutoStakkert's and RegiStax's results, where the corpus holds them for this capture, are set beside it on the same two.
    - **Revised while it was built, before anything was measured** (`PlanetaryWaveletGainsTests`). As registered, the fit failed its own unit test, a textured disk blurred by a known Gaussian, even with the Wiener filter taken from the truth's own power: 1.63 summed over bands 1 to 4, against the stack's 1.64 and the jointly fitted oracle's 1.20. Three changes, each from what that test showed:
      - **The powers are read inside the disk**, its mean taken out and tapered to zero from 0.8 to 0.9 radii, where the bands are scored; the halves' noise likewise. Over the whole window the limb, a step of the disk's full brightness, holds most of the power at every frequency, and a Wiener filter on it asked for a gain near 20 at 0.25 cycles a pixel.
      - **Only the four layers of the scored bands are fitted**, the two coarser left at 1 with the residual. Each coefficient is weighted by the stack's power times those four layers' transfers squared: the expected error in the bands scored, which is what the jointly fitted oracle minimises against a truth. Weighted by the power alone, the lowest frequencies set every gain.
      - **The planet is its disk plus a texture.** The texture is stationary, as registered. The disk is deterministic: the limb fit's sharp model (`PlanetaryLimbFit.SharpModel`) against itself through the kernel, fitted as part 1's oracle fits a stack against a truth, and the two terms are summed. A gain's cost at the limb, a step just outside the scored region that no spectrum of the interior sees, is counted there. Without it the gains oscillated (0.32, 4.54, -0.66, 1.62) and left 1.89; with it they are 1.07, 2.51, 0.57, 1.08 and leave 1.25, against the oracle's 0.61, 2.64, 0.56, 1.08 and 1.20.
      - So the derived gains are four, finest first, then 1 and 1 for the presets' six layers. The claims stand as registered.

### R8 how far a real per-band gain can reach

**Issue:** #1085 (the literature: theme C, sections C and D).

Before the gains are derived, the ceilings they are judged against:
- **ASTRA-SR's oracle swap, per band:** the stack's Fourier magnitude replaced by the truth's with its phase kept, and the other way round. A long exposure's transfer is real and positive, which is why restoring the magnitude gains most, but the twin's still layer is one static screen whose transfer has a phase: whether a real, isotropic per-band gain can reach the oracle is this measurement.
- **A multi-frame Wiener with the twin's true per-frame PSFs**, the bound on anything multi-frame blind deconvolution or Fourier-domain lucky imaging could add.
- **Three regularised inverses at a matched band 3 transfer, scored on the limb:** per-band Wiener with Conan et al. 1998's power-law object spectrum (the gain formula above with a prior the capture can fit), Richardson-Lucy on offset-subtracted electrons, and an L1-L2 edge-preserving prior (MISTRAL, Mugnier et al. 2004), each with the measured core-plus-scatter kernel and against a single Gaussian.
- **Pre-registered:** the multi-frame Wiener oracle gains under 10 % on the calibrated twin and over 20 % with the still layer off; Richardson-Lucy and L1-L2 leave at most a third and a half of Wiener's limb undershoot; a single Gaussian rings 1.5 times more. No published quantitative ringing metric for planetary sharpening was found (Lewis 2020 measures the Mars edge-rind's width, not its depth), so R3's limb undershoot stays the penalty.
  - **Added 2026-10-01, before part 1 (the ceilings) was built or measured** (`tianwen planetary ceilings`):
    - **The captures**: the calibrated twin (`red-3k-final`) and the same twin without its still layer (`r7/nostill`).
      - Each is made again by `planetary degrade --psf-truth`, which writes beside the capture every frame's PSF, the shift it was given and its brightness (`<capture>.psf`).
      - The capture made again must be byte for byte the first one.
    - **The model is checked first**: each frame's spectrum against its true transfer times the truth's, over a fixed window about the disk. If the residual in bands 2 to 4 exceeds the camera's noise by more than half, the transfer model is wrong and the multi-frame claims are not read.
      - Clarified while it was built, before anything was measured: the residual is read in POWER, after one least-squares scale of the model, which is reported. The twin scales its object to the disk level before the blur and its truth after it, so their units differ by about 2 % (0.980 on the unit test's twin, `ATwinsFramesAreTheirTrueTransferTimesTheTruth`), and unscaled that alone put the coarse bands at 2 to 8 times the noise while the scaled reading held at 0.95 to 1.00 in every band.
    - **The stack**: R7 part 4's, the best 150 of 3,000 frames by the gradient, global, plain, Lanczos-3, registered onto the truth.
    - **The ceilings on that stack**, each scored by R3's band transfer and error in bands 1 to 4 and by the limb's undershoot:
      1. per-band oracle gains: each a trous band of the stack times the least-squares gain that brings it nearest the truth's band, inside 0.9 radii. This is the most R8's derived gains can reach;
      2. the per-ring oracle filter: over each ring, the sum of Re(T S*) over the sum of abs(S)^2. This is the best isotropic linear filter;
      3. the magnitude swap, abs(T) with the stack's phase;
      4. the phase swap, abs(S) with the truth's phase.
    - **The multi-frame bound**, over the same 150 frames and over all 3,000, in the Fourier domain on that fixed window:
      - each frame's true transfer G_i is its PSF and the scatter, over the pupil's own diffraction, at the shift it was given;
      - 5a: the frames summed at their TRUE shifts, restored by a single-image Wiener with that sum's own 2-D transfer;
      - 5b: the multi-frame Wiener, the sum over frames of conj(G_i) F_i over the sum of abs(G_i)^2 plus the noise over the truth's ring power, each frame weighted by its camera noise and brightness;
      - both 5a and 5b use the truth's ring power and the camera's noise.
      - Both know the kernels exactly, so 5b's gain over 5a is what weighting each frame per frequency can add to shift-and-add. Multi-frame deconvolution and Fourier-domain lucky imaging both do that weighting.
    - **The claims**:
      - The plan's, read as defined here: 5b over the 150 frames lowers the error summed over bands 1 to 4, against 5a, by under 10 % on the calibrated twin and by over 20 % on the twin without its still layer.
      - (1) reaches within 10 % of (2)'s summed error on both twins: an a trous band is narrow enough for one real gain.
      - In bands 2 to 4, (2) leaves at most 1.25 times the magnitude swap's error on the twin without its still layer. On the calibrated twin it leaves more than that: the still layer's static phase, which no real gain undoes.
  - **Added 2026-10-01, before part 2 (the three regularised inverses) was built or measured** (`tianwen planetary inverses`):
    - **The stacks**: R7 part 4's (the best 150 of 3,000 by the gradient), on the calibrated twin and the one without its still layer, scored against their truths, and on 2022-09-03's Red, whose undershoot is the one truth-free check. Each is restored in a 256 px window about the disk.
    - **The kernels**, each over the pupil's own diffraction:
      - the limb's core with the scatter's wing ((b'), R7 part 3);
      - a single Gaussian of the same equivalent width (R7 part 2's `EquivalentGaussianSigma`, read on the band transfers (b') gives the stack).
    - **The inverses**, each with one knob:
      1. **a Wiener filter with Conan et al.'s object prior**: a power law, A f^-p, fitted to the stack's own ring power less its white noise floor (read past 0.4 cycles a pixel) and over the kernel's power, between 0.02 and 0.15 cycles a pixel. The knob is a scale on the noise over that prior. It is applied in the Fourier domain; the per-band form is R8's derived gains, #1055;
      2. **Richardson-Lucy with positivity at the sky itself**: the stack with its sky at zero, lifted by a thousandth of the disk only so a division is defined, rather than R7 part 4's tenth. The knob is the count;
      3. **an L1-L2 edge-preserving prior** (Mugnier et al. 2004): least squares to the stack plus mu times the sum over pixels of delta^2 (t / delta - ln(1 + t / delta)), t the gradient's length and delta the noise's gradient scale (the stack's noise times the square root of two), and positivity at zero. It is solved by lagged diffusivity: each pass is a conjugate-gradient solve with the last pass's weights, delta / (delta + t). The knob is mu.
    - **Matched at band 3**: on each twin every knob is set by bisection so the band 3 transfer is 1.00. On the real capture it is set so band 3 rises over the stack by the factor it rose by on the calibrated twin, and the knob's value is reported beside it.
    - **The claims**, the plan's, on both twins:
      - With the measured kernel, Richardson-Lucy leaves at most a third of the Wiener's limb undershoot, and L1-L2 at most half.
      - With the single Gaussian, each inverse's undershoot is at least 1.5 times what it is with the measured kernel.
      - Reported beside them: each inverse's error in bands 1 to 4, against part 1's jointly fitted per-band oracle.

### R8 results, part 1: the ceilings

**Measured** (2026-10-01) with `tianwen planetary ceilings` (`PlanetaryCeilings`, `MultiFrameBound`).
- **The twins were made again** by `planetary degrade --psf-truth` (`SyntheticPsfFile`, about 196 MB of PSFs each), and came back byte for byte the twins already measured (SHA-256 alike).
- **The model holds.** Each frame against its true transfer times the truth, over a 256 px window, leaves a residual of 0.74 to 0.79 of the camera model's noise in bands 1 to 4 on the calibrated twin and 0.73 to 0.80 without the still layer. The truth's scale is 0.989 and 0.993.
  - The residual is BELOW the noise model: an 8-bit sky's rounding twelfth overstates its noise (R7 part 1's trap), so both Wiener restorations below carry a noise term about a quarter too high, alike.
- **The stack**: R7 part 4's, the best 150 of 3,000 by the gradient.

Band error against the truth, bands 1 to 4, and the sum (the calibrated twin / the one without its still layer):

| | Calibrated twin | Without the still layer |
|---|---|---|
| The stack | 0.651, 0.439, 0.228, 0.097 (1.415) | 0.293, 0.130, 0.061, 0.026 (0.511) |
| (1) per-band gains, one band at a time | 0.478, 0.202, 0.078, 0.030 (0.788) | 0.237, 0.044, 0.015, 0.007 (0.304) |
| (1') per-band gains fitted jointly, post hoc | 0.439, 0.108, 0.026, 0.012 (0.586) | 0.234, 0.036, 0.008, 0.004 (0.282) |
| (2) per-ring oracle filter | 0.423, 0.104, 0.027, 0.009 (0.562) | 0.242, 0.037, 0.011, 0.003 (0.292) |
| (3) magnitude swap | 0.339, 0.075, 0.017, 0.004 (0.435) | 0.190, 0.024, 0.006, 0.002 (0.222) |
| (4) phase swap | 0.587, 0.436, 0.229, 0.098 (1.350) | 0.224, 0.127, 0.063, 0.026 (0.439) |
| Shift-and-add at the true shifts, 150 frames, unrestored | (1.427) | (0.512) |
| 5a, the same restored with its own 2-D transfer | 0.362, 0.072, 0.011, 0.002 (0.446) | 0.211, 0.033, 0.007, 0.002 (0.253) |
| 5b, multi-frame Wiener, 150 frames | 0.346, 0.070, 0.011, 0.002 (0.429) | 0.206, 0.033, 0.007, 0.002 (0.248) |
| 5a, 3,000 frames | (0.234) | (0.143) |
| 5b, 3,000 frames | (0.199) | (0.138) |

- The gains, bands 1 to 4: one band at a time 2.03, 1.52, 1.20, 1.06 on the calibrated twin and 1.21, 1.12, 1.05, 1.02 without the still layer; fitted jointly 2.12, 2.45, 1.03, 1.10 and 1.28, 1.16, 1.05, 1.04.
- The limb's undershoot: the truth itself 0.0000, every filter on the stack at most 0.0021, the exact-kernel restorations 0.0025 to 0.0028 on the calibrated twin and 0.0006 without the still layer.
- **The claims, as pre-registered:**
  - **Multi-frame over shift-and-add, 150 frames: half holds, and the direction is the reverse of the prediction.** On the calibrated twin it lowers the error by 4.0 %, under the 10 % predicted. Without the still layer it lowers it by 2.1 %, where over 20 % was predicted. Over all 3,000 frames: 15.0 % and 3.3 %.
  - **Per-band gains within 10 % of the per-ring filter: it fails on the calibrated twin** (1.40 times its error) and holds without the still layer (1.04).
  - **The per-ring filter within 1.25 times the magnitude swap in bands 2 to 4 without the still layer, more with it: it fails.** 1.61 without and 1.45 with: no smaller without the still layer.
- **What it found:**
  - **A trous bands overlap, so one gain per band must be fitted JOINTLY.** Fitted one band at a time, each band's least-squares gain ignores what its neighbours' gains put into it, and on the calibrated twin it leaves 40 % more error than the best isotropic filter. Fitted jointly, post hoc, the same four gains come within 4 % of it, and beat it without the still layer (0.282 against 0.292, the bands being read inside 0.9 radii where the filter is fitted over the whole frame). A band is narrow enough; the fitting was what fell short.
  - **The magnitude swap is not a phase test here.** It also takes the noise out of every magnitude, and in bands 2 to 4 the error left is mostly noise, so the swap beats any filter on both twins alike. The phase swap barely moves the stack's error (1.415 to 1.350, and 0.511 to 0.439): the stack's error is in its magnitudes.
  - **The exact 2-D kernel is worth 21 % with the still layer and 13 % without.** 5a's sum of frames at the true shifts is as blurred as the stacker's stack (1.427 against 1.415, and 0.512 against 0.511), and restored with its own 2-D complex transfer it leaves 0.446 against the best isotropic real filter's 0.562 (0.253 against 0.292). That gap is what an isotropic real gain cannot reach: the kernel's anisotropy and phase, the still layer's part of it the larger.
  - **Weighting each frame per frequency adds little; more frames with a known kernel add the most.** On the stack's 150 frames the multi-frame Wiener gains 4.0 % and 2.1 %. With all 3,000 frames and the kernels exact, shift-and-add restored leaves 0.234 and 0.143, about half the 150 frames' error, and the per-frequency weighting then gains 15 % with the still layer against 3 % without (its frames, it seems, differing more at the fine scales; not measured). The plan's falsifier, a large multi-frame gap on the calibrated twin, does not fire on the kept frames: multi-frame blind deconvolution is not worth building on this evidence (R9), while the frames the selection discards hold signal a known kernel could use.
- **What it leaves R8 part 2**: the ceiling for the derived per-band gains is the jointly fitted oracle (0.586 and 0.282), close to the per-ring filter. The derived gains are therefore fitted jointly over the bands, to the Wiener filter the measured blur and noise give, never band by band. The three regularised inverses of #1085 come next, scored the same way.

### R8 results, part 2: three regularised inverses at one band 3

**Measured** (2026-10-01) with `tianwen planetary inverses` (`PlanetaryInverse.WienerPowerLaw`, `RichardsonLucy`, `L1L2`), on R7 part 4's stacks (the best 150 of 3,000 by the gradient) in a 256 px window about the disk.
- **The kernels.** (b') is the limb's core with the scatter's wing over the pupil's diffraction: a 1.08 px core with 83 % in a 1.44 px wing on the calibrated twin, 0.41 px with 77 % in 0.64 px without the still layer, 1.58 px with 79 % in 1.18 px on the real capture. The single Gaussian of its equivalent width over bands 1 to 4 is 2.13, 0.61 and 2.35 px.
- **The knobs that met band 3 = 1.00** on the twins: the Wiener's noise scale 1,810 and 297, Richardson-Lucy's 3 and 2 steps, L1-L2's mu 9.99 and 3.43. The calibrated twin's mu sits at the top of its range (10), where band 3 reads 1.004. On the real capture, at the calibrated twin's rise of band 3 over the stack (1.227): 579, 4 steps and 2.2.

Band error against the truth, bands 1 to 4, and the sum; and the limb's undershoot (the calibrated twin / the one without its still layer):

| | Calibrated twin | Undershoot | Without the still layer | Undershoot |
|---|---|---|---|---|
| The stack | 0.651, 0.439, 0.228, 0.097 (1.415) | 0.0000 | 0.293, 0.130, 0.061, 0.026 (0.511) | 0.0000 |
| Part 1's per-band gains fitted jointly | (0.586) | | (0.282) | |
| Wiener with the power law, (b') | 0.908, 0.586, 0.113, 0.043 (1.650) | 0.0077 | 0.712, 0.281, 0.030, 0.011 (1.035) | 0.0018 |
| Richardson-Lucy at the sky, (b') | 0.540, 0.221, 0.058, 0.041 (0.861) | 0.0005 | 0.243, 0.039, 0.011, 0.009 (0.302) | 0.0003 |
| L1-L2, (b') | 0.810, 0.363, 0.060, 0.041 (1.274) | 0.0000 | 0.362, 0.077, 0.014, 0.011 (0.464) | 0.0000 |
| Wiener, Gaussian on band 3 (post hoc) | 0.933, 0.630, 0.106, 0.027 (1.694) | 0.0003 | 0.763, 0.272, 0.024, 0.009 (1.068) | 0.0000 |
| Richardson-Lucy, Gaussian on band 3 (post hoc) | 0.640, 0.401, 0.109, 0.020 (1.170) | 0.0000 | 0.258, 0.063, 0.020, 0.008 (0.350) | 0.0000 |

- The transfers with (b'), bands 1 to 4: the Wiener 0.131, 0.589, 1.000, 1.039 and 0.358, 0.824, 1.000, 1.010; Richardson-Lucy 0.543, 0.875, 1.009, 1.021 and 0.992, 1.010, 1.003, 1.006; L1-L2 0.316, 0.772, 1.004, 1.038 and 0.795, 0.959, 1.000, 1.009.
- The real capture, its rise over the stack in bands 1 to 4 and its undershoot, with (b'): the Wiener 0.939, 1.362, 1.227, 1.087 (0.0054); Richardson-Lucy 1.397, 1.422, 1.229, 1.078 (0.0008); L1-L2 1.567, 1.538, 1.227, 1.086 (0.0001). The stack's own undershoot is 0.0000.
- **The claims, as pre-registered:**
  - **Richardson-Lucy and L1-L2 against the Wiener with (b'): it holds on both twins.** Richardson-Lucy leaves 0.062 and 0.144 of the Wiener's undershoot (a third allowed) and L1-L2 0.000 on both (half allowed). The real capture orders them alike: 0.152 and 0.012.
  - **The single Gaussian rings 1.5 times more: not testable as registered.** A Gaussian of (b')'s equivalent width over bands 1 to 4 passes too much of band 3 to be set to it: at the end of each knob's range (the Wiener's noise scale at 1e-4, Richardson-Lucy at its 80 steps, L1-L2's mu at 1e-7) band 3 reads 0.95, 0.95 and 0.93 on the calibrated twin and 0.96 on the other, while band 1 has already reached 65, 1.1 and 6.1 times the truth on the calibrated twin. The ratios the verb printed compare restorations at different band 3 transfers and are not read.
- **Post hoc**, labelled as such: the Gaussian's width fitted on band 3 alone (`--gaussian-band 3`), 2.91 and 1.33 px, so that it can be set to band 3 at all.
  - The Wiener meets band 3 with it on both twins (noise scale 6,590 and 478), and Richardson-Lucy within a step (1.019 at 2 steps, 1.005 at 1). L1-L2 does not: 1.032 at the top of mu's range on the calibrated twin, 0.979 at the bottom on the other, where its 8 passes of 30 conjugate-gradient steps stop short while band 1 has reached 8.3 times the truth. Its rows are left out.
  - **The Gaussian rings LESS, not more.** Matched at band 3, the Wiener's undershoot is 0.0003 against (b')'s 0.0077, and 0.0000 against 0.0018; Richardson-Lucy's 0.0000 against 0.0005 and 0.0003. The prediction is reversed wherever the comparison is matched.
  - It costs error instead: Richardson-Lucy leaves 1.170 against (b')'s 0.861 and 0.350 against 0.302; the Wiener 1.694 against 1.650 and 1.068 against 1.035.
  - On the real capture (2.73 px) the Wiener meets the rise with an undershoot of 0.0038 against (b')'s 0.0054, Richardson-Lucy passes it at 3 steps (1.250) with none against 0.0008, and L1-L2 stops at 1.206 at the bottom of mu's range. Less again, by a smaller margin than on either twin.
- **What it found:**
  - **The order of claim 1 is positivity's.** Richardson-Lucy and L1-L2 both hold the sky at zero, and the trough R3's metric reads lies below the sky, which neither can go; the Wiener has no floor. R7 part 4's Richardson-Lucy with (b'), its floor a tenth of the disk above the sky, dug 0.0084, as deep as the Wiener here. This is a reading across two setups (another count, another band 3), not a measurement made for it.
  - **The trough itself is (b')'s wing, not a gain's ringing.** The wing's profile falls as the cube of the radius, so the kernel claims light far out that the stack's blur may not have, and an inverse puts it back on the disk by taking it off the sky beside the limb. The Gaussian has no such tail and, matched at band 3, its Wiener digs 0.0003 where (b')'s digs 0.0077; R7 part 4's (b), two Gaussians, dug nothing. Not measured with the wing alone, and on the real capture the Gaussian's Wiener still digs 0.70 of (b')'s, so there the wing is not the whole of it.
  - **One knob cannot hold band 3 and spare band 1.** The Wiener set to band 3 leaves MORE error than the stack it restores (1.650 against 1.415, and 1.035 against 0.511). (b') reads bands 2 to 4 about 5 % too blurred (R7 part 4), so the inverse would carry band 3 past the truth, and the noise scale that holds it down (297 to 1,810) cuts band 1 to 0.13 and 0.36 of the truth. L1-L2's mu does the same, less (0.32 and 0.80). Richardson-Lucy's count stops before the inverse is reached, lifts every band together, and is the only one of the three near the ceiling: 1.47 times the jointly fitted per-band oracle with the still layer, 1.07 without.
  - **A matched band 3 measures what each knob does to the bands it was not set on**, so it is a hard test for an inverse whose kernel is wrong at band 3: the Wiener's and L1-L2's knobs spend their range holding band 3 down, and band 1 pays.
- **What it leaves:** #1055's derived gains, fitted jointly over the bands (part 1), set each band's gain from that band's own transfer and noise, where a single scale on a power-law prior with a kernel too wide at band 3 did worse than no restoration at all. Whether they beat the presets is #1055's test, with Richardson-Lucy at the sky and (b') beside them as the inverse to beat (0.861 and 0.302), and a floor at the sky wherever the limb's undershoot is the gate.

### R8 results, part 3: the derived gains against the presets

**Measured** (2026-10-01) with `tianwen planetary gains` (`PlanetaryWaveletGains`) on R7 part 4's stacks (the best 150 of 3,000 by the gradient) and their halves (every other frame, each half its own best 75), in a 256 px window about the disk.
- **The halves' noise** at 0.125 to 0.375 cycles a pixel is 0.80, 0.43 and 0.94 of the white floor read past 0.4 (the calibrated twin, the one without its still layer, the real capture). Without the still layer that floor still holds signal (the stack's band 1 transfer is 0.78).
- **The presets at matched noise** were set to the noise the derived gains with (b') leave on the halves' half difference. On the calibrated twin that is ten times the stack's (0.0186 of the disk against 0.0019), and `Bandpass` and `Combo` reach the bisection's bound, three times their boost, short of it.

Band error against the truth, bands 1 to 4, summed, and the limb's undershoot (the calibrated twin / the one without its still layer):

| | Calibrated twin | Undershoot | Without the still layer | Undershoot |
|---|---|---|---|---|
| The stack | 1.415 | 0.0000 | 0.511 | 0.0000 |
| Part 1's per-band gains fitted jointly to the truth | 0.586 | 0.0022 | 0.282 | 0.0002 |
| Derived, the twin's true kernel | 0.649 (3.15, 1.98, 1.14, 1.10) | 0.0023 | 0.289 (1.34, 1.10, 1.11, 1.01) | 0.0000 |
| Derived, (b') | 2.659 (11.35, -1.50, 1.76, 1.07) | 0.0043 | 0.337 (1.56, 1.07, 1.06, 1.05) | 0.0014 |
| Derived, (b'), a white noise | 2.565 | 0.0049 | 0.306 | 0.0019 |
| Derived, (b'), the finest layer held at 1 (post hoc) | 1.116 (1, 5.67, -0.74, 1.69) | 0.0211 | 0.336 (1, 1.49, 0.91, 1.09) | 0.0027 |
| `PlanetaryDefault` as shipped | 2.872 | 0.2289 | 3.683 | 0.3156 |
| `Bandpass` as shipped | 2.351 | 0.1675 | 2.712 | 0.2330 |
| `Combo` as shipped | 2.295 | 0.1565 | 2.779 | 0.2395 |
| `PlanetaryDefault` at matched noise | 12.145 (boost x2.35) | 0.8920 | 0.829 (x0.13) | 0.0361 |
| `Bandpass` at matched noise | 9.722 (x3, the bound) | 0.8516 | 3.483 (x0.80) | 0.2660 |
| `Combo` at matched noise | 11.090 (x3, the bound) | 0.8510 | 1.368 (x0.28) | 0.0792 |

- With (b') on the calibrated twin the derived gains' band errors are 2.078, 0.497, 0.057, 0.027: band 1 is restored to 2.13 times the truth.
- **The real capture**, its rise over the stack in bands 1 to 4 and its undershoot:
  - derived with (b'): gains 19.06, -2.97, 1.15, 1.24, rise 6.52, 1.84, 1.22, 1.08, undershoot 0.0122;
  - the finest layer held at 1 (post hoc): 1, 9.24, -3.00, 2.25, rise 2.69, 1.81, 1.17, 1.13, undershoot 0.0369;
  - the presets as shipped rise 0.87 to 1.14 in band 1 and 1.55 to 1.93 in bands 2 and 3, with undershoots of 0.16 to 0.23 of the disk.
  - **AutoStakkert's own sharpening** (its 8 % stack of the same capture, drizzled 1.5 times, and the `_conv` copy it sharpened) rises 3.69, 2.13, 1.37 and 1.10 over its stack. Those bands are in its pixels, 1.5 times finer than ours. Its undershoot is 0.0000. Its sky is not clipped (median 125 counts in both), so this is no trough hidden at zero. No RegiStax result of this capture is in the corpus.
- **The claims, as pre-registered:**
  - **The derived gains with (b') beat every preset at matched noise and as shipped: it holds without the still layer and fails on the calibrated twin.**
    - Without it, the presets leave 8.1 to 10.9 times its error as shipped and 2.5 to 10.4 times at matched noise.
    - On the calibrated twin, `Bandpass` and `Combo` as shipped leave 0.88 and 0.86 of its error, and `PlanetaryDefault` 1.08. At matched noise it beats all three, but only at ten times the stack's noise, a point two of the presets cannot reach.
  - **The ringing gate: it fails on both twins.** The undershoot is 0.0043 against 0.0028, and 0.0014 against 0.0010.
  - **Within 10 % of the jointly fitted oracle with the true kernel: it holds without the still layer (1.026) and misses by a hair on the calibrated twin (1.109).**
  - **Within 25 % with (b'): it holds without the still layer (1.196) and fails on the calibrated twin (4.54)**, the miss in band 1 as predicted, but far larger.
  - **The kill line, a preset winning at matched noise, does not fire.** A white noise gives slightly LESS error than the halves' coloured one (2.565 against 2.659, 0.306 against 0.337), so the noise's colour is not the missing term.
- **What it found:**
  - **The derivation is right when the kernel is.** With the twin's true kernel the gains come within 3 and 11 % of the jointly fitted oracle, ring no more than it, and leave a quarter and a tenth of the best preset's error as shipped.
  - **The missing term is the kernel's finest bands, the one R7 part 4 named.** (b')'s band 1 transfer is its model's tail (0.05 at 0.3 cycles a pixel, where the twin's is 0.28), so the Wiener filter there is about twenty, and the finest gain came out at 11 on the calibrated twin and 19 on the real capture.
    - Held at 1 after the fact, the over-restoration moves to the next layer. The gains swing (5.67 then -0.74, and 9.24 then -3.00), and the limb pays: five times the undershoot.
    - Without the still layer, (b')'s core is narrow enough that its finest bands are near the truth, and everything works.
  - **The presets over-sharpen bands 3 and 4 and under-restore band 1 at once**: transfers of 1.3 to 2.0 in band 3 and 0.17 to 0.63 in band 1. They ring a sixth to a third of the disk's brightness below the sky (R3's finding again), forty to two hundred times the derived gains'.
  - **AutoStakkert's sharpening lifts the fine bands with no trough at the limb at all.** How is not known here; its rises are on another grid and no truth judges them.
- **What it leaves:** R8's question is answered. Gains derived from the blur and the noise reach the per-band ceiling given the kernel, and the limb's kernel is not enough for the finest bands of a capture with a still layer. #817's AUTO mode cannot adopt them with (b') as it is. The kernel's fine bands are the measurement still open (#1120, a near-point probe).
- **R9's condition, read against this** (the plan's: "a measured gap to the RL oracle that a classical method cannot close"): **not met on this evidence.** The gap measured here is the kernel's, which a measurement could close, and with the true kernel a classical per-band filter comes within 3 to 11 % of its ceiling. A learned stage would have to learn the kernel's fine bands, the very thing no edge in these captures measures. This is the reading, not a decision: #1056 is the user's to close.

### R8 follow-ups: the ring and the finest band

R8 left two problems: the limb's kernel is its model's tail in the finest band, and sharpening digs a ring below the sky. A fourth literature review (`docs/architecture/planetary-literature/fine-band-and-ringing.md`, the user's request, 2026-10-01) found ways at both. They are taken as four steps, in order, each pre-registered when it starts, one branch and one PR each.

#### R8 follow-up 1: the ring rule, and AutoStakkert's kernel

**Issue:** #1137.

- **Why:** a non-negative unit-sum kernel has a transfer of at most one at every frequency, so a restoration whose end-to-end transfer against the truth exceeds one anywhere has a composite kernel with a negative lobe, which over a bright disk on a dark sky is a ring (theme D). AutoStakkert's own sharpening of the same capture lifts the fine bands with no ring, and how is not documented.
- **Added 2026-10-01, before it was built or measured** (`tianwen planetary ringing`):
  - **The restorations**, on R7 part 4's stacks of both twins (the best 150 of 3,000 by the gradient, a 256 px window):
    - the three presets as shipped, and with their thresholds dropped at a quarter, a half and all of their boost;
    - R8's derived gains with (b') and with the twin's true kernel, and part 1's jointly fitted oracle;
    - the Wiener filter with Conan's prior and (b') at three noise scales a decade apart, the middle one part 2's;
    - Richardson-Lucy at the sky with (b') at 2, 4 and 8 steps;
    - AutoStakkert's kernel (below), carried to our grid.
  - **For each**: the band transfers against the truth in bands 1 to 6 and the largest of them; for a linear one, the composite kernel (its filter times the stack's true transfer against the truth, taken to the image) and its negative mass, the share of its sum below zero; and R3's limb undershoot.
  - **AutoStakkert's kernel**: its 8 % stack of 2022-09-03's Red and the `_conv` copy it sharpened (both 1.5 times drizzled), the shift-invariant kernel up to 15 by 15 taps that takes one to the other by least squares, and the residual's RMS inside 0.9 radii, over 0.9 to 1.3 radii and in the sky past 1.5. On our grid its transfer is read at two thirds of each frequency.
  - **The claims:**
    - Every restoration whose undershoot exceeds 0.003 has a largest band transfer above 1.02, and every one whose largest band transfer is at most 1.00 has an undershoot of at most 0.001.
    - Over the linear restorations, the composite's negative mass ranks the undershoots with a Spearman of at least 0.8.
    - AutoStakkert's sharpening is a linear, shift-invariant filter: the residual in the limb annulus and in the sky is at most twice the interior's. Carried to our twins it lifts no band above 1.1 against the truth and digs at most 0.002.
    - Falsified, for the last: a residual concentrated at the limb or in the sky, a mask or a clamp rather than a kernel.
  - **Clarified while it was built, before anything was measured** (`PlanetaryKernelFitTests`): the negative mass is read within 15 px of the composite kernel's centre, the reach of the ring R3 reads (1.0 to 1.3 radii). Over the whole grid, the faint ripple a hard cut in a transfer leaves far out grows with the area: a Gaussian restored to a narrower Gaussian and cut where the blur passes a thousandth read 1.26, more than its whole sum. The stack's true transfer itself is cut where the truth holds no power.

##### R8 follow-up 1 results

**Measured** (2026-10-01) with `tianwen planetary ringing` (`PlanetaryKernelFit`) on both twins' stacks: 23 restorations each, 46 in all, 34 of them linear.

| Restoration (the calibrated twin / the one without its still layer) | Largest band transfer | Undershoot |
|---|---|---|
| The stack | 0.999 / 1.000 | 0.0000 / 0.0000 |
| The presets as shipped | 1.36 to 1.62 / 1.65 to 2.00 | 0.157 to 0.229 / 0.233 to 0.316 |
| The presets at a quarter of their boost, no thresholds | 1.10 to 1.17 / 1.29 to 1.52 | 0.029 to 0.047 / 0.067 to 0.098 |
| The presets at their full boost, no thresholds | 1.92 to 2.23 / 2.29 to 3.49 | 0.245 to 0.334 / 0.342 to 0.498 |
| R8's derived gains with (b') | 2.133 / 1.048 | 0.0041 / 0.0013 |
| R8's derived gains with the true kernel | 1.031 / 1.005 | 0.0025 / 0.0000 |
| The jointly fitted oracle | 1.014 / 1.004 | 0.0022 / 0.0002 |
| Wiener with Conan's prior and (b'), part 2's noise scale and a decade either side | 1.045 to 1.047 / 1.013 | 0.0077 to 0.0156 / 0.0018 to 0.0066 |
| Richardson-Lucy at the sky with (b'), 2, 4 and 8 steps | 1.028 to 1.033 / 1.010 to 1.075 | 0.0003 to 0.0006 / 0.0003 to 0.0008 |
| AutoStakkert's kernel, carried by 1.50 | 1.753 / 3.895 | 0.0000 / 0.1208 |
| AutoStakkert's transfer measured ring by ring, carried (post hoc) | 1.095 / 1.759 | 0.0001 / 0.0728 |

- **The claims, as pre-registered:**
  - **A ring only with a band transfer above one: it fails, on one restoration of 46.** The Wiener filter at ten times part 2's noise scale on the twin without its still layer digs 0.0066 with no band above 1.013 (its bands run 0.12, 0.52, 0.94, 1.00, 1.01, 1.01). Every other ring deeper than 0.003 comes with a band above 1.02, and both restorations whose largest band is at most 1.00 (the stacks) dig nothing.
  - **The composite's negative mass ranks the undershoots: it fails, and the measure is what failed.** The Spearman over the 34 linear restorations is 0.34, but the stack's own composite, its true blur, which cannot ring, reads 0.11 and 0.88: the stack's transfer measured against the truth is noisy ring to ring in the finest bands, and that noise, not the filter, sets the negative mass.
  - **AutoStakkert's sharpening a linear, shift-invariant filter: by the threshold, no** (the residual over 0.9 to 1.3 radii is 2.06 times the interior's, against two allowed), **and the kernel is not its filter where it matters.** Its stack holds almost no signal in the finest frequencies of its 1.5 times drizzled grid, so the 15 by 15 kernel is free there: a transfer of 9.8 at 0.3 cycles a pixel of its grid and a negative mass of 10.6, numbers of the fit, not of AutoStakkert. Carried to our twins it lifts band 1 to 1.75 and 3.90 times the truth.
- **Post hoc**, labelled as such: AutoStakkert's filter read ring by ring against its own stack (cross spectrum over the stack's power), defined only where the stack holds signal, up to about 0.15 cycles a pixel of its grid (0.23 of ours).
  - There it lifts 1.49 at 0.05 and 3.16 at 0.1; past that the stack holds nothing to read it by, and it is taken as one.
  - The kernel explains the sharpened copy to 1.2 % of its spread inside the disk, 2.4 % over the limb annulus and 0.5 % in the sky: nearly linear, a little less so at the limb.
  - Carried to the calibrated twin, AutoStakkert's measured filter lifts no band past 1.095 and digs 0.0001. Carried to the twin without its still layer, whose stack is already sharp, it lifts 1.61 and 1.76 and digs 0.073.
  - **So AutoStakkert has no ring cure of its own.** Its fixed sharpening suits this capture's blur, which the calibrated twin copies, and stops near the truth; on a sharper stack the same filter rings like the presets.
- **What it found:**
  - **The ring rule holds one way only.** A linear filter that lifts a band past the truth rings, every time here, and the deeper the further past (the presets from a quarter to their full boost: 0.03 to 0.50 of the disk). But a steep cut rings too without lifting anything: a Wiener filter held hard at band 3 is a steep low-pass against the truth, and its Gibbs lobe digs as deep as a sharpening's. On the calibrated twin its coarse bands sit at 1.045, so the claim is met there, but its ring deepens with the cut (0.0077 to 0.0156) while that lift stays where it is. So the fix is the composite kernel held non-negative, as follow-up 2 plans (Magain), not a transfer held under one, which would pass the Wiener's ring.
  - **A floor at the sky beats both.** Richardson-Lucy at the sky lifts band 1 to 1.075 on the twin without its still layer and digs at most 0.0008: positivity clips the negative lobe whatever made it.
  - **The negative mass needs a clean blur.** Read through the stack's measured transfer it measures that transfer's noise; follow-up 2 reads the composite through the twins' true kernels instead (their per-frame PSFs, R8 part 1).
  - **The derived gains with the true kernel ring no more than the oracle** (0.0025 against 0.0022, and none), their largest band 1.031 and 1.005: restoring to the truth and no further is ring-free in practice.

#### R8 follow-up 2: the ring fixed

**Issue:** #1138.

- **Planned:** R8's derived gains fitted under the constraint that the composite kernel toward the pupil's diffraction PSF stays non-negative (Magain, Courbin and Sohy 1998), a small quadratic program, the composite read through the twins' true kernels (their per-frame PSFs), never through a transfer measured against the truth, whose noise follow-up 1 found sets the negative mass; a non-negative composite, not a transfer held under one, which a steep Wiener cut rings past (follow-up 1); the limb fit's disk as its own channel with only the residual sharpened (Lucy 1994, Yuan et al. 2007); PlanetFlow's per-layer weights feathered to zero at the limb. Each against the presets as shipped and at matched noise, on both twins and the real capture. Pre-registered when it starts.
- **Added 2026-10-01, before it was built or measured** (`tianwen planetary dering`):
  - **The stacks**: R7 part 4's on both twins (scored against their truths) and on 2022-09-03's Red, in a 256 px window.
  - **The sharpenings** each fix is put on: the three presets (their gains and thresholds, the thresholds carried from the master's units to the window's, where the sky is zero and the disk one), and R8's derived gains with the twin's true kernel and with (b'). The presets as shipped, sharpened on the master and clamped at its zero as the stacker does, are reported beside them.
  - **The four fixes**:
    1. **A floor at the sky**: the sharpened plane held at or above the sky's level (zero, normalised), the floor Richardson-Lucy and L1-L2 kept in part 2.
    2. **The limb as its own channel** (Lucy 1994, Yuan et al. 2007): the limb fit's sharp model through (b') taken from the stack, only the residual sharpened, and the sharp model added back through the pupil's diffraction alone, which is non-negative.
    3. **Gains feathered at the limb** (PlanetFlow): each layer's boost scaled by a weight that is one inside the disk and falls linearly to zero at the limb over 2^(j+1) px for layer j, so the sky is the stack's own.
    4. **A non-negative composite** (Magain, Courbin and Sohy 1998): R8's derived gains refitted under the constraint that their filter times the kernel, taken to the image, is at or above zero within 15 px, a quadratic program over the four gains; with the true kernel on the twins and with (b') everywhere.
  - **The true kernel**, on the twins, is the stack's transfer read ring by ring against the truth where the truth holds at least a thousandth of its power at the second ring, smoothed over five rings: follow-up 1 found the raw reading's ring-to-ring noise set the negative mass (the stack's own blur read 0.88). The per-frame PSFs the plan named register at shifts the stacker does not report. **A control**: through it, the stack's own composite reads a negative mass of at most 0.01, or the composite is not read.
  - **Scored**: R3's band error in bands 1 to 4 inside 0.9 radii, the limb's undershoot, and the limb profile's error against the truth over 0.8 to 1.2 radii (a rind left inside the limb is caught there, where the undershoot cannot see it).
  - **The claims:**
    - The floor takes every undershoot to at most 0.001, leaves the band errors inside 0.9 radii unchanged within 1 %, and cuts the presets' limb profile error by at least a third.
    - The limb channel takes the presets' undershoot from 0.16 to 0.32 of the disk to under 0.02 and halves their limb profile error, with the band errors inside 0.9 radii within 5 %.
    - The feathered gains take every undershoot under 0.01, at a cost of at most 10 % in bands 1 and 2 inside 0.9 radii.
    - The non-negative composite with the true kernel digs at most 0.001 and costs at most 5 % of the derived gains' summed error. With (b') on the calibrated twin it leaves the finest gain within 20 % of the unconstrained 11.35: a constraint on a composite is only as good as its kernel, and (b')'s finest band is its model's tail.
    - On the real capture, every fix's undershoot and its rise over the stack per band are reported beside the presets as shipped.

##### R8 follow-up 2 results

**Measured** (2026-10-01) with `tianwen planetary dering` (`PlanetaryDering`, `PlanetaryWaveletGains.FitNonNegative`, the preparation shared with `planetary gains` in `PlanetaryWindowedStack`, which reproduces R8's numbers exactly). A master unit is 5.4 to 5.5 disks, so the presets' thresholds were carried by that.

Band error summed over bands 1 to 4 inside 0.9 radii, the limb's undershoot, and the limb profile's error over 0.8 to 1.2 radii (the calibrated twin / the one without its still layer):

| | Error | Undershoot | Limb profile error |
|---|---|---|---|
| The stack | 1.415 / 0.511 | 0 / 0 | 0.031 / 0.009 |
| `PlanetaryDefault` as shipped (the master, clamped at its zero) | 2.872 / 3.683 | 0.229 / 0.316 | 0.152 / 0.197 |
| `PlanetaryDefault` plain, in the window | 3.288 / 4.342 | 0.254 / 0.375 | 0.174 / 0.231 |
| floored at the sky | 2.975 / 3.829 | 0.0017 / 0.0016 | 0.080 / 0.101 |
| the limb as its own channel | 2.335 / 3.173 | 0.0145 / 0.0055 | 0.012 / 0.004 |
| feathered at the limb | 2.611 / 3.433 | 0 / 0 | 0.059 / 0.069 |
| `Bandpass` plain / floored / channel / feathered | 2.983, 2.756, 2.146, 2.372 / 3.624, 3.230, 2.592, 2.777 | 0.204, 0.0001, 0.0152, 0 / 0.284, 0.0001, 0.0058, 0 | 0.152, 0.086, 0.013, 0.054 / 0.200, 0.106, 0.003, 0.060 |
| `Combo` plain / floored / channel / feathered | 2.859, 2.636, 2.113, 2.283 / 3.639, 3.247, 2.694, 2.857 | 0.186, 0.0001, 0.0142, 0 / 0.285, 0.0001, 0.0054, 0 | 0.141, 0.079, 0.013, 0.053 / 0.190, 0.101, 0.003, 0.060 |
| R8's derived gains with (b'), plain | 2.659 / 0.337 | 0.0043 / 0.0014 | 0.015 / 0.003 |
| the same under a non-negative composite through (b') | 0.713 / 1.071 | 0.0103 / 0.0004 | 0.011 / 0.012 |

- The non-negative composite through (b') took the gains to 3.01, 1.60, 1.26, 1.28 on the calibrated twin (from 11.35, -1.50, 1.76, 1.07) and to 0.01, 1.14, 1.02, 1.04 without the still layer (from 1.56, 1.07, 1.06, 1.05).
- **The real capture** (rise over the stack in bands 1 to 4; undershoot): `PlanetaryDefault` plain 1.28, 2.15, 2.16, 1.66 (0.260), floored (0.0020), as a limb channel 1.10, 1.75, 1.58, 1.17 (0.0117), feathered 1.20, 1.91, 1.74, 1.38 (0); `Bandpass` and `Combo` alike (0.19 to 0.21 plain, at most 0.0004 floored, 0.011 to 0.012 as a channel, 0 feathered). R8's derived gains with (b') 6.52, 1.84, 1.22, 1.08 (0.0122); under a non-negative composite, its finest gain 19.06 down to 6.25, 2.55, 1.23, 1.07, 1.03 (0).
- **The claims, as pre-registered:**
  - **The floor:** every undershoot at most 0.001 fails, on `PlanetaryDefault` only (0.0017, 0.0016): what is left is the sky's own noise, amplified 4.8 times and half clipped, raising its mean, not a ring. The band errors within 1 % fails in the good direction: they FELL 7 to 12 %, because a ring outside the disk reaches the coarse bands inside it. The presets' limb profile error cut by a third holds (by half).
  - **The limb as its own channel:** the presets' undershoot under 0.02 holds (0.005 to 0.015; 0.011 to 0.012 on the real capture). Their limb profile error halved holds: 11 to 64 times smaller. The band errors within 5 % fails in the good direction: 26 to 29 % lower.
  - **The feathered gains:** both hold. No undershoot anywhere, and bands 1 and 2 no worse (better).
  - **The non-negative composite with the true kernel: not read.** The control failed: through the true kernel as registered, the stack's own composite has a negative mass of 0.31 and 0.50. The registered cut, where the truth holds under a thousandth of its second ring's power, zeroes every ring past the mid bands on Jupiter, and with it the derived gains' bands 1 and 2 (2.170 summed, against R8's 0.649).
  - **With (b') on the calibrated twin, the finest gain within 20 % of the unconstrained 11.35: it fails, and the constraint did what was not predicted.** It took the finest gain to 3.01 and the summed error from 2.659 to 0.713, within 22 % of the jointly fitted oracle (0.586) and below part 2's Richardson-Lucy at the sky (0.861): the best result yet with a kernel the capture itself gives. The composite reached the finest layer through its leakage into the bands (b') does measure.
- **Post hoc**, labelled as such: the true kernel with R8's cut (`--true-floor 1e-6`). The derived gains reproduce R8 (0.648 and 0.289), but the control still fails (0.11 and 0.89): smoothed or not, a transfer measured against the truth has lobes of its own, and gains held so the composite stays non-negative through it fight those lobes (0.648 to 2.036, 0.289 to 1.167). The constraint needs a smooth kernel; (b') is one.
- **What it found:**
  - **The limb as its own channel is the fix for the presets.** It removes the ring (under 0.015 of the disk), makes the limb's profile 11 to 64 times truer, and lowers the error inside the disk by about a quarter, because the limb's step was what the coarse bands carried inward. Its residual ring, a twentieth to a seventieth of a preset's, is most likely the limb model's misfit (not measured apart).
  - **Feathered gains remove the ring entirely and cost nothing inside**, but leave the limb's profile five to twenty times worse than the channel does: the limb is simply not sharpened. **The floor** removes the trough below the sky but keeps the bright rind inside the limb (a limb profile error of 0.08 to 0.10).
  - **A non-negative composite through a smooth model kernel rescues the derived gains where the kernel's finest band is wrong** (11.35 to 3.01, 2.659 to 0.713), and **over-constrains where the kernel is narrow**: a narrow kernel leaves no room for any finest-layer gain above one (the a trous detail is a zero-sum kernel), so on the twin without its still layer it removed the layer (0.337 to 1.071). Restoring toward a target a little wider than the truth (Magain's target PSF), rather than the truth itself, is the relaxation it needs.
  - **Through a measured kernel, a composite cannot be held non-negative usefully**: its own lobes set the constraint.
- **What it leaves:** the limb channel is ready to be put on the stacker's sharpening, beside the presets the user tuned (#1143, the user's call). The non-negative composite toward a target a little wider than the truth goes into follow-up 3, with the kernel it measures.

#### R8 follow-up 3: the finest band measured

**Issue:** #1139.

- **Planned:** three ways to the kernel's finest band, each judged against the twins' true transfer at 0.3 cycles a pixel:
  - a physical kernel built from what is known (the obstructed pupil, the pixel, the resampling kernel, the warp the alignment points leave, the air's r0 from the spectral ratio), with only a few static aberration terms and the halo fitted to the limb, in Fourier space;
  - a direct, oversampled edge profile over the limb, its albedo flattened by the stack's zonal mean;
  - the stack's spectrum against an OPAL map of another year at the capture's geometry, the object's slope supplied, never fitted (Fetick et al. 2020).
- Then R8's derived gains with the best of them. Pre-registered when it starts.
- **Pre-registered 2026-10-02, before anything was built or measured** (`tianwen planetary finest-band`), part 1, the two direct reads; the physical kernel (a) and the gains with the best of the three are part 2, pre-registered when it starts:
  - **The stacks**: R7 part 4's (the best 150 of 3,000 frames by the gradient, global, plain, Lanczos-3) of three twins, each against its truth: the calibrated twin (`red-3k-final`), the same without its still layer (`r7/nostill`) and the warped one (`r5/c065l10`, 0.65 px over 10 px). The real 2022-09-03 Red is read, not judged.
  - **The target**: the oracle, `PlanetaryInverse.Measure` of the stack against its truth, at 0.1, 0.2 and 0.3 cycles a pixel (R7 part 4 read 0.54, 0.37 and 0.28 on the calibrated twin, 0.50, 0.26 and 0.11 on the warped one). The truths are rendered through the pupil's diffraction, so every transfer here is over diffraction.
  - **(b) The edge, read directly**:
    - every pixel from 8 px inside to 8 px outside the limb fit's outline, except within 45 degrees of the side the phase darkens, where the terminator bends it; each pixel is divided by the stack's own zonal brightness at its latitude (`PlanetaryBelts.FromImage`, read inside 0.9 radii), so the belts do not move the edge;
    - binned by its signed distance from the outline at a tenth of a pixel, the bins differentiated into a line spread, and the same done to the limb fit's sharp model (`PlanetaryLimbFit.SharpModel`), the true edge;
    - the transfer is the line spread's Fourier transform over the model's, which for a round kernel is its radial transfer.
    - **Its self-check**: read on each twin's truth in place of the stack, it must give one within 0.05 from 0.1 to 0.3 cycles a pixel, or the sharp model's edge is not the truth's and (b) is not read.
  - **(c) The spectrum, against another year**:
    - the stack's ring power inside 0.9 radii (the interior only, R8 part 3's cosine taper), less its halves' noise power, over the power of the 2024d OPAL map in the same filter rendered at the capture's geometry through the pupil's diffraction; the transfer is the root of that ratio. The twins are of 2022b, so the object's spectrum is another year's, its slope supplied, never fitted (Fetick et al. 2020).
    - **Its kill line**: 2024d's own power over 2022b's, both rendered at the geometry with no blur, must stay within 20 % of one from 0.1 to 0.3 cycles a pixel, or a year's texture is not the object's spectrum and (c) is not read.
  - **Pass**: on each twin, (b) and (c) within 0.05 of the oracle at 0.2 and at 0.3 cycles a pixel, and nearer it than the limb's (b'), which read 0.05 at 0.3 against 0.28 on the calibrated twin.
  - **The real capture**: (b) is also read in two sectors, along R7a's axis (120 degrees on the sensor) and across it, to say how elongated that night's kernel is in band 1.
  - **Clarified while it was built, before anything was measured on a twin** (`PlanetaryFinestBandTests`, a limb-darkened disk of radius 50 blurred by a 1.2 px Gaussian):
    - **The edge is read 16 px either side, under a window flat over its middle half.** Read 8 px either side under a Hann window, as written, it read the Gaussian 0.033 high at 0.2 cycles a pixel: the limb darkening's slope inside the disk runs to the window's end. At 16 px it reads it within 0.006 at 0.1, 0.2 and 0.3.
    - **The spectrum is read on each plane less itself smoothed by a 6 px Gaussian.** The disk's own shape holds most of its power and leaks through the taper into every ring alike, which pulled a blurred texture's ratio toward one (0.398 against 0.321 at 0.2). High-passed, it reads within the two textures' own difference, 6 to 15 %, which is what another year's map can at best give.

##### R8 follow-up 3 results, part 1 (2026-10-02)

- **The reads** (`tianwen planetary finest-band`, each stack the best 150 of 3,000 frames; transfers over the pupil's diffraction at 0.1, 0.2 and 0.3 cycles a pixel):

  | | the oracle | (b'), the limb fit's kernel | (b), the limb's edge | the edge's self-check | (c), the spectrum over 2024d |
  |---|---|---|---|---|---|
  | calibrated twin | 0.541, 0.372, 0.282 | 0.481, 0.182, 0.054 | 0.518, 0.320, **0.271** | holds (within 0.032) | 0.462, 0.346, 0.329 |
  | the twin without its still layer | 0.874, 0.808, 0.743 | 0.862, 0.747, 0.640 | 0.845, 0.748, **0.741** | holds (0.035) | 0.727, 0.752, 0.773 |
  | the warped twin | 0.498, 0.258, 0.116 | 0.419, 0.094, 0.011 | 0.470, 0.197, 0.149 | **fails** (0.117) | 0.424, 0.249, 0.127 |
  | the real 2022-09-03 Red | | 0.431, 0.082, 0.007 | 0.522, 0.266, 0.207 | | 0.486, 0.214, 0.107 |

- **(b), the edge, reads the finest band; by the letter it fails the claim.** At 0.3 cycles a pixel it reads the oracle within 0.011 and 0.002 on the two twins whose self-check holds (the limb's kernel reads 0.054 and 0.640 there, against 0.282 and 0.743). At 0.2 it reads 0.052 and 0.060 low, past the 0.05 claimed. On the warped twin its self-check fails (the truth's own edge reads 0.88 at 0.3 against the limb fit's model), so it is not read there: the limb fit of a warped stack is not that stack's edge.
  - **Found later, and mended (#1468, from #1367): the edge's reference lacked a detector's pixel.**
    - A plain render with no warp (a uniform map at 40 to 120 px radii) read 5 to 10 % short at 0.3 cycles a pixel (0.905 to 0.953), so the self-check's failure was not the warp's alone.
    - **The edge read itself is right.** Against a render that integrates each pixel as a box, the same render's edge reads one within 0.012 to 0.3 at all three radii.
    - **The reference was the cause.** The limb fit's sharp model takes a pixel as the mean of 2x2 cells, each holding its limb darkening at the cell's centre. That leaves out a box of half a pixel, sinc(f / 2): 0.996, 0.983 and 0.963 at 0.1, 0.2 and 0.3. A 2x2-point render reproduces that loss exactly. The derived kernel took the missing box for blur, so the gains undid a box the truth itself carries.
    - **The fix:** wherever the sharp model is a reference or a target, it is taken through `PlanetaryLimbFit.DetectorPixel` (sinc(fx / 2) sinc(fy / 2)) first: the sharpening's window (`PlanetaryLimbWindow.Through`), `PlanetaryFinestBand.MasterEdge` and the `finest-band` verb.
    - **Rules, set before measuring (on #1468), both held:**
      1. The plain render reads within 0.05 of one to 0.3 at all three radii: 0.049, 0.030 and 0.015 at 40, 80 and 120 px, against today's 0.935 at 80 px.
      2. On the three truth twins at strength 1, the bands 1 to 4 error (summed over channels) went 0.647 to 0.630 on the calibrated Red and 8.177 to 8.131 on the colour Jupiter, and 4.038 to 4.046 (+0.2 %) on the 2022-10-09 Saturn. The limb profile error moved by at most +1.0 %.
    - **Reported, not gated** (`planetary judge`, the globe's gain on what both hold, bands 1 to 3, before and after):
      - EdgeHD Saturn 0.623 / 1.181 / 0.977 to 0.629 / 1.210 / 0.991;
      - the other three moved by under 1 %.
    - The ±3 % that remains on a render follows the limb fit's own parameters (its limb darkening 0.971 against the render's 0.95 at 40 px), which a model read against a truth it did not fit cannot avoid.
- **(c), the spectrum, is not read: its kill line fires.** 2024d's texture power over 2022b's, both at the capture's geometry, is 1.33 from 0.10 to 0.15 cycles a pixel and 0.66 from 0.15 to 0.20; a year's belts are not another year's below 0.2 cycles a pixel.
  - Post hoc, not claimed: from 0.2 to 0.3 the two years agree within 5 % (1.005, 1.047), and there (c) reads 0.329, 0.773 and 0.127 at 0.3, each within 0.05 of the oracle, on all three twins. The finest band's texture is a year-free statistic where the coarse bands' is not.
- **The real capture's finest band is there.** Its edge reads 0.207 at 0.3 cycles a pixel where the limb fit's kernel said 0.007: R8 part 3 derived its gains through a finest band the kernel's tail had put at nothing (#1120). Read along R7a's axis and across it, the edge is lower along it at 0.1 and 0.2 (0.547 against 0.575, 0.275 against 0.306), as an elongated blur would be; at 0.3 the two sectors (0.157, 0.016) are a third of the limb each, one of them beside the terminator's arc, and do not agree with the whole (0.207): too noisy to read.
- **What it leaves**: part 2 takes the edge's transfer into R8's derived gains, beside the physical kernel (a), pre-registered when it starts.
- **Part 2 pre-registered 2026-10-02, before any of it was measured** (`planetary finest-band` prints (a); `planetary gains` derives with (b) and (a)):
  - **(a) The physical kernel**: a lucky stack's residual seeing as Fried's short-exposure transfer, exp(-A u^(5/3) (1 - u^(1/3))) with u the frequency over the cutoff D / lambda (0.942 cycles a pixel here), times a Gaussian for what the alignment leaves, beside a share of the light in a wide halo (`PhysicalKernel`). Its four numbers are fitted to the edge (b) from 0.02 to 0.35 cycles a pixel and carried on to the cutoff in that shape, where the edge is noise. Built and checked first: a kernel of this shape is fitted back within 0.01 to 0.45 cycles a pixel from an edge read only to 0.35.
  - **The stacks** as part 1's, and R8 part 3's gains (`PlanetaryWaveletGains.Fit`, the Wiener-weighted joint fit with the disk's own term), scored as R8 part 3 scores them: the band error summed over bands 1 to 4 inside 0.9 radii.
  - **Claims**:
    1. (a) reads the oracle within 0.05 at 0.2 and at 0.3 cycles a pixel on the calibrated twin and on the twin without its still layer.
    2. The gains derived with (a) come within 15 % of the same gains with the true kernel (R8 part 3: 0.648 and 0.289, read again in the same run) on both twins.
    3. On the real 2022-09-03 Red, the gains derived with (a) keep the finest gain under 3 (with (b') it was 6.52).
  - **Read, not claimed**: the gains with (b) itself, its noisy finest band clamped to [0, 1], and with (a) under a non-negative composite (follow-up 2's `FitNonNegative`).

##### R8 follow-up 3 results, part 2 (2026-10-02)

- **(a), the physical kernel fitted to the edge**, at 0.1, 0.2 and 0.3 cycles a pixel: 0.542, 0.315, 0.191 on the calibrated twin (the oracle 0.541, 0.372, 0.282), 0.833, 0.766, 0.669 without its still layer (0.874, 0.808, 0.743), 0.479, 0.245, 0.144 on the real capture. It spends its halo on the edge's shape (0.21, 0.14 and 0.35 of the light): Fried's transfer does not flatten as the edge does between 0.2 and 0.3 cycles a pixel (0.320 to 0.271 on the calibrated twin), and with its Gaussian at zero it cannot.
- **The gains** (R8 part 3's, the band error summed over bands 1 to 4; the calibrated twin / the one without its still layer):

  | derived through | error | over the true kernel's | the finest gain, twins / real |
  |---|---|---|---|
  | the stack itself | 1.415 / 0.511 | | |
  | (b'), the limb fit's kernel | 2.659 / 0.337 | 4.10 / 1.17 | 11.35, 1.56 / 19.06 |
  | (b), the limb's edge | 0.916 / 0.377 | 1.41 / 1.31 | 4.08, 1.49 / 5.07 |
  | (a), the physical kernel on the edge | 0.925 / 0.359 | 1.43 / 1.24 | 4.89, 1.49 / 5.78 |
  | (a) under a non-negative composite | 0.874 / 1.016 | 1.35 / 3.52 | 2.59, 0.02 / 3.25 |
  | the true kernel | 0.649 / 0.289 | 1 | 3.15, 1.34 |
  | per-band gains fitted jointly to the truth | 0.586 / 0.282 | | |

- **The claims, as pre-registered: all three fail.** (a) reads the oracle 0.06 to 0.09 low at 0.3 cycles a pixel (claimed within 0.05); the gains through it come within 43 % and 24 % of the true kernel's (claimed 15 %); the real capture's finest gain is 5.78 (claimed under 3).
- **What it did, though**: through the limb's edge, R8's derived gains IMPROVE the calibrated twin's stack (0.92 against its 1.415) where through the limb fit's kernel they made it nearly twice as bad (2.659), and the real capture's finest gain falls from 19 to 5. The edge reads the kernel where its pixels are many (to about 0.3 cycles a pixel); the gains lean on the kernel across all of band 1, to 0.5, where the edge is noise (the real capture's reads 0.325 at 0.4, above its 0.207 at 0.3) and the physical shape carries on from a fit that already missed.
- **What it leaves**: a kernel measured to the cutoff, not the 0.3 cycles a pixel a limb gives. That is what step 4 (#1140) is for: a near-point probe (a moon's shadow, #1120), a defocus burst, or a multi-frame blind deconvolution, each of which sees the kernel itself rather than an edge it was blurred over. Step 3 is done.

#### R8 follow-up 4: heavier probes, only if follow-up 3 falls short

**Issue:** #1140 (parts 1 to 3); the defocused burst, which needs a night, is a bench item, #1155.

- **Planned:** marginal multi-frame blind deconvolution with torchmfbd (MIT; PyTorch's support for the GTX 1070 first); a Galilean moon's shadow on the disk as a near-point probe (#1120 finds the captures); a short defocused burst after a capture, driven through the focuser, simulated on the twin first.
- **Pre-registered 2026-10-02, part 1, before the probe was built or anything was measured with it** (`tianwen planetary finest-band --moons`): a Galilean moon BESIDE the disk, read as a near-point source. A shadow waits for a capture that has one; the blind deconvolution and the defocus burst are later parts.
  - **The moons are in 2022-09-03's field after all.**
    - Meeus' low-accuracy theory (Astronomical Algorithms, chapter 44; `GalileanMoons`, within 0.006 radii of his example 44.a) puts Europa 1.95 radii out at 12:11 UT, Ganymede 3.52 and Io 5.10. At 0.497"/px they are 2.15, 3.63 and 2.51 px across.
    - All four stacks show a compact source at each, 1.94, 3.49 and 5.10 radii out by the limb fit's 49 px radius.
    - So R7 part 4's "nothing past 1.6 radii stands more than 3 ADU over the sky" was wrong, and #1120's premise with it.
    - Their places also fix the image's north (about 154 degrees, not mirrored), where the limb fit gives only the axis. (Measured: the
      moons chose 159.3 degrees, the limb fit's own end, not mirrored; 154 was a rough reading of three peaks by eye.)
  - **Europa is the probe.** A uniform disk's transfer first reaches zero at 1.22 over its diameter: 0.57 cycles a pixel for Europa, past Nyquist, against 0.49 for Io and 0.34 for Ganymede. Io is read to 0.4 and Ganymede to 0.25, as checks.
  - **The read** (`PlanetaryMoonProbe`):
    - the stack, registered and normalised as the window is; a 33 px square about the moon, less a plane fitted to its rim between 13 and 16 px, under a round taper flat to 12 px;
    - the model: a uniform disk of the ephemeris' diameter, through the pupil's diffraction, smeared along the moon's track over the frames' span, of unit flux; its place is the cross-correlation's climbed peak (`PhaseCorrelation.ClimbPeak`);
    - the transfer in each ring: the cross-spectrum's real part over the model's power, over the read's own flux (its zero frequency). It is the kernel within 16 px, as the edge's is;
    - its noise: half the difference between the same read on the two half-stacks.
  - **The twins**:
    - step 3's three (calibrated, without its still layer, warped), made again with Europa (`planetary degrade --moons 2.5`: every moon within 2.5 radii, at its ephemeris place as the frames go, in the frames and in the truth);
    - its surface brightness is set once, from the real stack's Europa flux, before any twin's transfer is read.
  - **The target**: the oracle, at 0.1, 0.2, 0.3, 0.4 and 0.45 cycles a pixel.
  - **Pass**: on each twin, Europa reads the oracle within 0.03 from 0.1 to 0.45 cycles a pixel, or within twice its halves' noise where that is larger. That is the band step 3 left: the edge is noise past 0.3.
  - **The real capture** (Red, the first 3,000 frames, as before):
    - Europa, Ganymede and Io agree within twice their noise where each reads (to 0.25), or the kernel is not the same 47" and 125" from the centre. The differential tilt a registration on the disk leaves grows with distance, and Europa, the nearest, would then be only a bound on the disk's kernel.
    - Europa past 0.3 is the measurement this part is for: read, not judged. Beside it, how far a limb darkening of mu^0.2 would move it.
  - Part 2, pre-registered when it starts: R8's gains through a kernel taken from the edge to 0.3 and from Europa past it.

##### R8 follow-up 4 results, part 1 (2026-10-02)

**Measured** with `planetary finest-band --moons` on step 3's three twins made again with Europa (`planetary degrade --moons 2.5
--moon-level 0.76`, the level from the real stack's Europa flux, 2.754 over its disk, set before any twin was read), and on the real
2022-09-03 Red, each the best 150 of the first 3,000 frames. The twins' frames are rendered on a grid twice as wide once a moon is
asked for (512 px rather than 256), so they are new twins, not step 3's with a moon added.

| twin | the oracle at 0.1, 0.2, 0.3, 0.4, 0.45 | Europa's read | its noise | its light in the square, of the 2.75 put in |
|---|---|---|---|---|
| calibrated | 0.541 0.357 0.283 0.225 0.201 | 0.790 0.491 0.387 0.415 0.365 | 0.004 to 0.030 | 1.85 (67 %) |
| without its still layer | 0.873 0.810 0.738 0.656 0.479 | 1.028 0.972 0.864 0.756 0.690 | 0.003 to 0.015 | 2.28 (83 %) |
| warped | 0.489 0.257 0.114 0.055 0.035 | 0.717 0.340 0.174 0.091 0.026 | 0.005 to 0.015 | 1.81 (66 %) |

- **The claims, as pre-registered: both fail.**
  - On every twin Europa reads above the oracle at every frequency, by far more than 0.03 or twice its noise: 0.25 too high at 0.1 on the
    calibrated twin.
  - On the real capture the three moons do not agree. At 0.2 cycles a pixel Europa reads 0.279, Ganymede 0.226 and Io 0.161, against
    noise of 0.004 or less, falling with the moon's distance from the disk. So Europa is only a bound on the disk's kernel, as the
    pre-registration said it would then be.
- **Why the twins fail: the read's normalisation, not its shape.**
  - The read is over its own flux, the light inside its square less the rim's plane. A halo puts light past the rim: the still layer's
    and the 5 % scatter's (a 5" core with an r^-3 tail).
  - The square holds 67 %, 83 % and 66 % of what each twin put in, and up to 0.3 cycles a pixel the read's excess over the oracle is
    about one over that: 1.37 to 1.46 on the calibrated twin, 1.17 to 1.20 without the still layer.
  - The pre-registration's "it is the kernel within 16 px, as the edge's is" was wrong. The edge's step is read over the disk, whose
    halo fills the line spread; a point's halo leaves the square.
- **Explored after the claims failed, not pre-registered** (`--moon-reach`, `--moon-quadratic`; the probe's self-check on the truth; a
  read in two sectors; the oracle registered by correlation):
  - **A wider square does not bring the halo back robustly.** At 24 and 32 px the rim lies on the planet's own glow, 14 px past the
    limb at 32 px, where neither a plane nor a quadratic surface fits. The truth's own read then holds 2.47 to 2.89 of the 2.75 put in,
    and one half stack's read went wild (noise 1.1). The 16 px plane is the stable read.
  - **Read on its truth, Europa gives 1.02, 1.00, 0.97, 0.93 and 0.91 at 0.1 to 0.45.** That is the twin's own rendering: a 2 px disk
    drawn on the render's half-pixel grid aliases its sharp edge into the finest band, which the probe's analytic disk does not.
  - **Over its truth's read, Europa's shape is the oracle's on the twin without a still layer.** The ratio to the oracle holds at 1.155
    to 1.18 from 0.1 to 0.4. With the still layer it climbs past 0.3, to about 2 at 0.4 on the calibrated twin (noise there 7 %).
  - **That is not a misregistered oracle.** Registered onto its truth by correlation rather than by the limb fit, every stack lay within
    0.02 px of where the limb fit put it and the oracle did not move by more than 0.002. What makes the still layer's moon differ past
    0.3 is open; its frozen phase screen's PSF is not round, and its phase is one candidate.
  - **Every stack's kernel is anisotropic, along the planet's own axes** (`AnElongatedKernelReadsItsTwoDirectionsInTheirSectors`).
    - In a sector 30 degrees about the planet's axis Europa reads higher than about its equator: at 0.2 cycles a pixel 0.568 against
      0.421 on the calibrated twin, 0.399 against 0.282 on the warped one, 0.303 against 0.233 on the real capture.
    - A frame is placed across the belts by the belts and along them only by the limb (R5 part 3), so the registration's error, part of
      the stack's kernel, is wider along the equator.
    - The oracle is read through the planet's own power, which the belts put across them, so it sees the axis's direction more than a
      moon's read, which weighs every direction alike.
- **The real capture, read post hoc** (`posthoc_tilt` in the scratch, not pre-registered):
  - Io and Ganymede over Europa fit one extra jitter whose variance grows as the square of the moon's distance from the disk's centre.
    Io's extra is 0.69 px^2 at both 0.2 and 0.3, and both moons give the same coefficient, 0.031 px^2 per radius^2.
  - That is tilt anisoplanatism: a layer high enough for 47" to decorrelate its tilt, which a registration on the disk leaves in
    everything off its centre, the limb included.
  - Carried in to the limb on that law, Europa reads 0.145, 0.091 and 0.077 at 0.3, 0.4 and 0.45, where step 3's physical kernel
    extrapolated 0.144, 0.096 and 0.084. Below 0.2 the two disagree, as the normalisation above says they must.
- **What it leaves**: a moon reads the kernel's SHAPE and its DIRECTIONS out to 0.45 cycles a pixel, but not its level, which its halo
  sets outside any square the planet's glow allows; and on a real capture it reads the kernel where it is, which is not where the limb
  is. Neither gives R8's gains the finest band by itself.
  - Part 2 as planned (the gains through a kernel spliced from the edge and Europa) would rest on a scale and a distance law that no
    pre-registered measurement here supports, so it is not run.
  - What the step still holds: the 2-D kernel (R8 part 1 put an exact one at 13 to 21 % past the best isotropic filter, and every stack
    here is elongated along the planet's axes), the multi-frame blind deconvolution and the defocus burst. Those are #1140's to pick
    from.

##### R8 follow-up 4, part 2: an elongated kernel off the limb's edge

- **Pre-registered 2026-10-02, before anything was built or measured** (`tianwen planetary elongated`): an ELONGATED kernel read off the
  limb's edge, the part of R8 part 1's exact 2-D kernel a capture can measure (its anisotropy, never its phase).
  - **Why.** R8 part 1's exact 2-D kernel left 21 % less error than the best isotropic filter with the still layer and 13 % without, from
    its anisotropy and its phase together. Part 1 found every stack's kernel wider along the planet's equator, where only the limb places a
    frame (R5 part 3).
  - **(e), the elongated kernel**:
    - the edge (step 3's (b)) read in two sectors: the limb points within 30 degrees of the planet's axis (the poles), whose edges profile
      the kernel along the axis, and those within 30 degrees of its equator (the sunlit limb only, the terminator's arc left out as before);
    - step 3's physical kernel (a) fitted to the axis sector alone;
    - an extra Gaussian jitter along the equator, its variance by least squares on the two sectors' log ratio,
      ln(equator / axis) = -2 pi^2 sigma^2 f^2, between 0.08 and 0.3 cycles a pixel where both read above 0.05 (a negative fit is zero);
    - so (e) is (a) on the axis sector times exp(-2 pi^2 sigma^2 (f . e)^2), e the equator's direction in the image.
  - **The reference**: the oracle read in the same two sectors of frequency (the stack against its truth in the modes within 30 degrees of
    each direction), and a 2-D oracle interpolating them as a jitter would: the transfer's logarithm linear in the squared sine of the
    angle from the axis.
  - **The restorations**: Richardson-Lucy at the sky, set to band 3 = 1.00 against each twin's truth (R8 part 2's rule), with four
    kernels:
    - (a), the round physical kernel on the whole edge (step 3 part 2's);
    - (e);
    - the oracle's ring average;
    - the 2-D oracle.
    Each is scored by the band-error sum over bands 1 to 4 inside 0.9 radii.
  - **The twins**: step 3's three, calibrated, without its still layer, and warped. The real 2022-09-03 Red is read for (e)'s anisotropy
    and not judged.
  - **The claims:**
    1. (e)'s transfer along the equator over its transfer along the axis, at 0.2 cycles a pixel, within 0.05 of the sectored oracle's.
    2. **The kill line.** The anisotropy is worth something only where the 2-D oracle's Richardson-Lucy leaves at least 3 % less error
       than the round oracle's. On a twin where it does not, (e) is not judged on the restorations.
    3. Past the kill line, (e) recovers at least half of what the 2-D oracle gains over the round one:
       err((a)) - err((e)) at least half of err(round oracle) - err(2-D oracle).
  - **Clarified while it was built, before anything was measured** (the first run stopped at the axis sector, which read no pixel at all):
    - **The polar limb is flattened by the nearest latitude the zonal profile reads** (`ZonalProfile.Held`), in the two sector reads only.
      The profile is read inside 0.9 radii, so it never reaches the polar limb, every polar pixel's flattening was NaN, and the axis
      sector was empty. Step 3's whole edge lost the poles the same way, silently; (a) is read as it was.
    - **The jitter fit has an intercept**: ln(equator / axis) = c - 2 pi^2 sigma^2 f^2. A pole's albedo held from about 64 degrees can
      put the two sectors' levels apart, and without c that difference would read as a jitter.

##### R8 follow-up 4 results, part 2 (2026-10-02)

**Measured** with `planetary elongated` on step 3's three twins (the best 150 of 3,000 frames) and the real 2022-09-03 Red.

| twin | the edge, along the axis / the equator, at 0.2 | (e)'s jitter | claim 1: the equator over the axis at 0.2, (e) / the oracle | Richardson-Lucy's error: (a), (e), the round oracle, the 2-D oracle |
|---|---|---|---|---|
| calibrated | 0.484 / 0.289 | 0.669 px | 0.702 / 0.748, holds (0.046) | 0.717, 0.691, 0.856, 0.894 |
| without its still layer | 0.920 / 0.699 | 0.453 px | 0.850 / 0.936, fails (0.086) | 0.302, 0.562, 0.444, 1373 |
| warped | 0.330 / 0.185 | 0.673 px | 0.699 / 0.851, fails (0.152) | 1.276, 1.010, 1.138, 1.174 |

- **The claims, as pre-registered: claim 1 holds on one twin of three, and the kill line fires on all three**, so (e) is not judged on
  the restorations. The 2-D oracle's Richardson-Lucy leaves more error than the round oracle's, not 3 % less: 4.4 % more on the
  calibrated twin, 3.1 % on the warped one, and on the twin without its still layer it diverged.
- **Why the reference fails: the oracle along the equator reads 0.000 at 0.45 cycles a pixel on every twin.** The planet's power lies
  across its belts, so the frequencies along its equator hold almost none of it past 0.4, and the 2-D oracle interpolated from that read
  holds the kernel near zero there (at the 1e-4 floor). Richardson-Lucy then lifts noise without bound: 1373 on the twin without the
  still layer, where its other bands are least blurred.
- **Why (e) fails as a measurement: the polar limb is a poor edge.**
  - Along the axis the edge rises again past 0.3 (0.523 at 0.4 on the calibrated twin, 0.420 on the real capture), and the physical
    kernel fitted to it sits at its halo's bound (0.500 of 0.4 px on the calibrated twin).
  - Its flattening holds an albedo from about 64 degrees over a polar region that is darker than that, and its pixels are fewer and
    farther from the centre than the equator's.
  - On the real capture the two sectors' log ratio does not fall with frequency once it has an intercept (the axis reads 0.637, 0.300,
    0.128 at 0.1 to 0.3, the equator 0.477, 0.186, 0.112), so (e)'s jitter there is zero.
- **Read post hoc, not judged:** Richardson-Lucy with (e) beat it with (a) by 4 % on the calibrated twin and 21 % on the warped one, and
  was 86 % worse without the still layer. No sign is consistent across the three twins, which is the reason the kill line exists.
- **What it leaves:** the anisotropy part 1 found in a moon's sectors is not measurable off this capture's limb, whose polar edge is too
  poor, nor checkable against an oracle the planet's own spectrum starves along the equator. Of #1140's three probes, the defocus burst
  needs a night at the telescope and the multi-frame blind deconvolution a new estimator. Neither can run from the corpus alone today.

##### R8 follow-up 4, part 3: a multi-frame blind deconvolution as a reference

- **Pre-registered 2026-10-02, before anything was built or measured**: torchmfbd (Asensio Ramos, MIT, 0.9.2; PyTorch 2.13 on the GTX
  1070, whose sm_61 it carries) run on the twins as a REFERENCE outside the product. It estimates every kept frame's wavefront with one
  object, so it reads the kernel itself rather than an edge it was blurred over.
  - **The product's part**: the frames go in and the result comes out through tianwen's own verbs, the Python only glue (the dogfood
    rule).
    - `tianwen planetary lucky-frames` writes the frames the stack keeps (the best 150 of 3,000 by the gradient), each registered onto
      the stack by a plain, climbed correlation and normalised to its disk, as a FITS cube in a 128 px window about the disk, beside the
      stack and the truth in the same window.
    - `tianwen planetary score` scores a restoration against the truth: registered onto it by correlation, the band errors over bands 1
      to 4 inside 0.9 radii (R8's), and a mean PSF's ring transfer over the pupil's diffraction against the oracle.
    - A port into the product is a later decision, and only if this earns one.
  - **The configuration**: the Newtonian's 25.4 cm with its 5.8 cm obstruction, 0.497"/px at 650 nm (an overfill of 1.06, just above the
    tool's floor of 1), 44 Karhunen-Loeve modes, the object by its Wiener solution, Adam over 50 iterations, the frames in one patch.
    Recorded as a risk before anything is run: the frames are undersampled for the cutoff, and the tool's PSF has no pixel box, so its
    finest band may be biased.
  - **The read**: the tool's object convolved with the diffraction (the truth is rendered through it), and its PSFs' mean over the kept
    frames.
  - **The twins**: step 3's three (calibrated, without its still layer, warped). The real 2022-09-03 Red is read, not judged.
  - **The claims:**
    1. **The kill line.** On the calibrated twin the object leaves less band error than the stack (1.415). If not, the tool as configured
       does not restore these frames, and the claims below are not read.
    2. The object leaves no more band error than R8's gains through the true kernel on the twins with and without the still layer (0.649
       and 0.289, step 3 part 2's table).
    3. The mean PSF over the pupil's diffraction reads the oracle within 0.05 at 0.3, 0.4 and 0.45 cycles a pixel on the calibrated twin:
       the band step 3 and parts 1 and 2 could not reach.

##### R8 follow-up 4 results, part 3 (2026-10-02)

**Measured** with `planetary lucky-frames`, `tools/planetary-mfbd/mfbd_reference.py` (torchmfbd 0.9.2 on the GTX 1070, three to seven
seconds a run) and `planetary score`, the best 150 of each capture's first 3,000 frames in a 128 px window.

| twin | band error: the stack, the deconvolution's object, R8's gains through the true kernel | its mean PSF over the diffraction at 0.3, 0.4, 0.45 | the oracle there |
|---|---|---|---|
| calibrated | 1.415, 1.273, 0.649 | 0.926, 1.115, 1.237 | 0.280, 0.243, 0.217 |
| without its still layer | 0.510, 0.370, 0.289 | 0.985, 1.162, 1.276 | 0.734, 0.635, 0.488 |
| warped | 1.613, 1.184 | 0.285, 0.306, 0.333 | 0.115, 0.068, 0.053 |

- **The claims, as pre-registered: the kill line holds, and claims 2 and 3 fail.**
  - The object leaves less error than the stack on every twin (1.273 against 1.415 on the calibrated one), 10 to 27 % less.
  - It is far from R8's gains through the true kernel: 1.273 against 0.649, and 0.370 against 0.289.
  - Its PSFs are not the kernel. On the two twins that are not warped their mean is the diffraction limit itself, above it past 0.3,
    where the oracle reads 0.22 to 0.49.
- **Why: the frames are outside the tool's regime, as recorded before the run.**
  - Over the pre-registered 50 Adam iterations the loss moved from 0.4239 to 0.4232. The wavefronts barely left zero, so the PSFs are
    the pupil's own, and the object is the frames' mean through a Wiener filter with them.
  - An overfill of 1.06 puts the pupil's transfer past the grid and wraps it, and the model has no pixel box: hence a mean transfer
    above the diffraction's past 0.3, on every twin and on the real capture alike (0.212, 0.235, 0.256 there).
  - Only the warped twin moved the modes, and its PSFs then sit on that wrapped floor (0.29 to 0.33) past 0.3, not at the oracle's.
- **Post hoc, not pre-registered:** L-BFGS, the tool's own example's optimizer, over 20 iterations on the calibrated twin made it
  worse: PSFs sharper than the diffraction (1.525 over it at 0.4) and an object no better than the stack (1.439). The tool's model
  prefers a sharp PSF on these undersampled frames whichever way it is driven.
- **What it leaves:** no port is earned. A blind deconvolution on 8-bit frames sampled at 0.5"/px for a 25 cm aperture would need its
  own forward model, with the pixel and the undersampling in it, and nothing here says that would read the finest band either.
  - The one probe of #1140 the corpus cannot try, a defocused burst after a capture, is a bench item, #1155. #1140 closes with this part.
  - The kernel past 0.3 cycles a pixel stays unmeasured on a real capture.

## The enhanced pipeline: R1 to R8 adopted as the stack's defaults

**Issue:** #1159 (the user's goal, 2026-10-02: make `tianwen planetary stack` and the GUI's planetary stack produce the measured-best
result end to end). It adopts #1072, #1074, #1086, #1091 and #1143 and R8's derived gains, and open question 4 (answered yes the same
day) is what lets a parameter chosen on the twin become a default.

**Where the stacking happens** (mapped 2026-10-02): `tianwen planetary stack` builds `PlanetaryStackOptions` itself, every option
with its own default, and stacks with `LuckyImagingStacker`; the GUI's and `tianwen-fits`' SER playback, and live capture through the
node, stack with `RollingWindowStacker`, whose registration (whitened phase correlation), resampling (bilinear) and estimator (the
Laplacian) were fixed in code; and no product path used R8's derived gains or the limb channel (the GUI sharpens with
`PlanetaryDefault`'s gains on six sliders that stop at 5).

**What changes:**
- **The batch stack** (`tianwen planetary stack`, `PlanetaryStackOptions`):
  - frames graded by the gradient (R4: +0.83 to +0.87 against the true transfer, the Laplacian +0.19), and kept at half the frames
    when the stack is sharpened (#1083) or a tenth when it is not (R4's raw optimum, 5 to 10 % of 3,000);
  - registered by plain cross-correlation, its peak climbed (R5 parts 1 and 3), against a stack of the best 1,000 frames (R5 part 3:
    on the real capture the best frame's registration error variance is larger by 0.08 and 0.38 px^2);
  - resampled by Lanczos-3 (R5 part 3: band 1's error down 0.014 to 0.024); per-point weighting as today (R5 part 1 measured it a
    little better, 0.751 against 0.760 in band 1);
  - a colour capture drizzled onto the sensor grid, if the measurement below says so (R5a found it better in band 1 and worse in bands
    2 and 3 than a demosaic resampled by Lanczos-3, #1091);
  - de-rotated when the planet's turn over the run moves the disk's centre by a pixel or more, the planet known from `--planet` or the
    capture's name (R6: a 16-minute run halves its halves' difference; Jupiter's turn moves the centre about 0.53 px a minute);
  - sharpened as the measurement below decides, from gains derived through the limb's edge (R8 follow-up 3: 0.916 against the
    stack's 1.415 and the presets' 2.1 to 2.9 on the calibrated twin) and the stack's own noise floor (R8 part 3: a white noise left
    less error than the halves'), given the telescope's pupil and the filter's wavelength; without them, `PlanetaryDefault` with the
    limb as its own channel (R8 follow-up 2, #1143);
  - `--legacy` restores every choice as it was (the Laplacian, a quarter, whitened, the best frame, bilinear, the demosaic, no
    de-rotation, `PlanetaryDefault` plain).
- **The rolling stack** (`RollingWindowOptions`: the GUI's and `tianwen-fits`' playback, the node's live run): the gradient, plain
  correlation and Lanczos-3 as options with those defaults, except that a live capture keeps bilinear unless a frame's whole fold with
  Lanczos-3 (graded, registered and folded in, 640 by 480 px) stays under 10 ms, the frame interval at 100 frames a second; and the
  GUI's sharpening by the same derivation, computed off the render thread once a master changes, the sliders kept as the manual way.

**How it is judged, set down 2026-10-02 before anything is built:**
- **The sharpening first** (`planetary dering`, which gains the edge's derived gains beside the presets'): on the calibrated twin,
  the one without its still layer and the warped one (the first 3,000 frames, the best half by the gradient), the gains derived
  through the limb's edge plain, floored, as the limb's own channel and feathered; the pipeline takes the one with the least band
  error summed over the three twins among those whose limb undershoot stays at most 0.02 of the disk on the real capture
  (2022-09-03 Red).
- **A colour capture's drizzle** (`planetary stack --truth` on the colour twin of 2024-12-15's Uranus-C capture, both seeds): Bayer
  drizzle to the sensor grid is the default for a colour capture if its master leaves less error summed over the four bands and the
  three colours than the demosaic does, each sharpened as the pipeline sharpens (so it is judged once the sharpening is built; until
  then the demosaic stays).
- **The pipeline against legacy**, each master sharpened as its pipeline does, the band error summed over bands 1 to 4 inside 0.9
  radii against the truth:
  - **On every twin the pipeline leaves less error than legacy, and on the calibrated twin less than half** (legacy's
    `PlanetaryDefault` as shipped left 2.872 on R8's 150-frame stack).
  - **Unsharpened, the pipeline's stack leaves less band 1 error than legacy's on every twin.**
- **On real captures**, with no truth: 2022-09-03 Red, a 2024-12-15 Uranus-C Jupiter capture (colour), the 2021-12-16 ASI462MC Saturn,
  and the 2022-10-09 Jupiter, beside AutoStakkert's own result where the corpus holds one. **The pipeline's limb undershoot is at most
  0.02 of the disk** on each (legacy's presets: 0.16 to 0.26), and the masters go side by side to the user's eye.

### The enhanced pipeline: decided and found while building (2026-10-02)

- **The rolling stack keeps today's recipe** (the user, 2026-10-02): two paths are fine for now, and the batch path may be slow if it
  gives the best stacks, but frames are many, so no step may grow faster than linearly in them. The pre-registered live criterion
  failed clearly in any case: a frame's whole fold (graded, registered, folded) took, per frame at 512 px square (85 % of 640 by 480),
  35 to 44 ms as it was, 67 ms with the gradient and the climbed plain correlation, and 102 ms with clamped Lanczos-3 as well
  (`RollingFoldBenchmarks`, Release, this x64 box; at 256 px 10.6, 15.5 and 25 ms). The gradient costs nothing (11.3 against 10.6
  ms); the climb and the kernel are the cost.
- **The climb and the translate fold were made cheaper**, the same arithmetic: the climb's phase splits by axis, so each Newton step
  takes a phasor per column and per row rather than a sine and cosine per frequency; a translation samples every pixel at one phase,
  so the fold takes Lanczos-3's weights once a frame and reads the interior's taps unchecked (pinned against the general sampler at
  every pixel). At 512 px a frame's fold with the climbed plain correlation went from 67 to 44 ms and the whole pipeline's from 102 to 57 ms against 34 ms as it was (at 256 px, 15.5 to 10.1 and 25 to 14.4 against 8.0): 1.7 times the old cost a frame, where it was three times.
- **Lanczos-3's clamp blew up on negative data.** It is PixInsight's rule for non-negative data (each tap sorted by the sign of its
  weighted value); on a sky at zero with its noise a positive lobe's weight went into the negative part and the clamped denominator
  came near zero, so a stacked reference of the banded fixture read up to 1e17 and placed frames 1.9 px off. A sample with a negative
  tap now takes the plain kernel; on non-negative data the clamp is unchanged. A real capture sits on the camera's offset, so the
  real and synthetic captures never reached it, but a dark-subtracted deep-sky frame can.
- **The sharpening is measured on the product's own master, set down 2026-10-02 before it was run.** The pre-registration named
  `planetary dering`, which sharpens a global stack of its own; the variants are instead read by `tianwen planetary sharpen --fix all
  --truth` on each twin's pipeline master at half the frames (the alignment-point stack `planetary stack` makes), through
  `PlanetarySharpening`, the routine the product runs: the edge's derived gains with the stack's white noise floor, plain, floored, with
  the limb as its own channel and feathered. The rule is the one registered: the least band error summed over the three twins among the
  variants whose limb undershoot on 2022-09-03 Red's pipeline master stays at most 0.02. Without a telescope the fallback is
  `PlanetaryDefault` with the limb as its own channel put back through the stack's own blur (no pupil, so no diffraction to put it back
  through), which keeps the limb as stacked.
- **Post hoc, set down 2026-10-02 before it was measured on the twins: the gains fitted with their composite held non-negative.** The
  free fit (`PlanetaryWaveletGains.Fit`) meets a steep Wiener boost with one large gain and a negative one beside it where the edge reads
  the finest band low: 9.70 and -0.65 on the warped twin, where it still halves the error, but on the sharpening test's rendered Jupiter
  (a 1.4 px Gaussian, 1 % noise) it made the stack worse (3.18 to 4.56, a gain of -0.36). Held non-negative (`FitNonNegative`, R8
  follow-up 1) it zeroed the noise's bands there and cut the error to 1.10. Rule: the non-negative fit replaces the free one if, with the
  limb fix the registered rule chooses, its band error summed over the three twins is within 10 % of the free fit's and its limb undershoot
  on the real capture stays at most 0.02; a sharpening that can make a stack worse is not a default.
- **The sharpening, read** (`planetary sharpen --fix all --truth` on each twin's pipeline master at half the frames, 2022-09-03 Red's
  pipeline master for the undershoot; the telescope the twins were made with, 254 mm, 650 nm; bands 1 to 4 against the truth):

  | Twin | Stack | Plain | Floored | Limb channel | Feathered | Legacy (quarter, `PlanetaryDefault`) |
  |---|---|---|---|---|---|---|
  | calibrated | 1.500 | 0.664 | 0.664 | 0.675 | 0.732 | 2.800 |
  | without its still layer | 0.559 | 0.292 | 0.292 | 0.301 | 0.289 | 3.525 |
  | warped | 1.667 | 0.820 | 0.820 | 0.827 | 0.907 | 2.631 |
  | summed | | **1.776** | **1.776** | 1.803 | 1.928 | |
  | real capture's undershoot | 0 | 0 | 0 | 0.0013 | 0 | (a deep ring) |

  - **The registered rule chooses plain or floored** (every variant keeps the real capture's undershoot under 0.02); they tie to the
    digit, and **floored is the default**, the floor taking away only what digs below the sky.
  - **The pipeline against legacy, each sharpened as its pipeline sharpens: holds on every twin, and on the calibrated twin by far more
    than half** (0.664 against 2.800; 0.292 against 3.525; 0.820 against 2.631).
  - **The non-negative fit fails its rule by far** (post hoc, set down before it ran): it switches the finest band off (a gain of -0.01 to
    0.02) and leaves every twin WORSE than its stack unsharpened. Floored, 2.071, 1.629 and 2.217 (5.917 summed against the free fit's
    1.776; the stacks 1.500, 0.559, 1.667); its best fix on each twin still 1.840, 1.540 and 1.992. The free fit stays.
  - **The free fit's gains oscillate** where the edge reads the finest band low (the warped twin 9.70 and -0.65, the real capture 13.06
    and -0.39), and its composite still lands near the truth on the twins (transfers 0.97 to 1.12).
  - **Every fix rings OUTSIDE the limb, above the sky, where neither metric reads** (#1168). Stretched with black at the sky and white at
    3 % of the disk above it, the floored master shows a bright rim, a trough the floor holds at the sky, and a fainter second bright ring
    outside it, on 2022-09-03 Red and the same, round and concentric, on the calibrated twin, which carries no ghost and whose truth shows
    only the diffraction glow. So it is the sharpening's own, lifting the finest bands 2 to 13 times across the limb's step (on that twin
    with no negative gain: 4.63, 1.97, 1.36, 0.82), not the 2022 shell (R7a's is a one-sided smear). The limb as its own channel puts many
    rings well out on the real capture, more than on the twin. The band error reads inside 0.9 radii and the undershoot below the sky
    only, so both scored it 0. Legacy's preset still digs its ring 0.16 to 0.26 of the disk BELOW the sky.
  - **The limb's edge over-reads the finest band where the seeing passes little there.** On the sharpening test's rendered Jupiter a single
    Gaussian of 1.4 px passes 0.03 at 0.3 cycles a pixel and the edge read 0.30, its own noise floor, and the derived gains made that
    stack worse. The edge reads 0.09 to 0.68 there on the twins and the real capture, and the test's core-and-halo kernel (it passes 0.17)
    is sharpened toward the truth (1.352 to 1.172). A planet with too little fine texture for the disk term's limb gains to stay out of
    the noise is the same case.
- **Whether the limb fit's north was right is incidental**: graded by the gradient, the 16-minute fixture's stack of best frames had it
  upside down and the run's quarters turned it back (31 degrees against the true 30).
- **The stacking, read on the three twins** (`planetary stack --truth`, each twin's 3,000 frames, every master against its truth,
  the band error inside 0.9 radii; Release, the code of this PR):

  | Twin | Legacy band 1, sum of bands 1 to 4 | Pipeline unsharpened (a tenth kept) | Pipeline at half the frames |
  |---|---|---|---|
  | calibrated | 0.792, 1.706 | **0.648, 1.415** | 0.691, 1.500 |
  | without its still layer | 0.452, 0.777 | **0.278, 0.493** | 0.313, 0.559 |
  | warped | 0.868, 1.947 | **0.766, 1.614** | 0.786, 1.667 |

  - **Unsharpened, the pipeline's stack leaves less band 1 error than legacy's on every twin: holds**, by 0.10 to 0.17, and every
    band with it; even at half the frames its stack beats legacy's quarter.
  - **Sharpened by `PlanetaryDefault` as shipped** (this PR does not yet change the sharpening), the pipeline's half-the-frames stack
    and legacy's quarter end alike, both far past the truth (transfers 1.4 to 2.0 in bands 2 and 3, the limb's undershoot 0.19 to
    0.31): 2.845 against 2.800, 3.600 against 3.525, 2.853 against 2.631. Half the frames pays only once the sharpening is derived
    (#1083), which is the next part; until it lands, the default sharpened master is about as good as before, not better.
  - **The cost:** 82 to 119 s for the pipeline's unsharpened stack and 215 to 312 s at half the frames, against legacy's 45 to 78 s
    (the reference of 1,000 and Lanczos-3 a frame, all linear in the frames).

### The sharpening's ring outside the limb (#1168)

Set down 2026-10-02, before any of it was measured. Every limb fix the derived sharpening offers rings outside the limb, above the
sky: a bright rim, a trough the floor holds at the sky, a fainter second ring outside it, round, on 2022-09-03 Red and on the
calibrated twin alike (so the sharpening's own, not the 2022 shell). Neither metric the fix was chosen by reads there.

- **The readings.** On a twin, against its truth: `PlanetaryMetrics.LimbProfileError` (R3's, the azimuthal profile's RMS difference
  from the truth's over 0.8 to 1.2 radii: it sees the ring, the trough and a soft limb alike), beside the band error inside 0.9 radii.
  Without a truth: **the limb's rebound** (`PlanetaryMetrics.LimbRebound`), the most the azimuthal profile climbs back above its own
  running minimum going out from 1.0 to 1.3 radii. A planet's true profile only falls outside its limb (the glow of the diffraction
  and the blur), and so does a stack's, so a rise there is a ring; it reads 0 on a profile that never climbs.
- **The candidates**: the four fixes as they stand (plain, floored, the limb as its own channel, feathered) and one new one,
  **bounded**: floored at the sky, and outside the limb fit's outline (beyond 1.0 radii) never brighter than the stack it sharpened,
  since a sharpening only moves light inward there.
- **The rule.** The default becomes the candidate with the least `LimbProfileError` summed over the three twins, among those whose
  band error summed over the three stays within 2 % of floored's (1.776, so at most 1.812) and whose limb undershoot on 2022-09-03
  Red stays at most 0.02; floored stays if none beats it.
- **The rebound is used on a real capture only if it ranks the candidates as `LimbProfileError` does**, on each twin (Spearman at
  least 0.8, R3's rule); otherwise it is reported and not used.
- **Read** (`planetary sharpen --fix all --truth`, each twin's pipeline master at half the frames, 2022-09-03 Red's for the real
  capture; the code of this PR, Release):

  | Fix | Limb profile error, calibrated / without its still layer / warped | Summed | Band error summed | Red: undershoot, rebound |
  |---|---|---|---|---|
  | plain, floored | 0.0115 / 0.0044 / 0.0139 | 0.0298 | 1.776 | 0, 0.0120 (plain 0.0133) |
  | limb channel | 0.0102 / 0.0041 / 0.0111 | **0.0254** | 1.803 | 0.0013, 0.0188 |
  | feathered | 0.0307 / 0.0095 / 0.0324 | 0.0726 | 1.928 | 0, 0 |
  | **bounded** | 0.0103 / 0.0043 / 0.0124 | 0.0270 | 1.777 | 0, 0.0101 |
  | the stack, unsharpened | 0.0327 / 0.0097 / 0.0344 | 0.0768 | 3.726 | 0, 0 |

  - **The rebound fails R3's rule**: it reads a ring above the sky and not a soft limb, so it ranks feathered, which has no ring and the
    softest limb, best: a Spearman against the limb profile error of -0.16, -0.73 and -0.68 on the three twins. It is reported, not used.
  - **The registered rule picks the limb channel** (the least limb profile error among the fixes within 2 % of floored's band error,
    its undershoot on Red 0.0013). **On 2022-09-03 Red it rings out to about 1.3 radii**, stretched with black at the sky and white
    at 3 % of the disk, more than floored; the rule's only real-capture gate, the undershoot, reads below the sky and cannot see it.
  - **Bounded is the default, the owner's choice against the rule (2026-10-02), labelled post hoc**: second on the twins (6 % more limb
    profile error than the limb channel, 9 % less than floored), floored's band error within 0.001 (1.777), and on Red only the stack's own glow
    outside the limb. What it leaves is the first lobe, a thin dark trough at the limb that the floor holds at the sky, below the stack's
    glow there: #1171.

### The live stack, given the batch stack's learnings

Set down 2026-10-02, before any of it was measured. The owner kept the rolling stack (live capture, the GUI's and `tianwen-fits`'
playback) on its recipe while the batch stack took the measured best, then asked for the batch stack's learnings in it wherever they
are cheap enough. The per-frame fold costs are known (`RollingFoldBenchmarks`, above: the gradient free, the climbed plain correlation
1.3 times today's fold at 512 px, with clamped Lanczos-3 1.7 times); what they do to a LIVE stack is not, since the rolling stack folds
every frame it is behind by and evicts as many, and rebuilds its window when the node's ring has dropped frames it still holds.

- **The tool**: `tianwen planetary live`, which replays a SER into the node's own ring (`LiveCameraFrameStream`, sized as
  `PlanetaryCapture` sizes it) at the capture's own frame rate, read off its timestamps, while the node's own stacking loop (hoisted
  from `NodePlanetary` into Lib, so the probe and the node run one loop) stacks to the newest frame every 250 ms. It reports the
  masters' interval, the frames folded a second against the frames captured, the lag behind the newest frame at each master, the
  window rebuilds, and, given a synthetic capture's truth, the last master's band error inside 0.9 radii.
- **The recipes**: today's (the Laplacian, phase correlation, bilinear); the gradient alone; the gradient and the climbed plain
  correlation; and the batch stack's three (with clamped Lanczos-3).
- **The captures**: 2022-09-03 Red (800 by 600, 8 bits, 12,990 frames) and its calibrated twin with its truth, each replayed for 90 s.
- **The rules**, each recipe against the one before it:
  1. **The gradient** replaces the Laplacian if the live stack keeps its throughput (frames folded a second within 10 % of today's) and
     the twin's last master leaves no more band error than today's.
  2. **The plain correlation** joins if the twin's last master leaves less band error than with the gradient alone, and the live
     stack still keeps up: if today's recipe folds every captured frame (at least 95 % of the capture rate), the new one must too;
     otherwise it must fold at least two thirds as many frames a second as today's, and its masters come no more than 1.5 times as
     far apart.
  3. **Lanczos-3** joins on the same two conditions against the gradient and the plain correlation.
- **The derived sharpening of a live master** is the GUI's part of the pipeline (it needs the telescope the host knows), with its
  gains derived once a capture and reused, not each master.
- **Read** (`planetary live`, the code of this PR, Release; each recipe replayed for the capture's length at its own rate):

  | Recipe | Red: folded a second (of 216 captured) | Red: frames a master holds | Twin: folded a second (of 250) | Twin's last master, bands 1 to 4 |
  |---|---|---|---|---|
  | today's | 53.6 (25 %) | 234 | 69.6 | 1.747 |
  | the gradient | 56.1 | 235 | 68.5 | 1.702 |
  | and plain correlation | 50.2 | 207 | 67.6 | 1.657 |
  | and Lanczos-3 | 21.5 | 102 | 24.1 | 1.589 |

  - **The gradient is adopted** (rule 1): the throughput within 5 % either way, the twin's master 1.702 against 1.747.
  - **The plain correlation is adopted** (rule 2): the twin's master 1.657 against 1.702; today's recipe folds a quarter of the
    frames, so the bar is two thirds of its rate, which the plain correlation clears (50.2 against 35.7 on Red, 67.6 against 46.4 on
    the twin), its masters as often (5.0 s on Red, 4.4 s on the twin, as today's).
  - **Lanczos-3 is not** (rule 3): it folds two fifths of today's rate (21.5 and 24.1), under the two-thirds bar, though it left the
    twin's master the least error. It also starved the replay itself (170 frames a second delivered of 216), as it would a capture
    loop on the same machine.
  - **Every recipe falls behind a capture this fast, today's included** (#1174): the ring of 1,024 frames drops what the stack has not
    folded, so nearly every master is a rebuild of the window (12 over 13 masters on Red), a master every 5 s, 4.7 s behind the newest
    frame, holding under half its window. The first reading of the probe counted how far the window's end moved, which a rebuild
    jumps, and so read 92 % of the capture's rate; it counts the folds since. The batch stack's own answer is the fix to try: fold only
    the frames that grade best. Tried, with the reference kept in place, and adopted: "The live stack folds its best quarter", below.

### The live stack folds its best quarter (#1174)

The live stack fell behind a fast capture with every recipe (above). The batch stack's answer, folding only the frames that grade best,
was pre-registered on 2026-10-05 before it was built (`RollingWindowOptions.KeepFraction`: every frame graded as it arrives and folded
only while its score is among the window's best share so far; a rebuild folds the window's best share outright), then measured by
`planetary live` (the defaults recipe, Release, each replay 90 s or the capture's length) on Red at its 216 frames a second, the
calibrated twin at its 250 with its truth, and Red replayed at 60. A K is adopted only if it keeps up at 216 and 250 (frames GRADED a
second at least 95 % of the capture's, at most half the masters after the first rebuilds, the median lag at most 1 s), leaves the
twin's last master no more band error (bands 1 to 4) than folding every frame, and at 60 holds at least a fifth of its window with its
masters no more than 20 % further apart than today's. The rebuild clause first read "at most 2 rebuilds"; it was amended, before any
K < 1 reading was read, once it was seen that no stack can meet it (below).

**What a grade costs was the first thing to fix** (`RollingGradeBenchmarks`, Release, this x64 box, the first 16 frames of Red, 800 by
600): a frame graded as the rolling stack graded it cost 3.2 to 3.4 ms, of which the disk's bounding box was 1.8 to 2.5 ms and its
cut test another pass, at 216 frames a second (4.6 ms a frame) most of the budget before any fold. `PlanetaryDisk.BoundingBoxAndCut`
now reads a mono frame's channel as its luminance instead of copying it and takes the box in the cut test's own scan (the same box as
`BoundingBox`, `CutFrameTests`), and the fold registers by the grade's box (`FrameGrader.GradeCutAndBox`) instead of scanning the frame
for it again: 1.6 ms a grade, and a folded frame scanned once.

**Folding a share alone did not keep up** (part 1, the rebuild on an aged reference as before):

| K | Red 216: graded (of the capture's) | lag | Twin 250: graded | Twin's last master, bands 1 to 4 | Red 60: frames a master holds, interval |
|---|---|---|---|---|---|
| 1 (today's) | 42 % | 4.7 s | 63 % | 1.643 | 496, 565 ms |
| 0.5 | 55 % | 3.8 s | 72 % | 1.579 | 255, 389 ms |
| 0.25 | 82 % | 1.6 s | 93 % | 1.541 | 125, 353 ms |

Every K failed the keep-up rule, while every K < 1 left the twin's master sharper. **The reason was the reference, not the folds**: a
count of the rebuilds by cause (`RollingWindowStacker.RebuildCauses`, printed by `planetary live`) put 11 of K = 0.25's 18 at 216 on
the alignment reference ageing out of the window, and at 60, where the stack does keep up, 8 of 10, each a stall of seconds (the
master interval's p90 6.9 s against a median of 0.6 s). The window is 500 frames, 2.3 s at 216 frames a second, so a stack that keeps
up perfectly still folds its whole window again once every 500 frames, which is also why the rule's first rebuild clause could never
hold.

**A reference that ages out is replaced in place** (part 2, pre-registered before it was built; `RollingWindowOptions.ReReferenceInPlace`,
`RollingWindowStacker.TryReReferenceAsync`): the window's best FOLDED frame becomes the reference and the sum is kept, each later frame
registered to it and moved onto the sum's grid by the new reference's own stored registration, since the shifts add. A gap, a backward
jump, a dropped frame, and a new reference more than a quarter of the aligner's tile from the grid (a drifting planet) still rebuild.
It was adopted only if it left the twin no more than 0.02 more band error at every K and halved the p90 master interval at 60 and K = 1:

| K, aged reference | Red 216: graded, lag, rebuilds over masters | Twin 250: graded, lag | Twin, bands 1 to 4 | Red 60: p90 interval |
|---|---|---|---|---|
| 1, rebuilt | 51 %, 3.6 s, 15 over 16 | 64 %, 1.5 s | 1.645 | 6,489 ms |
| 1, in place | 52 %, 3.1 s, 15 over 17 | 58 %, 0.9 s | 1.645 | 432 ms |
| 0.5, rebuilt | 63 %, 2.0 s, 18 over 21 | 87 %, 1.3 s | 1.576 | 1,627 ms |
| 0.5, in place | 60 %, 3.8 s, 15 over 19 | 80 %, 0.7 s | 1.562 | 377 ms |
| 0.25, rebuilt | 87 %, 1.5 s, 26 over 30 | 93 %, 0.8 s | 1.541 | 941 ms |
| **0.25, in place** | **99 %, 0.47 s, 2 over 82** | **96 %, 0.71 s** | **1.537** | **442 ms** |

- **In place is adopted** (default on): it cost no band error at any K (and gave a little back at K < 1), and at 60 and K = 1 it took
  the p90 interval from 6.5 s to 0.43 s with one rebuild in 90 s against 12.
- **K = 0.25 is adopted** (default), the one share that keeps up at both rates: 99 % of Red's frames graded at 216, 96 % of the twin's
  at 250, under 0.75 s behind, one or two rebuilds in a replay; its twin master leaves 1.537 against folding every frame's 1.645; at 60
  a master holds 124 of its 500 frames, 330 ms apart against today's 398. K = 0.5 and 1 still fall behind at 216 with the reference
  kept, so the share is what buys the rate and the reference what keeps it.
- **`RollingWindowOptions.Legacy` folds every frame and rebuilds**, the stack as it was, and `planetary live --keep` and
  `--aged-reference` replay any recipe at any share either way.
- **Lanczos-3 does not join the live stack at the new defaults (#1272), the issue's third box.** The rule asked for both:
  1. it keeps up, by 95 % graded, at most half the masters rebuilt and a median lag of at most 1 s;
  2. the twin's last master leaves less band error than the defaults'.

  The first two runs (2026-10-05 and 06) were unread: other sessions' bakes and evaluations held the cores, and the grade had grown 2.9 times
  dearer (#1310). The third (2026-10-07, after #1310) was read, because the control (the defaults' own registration at K = 0.25 in place)
  reproduced #1174's readings.

  | At K 0.25 in place | Red at 216: graded, median lag, rebuilds | Twin at 250: graded, lag, rebuilds | Twin, bands 1 to 4 |
  |---|---|---|---|
  | plain (the defaults, the control) | 99 %, 0.40 s, 2 of 89 | 96 %, 0.62 s, 1 of 15 | 1.539 |
  | pipeline (Lanczos-3) | 82 %, 2.16 s, 22 of 27 | 80 %, 1.23 s, 5 of 8 | 1.472 |

  Rule 2 holds: Lanczos-3 is the sharper stack whenever it gets its frames, as R5 part 3 showed. Rule 1 fails on every count on both
  captures, so the live stack keeps the plain correlation's bilinear warp.
- **A pixel no folded frame reaches reads 0 (#1319).** At 60 frames a second, the twin's last master swung from 1.61 to 7.09 (bands 1
  to 4) between replays of one recipe; with the reference rebuilt it read 1.536 every time.
  - Kept in place, the window is never folded again from nothing, so each eviction leaves float rounding in the weight and the sum.
  - Where no folded frame still reaches (the frame's edges, as the planet drifts 14 px over the twin), those two are that residue
    alone: at most 1.1e-5, under 8e-7 of the largest weight.
  - Their ratio put 221 to 246 edge pixels at -3.17 to 1.16, against frames between 0.07 and 0.3, and that threw the scorer's limb fit.
    The disks were the same in every run.
  - A covered pixel holds at least one folded frame's whole score (`AccumulateTranslatedInto` adds a frame's weight whole or not at
    all), so the live master counts a pixel as covered only past half the least score its sum holds
    (`RollingWindowStacker.UncoveredWeight`). The batch stack never evicts and keeps its rule.
  - Measured to the rule registered on #1319: four in-place replays read 1.540, 1.540, 1.539 and 1.540, with no pixel below zero or
    above the interior's brightest.
  - K = 0.25 in place keeps its adoption above: its 1.537 at 250 frames a second is the clean masters' figure here.

Parts 1 and 2 ran beside that bake too, every arm of a comparison in the same session: load only slows a stack, so a K that kept up
under it keeps up, and the adoption does not move if a K that failed would pass on a quiet box (K = 0.25 leaves the least band error of
the three).

### What a grade costs, after the planet tests (#1310)

#1272's second run (2026-10-06) found its control far short of #1174's readings. Load was part of it (#1174's own build, replayed in the
same window, fell short too), and the grade itself had grown. Measured with #1174's build and today's loaded side by side in one process, each in its own `AssemblyLoadContext`, the same 64
frames graded in alternating batches 200 times (a load falls on both alike; the unchanged `BoundingBox`, timed the same way, reads 0.98
to 1.04 of itself), grading an 800 by 600 frame had gone from 1.42 ms to 4.06 ms on Red and from 1.43 to 4.11 on the twin. A capture at
216 frames a second leaves 4.6 ms a frame. #1291's interior-cut pass took it to 1.91 ms, the rest came with #1300 and #1307: each test
added a pass over the whole frame, costed only on 300 by 300 colour frames, while Red's planet lies in a fortieth of its frame.

Instrumented on Red, the whole-frame passes were the cost: the quantiles' histogram 2.6 ms (one tally, which a sky in a handful of bins
makes wait on every increment, and a scalar range pass before it), the mean and spread 0.9 ms (in #1174's grade too), the planet's
seed scan about 0.5 ms, the interior-cut prepass 0.25.

**Part 1, the same answers in two passes** (`PlanetaryDisk.BoxAndCut`): the first takes the mean, the spread and the range (`Moments`,
the sums in their old order); the second the box, the histogram (`Tally`, four interleaved tallies summed at the end) and each row's
brightest pixel. The planet's seed scan, the cut test's prepass and its flood then read only the rows that can hold a pixel above their
own level. Every field `BoundingBoxAndCut` and `GradeAndShape` return is the same on 4,200 frames of seven captures (Red, the twin, the
21:41:21 Jupiter, 21:54:54, 23:20:01, 2022-10-09 11:25, the 12-inch SCT Jupiter; 156 of them cut). Computing the histogram's bins in vector
lanes was tried and was slower (2.1 ms a pass against 1.5).

| Frames | #1174 | main before part 1 | part 1 | part 1 / #1174 | part 1 / main |
|---|---|---|---|---|---|
| Red, 800 by 600 mono | 1.42 ms | 4.21 ms | 2.59 ms | 2.03 | 0.66 |
| The twin, 800 by 600 | 1.43 ms | 4.37 ms | 2.54 ms | 2.09 | 0.68 |
| 21:54:54 Saturn, 300 by 300 colour | 0.69 ms | 1.26 ms | 1.06 ms | 1.67 | 0.86 |
| 21:41:21 Jupiter, 300 by 300 colour | 1.08 ms | 1.77 ms | 1.70 ms | 1.53 | 0.91 |

(Minimums in milliseconds, the ratios the per-repetition medians; "main" is main before #1307, which #1307 left within 2.5 % of.)

**The rule set on #1310, within 10 % of #1174's grade with the same answers, is not met by part 1** (part 3 meets it). What is left is two whole-frame
passes, and #1174's grade had one: the mean and spread alone cost about 0.9 ms of its 1.42. The rest needs a change in what is read,
which part 2 measures: **the owner's pre-filter for the live view** (#1310's comment), a cheap score first, and the whole-frame tests only
for the frames that could reach the window's best quarter, which are all the live stack folds. It changes which frames the live
statistics see, so it is judged on #1272's replays, not by `AB_SAME`.

#### Part 2, the pre-filter: not adopted

Measured as registered on 2026-10-07 (#1310), on a branch never merged. **Rule 1 failed: the pre-filter never ranks a Jupiter frame.**
- Over 500 consecutive frames of Red and the twin, the gradient score lies within a few percent of the best quarter's boundary. The
  tenth percentile is 0.946 and 0.961 of it and the lowest frame about 0.92, so none falls under the registered 0.8.
- Every frame then pays the cheap score (0.35 ms, 0.20 of #1174's grade) on top of the full grade. Timed side by side, that is 2.29 and
  2.37 of #1174's grade against the 1.1 asked (control 1.04 and 0.99).
- On the two Saturn captures it ranked 18 and 23 % of the frames, and folded none that the full grade scored zero (rule 3).
- Only a margin near 1.0 ranks the share that would pay, about 0.57 on Red: the cheap score would then be the rank of every frame under
  the boundary. That is a change of design, and the owner's to choose.
- Rule 2's band-error clause could not be read at 60 frames a second (#1319).

#### Part 3, one vector pass and one scalar pass: the rule met

The owner chose (b) on 2026-10-07: drop the pre-filter and cut the full grade itself. Part 1 read the frame three times (the sums, the
tally with the box and the row peaks, and `Moments` before them). Part 3 reads it twice:
- **The range and each row's brightest pixel in vector lanes** (`PlanetaryDisk.RangeAndRowPeaks`). A lane's minimum and maximum do not
  skip a NaN as the scalar comparisons do, so a frame holding one is handed back to the scalar walk whole.
- **The sums and the histogram in one scalar loop** (`SumsAndTally`), now that the range is known before the tally. The sums are added in
  `Moments`' order, so the mean and the spread are the same bits, and the four interleaved tallies are part 1's.
- **The box is read only from rows whose brightest pixel lies above the level** (the mean plus three deviations), where part 1 compared
  every pixel. `FrameGrader.CountAtLeast`, the count at full scale, counts in vector lanes.

Every field `BoundingBoxAndCut` and `GradeAndShape` return is the same, frame by frame, on 4,800 frames of eight captures (part 1's seven
less 2022-10-09, plus the 2022-10-25 EdgeHD Saturn and the Uranus-C Saturn; 64 of them cut). `GradePassesTests` pins each pass to the walk
it replaces, at widths that are no multiple of the lanes and with signed zeros and NaN.

| Frames | #1174 | main | part 3 | part 3 / #1174 | part 3 / main |
|---|---|---|---|---|---|
| Red, 800 by 600 mono | 1.41 ms | 2.44 ms | 1.45 ms | **1.038** (1.021 to 1.058) | 0.607 |
| The twin, 800 by 600 | 1.41 ms | 2.44 ms | 1.47 ms | **1.048** (1.029 to 1.098) | 0.608 |
| 21:54:54 Saturn, 300 by 300 colour | 0.67 ms | 1.06 ms | 0.79 ms | 1.188 (1.171 to 1.205) | 0.750 |
| 21:41:21 Jupiter, 300 by 300 colour | 1.08 ms | 1.62 ms | 1.36 ms | 1.280 (1.194 to 1.364) | 0.841 |

(Minimums, the ratios the per-repetition medians with their quartiles; "main" is main with part 1, 2026-10-07. Each build was timed against
part 3 in its own run, the unchanged `BoundingBox` reading 0.987 to 1.050 of itself.)

**Red and the twin are within 10 % of #1174's grade with the same answers, so the rule is met, and #1272 can be run.** The 300 by 300 colour
frames are outside the rule and still 19 to 28 % over #1174's grade there, at 0.8 and 1.4 ms a frame: what remains is not attributed. On a
frame that small the planet and its box are a large share of the frame, and the planet tests' work inside the box no longer hides behind
the whole-frame passes.

### The best stack in the viewer

The owner's choices of 2026-10-02: a recorded capture gets a "Best stack" action that runs the batch pipeline, slow and best, while the
rolling stack stays the live view; the telescope comes from the profile where there is one. What shipped (#1159):

- **One routine, `PlanetaryBestStack`** (Lib), for `planetary stack` and the viewer: the batch stack at its defaults, de-rotated by
  `DerotationFor` (a turn of a pixel or more), sharpened by `Sharpen` (derived through the limb's edge given the planet, the time and
  the telescope; the preset with the limb kept without the telescope; the preset alone without the planet or the time, each fallback
  worded), both masters written under `OutputPaths`' names. Its progress is read off the frames the stack loads against those it will.
- **`tianwen-fits`**: Shift+K or the info panel's Best stack button on a SER runs it in the background, its progress on the button
  (a second press cancels), writes both masters beside the capture and opens the sharpened one, saying how it was sharpened once it is
  on screen. The planet comes from the capture's name (`PlanetaryCaptureName`), the time from its frames.
- **The telescope**: `PupilFor(aperture, design)`, the central obstruction by design (a Newtonian 0.25 with its spider, an SCT or a
  Maksutov 0.33, a Newtonian-Cassegrain 0.3, a RASA 0.4, a refractor none). The viewer has no profile and no text input, so its panel
  steps the aperture through the common ones (60 to 508 mm, or none) and picks the design (Newtonian, SCT / Mak, refractor), remembered
  in `Viewer/planetary-telescope.json`.
- **A recording says all of this itself** (#1179), not in a sidecar (#738: SharpCap's sidecars did not survive curation):
  - **its name** is the planet the profile's mount points at (`PlanetaryCaptureName.PointedAt`, the nearest of the planets and the Moon
    within 1.5 degrees, of date or J2000) and the filter the OTA's wheel holds, then the start and the OTA
    (`Jupiter_Red_2026-10-02T12_11_08_OTA1.ser`), which `PlanetaryCaptureName` reads back;
  - **its SER header** names the camera (Instrument) and the OTA's aperture, focal ratio, design and name (Telescope,
    `PlanetaryCaptureName.TelescopeField`, `254 mm f/4.7 Newtonian, SW 250PDS`, 40 characters at most);
  - **the readers**: the viewer seeds the panel's telescope from the header when a capture names one (the panel's own otherwise), and
    `planetary stack` takes it (`PlanetaryBestStack.PupilOf`) when no `--telescope` or `--aperture-mm` is given, and a mono capture's
    filter from its name when no `--wavelength` is.
  A third-party capture keeps what its software wrote: SharpCap's `CameraSettings.txt` names the filter wheel's slot but no telescope,
  and is not read yet.
- **The GUI has no SER playback**: its planetary stack is the live capture's rolling stack, through the node. The derived sharpening of
  that live master is the Derive button ("The live view's derived sharpening", below).

#### What the first viewer run missed (the owner's report, 2026-10-02)

The owner's first Best stack, of the red twin (`calibrated.ser`), came out blurred, with a dark ring round the limb. Under the Auto
stretch it showed a grainy sky and a square about the planet. Three causes, one fix each:

- **The planet came only from the capture's name**, and `calibrated` names none, so the sharpening was the preset's. Shown linear
  beside the derived sharpening of the same master (Jupiter, a 254 mm Newtonian, 650 nm), the preset barely sharpened and dug a ring
  below the sky. The panel now picks the planet (Auto, Jupiter, Saturn) and, for a mono capture, the filter (Auto, L, R, G, B, IR).
  Auto is what the name gives (`PlanetaryCaptureName.Planet`, `.WavelengthNm`), and a caption says what that is before the run.
  - The filter matters, though less than the planet: on the twin's master 650 nm left 0.670 of band error, 550 nm 0.771, against
    1.500 unsharpened.
- **The master opened under the deep-sky auto-stretch.** A SER opens linear on purpose, but the master it gave was a document, and a
  document from a linear view is put back on Auto. The stack's sky noise is 3e-5 (1,500 frames averaged), which Auto lifted thirty
  thousand times into grain, with the disk blown white.
  - The master now names its planet in `OBJECT` (`PlanetaryStackOptions.Planet`, for `planetary stack` and the viewer alike).
  - A frame whose `OBJECT` names a planet or the Moon opened linear (`PlanetaryCaptureName.Named`), as a SharpCap FITS frame does too.
    Linear was still not the look the owner had been shown: it is the planetary stretch since ("The planetary stretch in the viewer").
- **The square is the twin's, not the stack's.** The plain mean of `calibrated.ser`'s 3,000 raw frames, unaligned, shows it, and a
  band across the top 140 rows: `planetary degrade` renders the blurred planet and its halo on a finite window. It is at the level of
  1e-4, inside no metric's region, and a real capture has no such edge.

#### The planetary stretch in the viewer

The owner's goal of 2026-10-02: the viewer's Best stack should look like the comparison shown earlier, 2022-09-03 Red stacked and
sharpened by the derived gains (Jupiter, a 254 mm Newtonian, 650 nm). That comparison was rendered with `planetary stack`'s preview
stretch (`Image.ComputePlanetaryStretchUniforms`: black at each channel's 0.5th percentile, white at the 99.9th on one common scale, a
gamma of 0.75), and the master's sky sits at 0.066 with its disk peaking at 0.29 to 0.32, so the linear view the viewer opened it in
showed a dim, flat disk on a grey sky. The data was never the difference.

- **`StretchMode.Planetary`** is that stretch as a viewer mode: a UI intent like `Auto`, resolved by the document to `Unlinked` uniforms
  from the frame's own percentiles (taken once, at open and off the render thread for a planet's frame), so it never reaches the
  shader. Only a manual white balance applies, a planet having no stars to calibrate on. It is the stretch menu's last entry, so any
  frame may be shown in it by choice.
- **`StretchMode.ForFrame` is the ONE rule for which frames open in it**: a frame whose `OBJECT` names a planet or the Moon.
  `tianwen-fits`, the Explorer thumbnail and `tianwen view` all ask it, so a master's thumbnail is its preview. A deep-sky frame
  opened after one goes back to `Auto`, and the linear toggle (T) returns to the stretch it left.
- **A SER's frames open linear, and STF turns on this stretch** (#1440, the owner's report of 2026-10-10). The toggle used to turn
  on the deep-sky `Auto` the frame before had left, Unlinked on a colour capture: the speckled sky and white disk the linear default
  exists to avoid. A SER now remembers `Planetary` as the stretch STF turns on (`ViewerState.StretchModeBeforeLinear`), and a frame
  that is not a planet's puts `Auto` back there. While the stretch is off, the mode button names that stretch
  (`ViewerState.StretchModeOn`); it read "Unlinked", a mode in effect nowhere. Pinned by `ViewerSerStretchTests`.
- **What it does to the real capture** is in "The best stack of a real capture, as the viewer shows it", below.

#### The best stack of a real capture, as the viewer shows it

`ViewerBestStackProbe` (on demand, `TIANWEN_BEST_STACK_PROBE`) runs the viewer's Best stack of a real capture as `tianwen-fits` runs
it: the SER dropped, the panel's planet and telescope set, Shift+K, and the master it opens drawn through the CPU mirror of the shader
with the uniforms the viewer computes. On 2022-09-03 Red (12,990 frames of 800 by 600, Jupiter, a 254 mm Newtonian, 650 nm from the
name; the code of this change, Release, with another session's tests on the machine):

- **The whole run took 248 s**, stack and derived sharpening, against the twin's 55 s for 3,000 frames: linear in the frames.
- **The gains came out 12.71, -0.27, 1.23, 0.79** against the example's 13.06, -0.39, 1.26, 0.79; the viewer's Newtonian is 25 %
  obstructed by design, `planetary sharpen --telescope newtonian` the owner's 58 mm in 254.
- **The disk matches the example**: inside it, the two drawn with the same stretch correlate at 0.9989, an RMS difference of 0.0082 of
  white. The viewer draws its master exactly as the stretch says (the script's power-law gamma lifts the sky a shade the shader's
  curve does not).
- **Two differences remain, both the bounded fix's** (#1168, the default since the example was drawn): the ring outside the limb is
  gone, and so is the moon's sharpening. Bounded holds everything outside the limb at the stack, the moon beside Jupiter included (peak
  0.024 above the sky over 12 px, where the floored example made it 0.101 over 4 px), and it would hold Saturn's rings the same way.
  Holding only what the planet explains there is #1181, below.
- **After #1181** (the probe again, the code of that change): the disk correlates with the example's at 1.0000, an RMS difference of
  0.0004 of white, and the moon is 0.0998 over 4 px against the example's 0.1014 over 4. What is left is the ring the example shows
  outside the limb and the viewer's master does not, which is the bounded fix doing what the owner chose it for.

#### The moons under the bounded fix

#1181. The bound holds everything outside the limb at the stack, the moons with it. The rule, set in the issue before measuring, on the
three twins that carry the Galilean moons (`r8m`: calibrated, nostill, warped, 3,000 frames each, stacked by the pipeline) and on
2022-09-03 Red's viewer master: the ring stays gone (limb profile error and rebound no worse than bounded's on every twin), the moon comes
back (its peak within 10 % of floored's, its width no further from the truth's), and the disk is untouched. `planetary sharpen` now reads
each moon (`PlanetaryMetrics.CompactSources`, `SourcePeak`) beside the limb's metrics. Three candidates, each holding outside the limb
except where its mask frees the light (the code of this change, Release):

| | Floored | Bounded | 1: above the planet's model | 2: above its own median | 3: about a local maximum |
|---|---|---|---|---|---|
| calibrated: limb profile, rebound | 0.0112, 0.0052 | 0.0102, 0.0023 | 0.0112, 0.0052 | 0.0112, 0.0051 | 0.0102, 0.0023 |
| calibrated: the moon's peak (truth 0.490) | 0.524 | 0.159 | 0.524 | 0.524 | 0.525 |
| nostill: limb profile, rebound | 0.0045, 0 | 0.0043, 0 | 0.0045, 0 | 0.0045, 0 | 0.0043, 0 |
| nostill: the moon's peak | 0.506 | 0.368 | 0.506 | 0.506 | 0.506 |
| warped: limb profile, rebound | 0.0129, 0.0058 | 0.0107, 0.0029 | 0.0129, 0.0057 | 0.0128, 0.0054 | 0.0107, 0.0029 |
| warped: the moon's peak | 0.428 | 0.112 | 0.428 | 0.428 | 0.429 |
| 2022-09-03 Red: rebound | 0.0120 | 0.0101 | 0.0120 | 0.0120 | 0.0100 |
| 2022-09-03 Red: the moon's peak | 0.550 | 0.131 | 0.550 | 0.550 | 0.551 |

- **The first two brought the ring back**: each freed what stood above the far sky's noise by five sigmas, the stack above the limb
  fit's model through the kernel (1) or above its own 11 px median (2), and a 1,500-frame stack's sky is so quiet that the halo's own
  shape crosses that line all round the limb.
- **The third passes**: only a local maximum of the stack beyond 1.05 radii that stands above its own neighbourhood by twenty sigmas
  and a hundredth of the disk is a moon, and 5 px about it are free. The planet's halo only falls away from the limb, so it holds no
  maximum. Its masters differ from bounded's in 9 to 16 pixels about the moon and are bit for bit bounded's everywhere else; the band
  score's 0.001 on the calibrated twin (0.454 against 0.453 in band 1) is the score's own limb-fit registration seeing the brighter moon,
  read after the measurement from that comparison.
- **Adopted as `Bounded` itself** (`PlanetaryDering.Bounded`), so the owner's choice keeps its name; the two failed candidates are not
  kept. Saturn's rings are not compact, so the bound still holds them: #1184.

### The live view's derived sharpening

The owner's choice of 2026-10-02 for the live view (the viewer's stacked view of a SER, K, and the GUI's planetary capture): a Derive
button works out the derived sharpening's gains for the master on show, in the background (measured below: 39 to 48 s on a 320 x 240 colour master, so the caption counts the seconds and names the stage rather than
promising a duration), and seeds the six
wavelet dials with them; every later master is then sharpened by the dials, at the cost of a wavelet pass. The telescope is the panel's,
which the GUI seeds from the profile's OTA as a capture starts (`PlanetaryCaptureController.SeedTelescope`).

- **The pieces**: `PlanetaryBestStack.DeriveGains` (the batch's derivation, the reason in words when it derives none: no telescope, no
  named Jupiter or Saturn with frame times, no limb fitted), `PlanetaryBestStack.SliderOptions` (the gains as the dials apply them) and
  `WaveletDerivation` (UI), ONE for the viewer and the GUI. Reset puts the preset back and forgets the derivation.
- **The derivation's stages and their time** (#1882): `DeriveGains` reports `Finishing` (the colours moved onto green by their own limbs,
  colour masters only), `Sharpening` (the gains) and `BalancingColour` through `IProgress<PlanetaryStackProgress>`, the stages and the
  `PlanetaryStageTimer` of the batch stack (#1879). The caption reads "Deriving the gains from this master", the stage's words and the
  seconds so far, and each finished derivation logs its per-stage wall times at Information. **Measured**, Release, the desktop (win-x64,
  16 cores, GTX 1070, which this CPU path does not use), `master_2021-12-16-1119_3_` (a Saturn colour master, 320 x 240 x 3, 927,360 bytes),
  a stand-in 254 mm Newtonian (obstruction 58 mm, four vanes), 650 nm, saturation 1.1, four derivations in one process:

  | Run | Total | Finishing | Sharpening | BalancingColour |
  |---|---|---|---|---|
  | 0 (first, with the JIT) | 40.8 s | 23.9 s | 9.2 s | 7.7 s |
  | 1 | 46.6 s | 21.7 s | 13.5 s | 11.4 s |
  | 2 | 38.7 s | 18.4 s | 9.7 s | 10.6 s |
  | 3 | 48.3 s | 21.1 s | 9.4 s | 17.7 s |

  **One stage dominates: `Finishing`, the per-channel limb alignment, is about half of every run** (18 to 24 s), the sharpening is a steady
  9 to 13 s, and the colour balance swings most (8 to 18 s). The runs wander by 25 % with the box shared, and the first run was no slower
  than the others, so the JIT is not the cost; read the stage's share, not the second. The Surface's numbers (win-arm64) are the bench
  #1891; making `Finishing` faster is #1893.
- **The dials apply derived gains as the derived sharpening does**: no denoise, and held at the darkest level the frame records
  (`WaveletSharpenOptions.HoldAtDarkest`, its 0.001 quantile). The floored fix holds at the sky the limb fit finds, which a wavelet pass
  on a live master has no limb fit for; the darkest recorded level stands in for it.
- **The rule, set before measuring**: the dials seeded with a twin's derived gains must leave the band error (bands 1 to 4, inside 0.9
  radii) within 0.01 of the batch's floored derived sharpening of the same master, and the limb's undershoot under 0.02, on every twin.
  `planetary sharpen --sliders` reads both (the code of this change, Release, each twin's pipeline master):

  | Twin | Stacked | Floored derived sharpening | The dials, seeded | Undershoot (dials) |
  |---|---|---|---|---|
  | calibrated | 1.500 | 0.664 | 0.664 | 0.0000 |
  | nostill | 0.559 | 0.292 | 0.292 | 0.0000 |
  | warped | 1.667 | 0.820 | 0.820 | 0.0000 |

  It passes: the dials sharpen as the floored derived sharpening does, band for band (the warped twin's finest band 0.544 against
  0.543). They do not reproduce the batch default, `Bounded`, whose hold outside the limb needs the limb fit (#1168); a live master
  keeps the floored ring outside the limb at its rebound, 0.0052 on the calibrated twin.
- **A derived gain can pass a dial's end** (9.7 on the warped twin's finest band, -0.65 on its second; 13.1 and -0.39 on the real Red
  capture): the gain is kept as derived and only its dial rests at the end of the track (0 to 10).
- **Pinned** by `PlanetarySharpeningTests.TheLiveSlidersSeededWithTheDerivedGainsSharpenAsTheDerivedSharpeningDoes` and, through the
  host, `ViewerWaveletDeriveTests`. The latter found the e2e harness never asked the loop's `WantsFrame`, which ticks SER playback and
  the stacked view's stack, so no stacked view had ever built a master there; `ViewerE2E.Frame` asks it now.

#### The feathered limb on the live view (#1201)

The owner's call of 2026-10-03: the live view's sharpening draws no sharpening outside the limb, as the batch's has since #1192
(`PlanetaryLimbFix.ModelFeathered`), now that a limb fit costs 2 to 3 s (#1106). Until now the dials held each channel at its darkest
level, the floored fix, which on 2022-09-03's Red is the black band at the limb and the faint arcs past it (#1171).

- **What Derive keeps**: the limb fit it already makes, and the planet's sharp model through the pupil's diffraction for each channel
  (`PlanetaryLiveLimb`, built by the batch's own sharpening from the fit and the models it made). Every later master is sharpened by the
  dials and then drawn outside the limb as the batch draws it: the same window about the planet, the same normalisation off the stack, the
  model out to 1.5 radii feathered back to the stack by the window's inscribed circle, the moons free, and the stack as it is beyond the
  window (`PlanetaryDering.Outside`, one routine for both).
- **It follows the disk**: each master's disk is found by the fit's own start (`PlanetaryLimbFit.Start`, a centroid). Moved past 0.25 px
  from where the kept fit was found, the model is drawn again at the new centre; the start's radius off by more than 5 %, the fit is made
  again. A master whose disk the start or the fit cannot find is shown as the dials make it. (Written first as a fit warmed from the kept
  one; on the sharpening's fixture that landed 0.09 px of radius from the batch's cold fit of the same master, so it is made cold, as the
  batch makes it, and the drawing is the batch's again.)
- **Hand-set dials** get the same once a fit exists; Reset puts the preset back and keeps the fit, which belongs to the master, not to the
  gains.
- **The rules, set before measuring**:
  1. On one master the live path (the dials seeded with the derived gains, then the kept limb) and the batch's derived sharpening agree
     outside the limb to within 1e-4 of the disk's level, past a moon's reach, and inside it the band error (bands 1 to 4, inside 0.9 radii)
     within 0.01 as before. Pinned by a test on the sharpening's fixture, read on each twin's pipeline master by `planetary sharpen
     --sliders`.
  2. On every twin the live path's limb profile error is within 0.002 of the batch's and below the floored dials'.
  3. Drawing the limb on a master that has not moved costs under a fifth of the dials' wavelet pass (Release, a twin's master).
  4. By eye, on 2022-09-03 Red: the live view with derived dials beside the viewer's Best stack, both hard-stretched about the sky, shows
     no black band and no arcs past the limb. The owner judges.

##### The feathered limb on the live view: results (2026-10-03)

`planetary sharpen --sliders` on each twin's pipeline master and on 2022-09-03 Red's (the code of this change, Release, the derived
sharpening at its default, `ModelFeathered`):

| Master | Outside the limb, live against batch | Band error: batch, live, dials alone | Limb profile error: batch, live, dials alone |
|---|---|---|---|
| calibrated twin | 0 | 0.658, 0.658, 0.664 | 0.0061, 0.0061, 0.0115 |
| nostill twin | 0 | 0.293, 0.293, 0.292 | 0.0033, 0.0033, 0.0044 |
| warped twin | 0 | 0.813, 0.813, 0.820 | 0.0079, 0.0079, 0.0139 |
| 2022-09-03 Red | 6.5e-7 | (no truth) | (no truth) |

- **Rule 1 passes**: outside the limb the live drawing IS the batch's, to float rounding, and so is the inside's band error; the dials alone
  differed from the batch by 0.02 to 0.47 of the disk's level there. Pinned by
  `PlanetarySharpeningTests.TheLiveDialsAreDrawnOutsideTheLimbAsTheBatchDrawsIt`, and through the viewer by `ViewerWaveletDeriveTests`
  (masters drawn after Derive, and after Reset with the preset's dials).
- **Rule 2 passes**: the live path's limb profile error is the batch's on every twin, about half the dials' alone.
- **Rule 3 fails**: the drawing costs 14 to 24 ms on an 800x600 master beside a wavelet pass of 13 to 17 ms (warm, the median of five, on a
  box another session's long run was loading; one run read the wavelet pass at 99 ms). A fifth would be about 3 ms, and the fit's own
  start alone takes 4.5 ms. It was 55 to 100 ms until `MetricDisk` worked its axis's cosine and sine out once rather than at every pixel
  (a bit-identical change every metric gains from; the twins' numbers above are the same before and after it). What is left is the start
  and the medians the batch's own normalisation and moon finder take, which the live view must take the same way to draw the same thing.
  At a live master's rate (each one a window stack first) it is a small part of a master; left as it is, the failure recorded.
- **Rule 4 passes on the owner's eye** (2026-10-03): of the four panels (as stacked, the Best stack, the live view with the kept limb,
  the dials alone; linear and hard-stretched about the sky) the live view with the kept limb "looks cleanest". The dials' black band and
  arcs past the limb are gone, and the live view is the Best stack's limb.
- **What the owner will see change besides the limb**: a moon beyond the sharpening window stays as stacked, as the Best stack has it since
  #1192; the dials alone sharpened every moon (on Red, the two outside the window read 0.66 and 0.62 peaks sharpened, 0.20 and 0.15 now).
  Sharpening a moon wherever it lies, in the batch and the live view alike, is #1211, below.

##### A moon beyond the sharpening window (#1211)

**Every moon `PlanetaryMetrics.CompactSources` finds on the whole frame is sharpened now, wherever it lies** (2026-10-05). Beyond the
planet's window, the batch cuts a 128 px window about the moon (mirrored at the frame's edges, as the planet's is cut) and sharpens it by
the channel's own gains; the live view takes its dials' sharpening there. Within `PlanetaryDering.MoonReachPx` (5 px) of the moon, outside
the planet's window, the master takes that sharpening held at the sky, which is what a moon inside the window keeps
(`PlanetaryLimbWindow.PasteMoonsBeyond`, ONE routine for `PlanetarySharpening.Sharpen` and `PlanetaryLiveLimb.Draw`).

The issue's rule compared each moon beyond the window with the moon inside it, which are different moons (0.201 / 15 px and 0.149 / 14 px
as stacked against 0.129 / 12 px), so it was amended on the issue before measuring: each moon against what the dials, the same gains over
the whole master, make of THAT moon. On 2022-09-03 Red:

| Moon | As stacked | Before, batch and live | After, batch and live | The dials alone |
|---|---|---|---|---|
| (655, 371), inside the window | 0.129, 12 px | 0.541, 4 px | 0.541, 4 px | 0.541, 4 px |
| (630, 462), beyond it | 0.201, 15 px | 0.202, 15 px | 0.646, 8 px | 0.647, 8 px |
| (499, 66), beyond it | 0.149, 14 px | 0.150, 14 px | 0.614, 4 px | 0.614, 5 px |

(Peak above the sky in disk units, width above half.) Rule 1 holds, within 0.2 % and a pixel, batch and live alike. Rule 3 holds: 162 pixels
changed, all within 5 px of the two moons, every other pixel byte for byte the master before, batch and live. Rule 2's own words hold, nothing
below the sky about a moon: the lowest within 12 px is the sky itself (+0.13 of its spread), the floor the moon inside the window already sat
on; its stricter proxy, nothing below the as-stacked minimum there, fails by 1e-4 for that reason, as it does for the moon inside. The
original rule (within 10 % of 0.541 and 4 px) fails as written, by construction: the dials alone give the outside moons 0.646 and 0.614. The
live drawing costs about 5 ms more a master (21 to 26 ms), the frame's own moon search. Pinned by
`PlanetarySharpeningTests.AMoonBeyondTheSharpeningWindowIsSharpenedAsOneInsideItInTheBatchAndTheLiveView`, which fails on the code before.

### A master's picture in numbers

The owner asked (2026-10-03) for the four outputs of 2022-09-03 Red in numbers beside the panels: contrast, the background's
uniformity, and the light found past the limb against the light expected there. `tianwen planetary compare` reads several masters of
one capture side by side (`PlanetaryPicture`, every value in each master's own disk units):
- **the disk**, inside 0.9 radii: its contrast, its detail in each a trous band, and the pixels clipped at its peak or held at its sky;
- **the limb's glow**, 1 to 1.5 radii: the light found against the planet's sharp model through the pupil (`PlanetaryPicture.Diffracted`,
  the model the derived sharpening draws there), and the pixels more than 3 noise from it either way;
- **the sky**, past 2.5 radii with the moons left out: its noise about its plane, the plane's gradient across the frame, its blocks' scatter
  over what the noise gives them, and its outliers against a Gaussian's count.

A master the size of the first is read on the first's disk, model and moons. Two things forced that. The limb is steep, so a refit 0.1 px
larger moved several disk pixels' worth of light out of the glow and made the Best stack look 9 % short of the model it drew. And a
sharpening's ring holds local maxima the moon finder took for moons (16 on the old live dials), masking most of its glow. A master of
another size, another program's crop, gets its own fit.

**2022-09-03 Red** (the stack, the Best stack, the live view with its kept limb, the live dials before #1201):

| | Stacked | Best stack | Live, new | Dials, old |
|---|---|---|---|---|
| Disk contrast (RMS over mean) | 0.250 | 0.248 | 0.248 | 0.249 |
| Detail, bands 1 / 2 / 3 | 0.0034 / 0.0097 / 0.0260 | 0.0141 / 0.0194 / 0.0325 | the same | 0.0141 / 0.0194 / 0.0321 |
| Glow found (38.7 expected) | 145.5 | 38.8 | 38.8 | 122.2 |
| of which to 1.1 radii (24.3 expected) | 103.8 | 24.4 | 24.4 | 52.8 |
| Glow pixels 3 noise above / below | 7,226 / 164 | 0 / 0 | 0 / 0 | 8,602 / 277 |
| Sky noise | 0.00012 | 0.00012 | 0.00012 | 0.00062 |
| Sky outliers above / below (583 expected) | 16,713 / 1,417 | the same | the same | 2,973 / 0 |

- The overall disk contrast hardly moves (the belts and the limb darkening set it); the detail goes into bands 1 and 2.
- The Best stack's and the live view's glow equal the model **by construction**, since that is what they draw there. The twins' limb profile
  error is the independent check.
- The old dials put back 3.2 times the expected glow (the arcs) with pixels below it too (the black band), and lifted the sky's noise five
  times.
- The stack's own sky is not flat noise: its blocks scatter 47 times what its noise gives them, and its outliers run 29 times a Gaussian's.
  Every output inherits that.
- **The expected glow is a model**, and with the pupil's whole wing in it and in the renderer the two agree within 4 % out to 2.5 radii.
  The table was read before that (#1213, below): against the full wing, Red's expectation is 53.1 (28.7 to 1.1 radii), and the Best stack and
  live view sharpened again draw 53.3.

### A planetary master's colour

A colour master keeps the camera's own colours today: the preview subtracts each channel's black point and scales the three by one
factor, so 2022-09-29 and the Uranus-C nights come out green and 2021-12-16 orange, by the camera and its capture-time white balance. The
owner asked (2026-10-03) for the right ratio between the channels and the right saturation, from OPAL or from Wikipedia. The two meet:
Wikipedia's lead image of Jupiter is OPAL's own true-colour composite (`Jupiter_OPAL_2024.png`, Hubble WFC3, 5 January 2024, public
domain), and OPAL's reflectance maps are in the corpus. The design, the narrowband trap (a broadband blue lies between F395N and F502N,
where Jupiter darkens steeply) and the rule to set before measuring are #1212. Saturn waits on its ring model (#1184); its Wikipedia image
was hand-adjusted in February 2026 and is the weaker reference.

**The composite is not colorimetric.** Commons calls it true colour; NASA's own page (science.nasa.gov, "Jupiter OPAL 2024", processing
by Joseph DePasquale, STScI, HST program 16995) does not, and gives its key: blue F395N, green F502N, red F658N, "assigning different hues
to each monochromatic image". So its blue is the 395 nm sample, the very trap above, and its channel balance is its processor's choice. It
can still be the right look; the rule below finds out before it is used.

#### The rule, set before measuring

Written 2026-10-03, before any colour capture or reference was read. A disk's colour is the chromaticity (r, g) = (R, G) / (R + G + B) of
its mean LINEAR RGB inside 0.9 radii, each channel's sky subtracted. A 4 % change in one channel moves r or g by about 0.010 on Jupiter.

- **Two targets.** (A) the composite, decoded from sRGB to linear. (B) physics: OPAL's 2024 maps rendered at the composite's own geometry,
  disk-averaged per filter, joined into a reflectance spectrum across the filters (linear and monotone-cubic, their difference the method's
  uncertainty), and taken under D65 through the CIE 1931 observer (`CieReferenceData`) into linear sRGB, so a white disk renders white.
- **Rule 1.** A and B agree when their disk-mean (r, g) differ by at most 0.010 each, B's method uncertainty added. Then A is the target, its
  belts' colour included. Otherwise B is the target for the balance and for the saturation, and A is set aside.
- **Rule 2.** Each capture is balanced to the target's disk mean, one gain a channel. That takes Jupiter's colour as the same between
  apparitions, which holds only if OPAL's 2022 and 2024 maps, rendered at one geometry, give disk means within 0.010; otherwise each capture's
  target comes from its own apparition's maps.
- **Rule 3.** Saturation compares the balanced master's chroma spread with the target's, the target blurred to the master's resolution. The
  spread is the pixel-weighted RMS distance of 2-degree planetographic latitude bins' (r, g) from the disk mean, inside 0.8 radii. A factor is
  applied only when the ratio leaves 0.9 to 1.1.
- **Adoption** is the owner's eye on the five colour captures (2021-12-16, 2022-09-29, 2022-10-09, 2024-12-15, 2025-01-02).

#### The colour measurement, against the rule

`tianwen planetary colour <label=master.fits>... --composite <png> --opal <dir>` (`PlanetaryColour`), 2026-10-03, on the five colour captures'
stacked masters (each capture's planetary stack at its defaults). OPAL's maps on disk were completed first from MAST (cycles 29 and 31):
F467M, which lies in the gap where a broadband blue does, for 2022 and 2024, and 2024's F658N and its first rotation (2024c), so each
apparition has all five visible filters and 2024 both rotations. No maps of the composite's own January 2024 visit are published; the
nearest are November 2024's. Each map is scaled to I/F by its readme's factor (the FITS values are on arbitrary scales, one a filter).

- **Rule 1 fails: the target is B.** At the composite's geometry, OPAL 2024 averaged over a rotation gives (r, g) 0.3566, 0.3451 (R/G 1.033,
  B/G 0.865; the linear and cubic joins 0.0025 apart, F467M having filled the gap). The composite reads 0.3838, 0.3362 (R/G 1.142, B/G 0.833),
  0.0272 away, past the 0.0125 allowed. Its key's raw filter ratios there would be R/G 1.087 and B/G 0.696 (F658N, F502N and F395N
  over F502N), so its processor lifted the blue and still left the disk warmer than the observer reads it.
- **Rule 2 holds.** OPAL 2022 and 2024 lie 0.0009 apart, so Jupiter's disk-mean colour is one for every capture here. A rotation moves a
  filter's disk mean at most 1.8 %.
- **The gains each capture asks** (B, green held at one), with the camera's own disk mean:

  | Capture | Camera | Disk mean as captured, R/G and B/G | Gain R | Gain B |
  |---|---|---|---|---|
  | 2021-12-16 | ASI462MC | 1.381, 0.645 | 0.749 | 1.329 |
  | 2022-09-29 | ASI462MC | 0.791, 0.581 | 1.307 | 1.477 |
  | 2022-10-09 | ASI462MC | 0.965, 0.764 | 1.071 | 1.122 |
  | 2024-12-15 | Uranus-C | 0.928, 0.657 | 1.114 | 1.316 |
  | 2025-01-02 | Uranus-C | 0.926, 0.649 | 1.116 | 1.333 |

  The two Uranus-C nights ask the same gains to 1.3 %; the ASI462 nights differ by their capture-time white balance.
- **Rule 3 asks for more saturation on every capture, by an amount the blur leaves open.** The balanced master's chroma spread against B's at
  the master's resolution, the target blurred by the limb fit's core alone or by its core and halo (the halo sits at its bound on every
  capture, R7 part 2, so neither is known to be the stack's blur):

  | Capture | Master's spread | B's, core | Ratio | B's, core and halo | Ratio |
  |---|---|---|---|---|---|
  | 2021-12-16 | 0.0084 | 0.0116 | 0.72 | 0.0094 | 0.90 |
  | 2022-09-29 | 0.0061 | 0.0114 | 0.53 | 0.0084 | 0.73 |
  | 2022-10-09 | 0.0032 | 0.0101 | 0.32 | 0.0074 | 0.43 |
  | 2024-12-15 | 0.0080 | 0.0169 | 0.47 | 0.0126 | 0.64 |
  | 2025-01-02 | 0.0103 | 0.0154 | 0.67 | 0.0134 | 0.77 |

  A factor of 1.1 to 3.1 by these, so the owner's eye decides how much (the rule's adoption step). Why the masters are duller is not
  measured here. The likeliest cause is the camera's own channels, broader and more overlapping than the observer's sRGB primaries, which a
  gain a channel cannot undo; a saturation factor stands in for the matrix the rule leaves out. 2022-10-09 is the dullest by far.
- **The composite is no saturation reference either:** blurred to each master its spread is 3 to 4 times B's.
- Found on the way: turning a planet to another central meridian must turn the Sun with it (`PlanetAspect.TurnedTo`); the first rotation
  average turned the meridian alone, the Sun swung round the planet, and a filter's disk mean ranged 262 %.

#### The balance, as adopted

`PlanetaryColourBalance` (2026-10-03), the default for a colour master of Jupiter in `planetary stack` and the viewer's Best stack:
- **The target is a constant**, Jupiter's disk-mean colour from OPAL's reflectance (R/G 1.034, B/G 0.861), since rule 2 found it one colour
  for 2022 and 2024. So nothing ships OPAL's maps.
- **Each channel's sky is taken off and one gain a channel takes the stack's disk mean to the target**, the disk the limb fit's at the
  stack's instant. The gains are the stack's, applied to the stack and to its sharpening alike.
- **Then a saturation of 1.4 about the target colour**: each pixel's departure from Jupiter's colour at its own luminance is scaled, so the
  luminance is kept and the disk's mean stays on the target. The owner chose 1.4 from previews at 1, 1.4 and 2, and the centre from 1.4
  about grey against 1.4 about Jupiter's colour: about grey also turned the whole disk about 0.009 yellower than the measured colour.
- **Since 2026-10-06 the saturation is 1 by default and 1.4 an option** (`PlanetaryColourBalance.EyeSaturation`,
  `planetary stack --colour-saturation 1.4`). The owner saw no difference between the gains alone, 1.4 and the camera's matrix on the five
  captures, and measured as shown none was there to see: each pixel moved 0.002 to 0.003 in OKLab at 1.4 and 0.0035 to 0.0045 through the
  matrix, against the 0.02 an eye can tell, and the disk's mean colour not at all. The boosted look moved them 0.008 to 0.010, 9 to 13 % of
  the disk past what the eye tells (#1212).
- **Since 2026-10-19 the saturation is 1.1 by default, and the white point stays the planet's own with grey an option** (#1664, the owner's
  choice by eye on each capture's Hann master as OPAL, x1.1, neutral and both, beside its post; nothing fitted to a post). 1.1 is what the
  twins' truth asks back from the blur (L-COLOUR: the 14 held EdgeHD Jupiter twins' masters held 0.0092 to 0.0103 of the truth's 0.0112
  spread, the gain bringing each nearest its truth 1.01 to 1.12); it moves 3 of the 4 posts' spread nearer, and the rest of their 1.7 to 2.1
  times on Jupiter is their saturation, a look. `planetary stack --white-point neutral` takes the disk to grey (card CBALWP): nearer both
  Jupiter posts (cast 0.012 and 0.007 off against OPAL's 0.028), far off the EdgeHD Saturn's (0.064 against 0.015), whose rim it colours.
- **It comes after the sharpening**, which reads each channel's edge through that channel's own diffraction; the saturation mixes the
  channels (at 1.4 red takes about a third of green, negatively).
- **Both masters say so**: the FITS cards CBALGNR, CBALGNB and CBALSAT. `planetary stack --colour-saturation` sets the strength,
  `--no-colour-balance` and `--legacy` leave the camera's colours. The Enhance panel's planetary half carries the same choice as two stops,
  `Truth 1.1` (the measured one) and `Eye 1.4` (#1880), which the next Full stack writes as CBALSAT and the next Derive's balance takes;
  on a mono source the row is a caption giving the reason. A mono master, another planet, or a limb that does not fit is left as
  captured and the log says which.
- **The live view takes the same balance since 2026-10-05** (#1212's one routine for all three): its Derive reads the balance the batch
  would give the master on show (`PlanetaryBestStack.DeriveGains`, at the default saturation) and keeps it with the limb
  (`PlanetaryLiveLimb.Balance`), and every master it draws is given it last, through the same `ColourBalance.Apply`, its sky read about the
  disk where the followed limb has it. On the sharpening's fixture made colour by three camera gains the live disk reads (r, g) 0.3572,
  0.3454 against the batch's 0.3570, 0.3454 (0.4865, 0.3243 as captured), the same gains
  (`PlanetarySharpeningTests.AColourLiveViewIsBalancedAsTheBatchBalancesItsMaster`). Before a Derive the live view shows the colours as
  captured, as it shows the dials' sharpening only once derived.
- **Left open:** 2022-10-09's limb grows a colour fringe as saturation rises, the misregistration #1202 leaves at the limb, and the owner's
  eye on every colour capture (#1212's last box). A balanced master's sky rendered blue in the planetary stretch until #1229, below.

#### A balanced master's sky in the planetary stretch (#1229)

A balanced master's sky is zero in every channel, but its noise and its sharpening's troughs are wider where the balance's gain is larger
(blue's 1.3 to 1.5), and the planetary stretch (`Image.ComputePlanetaryStretchUniforms`) set each channel's black point at its own 0.5 %
percentile, so the noisier channel's black point sat further below the sky and the sky rendered navy. **A balanced master now takes ONE black
point for all three channels, the highest of their percentiles** (2026-10-05). The master says it is balanced through
`ImageMeta.IsColourBalanced`, read from the balance's own CBALSAT card and set by `PlanetaryColourBalance.Apply` on the image it makes, so
the preview PNG, a reopened master and the viewer's Best stack all take it. An unbalanced master keeps a black point a channel: there it is
what takes the channels' unequal skies off.

Measured by `planetary colour --preview`, which now reports each preview's sky as rendered (`PlanetaryColour.RenderedSky`: each channel's
mean where `PlanetaryMetrics.SkyLevel` reads the sky, in levels of 255), on the five colour captures' sharpened masters, about grey and about
the disk, at saturation 1, 1.4 and 2. The rule, set before the second run: the defect reproduces before; after, every one of the 30 balanced
previews has a channel spread at most 0.5 level, no sky is brighter than its darkest channel was, and the unbalanced previews are unchanged.
All four held, the unbalanced previews byte for byte. Blue's excess, before and after (the two Uranus-C nights carry it; the ASI462 nights
were within a third of a level before):

| Capture | Saturation 1, before | after | Saturation 2, before | after |
|---|---|---|---|---|
| 2021-12-16 | 0.01 | 0.02 | 0.01 | 0.03 |
| 2022-09-29 | 0.11 | 0.02 | 0.31 | 0.06 |
| 2022-10-09 | 0.01 | 0.03 | 0.06 | 0.05 |
| 2024-12-15 | 2.30 | 0.05 | 4.40 | 0.09 |
| 2025-01-02 | 5.09 | 0.06 | 8.89 | 0.09 |

(The channel spread in levels of 255, about the disk; about grey within 0.2 of it.) **Found on the way:** an UNBALANCED Uranus-C master's
sky renders blue too, 1.8 and 4.0 levels as captured on 2024-12-15 and 2025-01-02, where the per-channel percentile was meant to neutralise
it; the planetary stretch has no disk to read the sky by, so that is its own issue (#1258), below.

#### The demosaic's border mixed colours (#1258)

The unbalanced Uranus-C sky was not the stretch's to fix. Blue's darkest 0.5 % on 2025-01-02 was the frame's **outermost row and column**:
the MHC demosaic read a tap past the frame's edge by REPEATING the edge sample, and in a Bayer mosaic that is the neighbouring colour, so the
outer two rows and columns mixed colours wherever the colours' levels differ. The ASI462 masters' sky is zero, so the same mixing left
nothing there; the Uranus-C masters keep a pedestal (0.065 to 0.089), and blue's edge row sat 12.2e-3 (13 %) below its sky. The stretch's
per-channel 0.5 % black point landed on those pixels.

**Every copy now mirrors about the edge sample** (2026-10-05): x to -x and x to 2(n-1)-x keep a tap's parity and so its colour, for any
frame size. It is one rule in three places that must agree: the CPU MHC (`Image.AtMirrored`), SER.Lib's `SerImaging.At` (its MHC and
bilinear, SER.Lib 1.2.191) and the shader's `rawAt`, which the shader's bilinear branch now reads through too (it fetched past the texture,
which is undefined). VNG and AHD already filled their border from same-colour samples in a clipped window. Pinned by a mosaic whose
colours are each flat at their own level, exact at every pixel, border included: `DebayerMhcTests` (four pattern phases, odd and even
sizes), SER.Lib's `SerImagingTests`, and `GpuVngDebayerParityTests` through the shader's MHC and bilinear, all of which fail with the
repeated edge; a one-level flat field passes either way. The same harness now holds the shader's MHC to the CPU's, which nothing had
compared: at most 1 byte apart, border included, against 63 for the VNG control. Since #1414 the shader side covers what the CPU side
does: every pattern phase at odd and even sizes, through VNG's own rim as well, the flat mosaic and both comparisons with the CPU (at most
1 byte apart on every phase, against 61 to 77 for the controls). A rim that ignores the Y phase fails four of those cases and passes
every RGGB one, which is all the shader had been tested on.

Re-stacked, the five colour captures against a rule set before re-stacking: each master's outermost rows and columns within 5 times the
interior sky's median absolute deviation, every channel (2025-01-02 had been 48 to 175 times, 2024-12-15 28 to 261, now at most 2.4 and
4.1); the unbalanced sky's channel spread at most 0.5 level on all five (it is 0.02 to 0.08; 1.76 and 3.79 on the Uranus-C nights before);
the 30 balanced previews still at most 0.5 (at most 0.09). The interior and the disk colours are unchanged.

### The diffraction glow's far wing

Found writing `PlanetaryPictureTests` (2026-10-03). A Jupiter rendered through a 254 mm, 23 % obstructed pupil at 650 nm
(`PlanetaryRender.RenderDiffracted`, R = 40 px), its limb fitted exactly (R 40.020, k 0.951), against the sharpening's own expectation (the
fit's sharp model through `PlanetaryInverse.Diffraction`, as `ModelFeathered` draws it past the limb). Light in rings of 0.05 radii, disk
pixels' worth, as the two stood then:

| Radii | 0.90 | 0.95 | 1.00 | 1.05 | 1.10 | 1.15 | 1.20 | 1.25 | 1.30 | 1.35 | 1.40 | 1.45 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Rendered truth | 212.1 | 124.9 | 16.80 | 4.00 | 2.00 | 1.24 | 0.81 | 0.58 | 0.36 | 0.23 | 0.12 | 0.08 |
| Sharpening's model | 210.8 | 124.7 | 16.45 | 4.46 | 2.62 | 1.90 | 1.59 | 1.26 | 1.01 | 0.87 | 0.75 | 0.70 |

At the limb they agreed within 2 to 3 %; past 1.1 radii the model held up to 6 times the truth's light. Both matter: the Best stack and the
live view draw the model's wing to 1.5 radii, and the twins' truths, which judged every limb fix, are the renderer's.

**Settled (#1213, 2026-10-03): both were short, the renderer far more.** An aperture's edge spread falls off only as one over the distance:
of a point's light, lambda P / (2 pi^2 A theta) lies beyond theta, P the pupil's edge length and A its area (Airy's 2 lambda / (pi^2 D theta)
for a clear circle). Both paths computed the pupil's PSF on 128 samples at the fine scale:
- the renderer convolved the scene with that square, so no light reached past it: its glow fell to nothing beyond 1.6 radii;
- the model sampled its radial transfer on that grid's frequencies, too coarse near zero frequency to hold the wing, and ran 12 to 25 %
  short past the limb against the same model on a 2,048-sample grid, which converged to 2 % out to 1.3 radii.

**The fix is one rule, `PlanetaryRender.DiffractionGridFor`**: a diffraction PSF's grid is a power of two at least twice the extent it is
used over. For the renderer that is the fine frame, now convolved over the grid's period; for the model it is the window
(`PlanetaryInverse.Diffraction(reachPx)` through `PlanetaryLimbWindow.Diffraction`, so the batch and the live view alike). The two now agree
ring by ring from 1 to 2.5 radii within 4 %, most rings within 1 to 2 % (`TheSharpeningsGlowIsTheRenderedTruthsRingByRing`), and the
picture's glow test holds the whole 1 to 1.5 radii.

The FFT still leaves one thing. The PSF is periodic on its grid, so light that truly falls more than a frame away folds back into the frame:
0.06 % of the flux for a clear aperture and a disk of radius 40 in a 128 px frame, 0.26 % with four 1 mm vanes, whose spikes reach farthest.
That frame loses 0.43 % of the flux past its edges and one twice as wide 0.22 %, each under the edge-spread bound at its nearest edge (1.9
and 0.49 %; `DiffractionKeepsTheFluxButTheWingCarriesPastTheFrameAndSoftensTheLimb`). On a twin's 800 by 600 frame the fold starts beyond
1,024 px.

**The twins' truths, re-rendered** at the geometry their headers record (`planetary render-truth`, scaled to the old truth's disk inside 0.8
radii). Inside 0.9 radii the new truth is the old one to 0.07 % RMS. Outside, the old truth held 71 % of the new one's light from 1.0 to
1.1 radii, 43 % to 1.2, 16 % from 1.3 to 1.4, and none past 1.8. The derived sharpening (`ModelFeathered`, the default) of each twin's
pipeline master, against the new truths:

| Twin | Bands 1 to 4 error, old model | New model | Limb profile error, old model | New model |
|---|---|---|---|---|
| Calibrated | 0.674 | 0.647 | 0.0058 | 0.0053 |
| No still layer | 0.309 | 0.280 | 0.0032 | 0.0022 |
| Warped | 0.827 | 0.801 | 0.0070 | 0.0069 |

Against the old truths the old model's numbers were 0.658, 0.293 and 0.813, with limb profile errors of 0.0061, 0.0033 and 0.0079: the
figures the earlier sections quote. #1171's choice of fix, re-run against the new truths (the new model throughout), holds and widens. Limb profile error on the calibrated, no-still-layer and warped twins:

| Fix outside the limb | Old truths | New truths |
|---|---|---|
| `ModelFeathered` (the default) | 0.0065, 0.0039, 0.0084 | 0.0053, 0.0022, 0.0069 |
| The limb as its own channel | 0.0106, 0.0045, 0.0118 | 0.0083, 0.0024, 0.0094 |
| Bounded by the stack | 0.0113, 0.0048, 0.0135 | 0.0089, 0.0030, 0.0109 |
| Plain | 0.0127, 0.0051, 0.0152 | 0.0104, 0.0029, 0.0127 |
| The stack as it is | 0.0291, 0.0089, 0.0304 | 0.0268, 0.0068, 0.0281 |

**On 2022-09-03 Red** the glow the model expects from 1 to 1.5 radii rose from 38.7 to 53.1 (from 24.3 to 28.7 to 1.1 radii). The Best stack
and the live view, sharpened again, draw 53.3; the old Best stack now reads 14.3 short, every one of its 8,902 glow pixels more than 3 noise
below. Band 1's detail moved from 0.0141 to 0.0138, the gains derived through the corrected model.

Two findings are left open.

#### The limb fit's two branches under a broad wing

With the wing in full, T1 fails one case of three: the synthetic Jupiter through 6 px of Moffat seeing at beta 2 reads the radius +1.33 %
large, past the pre-registered 0.5 %. The fit's halo (its second Gaussian, held at half the light, its bound) takes one of two branches:
5 to 8 px wide, where the radius reads +0.31 to +0.56 % over seeings of 5 to 7 px; or 70 to 93 px wide, where it read +0.40 % (3 px, beta
3), +0.64 % (4 px, beta 2) and +1.33 % (6 px, beta 2, with k 1.05). OPAL's own map at the same geometry stays inside the rule at every
seeing tried (-0.41 to +0.44 %). So the radius carries no fixed bias: it trades against the limb darkening, the core and the halo along a
shallow valley, and a broad wing can tip it onto the far branch. That case is skipped with its issue named, not loosened, and R1's
conclusion against WinJUPOS (the fit's own error a tenth of the residual) is re-opened with it: #1221.

##### The annulus from half the radius: measured, not adopted

**Measured** (2026-10-05), five rules written first; it failed two of them and stays out.

**The valley is the limb darkening's.** On T1's synthetic Jupiter at the issue's nine seeings, the radius follows Minnaert's k at about 15 %
of the radius per unit of k, and from 0.8 radii the annulus sees too little of the darkening to pin k: the halo's freedom lets it wander,
and the far branch is the k = 1.05 end. Neither the wing's kernel (an exact one changed nothing), its shape (Moffat wings of beta 1.25 to 3)
nor its width (a cap swung rows to -1.3 %) is the cause. With k held at the render's 0.95 every row read within 0.13 %, at 0.90 or 1.00
within 0.8 %.

**From half the radius every T1 row passes**: the nine within 0.30 % (k 0.94 to 0.98), the skipped (6 px, beta 2) case +0.23 %, with no
prior. Saturn keeps 0.8 (its rings cross the globe inside it, and its rows read +0.28 to +0.48 % from 0.5 against +0.09 to +0.41 % from 0.8). Two rules
failed:

- **Every other test still passes (rule 2).** Three de-rotation tests failed. Their map carries meridian stripes (`SpottedMap`, amplitude 0.25
  with the square of latitude's cosine), detail the zonal albedo cannot follow. From 0.5 the fit read its axis 3 to 8 degrees off and its
  radius 3.2 to 3.3 % small on all three frames tried. From 0.8 it was right on two of the three; on the third it read 3 % large, its axis
  134 degrees off, and the tests pass only on the frame they pick.
- **WinJUPOS's outlines get no further away (rule 3).**

  | Session | Centre from the outline, 0.8 to 0.5 | \|dR\|, 0.8 to 0.5 |
  |---|---|---|
  | 2022-09-03, nine stacks | 0.73 to 0.75 px | 0.48 to 0.41 % |
  | 2022-09-29, seven stacks | 0.54 to 1.59 px | 0.74 to 1.28 % |

  On 2022-09-29 the lit side turned over on every stack, at a phase of about half a degree.

**The far branch is on real captures too.** From 0.8 the five 2022-09-29 crops, two minutes of one night, split across both branches: a core of
4.0 and 4.4 px on two, 6.7 to 6.9 px on the other three, and radii from 182.9 to 184.1 px. From 0.5 all five agree (7.6 to 8.2 px, 184.7 to
184.9 px). Reading the interior settles the branch, but by detail the model does not hold, and the hand-set outlines cannot say which branch
is right. The cost rule passed (the sixteen fits against WinJUPOS took 1.41 times as long); the twins' rule was not reached. Still to try: a k pinned by something other than the disk's own
albedo.

##### OPAL's k per filter, held: measured, an option

**Measured** (2026-10-11), five rules written first on #1221. Rules 3 and 5 failed, so the held k is an option:
- `PlanetaryLimbDarkening.Opal`, `--limb-k opal` on `planetary sharpen` and `planetary limb`;
- underneath, `LimbFitOptions.LimbDarkening` and `PlanetaryLimbFit.OptionsFor(aspect, wavelengths)`.

The fit stays fitted by default: the owner kept the held k an option (2026-10-11), and #1221 closes on it. A k per colour channel, and the
rules this arm left unrun, are #1478.

**The arm.**
- **The values:** Jupiter's Minnaert k is held at the value OPAL flattened its maps with for the plane's wavelength (`PlanetaryLimbFit.OpalMinnaertK`). OPAL's 2022 and 2024 readmes give the same table: F395N 0.85, F467M 0.95, F502N 0.95, F631N 0.999, F658N 0.999. It is linear in wavelength between them and held flat past the ends.
- **Which wavelength:** a filter word reads blue 0.94, green 0.96, luminance 0.97, red 0.999. A colour image's luminance holds the mean of its channels' k.
- **Held, not removed:** the solver keeps every parameter it is given, and a zero Jacobian column fails its Cholesky. So k is held by one stiff residual, which leaves it within 1e-4 of the held value.
- **Where k stays free:** Saturn, whose readmes change from year to year.

**Rule 1, T1's nine rows, holds.** All nine pass with k held at 0.97, where the render's is 0.95:
- radius +0.05 to +0.32 %;
- centre within 0.07 px.

With k fitted, three rows fail: 4 px at beta 2 (+0.64 %), 6 px at beta 2 (+1.33 %) and 7 px at beta 2 (+0.56 %). A test now pins those three with the held k, and T1's own (6 px, beta 2) row stays skipped by its rule.

**Rule 3, WinJUPOS's outlines, fails, on the centre:**

| Session | Centre from the outline, fitted to held | \|dR\|, fitted to held |
|---|---|---|
| 2022-09-03, nine stacks | 0.729 to 0.756 px | 0.476 to 0.357 % |
| 2022-09-29, seven stacks | 0.539 to 0.574 px | 0.737 to 0.417 % |

The radius comes nearer the hand-set outlines in both sessions, by a quarter and by nearly half. The centre goes 0.03 px further in both.

**Rule 4, one branch on a real night, holds.** The five 2022-09-29 crops' radii:
- fitted: 182.91 to 184.09 px, k 0.96 to 1.03;
- held: 183.00 to 183.27 px.

The core still takes two widths (4.3 to 4.5 px on two crops, 8.6 px on the rest), but the radius no longer follows it.

**Rule 5, the twins at the default sharpening, fails on one channel:**

| Twin | Bands 1 to 4 error | Limb profile error within 6 px inside |
|---|---|---|
| calibrated (650 nm) | -5.8 % | -11.8 % |
| nostill | -10.9 % | -26.3 % |
| warped | -9.2 % | -17.0 % |
| uc-g4, red / green / blue | -7.7 / -0.5 / **+6.7 %** | -25.8 / -21.7 / -10.4 % |

- **Why blue fails:** the colour master's one limb fit holds the mean of its channels' k (0.96), against blue's 0.94, and every channel's model is drawn from that one fit.
- **The next arm (#1478):** a k per channel, each channel's sharp model drawn with its own. Rule 2 (every other test with the held k
  the default) was never run, since rules 3 and 5 had decided; it runs with that arm, as do rule 3 and rule 5 again.
- **Rule 2** (every other test passes with the held k on) was not run: rules 3 and 5 had already decided the outcome.

##### A k per colour channel (#1478): measured, an option

**Measured** (2026-10-11), #1221's rules 2, 3 and 5 set again on #1478 before it ran. The arm is `--fit-channels per-channel --fit-k opal`
(on `planetary sharpen`, `stack` and `limb`, spelled `--channel-limb` and `--limb-k` until #1479): each colour channel's limb fit holds
OPAL's k at its own wavelength (red 0.999, green 0.96, blue 0.94), and its sharp model and gains are drawn from its own fit
(`PlanetaryLimbFit.FitEachChannel`, the one routine the sharpening and `planetary limb` fit a colour image's channels by; a channel whose fit
finds no light on the disk keeps the shared fit). A mono image is one channel, so on mono stacks the arm is the held k above. All three
rules fail, so it stays an option:

| rule | free | the arm | |
|---|---|---|---|
| 3: WinJUPOS, 2022-09-03 (nine images) | centre 0.729 px, \|dR\| 0.476 % | 0.756 px, 0.357 % | fails on the centre |
| 3: WinJUPOS, 2022-09-29 (seven) | 0.539 px, 0.737 % | 0.575 px, 0.329 % | fails on the centre |
| 5: uc-g4, bands 1 to 4 error r / g / b | 1.544 / 1.275 / 1.408 | 1.438 / 1.258 / **1.511** | fails on blue (+7.3 %) |
| 5: the three mono twins | | -5.8, -10.9, -9.2 % | hold |
| 2: the unit suite with the arm the default | | 9 of 9,079 tests fail, all in the live view and Derive | fails |

- **The radius comes much nearer the hand-set outlines and the centre moves 0.03 px further, as with one k for the image.** Fitting
  each channel did not change what holding k does to the centre.
- **Blue fails because the twin's blue is not OPAL's 460 nm.** uc-g4's blue was made from the F395N map with its k of 0.85, where OPAL's
  table reads 0.94 at 460 nm, so the arm holds blue at a k 0.09 from its truth. Red and green, whose maps are their own filters', improve
  (-6.9 % and -1.3 %), and every channel's limb profile improves 0 to 33 %. A twin whose blue is made at 460 nm would read the arm fairly.
- **The live view has no per-channel limb.** Under the arm `PlanetarySharpenResult.Limb` is null, so the live stack and Derive keep none;
  that is rule 2's failures, and the work the arm owes before it could be anyone's default.

#### A twin's frames carry a short wing

`planetary degrade` still computes each frame's PSF on 128 fine samples, ±32 px at the twins' 650 nm and 0.497"/px, so a frame carries the
wing about 0.65 radii past each point while its truth now carries all of it (the old truth's share above is the frames' too). The derived
sharpening's scores barely see it: the limb profile error reads 0.8 to 1.2 radii, where the model replaces the stack, and the gains read the
edge at 0.1 and 0.3 cycles a pixel, far above anything a wing past 32 px carries. A stack's glow as stacked, the per-frame PSFs the oracles
read, and anything judged past 1.2 radii do see it: #1222.

##### The far wing as an option, measured and not the default

**Measured** (2026-10-05); two rules written first, both failed, so the wing is `DegradeOptions.FarWing` (`planetary degrade --far-wing`),
off by default, and every twin is made as before. #1222 stays open.

**The wing is the pupil's edge, the same in every frame.** On five Kolmogorov screens at the twins' seeing (254 mm Newtonian, 650 nm,
0.497"/px), a frame's 128-sample PSF holds 0.22 % of its light past 32 px and the same phase on a 512-sample grid 1.37 %. The static wing
laid OUTSIDE the 128 square alone (`PlanetaryDegrade.FarWingSpectrum`: the perfect pupil on a grid twice the fine one, cut at its half),
the frame's PSF scaled by one less its share, holds 1.365 % there, every ring past 48 px within 10 %. The full static difference would
also carry the pupil's coarser 128-sample rasterisation into the core: 17 % low under seeing. Inside the square neither grid is the truth
(a finer grid's bilinear phase drops the screen's finest scales, which R2's calibrated scatter stands for), so the square stays as made.
The wing moves with the frame's tilt in both frame paths (the layered and the one-PSF frames agree to 1 ADU), the level gain reads
through it, and a `.psf` file (`TWPSF02`) records the pupil when the frames carry it, so `MultiFrameBound` adds it to each frame's
transfer and to the diffraction it divides by. Through it a twin's frames are their true transfer times the truth at a scale of 1.007,
band 4's residual over noise 1.81 against 5.97 without the wing.

**But the twins' scatter was calibrated to stand in for that light.** The calibrated twin, one seed, real capture over twin:

| Halo ring | Without the wing (scatter 5 %) | With it, scatter 5 % | With it, scatter 3.25 % (fitted) |
|---|---|---|---|
| 1.15 to 1.3 radii | 1.061 | 1.195 | 1.124 |
| 1.3 to 1.6 radii | 0.951 | 1.368 | 1.191 |
| 1.6 to 2.0 radii | 0.540 | 1.021 | 0.863 |
| 2.0 to 2.5 radii | 0.604 | 1.353 | 1.125 |

- **As written, it failed both of its rules.** The inner rings moved past 10 %. Twelve other statistics moved past 5 %, ten of them
  toward the real capture: shift RMS 1.650 to 1.391, the aligner's error 1.293 to 1.096, frame-to-frame flux 1.669 to 1.210, every sky
  noise band. The 8-bit sky's rounding and the aligner both see the halo's level, which the rule had wrongly expected the wing to leave.
- **The scatter refitted** (an amendment written after that result): the rings, linear in the scatter, ask 0.020, 0.019, 0.048 and 0.021.
  The 1.6 to 2.0 ring asks twice the others (its real level holds more than any scatter at a 5" core gives; the moons add a sixth of the
  gap, 0.044 to 0.050 between the 2026-10-01 twins made without and with them). The fraction that minimises the worst ring, 3.25 %, reads it at 1.191, past the 15 % the
  amendment asked, and moves the limb's fitted blur away from the real (0.928 to 0.848).
- **What is left**: the scatter's shape, its core refitted with its fraction (at 2 % the linear fit predicts three rings within 1 % and
  the fourth at 0.72), against the real capture's halo profile at a finer step than four rings. The wing costs nothing: the twin took
  774 s against 1,022 s, on a box another session's bake was loading.

##### The scatter refitted beside the wing: measured, the wing still an option

**Measured** (2026-10-11), three rules written first on #1222. Rules 1 and 2 failed, so the wing stays an option. It is also on the search
now, `planetary twin --far-wing`.

- **The arm:** A1's arm C (`planetary-stacking.md`, A1) run again with the wing in every frame.
  - The search: 2022-09-03 Red, plain correlation, 60 twins of the first 1,000 frames from the hand values, confirmed at 3,000.
  - Arm C fits the scatter's share and core together, so this is the refit the last item asked for, made by the search.
- **The baseline:** arm C's knobs confirmed on the same build without the wing, mismatch 0.00669.
- **Disclosure:** both were measured on the build before "a twin's statistic it cannot measure costs it" (#1413). Every fitted statistic was
  measured in both runs, so that change does not touch them.

**What the search found with the wing:** r0 9.27 cm, wind 38.6 m/s, the still layer 2.78 cm, and a scatter of 3.53 % with a 3.7" core, where
arm C's was 2.59 % at 16.7". Confirmed at 3,000 frames:

| Halo annulus, twin over real | Baseline (no wing) | With the wing |
|---|---|---|
| 1.15 to 1.3 radii | 1.062 | 1.046 |
| 1.3 to 1.6 radii | 1.113 | 1.083 |
| 1.6 to 2.0 radii | 0.821 | 0.770 |
| 2.0 to 2.5 radii | 1.079 | 0.977 |

- **Rule 1 (every annulus within 10 %) fails** on the 1.6 to 2.0 ring, which falls further. The other three come within 10 %.
- **Rule 2 (the mismatch no larger) fails:** 0.00938 against 0.00669.
- **Rule 3 (no other fitted statistic newly past 10 %) holds.** Each moves under 5 %.

The wing takes the outer ring's share, and the scatter shrinks to a tight core to carry the inner two. The 1.6 to 2.0 ring is left wanting
more than either term gives, as the linear fit above found: it asks twice the scatter the others do. The light there is not the pupil's
wing or a one-core scatter; the moons add a sixth of the gap. What holds the rest is still to find.

### The telescope's own diffraction, undone (#1366)

**The derived gains restore toward the planet through the pupil, never the planet itself.** Their Wiener target maps the stack's total
transfer (the kernel read off the limb's edge times the pupil's diffraction) onto the pupil's diffraction alone, and the twins' truth is
OPAL through that same diffraction: 1x is what a perfect telescope of the capture's aperture would show, and the owner found it soft. A
23 % obstructed pupil passes 0.61 of the scene at a quarter of its cutoff and 0.36 at half, so undoing it asks 1.6 to 2.8 times more,
where the posts sit (#1251). `PlanetarySharpenTarget.Aperture` (`planetary sharpen --target aperture`) restores toward the planet itself,
band-limited by a taper (`PlanetaryFinishing.ApertureTaper`; set here as a Tukey, flat to half the cutoff and a raised cosine to nothing at
it, and a Hann since #1661, below) through the same noise floor; `--score-against aperture` carries a twin's truth to that target (`PlanetaryFinishing.ApertureTruth`) so every arm is
scored on one scale. The rules were set on #1366 before anything ran.

| Twin, bands 1 to 4 against the aperture truth | telescope 1x | 1.5x | 2x | aperture |
|---|---|---|---|---|
| calibrated (2022-09-03 Red) | **0.766** | 1.294 | 2.129 | 0.778 |
| nostill | 0.737 | 1.020 | 1.752 | **0.451** |
| warped | **0.909** | 1.327 | 2.093 | 0.986 |
| colour Jupiter (r+g+b) | 6.234 | **5.592** | 6.692 | 8.367 |
| Saturn 2022-10-09 (r+g+b) | 4.879 | 5.133 | 6.259 | **4.612** |

- **Not the default at first**: on these twins, all sampled coarser than their optics resolve, it beat every strength only on nostill and
  Saturn. It never rang more than the telescope target at 1.5x (limb profile error 0.004 to 0.037 against 0.018 to 0.052). It is the
  default now where the pixels resolve the telescope (#1632, below).
- **Where it loses, the kernel is the cause**: on the calibrated twin it derived 8.43, 1.24, 1.53, 0.82 where the truth's own gains against
  the same truth are 7.48, 0.68, 1.48, 1.02, band 2 lifted almost twice as far. Dividing more by a kernel that is a model's guess in the
  finest bands (#1120, #1140) amplifies the guess; where the edge's kernel is right (nostill: no still layer, no warp) it pays 39 %.
- **Past 1x the strength knob moves away from even this truth** (1.5x: 30 to 70 % more error on the mono twins): the posts' strength is a
  look.
- **On the real captures it lands nearest the posts**: the globe's gain on what both hold in bands 2 and 3 was 0.83 / 0.92, 0.99 / 1.02 and
  0.86 / 0.90 against the Meade 16 Saturn's, the EdgeHD 678MC Jupiter's and the 12-inch SCT Jupiter's posts (2x: 0.79 / 0.97, 0.84 / 1.08,
  1.13 / 1.17), and it lifts band 1 more than 2x on each. An option for a post-like sharpening with a physical meaning.

The deconvolution's headroom is the kernel: each Red twin's own best gains, applied through the derived window with
`planetary sharpen --gains`, leave 22 to 30 % less error than the derived ones, but they do not carry across twins with different air.
Whether a night's own twin can supply them is #1369 (the AUTO mode's step 0, `planetary-stacking.md`).

**The default where the pixels resolve the telescope (#1632, the owner, 2026-10-17; everywhere since #1668, below).**
`PlanetarySharpenTarget.Auto`, the default, took the aperture where every channel's pupil cutoff lies below 0.5 cycles a pixel, and since
L-NYQ wherever every cutoff is known (resolved once by `PlanetarySharpening.TargetFor`, the target taken in `PlanetarySharpenResult.Target`), so
`planetary stack`, `planetary sharpen` (`--target auto`), the viewer's Full view and the live view's Derive all take it. Gains given or
learned (#817, #1552) took the telescope they were fitted toward until R10 step A (#2112), and take this default now (their limb error
0.0125 to 0.0067 on the 14 held twins, below the default's 0.0080, the band error moving 0.5 %). Two experiments, rules set before each ran
(`training/planetary/r9-rules.md`), found the aperture target the best arm wherever the sampling resolves the optics:

| Finely sampled EdgeHD Jupiter twins | Detail, bands 1 to 4 | Limb, inside + outside | Light past the limb |
|---|---|---|---|
| L-ORDER, 14 held: telescope / deblur after the gains / aperture | 2.891 / 3.360 / **2.812** | 0.081 / 0.080 / **0.033** | 0.0445 (telescope), **0.0108** (aperture) |
| L-TARGET, 40 training: telescope / deblur after the gains / aperture | 2.674 / 2.934 / **2.594** | 0.0805 / 0.0795 / **0.0303** | |

- **The limb is the aperture's on all 40 training twins**, 2 to 4 times truer, rebound at most 0.0024 and no undershoot: the seeing halo
  past the limb goes, and a capture ends at its limb as the posts do (the owner, on the EdgeHD Jupiter: "there's still this blurry ring
  around the planet that is totally absent from post").
- **Detail is no worse on the mean, and not better everywhere**: on the 24 plain twins it ties the telescope target (2.306 against
  2.296) and the deblur after the gains is ahead (2.212); on the 16 warped and blurred ones it is best on every twin (f: 2.948 against
  3.196 and 3.970).
- **Against the posts** (mean C24 over bands 2 to 4, the four captures re-stacked through each camera's matrix): 0.9667 against the
  telescope target's 0.9486 and the deblur after the gains' 0.9634. The rim's colour as each preview shows it, read off the planet's own hue
  pixel by pixel (`ColourReading.RimOffHue`, p90, over pixels at least a tenth of the interior's luminance): 0.0256, 0.0301, 0.0275 and
  0.0277 on the EdgeHD Jupiter, the 12-inch SCT Jupiter, the EdgeHD Saturn and the Meade 16 Saturn, against the telescope target's 0.0344,
  0.0268, 0.0168 and 0.0264 and the posts' 0.0584, 0.0509, 0.0266 and 0.0212. (This bullet first quoted the rim band's MEAN colour at one
  luminance, which counts the near-black falloff's last pixels in full; as shown, red's wider diffraction wing leaves those pure red, so
  the mean read a red rim that is not there, and a rim is read off the hue from here on.)
- **Where the sampling is coarser than the optics** (the colour twins, cutoffs 1.0 to 1.3) it rang (rebound up to 0.035) and lost detail on
  three of four, which is the gate's reason.

**The taper: Hann, not Tukey (#1661, L-TAPER, the owner, 2026-10-18).** The Tukey taper rang by itself, though its comment said it had "no
edge of its own to ring". An edge's response is the running sum of the taper's line spread, its one-dimensional inverse transform (the
projection-slice theorem), and the Tukey's dips a tenth below zero: an edge through it overshoots by 7.9 %. On the three Saturns that was
a rebound past the limb of 0.0068 to 0.0083 of the disk, above the 0.005 the experiments call overdone, and lifted, a dark line round the
globe and the rings with magenta specks in their shadow. L-TAPER, with its rules set before any arm was built (`training/planetary/r9-rules.md`),
compared T (Tukey), H (Hann: a raised cosine from nothing, 0.6 %) and C (the clear aperture's own transfer, whose Airy spread is never
negative: no overshoot), each toward the aperture and each against the telescope target N, scored against the truth carried to its own
taper:

| | T | H | C |
|---|---|---|---|
| Worst rebound past the limb on the real captures (at most 0.005) | 0.0083 | **0.0039** | 0.0005 |
| Posts, mean C24 (N 0.9486; each above N on all four) | 0.9667 | **0.9639** | 0.9583 |
| 14 held twins' detail, bands 1 to 4, own truth (N beside) | 2.81 (2.89) | **2.62** (3.08) | 2.61 (3.18) |
| Their limb error, inside + outside (N beside) | 0.033 (0.081) | **0.028** (0.065) | 0.024 (0.039) |
| Their detail against Tukey's own truth | 2.81 | 2.45 | 2.57 |

- **H and C both hold every verdict; by the rule set for that case the higher on the posts, H, replaces Tukey** (`PlanetaryApertureTaper`,
  `PlanetarySharpenOptions.ApertureTaper`; `planetary sharpen --aperture-taper hann|tukey|clear`, the truth `--score-against aperture`
  reads following it, or `--score-taper` naming another). It gives up nothing even on Tukey's own truth, and 0.0028 of C24 on the posts.
- **Beside the verdicts:** the rim off the hue as shown (p90) is H 0.0228, 0.0296, 0.0197 and 0.0268, at or below T on all four captures.
  Lifted, H keeps a trace of T's line; C keeps no line but a faint glow past the limb, its Airy wing, and a softer Jupiter.
- **Tukey stays where L-TAPER did not look**: the cut of a colour master's Wiener target at its planes' Nyquist (`PlanetaryFinishing.TukeyTaper`,
  #1398).

**The aperture everywhere, its taper ending at the grid's Nyquist (#1668, L-NYQ, the owner, 2026-10-19).** The 0.5 rule sent a master to
the telescope where any channel's cutoff lies past Nyquist, because there the aperture target rang on the colour twins. The reason was the
taper: past Nyquist it never reaches nothing on the grid, so the grid's edge cuts the target off, a step in frequency that rings. Hann now
ends at the lesser of the cutoff and 0.5 (`PlanetaryFinishing.GridNyquist`), which changes nothing below 0.5, and `Auto` takes the aperture
wherever every cutoff is known. L-NYQ (rules set before any arm was built) compared HN (Hann to the lesser), H (Hann to the cutoff) and N
(the telescope target) on the four colour twins (cutoffs 1.0 to 1.3) and the two captures the rule sent to the telescope, the EdgeHD
Saturn (0.39 / 0.45 / 0.52) and the owner's Saturn of 7 October (0.43 / 0.53 / 0.61):

| | HN | N, the telescope target |
|---|---|---|
| Real edges, worst rebound past the limb (at most 0.005) | 0.0013 and 0.0035: holds | |
| Colour twins, detail / limb against HN's truth | 1.288 / 0.0330 | 1.296 / 0.0433 |
| Colour twins, worst rebound: uc-g4, uc-g4s2, sat-p5, sat-p5s2 | 0.0029, 0.0005, 0.0023, **0.0101** | 0.0067, 0, 0.0084, **0.0150** |
| EdgeHD Saturn's post, C24 | 0.9727: holds | 0.9663 |

- **By the rule as set the gate should have stayed**: sat-p5s2's rebound (0.0101) and red undershoot (0.0022) are past the bounds.
- **The owner adopted HN anyway, after the read** (disclosed as an amendment): the telescope target it replaces is outside the same bounds
  on three of the four twins and by more, HN's rebound is lower than N's on every twin but uc-g4s2 (both near nothing), and on the two
  real Saturns, as written and lifted, HN drops the halo past the limb that the telescope target keeps ("the HN on my Saturn 7-Oct looks
  quite good"). The plain Hann on the same twins rebounds up to 0.0206: the Nyquist end is what makes the coarse captures safe.

### The noise read off the halves (#1373)

**A demosaiced plane's noise is not white, and reading it as it is did not bring the derived gains nearer the twin's own.** #1369 found
the derived gains on the colour Jupiter twin left more error than none (8.18 and 8.62 against the stack's 7.21 and 7.22), lifting bands 1
and 2 past the truth where the twin's own best gains hold them under it. The Wiener target the gains are fitted to takes the noise as one
white level read past 0.4 cycles a pixel (`PlanetaryInverse.WhiteNoise`), and a demosaic interpolates the sensor's noise.
`PlanetarySharpenOptions.NoiseHalves` (`--noise halves --halves A B`) reads it ring by ring instead, from half the difference of the
master's two halves (`PlanetaryWaveletGains.HalvesNoise`, #1313's). The rules were set on #1373 before anything ran; every twin was
restacked with its halves at the sharpened pipeline's own keep, a half.

| Twin, bands 1 to 4 (r+g+b on colour) | the stack | white noise | the halves' noise | the twin's own gains |
|---|---|---|---|---|
| colour Jupiter, seed 1 | 7.242 | 5.987 | 5.741 | 3.762 |
| colour Jupiter, seed 2 | 7.265 | 5.876 | 5.639 | 3.767 |
| calibrated (2022-09-03 Red) | 1.483 | **0.654** | 0.687 | |
| nostill | 0.535 | **0.287** | 0.346 | |
| warped | 1.652 | **0.790** | 0.829 | |

- **Not the default**: on the colour seeds it closed 11.1 and 11.2 % of the gap to the twin's own gains where the rule asked for half, and it cost the
  mono twins 5.0, 20.6 and 4.9 % where the rule allowed 5.
- **At the pipeline's own keep the derived gains do help the colour twin**, 5.99 and 5.88 against the stack's 7.24 and 7.27. #1369's
  "worse than none" was read on masters stacked at a tenth of the frames (`--no-sharpen`'s default keep), whose noise is larger.
- **The gap is the gains' shape, not the noise.** The twin's own gains take the colour finest band to about nothing (-0.09, -0.15, -0.47 on
  red, green and blue) and lift band 3 (4.3, 2.7, 3.7), where the derived keep band 1 as stacked (#1187) and lift band 2 far further (5.8
  on red against 2.5). The noise term moves the gains a little; it does not move them toward that shape.
- **A mono stack's noise is not white either, by the gains it gave**: the halves raised band 1's gain on every mono twin (4.65 to 5.11, 1.66
  to 1.95, 9.30 to 9.99), so they read less noise there than the white level, and every twin was the worse for it. **The cause, measured
  on #1398: the white level reads scene.** The mono twins are sampled coarser than their optics resolve (cutoff 0.94 cycles a pixel), so
  past 0.4 the stack holds planet as well as noise: by the same estimator, the stack's white level is 7.7, 22.5 and 5.2 times half its
  halves' difference, which holds the noise alone (`PlanetarySharpenResult.WhiteLevels`, printed by `planetary sharpen` given `--halves`).
  The white level overstates the noise that much, and the extra regularisation is what scored better. The colour twins, sampled finer
  than their optics (cutoffs 0.23 to 0.30), read 1.5 to 2.0 times: there it is the demosaic's residue of the scene, which both halves share.
- A unit fixture agrees (`WhereTheNoiseIsWhiteTheHalvesNoiseSharpensAsTheWhiteLevelDoes` pins the white case): noise smoothed by 0.8 px, as
  a demosaic smooths it, gave 1.069 with the halves against 1.063 with the white level.

- **On the four real colour captures it barely moved against their posts** (the globe's gain on what both hold, bands 1, 2 and 3, the
  white level's then the halves'): the EdgeHD Saturn 0.52, 1.17, 1.00 and 0.55, 1.24, 1.01; the Meade 16 Saturn 0.33, 0.50, 0.67 both;
  the EdgeHD 678MC Jupiter 0.13, 0.36, 0.54 and 0.14, 0.37, 0.54; the 12-inch SCT Jupiter 0.16, 0.62, 0.69 and 0.15, 0.60, 0.68. The
  2026-10-07 Saturn was not run: its colour master is composed from three mono masters, so it has no pair of halves on one grid, and
  its planes are mono, which the mono twins answer.

The shape is #1376: a colour twin's own true kernel (a degrade with `--psf-truth`) separates its two possible causes, since the
derivation through it either reaches the twin's own gains (the edge's kernel is the cause) or does not (the gain fit is), and its arm lets
the held finest band fall below 1, never rise above it.

### The Wiener's transfer floor, measured (#1398)

`PlanetaryWaveletGains.Wiener` sets the target to nothing wherever the transfer it divides by is under `MinTransfer` (0.02): the edge's
kernel, times the pupil's diffraction for the aperture target. The Wiener itself has no singularity there (its factor falls as the
transfer squared), so the floor steps only where the Wiener is still large as the transfer crosses it. Read on #1373's mono twins with a
probe that was not kept: on the calibrated and no-still twins it crosses only past 0.83 cycles a pixel, with the aperture target, where
the Wiener factor is already nothing; on the warped twin it crosses at 0.36, inside band 1, and cuts the target at its peak (0.93 of it
through the pupil, the peak itself toward the aperture). The fit smooths the step (the warped twin's band 1 lands at 0.959 of the truth's
transfer).

**A floor that does not step is an option, not the default (#1406).** `PlanetaryWienerFloor.Tikhonov` (`planetary sharpen
--wiener-floor tikhonov`) divides by H / (H^2 + e^2), e = 0.02, in place of 1 / H: within 1 % of it from H = 0.2, half of it at H = e,
nothing cut. Its rules were set on #1406 before it ran, read by one build on #1373's mono twins (the pupil target, white noise) and four
real colour captures against their posts:

| Bands 1 to 4 error against the truth | step (default) | Tikhonov | the twin's own gains |
|---|---|---|---|
| warped | 0.790 | 0.778 | 0.637 |
| calibrated | 0.654 | 0.648 | 0.477 |
| no still layer | 0.287 | 0.286 | 0.202 |

- **Rule 1 fails:** on the warped twin it closes 7.8 % of the gap to the twin's own gains, where a tenth was asked.
- **Rule 2 holds:** the other twins move 0.9 and 0.3 %, both toward their own gains.
- **Rule 3 fails on one capture:** the globe's band 1 and band 2 correlations with the post move by +0.008 / +0.017 (EdgeHD Saturn),
  **-0.034** / -0.008 (Meade 16 Saturn), -0.002 / -0.001 (678MC Jupiter) and -0.002 / 0.000 (12-inch SCT Jupiter), and a fall of 0.01
  was the bar.
- **Reported, no rule: toward the aperture it helps every twin, the warped one most** (0.955 to 0.917 against its own gains' 0.801, a
  quarter of the gap; calibrated 0.763 to 0.752, no still layer 0.436 to 0.434), as the step there cut the target's peak itself. The
  aperture target is an option too (#1366); whether the floor should follow it there was not ruled on.

### A colour master's finest band, bounded, and its target cut (#1376)

**The gap between the derived gains and the colour twin's own is the kernel, and nothing reshaped around it closes half of it.** Four
arms and a diagnostic, their rules set on #1376 before each ran, on #1373's colour twin masters (keep a half, with halves) against their
truth, and on four real colour captures against their posts:

| Bands 1 to 4, r+g+b | held (default) | bounded | held + target cut | bounded + target cut | the twin's own gains |
|---|---|---|---|---|---|
| seed 1 | 5.987 | 5.711 | 5.756 | **5.474** | 3.762 |
| seed 2 | 5.876 | 5.598 | 5.649 | **5.359** | 3.767 |

- **Diagnostic A, the true kernel** (`planetary sharpen --kernel truth`): each channel's kernel measured against the twin's truth
  (`PlanetaryInverse.Measure`, the stack registered as `--truth` registers it), everything else as shipped. Through it the derivation
  closes 82 and 80 % of the gap, its gains moving toward the twin's own. A demosaiced plane's true kernel is about nothing by 0.2 cycles a
  pixel; the limb's edge reads noise there.
- **Arm B, bounded** (`PlanetaryColourFinestBand.Bounded`, `--colour-finest bounded`): the finest band fitted jointly with the others but
  held within [0, 1] (`PlanetaryWaveletGains.FitFinestWithin`, which clamps the free fit's finest gain and fits the rest around it, exact
  for this convex fit). It closes 12.4 and 13.2 % of the gap and beats held by 4.6 % on both seeds. Its lattice is at most held's
  everywhere, and its band-1 detail against the posts at least held's.
- **Arm C, the kernel cut at the colour planes' Nyquist** (0.25 cycles a pixel, #1366's taper): worse on every choice (6.50 and 6.34
  held), since a smaller kernel raises the Wiener target's 1/H. Removed.
- **Arm C', the Wiener target cut there instead** (`PlanetarySharpenOptions.ColourTargetCutFor`, `--colour-target cut`; a split-CFA master's only, since 0.25 is the Nyquist of the planes the split stack integrates, G1 and G2 apart, and not of a full-grid colour path such as the Bayer drizzle, #1398): 3 to 4 % better on
  every choice of the finest band, but held + cut closes only 10.4 and 10.8 %, and on the EdgeHD Saturn its lattice is a hair above held's
  on every channel (red along x 2.48e-3 against 2.44e-3, read without the ramp below).
- **Bounded + cut is the strongest pair**: 23.1 and 24.5 % of the gap, and the highest band-1 detail against the post on three captures
  of four (the EdgeHD Saturn 0.571 against held's 0.532, the Meade 16 Saturn 0.727 against 0.670, the EdgeHD Jupiter 0.547 against
  0.468; the 12-inch SCT Jupiter 0.494 against 0.488 and bounded alone's 0.496). Its lattice falls below held's on every capture but the
  EdgeHD Saturn's red, a hair above: on the 12-inch SCT Jupiter red along x reads 3.8e-8 against held's 3.7e-4, where the first reading,
  before the ramp was taken out, had put it ABOVE held (0.00021 against 0.00016).

**The lattice re-read without the ramp (#1398).** The first readings took each axis's alternating part per 2 by 2 block, which also
reads half the disk's mean brightness gradient, a term common to every arm that can hide or invert a difference between them; the x and y
parts are now a second difference, blind to a ramp. Every other number of the sharpening runs came back to the digit (the judge's reading
of a master's colour as shown did not on two captures, from a last-bit change elsewhere: #1407). On the colour twins the lattice is 1e-9
to 2e-5 a channel (bounded about 1e-7 against held's 5e-6), where the first reading put 0.9 to 2e-4 on every arm alike: that was the ramp.
On the real captures the lattice is real (held 3.3e-4 to 3.5e-3) and every conclusion above holds, but the one the 12-inch SCT Jupiter's
first reading had reversed.

**Not adopted**: neither arm meets the half-the-gap rule, so held stays the default and bounded and the cut target are options; the
owner closed #1376 on that (2026-10-11). **The 2-pixel lattice** (`PlanetaryMetrics.Lattice`, along x, along y and diagonal per channel, printed by
`planetary sharpen` for a colour master in significant digits) reads x and y through a second difference and the diagonal on 2 by 2
blocks: a per-pixel projection was biased by an odd row count. Closing the rest of the gap needs a kernel the capture itself can give past
0.2 cycles a pixel, which the limb's edge cannot (R8 follow-up 3).

### The batch stack on every core

The owner saw the viewer's Best stack hold one core, and it did: 1.00 core over a 3,000-frame stack of the calibrated twin (233 s,
Release, this 16-thread desktop, 2026-10-02). A sampled trace (`dotnet-trace`, `dotnet-sampled-thread-time`, 263 s traced) split it:

| Step | Time | Share |
|---|---|---|
| The fold of the kept half through the mesh, clamped Lanczos-3 (`AccumulateByMeshWeightedInto`) | 151 s | 57 % |
| Each frame's sharpness map (`FrameSharpnessMap.Build`, a 7 by 7 box re-summed at every pixel) | 45 s | 17 % |
| The stacked reference of the best 1,000 (`AccumulateTranslatedLanczos`) | 46 s | 18 % |
| Grading all 3,000 | 9 s | 4 % |
| The alignment points and the global shift (FFT) | about 10 s | 4 % |

Two changes, each giving the master bit for bit (both masters compared byte for byte against the one-core run's):

- **A fold runs in bands of output rows** (`ParallelFor.RunBands`). Each output pixel gathers from the frame into its own cell, so its
  sum sees the frames in the order it always did. The sharpness map's passes run the same way, its mean's sum still one ordered walk.
- **What is each frame's own runs a batch of frames side by side** (`PlanetaryFrameBatches`): the grade; the shift, the mesh and the
  sharpness map on an aligner and matcher twin a slot (`GlobalAligner.Twin`, `AlignmentPointMatcher.Twin`, the reference spectra shared
  and the scratch their own). The batch is then folded in the order given. A batch is a frame a core, fewer where its frames would pass
  256 MB. A de-rotated stack and a pooled one keep their walk (the de-rotator turns its reference along a run in capture order).

| | Wall | Mean cores |
|---|---|---|
| One core | 233 s | 1.00 |
| The folds in bands | 72 s | 6.1 |
| And the frames in batches | 54.6 s | 8.3 (11 once running) |

The live stack folds through the same kernels, so `planetary live` was run again (the code of this change, Release):

| Recipe | Red: folded a second (of 216), before | after | Twin: folded a second (of 250), before | after |
|---|---|---|---|---|
| today's live default (gradient, plain) | 50.2 | 69.7 | 67.6 | 118.6 |
| and Lanczos-3 | 21.5 | 49.0 | 24.1 | 73.7 |

- **The replay was starved less**, not more: 191 a second delivered of 216 on Red (187 before), 201 of 250 on the twin (179).
- **Lanczos-3 still misses rule 3 on the twin** (73.7 against two thirds of 118.6), and a live default cannot ride on this machine's 16
  threads when a 4-core host folds a quarter as fast. #1174 (fold only the frames that grade best) stays the live stack's answer.

### The pipeline on real captures

The last of #1159's pre-registered checks ("How it is judged", above): the pipeline's limb undershoot at most 0.02 of the disk on each of
four real captures, legacy's beside it, and the masters side by side to the owner's eye with AutoStakkert's own result where the corpus
holds one.

**How it was run** (2026-10-03, Release, this PR's code). `tianwen planetary stack` stacked each capture twice, at its defaults and with
`--legacy`, with the telescope R1 found for it: the 254 mm Newtonian, and for 2021-12-16 the Maksutov. `planetary stack` now prints the
master's truth-free readings (`PlanetaryMasterScore.Undershoot`) whenever no truth is given.

| Capture | Frames | Pipeline: undershoot, rebound | Legacy: undershoot, rebound | Time, pipeline / legacy |
|---|---|---|---|---|
| 2022-09-03 Red (the timestamped conversion) | 12,990 | 0.0000, 0.0100 | 0.2027, 0.1410 | 310 / 90 s |
| 2024-12-15 Uranus-C, 12:36:43 (colour) | 30,000 | 0, 0, 0; up to 0.0049 | 0.066, 0.062, 0.126; up to 0.052 | 107 / 31 s |
| 2022-10-09 Jupiter, 10:42 (colour, a 200 px PIPP crop) | 15,011 | 0, 0, 0; up to 0.0010 | 0.103, 0.094, 0.067; up to 0.093 | 80 / 34 s |
| 2021-12-16 Saturn, 11:24 (colour) | 11,932 | declined (below) | | 21 / 7 s |

- **The rule holds on every Jupiter capture**: the pipeline's undershoot is 0 where legacy digs 0.07 to 0.20 of the disk below the sky.
- **By eye** (the owner's call; this is what the sheet showed):
  - On Red the pipeline matches AutoStakkert's sharpened 8 % stack (Drizzle 1.5) for detail, and legacy's deep dark ring is gone.
  - On 2022-10-09 the pipeline shows the festoons, the Red Spot and the belts' edges, which neither legacy nor AutoStakkert's P14 shows.
  - Two things remain. A dark trough at the limb (#1171). On the colour captures, a 2-pixel lattice over the disk (#1187, below).
- **Red's PIPP copy carries no frame times** (SharpCap's header date is year 1). Its pipeline master therefore falls back to the preset,
  and the output says so. The timestamped conversion is the capture R1 to R8 measured; the PIPP copy is the one AutoStakkert stacked.

**Found and fixed on the way** (each set down after its symptom, so labelled post hoc):

- **Saturn: the limb fit swallows the rings.**
  - On 2021-12-16 it fitted the globe at 28.1 px with a 9 px blur. The ephemeris and the plate scale give about 18.6 px.
  - The limb's edge then read a transfer that ROSE with frequency (0.231 at 0.1 cycles a pixel, 0.445 at 0.3), and the gains
    oscillated (-3.8, 22.3, -9.8, 7.6).
  - The bound freed a ring ansa as a moon (peak 0.95, 104 px above half), and the master came out green, with square blocks at the
    ansae. Its undershoot read 0.0000: only the eye caught it.
  - **The fix:** `PlanetaryLimbFit.Unmodelled` names a planet whose outline the fit cannot model. Saturn's sharpening then falls back to
    `PlanetaryDefault`, and the output says why. It is never de-rotated (`DerotationFor`), which would turn the rings as if they lay on
    the globe, and no truth-free reading is printed for it.
  - Lifting the gate is #1184: a limb model with the rings.
- **A tight crop has no sky for the metrics.**
  - A 200 px PIPP crop of 2022-10-09's 150 px disk leaves no pixel past the sky's 2.5 radii. The undershoot read NaN there, and the
    normalisation fell back to a sky of 0, where the real sky was 0.06 against a disk peak of 0.44.
  - **The fix:** `PlanetaryMetrics.SkyLevel` now reads the sky past 2.5 radii as before, else the farthest tenth of the pixels past
    the profile's 1.3 radii. A halo can only lift those, so the undershoot errs large, never small.
  - On a fixture cropped to 96 px the crop reads 0.0813 against the whole frame's 0.0808. Every frame that had sky past 2.5 radii reads
    exactly as before.
- **The sharpening's window was padded with zeros.**
  - `PlanetarySharpening` works in a power-of-two window about the planet: 256 px over that 200 px crop. Outside the frame it was zeros.
  - The moon finder's sky was then mostly padding, without noise, so its 20 sigma threshold fell to its 0.01 floor. The frame's own
    border passed as 16 moons a channel and was freed from the bound: coloured blocks along the border, up to 0.5 above the stack.
  - **The fix:** the window mirrors the frame about its edges. `ATightCropsSharpeningLiftsNoSkyAboveTheStackOutsideTheLimb` pins it:
    on a 130 px crop the zero padding freed 501 sky pixels, the most by 0.0054; mirrored, none.
  - Where the window fits the frame nothing moves: the twins' bounded masters read as #1185 left them (calibrated 0.777, limb profile
    error 0.0102), and Red's rebound 0.0100.

**Found, not fixed: the colour captures' lattice (#1187).** A colour stack keeps a small 2-pixel lattice from the demosaic, locked to the
sensor. The derived gains lift it with the finest bands:
- Uranus-C's band 1 gain is 17.75: its Nyquist amplitude is 11 to 19 times the stack's.
- 2022-10-09's band 2 gain is 18.3: there it is about 3 times.

A mono capture has none. Bayer drizzle to the sensor grid (#1091) leaves no demosaic to lift, so #1091's pre-registered judgement on
the colour twin, each master sharpened as the pipeline sharpens, is the measurement to run next. It ran next, and found otherwise
(below).

### A colour master's finest band

**Issue:** #1187. It also re-ran #1091's judgement.

**#1091's judgement, first.** It was run as registered on R5a's colour twin of 12:36:43 (twin 5, `uc-g4`, and its second seed): the
pipeline's master, demosaiced and with `--drizzle 1`, each sharpened as the pipeline sharpens. Summed over bands 1 to 4 and the three
colours, drizzle left 5.79 and 4.58 against the demosaic's 6.31 and 7.05, so the rule's letter held. It was not adopted:

- in both arms, every colour and both seeds, the sharpened band 1 was WORSE than the unsharpened stack's (red 2.26 against 0.94);
- the margin was band 1's alone;
- both sharpened masters show the lattice by eye, so drizzle is not #1187's remedy.

The derived band 1 gains (12 to 20) lift what lies above a colour plane's own Nyquist: a red or blue photosite every second pixel, so
its band 1 (0.25 to 0.5 cycles a pixel) holds little but noise and the CFA's residue. A luminance Nyquist reading misses that lattice,
which is chromatic and cancels in the channels' average: read it per channel.

**The candidates and the rule, set down before they ran** (2026-10-03, `PlanetarySharpenOptions.ColourFinestBand`):
- derived, as before;
- held: band 1 kept as stacked on every colour, the other gains fitted around it (`PlanetaryWaveletGains.Fit`'s `held`);
- held but green: held on red and blue only, since green's quincunx samples a little finer.

The colour default becomes the candidate with the least error summed over bands 1 to 4 and the three colours that beats derived on each
seed, demosaiced and drizzled alike, and shows no lattice by eye on Uranus-C and 2022-10-09. A mono master is untouched by construction.

**Read** (`planetary sharpen --fix bounded --colour-finest all --truth`, the twin's four pipeline masters; the summed error):

| Master | The stack | Derived | **Held** | Held but green |
|---|---|---|---|---|
| demosaiced, seed 1 | 6.53 | 6.31 | **4.37** | 4.67 |
| demosaiced, seed 2 | 6.37 | 7.05 | **4.67** | 5.02 |
| drizzled, seed 1 | 6.59 | 5.79 | **4.49** | 4.29 |
| drizzled, seed 2 | 6.42 | 4.58 | **4.45** | 4.27 |
| all four | | 23.73 | **17.99** | 18.24 |

- **Held is the default.** Both held variants beat derived on every master. Held leaves the least over all four, and the least on the
  demosaic, the pipeline's default, on both seeds. Held but green wins only drizzled.
- **Band 1's error now falls below the stack's** (red 0.85 against 0.94; derived 2.26).
- **By eye**: on Uranus-C, derived and held but green carry the lattice (green is half the luminance) and held does not, with the belts'
  detail kept. On 2022-10-09, read per channel at Nyquist:
  - the stack has 0.0006 along x;
  - derived lifts it three times;
  - held leaves the stack's own 0.0006.

  #1187's done criterion was "within twice its stack's".
- **#1091's judgement, run again with held: the demosaic stays.** Seed 1 now favours the demosaic (4.37 against drizzle's 4.49), so
  drizzle no longer wins on both seeds. The owner kept the demosaic (2026-10-11), and #1091 is closed.
- **The live view** takes the first channel's gains (`PlanetaryBestStack.DeriveGains`), now with band 1 held, so its dials and the
  batch agree on a colour capture as before.

### The trough at the limb

**Issue:** #1171.

The bounded fix leaves a dark trough just outside the limb: the floor holds the sharpening's first negative lobe at the sky, below
the glow the stack has there. Stretched hard (black at the sky, white at 3 % of the disk), it shows on 2022-09-03 Red as a black
crescent along the lower left.

**The candidates and the rule, set down before they ran** (2026-10-03, `PlanetaryLimbFix`):
- **bounded**, as today;
- **held outside**: outside the limb, the stack as it is;
- **model floor**: bounded, and outside the limb at or above the stack times its glow share, the planet's limb model through the
  pupil alone over the same model through the stack's blur (`PlanetaryDering.GlowShare`): the glow the truth keeps there;
- **blended**: bounded at the limb, blended to the stack by 1.1 radii.

All four leave moons free and hold the disk at the sky inside the limb.

The rule: the default becomes the candidate with the least limb profile error summed over the three twins, among those whose band error
summed stays within 2 % of bounded's. Bounded stays if none beats it. The winner is then seen on Red, its trough lessened and no ring
back.

A truth-free reading of the trough is `PlanetaryMetrics.LimbTrough`: the profile's deepest fall below the stack between 1.0 and 1.1
radii. It is used on Red only if it ranks the candidates as the fall below the truth does, with a Spearman of at least 0.8 on each twin.

**Read** (`planetary sharpen --fix outside --truth`, the twins' masters #1185 scored, 2022-09-03 Red's):

| Candidate | Band error, summed | Limb profile error, summed | Trough below the truth (calibrated / without its still layer / warped) | Red: trough below the stack |
|---|---|---|---|---|
| **bounded** | **1.939** | **0.0252** | 0.0000 / 0.0020 / 0.0004 | 0.0715 |
| held outside | 2.089 | 0.0672 | 0 / 0 / 0 | 0.0367 |
| model floor | 1.940 | 0.0254 | 0 / 0.0009 / 0 | 0.0666 |
| blended | 1.955 | 0.0375 | 0 / 0 / 0 | 0.0667 |

- **Bounded stays.** It has the least limb profile error among the candidates within the band error's 2 %. Held outside is 7.7 % over
  that band, and blended's limb profile error is 49 % higher.
- **On the twins bounded has no trough against the truth** (0.0020 of the disk at most). What reads as a trough below the stack is the
  stack's own seeing glow, taken back inward where the truth has none.
- **The truth-free reading fails R3's rule** (Spearman -0.40, 1.00 and 0.80 on the three twins): it cannot tell a trough from the glow a
  sharpening rightly takes back, so it judges nothing on Red.
- **By eye on Red** (`pipeline/trough/red-trough.png` in the scratch): the crescent is one-sided, along the axis where R7a found Red's
  blur elongated (the twins' kernels are round). So it is this capture's limb misfit, not the bounded fix's.
  - Model floor turns it grey.
  - Blended leaves a thin arc.
  - Held outside removes it, at the twins' 7.7 %.
- **Model floor ties bounded on the twins** (band +0.05 %, limb profile +0.8 %) and lightens Red's crescent. Taking it would be a choice
  against the rule, as bounded's own was (#1168).
- **The owner's call (2026-10-03): chase the cause first, bounded meanwhile.**

#### The cause, and the fix

**The cause is the sharpening's side lobes outside the limb, not a misfit.** A reading of the limb sector by sector
(`tianwen planetary limb-sectors`, `PlanetaryMetrics.SectorHalfLevelRadii` and `Harmonic`) set two hypotheses down before it ran:
- an outline off the planet's centre (H1): a first harmonic of at least 0.005 radii, the deepest trough within 45 degrees of the
  sector whose edge lies furthest inside the outline;
- a misshapen one (H2): a second harmonic dominating;
- the calibrated twin under 0.002 radii in both.

Both fell. Red reads a first harmonic of 0.0073 radii at 74 degrees and the deepest trough at 101 degrees, 135 degrees from that
sector, and the calibrated and warped twins read the same: 0.0073 and 0.0072 radii at 64 degrees, the deepest trough at 101. The twins
have a round blur and an exact outline, so the harmonic is the lighting (the lit limb is brighter, so its edge crosses half level
further out), not a misfit. Red's second harmonic, 0.0035 radii (0.17 px), is twice the twins' and far too small to matter.

Set beside the twin's truth at Red's stretch, bounded's limb is a black band and then faint bright arcs, where the truth is a sharp
disk in a faint smooth glow:
- **the black band** is the floor holding the sharpening's negative lobe at the sky;
- **the arcs** are its positive lobes, which the bound lets through up to the stack's seeing glow, far brighter than the truth's;
- **the one-sidedness** follows the lighting, the lobes scaling with the limb's brightness, on the twin as on Red.

An earlier reading here, that the crescent ran along Red's elongated blur from a misfit outline, was wrong: the twins have neither.

**The candidates that followed, each under the same rule, set down before it ran:**

| Candidate | Band error, summed | Limb profile error, summed | By eye |
|---|---|---|---|
| bounded | 1.939 | 0.0252 | the black band and the arcs |
| model glow: the stack times the model's glow share | 1.933 | 0.0189 | rings back out to 1.4 radii: the share divides by a model that falls to nothing, and carries its Airy rings |
| model outside: the planet's model through the pupil | 1.929 | 0.0159 | a clean limb; a square seam at the window's edge at a deep stretch |
| glow swapped: the stack less the model through its blur, plus the model through the pupil | 1.935 | 0.0244 | no seam, but a halo with rings: the stack's glow has wider wings than the kernel's |
| **model feathered: the model out to 1.5 radii, the stack by the window's inscribed circle** | **1.929** | **0.0159** | **a clean limb, no ring, no seam** |

- **Model feathered was the default** (`PlanetaryLimbFix.ModelFeathered`) until #1681 drew the model to the frame's edge
  ("The model to the frame's edge, and the faint sources it keeps", below). It has the least limb profile error within the band error's
  2 %, 37 % under bounded's, and passes the eye check:
  - on the twins it looks like the truth;
  - on Red, the crescent is gone and the moon kept;
  - at a deep sky stretch there is no seam, only the spider's own spikes far out, which the stack carries;
  - on both colour captures the dark ring is gone, the limb clean at 6x (the blue fringe on 2022-10-09 is the dispersion R5a
    measured, in both).
- **The limb profile error stops at 1.2 radii**, which is why model glow and model outside could read best while ringing or seaming
  further out: the eye check out to 1.6 radii and over the whole frame is what caught both.
- **The owner had chosen bounded against the rule (#1168).** This takes it back by the rule and the eye together, for the cause the
  owner asked to be found.

### The model to the frame's edge, and the faint sources it keeps

#1681. The owner saw light left past the lower-left limb of the 12-inch SCT Jupiter (2022-09-10) after the derived sharpening
(2026-10-19). The capture's own glow is lopsided and its sky has a gradient, and the planet fills its 512 px window, so
`ModelFeathered`'s inscribed circle handed back to the stack at 1.35 radii, where that glow is still bright: 0.0060 of the disk in the
worst 45-degree octant at 1.1 to 1.3 of the clear radius. Four arms were run against it, each pre-registered (`i1056/RULES.md`, L-SKY
to L-SKY4) on ten real captures (the five with a post and five of the owner's own never used before, stacked fresh) and the 18 twins:

| Arm | What it draws past the limb | Residue on the SCT | Faint moons | What failed |
|---|---|---|---|---|
| F (`ModelFeathered`) | the model to 1.5 radii, the stack from the window's inscribed circle | 0.0060 | kept, dimmed by the feather | the residue |
| E | the model to the frame's edge, the stack only within 48 px of a window edge the frame runs past | 0.0010 | **erased** (0.0034 and 0.0011 of the peak on two Saturns) | the moons |
| K | E, and every faint source found a channel at a time at 5 sigma laid on it as stacked | 0.0010 | kept | one colour's noise laid in that colour: coloured specks on the 2024-12-15 Jupiter's sky |
| **K2 (`ModelToFrame`)** | **E, and every faint source found ONCE on the luminance at the moon finder's own bar (20 sigma, its floor 1e-4 of the disk) laid in every channel as stacked** | **0.0010** | **kept as stacked** | **nothing** |

- **K2 holds all six of its verdicts:** the residue at most the larger of 0.002 and F's own on every capture (0.0010 on the SCT); every
  pixel inside 0.98 of the stacked master's outline bit-identical to F's, raw; both faint moons kept (0.0078 against F's 0.0035, 0.0043
  against 0.0011); nothing carried on any twin, nor on the 2024-12-15 Jupiter, the noisiest sky; the twins' detail (2.3246) and limb
  (0.0293) unchanged. It carried exactly the two faint moons and nothing else on the ten captures.
- **Why the luminance, once:** a moon is in every colour. The two moons stand about 40 and 49 sigma in the luminance, every other compact
  peak past the planet on the ten at most 6.2, so the moon finder's own bar parts them. Its floor of 0.01 of the disk, which a noiseless
  sky needs, is what hid them; 1e-4 still guards that sky.
- **The posts' C24 does not move** but on the Meade Saturn (0.9567 against 0.9590): the judge places the post off the whole frame, and
  the sky moved it with no preview pixel more than 2 of 255 apart (L-SKY's read).
- **What it left, taken out since (#1692, below):** two faint vertical bands at a window edge the frame runs past, where the model handed
  back to the stack, and the stack's sky beyond the window.
- **The live view draws as the batch does:** `PlanetaryLiveLimb` keeps the batch's fix and finds the faint sources on each master it
  draws (`TheLiveDialsAreDrawnOutsideTheLimbAsTheBatchDrawsIt`: equal outside the limb). `--limb-fix modelfeathered` is the one before.
- **L-SKY's two earlier measures were the yardstick's faults, recorded so they are not used again:** an outline found by a brightness
  threshold read Saturn's ring light as residue, and a digest of planes normalised by the sky moved when only the sky did; the limb fit's
  clear radius and the raw planes on the stacked master's outline replace them.

#### The model's sky past the window, with no hand-back (#1692)

**Issue:** #1692. The full chain's re-judge of 2026-10-20 (L-CHAIN) showed the 12-inch SCT Jupiter's stacked glow as two vertical bands at
1.15 to 1.5 radii, up to 0.0023 of the peak, apart from the limb by the model's clean sky. The sharpening window is the next power of two
over twice the radius and its margin (`PlanetaryLimbWindow.Of`); this frame is 632 px wide, its window 512, so the frame ran past it at
left and right, where ModelToFrame handed back to the stack over 4 to 52 px and left the stack beyond. **Six of the ten real captures have a
frame that runs past its window** (the owner's Saturn, the 12-inch SCT Jupiter, the EdgeHD Saturn, the 2021-08-14, 2024-12-15 and
2025-01-02 Jupiters). Measured as L-SEAM and L-SEAM2 (`i1056/RULES.md`, rules set before each arm was written), from one build against
main, on the ten real captures and the 18 twins, with a new reading of the light past the outline out to the frame's edge (each octant's
99th percentile, which a band a fifth of an octant wide cannot hide in):

| Arm | Beyond the window | Worst octant, SCT / 2024-12-15 Jupiter | What failed |
|---|---|---|---|
| main | the stack, handed back to over the window's last 52 px | 0.0033 / 0.0091 | the seam |
| S | the model's sky, no hand-back | 0 / 0 | **erased the 2021-08-14 Jupiter's moon the frame's bottom edge cuts** (0.131 of the peak, to 0) |
| **S2 (`ModelToFrame` now)** | **S, its sources found on the frame mirrored about its edges and laid as stacked** | **0 / 0** | **nothing** |

- **Why S erased a moon:** a source finder reads one pixel in from an edge (`PlanetaryMetrics.CompactSources`), so a moon whose peak lies
  on the frame's last row is never found beyond the window; main kept it only by leaving the stack there. Inside the window the frame is
  mirrored, so it is found. `PlanetaryLimbWindow.FaintSourcesBeyond` finds the sources beyond the window on the frame mirrored the same way,
  and lays each as stacked (`KeepFaintBeyond`, the edge moon 0.99 of main's).
- **S2 holds all five verdicts:** the seam gone (0 on all six); every pixel inside 0.98 of the stacked outline the same, raw; the four
  captures whose window holds the frame equal at every pixel and every twin's scores equal to four places; the faint moons as before (0.0078,
  0.0043); nothing main shows missing.
- **A moon beyond the window keeps its peak (0.99) and loses the stack's wing past its 5 px reach**, at most 0.018 of the planet's peak on
  the 2024-12-15 Jupiter's moon of 0.33, as every moon inside the window already was drawn; past 5 px a point's diffraction through these
  apertures is under 1 %.
- **The live view draws as the batch does**, its faint sources beyond the window found on each master it draws.

### A colour master's planes aligned onto each other

**Issue:** #1202.

The atmosphere's dispersion moves each colour's image along the vertical: blue toward the zenith, red away from it. The stacker
registers every frame by its luminance and never registers the colours onto each other, so the master keeps the offset as a coloured
fringe at the limb, blue on one side and red on the other. AutoStakkert takes it out: the owner's session file for 2022-10-09
(`..._P14_lapl6_ap125.as3`) has `_stack_rgb_align True`, and that stack's channels agree to 0.13 px.

**Measured on 2022-10-09 before anything was built** (`i1202/centres.py` in the scratch; today's linear master; px):

| Plane onto green | Plain correlation | Centroid above a quarter | Limb circle |
|---|---|---|---|
| red, ours | -0.88, -0.84 | -2.24, -1.59 | -2.24, -1.64 |
| blue, ours | +1.41, +1.41 | +3.26, +2.04 | +2.98, +2.21 |
| red, the owner's AutoStakkert | +0.13, +0.31 | -0.18, +0.30 | -0.30, +0.17 |
| blue, the owner's AutoStakkert | +0.01, +0.27 | +0.47, +0.56 | +0.08, +0.67 |

**Our planes' outlines are displaced about twice as far as their detail**, which a pure shift of each colour cannot do. The likely
cause is the demosaic: MHC builds a red or blue pixel from its own colour's bilinear value plus green's local curvature, so the
belts' fine detail in red and blue partly comes from green and sits near green's position, while the outline, a low frequency, stays
at its own colour's. A shift of the demosaiced planes could then line up the detail or the outline, never both.

**So the planes are aligned before the demosaic**, on the four stacked CFA sub-planes, where each holds one colour and nothing else
(`PlanetaryChannelAlignment`). Each sub-plane samples the sky at its own photosite, half a sub-plane pixel from its neighbours, so a
correlation between two of them reads that phase as well as the dispersion. The phase is known and is taken out: the dispersion is
`2d + phase difference`, in mosaic pixels. Red and blue are each measured against both greens and the two readings averaged; G2 onto
G1 reads zero when the arithmetic is right, which every master checks for free. A drizzled master deposits each sample at its own
photosite, so it has no cross-talk and no phase, and its colour planes are aligned as they are.

**The rule, set down before it ran** (2026-10-03):
- **the self-check:** G2 onto G1, the phase taken out, reads under 0.05 px on both colour captures;
- **the cause:** with the sub-planes aligned, the demosaiced master's red-to-blue offset is under 0.2 px both by plain correlation
  and by limb circle, on 2022-10-09 and on Uranus-C (2024-12-15 12:36:43). If correlation and outline still disagree by more than
  that, the cause above is wrong and the next step is to find the real one;
- **no harm where there is nothing to fix:** R5a's colour twin has no dispersion. There the measured shifts are under 0.05 px and the
  pipeline's summed band error moves by under 1 %;
- **adoption:** alignment becomes the default (`PlanetaryStackOptions.AlignChannels`, off in `.Legacy`) if all three hold, and the
  sharpened limb is clean by eye at 6x on both captures beside the owner's AutoStakkert stack.

**The smear inside each band is a separate question.** Red spans about 100 nm, and the dispersion across it spreads a point along the
same axis. If a fringe remains once the planes agree, that is the next step (#1202's third item), from the ephemeris' altitude or
measured per channel as a one-sided blur.

#### What the first run showed: the cause above was the yardstick, and correlation is not the geometry

The sub-planes aligned by correlation, as above (`i1202/run.sh`, the pipeline's defaults, `--no-channel-align` the other arm):

| Capture | Read on the sub-planes, red; blue (mosaic px) | Greens apart | Red to blue after, by the rule's correlation / limb circle |
|---|---|---|---|
| 2022-10-09 | -2.19, -1.54; +3.14, +2.10 | 0.01 | **0.68** / **0.21** |
| Uranus-C | -0.42, -0.97; +0.60, +1.38 | 0.00 | 0.05 / 0.10 |

**By its letter the rule failed on 2022-10-09**, and following it to the cause found two things wrong with what it was set on.

- **The demosaic hides nothing; the window did.** The rule's correlation (`centres.py`) windows the frame by a fixed Hann window,
  which reads a shift short, the more so the more of it the disk fills (2022-10-09's disk is 150 px in a 200 px frame). Measured
  without a window, each plane padded with its own sky (`i1202/parts.py`), the as-stacked master reads red to blue 6.43 px, as its
  sub-planes and its outline do, and on a synthetic disk MHC's demosaic reads within 0.08 px of the shift put in
  (`PlanetaryChannelAlignmentTests`). The cross-talk paragraph above is withdrawn. Aligning before the demosaic stays, since there each
  plane holds its own colour as sampled, at a quarter of the pixels.
- **Correlation reads a colour's brightness, not its disk.** R5a's colour twin is not free of dispersion, as the rule assumed: it was
  built with the capture's, measured by its limbs, so its truth is known (red -0.39, -0.85; blue +0.56, +1.16). Every brightness
  measure missed it along the planet's axis, which lies along y there (north at 265 degrees):

  | The twin's unaligned master, seed 1 | Red | Blue |
  |---|---|---|
  | the truth | -0.39, -0.85 | +0.56, +1.16 |
  | correlation, unwindowed | -0.38, -1.03 | +0.57, +1.56 |
  | centroid above a quarter | -0.31, -0.91 | +0.50, +1.33 |
  | limb circle (half-level crossings) | -0.37, -1.15 | +0.55, +1.96 |
  | **limb fit per colour, the ephemeris' shape** | **-0.38, -0.79** | **+0.55, +1.11** |

  Each colour sees its own belts and poles, and a measure that weighs brightness takes a colour's north-south albedo difference for a
  shift. The limb fit (R1) models the albedo by latitude, one hemisphere against the other included, and lands within 0.1 px of the
  truth on both seeds (seed 2: -0.37, -0.75; +0.54, +1.12), where correlation missed by up to 0.45. On the real Uranus-C it reads
  -0.38, -0.81 and +0.55, +1.14, R5a's own limb-measured dispersion. **This probe ran before the rule below was set down**, on the
  demosaiced planes through `planetary limb`.

So the colours are read by their limbs (`PlanetaryChannelReading.Limb`): each sub-plane's disk fitted with the planet's ephemeris at the
master's instant, green's first and every other colour lit from the side green's fit found. Correlation stays where the planet or the
instant is unknown, or a fit fails, and the stack says which it used.

**The rule for the limb reading, set down before it ran** (2026-10-03):
- **against a truth:** on the colour twin, both seeds, demosaiced and drizzled to the sensor grid, the reading lands within 0.1 px of the
  twin's placements in every component;
- **no harm:** the twin's summed band error (bands 1 to 4, three colours, the sharpened master) moves by under 1 % against the unaligned
  master's;
- **the real captures:** the greens under 0.05 px apart, and the aligned master's colours re-fitted at their limbs within 0.1 px of
  green (that the move was applied as read; the limb has no truth-free judge, R3);
- **adoption:** alignment by the limbs becomes the default if all three hold and the owner finds the limb clean at 6x on both captures.

#### The limb reading's results (2026-10-03)

Read on the sub-planes (or the drizzled planes) by each colour's limb fit, the pipeline's defaults otherwise (`i1202/limb.sh`):

| Master | Red (mosaic px) | Blue | Greens apart |
|---|---|---|---|
| **the twin's truth** | **-0.39, -0.85** | **+0.56, +1.16** | |
| twin, seed 1, demosaiced | -0.37, -0.81 | +0.58, +1.22 | 0.04 |
| twin, seed 1, drizzled | -0.38, -0.79 | +0.57, +1.16 | |
| twin, seed 2, demosaiced | -0.39, -0.83 | +0.56, +1.18 | 0.02 |
| twin, seed 2, drizzled | -0.40, -0.86 | +0.55, +1.17 | |
| 2022-10-09 | -2.28, -1.57 | +3.32, +2.00 | 0.02 |
| Uranus-C 12:36:43 | -0.39, -0.84 | +0.55, +1.16 | 0.00 |

The twin's sharpened master, error over bands 1 to 4 and the three colours (`i1202/bands.py`):

| Master | As stacked | Colours aligned by their limbs |
|---|---|---|
| seed 1, demosaiced | 4.559 | 4.233 (-7.2 %) |
| seed 1, drizzled | 4.769 | 4.123 (-13.5 %) |
| seed 2, demosaiced | 4.739 | 4.622 (-2.5 %) |
| seed 2, drizzled | 4.618 | 4.461 (-3.4 %) |

- **Against the truth: holds.** Every component lands within 0.06 px on both seeds, demosaiced and drizzled.
- **No harm: holds in what it guarded, not by its letter.** The rule asked for a change under 1 %. Every master improved by 2.5 to
  13.5 %, which the rule did not foresee. The likely reason, not measured: the sharpening fits its limb model to a disk whose colours now
  coincide.
- **The real captures: hold.** The greens agree to 0.02 and 0.00 px. Uranus-C reads R5a's limb-measured dispersion. Re-fitted
  after alignment, every colour's limb sits within 0.1 px of green's: 2022-10-09 red -0.02, +0.09 and blue -0.09, +0.04; Uranus-C red
  -0.03, 0.00 and blue +0.04, +0.03.
- **By eye at 6x** (`i1202/jupiter-2022-10-09-colour.png`, `uranusc-colour.png`, sent to the owner): as stacked, a blue rim on one
  limb and an orange-red one opposite; aligned, both limbs neutral on both captures. **Adopted as the default: the owner's eye
  agreed (2026-10-03, "they look a lot better now").**
- **A colour fitted from green's fit**, the limb fit's short search for a like image, left the twin's demosaiced sub-planes unconverged
  and fell back to correlation. So every colour starts cold, the three after green at once.
- **Cost:** on the twin within the run-to-run noise (8 to 16 s a stack either way). On Uranus-C, runs alternated with and without the
  reading: 92.3 against 104.4 s with another job holding the box at 60 %, 73.6 against 75.9 s once it eased to 12 %. One earlier run
  read 186 s more under that load, which the alternated pairs put down to the load, not the fits.
- **The smear inside each band:** no fringe is left at 6x on either capture once the planes agree, so #1202's third item is not taken
  up unless the owner sees one.
- **The live stack** (#1202's fourth item): aligned since, by the reading its Derive takes. See below.

#### The live stack's colours, read once by Derive (#1202)

The live stack publishes a master several times a second and a limb fit per colour costs seconds, so it cannot read its colours on
every master. **Measured first** (`planetary live` on its own last master, read by correlation because a live master carries no
instant): red to blue 6.44 px on 2022-10-09 and 2.36 px on 2024-12-15. The rule written beforehand was to build the alignment
only if either was over 0.2 px. Both were.

**What was built.** The live view's Derive (`PlanetaryBestStack.DeriveGains`) moves the master on show onto green first, by limb fits
at the instant it is given, as the batch moves its master's (`PlanetaryChannelAlignment.Align`). It then derives the gains and the
balance on that aligned master. The limb Derive keeps carries the reading (`PlanetaryLiveLimb.Channels`). `LiveStackPreviewSource`
moves every later master's red and blue by that reading (`PlanetaryLiveLimb.TryAlign`, through `PlanetaryChannelAlignment.Apply`),
before the dials sharpen it and before the limb is followed and drawn. The cached master stays as stacked, so a newer Derive's
reading moves it afresh. The live view moves a demosaiced master's three planes, where the batch moves the sub-planes before the
demosaic; the readings below say that difference leaves nothing measurable. Before a Derive the colours are as captured, as the
balance and the dials' sharpening are.

**Does one reading hold for the masters after it?** The rule, written before running (`i1202live/rule.md`, part 2): the last master
of a 60 s replay, moved by the reading taken on the first master of a full window, must read under 0.2 px red to blue on both
captures. Read by limb fits at the SER frame's own instant, as Derive reads (`planetary live` now reports all three):

| Capture | First full master (Derive's reading) | Last master as stacked | Last master, moved by the first's reading |
|---|---|---|---|
| 2022-10-09 (frame 1195 of the replay) | red -2.24, -1.48; blue +3.27, +2.00; 6.52 px apart | 6.43 px apart | red -0.02, -0.04; blue +0.02, -0.13; **0.10 px** |
| 2024-12-15 (frame 971) | red -0.28, -0.80; blue +0.40, +1.14; 2.06 px apart | 2.03 px apart | red 0.00, +0.03; blue -0.01, -0.01; **0.03 px** |

The rule holds on both. The batch's own aligned 2022-10-09 master re-fitted to within 0.1 px (red -0.02, +0.09; blue -0.09,
+0.04), so moving after the demosaic lands where moving before it does. Dispersion changes with the planet's altitude, so over a
long session the reading ages; a Derive pressed again reads it afresh.

**Tests.** `PlanetarySharpeningTests.AColourLiveViewMovesItsColoursOntoGreenAsTheBatchMovesItsMaster`: a colour master with red 2 px
up and blue 3 px down. Derive reads them by limb (-1.99 and +2.95 px), and the master the live view draws reads within 0.04 px of
green. Drawn unmoved, it keeps the dispersion (blue +2.45 px). `ViewerWaveletDeriveTests.DeriveOnAColourCaptureMovesEveryLaterMastersColoursOntoGreen`
covers the wiring through `tianwen-fits`, at DPI 1 and 1.5. The pump's wait for a derivation is now bounded by the test's own
timeout rather than 1,000 frames: the mono Derive already took about 38 s, at the bound.

## Saturn at Jupiter's fidelity

The owner set the goal on 2026-10-03: "Saturn with same or better fidelity as Jupiter data". Today Saturn is declined at the first step.
The limb fit swallows its rings (a globe 50 % large on 2021-12-16, #1184), so `PlanetaryLimbFit.Unmodelled` turns Saturn away. That leaves
Saturn the preset sharpening with the limb kept as stacked, no de-rotation, colours aligned by correlation, no twin to judge against, and no
colour target.

**Nothing about where the rings lie needs fitting.** The ring plane is Saturn's equatorial plane. Its tilt to the line of sight, B, is the
sub-observer latitude on that plane, and its position angle is the pole's; `PhysicalEphemeris` computes both. The ring radii are fixed
numbers. Meeus, *Astronomical Algorithms* ch. 45, works the apparent ellipse; `PlanetaryProjection` already carries the equatorial plane and
the pole. The owner's question on #1184 ("surely there's an algo for that?") is answered by geometry, not by a fit.

**Fidelity** means: every rule a Jupiter master meets, a Saturn master meets with the same numbers, each set before its phase measures.
Where Saturn adds something Jupiter lacks (the rings), they get a rule of their own.

The phases run in this order, each its own PR.

### S1 The rings in the render

#1231. `SaturnRings`: the rings as flat annuli in the equatorial plane.
- **The radii:** C ring from 74,658 km, B ring 92,000 to 117,580 km, the Cassini division to 122,170 km, the A ring to 136,775 km. The Encke
  gap and the F ring are below any capture's resolution.
- **The brightness** is one free reflectance per ring.
- `PlanetaryRender` draws the globe (an OPAL Saturn map; the 2021 and 2022 maps are in the corpus, five visible filters) with the rings, in
  depth order: the near side of the rings hides the globe, the globe hides the far side. The globe's shadow on the rings and the rings' shadow
  on the globe come from the sub-solar latitude B' and the phase.

**Rule, set before measuring:** the ephemeris and the ring geometry reproduce Meeus's example 45.a (1992 December 16, 0h TD) to 0.01 degree
in B and in the position angle P, and to 0.05" in the ring's apparent axes (a = 35.87", b = 10.15"), those taken with Meeus's own constant
for the outer edge (375.35" at 1 AU, about 136,100 km, older than today's 136,775). The render's ring ellipse has the axes its radii give to
a tenth of a pixel. (Amended before any number was read: the first wording held today's edge to Meeus's constant.)

**Measured (2026-10-03, `SaturnRingsTests`).** Four of the five numbers pass. P fails:

| | This | Meeus 45.a | Off |
|---|---|---|---|
| B | 16.438 | 16.442 | 0.004 |
| B' (not in the rule) | 14.676 | 14.679 | 0.003 |
| P | 6.715 | 6.741 | **0.026, over the 0.01 allowed** |
| a | 35.869" | 35.87" | 0.001" |
| b | 10.150" | 10.15" | 0.000" |

**P's miss is the pole, not the calculation.** Meeus takes the ring plane from his own elements (inclination 28.0752 degrees, node
169.5085 on the ecliptic of date). Their pole lies 0.029 degree from the IAU 2015 pole `PhysicalEphemeris` uses. Given each pole for the
same instant, astropy puts the axis at 6.743 with his (his 6.741) and at 6.7125 with the IAU's. R1 already holds P to Horizons, which
uses the IAU pole, within 0.01 on every Saturn night. On a ring 90 px long, 0.026 degree is 0.04 px. The test holds P to the IAU pole's
reckoning and says why. The rule as worded stays failed.

**The render draws the ellipse its radii give.** An opaque ring's outer edge, read off the render along both axes:

| Instant | Major axis | Expected | Semi-minor | Expected |
|---|---|---|---|---|
| 1992-12-16 | 181.500 px | 181.556 | 25.688 | 25.688 |
| 2022-10-09 | 181.500 px | 181.556 | 23.875 | 23.875 |

The 0.056 px on the major axis is the 16 rays a pixel: each edge is read to 1/32 px at worst.

**Depth order and shadows** are pinned too. Lit from the observer's own direction, an opaque ring before the globe is the ring's level, a
half-clear one passes the globe's light twice (the Sun's ray and ours cross the same ring), and the globe hides the far side bit for bit.
At the 2022-10-09 capture (B 15.25, B' 13.09, phase 4.9), 71 ring pixels lie in the globe's shadow, every one on the side away from the
Sun, and 40 globe pixels lie in the rings' shadow alone.

**A quarter of each OPAL Saturn map is holes, and the samples beside a hole are no better.** Hubble never saw the band the rings hid
(no row half valid from 5 to 26 degrees south in the 2022 maps, 7 to 37 in 2021's) nor the pole turned away (south of 66 to 70). OPAL
leaves those samples at zero. The rows next to a hole fall to a tenth of their level: the 10th percentile at 4.9 degrees south is 24 in
the 2022 F631N map, against 220 at 4.1. The first render, filled from rows only half valid, showed colour speckle south of the rings and
a purple fringe at the south limb. `PlanetMap.FilledZonally` drops every sample within 2 degrees of a hole. A row keeping half its
samples fills the rest with their mean; any other row is interpolated in latitude. `planetary render-truth --planet saturn` reads the
map through it and draws `SaturnRings.Main` (`--no-rings` omits them). The rings' levels and optical depths are nominal; S3 calibrates
them.

### A capture the planet drifts out of (#1237)

Found on the way to S2's real captures, and S3's twin is calibrated on the same capture. 2022-10-09's Saturn was taken on an untracked
Dobsonian, where drift is the only way. The planet leaves the field over the last sixth of the capture:
- **To frame ~3400:** Saturn sits around (183, 80).
- **From ~3400:** it drifts up and left, with a hand correction at 3620.
- **By 4450:** it touches the left edge; by 4900 only a sliver is left.
- **From ~5000:** there is no planet in the frame.

The stacker kept such frames among the best half by the gradient. The ones it registered wrong summed into a second, partial Saturn at the
master's top left, its vertical edge the frame's own. Twenty or so frames with corrupt top rows (R5a's kind) added a line across the top.
The master's colour planes could not be aligned (its greens read 1.05 px apart), and a limb fit read a 28 px globe for a 19 px one.

**A frame whose planet the frame's edge cuts, or which holds none, scores zero wherever a frame is graded**:
- **The test** (`FrameGrader.IsCutOrEmpty`): the planet is the largest blob above the sky, its pixels joined by their edges. The frame is cut
  when that blob reaches the edge, or holds under 16 px. A moon at the edge is a blob of its own and cuts nothing.
- **Where it acts:** the batch stacker, the live one and the capture statistics, as R5a's corrupt readouts do. The test shares the grader's
  one pass over the frame's luminance (`PlanetaryDisk.BoundingBoxAndCut`), and the score is the grader's, bit for bit.
- **Only while at least one frame in twenty is whole** (`FrameGrader.DropsCutFrames`). A drift capture can hold more cut frames than whole
  ones; a Moon filling the field holds none whole, and its frames stay as graded.
- **`SelectBest` keeps no frame scored zero while any frame scores above it**, since a drift capture can hold more cut frames than the keep
  leaves out.

Restacked, the 2022-10-09 master is one planet with no line, and its greens read 0.05 px apart, so the colours were moved onto green. It
left out 676 of the 5,271 frames (12.8 %), and the stack log says so (`PlanetaryStackResult.FramesCut`).

### A planet the camera cut, inside PIPP's crop (#1291)

The owner's own 2021-08-19 Saturn (21:54:54, ASI462MC on the Newtonian, a PIPP crop of 300 by 300 with 5,572 frames) was stacked with a
horizontal seam through the rings and globe that the owner's AutoStakkert stack of the same file does not have. Every recipe carried it:
the defaults, `--global`, `--no-channel-align`, `--no-per-point`, `--reference-frames 0`, Bilinear and `--legacy`. All of them took frame
#2077 as the reference, and #2077 holds only the lower part of Saturn, the rest black above a straight line.

The planet ran off the camera's sensor, as it does on an untracked Dobsonian whose field the planet crosses, and PIPP centred what was
left, so the cut lies inside the crop, not at its edge. #1237's test reads only whether the planet's blob reaches the frame's edge, so
it passed these frames as whole. The gradient grader then scored the straight cut as the sharpest edge in the run. The drift method makes
such runs, start, stop, re-align, start: each segment begins and ends with the planet cut.

**A straight row or column of the planet's light with the dark beyond it, inside the frame, cuts the planet** (`PlanetaryDisk.CutInside`,
part of `FrameGrader.IsCutOrEmpty`): no blurred limb steps from the dark into the planet in one pixel along a line.
- **The planet is flooded again at one deviation above the frame's mean**, which a cut through the ring's dimmer light still reaches. At
  three deviations, the box's level, the rule found 99 of the cut frames; at one, it found them from #1993, where the cut run starts.
- **A step is a planet pixel whose neighbour lies at or below the frame's mean**, counted along its row (dark above, or below) and its
  column (dark to the left, or right).
- **A line cuts when it holds 8 steps and 30 % of the planet's extent across it** (`InteriorCutPixels`, `InteriorCutFraction`). A whole
  disk of three pixels' radius on a noisy sky made up to six steps in a line, at up to half its extent, so the floor carries the small disks.

Measured by a probe that mirrors the rule, on frames of ten real captures (every frame of 21:54:54, a sample of the others):

| Capture | Frames read | Largest line, as a share of the extent (median / 99th percentile) | Cut inside |
|---|---|---|---|
| 2021-08-19 21:54:54, PIPP crop | 5,572 | 0 / 0.91 | 246 at 0.3, all from #1993 |
| 2021-08-02 21:32:03, PIPP crop | 583 | 0.011 / 0.63 | 21, each one cut by eye |
| 2022-10-09 11:25, raw drift | 1,055 | 0 / 0.04 | 1, a corrupt readout's bright top row |
| 2022-10-09 11:19, PIPP crop | 888 | 0 / 0 | 0 |
| 2021-12-16 11:24, Maksutov | 597 | 0 / 0 | 0 |
| 2023-10-10 Uranus-C Saturn, 2022-10-25 EdgeHD Saturn and Mars, 2022-09-10 and 2023-11-11 Jupiters, a calibrated twin | 270 to 1,615 each | 0 / 0 | 0 |

**Rule, set before restacking:**
1. 21:54:54 leaves out about 250 frames.
2. Its reference is a whole frame.
3. Its seam is gone by eye, beside the owner's AutoStakkert result.
4. 2022-10-09's two captures leave out what they did before.

**Measured (2026-10-06): all four hold.**

| Capture | Before | After |
|---|---|---|
| 2021-08-19 21:54:54 | reference #2077 (cut), 4 left out, the seam | reference #4553, 250 left out, no seam |
| 2021-08-01 21:32:03 (local) | reference #0 (cut), none left out | reference #2240, 72 left out |
| 2022-10-09 11:25, raw drift | reference #2175, 676 left out | the same |
| 2022-10-09 11:19, PIPP crop | reference #3476, none left out | the same |

The 2021-08-01 capture showed a second fault once its reference was whole. Its frames are sorted by quality, so their timestamps are out of
order, and the span is read from its first and last frames. Its de-rotation therefore took the limb fit's north unverified: #1292.

**What it costs:** grading a real 300 by 300 colour frame (`RollingGradeBenchmarks`, in process, on the x64 desktop while it trained a
model) went from 0.71 to 0.86 ms. The flood runs only when a pass over every lit pixel finds a line with 8 steps, which a whole planet over
its sky never has, since the planet's lines are a subset of those. Without that pass the grade took 1.05 ms. A live stack has 4.6 ms a frame
at 216 frames a second.

### A capture sorted by quality (#1292)

PIPP can write a capture's frames sorted by quality. The owner's 2021-08-01 Saturn (`21_32_03_mono_with_planet_pipp.ser`, 2,329 frames)
starts at 11:38:40.4 and ends at 11:35:38.3 of a run from 11:32:22.7 to 11:40:22.0, and 1,167 of its steps between frames go back in time.
Six places took a capture's span from its first and last FRAMES:
- the epoch a geometry is read at and a de-rotation carries every frame to (`MidCapture`);
- whether a de-rotation is worth doing (`FrameDerotator.TurnAtCentrePx`);
- the steady stack the disk is fitted on, and the first and last quarters that decide north;
- the master's DATE-OBS and EXPTIME (refused outright when the last frame came first);
- a sequence's order and its overlap check (`PlanetaryFrameSequence`);
- the capture statistics' clock.

**A capture's span is the earliest and latest of its frames' times** (`CaptureSpan`, read over every frame), and every one of those reads
it. The capture statistics read the mount's running mean and the quality's lags in capture order, so they refuse a capture whose frames go
back in time, naming why, rather than read its order as time.

**A de-rotation whose north the run cannot tell is not done** (`PlanetaryStackResult.NorthUnread`): north comes from agreement, never the
limb fit alone, so a run whose quarters hold no frames to compare, or which turns the planet under a degree, is stacked as taken and says so.
A de-rotation asked for whatever the turn (`MinimumTurnPx` 0) keeps the limb fit's north, as before.

Restacked (2026-10-06): the epoch is 11:36:22.3, the run's true middle, and north is read from the quarters, 0.146 apart as fitted against
0.175 turned over, at 127.9 degrees. Before, both readings were NaN and the stack took the limb fit's 121.3. The stack took 67 s against
43 s for the same capture stacked as taken: the de-rotation turns one reference for a run of time-consecutive frames, and a capture in
quality order rebuilds it for nearly every frame.

### Sharpening a colour master's luminance alone (#1295)

The derived sharpening works per colour channel, each through its own diffraction and edge. On real Saturn captures that changes the colour
of thin detail:
- **The rings gain colour.** Their chroma as a share of the globe's (OKLab, linear) rises from 0.38 in the EdgeHD capture's stack to 0.57
  sharpened, and from 0.44 to 0.62 on the owner's 2021-08-19 Saturn. That capture's own post reads 0.17 and the owner's AS!3 0.23.
- **The gap between the globe and the inner ring turns teal** on the owner's 2021-08-19 and 2022-10-09 captures.

**The candidate** (`PlanetarySharpenOptions.LuminanceOnly`, `planetary sharpen --colour`, `planetary stack --sharpen-luminance`):
- the mean of the planes is sharpened once, as a mono master is, at the mean of the channels' wavelengths, its finest band held as a colour
  plane's is (#1187);
- every plane is rebuilt from it with the stack's own colour at each pixel: the luminance above the sky times each plane's share of the
  stack there (`PlanetarySharpening.WithStackColour`). Every scale of the detail is the luminance's, every colour the stack's.

The deep-sky LRGB step (`LuminanceDetail.Apply`, #1278) cannot serve here: it keeps each plane's colour from the blurred stack at every scale
coarser than 1.5 px, so the sharpening's bands 2 to 4 would be lost.

**Judged by a colour read against the truth** (`PlanetaryMasterScore.ColourAgainstTruth`, which `--truth` now prints for a colour master):
each channel registered onto the truth's disk, both put on the truth's own globe colour, then the globe's core, the ring ansae and the gap
between the globe and the inner ring read in OKLab.

**Rule, set before measuring (on #1295):**
1. The globe and the rings land no further from the truth than per-channel sharpening, and the rings' share of the globe's chroma is
   within 10 % of the truth's.
2. The error over bands 1 to 4 is within 3 % of per-channel's.
3. The gap's chroma is within 0.02 of the truth's.

All three on both twins make it the default; 1 or 3 with 2 failing makes it an option.

**Measured (2026-10-06, the Saturn twin `sat-p5` and the Jupiter colour twin `uc-g4`, two seeds each, stacked with no colour balance at
half the frames).** Each cell is luminance against per-channel:

| Twin | Bands 1 to 4, summed over colours | Globe from the truth | Rings from the truth | Rings' share (truth 0.43) | Gap chroma (truth) |
|---|---|---|---|---|---|
| Saturn, seed 1 | 4.12 against 3.98 | 0.0212 against 0.0200 | 0.0942 against 0.0953 | 0.52 against 0.52 | 0.104 against 0.086 (0.093) |
| Saturn, seed 2 | 4.32 against 4.06 | 0.0246 against 0.0223 | 0.1037 against 0.1031 | 0.51 against 0.46 | 0.102 against 0.097 (0.093) |
| Jupiter, seed 1 | 5.15 against 4.24 | 0.0546 against 0.0474 | | | |
| Jupiter, seed 2 | 5.62 against 4.59 | 0.0575 against 0.0522 | | | |

**Rules 1 and 2 fail and rule 3 holds, so it is an option.** On the twins, per-channel sharpening moves the colour TOWARD the truth
everywhere:
- the globe from 0.036 to 0.020;
- the rings from 0.23 to 0.10;
- the gap's hue from the stack's 61 degrees to 31 and 50, against the truth's 38.

The blur mixes neighbouring colours, and sharpening each channel through its own blur unmixes them. The luminance arm keeps the stack's
mixed colour, and its one luminance's detail cannot match red's own blur (Jupiter's red, bands 1 to 4: 2.22 against 1.56).

The first run derived the luminance's finest band as a mono master's is derived. That gave Jupiter's red 2.18 in band 1 against 0.82,
until the band was held as #1187 holds it on a colour master.

**What the twins cannot say:**
- The twins show no teal gap: the twin's gap reads hue 31 to 64 degrees, never green.
- Their rings' colour is the render's nominal one, so whether a real ring is as yellow as the per-channel sharpening makes it is not known
  from them.

**On the real captures**, by eye and read:
- On the owner's 21:54:54 the luminance option takes the teal fringe out of the gap and the rings' share from 0.62 to 0.50.
- On the EdgeHD capture it takes the rings' share from 0.57 to 0.47, with little to see.

Neither reaches the posts' near-neutral rings (0.17, 0.23): those come from their processing's colour, which is a look, not a sharpening.

**Opt-in, for a second reason the owner gave: a capture taken without an atmospheric dispersion corrector.** The stack moves each colour onto
green by its own limb (#1202), but each colour still carries a smear of its own within its band, blue's the largest. Only sharpening that
colour through its own blur treats it; one luminance mixes the three smears. The owner's eye found the luminance version a little crisper,
which the missing colour fringes account for: its band transfer matches per-channel within a few percent on the twins.

### A smeared reference, and the edges no frame reached (#1300)

The owner's 2021-08-01 Saturn, restacked for #1292, carried a flat band at -0.0202 of the peak down its first 12 columns and across its
top 5 rows, and its sharpening found three moons on the band's edge. It was filed as PIPP's padding stacked as sky, and that was wrong:
- **The band was ZERO COVERAGE.** -0.0202 of the peak is exactly 0 less the sky the master subtracts (22 of 65,535 counts). The frames do
  carry PIPP's padding (603 of 2,329), but at 20 counts, the black level, against a sky of 22: no step a stack shows.
- **No frame reached those pixels because the reference was a SMEARED frame.** Frame #2240 is the planet drawn out along a diagonal, taken
  as the scope moved (a bump, a nudge or a slew; the owner cannot say which). Its long sharp edge was the sharpest thing the gradient saw, so it was every stack's
  reference, and every frame registered against it landed about 8 px off. The run before #1291 had no band only by luck: its reference,
  frame #0, was a planet half cut by PIPP's crop, which #1291 now leaves out. A cut and a smear both give the gradient a long sharp edge.

**A smeared frame is left out as a cut one is** (`FrameGrader.SmearRatio`, `PlanetaryDisk.Elongation`, `FrameGrade.Smeared`):
- **The measure:** a planet's shape is fixed over a run, so a frame whose planet lies more than 1.5 times as elongated as the run's whole
  frames at their median was taken while the telescope moved. The elongation is the square root of the ratio of the planet's blob's
  largest to smallest positional variance.
- **Where it is read:** above 0.3 of the way from the frame's sky (its 10th percentile; its mean until #1307) to its 99.9th percentile,
  never at the cut test's mean plus three deviations. A large disk lifts the frame's spread so far that that level lies above the disk
  itself; the 678MC and 12-inch SCT Jupiters held no pixel there. Since #1307 the cut test reads the same blob.
- **Who applies it:** the batch stack and the capture statistics against the run's median, the live stack against the median of the last
  512 frames it graded, once it has read 32.
- **Measured (2026-10-06):** on four captures off tracked mounts (EdgeHD Saturn, Meade 16 Saturn, 678MC Jupiter, 12-inch SCT Jupiter) no
  frame lies past 1.06 times its run's median. On 2021-08-01, 25 lie past 1.5, up to 2.63; #2240 lies at 2.07. The reference is now
  #1027, at 1.29.

**The master is cropped to where the frames reached** (`PlanetaryStackOptions.CropToCoverage`, the default; `--no-crop` keeps the frame's
size). The owner asked for it: "the edges can be a bit weird in planetary data and never contain actual signal".
- **The rule:** the largest rectangle every block of which (2 x 2 output pixels) at least 0.95 of the frames' weight reached. It is the
  deep-sky master's rule (`Image.LargestCoveredRectangle(coverage)`): under-coverage counts only where it reaches the border, and full is
  the central median.
- **What it reads is a coverage tally, never the weight the stack folds** (`PlanetaryCoverage`): each frame's footprint as its shift
  moves it, the mesh read at the grid's corners where no point bends it, a drizzle frame's mapped onto the canvas, four corners of a
  difference array a frame. The first version read the folded weight, and per-point quality weighting makes that lower on the sky than on
  the planet: it cropped the Meade 16 Saturn to 459 x 203 of 512 x 320, the 678MC Jupiter to 474 x 498 of 640 x 640, and cut into both
  planets' faint halo (R3 below, as first read). On a drizzle canvas it fared worse: its cells' drop counts differ, and a test master
  came out 2 px wide.
- **When it is applied:** after the colours are moved onto green and the demosaic, so the crop moves no pixel. A split stack's rectangle
  is scaled to its master.
- **What it never cuts:** it grows to hold the planet's footprint (`PlanetaryDisk.Footprint`: every pixel 0.02 of the way from the sky to
  the peak with four such neighbours, padded 8 px), the rings, the moons and the faint halo included. Light that cannot be told from the
  sky keeps the whole frame.
- **Composition:** a mono night's stacks then differ in size, so `PlanetaryComposition.Register` moves each onto the reference's grid.

**The rule, set before measuring (on #1300), and what was read:**

| Rule | Read | |
|---|---|---|
| R1: 2021-08-01's reference within 1.5 times the run's median elongation; the four outside captures leave out no frame | #1027 at 1.29 (was #2240 at 2.07); 25 left out there, none on the four | holds |
| R2: 2021-08-01 has no edge row or column more than 0.002 of the peak from the sky, and no moon within 20 px of an edge | every edge within 0.0004 (was -0.0202); no moon reported (was three at x = 12, 13) | holds |
| R3, first version (crop read off the folded weight) | EdgeHD held; Meade 16 cropped to 459 x 203, the 678MC to 474 x 498, the 12-inch SCT to 407 x 381, each into its halo by 1 to 4 px | FAILED |
| R3: on the four outside captures the crop moves no pixel, and keeps the planet's footprint with 8 px to spare | crops of 4 to 16 px a side (EdgeHD 628 x 620 of 640, Meade 16 508 x 316 of 512 x 320, 678MC 636 x 636 of 640, SCT 628 x 412 of 656 x 424), bit for bit, the 2 % footprint 16 to 272 px inside | holds |

### A moon found on a glow, and a moon kept with its glow (#1301)

The owner found a flat, hard-edged disc beside the ring tip of the 2021-08-01 Saturn's sharpened master ("aliens?"). It was in **blue** alone: a
radius-5 region (`PlanetaryDering.MoonReachPx`) where the sharpening of a "moon" was kept, holding blue's stack glow at 1 to 2 % of the peak
while the planet's model was drawn around it at 0.3 %.
- **Why it was taken for a moon:** `CompactSources` measured a candidate above the MEDIAN of its 25 px box. On a steep glow the brightest
  pixel within 2 px lies on the bright side and the median on the dark side, so a noise maximum there stood 0.0136 of the disk above it,
  past the 0.01 floor. Against a plane fitted to the same box it sat 0.3 local deviations below: no source. Red's and green's read 0.006
  and 0.008. The run's report read moons off the first channel only, so it said none.
- **A source now stands above the plane its surroundings make** (`PlanetaryMetrics.PeakAbovePlane`, `SurroundPlane`: least squares over
  the box beyond the reach), by the same threshold, as well as above its box's median. `SourcePeak` is unchanged, so every moon's measured
  peak stays.
- **A kept moon adds its own light, never the glow it sits in** (`PlanetaryDering.KeepMoon`, ONE routine for `Bounded`, `Outside` and the
  moons beyond the window): within the reach, its sharpening above the plane its own surroundings make, laid on the plane what is drawn about
  it makes, feathered from 2 px inside the reach to nothing at it. Kept whole, every real moon also had a dark ring at the reach, where its
  sharpening (tighter than the stack's halo) was cut off hard and the halo took over.
- **The report reads every channel's moons**, as many as the sharpening looks for (`PlanetaryDering.MaxMoons`).

**The rule, set before measuring (on #1301), and what was read**, on 11 captures (the three r8m twins, 2022-09-03 Red, 2022-10-09
Jupiter and Saturn, 2021-08-01, the four outside captures), every channel:

| Rule | Read | |
|---|---|---|
| R1: no channel finds a source at the ring tip | none (before, blue at (127, 124), 59 px above half; a real moon here is 3 to 27) | holds |
| R1: blue within 6 px of (127, 124) within 3 sky deviations of its surroundings' plane | 20.3 (60.0 before); green and red at the same spot, never a disc, read 21.0 and 20.5 | fails as written |
| R2: every real moon still found | the one source lost, in any channel of any capture, is the false one | holds |
| R3: each real moon's sharpened peak within 5 % | +0.0 to +1.0 % on all 16 (moon, channel) pairs | holds |
| R4: the rings 4 to 5 and 5 to 6 px about each moon within 3 sky deviations | fails before (to -47) and after (to +70) | fails as written |

**Both failures are the measure's.** A plane through a 6 to 12 px ring misses the model glow's own curvature by about 20 of a deep
stack's sky deviations, which is what blue now reads alongside the two channels that never held a disc. The 4 to 5 px ring holds each moon's
own wing, so R4 reads the moon's profile, not a step. The profiles say what R4 meant to (ring means, sky deviations above the 8 to 9 px
ring):

| | 3-4 | 4-5 | 5-6 | 6-7 |
|---|---|---|---|---|
| 2022-09-03 (630, 462), before | 109 | 13 | 55 | 19 |
| after | 155 | 118 | 55 | 19 |
| EdgeHD Saturn (452, 360) green, before | 70 | 9.6 | 23 | 12 |
| after | 77 | 36 | 23 | 12 |
| 2021-08-01 (127, 124) blue, before | 51 | 52 | -1.3 | -1.0 |
| after | -1.7 | -1.6 | -1.3 | -1.0 |

Before, a dark ring at the reach on every real moon and a flat disc with a 53 deviation step on the false one; after, every profile falls
smoothly. On the unit test's glow (0.3 of the disk at the limb, falling over 10 px), harsher than any capture here, a plane lies a
little above the glow and the moon stands about 6 % low; on the real captures its peak moved by at most 1 %.

### A planet found at its own brightness, and graded over itself (#1307)

The owner's 2021-08-19 21:41:21 Jupiter (300 by 300 PIPP crops, 3,601 frames) stacked into a master whose top half was horizontal stripes.
Its reference, #2840, is half a planet: PIPP padded a planet that ran off the camera's sensor back to the frame's size, the cut #1291 is
about, and the cut test never ran. The cause, three times over, is the same: **every level the planet was found at was a statistic of the
whole frame, and a disk that fills much of the frame drags those statistics into itself.**
- **The planet was looked for above the mean plus three deviations.** With a fraction f of the frame at brightness B over a dark sky,
  that level is B (f + 3 sqrt(f (1 - f))), past B once f passes 0.1. Every frame of 21:41:21 and of the three outside Jupiters (both
  678MC captures, the 12-inch SCT) read as holding NO planet, so with none whole the one-in-twenty rule switched the cut test off for
  the whole capture, without a word, and the smear test, which reads only whole frames, with it.
- **The cut test's `lit` was the mean plus one deviation**, which a large disk lifts above the planet's darker light. PIPP also
  re-centres a cut planet by a fraction of a pixel, which blends the cut into the first row of data, so the planet climbs out of the
  padding at a fraction of its light. The first fix found the planet but still took #626, cut 54 rows deep, as the reference.
- **A level measured from the frame's mean**, even 0.3 of the way to the peak, lies halfway into a disk that fills two fifths of the
  frame. A strongly textured disk then fell apart into blobs at that level (two unit tests' fixture), the largest holding 0.41 of the
  light above it.
- **The grader's box was the third use of the mean plus three deviations.** Where it finds no planet it is the whole frame, and the
  gradient score is divided by the mean brightness squared, so over a near-empty frame a blurred, dim frame's noise read as the run's
  sharpest detail. Main never met it on 21:54:54 only because its cut test also failed on that frame. Every frame of the four big-disk
  captures was graded over the whole frame.

**What it is now** (`PlanetaryDisk.PlanetOf`, `BoundingBoxAndCut`, `FrameGrader.CutFrames`):
- **The planet is the largest blob above 0.3 of the way from the sky to its peak** (the 10th and 99.9th percentiles, `SkyQuantile`,
  the convention `Footprint` already used, and `SmearLevel`), and the smear test reads the same blob.
- **It must hold half the light above that level** (`PlanetShare`), or the level lies in the frame's noise: on thirteen real captures the
  planet's blob held 0.97 to 1 of it, while over an empty sky or a disk that fills the field the largest speck held at most 0.1, though
  up to 345 pixels.
- **`CutInside` floods at the lower of the mean plus one deviation and that level**, which counts PIPP's blended row as the step out of
  the padding it is. Where the lower is the planet's own level (a big disk), its blob is the one `PlanetOf` has just walked, so the steps
  are counted over that (`StepsCut`) instead of a second flood.
- **A frame whose box finds no planet is graded over its planet's own blob**, padded as the box is, never the whole frame. The box a
  stack registers by is unchanged.
- **A frame whose planet is dim is left out**, as a smeared one is (`FrameGrader.DimRatio`, `IsDim`, `FrameGrade.Dim`): its peak above
  the sky under half the run's whole frames' median. Grading over the planet's region was not enough on 21:54:54: over its own region
  #5571's raw gradient energy is 27 times below #4553's, but divided by its region's brightness squared (0.0117 against 0.062) it still
  edged ahead. Cloud, a bump or defocus all lower a planet's peak; the grader's normalisation, shared by every stack and measured in
  R4, stays. The batch stack, the live one (its last 512 frames, as the smear test) and the capture statistics read it alike. Surveyed
  first, no frame of thirteen tracked captures lies under 0.81 of its run.
- **A stack that keeps the frames it reads as cut says so** (`PlanetaryStackResult.FramesCutKept`): a capture with fewer than one whole
  frame in twenty keeps them all, as a Moon filling the field must, and that is no longer silent.

**What was tried and dropped**, each surveyed on every frame of 21:41:21 and about 400 frames of sixteen other captures before any code:
- **Counting a step out of the dark two pixels away** caught PIPP's blended cuts, and called 310 of 402 whole frames of the 2021-12-16
  11:19 Maksutov Saturn cut: a ring's blurred edge climbs out of the dark over two pixels too.
- **A planet's light meeting PIPP's padding** (lines at the frame's floor, ending at a line mostly above it) caught the 13 shallow
  Jupiter cuts and nothing else, but once `lit` comes from the planet's own level it never fired.

**The rule, set before measuring (on #1307), and what was read.** Rules 1 to 5 were set first. Rule 6 was set once version 2 took a
blurred last frame of 21:54:54 as its reference, and the owner chose to fix that here; rule 7 once version 3 still did. Each was set
before the code it judges was written:

| Rule | Read (version 4, the code as merged) |
|---|---|
| 1. 21:41:21: #2840 graded cut, the reference a whole frame, the stripes gone by eye | Holds. #2840 is cut; the reference is #2846, whole at the planet's level (its glow clipped by two rows, no seam in the master); the stripes are gone. The derived gains came out 7.20, 2.86 and 0.37, where main's half planet derived 42.28 and -12.81. |
| 2. Where today's cut test is on, the frames left out move by at most 3 % of the capture, each new one showing the planet at the edge or cut | Holds. 2022-10-09 11:25 leaves out 822 against 676, 146 more (2.77 % of 5,271), every one a ring tip at the frame's edge as the planet drifts out; 21:54:54 249 against 250; 23:20:01 (767) and 21:32:03 (72) unchanged. |
| 3. The three outside Jupiters (test off until now): cut and smear each under 1 % | Holds: no frame left out by either, nor as dim. |
| 4. A stack that keeps its cut frames says so | Done: `FramesCutKept`, printed by `planetary stack`, pinned by `ACaptureCountsTheCutFramesItLeftOutOrKept`. |
| 5. Grading a 300 by 300 colour frame costs at most 10 % more | Failed as first built: 21:41:21 graded at 1.246 times main's cost (quartiles 1.19 to 1.28), where main had never run the cut test. On a disk that large the cut test's level is the planet's own, so its flood walked `PlanetOf`'s blob a second time; it now counts its steps over that blob, kept in the queue (`StepsCut`), with the same answers on 3,000 frames of five captures, the cut ones included. Then it holds: 1.015 on 21:41:21, 0.987 on 21:54:54, 0.975 on 2022-09-03 Red. |
| 6a. 21:54:54: a sharp whole reference, the master cropped as main's | Failed on version 3 (#5571 still the reference); holds on version 4: #4553, cropped to 296 by 298 at (2, 2), as main's, with no corner artefact. |
| 6b. The outside Jupiters' detail correlation in bands 2 to 4, judged against each capture's own `_stack` and `_post`, within 0.01 of main's | Holds: the 678MC 2023-11-11 and the 12-inch SCT within 0.001 of main in every band. |
| 6c. 21:41:21: the stripes stay gone | Holds. |
| 7a. 21:54:54 leaves #5571 out as dim, and 6a holds | Holds: 6 frames left out as dim, #5571 among them. |
| 7b. Every frame left out as dim is blurred, clouded or bumped by eye, and no tracked capture loses one | Holds: 21:54:54's 6 and the 2021-12-16 11:17 Maksutov's 7 are all visibly bumped or smeared; no tracked capture left one out. |

**How the cost was measured.** `RollingGradeBenchmarks` run on main's build and then the branch's swung with the machine's load: the
bounding box, the same code in both, read 0.47 to 0.91 ms from one run to the next while another session trained a model. So main's
`TianWen.Lib` and the branch's were loaded side by side into one process, each in its own `AssemblyLoadContext` through its own build's
dependencies, and graded the same 64 frames in alternating batches, 200 times over. The unchanged bounding box, timed the same way, read
0.995 to 1.007 of main's. (BenchmarkDotNet's out-of-process build also finds the project to build from the working directory, so a run of
another tree's binary from this checkout builds this checkout's code.)

### S2 The limb fit with the rings in its model

#1232. The fit's forward model gains the rings: each ring's brightness is free, their geometry is the ephemeris', and they are blurred with the globe
by the same kernel. The rings fix the image's orientation (their long axis is the equator), which the globe's polar limb, the only part of
the limb clear of the rings, would hold weakly.

**Rule, set before measuring (T1 for Saturn):** a Saturn rendered by S1 at 2022-10-09's geometry, through the Newtonian and the three Moffat
seeings T1 used (3 px beta 3, 6 px beta 3, 6 px beta 2), is fitted with the centre within 0.2 px, the equatorial radius within 0.5 % and the
axis within 0.2 degree: Jupiter's T1 rule, plus the axis, which the rings make measurable. On the three real Saturn captures the fit
converges, and its residual over the limb is within twice the Jupiter captures'.

**Measured (2026-10-04, `SaturnLimbFitTests`, `planetary limb`): T1 for Saturn passes, and all four real captures converge.** The capture
turned out to be at 0.302"/px, not the 0.487 first assumed: its restacked master's globe fits at 29.6 px. T1 was run at both scales:

| Seeing | Radius, 0.302"/px | Radius, 0.487"/px | Centre | Axis |
|---|---|---|---|---|
| 3 px, beta 3 | +0.04 % | +0.09 % | 0.003 px | 0.003 deg |
| 6 px, beta 3 | +0.12 % | +0.31 % | 0.006 px | 0.003 deg |
| 6 px, beta 2 | +0.42 % | -0.27 % | 0.006 px | 0.005 deg |

What the model needed beyond the rings themselves:
- **Each ring's level free, the near half over the globe, edges anti-aliased** like the limb, so the model moves smoothly with the fit.
- **Both ends of the axis tried:** the rings tell north from south, since the near half crosses the globe on the pole turned away. North came
  out right every time.
- **A start from the rings' reach** (`StartRinged`), never from the bright area, which is the rings' as much as the globe's. It reads only the
  largest connected blob: the 2022-10-09 master's bright top rows had put the start at 70 px for a globe of 19.
- **Near edge-on, a start from the globe's own reach** (#1410). Below a tilt of a few degrees the rings are a line a seeing blurs under the
  blob's quarter level, so the blob was the globe alone and the rings' reading 0.44 of it, on every capture of 2024 to 2026. Rendered at
  B -1.8 and -0.4 degrees, the fit then found a globe of 12.6 px for 32.2 (-61 %) with its axis 5.9 degrees off, and -59 % with it 51
  degrees off. The start reads the blob's reach across its long axis too (the polar radius, or the rings' minor axis past a B of about
  23 degrees) and takes it when the rings' reading falls under 0.8 of it; from there the fit holds T1's centre and axis and the radius to
  +1.1 and -1.3 %. Not T1's 0.5 %: the model drops the rings below a sin B of 0.01 while their line stays in the annulus (#1459).
- **Both shadows.** Without them the radius read +0.50 %, +3.06 % and +4.02 % at 0.487"/px. The globe's shadow on the rings was the main
  miss: with the rings made transparent, so that it alone remained, it read +5.11 %.
- **A ring's covered and shaded shares of a cell are nested, never multiplied.** A ring seen against the globe and its shadow on the globe
  share their edges when the Sun is near the observer, and the product darkened each such edge a second time.

The model's globe is still a sphere scaled to the apparent ellipse, as Jupiter's is. Drawn at the true parameters against a sharp render,
that leaves up to 4 % of the globe's brightness toward the pole at Saturn's flattening (0.098); the zonal albedo absorbs what it can.

**The real captures.** The residual is the fit's RMS over the disk's brightness:

| Capture | Globe R | Residual |
|---|---|---|
| 2021-12-16, Maksutov | 18.95 px | 0.0085 |
| 2022-08-27 LUM, Newtonian | 21.11 px | 0.0060 |
| 2022-10-09 colour, Newtonian, restacked after #1237 | 29.60 px | 0.0075 |
| 2022-10-25, EdgeHD 11 and ASI183MC | 49.25 px | 0.0058 |

Jupiter's four gallery masters read 0.0057 to 0.0094, so every Saturn is inside Jupiter's range and well within twice it. The 2021-12-16
globe was 28.1 px before the rings were modelled; the ephemeris and plate scale give 18.6. Drawn over the masters, the fitted ring edges
fall on the Cassini division and the A ring's edge. The EdgeHD capture's scale, 0.1773"/px with the header's 2.4 µm camera, puts it at
2,792 mm, the telescope's native focal length.

What reads the fit still declined Saturn (`PlanetaryLimbFit.Unmodelled`, now worded so) until it drew the rings: the sharpening (S4 lifted
it) and the de-rotation and colour alignment (S5). S4 also gave the fit's B and A rings a slope across their width: their structure, fitted
with flat levels, put the globe up to 1.1 % large.

### S3 A Saturn twin

#1233. `planetary degrade` with an S1 Saturn truth, at 2022-10-09's capture (the colour one), calibrated on that capture's statistics as R2
calibrated Jupiter's on 2022-09-03.

**Rule:** the twin's five statistics and the limb's motion and blur land within R2's bands of the real capture's.

**What the twin needed (2026-10-04, `planetary degrade --planet saturn`, the capture's first 3,000 frames, each colour plane measured
as R5a measures one).** The capture is a ZWO ASI462MC at 0.302"/px through the 10 inch Newtonian on its untracked Dobsonian, 8 bits,
4 ms, 250 frames a second; Saturn stood 66 degrees up, so the colours' dispersion is a fifth of a plane pixel. The real shifts are
replayed: the Dobsonian's drift and hand nudges are no screen's tilt, and the aligner errs by under a tenth of a pixel here, so
replaying counts little twice. Each trial found something the twin lacked:
- **The statistics read Saturn around its rings** (`PlanetaryCaptureStatistics`, `RingFootprint`): a ringed limb fit of the reference
  gives the globe and its axis, and the sky, the halo, the noise ring and the flux circle are taken past the rings as well as the
  globe (a pixel's distance is the nearer of its globe radii and its ring-plane radius over the outer ring's). Without it the globe
  read 19.8 px for 14.8 (`SaturnCaptureStatisticsTests`). A Jupiter reads bit for bit as before.
- **The level is the planet's own, not the frame's** (`PlanetaryDegrade.ShownLevelGain`): a capture's level is read inside 0.8 radii
  of a frame, through the seeing, the diffraction wing and the scatter, while the twin's render was scaled to it sharp. On a globe 15
  px in radius that light is a tenth: the first twin's disks read 0.89 to 0.91 of the real ones. The gain is read through the first
  frames' mean PSF, each PSF centred on its own centroid (a frame's level is read where its disk lies; the tilts left in read 2 %
  too much), and puts the level within 0.2 % (`AFrameShowsTheLevelMeasuredOnceTheBlursShareIsPutBack`). It applies to every twin.
- **Each colour's Minnaert k from the real limb, not OPAL's narrowband one**: OPAL's 2022 F502N is 0.65 between F467M's 0.85 and
  F631N's 0.80, and the camera's green photosites see a band 120 nm wide. The real limbs read 0.86, 0.87 and 0.82; less the fit's
  own bias on the twin, the colours take 0.85, 0.82 and 0.84.
- **A warped frame keeps its light** (`AWarpedFrameKeepsTheLightThatReachedThePupil`): the warp moves surface brightness without its
  Jacobian, so a frame's total jittered with the warp's divergence, and the twin replays the real capture's flux, so that jitter
  counted twice: the flux's quarter-second variation doubled (0.88 % against 0.38 %). One gain a frame keeps the total to 1e-5.
- **The rings carry radial structure** (`SaturnRings.Structured`): the real limb fit reads the Cassini division at 0.40 to 0.45 of the
  globe in every colour, where flat rings read 0.07. A real B ring brightens outward to the division and the A ring dims outward,
  and the fit's four flat levels put that light into the division: drawn structured it reads 0.54, flat 0.01
  (the test that pinned it, since S4 `TheFitsSlopesReadTheRingsStructure`). The structure moved the globe's fitted radius 1.3 % on the
  same render, a bias S2's real captures may carry; S4 found it there and gave the fit's B and A rings a slope.
- **Each colour's rings are its own** (`--ring-levels` takes twelve): the globe is yellower than the rings, which stand brighter over
  it in blue (B 0.72 of the globe against red's 0.61).
- **A warp short and slow**: 0.6 px RMS, as R5a's twin needed on this telescope, over 10 sensor px with a frame-to-frame correlation of
  0.97. Over 20 px at 0.9 it moved the glow at the planet's edge from frame to frame and lifted the sky's band 4 noise 1.24 to 1.51
  times the real; at 10 px and 0.97 it is 1.04 to 1.26. No twin without a warp reproduced the limb's jitter (a fit's radius moved a
  third of the real one's).

**The twin** (`--ring-levels 0.16,0.693,0.1,0.52,0.17,0.70,0.1,0.50,0.25,0.73,0.11,0.44 --bayer-k 0.85,0.82,0.84 --warp-rms 0.6
--warp-length 10 --warp-lag1 0.97`, the rest R2's calibrated twin, the real shifts replayed, 8 px alignment points four apart), on
two seeds, as twin over real:

| | Red | Green | Blue |
|---|---|---|---|
| Shift and the limb's motion | 1.000, 1.006 | 1.000, 1.005 | 1.000, 1.005 |
| Quality p5 to p95 over the median | 0.998 to 1.002 | 0.997 to 1.002 | 0.997 to 1.002 |
| Single frames' edge width, p10 to p90 | 0.97 to 1.00 | 0.95 to 0.96 | 1.00 to 1.03 |
| Disk level, Minnaert k | 1.00 to 1.02, 1.01 to 1.04 | 1.00 to 1.03, 0.99 to 1.04 | 1.01, 0.98 to 1.00 |
| Rings B, Cassini division, A | 1.00 to 1.02, 1.03 to 1.22, 1.00 | 0.98 to 1.01, 0.93 to 1.07, 0.94 to 0.99 | 1.02 to 1.03, 0.85 to 0.95, 0.97 to 0.99 |
| Noise on the disk, bands 1 to 3 | 0.92 to 1.03 | 0.91 to 1.04 | 0.92 to 1.00 |
| Noise in the sky, bands 1 to 3 | 1.02 to 1.13 | 1.01 to 1.10 | 1.00 to 1.04 |
| **Noise, band 4, sky and disk** | **1.16 to 1.26, 1.10 to 1.13** | **1.19, 1.12 to 1.14** | 1.04 to 1.11, 1.03 to 1.04 |
| Quality lag 1 (real, twin) | 0.026; 0.021, -0.003 | -0.035; 0.006, 0.027 | 0.020; 0.021, 0.038 |
| The aligner's error against the limb | 1.10 to 1.11 | 0.92 | **0.74 to 0.79** |
| The limb's radius from frame to frame | 1.02 to 1.03 | **0.77 to 0.87** | **0.62 to 0.75** |
| The mean's edge width, every frame | 0.94 to 0.98 | **0.87 to 0.88** | **0.84 to 0.85** |
| **Halo, 1.3 to 1.6 and 1.6 to 2.0 radii** | **1.12 to 1.13, 1.14 to 1.20** | **1.08 to 1.15, 1.20 to 1.23** | **1.34 to 1.35, 1.39 to 1.42** |

The warp's correlation length is bounded in both, measured in neither (at most 3 to 5 plane px), as on 2022-09-03. Two readings are
too unsteady to judge by: the limb fit's blur core moved 10 % between the seeds and the faint C ring's level 25 %, so the edge widths,
which do not, are the blur read here. The lag 1 lies within its seed spread, as R2 found it.

**The verdict, against the rule:** the shift, the quality's shape and the lag 1 match; the noise matches in bands 1 to 3 and not in
band 4 in red and green; the limb's motion matches in red and its blur in single frames in every colour. **The kill line fires on
green's and blue's means**: the real planes' limbs move from frame to frame and their aligned means blur beyond what their single frames
show (green's mean edge 1.1 px wider than its single frames', blue's 1.7, the twin's 0.7 and 1.05), while red's match. The twin's warp is one atmosphere for the three colours, so a
term that is only green's and blue's is missing; the near infrared is not it (the owner: a UV/IR cut was in the train), and the
dispersion is a fifth of a plane pixel at 66 degrees. The mid halo is too bright in every colour, most in blue, where scatter would
make it brighter rather than dimmer.

**The owner's call (2026-10-04): S4 judges on this twin**, as R2's twin went on to R3 with its sky's finest bands unmatched. Red is
read first; green's and blue's means are known to be sharper than the real ones, so a number read on them carries that.

### S4 The derived sharpening on Saturn (#1184)

The sharpening reads its gains through the globe's limb where the rings leave it clear. Outside the globe's limb, `ModelFeathered` draws the
planet's model (globe and rings) through the pupil, so the rings keep their sharpening, as a moon does (#1181). It no longer holds them at
the stack.

Found by #1329's rule 1b: at strength 2 the sharpening floored 115 to 227 pixels a channel at the sky inside the Saturn twin's rings'
footprint (#1471). They lie on the C ring, in the gap between it and the globe, and on the B and A rings' edges. There the truth is dim but
above the sky (0.04 to 0.21 of the disk's mean). Strength 1 floors a few too: 8 red and 10 green pixels, all in the gap inside the C ring.
The model in their place, where the floor held, is measured in "Where the sharpening falls below the sky (#1471)" below, and is the
default since 2026-10-11.

**Rule:** on the S3 twin, the derived sharpening's error in bands 1 to 4 inside 0.9 of the globe's radius falls to at most 0.44 of the
stack's (the calibrated Jupiter twin's 0.647 of 1.483). Its limb profile error is at most the Jupiter twin's 0.0053. The rings' radial
profile is truer than the stack's. And nothing is drawn in the sky clear of the rings.

**Measured (2026-10-04, `planetary sharpen --truth` on the S3 twin's master, 610, 530 and 460 nm; `SaturnSharpeningTests`).** The rule
as written fails on its first two numbers, and those two numbers were the wrong comparison. They are the mono Jupiter twin's, whose finest
band is derived; a colour master's finest band is held as stacked (#1187), so its band 1 caps the ratio. Read like for like against R5a's
Jupiter colour twin (uc-g4, the same build, the same fixes), the bands match or beat Jupiter's in every colour, the rings are truer and
nothing stands in the sky. The limb is 1.3 to 3 times Jupiter's:

| | Saturn twin, r / g / b | Jupiter colour twin, r / g / b |
|---|---|---|
| Bands 1 to 4, stack | 2.156 / 2.297 / 2.497 | 2.220 / 2.091 / 2.223 |
| Bands 1 to 4, sharpened (over the stack) | 1.286 / 1.295 / 1.457 (0.60 / 0.56 / 0.58) | 1.758 / 1.265 / 1.260 (0.79 / 0.60 / 0.57) |
| Limb profile error, 0.8 to 1.2 radii, stack | 0.086 / 0.098 / 0.137 | 0.041 / 0.046 / 0.060 |
| Limb profile error, sharpened | 0.022 / 0.019 / 0.020 | 0.019 / 0.014 / 0.014 |
| The same, 6 px inside the limb | 0.028 / 0.025 / 0.029 | 0.018 / 0.017 / 0.023 |
| The same, 6 px outside it | 0.013 / 0.010 / 0.006 | 0.004 / 0.004 / 0.006 |
| The rings' radial profile error, stack | 0.123 / 0.135 / 0.163 | |
| The rings', sharpened | 0.038 / 0.044 / 0.055 | |
| Past the rings' edge, most above the truth: stack, sharpened | +0.116, +0.016 / +0.131, +0.022 / +0.166, +0.011 | |

Before S4 the preset drew Saturn (the limb kept as stacked): its bands read 2.088 / 2.144 / 2.303 and its limb 0.147 / 0.141 / 0.122.
On the two real captures the derivation runs and draws no ring or halo by eye: the 2022-10-09 Newtonian colour capture, and the EdgeHD
11 capture of 2022-10-25 beside the owner's own `_post`. The 2022-10-09 colour planes still fringe at the ansae, where they were aligned
by correlation (S5).

What it took:
- **The metrics read Saturn as its globe and its rings** (`MetricDisk.Rings`, `DiskRings`). `ClearRadiiAt` is the nearer of the globe's
  radii and the ring-plane radius over the A ring's outer edge, so a metric's sky lies past both. `RingTouched` is a ring the observer sees
  within 2 px: off the globe, or across it on the near side, which faces away from the visible pole. Along the axis, where near edge-on the
  rings are a fraction of a pixel, it is decided exactly rather than read at points 2 px apart, which below a B of 2 to 4 degrees missed a
  band passing between pixel centres altogether (#1410, `RingMaskTests`). The limb's profile, its edge, the
  zonal flatten and the limb kernel's annulus skip ring-touched pixels. The moon finder takes nothing inside 1.05 of `ClearRadiiAt`; it
  had read the ansae as moons. A twin's truth is scored with its rings about the north it was drawn with
  (`PlanetaryMeasureSubCommand.WithPlanet`), and the rings' own score is `PlanetaryMetrics.RingProfileError`.
- **The sharpening keeps what is inside the globe and the rings' footprint** (`ClearRadiiAt` at most 1). Past it, `ModelFeathered` draws
  the model through the pupil, feathered in `ClearRadiiAt`'s units, and the window reaches 1.6 times the rings' outer edge.
- **The limb fit's B and A rings carry a slope across their width** (`LimbFit.RingSlopes`). This is the measurement that mattered. Outside
  the limb the sharpened twin read 4 to 6 times Jupiter's error, light the truth keeps inside. The fit had put the twin stack's globe 1.2 %
  (0.35 px) large: the B ring brightens toward the Cassini division and the A ring dims outward, and the fit's four flat levels followed
  that light by stretching the globe, since the rings scale with it. On a render the bias was +0.54 % under a 3 px seeing and +1.09 % under
  6 px, against +0.03 % and +0.37 % with the rings drawn flat; S3 had read it at 1.3 %, a bias it said the real captures may carry. With
  a slope on B and A (held in [-1, 1]; C and the division stay flat, whose slopes ran away under a 6 px seeing), the stack's globe fits
  -0.27 % and the outside error falls two to three times. T1 now draws the rings structured, as Saturn's are, and passes at +0.16 %,
  +0.41 % and +0.09 %. Drawn flat, its 6 px beta 3 case reads +0.50 %, at the rule's edge: there the A ring's slope trades with the blur's
  shape. The division no longer takes the rings' light (`TheFitsSlopesReadTheRingsStructure`).
- **The limb's edge reads true only to about 0.15 cycles a pixel on Saturn.** Its clear limb is the two polar arcs, 1 to 8 pixels in an
  edge bin where Jupiter's whole limb gives 30, so past 0.2 cycles a pixel the binned profile's own sampling decides the read (0.35 at 0.3
  on a noiseless render whose blur passes 0.001 there). A physical kernel fitted up to a reach and carried to the cutoff
  (`PlanetarySharpenOptions.EdgeReach`, `--edge-reach`) was measured and not adopted: at reaches of 0.12 to 0.3 the bands summed 4.15 to
  4.48 over the three colours, against the raw edge's 4.06. A colour master holds band 1, and the free gain fit swings as it does on
  Jupiter (5.86, 0.79, 0.80 here; 12.26, -3.20, 1.85 on the Jupiter colour twin).
- **A limb profile is compared over the same pixels, never the same radii** (`PlanetaryMetrics.LimbReachPx`). From 0.8 to 1.2 radii is
  12 px across a 30 px Saturn, nearly all of it the edge, and 19 px across a 48 px Jupiter, whose flatter bins dilute the RMS.

**Left open: Saturn's limb is 1.3 to 3 times Jupiter's.** Inside it, band 4 (8 to 16 px) carries the globe's limb darkening at this
size, and the swinging fit gave it 0.58, so the globe brightens toward the limb (+0.03 to +0.05 at 0.8 to 0.875 radii). Outside, the
model sits within 0.03 of the truth at the polar limb, where Jupiter's sits within 0.005.

#### The rings' rim as a second edge (#1256): measured, not adopted

`PlanetarySharpenOptions.RingEdge` (`planetary sharpen --ring-edge`) reads the edge off the rings' outer rim as well as the polar limb
(`PlanetaryFinestBand.RingEdge`). The rim's pixels are binned by their signed distance from it, the ring-plane radius over its gradient,
on the rim clear of the globe by 1.15 radii, and pooled bin by bin with the limb (`EdgeProfile.Pooled`).

**Rule, set before measuring:** band 2's transfer against the truth rises to at least 0.9, the band error falls, and the limb profile is no
worse. Measured 2026-10-05 on the Saturn twin's master (seed 1), against its truth:

| | Gains, bands 1 to 4 | Edge at 0.1 / 0.3 c/px | Green transfer, bands 1 to 4 | Band error r, g, b | Limb profile error r, g, b |
|---|---|---|---|---|---|
| the polar limb (today) | 1.00, 6.97, 1.03, 0.63 | 0.319 / 0.419 | 0.36, 0.86, 1.06, 0.99 | 1.29, 1.30, 1.48 | 0.022, 0.020, 0.021 |
| the limb and the rim | 1.00, 17.40, -6.98, 3.47 | 0.375 / 0.188 | 0.53, 0.85, 0.79, 1.00 | 1.59, 1.55, 1.90 | 0.029, 0.034, 0.033 |

- **Every score is worse.** The rim read far more blur at 0.3 cycles a pixel, so the gains ran wild: band 3 fell to 0.79 of the truth, and
  the band error and the limb profile both worsened.
- **The likely cause is the model, not the edge.** The truth draws the rings with radial structure (the A ring dims outward, and gaps lie
  within the read's 16 px), while the limb fit holds each ring to one level and one slope. So the model's rim is not the truth's, and an
  edge read against it is not the stack's kernel. The read itself is right: on a render through a known blur, against that render's own
  rim, it reads the blur within 0.022 at 0.1 to 0.3 cycles a pixel, as the limb does (`TheRingsRimReadsAKnownBlursTransfer`). The
  option stays as a measurement, and a ring model with the A ring's own structure is what it waits on.
- **Today's limb read is nearer the truth than the 0.76 quoted in #1251:** green's band 2 reaches 0.86 and band 3 1.06 with today's code, a
  seventh short in band 2 rather than a quarter.

### S5 De-rotation and colours moved by their limbs

#1234. With the limb fit working, Saturn takes the per-frame de-rotation (its 10.6 h day) and the colour alignment by limb fits (#1202) that
Jupiter has.

**Rule:** both read on the colour capture as they do on Jupiter's, and the de-rotation's quarters agree on north.

**Measured (2026-10-04, `SaturnDerotationTests`, `planetary stack`).** Both work on Saturn, and the north rule holds on the one capture
long enough to read it. `PlanetaryLimbFit.Unmodelled` is gone.

- **The colours are read by their ringed limbs** (`PlanetaryChannelAlignment.LimbOptionsFor` takes Saturn, and a ringed fit starts from
  the rings' reach, `StartRinged`, never the bright area). On a rendered ringed Saturn, at a colour plane's scale, both colours read
  within 0.02 px of where they were put. On the S3 twin, against its truths' dispersion, red reads 0.17 px off (correlation 0.34) and blue
  0.73 (correlation 0.69). Both readings err along the equator alone, where the rings and not the limb place a colour, and agree with
  each other. The same fit puts the sharp truths within 0.17 px of their headers, so the twin's stacked blue lies about half a pixel
  from where its truth says. That is the twin's or the stacker's, and it is left open. On the real 2022-10-09 capture the limb reads red
  at (-1.43, -1.20) and blue at (+2.00, +1.62) px, correlation (-1.39, -1.18) and (+1.77, +1.49). Its ansae keep a blue tint at the
  B ring's inner edge either way. The tint is symmetric, as no shift can be, and the C ring is bluer than the B ring.
- **The globe turns under rings that stay where they lie** (`DerotationTarget`): a pixel a ring the observer sees covers
  (`MetricDisk.RingTouched`) keeps its own value at either end, and no globe pixel reads its source from under one. A ringed Saturn
  rendered 20 minutes apart (11.4 degrees, 5.6 px at a 28 px globe's middle) goes from 0.117 to 0.003 RMS against the later render, its
  2,779 ring pixels as they lay. `FrameDerotator.TurnAtCentrePx` sizes the turn from the globe (`StartRinged`), which the bright area
  put 2.3 times too large.
  - **A seam along the band's edge in a compose (#1537): measured, a feather an option.** See "The ring band's seam in a compose"
    below.
- **North, on the EdgeHD 11 capture of 2022-10-25** (300 s, 2.8 degrees, 2.3 px at the globe's middle, so it is de-rotated unasked):
  the run's quarters stand 0.0088 apart carried with the limb fit's north and 0.0144 turned over, so the capture agrees with the rings.
  The 2022-10-09 capture (21 s) turns too little to tell, or to de-rotate.

`planetary compare` now reads another program's result as it was saved, a PNG or JPEG as well as a FITS, so a capture's `_post`
can be set beside our master. Its numbers on a display image are its own disk's, sRGB-encoded and at its own scale.

#### The ring band's seam in a compose (#1537)

**Seen** by the owner on set 7 of the 2026-10-07 Saturn (2026-10-09): a straight line along the ring band where it crosses the globe.
A compose turns the globe and leaves every pixel the rings touch where it lies, and the seam is the edge between the two.

**Measured** (2026-10-12), rules set before each arm ran (`D:/temp/tianwen-scratch/i1537/RULES.md`, with every amendment):
- **On the night**, against the same stacks composed with no turn, the step 0 to 3 px past the rings against 8 to 14 px, per 0.1 radii
  along the band: on set 7 a colour streak five to six times the control (R/G 0.24 %, B/G 0.30 %); on the deep master of sets 2 to 10 a
  luminance step of 0.94 % beside colour steps two to three times the control. #1538's relight neither made nor cured it.
- **On twins with a truth** (a ringed Saturn rendered, blurred by 2 px, 40 minutes of turn, the later carried to the earlier), RMS off
  the truth 0 to 3 px past the rings against the floor 16 to 24 px out:

| map beside the band | the turn | feathered 2 to 4 sigmas | rings read off the ansae | floor |
|---|---|---|---|---|
| featureless | 1.39 % | 0.02 % | 1.90 % | 0.88 % |
| belts, 1 % spots | 2.08 % | 0.96 % | 2.36 % | 1.47 % |
| belts, 5 % spots | 1.94 % | 4.76 % | 1.81 % | 0.89 % |

- **What causes it.** A stack is blurred, so a pixel beside the band mixes the rings' light and the globe they hide, neither of which
  turns; carried, it brings that mixture from elsewhere along the band. Its source lies within 0.26 px of its own distance from the
  rings, so a source kept at the target's distance does nothing; and 53 of the 381 pixels nearest the band have a source under it and
  are not carried at all.
- **What does not fix it.** A ring model taken out before the turn and put back after, whether the limb fit's four levels or 24 levels
  read off the ansae, moves the edge by under half a point either way, so the rings' light along the band is not the main term. A
  median over the night's stacks keeps a broad spot as if it stood still (7.7 % at 6 to 10 px on a five-stack twin).
- **What a feather does.** Kept unturned beside the band, a pixel is right only where the planet there looks the same after the turn.
  It takes the seam out of a featureless Saturn and makes a spotted one 2.5 times worse, and in the near edge-on geometry of 2026 it
  keeps 38 % of the globe inside 0.9 radii unturned and blends another 21 %.

**The owner's call (2026-10-12): the feather is an option, not the default** (`--ring-feather 2,4`, `RingFeather`, pinned both ways by
`PlanetaryRingFeatherTests`): for a nearly zonal night, where a seam would show and nothing beside the band needs turning. The
investigation's arms were prototypes and are not merged; their code is kept as patches in `D:/temp/tianwen-scratch/i1537/arms-patches/`.

### S6 Saturn's colour

#1235. The colour target from OPAL's Saturn reflectance, by #1212's route through the CIE observer. The rings take the globe's gains.

**Rule:** #1212's three rules, read on Saturn, set before measuring as they were for Jupiter.

**Measured (2026-10-04, `planetary colour --planet saturn`).** OPAL's Saturn maps for 2021 to 2025, its five visible filters (F395N,
F467M, F502N, F631N and F763M, which keeps the spectrum past F631N from being held flat), each apparition's I/F factors and Minnaert k read
from its own readme (`PlanetaryColour.ReadmeFilters`). Saturn's factors change by up to 15 % between years, so none is kept as a constant,
and Jupiter's, read the same way, give the same 2024 target as before (R/G 1.034, B/G 0.864 at 2024-12-15). Saturn's maps are filled zonally
where the rings hid the globe (`PlanetMap.FilledZonally`); the globe is rendered with its rings for the shadow they cast and read only where
they leave it clear (`MetricDisk.RingTouched`), the disk means and the latitude bands alike.

- **Rule 1 has no A to read.** OPAL publishes no true-colour composite of Saturn, and Wikipedia's was hand-adjusted in February 2026, so
  B is the target, as it became for Jupiter.
- **Rule 2 holds.** At the EdgeHD capture's geometry (2022-10-25 00:57 UTC), each apparition averaged over a rotation:

  | OPAL | R/G | B/G | (r, g) | Method uncertainty | Rotation range |
  |---|---|---|---|---|---|
  | 2021 | 1.226 | 0.627 | 0.4297, 0.3506 | 0.0038 | 11.0 % |
  | 2022 | 1.220 | 0.669 | 0.4222, 0.3461 | 0.0030 | 19.5 % |
  | 2023 | 1.217 | 0.625 | 0.4282, 0.3519 | 0.0037 | 2.9 % |
  | 2024 | 1.205 | 0.650 | 0.4222, 0.3503 | 0.0031 | 4.1 % |
  | 2025 | 1.220 | 0.659 | 0.4237, 0.3474 | 0.0033 | 2.7 % |

  The apparitions lie 0.0015 to 0.0075 apart, within 0.010, so one colour serves every capture: their mean, R/G 1.218 and B/G 0.646
  (`PlanetaryColourBalance.SaturnDiskColour`). Saturn is much warmer than Jupiter (R/G 1.034, B/G 0.861). A rotation moves a filter's
  disk mean far more than on Jupiter (up to 19.5 % against 1.8 %), and why is not measured here; the colour, a ratio of filters read
  together at each rotation, stays within rule 2 all the same.
- **The gains the two colour captures ask** (green held at one), against OPAL 2022: 2022-10-09 (ASI462MC, the S3 twin's capture) R 1.138,
  B 0.964 from R/G 1.073, B/G 0.694 as captured; 2022-10-25 (EdgeHD 11, ASI183MC) R 1.083, B 0.787 from 1.127, 0.851.
- **Rule 3 asks the saturation Jupiter's owner chose on the EdgeHD capture, and more on 2022-10-09.** The balanced master's chroma spread
  against B's, B blurred to the master:

  | Capture | Master's spread | B's, core | Ratio | B's, core and halo | Ratio |
  |---|---|---|---|---|---|
  | 2022-10-09 | 0.0048 | 0.0112 | 0.43 | 0.0111 | 0.44 |
  | 2022-10-25 | 0.0092 | 0.0129 | 0.71 | 0.0126 | 0.73 |

  A factor of 1.37 to 1.41 on the EdgeHD capture, the 1.4 the owner chose for Jupiter, and 2.3 on 2022-10-09, the night that was also
  Jupiter's dullest (0.32 to 0.43 there). So the default stays 1.4 for both planets, and `--colour-saturation` sets it.

**The balance, as adopted.** `PlanetaryColourBalance` balances a colour master of Saturn as it does Jupiter's (`DiskColourOf`): one
gain a channel takes the globe's mean, read where the rings leave it clear from the ringed limb fit, to Saturn's colour, then a saturation
of 1.4 about that colour, after the sharpening. The rings take the globe's gains. Pinned by
`PlanetaryColourTests.ASaturnsGlobeIsBalancedToSaturnsColourWhereItsRingsLeaveItClear`: a ringed Saturn through a camera's cast, its rings
three times bluer than its globe, balances to B/G 0.644 against the target's 0.646, where a read through the rings would give 1.07.
Mars and every other planet stay as captured. On the EdgeHD capture `planetary stack --planet saturn` now says "balanced to Saturn's
colour: gains R 1.081, B 0.759 over green, saturation 1.4", and the near-grey disk the camera recorded takes the warm colour its
`_post` shows (the post is a tighter crop, turned, its pole bluer).

## Mars (#1436)

The owner found the EdgeHD 11 Mars of 2022-12-10 (32,282 frames, two days after opposition) sharpened disappointingly. That was
because nothing was derived for it: the derived sharpening needs the planet's orientation at the capture's instant, and
`PhysicalEphemeris` had rotation models for Jupiter and Saturn only, so Mars took `WaveletSharpenOptions.PlanetaryDefault`, a
preset made for nothing in particular. Nothing else in the derivation is planet-specific (the limb fit fits its own Minnaert k;
the phase comes from the geometry). So Mars needed:
- **its rotation model**: the IAU WGCCRE 2015 pole and prime meridian, periodic terms included (Archinal et al. 2018, table 2),
  and its radii;
- **`planetary judge` for Mars**;
- **its own gate on the colour look**, which knows Jupiter's and Saturn's colours only. A Mars master stays as captured.

**Measured (2026-10-10), against the rules set on #1436:**
- **Rule 1:** Mars is Horizons' own at the capture's instant and at a 46-degree phase: central meridian and sub-Earth latitude
  to 0.0000 degree, the pole's angle within 0.0021, the phase within 0.0076, inside the 0.01 that Jupiter and Saturn are held to
  (`PhysicalEphemerisTests`).
- **Rule 2 (amended before the stack was read):** the limb fit converges in every colour, and the colours moved by their limbs
  lie within 0.5 px of green. Red was at (-0.07, +0.16) px, blue at (-0.12, -0.26), and the two greens 0.01 apart.
- **Rule 3: fails as written at the truth, so the owner decided.** Correlation / gain on the detail both hold, against the capture's own `_post`:

  | arm | placed | b1 | b2 | b3 | b4 | b5 |
  |---|---|---|---|---|---|---|
  | the preset, as A4 shipped it | 0.406 | .218/.029 | .481/.163 | .791/.889 | .947/2.17 | .910/2.17 |
  | the preset's gains, the new stack, one limb window | 0.474 | .239/.074 | .569/.235 | .850/.966 | .958/2.11 | .912/2.05 |
  | derived (1.00, 7.16, -0.14, 1.05), the truth | 0.801 | .768/.139 | .813/.225 | .816/.549 | .955/1.17 | .991/1.45 |
  | derived, strength 2.5 | 0.924 | .851/.401 | .913/.598 | .966/.875 | .991/1.21 | .997/1.37 |

  At the truth, the derived master is closer to the post than the preset's in bands 1, 4 and 5 and further in band 2's and band
  3's gain. At strength 2.5 it beats the preset's correlation in every band and its gain in four of five. The preset's masters
  place doubtfully on the post (0.47, 0.41). **The owner chose the derived sharpening at the truth by default** (2026-10-10), the
  same rule as Jupiter and Saturn, with the strength stops one click away.
- **De-rotation is not adopted for Mars:** not de-rotated, the stack read 0.01 to 0.02 closer to the post in every band's
  correlation than de-rotated (about 2 degrees of turn over 9 minutes). `PlanetaryBestStack.DerotationFor` gives Mars a
  de-rotation only when asked (`planetary stack --derotate`).

## The judge: a master against its capture's own stack and post

#1250. A real capture has no truth, but several carry another program's result of the same frames beside them: `<capture>_stack` (an
unsharpened stack) and `<capture>_post` (the finished picture). `tianwen planetary judge <master.fits> <reference>`
(`PlanetaryReferenceJudge`) judges a master against one of them. A reference is a display picture at its own scale, turn, mirror and tone
curve, so it is placed and matched first:

- **Placed** (`Place`): the scale from the two limb fits, then the turn searched in 2 degree steps unmirrored and mirrored, and the best
  refined in turn, scale and shift.
- **Read for placement on matching detail:** each plane is equalised by rank over its own planet, so no display curve matters, and then
  band-passed by a difference of Gaussians 1 and 4 MASTER pixels wide (the reference's widths in its own pixels), clear of the globe's limb.
  - A band-pass at each plane's own pixel scale read different scales of the planet, and the limb's edge moves under a display curve.
    Between them, a reference 1.5 times larger, turned, mirrored and through a square root was placed 1.8 % small.
  - With both handled, it is placed exactly (`PlanetaryReferenceJudgeTests`).
- **Resampled** onto the master's grid, bilinear (the reference's blur, never the master's).
- **Tone-matched** by histogram over the planet (`MatchTone`), so the band energies compare.

Each a trous band is then read on the globe inside 0.9 radii and, for Saturn, on the rings off the globe. A band gets three numbers:
- the correlation;
- the master's energy over the reference's;
- the master's gain on what both hold (the correlation times the energy ratio).

Extra energy that lowers the correlation is something the reference lacks: noise, ringing or a lattice. The disk's colour is reported
too, the reference's decoded from sRGB; a processor's curves make that approximate.

**Our stacks against the references' stacks (2026-10-05, the defaults):** equal or better in every band from 2 to 5. Shared gain and
correlation:

| Capture | Region | Band 2 | Band 3 | Band 4 | Band 5 |
|---|---|---|---|---|---|
| EdgeHD 11 Saturn 2022-10-25 | globe | 1.010 / 0.997 | 1.010 / 1.000 | 1.019 / 1.000 | 1.028 / 0.999 |
| | rings | 1.043 / 0.997 | 1.022 / 0.999 | 1.040 / 0.998 | 1.104 / 0.997 |
| 16" Meade Saturn 2023-10-10 | globe | 0.966 / 0.996 | 0.975 / 0.999 | 0.991 / 1.000 | 1.030 / 0.999 |
| | rings | 0.968 / 0.998 | 0.989 / 0.999 | 1.020 / 0.998 | 1.087 / 0.997 |
| EdgeHD 11 + ASI678MC Jupiter 2023-11-11 | globe | 1.099 / 0.989 | 1.058 / 0.998 | 1.025 / 0.999 | 1.018 / 0.999 |

Our band 1 holds 1.4 to 1.9 times the references' energy at a correlation of 0.45 to 0.62: noise their stacks do not show.

**Our sharpening against the posts: about half the posts' detail in bands 2 and 3 on the well-sampled captures** (#1251).

| Capture | Disk R (px) | Derived gains, bands 1 to 4 | Shared gain, band 2 / 3 / 4 |
|---|---|---|---|
| EdgeHD 11 Saturn, globe | 49 | 1.00, 6.49, -0.07, 1.21 | 0.91 / 1.02 / 1.03 |
| EdgeHD 11 Saturn, rings | | | 0.66 / 1.04 / 1.05 |
| 16" Meade Saturn, globe | 95 | 1.00, 5.18, 1.92, 0.72 | 0.49 / 0.66 / 0.93 |
| 16" Meade Saturn, rings | | | 0.34 / 0.70 / 0.96 |
| ASI678MC Jupiter | 239 | 1.00, 7.97, -0.65, 1.50 | 0.45 / 0.65 / 0.78 |

The pictures agree: beside its post, the 16" Saturn's sharpened master looks barely sharpened, and the Jupiter's belts and festoons are soft.
The derived gains oscillate, with a gain below one in band 4 on the 16" Saturn and a NEGATIVE one in band 3 on the Jupiter (the filter
they make does not, and the truth's own gains swing the same way: "The gains swing; the filter does not", below). The earlier
judgement that they land near the truth was made on the twins, whose disks are 40 to 60 px. Whether a post's strength is the target or the
twins' truth-optimal gains are, given a post is denoised and then sharpened further, was the owner's call (#1251): the truth by default, a
strength past it as an option ("A strength past the truth", below). The posts' colours are
their processors' choice (the EdgeHD Saturn post reads R/G 1.46, B/G 0.46 decoded, against OPAL's 1.22, 0.65).

**Bayer drizzle 1.5 on the real captures pays nothing over the demosaic.** Each demosaic master was judged against its own capture's
drizzle (`--drizzle 1.5`, everything else the defaults), the drizzle resampled down onto the demosaic's grid. The bilinear resampling
softens the drizzle a little, so read this as no more than a tie in its favour.

- **Unsharpened**, the demosaic's gain on what both hold is 1.007 to 1.044 in bands 2 to 5 on the EdgeHD Saturn, the 16" Saturn and the
  ASI678 Jupiter, at correlation 0.994 to 1.000: the drizzle holds nothing the demosaic lacks.
- **Sharpened**, the drizzle's derived gains come out weaker, and the demosaic's sharpened master holds 1.2 to 1.9 times its band 2 and
  3 energy.
- **Its cost** is the same to twice the demosaic's (the 12" SCT Jupiter 293 against 306 s, the 16" Saturn 332 against 181 s, the
  ASI676 Jupiter 1,218 against 859 s).
- So #1091's verdict stands on real captures too: drizzle works (its geometry placed at 0.6667 of a pixel, correlation 0.999) and the
  demosaic stays the colour default.

### A strength past the truth, as an option (#1251)

**The owner's call (2026-10-05):** "the ground truth is useful for getting the most out of the stack so we don't invent detail that is not
there, but yeah the usual post processing can do a bit more sharpening if possible"; asked where the extra goes, an option, the truth staying
the default. So `PlanetarySharpenOptions.Strength` (default 1) reaches `planetary stack --strength`, `planetary sharpen --strength` (a comma
list sweeps), the viewer's Best stack and the live view's Derive (`PlanetaryBestStack`), through one option.

**What a strength does.** The derived gains are fitted to a texture target with bands 2 and 3 at that many times the truth
(`PlanetaryWaveletGains.Boost`). The disk term is still fitted to the planet's own sharp model, so the limb is not pushed past its true
edge, and the finest band keeps the gain the truth gave it (as stacked on a colour master). Fitted freely, the finest band rose with the
others, 1.04 to 1.36 of the truth on the mono twins at 1.5, and it is mostly noise at 8 bits. Two things that were tried first, and why
they are not it:
- **Multiplying the derived gains of bands 2 and 3** lifted band 2's transfer only 1.22 times at 1.5, since the a trous layers overlap: a
  layer's gain is not its band's transfer, and it multiplied the oscillating gains too (a negative band 3 more negative).
- **Weighting the target by layers 2 and 3's plain share** asks too little: together they carry at most 0.84 of a frequency and about half
  at band 2's middle. The membership is twice their share of the scored layers' energy, held at one.
A preset has no truth to be past, so on it a strength multiplies its gains of bands 2 and 3 (`PlanetarySharpening.Strengthened`).

**Judged** (`i1251/rule.md` in the scratch, written before the sweep):
- **Strength 1 is today's master, byte for byte**: a real capture's sharpened master (the ASI678 Jupiter) and a twin's (calibrated), made
  by main's build and by this one, have equal data.
- **No ring below the sky** at any strength up to 3, on every twin: the undershoot read 0.0000 throughout.

**Against the posts** (`planetary judge`, the master's gain on what both hold, band 2 / 3 / 4; 1 is the post's level; the capture's own
linear master from the full-chain run, sharpened again at each strength):

| Capture | 1 | 1.5 | 2 | 2.5 | 3 | Band 2 correlation |
|---|---|---|---|---|---|---|
| EdgeHD 11 Saturn, globe | 1.18 / 0.98 / 0.98 | 1.28 / 0.96 / 0.96 | 1.29 / 0.94 / 0.95 | 1.32 / 0.93 / 0.94 | 1.34 / 0.91 / 0.92 | 0.85 falling to 0.61 |
| 16" Meade Saturn, globe | 0.48 / 0.65 / 0.93 | 0.64 / 0.82 / 0.94 | 0.79 / 0.97 / 0.95 | 0.91 / 1.08 / 0.96 | 1.00 / 1.18 / 0.97 | 0.89 to 0.93 |
| 16" Meade Saturn, rings | 0.34 / 0.69 / 0.96 | 0.43 / 0.80 / 0.98 | 0.51 / 0.90 / 1.00 | 0.59 / 0.99 / 1.03 | 0.65 / 1.08 / 1.05 | 0.85 to 0.87 |
| ASI678MC Jupiter | 0.44 / 0.65 / 0.78 | 0.64 / 0.87 / 0.89 | 0.84 / 1.08 / 0.99 | 1.02 / 1.28 / 1.09 | 1.19 / 1.47 / 1.18 | 0.88 |
| ASI224MC Jupiter | 0.60 / 0.68 / 0.76 | 0.87 / 0.93 / 0.87 | 1.13 / 1.17 / 0.97 | 1.36 / 1.38 / 1.06 | 1.57 / 1.58 / 1.14 | 0.92 |

- **The posts sit at a strength of about 1.5 to 2.5** where a gap was: the 12" Jupiter's bands 2 and 3 come within 15 % of its post at
  1.5, the ASI678 Jupiter's between 2 and 2.5, the 16" Saturn's globe at 2.5. The EdgeHD Saturn's post is already met at 1.
- **On those three the detail added is the post's too**: band 2's correlation with the post holds (0.88 to 0.93) as the strength rises.
  On the EdgeHD Saturn, already at its post, it falls (0.85 to 0.61): there a strength adds what the post does not hold.

**Against the truth** (the twins, `planetary sharpen --truth`; bands 1 to 5 transfer, the error over bands 1 to 4, the limb profile error):

| Twin | 1 | 1.5 | 2 | 3 |
|---|---|---|---|---|
| calibrated (mono) | 1.04, 1.11, 1.02, 0.99, 1.00; 0.65; 0.005 | 1.29, 1.56, 1.23, 1.01, 0.99; 1.70; 0.021 | 1.55, 2.00, 1.43, 1.03, 0.99; 2.87; 0.039 | 2.06, 2.87, 1.83, 1.08, 0.98; 5.20; 0.073 |
| nostill (mono) | 1.02, 1.03, 1.01, 0.99, 1.00; 0.28; 0.002 | 1.27, 1.44, 1.21, 1.01, 0.99; 1.28; 0.018 | 1.52, 1.85, 1.39, 1.04, 0.99; 2.37; 0.035 | 2.01, 2.64, 1.76, 1.08, 0.98; 4.52; 0.067 |
| warped (mono) | 0.97, 1.07, 1.02, 0.99, 1.00; 0.80; 0.007 | 1.19, 1.49, 1.22, 1.01, 0.99; 1.70; 0.020 | 1.41, 1.91, 1.42, 1.03, 0.99; 2.74; 0.037 | 1.84, 2.74, 1.80, 1.08, 0.98; 4.90; 0.069 |
| Saturn (colour, green) | 0.36, 0.87, 1.06, 0.99, 0.99; 1.30; 0.019 | 0.50, 1.18, 1.34, 1.00, 0.99; 1.81; 0.046 | 0.64, 1.49, 1.61, 1.01, 0.98; 2.52; 0.076 | 0.91, 2.09, 2.12, 1.02, 0.96; 4.11; 0.134 |

- **A strength of 1.5 puts band 2 at 1.4 to 1.6 times the truth and band 3 at about 1.2 to 1.3**; 2 at 1.5 to 2.0 and 1.4 to 1.6. So a
  post at 1.5 to 2.5 lies about 1.5 to 2.5 times past the truth in band 2, as the twins' first reading said.
- **Band 1 still rises** (1.04 to 1.29 on the calibrated twin at 1.5) through the layers' overlap, its own gain held.
- **Its cost is the limb**: inside it the profile moves from the truth, 0.005 to 0.02 at 1.5 and 0.04 at 2 on the mono twins (the bar a
  limb fix was judged by was 0.02). Outside it the model is drawn, so it never rings below the sky.

**The dial** (the next change): the planetary panel offers Truth, 1.5, 2 and 2.5 under the telescope's rows (`ViewerState.PlanetaryStrength`),
which the viewer's Best stack and Derive, in the viewer and the GUI's capture alike, read as they start. It is not saved, so every launch
starts at the truth. Once a Derive has run, a stop switches the dials at once (below, #1314).

### The gains swing; the filter does not (#1251)

**Measured** (2026-10-05) with `planetary sharpen`, which now prints each gain set's filter (`PlanetaryWaveletGains.Transfer`, the
layers' transfers times their gains plus the approximation after them, averaged round the ring) and, against a twin's truth, the truth's
own gains: one per scored band, fitted jointly to it inside 0.9 radii (`PlanetaryCeilings.PerBandJointOracle`, the coarser layers at one
as the derived sharpening leaves them). #1251 asked whether the derived gains' swings, a negative band 3 on the ASI678 Jupiter and a band 4
below one on the 16" Saturn, were a fault.

| Gain set | Gains, bands 1 to 4 | Filter at 0.05, 0.1, 0.15, 0.2, 0.3, 0.5 cycles a pixel | Lowest |
|---|---|---|---|
| Calibrated twin, derived | 4.54, 1.94, 1.35, 0.80 | 1.42, 2.20, 2.84, 3.40, 4.20, 4.54 | 1.00 |
| Calibrated twin, the truth's | 3.76, 1.72, 1.21, 1.05 | 1.37, 1.91, 2.42, 2.87, 3.49, 3.76 | 1.00 |
| Warped twin, derived | 9.50, -0.63, 2.04, 0.63 | 1.47, 2.15, 3.31, 5.11, 8.16, 9.49 | 0.99 |
| Warped twin, the truth's | 6.33, 0.99, 1.32, 1.01 | 1.40, 2.07, 2.97, 4.01, 5.62, 6.32 | 1.00 |
| No still layer, derived | 1.64, 1.00, 1.25, 0.89 | 1.10, 1.20, 1.26, 1.37, 1.56, 1.64 | 0.99 |
| No still layer, the truth's | 1.54, 1.04, 1.08, 1.01 | 1.07, 1.15, 1.23, 1.32, 1.48, 1.54 | 1.00 |
| Saturn twin, derived (colour) | 1.00, 6.51, 1.20, 0.58 | 1.90, 3.62, 4.04, 3.36, 1.73, 1.00 | 1.00 |
| Saturn twin, the truth's, green | 3.72, 9.54, -1.18, 1.26 | 1.73, 4.68, 6.51, 6.18, 4.49, 3.72 | 1.00 |
| Saturn twin, the truth's, red / blue | 2.38, 7.68, -0.43, 1.15 / 0.72, 13.13, -1.83, 1.42 | peaks 5.06 / 7.32 at 0.15 | 1.00 / 0.72 |
| EdgeHD 11 Saturn | 1.00, 9.99, -1.46, 1.63 | 1.68, 4.30, 5.74, 4.83, 2.19, 1.00 | 1.00 |
| 16" Meade Saturn | 1.00, 5.40, 1.65, 0.81 | 1.98, 3.26, 3.47, 2.89, 1.58, 1.00 | 1.00 |
| ASI678MC Jupiter | 1.00, 7.72, -0.63, 1.58 | 1.63, 3.54, 4.56, 3.87, 1.89, 1.00 | 1.00 |
| ASI224MC Jupiter | 1.00, 12.55, -1.47, 1.51 | 2.07, 5.48, 7.14, 5.93, 2.52, 1.00 | 1.00 |

- **The gains swing; the filter does not.** Every set, derived or the truth's, on a twin or a real capture, makes a filter that rises from
  one at the mean to a single peak (or to Nyquist on the mono twins) and falls back. None dips below one but the truth's own blue at
  Nyquist (0.72, above a colour plane's own Nyquist).
- **The truth's own gains swing the same way.** On the Saturn twin they put band 3 below zero in every colour (-0.43, -1.18, -1.83), as
  the EdgeHD Saturn and both Jupiters' derived gains do (-0.63 to -1.47). The layers overlap, so where a filter peaks between bands 2 and 3,
  a large band 2 gain overshoots band 3's middle and a negative band 3 takes it back. So the swing is not the derivation's fault, and a
  smoothness penalty on the gains would push them away from the truth's.
- **Where derived and truth differ is the filter's LEVEL.** On the mono Jupiter twins the derived filter runs 18 to 50 % over the truth's
  past 0.2 cycles a pixel (the finest band read off the edge, which is noise past about 0.3: #1140). On the Saturn twin it peaks at 4.04
  against the truth's 6.51, its finest band held as stacked (#1187), and the bands' error is 1.30 against the truth's 1.19 (green).

`AGainBelowZeroBesideALargeOneIsNoDipInTheFilter` pins the ASI678 Jupiter's set: its filter stays at one or above to Nyquist and peaks
between 0.1 and 0.2 cycles a pixel. With the owner's answer on the target (the strength above), both of #1251's questions are answered.

### The derivation moved by the limb fit's k (#1498)

**Found** while measuring #1412 F3: two stacks of the Saturn twin `sat-p5s2` that agree band for band to 0.001 (the mesh's reach at 48 px
against 24) derived gains 11.41, -1.89, 1.42 against 16.98, -4.82, 2.15 for bands 2 to 4, and their sharpened band 2 error 0.18 to 0.26
apart. A colour balance moves it as far: the balanced master is exactly the unbalanced one, gained and offset per channel (red x1.124, green
x1.000, blue x0.943, residual 1e-9), yet its gains came out 4.6 to 9.5 away.

**The cause, measured.** The kernel is the limb edge's spectrum over the sharp model's, and the sharp model's edge follows Minnaert's k: the
less the planet darkens toward the limb, the sharper the model's edge. k slides along the limb fit's flat valley with the radius and the core
(#1221): on `sat-p5s2`'s I master the fitted k is 0.67 to 0.72, where the twin was made with 0.85, 0.82, 0.84. Held at the truth, the gains'
gap under a balance falls 7 to 30 times, and the filter lands near the truth's own (3.6 to 3.9 at 0.15 cycles a pixel against 3.95; free, 6.9
to 9.3). What is left: each channel's own fit moves by 0.01 px with the channel's gain (the fit's convergence is not quite scale-free), and
the edge read past 0.2 cycles a pixel is noise (#1140), which turns that hundredth of a pixel into another kernel. Moving the window each
channel is cut from (PKW below) changed nothing.

**The arms** are oracles, the twins' own k held, to test the cause. Each is an option on `planetary sharpen` and `planetary stack`:
`--channel-limb per-channel` (each colour channel read against its own limb fit, cold-started from the shared outline), `--limb-k 0.85,0.82,0.84`
(a k held per channel, a shared fit holding their mean) and `--edge-reach 0.2` (the kernel fitted to the edge only to 0.2 cycles a pixel and
carried past it by its physics). S is today's derivation; SK the shared fit at the true k; PK each channel's fit at its own true k; PKW PK
with the window placed by the channels' own fits; SKR and PKR SK and PK with the reach at 0.2.

**Rules, set on #1498 before measuring** (rules 2 and 3 run as readings for SK and PKR after rule 1):
1. A balance moves nothing: on `sat-p5s2`'s I master, unbalanced against balanced, the largest gap in any channel's bands 2 to 4 gain at most 0.5.
2. The reach moves nothing: on all four colour twins, the D (48 px) and I (24 px) masters' sharpened error within 0.05 in bands 1 to 3.
3. It costs nothing: on the D masters, each channel's bands 1 to 4 error at most 1.02 of S's.
4. Real captures, only for an arm a capture can run (none of these).

| Arm | Rule 1: gap r / g / b (bar 0.5) | Rule 2: largest D against I (bar 0.05) | Rule 3: worst error over S's (bar 1.02) |
|---|---|---|---|
| S (today) | 4.62 / 3.65 / 9.49 | 0.262 (`sat-p5s2`) | |
| SK | 0.66 / 0.66 / 0.32 | **0.036** (`uc-g4`; `sat-p5s2` 0.029) | 1.092 (`sat-p5` blue) |
| PK | 1.32 / 0.36 / 1.71 | | |
| PKW | 1.30 / 0.34 / 1.73 | | |
| SKR | 0.39 / 1.67 / 2.48 | | |
| PKR | **0.16 / 0.06 / 0.43** | 0.144 (`sat-p5s2`) | 1.157 (`sat-p5` blue) |

- **S reproduces #1412 F3** to 0.0000 on all eight stacks, and with it the issue's own symptom: `sat-p5s2`'s D and I masters' sharpened
  error 0.262 apart.
- **SK takes the symptom out.** Rule 2 holds on every twin (0.029 on `sat-p5s2`). Rule 1 fails narrowly (0.66), since a balance still
  reweights a fit of the channels' mean (its radius 30.06 against 29.98 px). Rule 3 fails on Saturn: blue's error rises 9.2 % on `sat-p5`
  and 6.0 % on `sat-p5s2`, while red's falls 19.5 % on `sat-p5s2`. The Jupiter twins move within 3 % either way.
- **PKR is the only arm a balance does not move,** and it fails rule 2 (0.144 on `sat-p5s2`) and rule 3 (up to 15.7 % on `sat-p5`).
- So no arm holds rules 1 to 3. As set on #1498, no practical k (from what a capture carries) was tried: even the twins' own k, which no
  capture has, does not make the derivation both stable and as good.

**Where it stands.** The three switches stay options, none a default; logs and scripts are in `D:/temp/tianwen-scratch/i1498/hk/`. For
practice: **an A/B between near-identical stacks reads the unsharpened masters** (as #1412 F3 did), or holds k on both sides with
`--limb-k`, since the derivation's own swing can be larger than the change. The lever left, named on #1498 for the owner, was the radius
held from the plate scale a recording carries (#1179), which takes the radius out of the valley rather than k: tried below, and not adopted.

#### The radius held from the plate scale (#1498)

**The owner's call (2026-10-12): try it.** `--plate-scale <arcsec/px>` on `planetary sharpen` and `planetary stack`
(`PlanetarySharpenOptions.PlateScaleArcsec`) holds every limb fit the sharpening reads at the ephemeris's equatorial semi-diameter over the
plate scale (`LimbFitOptions.EquatorialRadius`, `LimbFitOptions.RadiusAt`), as `--fit-k` holds k: one stiff residual, through the coarse fit
on a binned copy too, where the held radius is a bin's fraction. In a rendered disk held right, the rest of the fit comes back as the free
fit's; held 2 % wrong, k (0.73 to 1.09 against 0.90) and the blur (1.2 to 2.5 px against 1.8) take the difference, the centre unmoved
(`AHeldRadiusIsKeptThroughTheCoarseFitAndTheCentreDoesNotMoveWithIt`).

**Rules, set on #1498 before any code or run**, #1498's own for SP (the twins' own plate scale, the one each was rendered at: 0.4981"/px for
`uc-g4` and `uc-g4s2`, 0.3036"/px for `sat-p5` and `sat-p5s2`), with a fourth for a real plate scale's error (SP+2 and SP-2, the scale 2 % high
and low, since a focal length is known only to a few percent): 1 to 3 as above; 4, SP+2 and SP-2 each meet rule 2, and on the D masters
their bands 1 to 4 error is at most 1.05 of S's. The plate scale was to be adopted wherever one is known if 1 to 4 held.

| Arm | Rule 1: gap r / g / b (bar 0.5) | Rule 2: largest D against I (bar 0.05) | Rules 3 and 4: worst error over S's |
|---|---|---|---|
| S (today, the control) | 4.62 / 3.65 / 9.49 | 0.262 (`sat-p5s2`) | |
| SP (the true radius) | 1.16 / 0.98 / 0.90 | 0.075 (`sat-p5s2`; `uc-g4s2` 0.069) | 1.075 (`uc-g4s2` blue; bar 1.02) |
| SP+2 (2 % small) | 3.80 / 5.00 / 1.75 | 0.196 (`sat-p5s2`) | 1.415 (`sat-p5s2` green; bar 1.05) |
| SP-2 (2 % large) | **0.11 / 0.07 / 0.03** | **0.024** (`uc-g4`) | 1.388 (`uc-g4s2` blue; bar 1.05) |

- **S reproduces #1412 F3 and the readings above** to 0.0000 on all eight stacks and in rule 1.
- **SP fails rules 1 to 3.** The true radius cuts a balance's gap 4 to 10 times and the D-against-I swing on `sat-p5s2` from 0.262 to 0.075,
  but k still moves with the balance (0.710 against 0.677) and the swing stays above the bar on two twins; its error is up to 5.8 % lower
  on eight channels of twelve and 3.6 to 7.5 % higher on the other four.
- **Held 2 % wrong, the sharpening is up to 41 % worse** (rule 4), so a plate scale read off a focal length and a pixel size would cost more
  than the swing it is meant to remove.
- **The one stable arm is not the true one.** At 30.09 px, 2 % above the 29.49 the Saturn twins were rendered at and where the fit settles
  with the twins' true k (29.98 to 30.06, SK above), a balance moves nothing and neither does the mesh's reach, yet the sharpening is up to
  39 % worse. Stability is not accuracy: the model's radius that makes the fit self-consistent is not the planet's, and the derived kernel
  reads the difference as blur.

**Where it stands.** As set before measuring, `--plate-scale` stays an option beside `--fit-k`, `--fit-channels` and `--edge-reach`, none a
default. No capture states a plate scale today anyway (a SER header has neither a focal length nor a pixel size). Logs and scripts:
`D:/temp/tianwen-scratch/i1498/ps/` (`run.sh`, `report.py`).

### The strength stops in the viewer (#1314)

**The owner's ask (2026-10-06)**, looking at the 12-inch SCT Jupiter at the truth, at 2 and beside its post: the extra sharpening belongs in
the viewer's panel, the four stops kept. Before this a stop only fed the NEXT Best stack (minutes) or Derive (about 35 s on a colour
master), so a press changed nothing on screen. Agreed with the owner, in two parts: **sharpening is a layer** over whatever master is on
show (the stacked view, the GUI's live capture, Best's result, a planetary master opened as a file), and **a SER's view is one switch,
Frames / Live / Best** (part 2). Rules, set before any of it was written (on #1314): (1) a stop shows what `planetary sharpen --strength`
does at it; (2) after one Derive a stop runs no derivation; (3) fitting four stops costs at most 15 % more than one; (4) the section shows
for a SER, its stacked view and a planetary master, never a deep-sky frame; (5) Best's view at a stop is the batch's master at it; (6) Save
writes what is on show; (7) switching runs no stack and no derivation, counted.

**One derivation, every stop (part 1a).** All of a derivation but the last gain fit is the same at every strength (the limb fit, the edge,
the stack's power and noise floor), so `PlanetarySharpenOptions.FitStops` fits the gains at each stop from that one reading, for
every channel (`PlanetarySharpenResult.Stops`; the dials show the first channel's). `PlanetaryBestStack.DeriveGains` hands them on
(`DerivedGains.GainsAt`, `HowAt`, the note worded as a derivation at that strength would word it), `WaveletDerivation` asks for
`PlanetarySharpening.StrengthStops` and the viewer keeps the result (`ViewerState.DerivedWaveletGains`), and a stop pressed after it puts
its gains on the dials in that frame (`ViewerState.ChooseStrength`). The panel's buttons are built from the same list. Reset, another file
and a capture's start forget it, as they forget the limb; with none a stop is only what the next Derive and Best stack take.

- **Rule 1, as part 1a can read it: a stop's gains ARE the derivation's at that strength, bit for bit**, and its note word for word
  (`OneDerivationCarriesEveryStopsGainsAsADerivationAtThatStrengthGivesThem`). The dials at those gains were measured against the batch
  in #1201 (equal outside the limb to 1e-4, within a hundredth of band error inside); the master opened as a file, read against the
  batch's own planes, is part 1b's.
- **Rule 2 holds**: after one Derive, Strength 2 puts its gains on the dials in the frame it is pressed with no derivation started, and
  the truth's stop puts the derivation's own back (`AStopChosenAfterDeriveSwitchesTheDialsAtOnceAndDerivesNothing`, DPI 1 and 1.5).
- **Rule 3 holds** (`i1314/stopcost.cs` in the scratch, the arms alternated after a warm-up, a 254 mm Newtonian), with every channel's
  stops fitted (part 1b; the first reading fitted the first channel's only):

| Master | Truth alone | Four stops | Ratio |
|---|---|---|---|
| 2022-09-03 Red, 800 x 600 mono, median of 15 | 1.63 s | 1.86 s | 1.142 |
| ASI224MC Jupiter 2022-09-10, 656 x 424 colour, median of 3 | 35.76 s | 37.69 s | 1.054 |

  A colour master's time is its colours' limb fits and balance, which the stops do not repeat; on a mono one the three extra gain fits
  are a seventh of a derivation that is mostly its limb fit, and that margin is thin: three repeats read it anywhere from 1.11 to 1.19 on
  a box another session was loading, and fifteen settle it at 1.142.

**A planetary master opened as a file gets the same layer (part 1b).** A still whose `OBJECT` names a planet
(`PlanetaryCaptureName.Named`, the rule that already opens it in `StretchMode.Planetary`) is given the stacked view's own source over
its one master (`LiveStackPreviewSource` on a `FixedMaster`, whose one frame carries the master's instant), so the dials, Derive, its
stops and the colour look have one path, not a second. It opens with its sharpening off, as the file holds it (it may be a sharpened
master already), and is shown through the layer once the sharpening is on (`ViewerState.SharpenLayerOnShow`). Its planet comes from the
header (`ViewerState.MasterPlanet`), a mono master's filter from its file's name. **A Save writes what is on show**
(`ViewerController.ShownDocument`): it always wrote the file under the layer, and in a SER's stacked view nothing at all.

- **Rule 1 holds against the batch's planes**: on a synthetic mono Jupiter master, at every stop, the planes on show equal
  `PlanetarySharpening.Sharpen` at that strength to 1.2e-6 of the disk's level inside the limb and 5e-10 outside it (the bar was 1e-4),
  the gains equal to the digit (`AMastersStopShowsWhatPlanetarySharpenWritesAtThatStrength`, DPI 1 and 1.5).
- **On a colour master it first failed, and the cause was the layer's**: it sharpened every channel with the first channel's gains,
  where the batch derives each channel's own through its own diffraction, and green read 3.0e-3 and blue 5.5e-3 of the disk's level from
  the batch inside the limb (red 7e-7; outside every channel about 1e-5). So a derivation now keeps every channel's gains at every stop
  (`GainStop.Channels`, `DerivedGains.ChannelGainsAt`), and while the dials hold the derivation's own gains at the stop on show each
  channel takes its own (`WaveletSharpenOptions.ChannelGains`, `ViewerState.BuildWaveletOptions`); dials moved by hand give every channel
  what they hold. Against the batch's order (colours onto green, sharpened per channel, balanced) every channel at every stop then
  agrees to 2.1e-6 inside the limb and 9e-10 outside (`AColourMastersStopShowsWhatTheBatchWritesInEveryChannel`). The GUI's live capture
  derives through the same `WaveletDerivation`, so its colours take the same.
- **Rule 4 holds**: the planet and telescope, the dials, Derive and the stops show for a planetary master and for none of a deep-sky
  frame's, and Best stack stays a capture's (`APlanetaryMasterGetsTheSharpeningSectionsAndADeepSkyFrameDoesNot`).
- **Rule 6 holds**: a Save with the layer on show writes the sharpened master (its float TIFF up to 0.160 of the display from the file's
  at strength 2), and once the sharpening is off writes the file as it is, the same pixels to the bit as before the layer was used
  (`ASaveWritesWhatIsOnShow`). A sharpen Derive started can still be in flight when a stop is pressed, so the tests wait for the layer to
  be idle, not for the next master, which may be the derivation's.

**A SER's view is one switch, Frames / Live / Best (part 2).** The transport's RAW / STACK toggle and the panel's Best stack button are
one `ButtonGroup` (`ViewerState.ChoosePlanetaryView`, K between Frames and Live, Shift+K for Best and again to cancel a run). Best runs the
whole capture through `PlanetaryBestStack` once, its progress on its own segment and the view under it on show until it ends, writes both
masters beside the capture as before, and shows its master behind the same layer, the capture staying open. The run fits every stop
(`PlanetaryBestStackOptions.FitStops`) and hands back the master as it sharpened it, before its colour balance, with its derivation
(`PlanetaryBestStackResult.Layer`, `BestStackLayer`), so Best needs no Derive. Each view keeps its own dials, swapped as Best comes on and
off show (`ViewerController.SwapDials`), and Best's result is kept for the capture, so switching back is instant. A live capture (the GUI's
planetary tab) has no recording to stack whole, so its switch is Frames and Live.

- **Rule 5 first failed, and the cause was the dials' ceiling**: at the truth Best matched the batch to 5e-7, at stop 1.5 it was 0.27 of the
  disk's level off inside the limb, and a colour master was off even at the truth. The derived dials (`PlanetaryBestStack.SliderOptions`)
  clamped every master at its own peak, where the derived sharpening keeps what it lifts past it (the batch reached 1.13 at 1.5 against a
  ceiling of 1, and a colour master's 1.15 at the truth). They now hold the floor and drop the ceiling. Every stop then equals what
  `planetary stack --strength` writes, every channel, to 2.8e-6 of the disk's level inside the limb and 2.6e-8 outside
  (`TheBestViewAtEachStopIsWhatPlanetaryStackWritesAtThatStrength`: mono at DPI 1 and 1.5, colour at DPI 1).
- **Rule 7 holds, counted**: Live to Best and back twice, a stop each way, starts no best stack (one, the first), publishes no live stack
  afresh and starts no derivation (`SwitchingViewsAndStopsStacksAndDerivesNothing`, DPI 1 and 1.5; the capture held at one frame, since a
  capture opens playing and a live stack following a moving playhead is stacked again by right).

### The limb's last band at strength 2 (#1329)

**Issue:** #1329. At strength 2 a few pixels at the limb sit exactly at the sky, just inside the glow drawn past it: a dotted ring under a
hard stretch. Strength 1 has none.

- **The cause:** `PlanetaryDering.Outside` floors the sharpening at the sky inside the planet's outline. At strength 2 the negative lobe of
  bands 2 and 3 takes the outline's last pixels below it.
  - On the colour Jupiter twin the floored pixels are the last pixel row (clear radii 0.994 to 1.000).
  - On Saturn they also lie past the globe's outline, inside the rings' footprint, where the band runs on.
- **The arm:** `PlanetaryLimbBand.Model` (`--limb-band model`). From 0.95 of the globe's outline to the planet's, clear of any ring, the
  sharpening is floored at the model through the pupil instead of the sky.
  - Capped at the globe's outline, it left the Saturn twin 14, 10 and 13 pixels a channel floored just past it, so the band runs on as far
    as the footprint does.
- **Rules, set on the issue before it was built.** Rule 1 was amended first, to the limb band only. The named twins are #1373's three mono
  twins and the uc-g4 colour twin.
  1. **Holds.** At strength 2 no limb-band pixel is floored at the sky:
     - the colour twin went from 21 / 16 / 0 to none;
     - the Meade 16 Saturn from 1 to none.
  2. **Fails.** At strength 1 everything outside the band is unchanged to the bit, but the bands 1 to 4 error moves by more than 0.5 % on
     three of four twins: calibrated +0.79 %, nostill +2.17 %, warped −0.26 %, uc-g4 +0.78 %.
  3. **Holds.** At strength 2 the limb profile's error within 6 px inside the limb is no worse on any twin:
     - calibrated 0.0622 to 0.0576;
     - nostill 0.0556 to 0.0500;
     - warped 0.0573 to 0.0538;
     - uc-g4 lower on all three channels.
  - 1b, new: the Saturn twin's floored pixels inside the rings' footprint were to be ring gaps, where the truth is the sky. **It fails:**
    115 to 227 a channel, none within one sky noise of the sky. That is a second fault, #1471, left out of this arm.
    - Their truth is dim, not the sky: medians 0.21 of the disk's mean on the C ring, 0.06 between it and the globe, 0.04 to 0.08 on the
      B and A rings' edges.
    - That is read with the truth moved onto the master's disk, as the truth scores read it. The twin's truth is drawn 13 to 16 px from
      where its master's limb fit puts the planet. A first reading that left it there put the floored pixels' truth near the disk's level,
      and that was wrong.
- **So the sky stays the band's floor by default, and the model is an option.** Floored at the model at every strength, the band moves a
  strength-1 sharpening it never needed to.
- **The owner (2026-10-11): the band stays an option, and #1329 closes.** Its dotted ring was the sharpening floored at the sky, and #1471's
  model under the sky, the default since that day, leaves no pixel inside the outline at the sky on any master (#1471's rule 1). The limb's
  options as a whole, made one coherent set, are #1479.

### Where the sharpening falls below the sky (#1471)

**Issue:** #1471. At strength 2 the sharpening drives Saturn's dim ring pixels past the sky, and the sky floor holds them there.
- **Where:** the C ring, the gap between it and the globe, and the B and A rings' edges, where the truth is a glow of 0.04 to 0.21 of the
  disk's mean.
- **The arm:** `PlanetaryUnderSky.Model` (`--under-sky model`). Inside the planet's outline, a pixel the sharpening drives to the sky or
  below takes the model through the pupil, the one `ModelFeathered` draws just past the outline. A pixel the sharpening leaves above the sky
  is as it was.
- It differs from #1329's `--limb-band model` in two ways: it reaches the rings' footprint, which that band leaves to the sky, and it moves
  only what the floor holds.
- **Rules,** set on the issue before the arm was built: on the Saturn twin, the Meade 16 Saturn, the uc-g4 colour twin and #1373's three
  mono twins.
  1. **Holds.** At strength 2 no pixel inside the outline is left at the sky, on any master:
     - Saturn twin 241 / 233 / 128 to none;
     - Meade 16 Saturn 78 / 35 / 0 to none;
     - colour twin 21 / 14 / 0 to none;
     - mono twins 34, 54 and 32 to none.
  2. **Fails.** At strength 1 every master is the same bits but the Saturn twin, which moves 8 red and 10 green pixels.
     - The rule took strength 1 to leave nothing at the sky, and on the Saturn twin it does: those 18 pixels, all in the gap inside the
       C ring.
     - They are exactly what moved, and they moved toward the truth: mean absolute error 0.047 to 0.008 in red, 0.043 to 0.004 in green.
  3. **Holds.** On the Saturn twin at strength 2 the footprint pixels the sky floor held move nearer the truth, with the truth moved onto
     the master's disk: mean absolute error 0.136 to 0.035, 0.135 to 0.029, 0.090 to 0.012.
  4. **Holds.** At strength 2 nothing is worse on any twin, and the bands 1 to 4 error falls by up to 1 %:
     - the limb profile's error within 6 px inside the limb falls by 0.2 to 2.3 %;
     - the Saturn twin's rings' profile error falls by 14 % in red and green, 2 % in blue.
- **By the rules as set, an option**: rule 2 failed only where strength 1 itself floored a pixel, and moved that pixel toward the truth.
- **The owner made it the default (2026-10-11):** `PlanetarySharpenOptions.UnderSky` is `Model`, and `--under-sky sky` floors at the sky as
  before (its output named `_skyfloor`). `planetary stack`, `planetary sharpen`, the viewer's Best stack and the live view's Derive all take
  it: the first three sharpen through `PlanetarySharpening`, and the live view's kept limb carries what the batch floored at
  (`PlanetaryLiveLimb`). On the unit tests' Jupiter at strength 2 the sky floor leaves 15 pixels at the sky inside the outline, and the
  batch and the live view by default none (`AtStrengthTwoNothingInsideTheOutlineIsLeftAtTheSkyInTheBatchOrTheLiveView`). #1471 and #1329
  close with it.
- **The limb's options are one question asked several ways** (`--fix` and `--limb-fix`, `--limb-band`, `--under-sky`, and `--limb-k` beside
  them, which finds the planet rather than paints it). One coherent set across `stack` and `sharpen` is #1479, below.

#### One set of limb options (#1479)

**Done** (2026-10-11, the owner: "at some stage we need to consolidate the --limb options so they are more coherent"). Four families,
each one name on every verb that takes it (`planetary stack`, `planetary sharpen`, `planetary limb`), the old spellings dropped in one
wave (everything since v9.0.1940 ships as 10.0, so no shim; the break is listed on #938):

| family | option | was |
|---|---|---|
| the limb FIT, which finds the planet | `--fit-k fitted\|opal\|<k per channel>` | `--limb-k` |
| | `--fit-channels shared\|per-channel` | `--channel-limb` |
| the edge the gains are read off | `--edge-reach <cycles>` | (unchanged) |
| | `--edge-rings` | `--ring-edge` |
| the gains' own fit | `--gains-fit free\|nonnegative\|both` | `--fit` (on `sharpen`) |
| what a limb pixel takes, which paints it | `--limb-fix <fix>` | `--fix` on `sharpen`, `--limb-fix` on `stack` |
| | `--limb-floor model\|sky\|band\|all` | `--under-sky` and `--limb-band` |

`--limb-floor` is one choice where there were two: `model` (the default) is #1471's (a pixel the sharpening drives to or below the sky
takes the planet's model), `sky` is the floor before #1471, and `band` adds #1329's model floor in the globe's last band. The fourth
combination the two switches allowed, #1329's band floor with the sky floor elsewhere, predated #1471 and is no longer offered. The record
of each measurement above keeps the option names it ran with.

### Shrinking each band against the master's own noise (#1313)

**The owner's question (2026-10-06)**, looking at the 12-inch SCT Jupiter beside its post: ours shows less of the very fine, greyish cloud
bands; do we denoise at all, and would a denoiser help? Today the only denoising is linear: the derived gains are a Wiener against the
stack's white noise floor, one gain a band for signal and noise alike. The idea measured here takes the noise out of each band first,
nonlinearly, and derives the gains after.

**Two halves give the master's own noise, band by band** (`PlanetaryStackOptions.Halves`, `planetary stack --halves`). Each frame the
master folds is folded a second time, with its own mesh, quality map and weight, into half A or B by its rank in the selection (alternate
ranks, so both halves span the same quality). Each half is finished as the master is: its colours moved by the master's own shifts, never
read again, demosaiced, and cropped to the master's rectangle (`PlanetaryStackHalves`, written as `master_*_halfA.fits` and `_halfB.fits`).
The halves then sum, weighted, to the master, so `(A - B) / 2` is the master's noise and nothing else. The design registered on #1313 had
stacked them apart and moved each onto the master by its limb; that would have read each half's registration and frame choice as noise
too, so it was changed before anything was measured (noted on the issue).

**The shrink** (`PlanetaryBandShrink`, `PlanetarySharpenOptions.ShrinkHalves`, `planetary sharpen --shrink --halves A B`): BayesShrink
(Chang, Yu and Vetterli 2000) in each a trous band of each channel's window. The noise `sigma_n` is half the halves' difference in that band,
the signal `sigma_x = sqrt(max(sigma_y^2 - sigma_n^2, 0))`, both read inside 0.9 radii, and every coefficient is soft-thresholded at
`sigma_n^2 / sigma_x` (the band's largest coefficient where `sigma_x` is 0). The gains are then derived on the shrunk window, against its own
white noise floor. Nothing in it is tuned.

**Judged by the rule registered on #1313 before any of it ran** (`planetary sharpen --truth`; A today's derived sharpening, B shrunk; the
same master, stacked `--no-crop` so it lies on the truth's grid; a colour twin's error summed over its three colours, its limb the worst
colour's):

| Twin | strength 1, bands 1 to 4, A / B | limb profile, A / B | strength 2, bands 1 to 4, A / B | limb profile, A / B |
|---|---|---|---|---|
| Jupiter, calibrated (mono) | 0.654 / 0.652 | 0.0054 / 0.0054 | 2.873 / 2.870 | 0.0388 / 0.0389 |
| Saturn, S3 (colour) | 3.884 / 3.888 | 0.0242 / 0.0245 | 5.601 / 5.600 | 0.0466 / 0.0466 |

- **Rule 1 (strength 1) fails on Saturn**, by 0.004 of 3.884, and in each colour (red 1.147 / 1.148, green 1.222 / 1.224, blue 1.515 /
  1.516). **Rule 2 (strength 2) holds** with the colours summed, by 0.001; read colour by colour, red fails it by the same 0.001. Every
  limb is within 1.05. By the verdict as registered (with the colours summed) that is an option, not a default; colour by colour, not
  adopted.
- **Why it does nothing: the twins' stacks are not noise-limited, in any band.** Their noise read off the halves, against their detail, in
  the window's units (the disk 1 above its sky):

| Master | band 1, noise / detail / threshold | band 2 | band 3 |
|---|---|---|---|
| Jupiter twin | 0.00053 / 0.0045 / 0.00006 | 0.00014 / 0.0100 / 0 | 0.00006 / 0.0257 / 0 |
| Saturn twin, green | 0.00100 / 0.0054 / 0.00018 | 0.00042 / 0.0168 / 0.00001 | 0.00027 / 0.0432 / 0 |
| ASI678MC Jupiter, green | 0.00034 / 0.0010 / 0.00012 | 0.00014 / 0.0019 / 0.00001 | 0.00009 / 0.0054 / 0 |
| 12-inch SCT Jupiter, green | 0.00053 / 0.0010 / 0.00029 | 0.00022 / 0.0024 / 0.00002 | 0.00011 / 0.0067 / 0 |

  With the detail 4 to 9 times the noise even in the finest band, BayesShrink's threshold is a quarter of the noise or less: it takes a
  sliver of band 1's real detail (Saturn's red transfer there 0.434 to 0.432, where the sharpened stack is already short of the truth) and
  leaves the gain fit nothing to use (Jupiter's finest gain 4.57 to 4.59).
- **On the two real Jupiters it takes detail the post holds, not noise** (rule 3, recorded; `planetary judge`, band 2, the master's gain on
  what both hold, and the detail correlation):

| Capture | strength 1, A / B | strength 2, A / B | correlation, A / B |
|---|---|---|---|
| ASI678MC Jupiter | 0.358 / 0.352 | 0.668 / 0.658 | 0.869 / 0.867 |
| 12-inch SCT Jupiter | 0.620 / 0.578 | 1.157 / 1.079 | 0.929 / 0.927 |

  Their finest band is noisier (detail 1.5 to 3 times the noise), so the shrink cuts more of it, and the gain fit then gives band 2 less
  (the 12-inch SCT's 13.57 to 12.43 at strength 1, 26.2 to 23.8 at 2), while the agreement with the post does not move.

**What it answers.** The fine bands the 12-inch SCT's post shows are not hidden by noise in our master: both real masters hold at least 6
times their noise in band 2 and 30 times in band 3. They are a matter of gain, which the strength option already reaches (at 2 the 12-inch
SCT's band 2 is 1.16 of its post's). The derived gains are already the Wiener this would improve on, and a per-capture learned denoiser
(the halves are Noise2Noise pairs) has as little noise to take. The halves stay, as the one reading of a master's own noise band by band.
The owner closed #1313 on this evidence (2026-10-11): `--shrink` stays an option.

### A drizzle drop under a photosite (#1092)

**The question** (R5a's follow-up): a sensor-grid Bayer drizzle with a whole-photosite drop blurs as a bilinear kernel does, losing bands 2
and 3 to a Lanczos-3 demosaic, so does a smaller drop keep drizzle's band 1 and close bands 2 and 3? The rule, registered on #1092 before it
ran, judged both seeds of R5a's colour twin (`uc-g4`, `uc-g4s2`). Each arm was stacked `--no-crop --keep 0.5 --no-colour-balance` and
sharpened as the pipeline sharpens (derived gains, the colour's finest band held), and scored against the truth: bands 1 to 4 summed over
the three colours, and each colour's limb profile.

| Arm | seed 1, stacked | sharpened | seed 2, stacked | sharpened | worst limb vs pixfrac 1 |
|---|---|---|---|---|---|
| demosaic | 6.462 | 4.242 | 6.308 | 4.585 | |
| drizzle, pixfrac 1 | 6.585 | 4.127 | 6.416 | 4.422 | 1 |
| pixfrac 0.85 | 6.577 | 4.173 | 6.406 | **5.155** | 1.43 |
| pixfrac 0.7 | 6.569 | 4.083 | 6.400 | **4.920** | 1.50 |
| pixfrac 0.5 | 6.559 | **4.013** | 6.393 | **4.411** | 1.03 |

- **Rule 1 (the drop's default) holds at 0.5**, below a whole photosite on both seeds with every limb within 1.05, and fails at 0.85 and
  0.7 on seed 2. So `PlanetaryDrizzleOptions.DefaultPixfrac` is 0.5 (`--drizzle-pixfrac`, `planetary measure --pixfrac`). No pixel of any
  colour plane went unreached at any drop (`ADrizzleAtTheDefaultDropReachesEveryPixelOfEveryColourOnTheSensorGrid` pins it on a jittered
  capture).
- **Rule 2 (#1091) now holds too**: drizzle beats the demosaic on both seeds, at 0.5 and at a whole photosite, where on 2026-10-03 it lost
  seed 1. The colour default stays the demosaic, the owner's call (2026-10-11), and #1091 is closed.
- **The issue's hypothesis is not what moved.** Unsharpened, every drop is within 0.4 % of a whole photosite's, bands 2 and 3 alike (blue
  0.742 and 0.475 at 1, 0.739 and 0.471 at 0.5): the box's sinc is a small factor beside the seeing and the registration's blur.
- **The sharpened margins are the derived gains'.** The finest-band edge reading at 0.3 cycles a pixel, which the gains are fitted through,
  moves from 0.010 to 0.116 between arms whose stacks differ by less than half a percent. On seed 2 at 0.85 it took band 2's gain from 15.0 to
  17.3 and the error up 17 %. The margins rule 1 and 2 pass by (2.8 % and 0.25 % for the drop, 5.4 % and 3.8 % for drizzle over the demosaic) lie
  inside that swing.
- **No lattice to speak of in any arm**: each plane's power at Nyquist is at most 6e-8 of its whole. Unsharpened, drizzle leaves 2,000 to
  13,000 times the demosaic's in red and blue (0.5 about twice a whole photosite's); sharpened, up to 7.5 times (red, 0.5, seed 2).

### A drizzle luminance with the demosaic's colour (#1330)

**The owner's idea** (2026-10-07): as the deep-sky colour composition makes a synthetic luminance, make one from the Bayer drizzle's planes
(sensor grid, half-photosite drop) and carry its detail into the demosaic master's sharpened colours. The planetary step is `planetary compose
luminance` (`PlanetaryComposition.Luminance`):
- each plane is put on green's scale by its disk (its mean above its sky inside 0.9 radii, clear of the rings: a planet has no stars);
- each is weighted by its noise, read over 4 px blocks of the sky past 1.3 radii, and the planes are combined by `SyntheticLuminance.Combine`;
- with `--onto`, the luminance is placed on the demosaic's disk by the two limb fits.

The luminance is then sharpened as a mono master, band 1 derived, at the weights' mean wavelength (534 to 555 nm here). The deep-sky LRGB step
(`planetary compose lrgb`) carries it into the demosaic's sharpened colours.

**The arms:** A the demosaic, B per-channel drizzle, C the drizzle's luminance in A's colours. The rules were registered on #1330 before
anything ran:
1. **Detail:** C's band error below A's and B's on every twin.
2. **Colour:** C's colour no more than 5 % further from the truth than A's.
3. **Against the posts:** C's detail correlation at least A's, at strength 1 and 2.
4. **Lattice:** C's no higher than A's.

The twins were stacked as #1092 stacked them, and A and B reproduce that table to the last digit:

| Twin | band error A | B | C | colour from the truth, A / C | lattice, A / C (worst of a channel) |
|---|---|---|---|---|---|
| Jupiter `uc-g4` | 4.242 | **4.013** | 5.320 | 0.0474 / 0.0496 | 0.007 to 0.020 / 0.54 to 0.56 % |
| Jupiter `uc-g4s2` | 4.585 | **4.411** | 6.134 | 0.0522 / **0.0564** | 0.008 to 0.023 / 0.94 to 0.99 % |
| Saturn `sat-p5` | 3.975 | 3.891 | **3.863** | 0.0200 / 0.0195 | 0.029 to 0.058 / 0.028 to 0.033 % |
| (Saturn `sat-p5s2`, recorded, not gated) | 4.055 | **3.916** | 4.004 | 0.0223 / 0.0230 | 0.028 to 0.069 / 0.040 to 0.048 % |

The real captures went through `planetary stack`'s full default chain, each judged against its post:

| Capture | detail vs the post, A | B | C | lattice, A / C |
|---|---|---|---|---|
| Jupiter, EdgeHD 11 + 678MC, strength 1 / 2 | **0.943** / **0.955** | 0.922 / 0.944 | 0.937 / 0.953 | 0.064 to 0.066 / 0.032 % |
| Saturn, Meade 16 + Uranus-C | 0.900 / 0.924 | 0.888 / 0.917 | 0.900 / 0.924 | 0.092 to 0.136 / 0.010 % |
| Jupiter, 12-inch SCT + 224MC | 0.970 / 0.968 | 0.970 / **0.972** | **0.972** / 0.971 | 0.043 to 0.057 / 0.002 % |

**Not adopted.** Rule 1 fails on both Jupiter twins (it holds on Saturn's), rule 2 on `uc-g4s2` (+8.0 %), rule 3 on the EdgeHD Jupiter at
both strengths, and rule 4 on the Jupiter twins. The step stays a verb, as the owner left it (2026-10-11, #1330 closed).
- **On the Jupiter twins the luminance's own sharpening lifts its CFA residue.**
  - Combined, the luminance carries no more lattice than the stacks (0.020 %). Sharpened as a mono master it carries 0.56 %.
  - The twins are sampled coarser than their optics resolve (cutoff 1.15 cycles a pixel), so the derived gain near Nyquist is about 28, as it
    was on a colour master's band 1 before #1187 held it.
  - The error lands in band 1: summed over the colours, C's band 1 reads 3.35 against A's 2.32, while bands 2 to 4 read 1.97 against 1.92.
- **Red takes green's detail.** Green is 72 to 93 % of the luminance on the twins and the EdgeHD Jupiter, and red's band 2 error rose from
  0.49 to 0.60 on `uc-g4`. Per-channel sharpening unmixes colour (#1295), and LRGB mixes it back.
- **The real captures go the other way on the lattice.** They are sampled finer than their optics resolve (cutoffs 0.23 to 0.53), so the gain
  near Nyquist is small, and C's lattice is half to a twentieth of A's. Its detail against the posts ties or barely moves: C's band 1
  correlates best on every capture (0.509 against 0.486 on the EdgeHD Jupiter), and band 2 gives some of it back. This is #1279's caution
  again: anything acting near the cutoff is unread on today's twins, so an oversampled twin (#1281) is what would decide the lattice half.
- **The luminance is barely cleaner than green alone.** Its noise on the sky gives 1.01 to 1.08 times the best plane's signal to noise on
  four of the five arms read, and 0.92 times on the SCT Jupiter, whose weights assume the planes' noise independent.
- **Two choices, recorded on #1330 before any result.**
  - **The weights' noise is read on the sky.** Over the whole plane, the deep-sky block noise took in the planet's structure, the more of it
    the noisier the plane: on a rendered master, blue read 0.0117 for a true 0.008 and green 0.0022 for 0.002. On the sky they read 0.0088
    and 0.0020.
  - **The luminance is sharpened at the weights' mean wavelength.**
- **The placement moved the luminance up to 2 px** on the real captures, where the two stacks' coverage crops differ by whole pixels, and
  under 0.05 px on the twins.

### A session of many files, stacked as one run (#1308)

**The owner's idea (2026-10-06):** a long capture saved as many short files can be stacked as one run, every frame carried to one instant.
The stacker could already join several SER files of one run in time order (`PlanetaryFrameSequence`) and carry every frame to the run's
middle (R6 part 2). What was missing was a way to find the runs, and a way to name one.

- **Sessions in the survey** (`PlanetaryCorpus.Sessions`, manifest version 2): two or more plain SER captures of one folder, frame size and
  colour, chained in time order while each starts within `SessionGap` (10 minutes) of the previous one's last frame. A duplicate, a
  calibration video or a synthetic capture never joins one. Over `D:/SharpCap Captures` and `D:/Astro-Unsorted` it finds eight, among them
  2022-09-29's 36 PIPP crops (540,651 frames, 46 minutes, one 6-minute break) and 2024-12-15's 17 Uranus-C files (441,558 frames).
- **A mono run is a session per filter** (#1336, manifest version 3). A filter wheel keeps every filter in one folder, a file of each in
  turn, so a chain of every file joined red, green and blue frames into one mono stack. The chain is still made over every file (the
  camera never paused; on the owner's 2026-10-07 Saturn a filter's own files are up to 21 minutes apart, the run's files seconds), then
  split by the filter each file's name says (`PlanetaryCaptureName.WavelengthNm`, mono captures only: a colour capture's name has no
  filter to say). A session with a filter is named with its wavelength (`Light 2026-10-07 1134 650 nm`), and `--session` finds the
  sessions again from the manifest's captures, so a manifest written before the split is read by the rule in force.
- **A file stacked as part of a session takes the session's north** (#1347, the owner's choice of 2026-10-08). Each file of the owner's
  2026-10-07 Saturn, stacked on its own, read its north from its own first and last quarters, inside the file's 158 seconds: 29 of 30 read 184 deg, by
  margins of 0.25 to 12.7 %, and 12:39:36 Blue read it turned over on a tie (0.02008 against 0.02009), so its frames were de-rotated
  backwards. A margin rule would have had to be set off that one failure, so none was: `planetary stack --session NAME --each-file` reads the
  session's north once, from its first and last files (`LuckyImagingStacker.ReadNorthAsync`, the stacker's own agreement over a stream of
  those two files, hours apart), and stacks each file with it (`PlanetaryDerotationOptions.North`, `--north` by hand). A given north keeps the
  limb fit's axis, which is precise, and takes of its two ways round the one nearer it; the file's quarters are not read. Read on the
  night's six sessions (each filter's run of 3 files before the refocus and of 7 after it), the sessions' norths lie between 184.0 and
  184.1 deg and each prefers its way round by 23 to 86 % (5 % was asked); all 30 files, stacked with their session's north, read within
  0.2 deg of it, and 12:39:36 Blue so stacked equals its `--turn-north-over` restack bit for bit. A session's north costs one stack of
  its first and last files, 47 to 384 s.
- **A keep sweep grades a capture file once** (#1351, the owner, 2026-10-08: a sweep over 70,000-frame sessions graded every frame for
  every arm, though a grade never depends on the keep). `planetary stack --grade-cache DIR` (`PlanetaryStackOptions.GradeCache`,
  `FrameGradeCache`) keeps each file's own grades (score, cut, elongation, brightness), keyed by the file's full path, size and last write
  time, the estimator's `CacheKey`, the layout, the region and the grading's version; what depends on the run (smeared, dim, the cut frames
  dropped) is decided again over the run, so a session reads its files' grades and a file's grades serve every session it joins. Timed on
  the 2026-10-07 green session (7 files, 70,000 frames): the first stack (25 %) wrote the grades, the second (10 %) read them in 347 s
  against 448 s for the same stack without the cache, and the two masters agree bit for bit.
- **`planetary stack --session NAME --manifest PATH`** stacks one as a run. **`--epoch`** carries it to an instant of the caller's choosing:
  a UTC time, or a capture whose best frame (`FrameGrader.BestFrameTimeAsync`, graded as the stack grades) gives it. The default stays the
  run's middle.

**Measured on 2022-09-29** (the rule on #1308, set before the run; unsharpened, `--keep 0.5`; noise and signal per band inside 0.9 radii,
the noise read off the master's halves, #1313):

| Colour | band 2 noise, session / middle file | band 3 noise | band 2 signal, session / file | band 3 signal |
|---|---|---|---|---|
| red | 0.00004 / 0.00025 | 0.00003 / 0.00015 | 1.045 | 1.027 |
| green | 0.00003 / 0.00018 | 0.00002 / 0.00010 | 1.034 | 1.020 |
| blue | 0.00005 / 0.00029 | 0.00003 / 0.00016 | 1.037 | 1.018 |

- **A session beats a file (rule 2 holds).** Its noise is 5 to 6 times lower in bands 1 to 3, as 36 times the frames should give. It keeps
  1.02 to 1.05 of the file's detail in bands 2 and 3: carrying 46 minutes of Jupiter's turn (about 35 px at the disk's middle) to one instant
  smeared none of it. The whole run stacked in 38 minutes.
- **What the de-rotation alone buys (rule 1) is not measured yet**: the same session stacked without it was stopped by the session's
  low-memory guard. It holds little: under 0.1 GB of private memory at 15,000, 30,000 and 60,000 frames. Its working set is the SER
  files, memory-mapped (602 MB each, 21.7 GB for the session), clean pages the system can drop.
- **Stacking each file and combining the stacks** is left for later: `planetary compose` takes mono stacks, so a colour session's stacks
  would first be split into their channels.
- **A night of many sets made one master is #1349**, open until there is more data to decide on (the owner, 2026-10-11). It carries #1352,
  folded into it that day: the 109-minute deep master's limb edge reads 0.346 where pairs within 17 to 20 minutes read 0.26 to 0.33, a target
  fade and a blend of positions both failed. The join by view and the join by band were then built and measured (below).

#### A night of many sets: a join weighed by view, or band by band (#1349)

**Built** (2026-10-11), two options on `planetary compose`, neither a default:
- `--viewing-weights source` (fix C, from #1352; a bare `--viewing-weights` before 2026-10-12): each de-rotated stack's pixel weighed by the cosine of its view at the source, tapered from 0.8 to
  0 at 0.9 source radii (`PlanetaryDerotation.JoinWeights`), so no stack's unturned rim enters where another stack saw the planet. The weight
  travels beside its stack as `<name>.weight.fits` (`PlanetaryComposition.WriteStack` / `ReadStack`), and the steps through files give the
  recipe's master to the bit.
- `--band-weights matched|wiener` (arm B): a filter's stacks joined a trous band by band, each band weighed by its transfer against the
  filter's sharpest stack over its noise on the sky; `wiener` rescales each band by sum(w) / sum(w T), so it keeps the sharpest stack's own
  transfer where the matched mean, sum(w T) / sum(w), sits below it (`PlanetaryBandWeights`).

**Measured**, rules set on #1349 before each ran; every master on one build, the baseline re-read on it, since #1337 and #1361 had changed the
join. The owner's 2026-10-07 Saturn, sets 2 to 10 (27 stacks), judged against set 10 as stacked (the globe inside 0.9 radii, the gain on the
shared detail), the limb's edge at 0.1 cycles a pixel read by `planetary sharpen`, band 1's sky noise beyond 2.5 radii:

| master | edge | band 1 / 2 / 3 against set 10 | sky noise R, G, B (x 1e-6) |
|---|---|---|---|
| set 10 alone | 0.312 | 1.000 / 1.000 / 1.018 | 20.4, 22.1, 18.1 |
| pairs 2+3, 5+6, 7+8, 9+10 | 0.287, 0.278, 0.276, 0.306 | 0.914 to 0.968 / 0.998 to 1.005 / 1.019 to 1.026 | 13.4 to 17.5 |
| deep, plain | 0.351 | 0.903 / 0.994 / 1.016 | 6.9, 7.2, 7.1 |
| deep, by view | 0.521 | 0.936 / 1.001 / 0.980 | 6.9, 7.2, 7.1 |
| deep, by band (matched) | 0.348 | 0.874 / 0.985 / 1.006 | 11.2, 7.2, 8.3 |
| deep, by band (Wiener) | 0.438 | 0.746 / 0.954 / 0.970 | 18.3, 12.3, 14.9 |
| deep, by view and band (matched) | 0.499 | 0.903 / 1.000 / 0.988 | 11.2, 7.2, 8.3 |
| deep, by view and band (Wiener) | 0.675 | 0.770 / 0.946 / 0.893 | 18.3, 12.3, 14.9 |

- **The join by view fails both its rules.** Its limb reads SHARPER (0.521 against the plain deep master's 0.351 and the sharpest pair's
  0.306), and band 3 falls to 0.980. Near the limb the weights hand each pixel to the stacks the turn carried there from further in, and what
  a de-rotation puts there is the albedo reprojected under the target's limb darkening, with none of the real limb's blur. The seams it was
  built against are gone, and a sharper-than-real edge has taken their place.
- **The join by band holds on the twins and fails on the night.** On three twins of one truth (r0 8.5, 6.5 and 5.0 cm), the matched join
  kept 0.439 of the truth's finest detail against plain 0.425, and the Wiener form 0.498, 95 % of the sharp stack's own 0.527, at 69 % of its
  noise. On the night every filter called set 2 the sharpest by its band 2 energy above noise: the first burst, at another gain, which joins
  scaled 1.40 times (#1337), so the test read level, not sharpness. The Wiener form then raised band 1 by 1.65 to 1.85 and lost detail.
- **No master meets the issue's rules 1 and 2 together** (at least set 10's detail, less noise). The deep masters are 3 times quieter than
  set 10 and hold 90 % of its finest detail; the pairs remain the recipe for a sharp master from a long night.

What was left: a sharpest-stack test that a gain cannot fool (the limb's edge rather than band 2's energy), and a by-view join that leaves the
limb to the stacks that saw it there. Logs: `D:/temp/tianwen-scratch/i1349b/` (`night/`, `twins/join/`, `night.sh`, `twinjoin.sh`, `wiener.sh`).

##### The two tools (2026-10-12)

**The owner's call: build them.** Both are options, and the rules were set on #1349 before the night ran.

- **The sharpest stack picked by its unturned limb.** A registration reads each stack's limb edge at 0.1 cycles a pixel
  (`PlanetaryFinestBand.StackEdge`, `ImageMeta.LimbEdge`, FITS `LIMBEDGE`, carried through the steps' files). It reads it before any turn,
  since a de-rotation carries the disk's inside to the limb with none of its blur. Every stack is read against the reference's model,
  placed at its own centre. Read against its own fit, a copy of one stack at 0.7 the gain on another sky read 1.05 against 1.16, the fit
  sliding along #1498's valley. Against one model it reads 1.1613 against 1.1616. The band join picks a filter's sharpest by it, and
  refuses a stack that no registration read.
- **`--viewing-weights limb`.** Inside the disk it weighs exactly as `source` (fix C) does. From 0.8 to 0.9 of the target's radius, each
  stack's own unturned pixel takes over from the turned samples (`PlanetaryDerotation.JoinWeights`' `leaveLimb`). In the unit test, the
  joined limb ring is the greens' own pixels to within 0.0008.

**Measured** on the same night, every master on one build, the baseline reproducing the table above to the third decimal:

| master | edge | band 1 / 2 / 3 against set 10 | sky noise R, G, B (x 1e-6) |
|---|---|---|---|
| deep, by limb view | **0.263** | **0.999 / 1.035 / 1.030** | 6.91, 7.16, 7.14 |
| deep, by band (matched), the pick by limb | 0.368 | 0.894 / 0.987 / 1.009 | 9.21, 7.03, 7.64 |
| deep, by band (Wiener), the pick by limb | 0.482 | 0.787 / 0.957 / 0.985 | 16.2, 11.9, 14.4 |
| deep, by limb view and band (matched) | 0.268 | 0.988 / 1.032 / 1.029 | 9.21, 7.03, 7.64 |
| deep, by limb view and band (Wiener) | 0.316 | 0.888 / 1.007 / 1.023 | 16.2, 11.9, 14.4 |

- **The limb view holds both its rules** (C1 and C2 as written for fix C).
  - Its limb's edge, 0.263, is under the sharpest pair's 0.306.
  - Its gains against set 10 are above the plain deep master's in every band, and its noise is the plain master's to 0.01 %.
  - It nearly meets the issue's first rule as well: band 1 holds 0.999 of set 10's finest shared detail at a third of its noise.
  - The judge reads the globe inside 0.9 radii, which takes in the 0.8 to 0.9 ring where the stacks' own unturned samples take over. Inside
    0.8 radii the weights are fix C's exactly.
- **The pick by the unturned limb holds** (P1). Red picks set 9 (0.183), green set 10 (0.232), blue set 9 (0.180), never set 2's burst.
- **The band join still fails B3, both forms**, now with the right stacks: band 1 at 0.894 matched and 0.787 Wiener. So the pick was not
  what sank it, and the limb view does more for the globe on its own.

**Where it stands.** Both tools stay options until the owner decides (#1349). Logs: `D:/temp/tianwen-scratch/i1349c/night/`.

##### The handover circle: the turn's relighting (2026-10-12)

**Seen** by the owner on the limb view's master: a darker circle inside the disk at about 0.85 radii, faint as stacked and plain once
sharpened. It is where the limb view hands over from the turned samples to each stack's own unturned limb.

**The cause is the compose's relighting of a turned sample.** A turn check, its rules set before it ran, carried each stack to the
reference's instant and set it against itself unturned: Saturn's albedo is zonal, so a perfect turn changes nothing. The error came in two
parts, each following its prediction in sign and size:
- **The sky was relit with the planet.** `PlanetaryDerotation` multiplied the whole sample by Minnaert's ratio, the sky's pedestal
  included. Over 0.5 to 0.75 radii the error tracked sky x (relight - 1), 0.5 to 0.9 % of the signal.
- **The relight had no blur.** The law relights by a sharp limb, while a stack's limb is blurred. With the sky off, the error left at
  0.85 to 0.89 radii grew to 3 to 7 % of the signal, as the blurred model's turn predicts. Relit by the stack's own model's core blur,
  it fell to 0.1 % or less.

**The fix, now the default** (`PlanetaryTurnRelight.Blurred`, `--relight`). Each stack's limb is fitted at its own instant. Its sky
(`PlanetaryMetrics.SkyLevel`) comes off before the relight and goes back on after, and the relight is the ratio its own core-blurred
globe model (`PlanetaryLimbFit.CoreBlurredModel`) makes between target and source.
- **The core blur alone**, since the fitted wing sat at its bound (half the light at 210 to 250 px), which makes the whole model a
  pedestal over the disk.
- **The globe alone, no rings in the model.** A ring model placed slightly off relit the globe beside the band: the band's
  inner-edge luminance step read 1.4 % with the rings in, 0.58 % with the old relight. The seam along the band is #1537.
- **`--relight minnaert`** keeps the relight every compose made before. The stacker's per-frame turn is unchanged: its relight is
  Minnaert's, to the bit (`PlanetaryDerotation.Resample` with no sky and no model).

**Measured**, twelve arms on the same 27 stacks, under five rules set before any arm ran (`D:/temp/tianwen-scratch/i1349d/RULES.md`):
- **C1**, the circle as stacked: the largest step of the profile against U's over 0.81 to 0.91 radii, at most 0.5 %.
- **C2**, the same sharpened, at most 1.5 %.
- **E**, the limb's edge no higher than the sharpest pair's 0.306.
- **J10, J01**, the judge's bands 1 to 3 against set 10 and set 1, each at least the plain master's.
- **N**, the sky noise within 5 % of the plain master's (every arm held it: 6.90 to 6.92, 7.13 to 7.16, 7.14 to 7.15, x 1e-6).

U, no stack turned at all, is the profile's truth.

| arm | join, relight | C1 % | C2 % | edge | J10 band 1 / 2 / 3 | J01 band 1 / 2 / 3 | rules failed |
|---|---|---|---|---|---|---|---|
| U | no turn | 0 | 0 | 0.261 | 0.951 / 1.003 / 1.024 | 0.920 / 0.983 / 1.012 | (the truth) |
| A0 | plain, Minnaert | 1.80 | 4.09 | 0.351 | 0.903 / 0.994 / 1.016 | 0.874 / 0.973 / 1.005 | C1 C2 E |
| A1 | limb view, Minnaert | 1.46 | 3.56 | 0.263 | 0.999 / 1.035 / 1.030 | 0.962 / 1.014 / 1.022 | C1 C2 |
| P | plain, sky off | 3.89 | 7.89 | 0.368 | 0.838 / 0.971 / 1.007 | 0.814 / 0.953 / 0.999 | C1 C2 E J10 J01 |
| B | plain, blurred model | 1.04 | 3.12 | 0.249 | 0.870 / 0.999 / 1.024 | 0.854 / 0.981 / 1.015 | C1 C2 J10 J01 |
| BL | limb view, blurred model | 0.85 | 1.76 | 0.213 | 0.935 / 1.032 / 1.039 | 0.913 / 1.013 / 1.030 | C1 C2 |
| W | limb view, Minnaert, handover 0.6 to 0.9 | 0.63 | 1.51 | 0.237 | 0.959 / 1.020 / 1.030 | 0.929 / 0.998 / 1.018 | C1 C2 |
| C | plain, core | 0.51 | 1.39 | 0.221 | 0.884 / 1.006 / 1.028 | 0.872 / 0.986 / 1.016 | C1 J10 J01 |
| CL | limb view, core | 0.44 | 1.31 | 0.218 | 0.928 / 1.026 / 1.038 | 0.904 / 1.004 / 1.025 | none |
| CS | source view, core | 0.45 | 0.86 | 0.223 | 0.950 / 1.027 / 1.035 | 0.921 / 1.008 / 1.026 | none |
| CSG | source view, core globe | 0.72 | 4.14 | 0.188 | 1.007 / 1.047 / 1.028 | 0.951 / 1.024 / 1.017 | C1 C2 |
| CLG | limb view, core globe | 0.40 | 1.39 | 0.222 | 0.943 / 1.023 / 1.036 | 0.916 / 1.001 / 1.024 | none |

The fix as it ships, re-read on its own build under the same rules. The limb view is CLG and reproduces it to every digit. The plain
join relit by the globe's model is a new arm, read after the investigation under its rules unchanged:

| master | C1 % | C2 % | edge | J10 band 1 / 2 / 3 | J01 band 1 / 2 / 3 | rules failed |
|---|---|---|---|---|---|---|
| plain, core globe (the new default) | 0.47 | 0.27 | 0.207 | 0.947 / 1.022 / 1.033 | 0.914 / 1.001 / 1.021 | none |
| limb view, core globe | 0.40 | 1.39 | 0.222 | 0.943 / 1.023 / 1.036 | 0.916 / 1.001 / 1.024 | none |

- **The relight takes the circle out of every join.** C1 falls from 1.80 % (plain) and 1.46 % (limb view) to 0.40 to 0.51 %, and C2
  from about 4 % to under 1.4 %, 0.27 % in the plain join. Nothing else did: neither the sky alone (P), nor the whole blurred model (B,
  BL), nor a wider handover (W).
- **Relit by the globe's model, the plain join holds every rule, and the limb view adds nothing to it.** The plain join's bands are
  above the old plain join's in every band against both sets, and within 0.004 of the limb view's either way. Its sharpened circle
  is the smallest of any arm and its limb's edge (0.207) is under the sharpest pair's. By the rule set before any arm ran ("an arm
  that fixes the plain join and holds all five makes the limb view unnecessary"), the limb view is not needed.
- **The limb view's old lead was the circle.** U with each arm's radial profile laid on it reads band 1 against set 10 at 0.951 with
  its own, 0.958 with A0's, 0.973 with A1's and 0.948 with CLG's. The judge reads a profile step inside its 0.9 radii as detail.
- **The rings in the relight's model cost the plain join that gain.** C, the same relight with the rings in the model, read band 1 at
  0.884 against set 10 and failed J10 and J01; the plain join relit by the globe alone reads 0.947. Judged against set 10 composed with
  no turn (supplementary, not a rule), the two read 0.888 and 0.953.

The limb view stays an option (the owner, 2026-10-12), now with no reading in its favour. Logs: `D:/temp/tianwen-scratch/i1349d/`
(`arms/table.txt`, `turncheck/`, `probe/`), and the shipped build's in `i1349e/` (`table.txt`).

##### The relight's limb darkening on a ringed Saturn (2026-10-12)

**Measured, #1542: on the 2026-10-07 night the fit's k is the relight's.** Found on the twins of #1537 (S5, "The ring band's seam in a
compose"): a twin rendered at k 0.85 with rings in zones fits 0.89 to 0.96, since the limb fit's four flat rings make up the zones' light
with a negative Cassini division (-0.16), a disk 0.6 % large and a higher k. A uniform ringed twin turned 22.6 degrees against itself
comes back 0.88 % off far from the rings, against #1538's uniform Jupiter's 0.089 %. Rules were set before each arm ran
(`D:/temp/tianwen-scratch/i1542/RULES.md`):
- **The relight's error against k is steep.** On the two-stack twins, about 0.17 points of error for every 0.01 of k, least at 0.86 (the
  fit's disk a little large too), not the true 0.85.
- **Two reads that do not go through the rings.** Lines of one latitude on the hemisphere the rings leave clear (the belts constant
  along each) read the twins within 0.02 (0.831 uniform, 0.853 belted). The night's own agreement (the k at which a filter's stacks,
  carried onto one of them, match it best) read 0.880 on a nine-stack twin, failing its 0.03 bound.
- **On the real night they part.** For red, green and blue: the limb fit 0.831 / 0.790 / 0.732, the night's agreement 0.837 / 0.779 /
  0.718, the latitudes 0.791 / 0.730 / 0.668 (steady to 0.006 across sets 1 to 10). Relit with the night's k, the deep master reads as
  #1538's default to within 0.03 on every rule. Relit with the latitudes' k, the handover circle comes back (1.16 % as stacked, against
  0.5 %) and band 1 falls (0.910 against set 10, from 0.947).
- **So the night confirms the fit's k for the relight,** and the twins' bias came from their own rings' zones, chosen and never measured.
  The latitude read, right on the twins, reads about 0.05 low on real stacks; its model has the blur's core only, and a real stack's wide
  wing lightens the limb, which reads as a smaller k (not measured).
- **The larger apertures read the same pattern** along latitudes, k rising from blue to red: the EdgeHD 11 Saturn of 2022-10-25 0.745 /
  0.691 / 0.615 and the 16-inch Meade of 2023-10-10 0.764 / 0.719 / 0.626, within 0.03 to 0.05 of this night's (other cameras, years
  and ring tilts).

**The owner's call (2026-10-12): record it and ship no code.** The relight keeps each stack's fitted k; the reads are kept as patches in
`D:/temp/tianwen-scratch/i1542/arms-patches/`.

### The colour look (#1273)

**Issue:** #1273. The owner, 2026-10-05, on the EdgeHD Saturn beside his own `_post`: ours is sharp, but the post has more colour
contrast, the ring whiter and the bands redder; is there a formula for a pleasant, balanced and a bit more boosted colour? And then
Jupiter too, to see what generalises. Rules were written on the issue before each reading; the readings and the amendments are there.

**What shipped** (`PlanetaryColourLook`, `PlanetaryColourReading`, `OkLab`, `tianwen planetary look`):
- **A colour reading in OKLab** (`PlanetaryColourReading.Read`): the sky off, every pixel over the interior's mean luminance; the cast (the
  mean a, b), the spread about it, the rim's colour off the cast's hue pixel by pixel, and the lit interior's chroma about grey, sorted, read
  at any quantile (`ColourReading.ChromaAt`, `QuantileGrid`). `planetary judge` prints it for the master and the post.
- **A look is a curve on each pixel's chroma about grey, its hue and lightness kept**: a pixel's gain is read off the curve at its place
  among the interior's chroma, full where it is lit (a fifth of the mean luminance up), none below a twentieth, and none from 0.95 of the
  outline (the limb and any fringe never raised). Out of gamut, a colour is pulled back toward its own. Given a cast, one gain a channel
  first takes the planet's mean to it, a white balance never faded.
- **`ColourLook.Boosted` is an S-curve the owner chose by eye**: below one through the 45th percentile (0.68 to 0.97: rings and zones
  whiter), above it from the 50th (1.04 to 1.68: belts stronger). It was the mean of four posts' chroma over our default master's at every
  quantile as the judge read them before #1407 (to 0.1 % at every quantile). Read through #1407's fix, the two Saturn posts read more
  coloured and the mean sits 3 to 10 % higher (0.78 / 1.10 / 1.51 at the 10th / 50th / 90th, against the curve's 0.73 / 1.04 / 1.46);
  the curve is kept, being the owner's pick by eye: [the reading made continuous](#the-judges-colour-reading-made-continuous-1407). The
  12-inch SCT Jupiter's PNG, first taken for a fifth post, is that capture's RAW STACK (the source thread's post #6: 656x424 at our
  master's own scale against the 120 % resized JPEG post) and is no post at all.
- **A look is a RENDERING, never a master.** `planetary look` writes the planetary preview with the look; its planes go to a FITS only on
  `--fits`, marked `CLOOK` and no longer scene-linear. The linear masters stay what is processed further, as the deep-sky chroma editing's
  ADR-4 has it (`narrowband-colour.md`: a render stage that never touches a linear master). In the viewer it is a control
  over the linear master, as the stretch and tone are: [the look in the viewer](#the-look-in-the-viewer).

**What the study found:**
- **A post is compared with the master AS SHOWN, never with its linear planes.** The planetary preview's mid-tone lift (gamma 0.75 per
  channel, `ComputePlanetaryStretchUniforms`) is written straight into an sRGB-tagged PNG, so on screen each channel goes as about the
  1.65th power of its value, and the chroma with it: our default is shown at 1.7 to 2 times the chroma its planes read
  (`PlanetaryReferenceJudge.ReadShown`, which renders the master as the preview does and reads it as a post is read). Read the study's way,
  linear against shown, every post looked MORE coloured than ours above its median, and every look built on that leaned orange beside its
  post. Shown against shown, four of the five posts carry less colour than our default, spread wider. Re-read through #1407's fix
  (`planetary judge` on the study's own masters), the first reading in brackets where it moved:

  | Post over our preview, shown | cast | p10 | p50 | p90 | chroma p90/p10, ours to post |
  |---|---|---|---|---|---|
  | Saturn, EdgeHD 11 | 0.73 (0.71) | 0.44 (0.40) | 0.67 (0.62) | 1.15 (1.10) | 2.0 to 5.3 (5.6) |
  | Saturn, Meade 16-inch | 0.50 (0.51) | 0.47 (0.40) | 0.61 (0.54) | 0.81 (0.74) | 1.7 to 2.9 (3.1) |
  | Jupiter, EdgeHD 11 + 678MC | 0.33 (0.31) | 0.39 (0.37) | 0.66 (0.62) | 0.87 (0.83) | 1.9 to 4.2 |
  | Jupiter, 12-inch SCT, JPEG | 0.24 (0.22) | 0.34 (0.28) | 0.53 (0.49) | 0.74 (0.70) | 2.0 (1.8) to 4.4 |
  | (Jupiter, 12-inch SCT, its raw stack; not re-read) | 1.69 | 1.91 | 1.70 | 1.53 | 1.8 to 1.4 |

  #1212's saturation 1.4 was judged against OPAL in linear light too; the preview shows it near twice as strong.
- **The curve is a taste the posts share, nearly one that generalises.** The leave-one-out rule (V5: the curve from the other three posts,
  within 25 % of the held-out post at the 10th, 50th and 90th percentiles of the lit chroma) was first read with the SCT Jupiter's raw stack
  averaged in as a post and failed on all four. Read with the data corrected, it lands within 25 % on three of four captures (EdgeHD
  Saturn 0.93 / 0.95 / 0.77, Meade Saturn 0.86 / 1.07 / 1.22, 678MC Jupiter 1.09 / 0.87 / 0.93) and misses the SCT Jupiter's 10th
  percentile at 1.29 (1.14, 1.20 above it): one value of twelve, so the rule fails as written. Re-read through #1407's fix, with each
  held-out curve rebuilt from the fixed readings, it lands as it did, on three of four (EdgeHD Saturn 0.88 / 0.92 / 0.75, Meade Saturn
  0.76 / 0.97 / 1.13, 678MC Jupiter 1.19 / 0.93 / 0.98), the SCT Jupiter missing at its 10th and 90th (1.41 / 1.21 / 1.25): ten values
  of twelve. The casts do differ (0.24 to 0.73 of our default as shown), so the preset leaves the tint as balanced, and the preset is the
  owner's eye, as the sharpening's strength was (#1251).
  **Check what a reference IS before reading it** (its scale against the master's, its band energy, its source's own words): an
  unsharpened one-shot-colour stack read as a post looks like a processor with an odd taste in green.
- **Found after the readings, so a hypothesis:** shown against shown, the four posts fit one formula, the chroma about its median raised to
  a power of 2.4 (2.19 to 2.59) with the median at 0.57 of ours, as read before #1407's fix and not refitted since. The corpus holds no
  other Jupiter or Saturn capture with a post to test it.
- **Two traps in the first look.** Moving each pixel's a, b away from the planet's MEAN colour pushed whatever was less tinted than the mean
  (zones, rings, the Cassini division, the pole) past grey to blue, though the spread rose as asked; the posts raise chroma about GREY. And
  a quantile map must place its pixels on the distribution it moves: dark gaps the look leaves as they were, counted in it, slid every lit
  pixel's quantile (a fit 44 % past its target on the synthetic planet), so only lit pixels are counted.

#### The judge's colour reading made continuous (#1407)

**Issue:** #1407. Found on #1398: `planetary judge`'s reading of a master as shown moved 5 % in chroma and 6.6 degrees in hue on a change
in the last bit of the master's luminance (`(r + g + b) / 3` against `r/3 + g/3 + b/3`), on the Meade 16 Saturn and the 678MC Jupiter.

- **The step was the sky level's median over NaN.** `PlanetaryColourReading.WithLuminance` gives NaN where the shown picture is black, so
  some of the sky past 2.5 radii is NaN (406 of 18,892 pixels on the Meade 16 Saturn's master), and `PlanetaryMetrics.SkyLevel` took a
  quickselect median over them. A median over values holding NaN is undefined: where the NaNs fell in the partition decided whether the
  median landed on one (read as a black sky by `SkyOrBlack`) or on a value, so a last-bit change anywhere in the picture moved the red sky
  between 0 and 0.0375 and the colour the reading subtracts with it. `SkyLevel` now reads finite pixels only, and both sums read the same
  to five places (cast 0.1006 at 84.7 degrees, spread 0.0289). Pinned by
  `PlanetaryMetricsTests.TheSkysLevelIsTheMedianOfItsFinitePixelsWhereverItsNaNsFall`.
- **What lay inside the jump:** the two Saturn posts' readings (a post is read through the same tone match, so its sky had NaNs too), the
  678MC Jupiter's master as shown, whose cast hue now agrees with its linear reading (96.5 degrees against 95.8; 85.8 before), and the SCT
  Jupiter's as shown by 2 to 3 %. The table above, `Boosted`'s mean of four posts and V5 are re-read there.
- **What did not:** the look itself and `Posted`'s values. The look reads the master's linear planes, where no pixel is NaN (Posted's
  renders are bit-identical before and after on three captures), and `Posted` was fitted on its previews' distances to the posts, outside
  the judge.
- **`Boosted` keeps its numbers.** It was the owner's pick by eye of the mean curve; read through the fix, that mean is 3 to 10 % higher at
  every quantile (most at the low end) and the same S shape. Moving the preset to it is the owner's call.

#### The look in the viewer

**Issue:** #1277. The owner: the look belongs in the viewer, a control over the linear master like the stretch and the tone, so a stack's
output stays linear and is touched up later (and in a stacking GUI). The look is applied before the stretch, in linear light, so the viewer
can derive the looked planes on the CPU from `PlanetaryColourLook.Apply` (the disk from the limb fit the Best stack already holds) and show
them through its stretch, the source kept; or carry the curve to the shader as a stage of its own, which the CPU/GPU mirror rule then asks
of both paths. Its default is the master as balanced.

**Built (2026-10-06):** a choice in the viewer's tone popover, "True colour" (the master as balanced, the default) or "Boosted" (`ViewerState.PlanetaryLook`), shown on a planet's
frame (a still whose `OBJECT` names one, or the live stacked view) and in the GUI's planetary view, whose bar offers the tone too. The look
is derived on the CPU, so no shader stage and no CPU/GPU mirror:
- **A master on show** is replaced on screen by a copy with the look, made off the render thread by `PlanetaryColourLook.OnMaster`, and
  given back by reference on "True colour" (`ViewerController.TickPlanetaryLook`). The copy is kept, so switching back is a swap, not a
  run; a new master on show drops both.
- **One routine with the verb.** `PlanetaryColourLook.Prepare` (the limb fitted for the disk, a master in the camera's colours balanced
  first) is the one `planetary look` now runs, and the viewer's look equals `Apply` over that disk to the bit.
- **The live stacked view** draws the look last on each master its Derive balanced, on the disk the limb followed
  (`LiveStackPreviewSource`, through `SetSharpen` with the dials), and shows a master that cannot take it as balanced.
- **The file stays linear.** "Save image as displayed" exports the looked rendering.

#### The posts' look, about the planet's own colour (#1305)

**Issue:** #1305. The CN-post study (2026-10-06) asked what four outside observers' posts do to their stacks' colour, and whether a look on
our master generalises. What the posts share is wider colour differences: every post widens each pixel's departure from the planet's
own mean colour, along its hue and across it (x1.35 to x2.69), and moves the mean by its own amount. SCNR's fingerprint is on none of them.
Of two candidates fitted leave one out, only C2 beat both True colour and Boosted on all four captures, held out: each pixel's saturation
s, OKLab (a, b) / L, taken to q m + p (s - m) about the interior's mean m, its lightness kept. The owner asked for it as a third look, with
a model per planet ("there's only that many of them").

**Built:** `ColourLook.Posted`, the third choice of the tone popover ("Posted") and `planetary look --posted`, resolved for the planet on
show by `ColourLook.For`. It is one routine (`PlanetaryColourLook.Apply`) for the verb, the viewer and the live view, faded at the limb and in
the dark as the curve is. Its (p, q) per planet:

| Planet | p, q | Fitted on | Held out within the planet (fitted on the other capture) | True colour | Boosted |
|---|---|---|---|---|---|
| Saturn | 2.80, 0.65 | EdgeHD 11 (0.0094), Meade 16 (0.0283) | 0.0225; 0.0324 | 0.0343; 0.0458 | 0.0370; 0.0547 |
| Jupiter | 2.95, 0.30 | 678MC (0.0092), 12-inch SCT (0.0096) | 0.0102; 0.0112 | 0.0301; 0.0282 | 0.0323; 0.0331 |

The values are median per-pixel saturation distances to the post, as shown. **The values are fitted through the routine that ships,
never ported from the study's fit.** The look works on the master's linear colours. The study fitted the colours as shown, and the
preview's stretch bends each channel on its own. Ported, the study's fit (2.15, 0.60 and 2.85, 0.25) put the Meade 16 Saturn 26 % past its
in-sample distance, failing the check set before the code was written. Refitted through `planetary look --spread --mean` (a grid, one
limb fit a capture), both planets still hold the rule. Jupiter's posts keep less of the planet's colour (q 0.30) than Saturn's (0.65).

#### A white balance read off the rings and the zones, against the owner's own posts (#1304)

**Issue:** #1304. The owner asked whether a balance that makes Saturn's ring ansae (or Jupiter's brightest quarter inside 0.8 radii)
neutral brings our master nearer the owner's own posts than the balance to OPAL. **It does not**, by the rule set on the issue (at least
4 of 6, a Saturn and a Jupiter among them): the neutral balance's cast lies nearer the post's on 3 of 6.

| Capture | Cast distance: OPAL | Neutral feature | Unbalanced (the camera's colour) |
|---|---|---|---|
| Saturn 2021-08-01 | 0.1021 | 0.0013 | 0.0004 |
| Saturn 2021-08-19 | 0.0568 | 0.0285 | 0.0045 |
| Jupiter 2021-08-14 | 0.0698 | 0.1030 | 0.0172 |
| Jupiter 2021-08-19 | 0.0374 | 0.0492 | 0.0148 |
| Jupiter 2024-12-15 | 0.0186 | 0.0167 | 0.0792 |
| Jupiter 2025-01-02 | 0.0148 | 0.0205 | 0.0793 |

**What the owner's posts do:**
- **The 2021 ASI462MC posts keep the camera's own colour:** on all four, the unbalanced master is the nearest by far. Both Saturns' rings come
  out of that camera near neutral, which is why the neutral balance also lands near on them.
- **The 2024-25 Uranus-C posts were balanced:** the camera's colour lies 0.079 away, and OPAL and a neutral-zone balance are both near, one
  ahead on each.

No balance choice follows. OPAL stays the balance, and a post in the camera's colours is what `--no-colour-balance` already makes.

### Planetary compose: a colour master from mono stacks

**Issue:** #1278. A mono camera's night is a stack per filter, minutes apart: R, G and B (and IR or L) each a capture of its own, the
planet turned between them. The owner (2026-10-05) offered such a set, another observer's 16 AutoStakkert 4 stacks of Saturn on
2026-09-01 (R, G, B and IR in four runs, 07:04 to 07:28 UTC, 16-bit TIFF, the videos not with them), and asked for it as the planetary
twin of the deep-sky composition (`ColourComposition`, `image combine`, #874): every step its own verb on one routine, and a recipe that
runs them in order with nothing between them a file would not carry.

- **The steps.** Each stack de-rotated to one instant through the spheroid (`PlanetaryDerotation`; a stack's instant from its WinJUPOS-style
  name, `2026-09-01-0706_4` being 07:06.4 UTC, or its header); each channel's limb fitted and moved onto the reference's
  (`PlanetaryLimbFit`, as `PlanetaryChannelAlignment` moves a colour master's planes); R, G and B joined into one master, an IR or L stack
  optionally as its luminance through the deep-sky LRGB step (`LuminanceDetail`); then the planetary chain as a colour master takes it:
  sharpened (`PlanetarySharpening`, a telescope given or the default), balanced to the planet's colour (`PlanetaryColourBalance`), and the
  colour look as a rendering (#1273, #1277).
- **What it must not assume.** North comes from agreement, never one limb fit (R6), and stacks of different filters show different
  detail, so the agreement is read on what they share. A stack another program wrote is the reference's (its own kernel and keep), so it is
  judged as an input, never against our stack of the same frames.

**Built (2026-10-06): `PlanetaryComposition`, `tianwen planetary compose`** (the recipe) **with its steps `ingest`, `register`,
`derotate` and `join`**, each a verb of its own through FITS files on the same routine. `PlanetaryCompositionTests` runs them one by one
against the recipe and they agree to the bit.
- **Ingest** labels a stack with its planet, instant and filter, from its header or its WinJUPOS-style name
  (`PlanetaryCaptureName.Instant`: `2026-09-01-0706_4` is 07:06:24 UTC, the capture's middle). The labels travel in the FITS (`OBJECT`,
  `DATE-OBS` with `EXPTIME` 0, `FILTER`), and an IR-pass or L stack is the luminance.
- **Register** fits each stack's limb at its own instant (Saturn's rings in the model) and moves the stack so its disk's centre lands on
  the reference's, by the stacks' own clamped Lanczos-3 (`PlanetaryChannelAlignment.Moved`). The reference is the green stack nearest the
  colours' middle. **Register before de-rotating**: `PlanetaryDerotation.Derotate` resamples only inside 0.9 radii and leaves the limb,
  the rings and the sky where they were, so it can only turn a disk already in place, never move one.
- **Derotate** carries every stack to the reference's instant on its disk. North is decided by agreement between the two stacks of ONE
  filter the planet turned most between (`PlanetaryDerotation.AgreementBothWays`, the routine the stacker's own north decision now
  calls), since stacks of one filter show the same detail.
- **Join** averages each filter's stacks, makes red, green and blue one colour master, and writes the luminance beside it. **It averages
  each pixel over the stacks that reach it** (#1361): one night's stacks differ in size by a row or two, each cropped to where its own
  frames reached (#1300), so a stack moved onto the reference's grid reaches none of a strip at its edge. Register marks that strip NaN,
  the step files carry it, and a pixel no stack of a filter reaches reads 0, as a stack reads where no folded frame reached (#1319).
  Averaged in as zero, the strip read half the sky: on the owner's 2026-10-07 sets 7 and 8, 501 green pixels sat at 0.500 of the sky,
  and the true-colour look's black point fell to half the sky and drew it grey (18 of 255). Read the stacks that reach, the strip is the
  sky and the look's sky is black.
- **A filter's stacks are joined on one scale, weighted by their noise** (#1337, `PlanetaryComposition.JoinFilter`). A night's settings
  can change between bursts: the owner's 2026-10-07 Saturn ran burst 1 at gain 1620, 15.625 ms and black level 11, and bursts 2 to 10
  at 2252, 15.0 ms and 17. Each stack is put on its filter's median-level stack by the disk, its level above its own sky (the mean
  inside 0.9 radii, rings left out) taken to that stack's and its sky to that stack's sky, then the mean is weighted by each stack's
  inverse block noise on that scale (sky past 1.3 radii); a filter of one stack is taken as it is, and the join says every stack's scale
  and weight. Read against rules set on #1337 before it ran (each channel's level above its sky, and its sky's 4 px block noise):
  - On bursts 2 to 10 (one setting), against the plain mean: the level within 0.6 %, the block noise +0.03 / -8.7 / -8.4 % (R, G, B).
  - Burst 1 added (bursts 1 to 10), against bursts 2 to 10: the level within 0.6 %, the block noise -1.3 / -6.6 / -0.4 %. The plain
    mean of the same 30 stacks sat 3.0 % low in every channel, on a sky of 0.0628 against 0.0651.
  - Burst 1's three stacks read scales 1.400, 1.401 and 1.413, one setting changed for all three filters; their weights 3 to 5 %.

  A first reader took the sky's pixel-to-pixel noise, not the block noise the rule named; on it the plain-to-weighted noise rose 1.7 to
  4.0 % on bursts 2 to 10. A stack's sky is a resampled plane, whose neighbours correlate, so the block reading is the measure.
- **The 2026-09-01 Saturn set** (16 AutoStakkert stacks, four runs of R, G, B and IR over 24 minutes):
  - Every limb fitted, the radii from 165.6 to 166.4 px.
  - The moves were all under a pixel, blue's 0.6 px the atmosphere's dispersion, since AutoStakkert had centred each stack.
  - North was decided on two blue stacks 7.8 degrees apart: RMS apart 0.0094 as fitted against 0.0306 turned over.
  - The master then takes the colour master's chain unchanged (`planetary sharpen`, `planetary look`).
- **The luminance, an option** (`planetary compose --lrgb`, the step verb `lrgb`, `PlanetaryComposition.WithLuminance`): the IR or
  L stacks' detail carried into each colour plane by the deep-sky LRGB step (`LuminanceDetail`), unchanged. Read on the 2026-09-01
  Saturn by a rule written first (`ReadLuminance`):
  - The deep-sky scale, a fit over the whole frame, lies within 10 % of the disk's level ratio for every channel (1.003, 0.973 and
    0.926 of it), so it serves a planet as is.
  - The disk's colour moved 0.0000 in chromaticity, and the detail follows the IR at 0.96 or better in bands 1 to 4.
  - The globe gains a little detail: relative to the disk level, the IR's bands 2 and 3 read 0.0028 and 0.0083 against the colours'
    own 0.0025 and 0.0078.
  - The rings come out softer: a thin feature like the Cassini division blurs with the wavelength's diffraction, and 750 nm is 1.4
    times blue's. So the luminance is never the default; whether IR's detail is wanted is the owner's eye.

#### The composed master balanced to the planet's colour (#1580)

`planetary stack` balanced every colour master of Jupiter or Saturn to the planet's own colour; compose did not, so a mono capture's
master kept the colour its filters gave it, and the owner's 254 mm Saturn of 2026-10-07 rendered salmon-pink wherever it was shown
without a look (which balances by itself). Compose's one writer now balances it by the same routine (`PlanetaryComposition.BalancedToPlanet`
over `PlanetaryColourBalance.For`: the planet off OBJECT, the instant off DATE-OBS, the gains alone, since filters have no CFA matrix),
writes the CBAL cards, and skips a master a balance already touched, so the lrgb step does not balance twice; `--no-colour-balance` on
compose, join and lrgb leaves it as the filters gave it. On that night's sets 9 and 10 the joined master's preview went from a disk of
R/G 1.455 and B/G 0.930 to 1.138 and 0.720, by gains R 0.739 and B 0.731 over green: the gains the Boosted look had been applying itself
(0.745, 0.728).

### Contrast-adaptive deconvolution (Kolivas's PlanetaryTools)

**Issue:** #1279. The thread our outside captures come from (Cloudy Nights, "The Planetary Imaging Free SER File Thread", saved by the
owner on 2026-10-05) has a Saturn of 2026-06-14 "processed in The Gimp using my wavelet sharpen & adaptive deconvolution plugins", its
6-minute SER and its stacks shared. The plugins are Con Kolivas's `PlanetaryTools` (GPL-3.0; GIMP 3 and a standalone app), whose
suggested order for a stacked image is wavelet sharpen, a plain deconvolution, de-rotation if wanted, wavelet denoise, then the adaptive
deconvolution: Richardson-Lucy whose strength follows the local contrast (a low-contrast area takes less before its noise shows), on
OKLab luminance so colour noise is not sharpened (its `AdaptiveSharpen`, unlicensed, is the same method standalone). R7 and R8 measured
Richardson-Lucy, Wiener and wavelet gains against the twins' truth, so the question is narrow: does a contrast-dependent strength,
applied after `PlanetarySharpening`, take a twin closer to its truth, and a capture closer to its post, than the derived gains and the
strength option (#1251) alone? Licences: both read for the method only, never copied (ADR-2 of `narrowband-colour.md`); a released
binary may be run as a reference, as torchmfbd was.

**Measured (2026-10-06), by the rules written on #1279 before each reading** (`PlanetaryFinishing`, `planetary sharpen --finish`):
- **B, the contrast-adaptive weighting, is not kept.** At matched noise (the stack's flattest fifth of the interior) it overshoots
  wherever the contrast is: band 1 at 1.33 to 1.37 of the truth on the mono twins against today's 0.97 to 1.04, the band error over
  bands 1 to 4 doubled on every twin (0.647 to 1.564 on the calibrated, 1.286 to 2.006 on the Saturn twin's red) and the limb profile
  error three to four times. The derived gains are already near the truth, and moving their strength to where the contrast is only
  overshoots there. Kolivas's own step after our sharpening sharpens twice (band 1 at 2.5 to 2.6 of the truth): his tool expects a stack
  sharpened lightly first, so it is read as a reference only. Both stay as `--finish adaptive` and `--finish kolivas`, measured and not
  adopted.
- **A, the low-pass at the pupil's cutoff, ships as an option, and stays one** (`--finish cutoff`, `PlanetaryFinish.Cutoff`). On the
  four real captures with a post it raised band 1's correlation with the post (0.492 to 0.550, 0.645 to 0.705, 0.473 to 0.487, 0.549 to
  0.606) and left the detail both hold (band 1's shared gain within 2 %) and bands 2 to 4 unchanged: A2 holds. It changed nothing on the
  undersampled twins, and on the one oversampled twin (#1281, below) it took 12 % of red's band error and 2 to 4 % of green's and blue's,
  where A1 asks 5 % on every colour: not the default.
- **Every twin is sampled coarser than its optics resolve; the outside captures are sampled finer.** The cutoff `p / (lambda N)` lies
  past Nyquist on every twin (0.943 cycles a pixel on the calibrated Jupiter twin, 0.61 to 0.81 on the Saturn twin's colours) and inside
  it on the four outside captures (0.23 to 0.53) and on two of the owner's five Jupiters (2021-12-16, 2025-01-02). The sharpening now
  reports each channel's cutoff (`PlanetarySharpenResult.Cutoffs`). Anything that acts near the cutoff was unread on those twins until
  one was made at an oversampled capture's scale (#1281, below).

#### The oversampled twin (#1281)

- **What it is.** The 2023-11-11 EdgeHD 11 + ASI678MC Jupiter (f/14, cutoffs 0.229, 0.264 and 0.304 cycles a pixel), made through its
  own pupil (`planetary degrade --aperture-mm 280 --obstruction 0.375`) at 2,600 frames, the most a colour twin of 640 x 640 held then (its
  frames sat in one array of at most 2 GiB; since #2124 a colour twin's frames are written as its three colours finish them, so it has
  no such cap, `--no-measure` makes the capture and its truths and stops before the three measurements of the twin, and
  `--limb-frames` sets how many single frames the real capture's limb is fitted on). Eleven trials at 300 frames met the real capture's limb motion and each colour's
  single-frame blur within 10 %, which took a still layer of 3.6 cm at a 0.12 m outer scale and a static defocus a colour
  (`--bayer-defocus-nm 99,78,83`): red's single frames read 1.37 times as blurred as green's, which no air shared by the colours gives.
- **Read on the cutoff low-pass, two seeds** (`planetary sharpen --finish none,cutoff` against the truth, bands 1 to 4): red -11.5 and
  -11.8 %, green -3.8 and -4.1 %, blue -2.4 and -2.3 %, the limb profile untouched. What it takes is band 1, as on the real captures.
- **Its calibration does not carry from 300 frames to 2,600.** The real capture's single-frame limb edge is 0.3 px wider over its first
  87 s than over its first 10 s and the twin's is not, so at 2,600 frames the twin's single frames read 0.87 to 0.93 of the real's edge
  width and its limb moves 1.29 times as far (1.02 at 300). **A twin that stands in for a long capture is calibrated at that capture's
  length.** Its master is also 1.44 times noisier than the real one's (2,600 frames of 5,392), which favours a low-pass, while its
  sharper frames lower the derived gains, which does the reverse; how far either moves the reading was not measured.
- **Read the limb's edge width, not its fitted blur sigma**, when comparing a colour's frames: the core sigma trades with the fitted
  halo, and between 300 and 2,600 frames the real capture's red sigma fell from 3.29 to 2.53 px while its edge widened 7.07 to 7.39.
- **Two tools changed on the way.** A twin's master stacked with `--truth` keeps the frames' full grid: cropped to its coverage (#1300)
  it was off the truth's grid and nothing was scored. And the saved statistics are parsed whole (`PlanetaryCaptureStatistics.TryLoadAsync`):
  read through a stream, a 2,600-frame file failed at a buffer boundary inside a frame limb that the same bytes parse through (#1356).
- **C, Kolivas's FFT denoise, is not kept** (`--finish wiener`, `PlanetaryFinishing.WienerLowPass`: a smootherstep low-pass fitted to
  the sharpened window's Wiener target, the noise being the stack's white floor carried through the sharpening's transfer). The derived
  gains are already fitted to the Wiener deconvolution target, so a second Wiener after them shrinks the same noise twice, as predicted
  before it ran:
  - On the twins no band error fell by the 5 % asked: the calibrated twin 0.647 to 0.665, without the still layer 0.280 to 0.350, the
    Saturn twin's blue 1.457 to 1.484. The warped twin came closest (0.801 to 0.765). The limb profile error grew 8 to 20 % wherever the
    cut acted.
  - On the captures with a post the fitted cut starts at 0.08 to 0.14 cycles a pixel, well inside the pupil's cutoff, and three captures
    of four lost more than 0.02 of a band's correlation with the post (the EdgeHD Saturn's band 1 0.549 to 0.512).

#### The camera's own colour matrix (#1279, rule E)

**Issues:** #1279; a camera whose sensor has no QE curve, #1525 (the IMX224 of the ASI224MC) and #1526 (the IMX678 of the ASI678MC).

- **E, the camera's own colour matrix before the balance (Kolivas's per-sensor crosstalk matrices), holds, and is the default since the
  owner's call of 2026-10-12** (`planetary colour --camera` measures it; `PlanetaryColourBalance.GainsThrough`, `Through`, `Apply`'s
  matrix). The balance becomes gains, then the matrix, then the saturation, the gains solved so the disk mean lands on the target through
  the matrix. On the five colour captures (2022-10-09, likely the IR-pass session, read but not counted) the matrix lifts the chroma
  spread 1.45 to 1.52 times, almost exactly the owner's 1.4 by eye: that saturation was standing in for the crosstalk, as #1212 guessed.
  The spread against OPAL through the core and halo is 1.30, 1.06, 0.93 and 1.12 on the four counted captures (three within 0.8 to 1.25;
  gains alone 0.90, 0.73, 0.64, 0.77).
- **A master names its camera, and the balance finds the matrix by that name, once** (`PlanetaryColourBalance.CameraColourAsync`). A
  stack writes the camera its SER header names into the master's `INSTRUME` (`IPlanetaryFrameStream.Camera`, read by
  `PlanetaryIdentification.CameraName`, which unpacks FireCapture's packed field; `PlanetaryMasterOptics.Camera` where AUTO identified
  it), and a live frame names its camera in its own `Instrument`. The batch, the viewer's Auto and Best views, the live view's Derive and
  a look all resolve it there. The FITS card `CBALCAM` names the camera whose matrix the balance went through; `--colour-matrix none`
  (`PlanetaryBestStackOptions.CameraMatrix`) is the balance before.
- **A camera with no QE curve is balanced by its gains alone, and the log says so in one wording** (`PlanetaryColourBalance.WithoutMatrix`).
  Two of the four captures with a `_post` were such until 2026-10-16: the 12-inch SCT Jupiter (ASI224MC, #1525) and the EdgeHD Jupiter
  (ASI678MC, #1526).
- **Both now have the camera's own R, G and B responses** (2026-10-16, `tools/import-sasp-data/local-filters/ZWO-ASI224MC-*.csv` and
  `ZWO-ASI678MC-*.csv`, merged as `ZWO_ASI224MC_R/G/B` and `ZWO_ASI678MC_R/G/B`, the per-camera triple the matrix fit reads first).
  - **The source:** ZWO's own charts (the ASI224 manual v1.2, page 7; the ASI678 manual V1.0, page 8), digitised by
    `tools/digitize-filter-curve` with every trace checked on its overlay and its peak against the chart.
  - **The matrices:** both fall in the family of the database's other Sony colour cameras: each row sums to one, the diagonal leads at 1.6
    to 2.0, and every row undoes the filters' overlap.
  - **Re-stacked from their SERs:** each master's colour spread rises 1.6 times, linear 0.0051 to 0.0081 and 0.0046 to 0.0075. The post's
    spread over the master's, as shown, falls from 2.80 to 1.70 (the SCT) and from 3.51 to 2.07 (the EdgeHD). The tint stays where the
    gains put it.
  - **The detail against the post moves little:** C24 0.9673 to 0.9637 on the SCT, whose two stacks differ only by the matrix (its
    negative terms lift a little noise into the luminance); 0.9473 to 0.9470 on the EdgeHD.
- **On the two that resolve, the masters come closer to the post's colour** (the full chain at today's defaults, 2026-10-12, against
  2026-10-11's). The post's chroma spread over the master's, linear and as shown: the EdgeHD Saturn (ASI183MC) 3.90 to 3.04 and 2.49 to
  1.87; the 16-inch Saturn (Uranus-C) 5.50 to 4.25 and 3.27 to 2.21. The disk's mean is where it was (0.0753 to 0.0752 and 0.0423 to
  0.0416 from the post's), since the gains put it on the target either way. The detail moves little: each band's ratio to the post falls
  0.3 to 1.6 % (the EdgeHD Saturn's band 1 0.380 to 0.374), the matrix mixing the channels the sharpening read one at a time.
- **Found on the way: the spectral camera matrix was not a fit.** `CameraColorMatrix.ComputeCamXyz` took each channel's projection
  onto the CIE matching functions; the response is the least-squares fit, the projections through the inverse of the functions' Gram
  matrix. Without it red read nearly as green and every derived matrix came out ill-conditioned (the ASI462MC's red row 10.78 and -10.78,
  so E's first reading lifted the chroma ten times). Checked against dcraw's measured EOS 5D Mark II matrix, every element now within
  0.28 (red row 1.94, -1.04, 0.10 against 2.07, -1.32, 0.25). Until rule E's default nothing shipped applied the matrix: the Canon
  import records it in `ImageMeta.CameraToSrgbMatrix`, and nothing reads that still (the planetary balance resolves its own, by name).


## R9 A learned stage, only if the measurements say so

**Issue:** #1056 (conditional).

- **When:** only if R7 and R8 leave a measured gap to the RL oracle that a classical method cannot close.
- **How:** the deep-sky deconvolver's shape carries over. An unrolled Richardson-Lucy with the measured kernel as an input and a small learned prior between iterations (`deconvolver-training.md`, decided 2026-09-07), trained on R2's synthetic pairs.
- **Judged:** by the same gate as R7. The deploy point has to lie inside the training range in every coordinate, the kernel's width included.
- **Prior art:**
  - ASTRA-SR (arXiv 2609.26731, Ge, Cui and Liu, submitted 2026-09-22; read in full 2026-09-29, four pages) is a single-frame network, one channel, 256 px in and 512 px out.
    - **Training data:** about 20,000 Cassini ISS frames, curated from 400,000. Each is blurred on the low-resolution grid by an exposure-averaged, spatially varying PSF: a mean kernel plus 12 PCA kernels with per-pixel coefficients.
    - **The PSF:** six frozen-flow phase screens, propagated with HCIPy, with the layer strengths drawn from ESO Paranal's MASS records.
    - **Noise:** Gaussian only, 2 DN.
    - **Result:** 0.55 dB PSNR over NAFNet-class baselines on its own simulator's test set.
    - **Not stated:**
      - the telescope's aperture, wavelength or sampling, so no diffraction cutoff can be placed;
      - the exposure's sample count and the winds;
      - the source of the galaxy and nebula cases its test figure shows.
    - **Also missing:** no classical baseline (Richardson-Lucy is cited, not run); its real Jupiter and Moon examples are judged by eye; no code, weights or data are released.
    - **Its target is Cassini resampled to 2x**, so it is trained to put power above the telescope's cutoff, which R3 counts as invented.
    - **What is taken:**
      - R2's phase-screen model is the same physics, but per 4 ms frame rather than exposure-averaged, and with layer strengths fitted to the capture's own measured statistics, never to Paranal's.
      - The mean-plus-PCA kernel field is a compact form for R7's spatially varying kernel.
      - Its Fourier split is the case for R8's per-band gains: restoring a blurred image's Fourier MAGNITUDE gains 3.7 dB, restoring its phase 0.4 dB.
  - DIPLI combines a deep image prior with lucky imaging (the paper is CC BY-NC-SA and no code was released; corrected 2026-09-30, theme C of the literature, which also found that it scores real data by a Laplacian energy, which rewards over-sharpening).
  - Every learned planetary restorer found (PlaNet, AstroDiff, DIPLI, ASTRA-SR, FluxFlow) trains on turbulence alone, with no static layer or scatter, and none released code or weights (`docs/architecture/planetary-literature.md`).
  - Asensio Ramos et al. 2018 trained on MOMFBD-restored solar data.

### R9 revisited: every stage read for a learned model (2026-10-12)

**The owner's goal** (2026-10-12): finish the planetary training leg, reconsidering machine-learnt parameters for sharpening and its
types, alignment, quality estimation, dewarping, deconvolution and denoising. Each stage is read first off what the plan has already
measured. A model can only win where a truth or an oracle leaves a measured gap that the stage's classical method does not close. Rules
are in `D:/temp/tianwen-scratch/i1056/RULES.md`, set before any arm ran, with every amendment dated.

| stage | today | what the truth or the oracle leaves | a learned model? |
|---|---|---|---|
| frame quality | gradient energy; keep half when sharpened | Spearman +0.87 (gradient) to +0.99 (reference gain) against the true transfer; band 1 0.649 against the oracle's 0.640 (R4) | no: 1.4 % at most |
| per-capture settings (keep, points, strength) | the measured defaults (#1159) | AUTO's largest headroom 2.4 %, under the seed spread of 2.1 % (#817, A2 and A3) | no: inside the noise |
| alignment points, dewarp | plain correlation, 32 px patches, a mesh | band 1 0.776 with dense points, 0.751 with no warp at all, so a perfect dewarp is worth about 3 % (R5 part 2, #1081) | not at the stack; after the sharpening the warp costs more, read afresh below: a learned point estimator is #1549 |
| de-rotation | the spheroid, relit by the fit's k | geometric; the night confirmed k (#1542) | no |
| the blur kernel | the limb's edge to 0.3 cycles a pixel | past 0.3, noise on every real capture (R8 follow-ups 3 and 4) | only inside the next row |
| denoising | none (the gains are a Wiener) | the finest band holds 4 to 9 times its noise on the twins, 6 to 30 on real masters; BayesShrink 0.654 to 0.652 (#1313) | no: little noise to take (but on an oversampled capture the finest band lies past the cutoff, below) |
| colour, drizzle | OPAL's colour, the demosaic | pinned to OPAL; drizzle past the grid invents (R5a) | no |
| **sharpening, deconvolution** | derived wavelet gains (R8) | band error 0.664 against 0.586 (per-band gains fitted to the truth) and 0.446 (the exact 2-D kernel) on the calibrated twin | **the arms: a refiner net and learned gains, read below; none adopted. At a real capture's sampling the shipped gains are twice the truth's error, which learned gains recover on that capture's twins (#1552)** |

The types of sharpening (wavelet gains, Richardson-Lucy, the power-law Wiener, L1-L2, the presets, the dering variants) are measured in
R8 and its follow-ups: the derived gains lead (0.664 against Richardson-Lucy's 0.861, L1-L2's 1.274 and the power-law Wiener's 1.650 on
the calibrated twin, R8 part 2). Unsharp masking was never run; it is one linear filter, which the jointly fitted per-band gains bound by
construction.

#### The arm: a learned refiner on the shipped sharpening

- **What it is:** a small U-Net (0.81 M parameters at base 32, the N2N trainer's shape) adding a residual to the derived-gains master D.
  Its inputs are D and the stack S, each over the disk's level above the sky, and the radius in disk radii, normalised as a real master
  would be at deploy time. So it can only correct what the classical sharpening left, and an untrained net is the identity.
- **Its training pairs are synthetic, never a real capture** (`tianwen planetary training-pairs`, `PlanetaryTrainingPairs`):
  - OPAL Jupiter maps (epochs 2022b and 2024c, all five filters), rendered at a random central meridian, a radius of 35 to 110 px and a
    random north;
  - the truth, that render through a twin's own diffraction (the sharpening's target);
  - the stack, the render through the mean PSF of a kept subset (5 to 50 %) of a twin's per-frame PSFs (`<twin>.psf`: r8 calibrated,
    r8 nostill, r8m calibrated, r8w warped), broadened by a Gaussian of 0 to 1.5 px, on a sky with white noise at a finest-band signal
    to noise of 3 to 60 (the calibrated twin's master reads 44.6, the 12-inch SCT Jupiter 3.2, the 16-inch Meade Saturn 22.9);
  - D, the stack sharpened by `PlanetarySharpening` exactly as `planetary sharpen` sharpens a master.
- **Held out:** OPAL 2024d (every filter) through the r8m nostill twin's PSFs. Scored by `tianwen planetary fidelity`, R8's band errors
  inside 0.9 radii.
- **The gates, all to hold:**
  - G1: on the held-out pairs, the band error 1 to 4 at least 10 % below D's, with no band more than 2 % above.
  - G2: the same on the full twins through the stacker.
  - G3: the power past 0.9 of the pupil's cutoff, or of Nyquist where that is lower, at most 1.05 times D's.
  - G4: the limb's profile error and its trough below the truth no worse than D's.
  - G5: on the real captures with a _post, `planetary judge` bands 2 and 3 no more than 2 % below D's.
  - G6: every real master inside the training range.

#### Results

**Amendments, each made before the reading it bears on** (the rules file keeps them dated, with the readings that prompted them):

- **The PSF's width:** a twin's PSF scaled in width would scale its diffraction with it, so the stack's PSF is broadened by a Gaussian
  instead (only ever worse seeing).
- **The noise range:** the finest band's signal to noise reads 44.6 on the calibrated twin and 3.2 on the 12-inch SCT Jupiter, so the
  draw was widened from 3 to 40 to 3 to 60 before any set was made.
- **Outside the limb:** the loss covers 1.05 radii only, so the refined image is D past 1.05 radii and the net's inside 0.95, a
  smoothstep between. Unblended, the net's sky shifted the scorer's normalisation and read every band's transfer about 0.87.
- **G3's band:** the twins are sampled coarser than their optics resolve (the cutoff is 0.94 cycles a pixel), so "past 0.9 of the
  cutoff" was empty and read zero for every image; it is read past 0.45 cycles a pixel. G4 is read off `planetary fidelity`'s limb
  profile error and trough, since `planetary ringing` restores captures and cannot read a given image.
- **L-REFINE-T's training set:** every twin of 2022-09-03 is rendered at that capture's instant, the three R8 twins of G2 included, so
  the six training twins that drew the R8 twins' map (2022b f631n) were dropped from training and kept as further held-out readings.

**L-REFINE, trained on the convolution pairs (1,500 pairs, 8,000 steps, 21 minutes on the GTX 1070): it fails G2 and G4.**

- On held-out pairs, its squared error inside 0.9 radii fell to 0.55 of D's (40 pairs, read every 500 steps; 0.54 at best), so the net
  learned the pairs. G1's full reading (R8's band measure over all 200 held-out pairs) was stopped part way by the machine's memory
  reaper; it does not change the verdict, since every gate must hold.
- On the full twins made by the stacker (G2) it is worse on every one. Band error 1 to 4 (read with each truth moved onto its
  master; a first reading placed the disk by the truth's header, 1.5 to 5.7 px from the planet in the master, and read far worse):

  | twin | stack | D (shipped) | refined |
  |---|---|---|---|
  | r8 calibrated | 1.501 | 0.621 | 0.648 |
  | r8 nostill | 0.560 | 0.265 | 0.422 |
  | r8w warped | 1.667 | 0.766 | 0.769 |

  Bands 3 and 4 fall (-21 and -52 %), bands 1 and 2 rise (+12 and +43 %).
- G3 holds: past 0.45 cycles a pixel its power is 0.974 of D's (the truth's is 1.16 of D's).
- G4: the limb profile error halves (0.0031 against 0.0062), but a trough appears (0.0064 against none).
- **Why:** a convolved render has no registration error, no resampling kernel and no noise correlated between pixels, and a master
  made by the stacker has all three. What the net learned of the pairs does not carry to a real master's statistics.

**L-REFINE-T, the same net fine-tuned on masters the stacker made: it fails G2 and G4.** 52 twins of 2022-09-03 Red (`planetary
degrade --frames 600`, its own statistics; the air drawn per twin: r0 6 to 12 cm, wind 10 to 25 m/s, a still layer of 2.2 to 3.5 cm on
three in four, scatter 0 to 8 %, warp 0 to 0.8 px), each stacked by `planetary stack --truth` and sharpened as shipped; 43 to train,
the four of 2024d and the six that drew the R8 twins' map held out with the R8 twins. Three instrument faults were found and fixed
before the readings below:
- **a degrade twin's truth is in the photons it was rendered in**, about 200 times a master's scale, so the trainer normalises a
  truth by its own level, as the scorer does;
- **a master sits 0.1 to 5.7 px off its truth** (the stack's reference frame), which the scorer undoes by a limb fit, so each truth
  is moved onto its master before training (`r9_twin_pairs.py`);
- **the same offset placed the net's disk wrongly on the R8 twins**, whose disk was read off the truth's header: both nets' R8
  readings are made with each truth moved onto its master.

| held set | D (shipped) | refined | twin by twin |
|---|---|---|---|
| 2024d, 4 | 0.662 | 0.617 (-6.8 %) | -2.4, -5.3, -10.6, -8.2 % |
| 2022b f631n, 6 | 0.741 | 0.698 (-5.8 %) | -6.1, **+17.2**, -13.9, -8.1, -5.9, -5.5 % |
| R8, G2's own | 0.551 | 0.490 (-11.1 %) | calibrated -18.4, **nostill +9.1**, warped -12.1 % |

Bands 3 and 4 fall by a quarter to a half on every set; bands 1 and 2 hold or fall a little. G3 holds (0.96 of D's power past 0.45
cycles a pixel). G2 fails twin by twin even where the mean clears 10 %, and G4 fails on the R8 twins (limb profile 0.0068 against 0.0062)
and on the f631n twins (trough 0.0027 against 0.0015). It helps the most blurred twins and hurts the mildest (nostill, t013), where D is
already near the truth.

#### Learned PARAMETERS for the sharpening: L-GAINS

The derived wavelet gains are themselves parameters a model can learn, and `planetary sharpen --truth` already prints the gains the
truth asks of a master (`PlanetaryMasterScore.TruthGains`, fitted jointly inside 0.9 radii). Read on the same twins:

- **The ceiling (step 0): the truth's own gains, applied through the shipped sharpening (`--gains`), are 18.4 % below the derived
  gains on the mean of 56 twins** (from -1.7 to -50.1 %; the R8 twins -26.6, -22.5 and -18.4 %), with the limb no worse (profile
  error 0.0038 against 0.0045). The derived gains overshoot the finest band on a heavily blurred twin (4.49 against the truth's 3.80 on
  the calibrated twin) and swing negative in band 2 (-0.42 on r8w warped, where the truth's is 1.0): the oscillation R8 noted.
- **The model (step 1):** ridge regression, linear (a derived gain can be zero or negative, which ruled out the log scale first
  registered), from the four derived gains and the limb's edge at 0.1 and 0.3 cycles a pixel to the truth's own gains; its strength
  by leave-one-out over the 43 training twins.
- **On the 13 held twins it fails G2 as written** (10 % on each): the mean falls 12.0 % (0.673 to 0.592, about 70 % of the
  ceiling's 0.556), better than D on 11 of 13 and by 10 % on 7, but worse on the two mildest (r8 nostill +3.4 %, t013 +9.7 %). The
  43 training twins, each left out of its own fit, read the same (-13.2 %, worse on 10). G3 holds (its power past 0.45 cycles a
  pixel is 0.46 of D's: the derived gains lift noise there that the truth's do not), and the limb profile is a little better (0.0044
  against 0.0050).

So the two learned arms fail the same way, the parameters with far fewer degrees of freedom than the net: they move the right way on
the mean, and they cannot tell a master that needs less from one that needs more.

#### Where a model would be used: the real captures (G6)

**Every real master with a _post lies outside these twins** (`planetary sharpen --auto --no-write`, features only):

| master | pupil cutoff, cycles a pixel | edge at 0.1 / 0.3 |
|---|---|---|
| 12-inch SCT Jupiter, ASI224MC | 0.31 to 0.41 | 0.399 / 0.782 |
| EdgeHD 11 Jupiter, ASI678MC | 0.23 to 0.30 | 0.277 / 0.816 |
| EdgeHD 11 Saturn, ASI183MC | 0.39 to 0.52 | 0.407 / 0.439 |
| Meade 16-inch Saturn | 0.31 to 0.41 | 0.329 / 1.098 |
| the 2022-09-03 twins | 0.94 | 0.402 to 0.909 / 0.044 to 0.722 |

The twins are sampled coarser than their optics resolve and every real capture finer, so the a trous bands fall on other frequencies
against the cutoff; a colour master holds its finest band as stacked (#1187); two are Saturn. So G6 fails for both arms, whatever G2
read. A pilot twin of the EdgeHD Jupiter at its fitted air (`planetary twin`'s knobs) shows what the undersampled twins never could: its
derived sharpening barely improves the stack (red 2.634 to 2.306) and makes green WORSE (2.244 to 2.545), because the edge read at 0.3
cycles a pixel, past the cutoff of 0.23 to 0.30, is noise (1.67 to 3.32) and the gains are fitted through it; the truth's own gains
take the finest band out (-0.12 to -0.27) and halve the error (1.159, 1.010, 1.508).

#### L-GAINS-D: the learned gains at a deploy point

**At a real capture's sampling, the learned gains take half the error away on every held twin, where the classical options at the
cutoff take a fifth; but the real master lies outside the twins it learned from (G6), so it is not adopted.** The one capture with a
_post AND a twin fitted to its air is the EdgeHD 11 Jupiter of 2023-11-11 (`planetary/twin/edgehd-trial11`), so 30 colour twins of it
were made at air drawn about that fit (600 frames; 24 to train from 2022b and 2024c, 6 held out from 2024d), each stacked and sharpened
as shipped. The same steps as L-GAINS, one ridge per channel, and beside it the classical options that act at the cutoff, scored on the
same held twins, since a rule anyone can read beats a model that does as well.

- **The ceiling (step 0): the truth's own gains through the shipped sharpening are about HALF the derived gains' error on every
  twin** (training 2.360 to 1.192, -49.5 %; held 2.272 to 1.122, -50.6 %; from -44 to -56 %), the limb profile error halved too
  (0.0026 against 0.0051). On the undersampled twins the same ceiling was 18 %.
- **The held twins**, band error 1 to 4, the mean over the three colours:

  | held twin | derived (shipped) | the truth's own | learned | cutoff | edge reach 0.2 | finest derived | all three |
  |---|---|---|---|---|---|---|---|
  | d024 | 2.516 | -54 % | -53 % | -12 % | -7 % | -8 % | -19 % |
  | d025 | 2.344 | -51 % | -48 % | -13 % | -8 % | -9 % | -21 % |
  | d026 | 2.233 | -48 % | -46 % | -14 % | -9 % | -9 % | -18 % |
  | d027 | 2.256 | -52 % | -50 % | -13 % | -9 % | -10 % | -23 % |
  | d028 | 2.153 | -47 % | -48 % | -14 % | +3 % | -9 % | -11 % |
  | d029 | 2.133 | -52 % | -47 % | -14 % | -19 % | -11 % | -34 % |
  | mean | 2.272 | -50.6 % | -48.9 % | -13.2 % | -8.2 % | -9.3 % | -20.7 % |

  The learned gains reach 97 % of the ceiling's gain, every colour of every held twin better, the limb profile error 0.0021 against
  0.0049. **G2 holds** (every channel of every held twin 36 to 62 % below D; of 72 bands one rises, d029 green band 3, +1.96 %, inside
  the 2 %), and so does **G3** (past 0.9 of each channel's cutoff the learned gains keep 0.013 to 0.063 of D's power: the derived gains
  lift noise there). **G4 fails on its trough clause**: the trough below the truth deepens on 11 of 18 channels (0.0012 against 0.0009).
  The cutoff option repeats #1281's reading on this capture's twin (-11.5, -3.8 and -2.4 % then).
- **G6 fails: the real master lies outside the 24 twins on every channel.** Its edge at 0.1 cycles a pixel is 0.209 to 0.277 against
  the twins' 0.29 to 0.60, so it is blurrier than any twin, and its derived band 3 gain swings to -0.86 to -1.14 where no twin's goes
  below +0.94. #1281 found the same of this capture's twin: sharper than the real capture, whose master stacks 2,621 frames to a twin's
  600.
- **G5, read for the record although G6 fails** (`planetary judge` against the _post, derived against learned): band 2's gain on what
  both hold 0.377 against 0.574, band 3 0.557 against 1.120, band 4 0.739 against 1.029, so the learned gains reach the post's own
  detail in bands 3 and 4 with better correlation there (0.973, 0.987), while band 2's correlation falls (0.868 to 0.760). Its gains
  were extrapolated far (band 3 up to 9.7, band 4 down to -2.08), and by eye the post's belt and festoon detail comes with a greenish
  cast and some mottling at the limb.
- **What it leaves:** the shipped derived gains are about twice the truth's error at the sampling every real capture with a _post
  has, because they are fitted through a limb edge read past the pupil's cutoff, and no classical option at the cutoff recovers more
  than a fifth of it. A gain model recovers nearly all of it, but only for masters inside its twins: making it deployable is a twin
  family whose air brackets the real master's own measured blur, at the capture's own length, with the limb's trough held: #1552.

#### L-GAINS-S: the learned gains made shippable (#1552)

**On every held twin the learned gains take a third to two thirds of the derived gains' error away, and the real EdgeHD master now lies
inside the twins; three of the gates as set fail, so the model ships as an option, `--learned-gains` on `planetary sharpen` and
`planetary stack`, not the default** (the owner, 2026-10-14: "certainly already an improvement to the derived gains"). The rules and
every amendment are in `training/planetary/r9-rules.md`, "L-GAINS-S".

- **Why the real master lay outside every twin: the limb's edge reads real Jupiter's limb as blur (#1561, the limb edge misread).**
  No twin's edge at 0.1 cycles a pixel came below about 0.33 whatever it was given: seeing, scattered light, defocus, a warp slow or
  fast, short or disk-wide, the frame's exposure, a static blur of up to 4.5 px that takes the stack's band 3 down to a quarter. The real
  master reads 0.30, 0.29 and 0.23. Across the limb it spills no more light than the sharpest twin, so it is about as sharp, but just
  inside it is darker than every twin: its limb falls faster than the Minnaert law the twins are rendered with and the limb fit models.
  The derived gains read their kernel off the same edge, which is why they drive band 2 to 6.8 to 9.1 on this master and band 3 negative.
- **The reading that does not lean on the planet's law: the light just outside the limb** (1 to 1.1 radii, found over what the
  planet's model through the pupil expects there, `PlanetaryPicture.NearGlow`, as `planetary compare` reads it). It reads 1.725, 2.014
  and 2.510 on the real master, near the sharpest twin's.
- **The twins**: the deploy family's 30 (as the air gives), 6 warped (`--warp-rms` 1 to 4 px) and 18 blurred (`planetary degrade
  --static-blur`, 1 to 4.5 px, the stand-in for what the real stack loses), 54 in all, 40 to train and 14 held out on 2024d's maps.
- **The model**: one ridge per colour from the glow alone to the truth's own gains, bands 1 to 4 (leave-one-out over the training twins
  1443.7 against the edge's 2005.8; the glow and the edge together 8.7 % lower, short of the 10 % the rule asked, and the edge would
  refuse the real master anyway). `PlanetaryGainsModels.EdgeHd11Jupiter` is written from the training by
  `training/planetary/l_gains_s_model_cs.py`; `PlanetaryGainsModel.Predict` applies it only inside the twins' readings and at their
  sampling, and says per channel why the derived gains stand where it does not.
- **The gates, read on the 14 held twins and the real master through the built CLI:**

  | gate | reading | verdict |
  |---|---|---|
  | G6, the real master inside | glow inside the twins' range on every channel; every channel takes the learned gains | holds |
  | the built CLI against the training | every applied channel's gains equal to 0.005 | holds |
  | G2, each channel 10 % below the derived | 40 of 42 channels 21 to 67 % below; d029 blue and f014 red refused by the guard (the derived gains stand) | holds where applied |
  | G2, 10 % below the best classical option | 13 of 14 held twins 29 to 52 % below; d029 +15.7 % (its blue refused) | fails on d029 |
  | G2, no band more than 2 % above | f017 red band 4 +66 %, d029 green band 3 +24 %, d026 blue band 3 +18 %, f017 green band 3 +13 % | fails |
  | G3, power past the cutoff | 0.001 to 0.008 of the derived's | holds |
  | G4, the limb (step C) | profile error 0.0037 against 0.0059; the trough 0.0010 against 0.0007, deeper on 11 of 14 (bounded fix: 0.0007, worse on 3) | fails |
  | G5, the real master against its post | bands 3 to 5 closer (band 3 gain 0.657 against 0.540, band 4 0.831 against 0.732); band 2 below (0.320 against 0.355, correlation 0.790 against 0.868) | fails |

  The band 3 truths of the most blurred twins ask 15 to 22, which their glow does not tell apart, so a line through them overshoots
  bands 3 and 4 elsewhere; a curved fit in the glow takes 6 to 15 % off the leave-one-out error, not enough to answer it.
- **What the posts do that the gains do not: deconvolution.** The post against its author's own 16-bit stack correlates 0.69 in band 2
  and 0.49 in band 1, so its detail is not a linear lift of the stack's; the stack's band profile put on ours (band 2 times 7, band 3
  2.7, band 4 1.6) stays visibly softer. Kolivas's damped Richardson-Lucy after the learned gains (`--finish kolivas --kolivas-amount
  31.2`) reaches 0.936 and 0.931 of the post's band 3 and 4 detail at correlation 0.988 and 0.995, and band 2's 0.670. Against the
  twins' truths the finish moves away (#1279, the finish options), so it belongs to an aesthetic mode, the post as its teacher:
  [the posts' look, learned](#the-posts-look-learned).

##### The posts' look, learned

The learned gains are the physical mode: the gains the truth asks, as near as the twins tell. A post is its author's taste, and a
capture's 16-bit `_stack` and its `_post` are a teacher pair for it: a search over a chain of TianWen's own steps (the deconvolution's
amount and iterations, the gains' strength, a band 1 threshold, a tone curve) for the least loss against the post, read by `planetary
judge`. Tracked as #1570 (an aesthetic mode learned from a capture's stack and post).

**Closed 2026-10-20 without a learned mode, the owner's decision on this evidence.** Every chain learned from three posts and applied to
the fourth failed its rules (L-CHAIN by detail strength, L-CHAIN-C by structure, both leave-one-capture-out): the four posts ask different
things, both Jupiter posts strength and no deconvolution, both Saturn posts some deconvolution, so a taste fitted on three does not carry
to the fourth, and no reading of a master (its glow, edge or cutoff) orders the captures by what their posts want. The deconvolution the
posts favour moves AWAY from the twins' truth on the derived gains (L-DECONV-L: 11 of 14 held twins further off, +26 %), and Kolivas's
fixed step fails on the posts and the twins alike (L-KOLIVAS). Meanwhile the defaults closed most of the gap the mode was for: against the
same four posts, C24 under the 2026-10-20 defaults is 0.9553, 0.9677, 0.9717 and 0.9607 (EdgeHD Jupiter, 12-inch SCT Jupiter, EdgeHD
Saturn, Meade Saturn), where the derived gains of 2026-10-14 read 0.9333, 0.9677, 0.9560 and 0.9343 and the recipe learned from the other
three 0.9437, 0.9573, 0.9713 and 0.9760; nothing is overdone (L-CHAIN 2026-10-20), and the owner judged the EdgeHD Jupiter at the 10-19
defaults "this now is good". The colour half was settled the same way: the chain keeps most of the truth's colour contrast and the truth
asks about 1.1 more (L-COLOUR), the default since #1664, so the posts' 1.7 to 2.2 times is their authors' saturation. **What stays:** the
defaults truth-calibrated; the posts' look served by options a person chooses, never learned and never a default: `--strength` (bands 2
and 3 past the truth, 1.5 to 2 the posts' look, #1251), `--finish deconvolve` (Richardson-Lucy with the capture's own pupil, #1552),
`--colour-saturation 1.4` (#1664) and `planetary look` (a rendering, never a master, #1305). **What would reopen it:** posts from one
author over many captures, whose taste is one taste, or a truth that agrees with a post.

#### L-DECONV: the learned chain with a real deconvolution (#1552)

The owner's goal of 2026-10-14: a learned chain of deconvolution and wavelet sharpening that beats both the derived gains and every
effort made before it, against the posts. Pre-registered arm by arm in `training/planetary/r9-rules.md` (L-CHAIN to L-DECONV-P).

**The step.** `--finish deconvolve` (`PlanetaryFinishing.Deconvolve`, `--deconvolve-iterations`, a comma list, 20 when not given):
Richardson-Lucy with the pupil's own diffraction (each channel's wavelength, the capture's aperture and obstruction, at the master's
plate scale), on the sharpened window, after the gains. The gains restore the planet as the telescope shows it; this takes the
telescope out too. Kolivas's step (`--finish kolivas`), which the first two arms used, is ONE damped step with a fixed 1.29 px Moffat on
every capture, a deconvolution of nothing the capture holds: L-CHAIN (its amount fitted to three posts, applied to the fourth) and
L-CHAIN-C (the same by correlation alone) both failed, because the posts' tastes in it differ.

**What the twins' truth teaches: 20 steps.** The 40 training twins' mean error against the truth carried to the aperture target (bands
1 to 4, mean of r, g, b), the learned gains then RL:

| Steps | 0 | 10 | 20 | 40 | 80 |
|---|---|---|---|---|---|
| Bands 1 to 4 | 2.346 | 1.892 | **1.881** | 1.899 | 1.927 |
| Bands 2 to 4 | 1.490 | 1.135 | **1.128** | 1.133 | 1.137 |

Any count beats none on 38 to 40 of the 40 twins. The finest band, past every channel's cutoff on these oversampled twins, does not
set the count (bands 2 to 4 alone also choose 20), and a low-pass at the cutoff after the steps (`--finish deconvolve+cutoff`) moves
band 1 alone.

**What the posts ask** (C24 against each post, the mean correlation over bands 2 to 4, `planetary judge`):

| Capture | none | 10 | 20 | 40 | 80 |
|---|---|---|---|---|---|
| EdgeHD 11 Jupiter, learned gains | 0.915 | 0.942 | 0.948 | 0.950 | **0.951** |
| EdgeHD 11 Jupiter, derived gains | 0.933 | **0.952** | 0.948 | 0.946 | 0.945 |
| 12-inch SCT Jupiter, derived | **0.968** | 0.962 | 0.959 | 0.959 | 0.959 |
| EdgeHD 11 Saturn, derived | 0.956 | 0.973 | 0.977 | **0.978** | **0.978** |
| Meade 16-inch Saturn, derived | 0.934 | 0.976 | 0.981 | 0.981 | **0.982** |

On the learned gains the steps bring bands 3 and 4 to the post's own amplitude (gains against the post 0.99 to 1.00, the derived gains'
0.54 and 0.73); band 2 is where the posts keep more. The posts disagree on the count, and noise does not explain it: the real EdgeHD
master's white level past 0.4 cycles a pixel (0.182, 0.191, 0.197) lies inside its twins' (0.140 to 0.202) for all its frames.

**The verdicts.**
- **L-DECONV and L-DECONV-C (the truth's 20 steps): FAIL** on the EdgeHD Jupiter against its post by a hair, C24 0.9477 and L24 0.294
  against the best earlier effort's 0.9483 and 0.292 (learned gains then Kolivas at 31.2). The blind Meade Saturn gains 0.934 to 0.981.
- **L-DECONV-P (the owner's choice: the posts teach the steps, leave-one-capture-out): HOLDS.** The other three posts choose 80 steps for
  the EdgeHD Jupiter; learned gains then RL 80 read C24 0.9510 and L24 0.278 against its post, past the best effort before (0.9483 /
  0.292) and the derived gains (0.9333 / 0.487). Its transfer verdict FAILS: the 12-inch SCT's post is closest with no deconvolution
  (0.968 against 0.959 at the 20 the others choose); the other three captures all gain.
- Read beside them: the count the posts choose for the EdgeHD Jupiter is a near tie (0.9723 to 0.9730 over 20 to 80), and one count
  fitted to all four posts is 20, the truth's own. So `--finish deconvolve` ships as an OPTION at 20 steps, never a default finish;
  the posts' count stays a taste (#1570).

**The step draws on the planet only (2026-10-15).** Over the whole sharpening window the steps raised the sky's noise; on a small planet
in a wide frame (the owner's 254 mm Saturn of 2026-10-07) that moved the preview's black point, lifting the sky to brown and showing the
window's edge. `PlanetaryFinishing.Deconvolve` now keeps its change where the disk (its rings counted) holds the planet, feathered off
over two diffraction widths past the outline, as the sharpening keeps #1171's rule; the sky past it is the window's own, bit for bit
(`TheDeconvolutionLeavesTheSkyPastThePlanetAsItWas`).

**And masked to the globe's interior and the rings (2026-10-15).** Over the whole outline, the steps' ringing at the globe's edge, beside
the dark sky between the rings and the globe, read as notches bitten into that Saturn's limb: a dark rim with bright specks just past it,
stronger with more steps. The step now takes its change whole on the globe's interior and on the rings (and 2 px about them), lets it fall
to nothing over the globe's last band (from `PlanetaryDering.LimbBandInner`, #1329's 0.95), and leaves the gap between rings and globe
and everything past the outline as the sharpening drew them, but where a ring runs off the outline; nothing inside the planet is left
below the sky (`TheDeconvolutionLeavesTheLimbAsTheSharpeningDrewItAndNeverGoesBelowTheSky`). Putting the planet's model back under the
sky instead, as the sharpening's own floor does (#1471), painted the model's colour into that gap as red and teal specks, channel by
channel: not adopted.

Re-judged with the shipped step, not a verdict: the EdgeHD Jupiter's learned gains + RL 80 read 0.9517 / 0.273, still past the best
earlier effort (0.9483 / 0.292); + RL 20, the twins' own count, 0.9480 / 0.292, level with it (the unmasked step read 0.9487 / 0.288).
The EdgeHD Saturn reads 0.978 at 40 steps, the Meade 0.982, the 12-inch SCT still closest with none. The renders against last time's:
https://claude.ai/artifact/RZFse4YHPmHMWa2CTQFKNK.

**Verdict 1, on the 14 held twins (read 2026-10-15): HOLDS.** Their mean error against the aperture truth (bands 1 to 4, mean of r, g,
b): learned gains + RL 20 2.093, below every comparator: the derived gains 2.891, derived `--target aperture` 2.812, learned alone 2.479,
learned + Kolivas at 15.6 and at 31.2 2.236 and 2.222. RL 10 reads 2.079, RL 80 (the count the other posts choose for this capture)
2.179: the posts' count costs the truth 4 %. L-DECONV as set still fails, by verdict 2 above.

**Speed.** A twin scored against the aperture truth took about 28 minutes on the shared desktop, most of it the same full-frame
diffraction recomputed nine times a run: `PlanetaryMasterScore` now carries a truth to the aperture once a process, and one run covers
every arm through the comma lists of `--deconvolve-iterations` and `--kolivas-amount`. What remains is FFT work a GPU does far faster
(#1577, after this lands, with CPU/GPU parity tests).

**The deblur on every core (#1577, 2026-10-16).**
- **The profile.** One 640 x 640 colour twin, sharpened with `--finish deconvolve` on a quiet desktop, took 118 s:
  - Richardson-Lucy 66 s, on one core. Its four transforms a step run on a 1024 grid, and `Fft2D` ran them a row at a time.
  - The CLI's scores 29 s: two more limb fits for its report.
  - The sharpening's own limb fit 11.5 s, already on about ten cores.
- **The step.** `Fft2D.ForwardOnEveryCore` / `InverseOnEveryCore` transform the rows, then the columns, in bands over every core.
  `PlanetaryInverse` takes them for a grid of 512 or more (`Fft2D.EveryCoreFrom`); a smaller grid's caller may already be one of many.
  Every row and column is transformed alone, so the result is the same to the bit (`OnEveryCoreIsTheSerialTransformToTheBit`, and the
  twin's sharpened master is unchanged bit for bit).
- **The gain.** Read in one process, on the loaded desktop: a 1024 transform falls from 392 ms to 57 ms. One channel's 20 steps now
  take 4.6 to 5.3 s, the transforms 4.2 to 4.5 s of it, where their 80 transforms serial would take about 31 s.
- **What a GPU would still save** is that remainder: about 15 s for three channels on this box. That gain is read again before any port.

**The memory the sharpening works in (#2895, 2026-12-23).**
- **What was found.** The viewer's four hungriest planetary tests, each alone, threw away 7 to 20 GB and held 0.9 to 2.7 GB at their highest, and a
  test run on four threads starved a 16 GB laptop. It is the app's own work: every Derive, every stacked live view and every sharpening does the same.
- **Most of it was one routine**, a pupil's transfer (`PlanetaryInverse.Diffraction`). On a capture as coarse as 0.9 arcsec a pixel its grid is 4096
  wide, and the pupil, the PSF and the field had a plane each: 448 MB for one channel, 4 to 5 s on a busy desktop. It was worked out again at every
  stop of a dial, 25 times for 4 different curves.
- **What it does now.** One grid holds the three in turn (`ShortExposurePsf.ComputeInPlace`), its transforms run on every core, and the last eight curves
  are kept (`DiffractionCurves`). The other grids and planes these routines only work in are `ScratchMemory`'s, the system's own memory, given back
  at once (the rule: `docs/architecture/coding-rules.md`). Every answer is the same to the bit.

  | Each test alone, four processes at once on a 16-core desktop | seconds | thrown away, MB | heap at its highest, MB | working set at its highest, MB |
  |---|---|---|---|---|
  | the auto view at each stop of its dial | 145 to 59 | 19,746 to 2,253 | 2,639 to 205 | 2,741 to 569 |
  | the gains derived on a colour capture | 51 to 32 | 6,838 to 2,001 | 1,458 to 214 | 1,604 to 570 |
  | the live stacked view | 56 to 33 | 7,475 to 2,372 | 1,107 to 228 | 1,272 to 551 |
  | a colour master at each stop | 83 to 51 | 9,199 to 1,836 | 778 to 211 | 933 to 338 |

- **The shared array pool was tried first and is worse.** The same grids rented from `ArrayPool<T>.Shared` threw away half as much as before and held
  up to 4.6 GB, since the pool keeps an array of each size for every thread that gave one back. With all of the rest in place, the pool still
  holds 1.6 to 2 times what the system's memory does.
- **What still makes its planes anew** are the studies behind the command line (the limb kernel, the multi-frame bound, the degradation, the
  reference judge): they run once.

##### L-DECONV-L: the deblur after the derived gains, and the deblur of a combined image

The owner's question (2026-10-15): the deep-sky colour path deblurs the finished colour image, so would one deblur of a combined image
serve a colour master better than a deblur of each channel? Five arms on the derived gains at strength 1 and 20 steps, pre-registered in
`training/planetary/r9-rules.md`: N, no deblur; P, each channel deblurred (`--finish deconvolve` as shipped); A0, #1295's luminance
sharpening; A, that luminance deblurred too; B, each channel sharpened by its own gains, then one deblur of the channels' mean at the
mean wavelength, its change given to each plane at that plane's share of the mean (an experimental `--deconvolve-on luminance`, not
merged). Scored on #1295's four colour twins, the 14 held EdgeHD twins and the four captures with a post.

**After the derived gains, the deblur overshoots the truth.** The held EdgeHD twins, mean of r, g, b over bands 1 to 4 against the
aperture truth (N reproduces L-DECONV's derived 2.891 exactly):

| Held twins | N | P | B | A0 |
|---|---|---|---|---|
| all 14 | 2.891 | 3.638 | 3.360 | 2.841 |
| the deploy family, no warp (6) | 2.195 | 2.252 | 2.107 | 2.210 |
| the extension, a local warp of 1 to 4 px (8) | 3.413 | 4.677 | 4.300 | 3.314 |

P is further from the truth than N on 11 of 14, and on every warped twin by 27 to 45 %; on #1295's colour twins it is mixed (P over N
0.99, 1.06, 0.90, 1.07). The derived gains already lift the planet to the truth's contrast up to the cutoff, and 20 steps on top push
past it; why the warped twins lose most is not measured. Against the posts the same step brings three captures of four closer (C24
0.933 to 0.947, 0.956 to 0.976, 0.934 to 0.980) and the 12-inch SCT further (0.968 to 0.959). So after the derived gains the deblur is a
step toward a post's look that costs the truth; after the learned gains, which stop short of the truth's contrast, it is the truth's own
step (verdict 1 above).

**The combined deblur (B): not adopted under the rule as set.** B beats P on all 14 EdgeHD twins, leaves the globe no further from the
truth than P on all four colour twins and the rings no further on both Saturns, keeps the gap's colour within 0.01 of the truth's, and
matches P against the posts (mean C24 0.9657 against 0.9655). It fails one clause, the rings' chroma as a share of the globe's within
10 % of the truth's (0.51 and 0.48 against 0.43), which every arm fails, no deblur included (0.52 and 0.49): a clause that reads the
colour balance rather than the deblur. Dropping it after reading would be an amendment, the owner's to make; until then B stays
unmerged. A (the luminance deblurred) fails colour, detail and the gap. A0 has the least error of all on the held twins and, as #1295
found, more than N on every colour twin (3 to 19 %).

#### The other stages, read afresh off the twins

- **Denoising:** on all 56 undersampled twins the truth's own gain on the finest band is above 1 (1.37 to 6.40, median 3.51): the
  truth asks to lift it, never to shrink it, so on such a capture a denoiser moves away from the truth (as #1313's BayesShrink found,
  0.654 to 0.652). An oversampled capture is the opposite case: there the finest band lies past the cutoff and the truth takes it out
  (the pilot above), which is a gain, not a learned denoiser: on the EdgeHD twins the learned gains keep 0.013 to 0.063 of the derived
  gains' power past the cutoff (L-GAINS-D's G3).
- **Alignment and dewarp:** over the twins' drawn air, the warp's unique share of the error is small at the stack (R2 0.03; the still
  layer dominates) and the largest of any knob after the sharpening (R2 0.19): the warp the R8 twin carries costs 11 % at the stack and
  23 % sharpened. So R5's dewarp ceiling of about 3 %, read on the stack, understates what the warp costs a sharpened master, and the
  point estimator sits 4.6 to 11 times its Cramer-Rao bound (#1082). A learned point estimator, trained on twins' true warps, is the
  second place a model could pay: #1549, not run here.
- **Frame quality:** R4's oracle bound stands (1.4 %); nothing here reads it afresh.

### R10: the learned gains at today's target (pre-registered 2026-11-11)

Tracked by #2112. Follows R9 (#1056) and #1552.

**The re-check that opened it (2026-11-11).** The 14 held EdgeHD 11 Jupiter twins (L-GAINS-S's), their October masters sharpened by
today's build and scored against the truth carried to the aperture (`--score-against aperture`; band error 1 to 4, mean of r, g, b):

| arm | mean | against the default |
|---|---|---|
| the stack | 3.119 | |
| the default (derived gains, the aperture target, Hann) | 2.621 | |
| `--learned-gains` (the model of 2026-10-14) | 2.143 | -18.2 %, below the default on 14 of 14 |
| `--learned-gains --finish deconvolve` (20 steps) | 2.288 | -12.7 %, on 12 of 14 |
| the truth's own gains through the sharpening (the ceiling) | 1.801 | -31.3 %, on 14 of 14 |

- **The aperture target closed part of R9's gap, not all of it.** L-GAINS-D read the derived gains at twice the truth's error (the
  ceiling 50.6 % below, against the telescope truth); today's default leaves 31.3 %.
- **The shipped model aims at the old target.** It was fitted before the default moved to the aperture (#1632, #1661, #1668), to the
  gains the TELESCOPE truth asks: on twin d000 its red gains are -0.13, 1.85, 3.92, 0.82, the telescope truth's own -0.12, 1.85, 3.80,
  0.89, where the aperture truth asks -0.22, 2.52, 7.28, 0.16. It still takes 18.2 % off.
- **The limb's cost comes with the gains, not with the learning.** The limb profile error is 0.0080 for the default, 0.0125 for the
  learned gains and 0.0117 for the truth's own. The worst rebound over every arm is 0.0001.
- **The deconvolution after the learned gains now costs** (2.288 against 2.143), where on 2026-10-15 it gained (2.093 against 2.479).
  The truth it is read against changed with the taper, so the two days are not one comparison.

Logs, the runner and the reader: `D:/temp/tianwen-scratch/i1056/recheck-1111` on DE1. The binary was built at "feat(training):
--star-beta-draw takes a channel spread", which differs from main in no planetary file.

**The steps, each read before the next:**
0. **The instrument.** One held twin re-stacked by today's build against its October master. If the stack's defaults moved it, every
   twin is re-stacked first.
1. **A, the limb.** Where the truth's own gains' limb profile error comes from (inside or outside the limb, the trough, by band), and
   whether a change to the limb handling brings it to the default's without raising the band error by more than 2 %.
2. **B, the refit.** L-GAINS-S's ridge (`training/planetary/l_gains_s_model_cs.py`: the glow to the truth's own gains, one a colour) on
   the 40 training twins against today's aperture truth, read on the 14 held.
3. **C, beyond one capture**, only if B holds: twins at a Saturn's sampling (#1552's unfinished step).

**The bars, set before any of it is run:**
- **B1:** the refitted gains' mean at least 24 % below the default on the held twins, and every held twin below the default.
- **B2 (amended in the step A result commit, before any step B score existed):** the limb profile error's mean no higher than the truth's own gains' through the same build (0.0057, at the aperture target
  step A's change made the default for given and learned gains; it read 0.0117 at the telescope target before it). As first written
  the bar was the default's 0.0080, to hold once step A is adopted. Against 0.0080 the refit's limb mean 0.0063 would hold B2 and it
  would fail only B3; against the amended 0.0057 it fails B2 as well, which is the reading this section uses. Rebound at most 0.005 of the disk and undershoot at most 0.002 on every twin (L-TARGET's bounds).
- **B3:** the real EdgeHD master against its `_post` (`planetary judge`): C24 no lower than the default's, and band 2's gain no more
  than 2 % below the default's.
- **B4:** the owner's eye on the real master's strip, the default beside the refit.
- **Kill:** B1's mean under the shipped model's 18.2 %. Then the target is not what holds the learned gains back, and R10 stops.
- It becomes the default only if every bar holds and the owner says so. Otherwise the refit replaces the option's model, or nothing
  changes.

**What it needs.** The 54 twins (masters and truths) are in `D:/temp/tianwen-scratch/i1056/deploy` on DE1 and not in the repo; their
plans are (`training/planetary/r9_deploy_twins_plan.json`, `l_gains_s_warped_twins_plan.json`, `l_gains_s_blurred_twins_plan.json`, the
three maker scripts reading them from there, 2026-11-12), so the twins can be made again. CPU only: a twin scored against the aperture
truth takes 2 to 5 minutes.

#### Step 0 read: the stack did not move (2026-11-12)

`training/planetary/r10_gains.py step0` (glue only: every number is the CLI's) re-made held twin d024 from its plan row and seed, with a
CLI built at that branch's HEAD (the scratch `bin` folder and its `BUILT_FROM.txt` were rebuilt later by step B)
(`dotnet build src/TianWen.Cli/TianWen.Cli.csproj -c Release`; the commit subject "R10 step 0: r10_gains.py, glue that
re-makes a held twin with today's build and scores it against its October master", which differs from main's "docs(plans): the training
plans re-checked against the code, R10 pre-registered, and priority read from the Priority field (#2106, #2112) (#2108)" in no planetary
file): `planetary degrade` of the real EdgeHD 11 Jupiter SER with OPAL's maps, 600 frames, then `planetary stack`, then both masters
through `planetary sharpen --score-against aperture` against the ONE October truth, so only the master differs.

- **The master is bit-identical.** All 3 x 640 x 640 values equal the October master's: 0.00 % of pixels differ, maximum difference 0.
  The three truths the new run drew are bit-identical to October's too, so the degrade, the stack and the render all stand as they were.
- **So the scores are identical, to the third decimal:** the stack's band error 2.891 (3.098, 2.535, 3.039 in r, g, b) and the default
  arm's 2.414 (2.247, 2.273, 2.721), the limb profile error 0.0284, 0.0251, 0.0321 for the stack and 0.0043, 0.0096, 0.0067 for the
  default, the rebound 0.0000. The change is +0.00 % against R9's seed spread of 2.1 % (#817 A2, A3).
- **The October masters stand, and every later step reads them** (`D:/temp/tianwen-scratch/i1056/deploy`). No twin was re-stacked.
  The evidence is one twin, d024 (a deploy twin; the warped e and blurred f families differ only in the degrade's `--warp-rms` and
  `--static-blur`, and were not re-made), a bit-identical master being a stronger result than a score inside the noise.
- Scratch on DE1: the CLI `D:/temp/tianwen-scratch/i2112/bin` (the commit it was built from in `BUILT_FROM.txt` beside it), the
  re-made twin and the two scoring logs `D:/temp/tianwen-scratch/i2112/step0/d024`, the reading `step0/d024/step0.txt`.
- Note the bands here (default 2.414 on d024) are one twin's, not the 14's mean of 2.621 above.

#### Step A read: where the truth's own gains lose on the limb (2026-11-12)

`training/planetary/r10_gains.py limb` scored the 14 held twins' October masters through the CLI built at HEAD, `--score-against
aperture`, three arms, and `limb-read` tabulates the logs (`D:/temp/tianwen-scratch/i2112/limb/<twin>-<arm>.log`; each number is the CLI's,
the mean of r, g, b, then of the 14). **A** is the default. **B** is the truth's own gains (`--gains`, the three channels' own, read off
A's log) and nothing else, as the re-check ran them. **T** is B with `--target aperture`. The limb profile error is split inside and
outside the limb within 6 px (`PlanetaryMetrics.LimbReachPx`).

| arm | band error | by band 1 to 4 | limb | inside | outside | worst trough | worst rebound | worst undershoot |
|---|---|---|---|---|---|---|---|---|
| A, the default | 2.621 | 1.182, 0.719, 0.459, 0.260 | 0.0080 | 0.0203 | 0.0079 | 0.0016 | 0.0001 | 0.0001 |
| B, the truth's own gains | 1.801 (-31.3 %) | 0.735, 0.579, 0.348, 0.139 | 0.0117 | 0.0169 | 0.0324 | 0.0000 | 0.0000 | 0.0000 |
| T, B at the aperture target | 1.808 (-31.0 %) | 0.737, 0.581, 0.350, 0.140 | 0.0057 | 0.0110 | 0.0054 | 0.0022 | 0.0000 | 0.0000 |
| L, the shipped learned model (`--learned-gains`) | 2.143 (-18.2 %) | 0.778, 0.668, 0.469, 0.228 | 0.0125 | 0.0230 | 0.0338 | 0.0000 | 0.0000 | 0.0000 |
| LT, L at the aperture target | 2.153 (-17.8 %) | 0.783, 0.674, 0.470, 0.225 | 0.0067 | 0.0170 | 0.0070 | 0.0012 | 0.0000 | 0.0000 |

- **The truth's own gains' limb excess is OUTSIDE the limb, and it is the target.** B is better than the default inside (0.0169 against
  0.0203) and four times worse outside (0.0324 against 0.0079, on every one of the 14 twins, 0.0304 to 0.0364). The band errors differ by
  band, B below A in all four. Nothing is wrong inside the limb and there is no trough or rebound to read: B's worst of each is 0.0000.
- **Why:** `--gains` (and a learned model) restores toward the telescope target whatever `--target` is left at (`restoreToward` in
  `PlanetarySharpening.Sharpen`: given gains were fitted toward the telescope, #817, #1552), so the planet's model drawn outside the limb to
  the frame's edge is the telescope's, a pupil-only model, while the truth the score reads is carried to the aperture. The truth's own gains
  are the aperture truth's, so they belong with the aperture target; the sky just outside the limb is then drawn one diffraction too soft.
  T is that single change and nothing else.
- **T clears the adoption bar with no change to the code.** Mean limb error 0.0057 against the bar of 0.0080, below the default's on
  14 of the 14 twins (the highest are f005 0.0086, f002 0.0081 and f014 0.0081, against the default's 0.0102, 0.0107 and 0.0106), band error
  +0.4 % over B and -31.0 % under the default (the bar allows +2 %), worst rebound 0.0000 (at most 0.005), worst undershoot 0.0000 (at most
  0.002). The outside error falls most on the twins where the default's is largest (e002 0.0266 to 0.0155, f002 0.0231 to 0.0152, f014 0.0220
  to 0.0151). The worst trough is 0.0022 (the default's 0.0016), on d028; no bar reads it.
- **The shipped learned model has the same excess and the same cure.** L's limb error 0.0125 is 0.0338 outside (0.0079 for the default);
  LT, the same model at the aperture target, reads 0.0067 (0.0070 outside), below the default's 0.0080 and below L on 14 of the 14 twins, band error +0.5 % over L (2.143 to 2.153; the bar allows +2 %), worst rebound and undershoot
  0.0000, worst trough 0.0012. The model was fitted toward the telescope truth and loses nothing by being applied toward the aperture:
  what the target moves is the model drawn outside the limb, not the gains.

#### Step A result: adopted, the automatic target for given and learned gains (2026-11-12)

**The change.** Given (`--gains`) and learned (`--learned-gains`) gains take `PlanetarySharpenTarget.Auto` as derived gains do, the
aperture wherever every channel's cutoff is known (`restoreToward` in `PlanetarySharpening.Sharpen` is `TargetFor(options.Target,
cutoffs)` whatever the gains' source; it used to resolve with no cutoffs, hence the telescope, for given and learned gains). A target
asked for by name is taken as asked, so `--target telescope` keeps the old behaviour. Pinned by `GainsGivenOrLearnedTakeTheAutomaticTargetToo`
in the planetary sharpening tests.

**The bar, met by the arm the change makes the default** (the 14 held twins; T and LT were measured with an explicit `--target aperture`
on the pre-change build and equal the new default by construction, since the CLI passes `auto` straight through and `TargetFor` returns
the aperture whenever the cutoffs are finite; step B's `--learned-gains` runs went through the changed path): the truth's own gains' mean limb error 0.0057 against the default's 0.0080; band error +0.4 % (T over B, the bar
allows +2 %), and -31.0 % under the default; worst rebound 0.0000 (at most 0.005) and worst undershoot 0.0000 (at most 0.002) on every twin.
The shipped learned model gains the same way (limb 0.0125 to 0.0067, band error +0.5 %), which no bar asked for and which is why a change
to the rule, not an invocation, is the right shape.

**Which B2 limb bar applies from here on: the truth's own gains' limb error at the aperture target, 0.0057 through this build** (T). B
refits the gains against the aperture truth and measures them through the default invocation, which now restores toward the aperture, so
the bar is T's 0.0057 and never B's 0.0117 (that arm is the telescope target, `--target telescope`), nor the default's 0.0080 (the old
fallback; the refit has to beat the better of the two). The shipped learned model's 0.0067 through the same build is the number the
refit has to improve on. Rebound at most 0.005 and undershoot at most 0.002 on every twin stand.

**Not changed:** the derived gains, `TargetFor`, the aperture taper and the limb fix; the options' help text and the learned model
(its coefficients were fitted toward the telescope and are applied as shipped). The default arm A is unchanged by the rule (it never took
given gains).

#### Step B result: B1 holds, B2 and B3 fail, the refit is NOT kept (2026-11-12)

**What was fitted.** `r10_gains.py truths` ran the default arm with `--score-against aperture` on the 40 training twins (24 d, 4 e, 12 f;
16 warped or blurred), and read each twin's truth's own gains at the aperture from the log (`D:/temp/tianwen-scratch/i2112/truths/<twin>.log`,
2 decimals, as L-GAINS-S read the telescope's). `r10_gains.py train` then fitted `l_gains_s.fit`, imported and unchanged (the glow reading,
the ridge per colour, the strength by leave-one-out over the same ladder), with only those gains replacing the telescope truth's. Strength 1
in all three colours, leave-one-out squared error 609.11, 1171.34 and 1194.78 (the telescope-truth fit's 291.48, 545.93 and 606.34; the
two targets are different gains, so the errors say nothing about which fit is better). The model is
`D:/temp/tianwen-scratch/i2112/gains-r10-model.json`. `l_gains_s_model_cs.py` wrote it into `PlanetaryGainsModels.cs` (the commit "R10 step
B: PlanetaryGainsModels.cs written by l_gains_s_model_cs.py from the ridge fitted to the aperture truth's own gains (on trial until B1 and B2
are read)"), the CLI was built at it (`D:/temp/tianwen-scratch/i2112/bin`, `BUILT_FROM.txt`), and `score` ran `--learned-gains` on the 14 held
twins against the aperture truth (`i2112/refit/<twin>.log`). `check` read the built CLI's gains against the script's arithmetic on every
held twin: the worst band differs by 0.005, inside the 2 decimals the log prints. (The check ran on the scoring logs, so the build was
confirmed by the same run that scored, not before it.) Two held twins fall outside the training twins' glow range and take the derived gains
for one channel, as the model's rule says (d029's blue, glow 2.459 under 2.464; f014's red, 2.725 over 2.602).

| arm | band error | by band 1 to 4 | limb | inside | outside | worst trough | worst rebound | worst undershoot |
|---|---|---|---|---|---|---|---|---|
| A, the default | 2.621 | 1.182, 0.719, 0.459, 0.260 | 0.0080 | 0.0203 | 0.0079 | 0.0016 | 0.0001 | 0.0001 |
| LT, the shipped learned model | 2.153 (-17.8 %) | 0.783, 0.674, 0.470, 0.225 | 0.0067 | 0.0170 | 0.0070 | 0.0012 | 0.0000 | 0.0000 |
| R, the refit | **1.908 (-27.2 %)** | 0.756, 0.598, 0.379, 0.176 | **0.0063** | 0.0125 | 0.0055 | 0.0024 | 0.0000 | 0.0000 |
| T, the truth's own gains (the ceiling) | 1.808 (-31.0 %) | 0.737, 0.581, 0.350, 0.140 | 0.0057 | 0.0110 | 0.0054 | 0.0022 | 0.0000 | 0.0000 |

Per twin (band error, then limb profile error; rebound and undershoot are 0.0000 on every twin for R, so no twin is near its bar):

| twin | A band | LT band | R band | A limb | LT limb | R limb |
|---|---|---|---|---|---|---|
| d024 | 2.414 | 1.752 | 1.236 | 0.0069 | 0.0057 | 0.0045 |
| d025 | 2.161 | 1.624 | 1.230 | 0.0069 | 0.0054 | 0.0050 |
| d026 | 2.131 | 1.504 | 1.239 | 0.0071 | 0.0053 | 0.0061 |
| d027 | 1.987 | 1.647 | 1.197 | 0.0070 | 0.0057 | 0.0046 |
| d028 | 2.047 | 1.623 | 1.158 | 0.0057 | 0.0049 | 0.0047 |
| d029 | 2.079 | 2.036 | 1.647 | 0.0072 | 0.0076 | 0.0062 |
| e002 | 3.485 | 2.995 | 2.973 | 0.0132 | 0.0095 | 0.0077 |
| e005 | 2.976 | 2.576 | 2.382 | 0.0062 | 0.0063 | 0.0048 |
| f002 | 2.870 | 2.235 | 2.049 | 0.0107 | 0.0080 | 0.0080 |
| f005 | 3.183 | 2.664 | 2.477 | 0.0102 | 0.0082 | 0.0074 |
| f008 | 2.424 | 1.858 | 1.730 | 0.0059 | 0.0052 | 0.0068 |
| f011 | 3.350 | 2.961 | 2.813 | 0.0088 | 0.0082 | 0.0067 |
| f014 | 3.198 | 2.831 | 2.729 | 0.0106 | 0.0087 | 0.0084 |
| f017 | 2.384 | 1.835 | 1.855 | 0.0059 | 0.0051 | 0.0072 |

**B1 holds.** Mean band error 1.908 against the default's 2.621 is 27.2 % lower (the bar is 24 %), and the refit is below the default on
14 of the 14 twins. Against the shipped model (2.153) it is 11.4 % lower, below it on 13 of 14 (f017 is 1.855 against 1.835). It recovers 88
% of what the truth's own gains give (T, 1.808). **The kill does not apply**: the pre-registered line was a mean under 18.2 % and this is 27.2 %.

**B2 fails.** The limb error mean is 0.0063 against the bar of 0.0057 (the truth's own gains at the aperture target). It improves on the
shipped model's 0.0067, the number it had to beat, and on the default's 0.0080, but misses the bar the truth's own gains set. Rebound (worst
0.0000, at most 0.005) and undershoot (worst 0.0000, at most 0.002) hold on every twin. The shortfall sits on three twins where the refit's
limb is worse than the shipped model's, f008 (0.0068 against 0.0052), f017 (0.0072 against 0.0051) and d026 (0.0061 against 0.0053); on f008
and f017 it is also above the default's (0.0059). The outside error (0.0055, T's 0.0054) is no longer the problem, the inside is: 0.0125
against T's 0.0110.

**B3 fails.** The real EdgeHD master (`final-1011/out/jup-edgehd/master_2023-11-11-0244_2-MPO_auto.fits`, a 279 mm pupil 33 % obstructed as
`--auto` read it), sharpened by this build with the default and with `--learned-gains`, each judged against the capture's own `_post` by
`planetary judge` (read for the score only, never fitted to; `r10_gains.py b3`, `b3-read`; `i2112/b3`):

| arm | C24 (mean correlation, bands 2 to 4) | band 2: correlation, gain | band 3: correlation, gain | band 4: correlation, gain |
|---|---|---|---|---|
| default | 0.9520 | 0.882, 0.569 | 0.985, 0.742 | 0.989, 0.848 |
| refit | **0.9240** | 0.798, 0.563 | 0.981, 1.047 | 0.993, 1.041 |

C24 0.9240 is 0.0280 below the default's 0.9520 (the bar: no lower), so B3 fails on C24. Band 2's gain is 0.563 against 0.569, 1.1 % below
(at most 2 % allowed), which holds. The refit learned the gains on this master (glow 1.839, inside every colour's range) and they are far
from the derived ones (red 2.78, 7.02, 0.13 for bands 2 to 4 against 10.44, -0.99, 1.83): band 2's correlation falls 0.084 while bands 3 and
4 overshoot the post's energy (1.07 and 1.05 of it, the default's 0.75 and 0.86). A learned model fitted to the twins' truth does not agree
with the owner's `_post` on the one real capture it was made for, which is what B3 exists to say.

**Decision, by the keep rule.** B2 failed, so `PlanetaryGainsModels.cs` is restored to main's (the shipped model, byte for byte; `git diff
main` on the file is empty, and the test that pins it is untouched). The L-GAINS-S rule text and the model's doc comment name no
fitted-to target, so they are unchanged. The default is not changed. The refit stays only as the script (`r10_gains.py truths`, `train`,
`score`, `check`, `b3`), the model JSON in scratch and the commit that wrote it in this branch's history. **No B4**: there is nothing to
adopt, so no strip was rendered side by side; the two sharpened outputs the owner may still open are
`D:/temp/tianwen-scratch/i2112/b3/default/master_2023-11-11-0244_2-MPO_auto_sharpened.png` and
`D:/temp/tianwen-scratch/i2112/b3/refit/master_2023-11-11-0244_2-MPO_auto_sharpened_learned.png`. R10 stops at B: the option's model was
NOT replaced.

**What it does and does not say.** The aperture refit is a real gain over both the default and the shipped model on the synthetic twins
(-27.2 % and -11.4 % band error), so the telescope-versus-aperture target was worth correcting, which step A already did for the shipped
model. It is not enough to replace the shipped model, because the real capture does not agree (B3) and the limb inside the disc is
0.0006 short of the truth's own gains (B2). The glow reading alone does not carry the aperture truth's gains as well as it carried the
telescope truth's: what the refit gains over the shipped model is spent on the real master.

#### Step C: not run (2026-11-12)

The pre-registered rule made C conditional on B ("only if B holds"). B1 held but B2 and B3 failed, so the refit was not kept, and a
Saturn-sampling twin family would only have tested whether a model that already disagrees with the one real capture it was fitted for
carries to a second one. No Saturn twin was made or scored, no C bars were written, and `PlanetaryGainsModels.cs` is main's.

**What R10 concluded:**
- The default's target was part of the cost, and step A fixed it as a rule: given and learned gains take the automatic (aperture)
  target, which cut the shipped learned model's limb error from 0.0125 to 0.0067 (band error +0.5 %), pinned by
  `GainsGivenOrLearnedTakeTheAutomaticTargetToo`.
- The shipped learned model's -18.2 % on the 14 held twins stands, and the aperture refit's -27.2 % is real on the synthetic twins, but
  the real EdgeHD master's `_post` is the judge of whether a model deploys (G5/B3), and the refit loses there (C24 0.9240 against the
  default's 0.9520). The model option stays as shipped; nothing becomes the default.
- The October masters still stand (step 0: bit-identical re-stack of d024).

**What is left for #1552** (its list of what would make a gain model deployable stands unchanged, none of it done by R10): twins whose
air brackets the real master's own measured blur at the capture's own length; the limb's trough under a stronger band 3 (a term in the
fit or a floor); every other capture with a `_post`, the two Saturns included, fitted to its own twin first. A step C would start from
the Saturn captures' own twins (`planetary twin`), and from a fit that agrees with the real master's `_post` on EdgeHD first, since the
aperture refit shows that agreement is the part the glow reading does not carry.

### R11: why learned gains lose on the real capture (pre-registered 2026-11-12, #2116)

**The question.** R10's refit beat the default on the held twins and lost on the real EdgeHD master, where the owner's eye read it as more
contrast and less fine detail. Read from R10's logs afterwards (red, bands 1 to 4):

| gains | band 1 | band 2 | band 3 | band 4 |
|---|---|---|---|---|
| the 40 training twins, the truth's own (median) | -0.10 | 1.02 | 11.74 | -0.64 |
| the 40 training twins, derived (median) | 1.00 | 6.38 | 4.17 | 0.94 |
| the real master, derived | 1.00 | 10.44 | -0.99 | 1.83 |
| the real master, R10's refit | -0.25 | 2.78 | 7.02 | 0.13 |

On every twin the truth puts the lift in band 3 and almost none in band 2; the refit learned that and gave it to the real master, where the
default lifts band 2. The real master is outside the twins in measures the model does not read: the limb's edge at 0.1 cycles a pixel
0.277 (the twins' 0.31 to 0.54), a halo of 0.50 over 370 px (the twins' median 0.33 over 20 px), a 2-pixel lattice of 4.95e-4 (the twins'
largest 1.3e-5). Its glow, the model's one reading, is inside the range. So either the twins lack band 2 detail the real capture holds, or
the default and the `_post` (made from the same frames) both lift noise there. Step 1 decides which. The bars, the kill line and the
prediction are in #2116, written before any of it ran.

#### Step 1 read: band 2 of the real stack is detail, and the twins' is half noise (2026-11-12)

**Method.** `planetary stack --halves` folds the kept frames into two halves alternately by rank; `planetary judge <halfA> <halfB>` reads
each a trous band's correlation between them inside 0.9 radii, c. A band's share of repeatable detail in the full stack is w = 2c / (1 + c).
Nothing is sharpened and no `_post` is read. Three held twins, one a family, were re-made from their plan rows and stacked the same way,
and each full master judged against its truth (green), r. Glue: `training/planetary/r11_halves.py` (`real`, `real 0.5`, `twins`, `read`);
the build is R10's; scratch `D:/temp/tianwen-scratch/i2116`.

**One change from the registration, made before any number was seen:** `--auto` refuses `--halves`, so the real capture is the plain stack
at the measured defaults, the command the twins take. The plain stack keeps the best 10 % (539 of 5,392 frames) where `--auto` kept half
for the 2026-10-11 master, so the real capture was stacked both ways.

| capture | frames stacked | band 1 w | band 2 w | band 3 w | band 4 w |
|---|---|---|---|---|---|
| real, keep 10 % | 539 | 0.628 | 0.962 | 0.998 | 1.000 |
| real, keep 50 % (the 2026-10-11 master's) | 2,696 | 0.885 | **0.990** | 0.999 | 1.000 |
| twin d024 | 60 | 0.146 | 0.845 | 0.992 | 0.999 |
| twin e002 (warped) | 60 | 0.024 | 0.488 | 0.943 | 0.988 |
| twin f002 (blurred) | 60 | 0.035 | 0.649 | 0.986 | 0.999 |

The twins, sqrt(w) from the halves against r from the truth:

| twin | band 1 | band 2 | band 3 | band 4 |
|---|---|---|---|---|
| d024 | 0.383, 0.282 | 0.919, 0.859 | 0.996, 0.948 | 0.999, 0.974 |
| e002 | 0.154, 0.038 | 0.699, 0.345 | 0.971, 0.679 | 0.994, 0.880 |
| f002 | 0.188, 0.092 | 0.805, 0.590 | 0.993, 0.847 | 0.999, 0.941 |

- **V, the kill line, holds: Spearman 0.967 over the twelve twin bands (the bar 0.8).** The bar as registered is mostly the bands' own order,
  which any measure ranks; the stricter reading it also passes is that WITHIN each band the three twins rank by w as they rank by r (bands 1,
  2 and 3 alike: d024, f002, e002).
- **The read: the real capture's band 2 is repeatable detail**, w 0.990 at the master's own keep and 0.962 at the best tenth, both over the
  0.8 line. By the registration the twins are what is wrong, and R11 makes twins first.
- **The prediction holds, its reason does not.** Band 2's w is over 0.8, above every twin's (0.845, 0.488, 0.649) and 0.33 above their
  mean (0.661; the bar 0.1). The reason given was nine times the frames; a twin's master holds 60 frames (the best tenth of 600) against the
  real master's 2,696, which is 45 times.
- **What the twins taught the model.** On a 60-frame twin band 2 is 49 to 85 % detail and band 1 2 to 15 %, so the truth's own gains leave
  band 2 almost alone and take band 1 out, and lift band 3, which is clean. That is right for those stacks and wrong for a stack whose band
  2 is 99 % detail. The loss was not at fault; the twins stand for a capture forty-five times shorter than the one they were drawn about.
- **What it does not say.** sqrt(w) is above r on every twin band, most on the warped twin (band 2: 0.699 against 0.345): a blur or a warp
  both halves share is detail to this measure. So w 0.990 says the real band 2 is not noise; it does not say the default's gain of 10.44
  on it is the right one, and band 1 is not read (the 2-pixel lattice repeats across halves).

**What follows** (bars to be set in #2116 before each runs): twins at the capture's own length and keep, so their noise per band is the
real master's (their halves' w matched to the table above is the check, before any gain is fitted), bracketing its edge, halo and lattice;
then a model that reads the capture's own measures and is refused outside its twins on every reading; then #1552's remaining items.

#### Step 2a read: a twin of the capture's own length matches its noise and not its gains (2026-11-12)

Twin d024 made over the whole capture (5,392 frames; `planetary degrade --no-measure --limb-frames 150`, the colour passes side by side
and the frames written as they finish, which took a 600-frame twin from 950 s to 128 s with the same bytes), stacked at keep 0.5 as the
real master is (2,696 frames), judged and scored as registered on #2116 (`r11_halves.py full`).

| bar | registered | read | verdict |
|---|---|---|---|
| P1: band 2's w | at least 0.96 (real 0.990) | 0.992 (600 frames: 0.845) | holds |
| P2: red's band 2 gain, the truth's own | at least 3.3 (600 frames: 1.66) | 2.45 | fails |
| P2: band 3 lower in every colour | 11.18, 3.59, 9.02 at 600 frames | 10.12, 3.49, 6.14 | holds |
| P2: band 1 higher in every colour | -0.14, -0.50, -0.62 at 600 frames | -0.15, -0.73, -1.04 | fails |
| kill: P1 holds and red's band 2 under 2.5 | | 2.45 | **hit** |

- **Twin length is not the explanation.** The noise went (band 2's w 0.845 to 0.992) and the agreement with the truth did not come (r 0.859
  to 0.875; band 3's fell, 0.948 to 0.919). The halves agree with each other (sqrt(w) 0.996) far better than the master with its truth, so
  what is left in band 2 is shared by both halves: blur.
- **Red is the outlier.** Green's and blue's truth gains do lift band 2 (5.40 and 12.18); red's pupil cutoff is 0.230 cycles a pixel,
  inside band 2.
- **The derived gains moved toward the real capture's:** red's band 2 8.39 (the 600-frame twins' median 6.38, real 10.44), green 14.10
  (real 13.63), blue 14.23 (real 16.37).
- As registered, no full set of long twins is made; the twin's blur is looked at first.

#### The real side, every capture: read (2026-11-13)

A measurement with no bar, said on #2116 before it ran: the 15 Jupiter, Saturn and Mars sessions of the survey's manifest (1,669,875
frames; the 3 Venus sessions left out), each one `planetary stack --session --halves --no-sharpen --keep 0.5` (`r11_restack.py`), its
halves judged (`r11_restack_read.py`) and its limb edge and lattice read with no telescope named (`r11_restack_edge.py`). All 15 stacked,
in 2 h 9 min on the 16-core desktop with the de-rotated walk in batches (#2119: the EdgeHD capture at keep 0.5 699.5 s to 144.4 s, the
master and its halves the same bytes); the largest session, 540,651 frames, took 23 min.

| session | kept | w band 1 | band 2 | band 3 | band 4 | edge at 0.1 / 0.3 | lattice, largest |
|---|---|---|---|---|---|---|---|
| Saturn 2022-10-09 (colour by PIPP) | 2,298 | 0.998 | 0.997 | 0.990 | 0.985 | 0.233 / 0.129 | 9.4e-5 |
| Saturn 2026-10-07 11:34, 650 nm | 15,000 | 0.999 | 1.000 | 0.999 | 0.998 | 0.211 / 0.027 | mono |
| Saturn 2026-10-07 11:36, 530 nm | 15,000 | 0.999 | 1.000 | 0.999 | 0.998 | 0.249 / 0.086 | mono |
| Saturn 2026-10-07 11:39, 460 nm | 15,000 | 0.999 | 1.000 | 0.998 | 0.998 | 0.195 / 0.063 | mono |
| Jupiter 2021-12-16 11:34 | 17,202 | 0.997 | 1.000 | 0.999 | 0.999 | 0.159 / 0.380 | 3.0e-3 |
| Mars 2025-01-02 13:15 (640x480) | 20,000 | 0.987 | 1.000 | 0.998 | 0.994 | 0.054 / 0.052 | 4.7e-3 |
| Saturn 2021-12-16 11:18 | 20,817 | 0.996 | 0.997 | 0.992 | 0.988 | 0.380 / 0.570 | 9.4e-3 |
| Jupiter 2025-01-02 12:35 (640x480) | 30,000 | 0.971 | 0.998 | 1.000 | 1.000 | 0.109 / 0.033 | 1.6e-3 |
| Mars 2025-01-02 13:06 | 30,000 | 0.501 | 0.869 | 0.940 | 0.975 | 0.037 / 0.107 | 4.4e-3 |
| Saturn 2026-10-07 12:21, 650 nm | 35,000 | 0.999 | 1.000 | 0.998 | 0.998 | 0.213 / 0.159 | mono |
| Saturn 2026-10-07 12:23, 530 nm | 35,000 | 0.999 | 1.000 | 0.999 | 0.998 | 0.217 / 0.112 | mono |
| Saturn 2026-10-07 12:26, 460 nm | 35,000 | 0.999 | 1.000 | 0.999 | 0.998 | 0.172 / 0.129 | mono |
| Jupiter 2022-10-09 10:42 | 73,516 | 0.999 | 1.000 | 1.000 | 0.997 | 0.301 / 0.010 | 2.7e-3 |
| Jupiter 2024-12-15 12:33 | 220,779 | 0.940 | 0.986 | 0.996 | 0.993 | 0.386 / 0.022 | 2.5e-3 |
| Jupiter 2022-09-29 11:36 | 270,326 | 0.999 | 1.000 | 0.999 | 0.996 | 0.277 / 0.097 | 3.3e-3 |

- **Band 2 is repeatable detail on every real capture but one:** 0.986 to 1.000 on 14 sessions; the small Mars capture reads 0.869. The
  full-length twin reads 0.992, so at the real keep the halves no longer tell a twin from a real capture.
- **The 2-pixel lattice is in every Bayer capture stacked from its mosaic and in no twin:** 1.6e-3 to 9.4e-3 on nine sessions (the EdgeHD
  master 4.95e-4), 9.4e-5 where PIPP had made the colour, against the twins' largest 1.3e-5. A band 1 share near 1 on those sessions is
  therefore partly a pattern both halves share and is not read as detail.
- **The real Jupiters' limb edge at 0.1 cycles a pixel sits at or under the twins' range** (0.31 to 0.54): 0.109, 0.159, 0.277, 0.301 and
  0.386. The twins all model one telescope, so across captures this is loose.
- Nothing is adopted. The twin's two measured gaps to the real captures are its blur (step 2a) and the lattice it does not carry.

#### Step 2b read: in green the twin's blur is the colour defocus first, the layer at the telescope second (2026-11-14)

Registered on #2116 before the run: twin d024 at its whole length made five more times, each with one term of its blur taken out
(`r11_halves.py blur`): the layer at the telescope (`nolocal`), the per-colour defocus (`nodefocus`, `--bayer-defocus-nm 0,0,0`), the
scatter (`noscatter`, `--scatter 0`), the free atmosphere (`noair`, `--r0 2000`), and all four (`none`). Each is stacked, judged against
its GREEN truth (the band correlations below are green's) and scored as step 2a's twin was.

| arm | band 2 r | band 3 r | rise in band 2 | red's band 2 gain, the truth's own | derived band 2 gains r, g, b | edge at 0.1 |
|---|---|---|---|---|---|---|
| d024 (step 2a) | 0.875 | 0.919 | | 2.45 | 8.39, 14.10, 14.23 | 0.429 |
| `none` | 0.954 | 0.984 | 0.079 | 1.23 | 2.04, 2.25, 2.70 | 0.926 |
| `nodefocus` | 0.936 | 0.972 | 0.061 | 1.91 | 3.39, 3.76, 5.44 | 0.720 |
| `nolocal` | 0.906 | 0.944 | 0.031 | 1.48 | 7.69, 6.35, 11.25 | 0.478 |
| `noscatter` | 0.876 | 0.920 | 0.001 | 2.25 | 9.79, 10.99, 16.37 | 0.433 |
| `noair` | 0.875 | 0.916 | 0.000 | 2.00 | 9.23, 9.66, 15.18 | 0.438 |
| the real master | | | | | 10.44, 13.63, 16.37 | 0.277 |

| bar | registered | read | verdict |
|---|---|---|---|
| B1: the floor with no blur | `none` band 2 at least 0.95, band 3 at least 0.97 | 0.954, 0.984 | holds |
| kill: `none` band 2 under 0.92 | | 0.954 | not hit |
| B2: the single rises sum to 0.5 to 1.5 times `none`'s | | 0.093 against 0.079, 1.18 times | holds, so the arms are ranked singly |
| B2: a main term rises at least half of `none`'s (0.040) | | `nodefocus` 0.061; `nolocal` 0.031 | the defocus is the main term |
| B3: an arm whose red band 2 truth gain reaches 3.3 | | the highest arm is `noscatter` at 2.25 (the baseline d024 reads 2.45) | none |

- **In green the colour defocus is the twin's main blur, which the prediction had as the layer at the telescope.** Taking it out gives
  77 % of the rise that taking everything out gives; the layer gives 39 %, just under the registered half. Red is mixed: its truth gain
  falls more with the layer out (2.45 to 1.48) than the defocus (to 1.91), its derived gain more with the defocus out (8.39 to 3.39)
  than the layer (to 7.69). The prediction that the defocus moves
  red more than green was wrong too: green's truth gain fell 5.40 to 3.15 and red's 2.45 to 1.91.
- **The free atmosphere and the scatter do nothing a stack at keep 0.5 can see** (band 2 within 0.001), as predicted. The scatter does not
  move the limb edge either (0.429 to 0.433), so the twin's scatter term (0.032 with a 5 arcsec core) is too WEAK to be what the real
  master's low edge (0.277) is made of; its width was not varied. No arm reads an edge under the real one.
- **A blur term taken out LOWERS red's band 2 truth gain** (2.45 to between 1.23 and 2.25), so B3's 3.3 is not reached by removing blur:
  step 2a's missing red gain is not a term this twin has too much of.
- **With no blur at all the derived gains fall to 2.0 to 2.7**, far under the real master's 10 to 16 (10.44, 13.63, 16.37); the defocus
  and layer terms are what lift them toward that order of magnitude (the full twin reads 8.39, 14.10, 14.23). That is as far as the table goes:
  the full twin is off the real gains by 2.05, 0.47, 2.14, and two terms that do nothing to band 2 sit nearer in red and blue (`noscatter` off by
  0.65, 2.64, 0.00; `noair` by 1.21, 3.97, 1.19), removing the scatter alone moves blue by 2.14, the whole of the full twin's gap. The limb edge
  reads against taking blur out (every arm is above the real 0.277, the full twin's 0.429 included), and step 2a's red truth gain missed
  the registered 3.3. So the match is no finer than the shifts of arms called inert, and the open question is how much blur the twin
  should carry and how it is SPLIT: whether the real capture's blur is as much a colour defocus as the twin's.
- Nothing is adopted.

#### Step 2c read: a scatter as wide as the real master's halo does not make its soft limb (2026-11-14)

Registered on #2116 before the run: twin d024 at its whole length twice more, every other term as in step 2a, the scatter given a
core of 38 arcsec (370 px, the width of the real master's fitted halo) at 0.25 and 0.5 of the light (`r11_halves.py blur halo25
halo50`), stacked at keep 0.5, judged against the green truth and scored as step 2b's arms.

| arm | edge at 0.1 | fitted halo | band 2 r | red's band 2 gain, the truth's own | red's derived band 2, band 3 gains |
|---|---|---|---|---|---|
| d024 (step 2a), 0.032 with a 5 arcsec core | 0.429 | 0.32 of 18.4 px | 0.875 | 2.45 | 8.39, 3.27 |
| `halo25` | 0.422 | 0.31 of 20.7 px | 0.871 | 2.42 | 8.92, 3.31 |
| `halo50` | 0.393 | 0.32 of 28.0 px | 0.862 | 2.71 | 9.31, 3.92 |
| the real master | 0.277 | 0.50 of 370 px | | | 10.44, -0.99 |

| bar | registered | read | verdict |
|---|---|---|---|
| C1: `halo50`'s edge at 0.1 cycles a pixel | 0.20 to 0.35 (the real 0.277) | 0.393 | fails |
| kill: `halo50` at 0.38 or more | | 0.393 | **hit** |

- **Half the light scattered over 38 arcsec moves the edge by 0.036**, a quarter by 0.007. The prediction (near 0.21 to 0.26 and 0.32,
  the contrast falling by the scattered share) was wrong. The scattered light does reach the stack, as a smooth bell outside the
  limb; the limb fit's halo widens a little with it (18.4 to 20.7 and 28.0 px) and its share does not move (0.31 to 0.32).
- **The real master holds as much light outside its limb as d024 and more than a twin with no scatter at all, once each master's own
  sky floor is taken out.** The green plane's median in rings at 1.1 to 1.2, 1.3 to 1.4 and 1.4 to 1.5 radii (R 239.04 px), as a
  share of the median inside half a radius. The raw shares are NOT comparable across masters: they do not share a zero. The real
  master is sky-subtracted (its far corner, r of 1.6 R or more, sits at 0.01 % of its inner median, its minimum is -0.00036),
  while `noscatter`'s far corner sits at 0.43 % and d024's at 0.50 %, so `noscatter`'s flat 0.43 / 0.43 is its floor, not light
  beyond the limb. Raw:

  | master | 1.1 to 1.2 R | 1.3 to 1.4 R | 1.4 to 1.5 R |
  |---|---|---|---|
  | the real master (keep 0.5) | 0.35 % | 0.14 % | 0.09 % |
  | `noscatter` (step 2b) | 0.55 % | 0.43 % | 0.43 % |
  | d024 (step 2a) | 0.86 % | 0.59 % | 0.55 % |
  | `halo25` | 5.33 % | 4.52 % | 4.18 % |
  | `halo50` | 13.12 % | 11.20 % | 10.30 % |

  Above each master's own far-corner level (the same rings, as reproduced from the masters in review of this PR):

  | master | 1.1 to 1.2 R | 1.3 to 1.4 R | 1.4 to 1.5 R |
  |---|---|---|---|
  | the real master | 0.34 % | 0.13 % | 0.08 % |
  | `noscatter` | 0.12 % | 0.00 % | 0.00 % |
  | d024 | 0.36 % | 0.09 % | 0.05 % |
  | `halo25` | 1.86 % | 1.06 % | 0.71 % |
  | `halo50` | 4.67 % | 2.76 % | 1.87 % |

  So the two arms put about 5 to 23 times the real master's light out there (`halo25` 5 to 9, `halo50` 14 to 23), and whatever
  lowers the real edge is not light beyond the limb. The real fit's "0.50 of 370 px" is the limb fit's two bounds (`PlanetaryLimbFit.HaloFraction` keeps the share under 0.5,
  `HaloRatio` the width at most 64 cores, and 370 / 64 is 5.8 px): a stand-in for a limb that falls slower than the model allows,
  never a measure of scattered light. R11's opening table read it as one; this step's question came from that reading.
- The mapping of the limb fit's halo onto the twin maker's scatter was loose, as the registration said, and a pass would only have
  shown the mechanism able to make the edge. What makes the real edge low is still not known; the terms no twin carries are the
  atmosphere's dispersion within a colour and a registration that is weaker along the equator (R7).
- Band 2's agreement with the truth fell 0.013 with `halo50`, past the 0.01 predicted, and red's derived gains moved toward the
  real master's in band 2 only (9.31 against 10.44); band 3 moved away (3.92 against -0.99).
- Nothing is adopted.

#### Step 2d read: a blur common to every frame, up to 2 px, does not make the real master's soft limb either (2026-11-14)

Registered on #2116 before the run: the full-length d024 three more times with a Gaussian every frame passes before readout
(`--static-blur` 1, 1.5 and 2 px: `blur10`, `blur15`, `blur20`), stacked at keep 0.5, judged and scored as step 2b's arms.
Dispersion within a colour was set aside in the registration by arithmetic (a smear about 0.6 px long, which passes 0.994 at
0.1 cycles a pixel).

| | red's limb edge at 0.1 | fitted core, halo | band 2 r against the green truth | band 2 c between the halves | red's band 2 truth gain | red's derived gains, bands 2 and 3 |
|---|---|---|---|---|---|---|
| d024 (step 2a) | 0.429 | 4.81 px, 0.32 of 18.4 px | 0.875 | 0.985 | 2.45 | 8.39, 3.27 |
| `blur10` | 0.404 | 4.95 px, 0.32 of 18.5 px | 0.844 | 0.983 | 4.16 | 8.26, 3.37 |
| `blur15` | 0.384 | 5.13 px, 0.31 of 18.8 px | 0.797 | 0.980 | 6.30 | 8.63, 3.26 |
| `blur20` | 0.367 | 5.33 px, 0.31 of 19.0 px | 0.763 | 0.979 | 8.28 | 7.93, 3.66 |
| the real master | 0.277 | 5.79 px, 0.50 of 370 px (the fit's bounds) | | 0.981 | | 10.44, -0.99 |

- Band 2's w between the halves, which steps 1 and 2a report, is 0.992 for d024 and 0.990 for the real master; the column above
  is c (`judge-halves.log`), so 0.981 is not in conflict with 0.990.
- **D1 fails:** no arm reads an edge inside 0.20 to 0.35; the lowest, `blur20`, reads 0.367. The edge is monotonic in the blur.
  The registered kill line (all three at 0.38 or more) is missed by 0.013 on `blur20` alone, so the bars left a gap between 0.35
  and 0.38 and the verdict is said as it is: the bar is failed, the kill line is not hit to the letter.
- **D2 is not read**, since no arm passed D1. Its registration also named the wrong figure: 13.63 is GREEN's derived band 2
  gain of the real master; red's band 3 is -0.99. Red's derived gains barely move with the blur (band 2 7.93 to 8.63 against
  10.44) and band 3 stays positive where the real master's is negative.
- **The prediction was wrong by a wide margin** (0.35, 0.28 and 0.20 predicted; 0.404, 0.384 and 0.367 read). It multiplied the
  edge by the Gaussian's own transfer (0.45 at 2 px), which the plan already knew to be wrong: `training/planetary/r9-rules.md`,
  "2026-10-14, the finding that ends the edge reading as the model's input", gives the edge's response to a Gaussian as about
  exp(-0.09 sigma^2) on a master (2 px in the frames, x0.81). The edge is read against a fitted sharp model
  (`PlanetaryFinestBand.StackEdge`), so the cause is not settled here; the quadrature sum below explains the core's growth
  (4.91, 5.04 and 5.21 px expected, 4.95, 5.13 and 5.33 read) and says nothing of why the edge falls only to x0.94 of d024's at
  1 px where a Gaussian transfer gives x0.82. **A 3.2 px arm is not worth running:** the same finding shows the edge at 0.1
  stops tracking blur (twins blurred to 4.3 to 4.5 px read red 0.366, 0.386, 0.370, no lower than at 1.3 px; it "stops tracking
  blur at about 0.33 / 0.35 / 0.31, and the real master reads below that"), so no blur reaches 0.277. The 3.2 px sum is a
  free-radius figure only (next bullet).
- **The shape verdict is not drawn, because the fit is bimodal** (`r9-rules.md`: core and halo are "not readings a model can
  lean on"). The real row above (5.79 px, 0.50 of 370 px) is the FREE-radius mode (radius 240.12). The arms' fits sit at radius
  239.10 px, the held mode; with the radius held at the ephemeris's (`--plate-scale 0.1032`) the real master reads core 4.77 px,
  halo 0.24 of 19.9 px. Like for like the real core is already under all three arms (4.95, 5.13, 5.33) and beside unblurred
  d024's 4.81 with 0.32 of 18.4, so the blur widening the core and leaving the halo (0.31 of 19 px) is not shown to
  miss the real shape, and the 3.2 px sum has no solution in the held mode (sqrt(4.77^2 - 4.81^2)).
- **The blur costs agreement with the truth and not between the halves:** band 2 against the green truth falls from 0.875 to
  0.763 at 2 px while the halves stay at 0.979 to 0.983, where the real master's read 0.981. The halves therefore cannot tell
  how much such a blur the real capture carries.
- **The static blur is the first term to raise red's band 2 truth gain by a lot** (2.45 to 4.16, 6.30 and 8.28; step 2c's
  `halo50` read 2.71, a rise of 0.26) **and the first to pass the registered 3.3**: step 2a's P2 asked for at least
  3.3 and step 2b found that taking a blur term out only lowers it. By interpolation a blur of about half a pixel would read
  3.3; that was not run and is not a calibration.
- Nothing is adopted. Of the terms no twin carries, two remain. One is a registration that is weaker along the equator (R7): a
  smear with a direction, which a round Gaussian does not stand in for. The other is the documented standing explanation of
  the low 0.277 (#1561; the R10 "Why the real master lay outside every twin" bullet, the learned-gains rule, `r9-rules.md`
  436 to 443): real Jupiter's limb falls faster than the Minnaert law the twins are rendered with and the limb fit models, and
  the edge reading takes that for blur. #1561 is not set aside by this step; if it holds, no blur arm can reach D1, and #2116's
  next step must test it (a twin rendered with a steeper limb law) beside R7.

#### The real master sharpened both ways, looked at with the owner; R11 parked (2026-11-14)

Not registered, so it adopts nothing. The owner asked to see what the gains learned on the Hubble twins do to a real frame.
The real EdgeHD master of step 1 (`real-keep50`, keep 0.5, unsharpened) and the full-length twin d024 were each sharpened by
`planetary sharpen` (280 mm, 37.5 % obstructed, 610, 535 and 460 nm) with the derived gains, the default, and with
`--learned-gains`; the real master lies inside the learned model on all three channels.

| | red's gains, finest first | green's | blue's |
|---|---|---|---|
| derived | 1.00, 10.93, -0.88, 1.99 | 1.00, 13.10, -0.74, 1.25 | 1.00, 17.34, -2.76, 1.37 |
| learned | -0.16, 2.31, 2.73, 1.01 | -0.24, 4.03, 1.83, 1.18 | -0.25, 2.85, 5.06, 0.57 |

- **To the eye the derived gains are the better picture**, the owner's judgement and the session's: more of the festoons, the
  ovals and the belts' texture, the limb a little darkened on one side; the learned gains give a clean, softer disk with no
  ring. The derived gains stay the default, as they were.
- **The real master's two halves, each sharpened by the same gains and judged against each other** (`planetary judge`, the
  correlation inside 0.9 radii):

  | band | as stacked | derived | learned |
  |---|---|---|---|
  | 1 (finest) | 0.794 | 0.676 | 0.934 |
  | 2 | 0.981 | 0.909 | 0.984 |
  | 3 | 0.999 | 0.995 | 0.998 |

  So most of what the derived gains bring out in band 2 repeats between the halves (0.909, which is 0.952 for the whole
  master by 2c / (1 + c)), and it costs repeatability against the stack's 0.981; the learned gains do not cost any. This reads
  noise, not truth: a real capture has none.
- **On the twin, against its truth,** the learned gains take the green error over bands 1 to 4 from 2.143 as stacked to 1.640.
  The derived gains' figure from this run (4.485) was scored against the truth through the pupil while they aim at the aperture,
  so it is not a comparison; L-GAINS-S and R10 above hold the matched ones.
- **Why the picture and the score disagree:** the learned gains are fitted to the truth's error on twins, and by the edge
  reading a twin's limb is sharper than the real master's (0.37 to 0.43 against 0.277). Either the real capture carries a blur
  the twins lack, or real Jupiter's limb falls faster than the Minnaert law the twins are rendered with and the edge reading
  takes that for blur (#1561). Both leave the learned gains fitted to something the real master is not; they beat the derived
  gains on the twins' score and not to the eye on the real master. That gap is what R11 was after, and it is still open.
- **Parked by the owner on 2026-11-14.** Where R11 stands: the real band 2 is repeatable detail (step 1); the twin's blur in green
  is the colour defocus first and the layer at the telescope second (2b); a wide halo (2c) and a blur common to every frame
  (2d) do not bring the twin's edge to the real master's, and step 2d's read above says why no blur can. Two terms are
  untested: a registration weaker along the equator (R7) and a limb law steeper than Minnaert (#1561). To pick it up: register
  a step that tests them on #2116 first. The sheets are on DE1: `D:/temp/tianwen-scratch/i2116/blur/r11-step2b-arms.png`,
  `r11-step2d-arms.png` and `sharp/r11-real-sharpened.png`; the sharpened masters and logs under `sharp/`.

## Rules in full (moved from CLAUDE.md, 2026-10-09)

CLAUDE.md keeps one line per rule; this is the full text it carried, with the measurements behind
each rule, moved verbatim. The four live-capture rules are in `live-planetary-capture.md`, under the
same heading. The section's introduction, as it stood:

A CPU-first planetary stacker, **completely separate** from the deep-sky `Imaging.Stacking` pipeline
(star-quad align + sigma-clip rejection don't apply to a featureless disk). Batch pipeline, live
streaming stacker, benchmarks: `docs/plans/planetary-stacking.md`. Live-capture drivers, controls, the
fake's noise model, the recenter loop: `docs/plans/live-planetary-capture.md`. Rules that bite:

- **`PlanetaryMaster` is the single shared "accumulators -> master" finalize**, so the batch and live
  masters can never drift.
- **The planetary corpus is read, never written** (`docs/plans/planetary-restoration.md`, R0): `planetary survey`
  registers every capture into one manifest (a content id per capture, so a copy shows as a duplicate; a FITS folder
  only when its DATE-OBS span says VIDEO, at 5 fps or more, since a file count cannot tell it from deep-sky subs),
  `planetary convert` makes a video SharpCap saved one FITS a frame the SER it should have been (checked against the
  files' bytes and DATE-OBS text, which is how FITS.Lib's dropped millisecond zeros were found), and
  `planetary crop` cuts a window tracked on the disk that keeps EVERY frame (a PIPP crop does not), the Bayer phase (an
  even origin), each frame's origin, and the source's header and trailer BYTE FOR BYTE (`SerReader.CropTo`: a `SerWriter`
  copy writes a new header, which lost a capture's time zone), verified before it is kept. The originals stay (the
  user, 2026-09-29); a crop is a working copy on the SSD. Every write goes through `ScratchSpace`, which asks the drive
  and keeps its reserve (109 GB) free.
- **A planet's orientation comes from `PhysicalEphemeris`, never from an image** (R1): the IAU pole and System III,
  checked against Horizons to 0.0025 degree. Two traps it found: **the pole angle is referred to the pole of DATE** (to
  the ICRF's it is 0.15 degree off by 2024), and **Meeus's central meridians are corrected for phase** (his example is
  0.43 degree from the geometric meridian Horizons and WinJUPOS give).
- **Saturn's rings are drawn from the ephemeris, never fitted** (S1, `SaturnRings`, #1231): their plane is the equator, their tilt the
  planetocentric sub-observer latitude, and the render draws them in depth order with both shadows. **The limb fit models them too** (S2,
  #1232, `LimbFitOptions.Rings` from `OptionsFor`): each ring's level free, both shadows, both ends of the axis tried, a start from the
  rings' reach (`StartRinged`), and within a cell a ring's covered and shaded shares NESTED, never multiplied (the product darkened every
  shared edge twice). **The B and A rings carry a slope across their width** (`LimbFit.RingSlopes`, S4, #1184): with flat levels their real
  structure (B brightening to the Cassini division, A dimming outward) stretched the fitted globe up to 1.1 %, and so put every model drawn
  from the fit outside its limb; C's and the division's slopes ran away and stay flat. **A metric reads Saturn as its globe and its rings**
  (`MetricDisk.Rings`: `ClearRadiiAt` for the sky and what the sharpening keeps, `RingTouched` skipped by every limb read), and **a limb
  profile compares planets over the same PIXELS** (`PlanetaryMetrics.LimbReachPx`), never the same radii. **Read an OPAL Saturn map through
  `PlanetMap.FilledZonally`**: a quarter of it is holes where the rings hid the globe, and the samples within 2 degrees of a hole read at a
  tenth of their row.
- **A disk's centre and scale come from `PlanetaryLimbFit`, a forward model, never the centre of mass or an edge
  detector** (R1): Jupiter darkens to its limb, so the blurred image's steepest point lies inside it. **Always model the
  phase**: its brightness asymmetry is first order in the angle (10 degrees ignored put a centre 2.7 px off). Its start is
  `PlanetaryLimbFit.Start`, never `PlanetaryDisk.BoundingBox`, whose mean-plus-three-sigma threshold halves a stack's disk.
  It missed WinJUPOS's hand-set outlines by up to 1 px and 1.7 %; the evidence points at the outlines, and R2's rendered
  truth decides. **Its model evaluation is the whole cost and runs on every core with one walk's bits** (#1106: rows gather
  into their own cells, a cold fit's searches run at once; never a reduction across bands), 2 to 3 s a cold fit. **So does
  where each COLOUR lies**: a colour master's planes are moved onto green before the demosaic by their own limb fits
  (`PlanetaryChannelAlignment`, #1202; the atmosphere's dispersion, 6.4 px red to blue on 2022-10-09), never by correlation
  or any measure that weighs brightness, which takes a colour's own belts and poles for a shift (0.45 px on R5a's twin, whose
  dispersion is known). A sub-plane's photosite phase is taken out, and the two greens read zero when that is right. **A live
  view's colours are read ONCE, by its Derive** (`PlanetaryLiveLimb.Channels`), and every later master is moved by that reading
  before it is sharpened (`TryAlign`): a limb fit per colour costs seconds, and a master comes several times a second.
- **Which telescope took a capture is read off its frames, one-sided** (R1, `tianwen planetary aperture`): **a measured
  cutoff is only a LOWER bound** on the aperture, and **spikes say Newtonian, their absence says nothing** (a Blue read 2.4
  minutes after its Red read 18.3 through one Newtonian), least of all over a halo clipped at black. `Imaging/Optics` is R2's
  too: **a plain FFT screen is 28 % short of Kolmogorov** without subharmonics, and **a small render grid prints a four-fold
  halo** of its own.
- **A synthetic capture is compared through `PlanetaryCaptureStatistics`, one routine for it and the real one** (R2, `tianwen
  planetary degrade`), and three things in it bite. **The disk's motion is the limb fit's** (single frames, `LimbSeeingRms`): the
  global aligner's shift carries its own error, larger than the seeing on 2022-09-03 (0.71 px of a 0.96 px reading). **An 8-bit
  sky's camera terms are fitted through the rounding, pixel by pixel** (`SkyByPixels`): its rounded mean is not its level, its
  spread is set by the mean alone, and a sky that slopes over the frame widens any pooled fit. **A statistic is read against its
  spread over seeds** (`--seed`): at 3,000 frames the quality's lag-1 wanders 67 % between seeds, so a 10 % band on it tests nothing.
  **A twin's level is the planet's own, not the frame's** (`PlanetaryDegrade.ShownLevelGain`, S3, #1233): a capture's level is read
  through the blur, which carries a tenth of a small globe's light out of 0.8 radii. **A warped frame keeps the light that reached the
  pupil** (one gain a frame; the twin replays the real flux, so the warp's jitter counted twice). **A Saturn twin draws its rings with
  radial structure** (`SaturnRings.Structured`; the limb fit's four flat levels read a real division at 0.4 of the globe, flat rings
  at 0.01) and the statistics read Saturn's sky and halo around its rings (`RingFootprint`).
- **The planetary stack's defaults ARE the measured best, and today's recipe is one switch away** (the enhanced pipeline, #1159):
  `PlanetaryStackOptions` defaults to the gradient, plain correlation, clamped Lanczos-3 and a reference of the best 1,000 at half
  the frames; `PlanetaryStackOptions.Legacy` and `planetary stack --legacy` are the recipe before. **The rolling stack (live capture,
  the GUI's playback) takes the gradient and the plain correlation, never Lanczos-3** (`RollingWindowOptions`, `.Legacy` the recipe
  before), measured as it runs by `tianwen planetary live` through the node's own loop (`LiveStackLoop`): Lanczos-3 folded two fifths
  as many frames a second, and at the defaults below it still falls behind (#1272: 82 and 80 % graded, over 1 s behind, most masters
  rebuilt, where the plain correlation grades 99 and 96 %), though its masters are sharper. **The rolling stack folds its best quarter and
  keeps its reference in place** (`RollingWindowOptions.KeepFraction` 0.25, `ReReferenceInPlace`, #1174; `.Legacy` folds every frame
  and rebuilds): it keeps up with 216 and 250 frames a second (99 and 96 % graded, under 0.75 s behind), where folding every frame fell
  behind with every recipe and folded its whole window again on nearly every master, mostly as its reference aged out of the 500-frame
  window. **A pixel no folded frame reaches reads 0** (`RollingWindowStacker.UncoveredWeight`, #1319): kept in place, the window is never
  folded again from nothing, so an eviction leaves rounding in the weight and the sum, and where no frame now reaches (an edge the
  planet drifted from) their ratio was garbage, -3.17 to 1.16 on the twin, which threw the scorer's limb fit (1.6 to 7.1 for one
  recipe). A covered pixel holds a frame's whole score, so half the least folded score separates the two. **Judge a live stack by the frames it GRADES a second (it must see every one) and its rebuilds by cause (`RebuildCauses`),
  never by how far its window's end moved**, which a rebuild jumps. Frames are
  many, so no step may grow faster than linearly in them (the user, 2026-10-02). **A test that
  depends on one of these choices pins it** rather than inheriting a default the next measurement may move. **Lanczos-3's clamp
  applies only where every tap is non-negative** (`Image.Lanczos3Finish`): it is PixInsight's rule for non-negative data, and on a
  sky at zero with its noise its denominator vanished (a stacked reference read 1e17). A run is de-rotated
  unasked only once the planet's turn moves its disk's middle a pixel (`PlanetaryDerotationOptions.MinimumTurnPx`,
  `PlanetaryStackResult.TurnPx`), its planet read off the capture's path (`PlanetaryCaptureName`); **whether the limb fit's north
  was right is incidental**, the run's quarters decide it (graded by the gradient, the fixture's limb fit had it upside down).
- **A recorded capture's best stack is `PlanetaryBestStack`, ONE routine for `planetary stack` and `tianwen-fits`' Best stack**
  (Shift+K on a SER, #1159): the batch stack at its defaults, de-rotated by `DerotationFor`, sharpened by `Sharpen` (the fallbacks
  worded), both masters written under `OutputPaths`' names beside the capture; the telescope a profile gives through `PupilFor` (the
  owner's obstructions by design), the viewer's from its panel (`PlanetaryTelescopePersistence`) or the capture's own header (#1179). The GUI has no SER playback: its
  planetary stack is the live capture's rolling one. The planet and a mono capture's filter are the panel's choice or the name's
  (`PlanetaryCaptureName`), said before the run: a name that gave none left the sharpening the preset's, blurred and ringed. **A
  planetary master names its planet in `OBJECT` (`PlanetaryStackOptions.Planet`), and a frame whose `OBJECT` names a planet opens
  in `StretchMode.Planetary`**, the stretch `planetary stack`'s preview is rendered with (`StretchMode.ForFrame`, ONE rule for the
  viewer, the thumbnail and `tianwen view`): the deep-sky auto-stretch lifted a stack's 3e-5 sky thirty thousand times, and linear
  showed its 0.07-to-0.3 range as a dim disk on a grey sky. **The batch stack runs on every
  core and gives the same bits as one walk**: a fold in bands of OUTPUT rows (`ParallelFor.RunBands`, each pixel gathering into its own
  cell), each frame's own work in batches on aligner and matcher twins (`PlanetaryFrameBatches`), folded in the order given; never
  split a fold across FRAMES, whose sum is ordered (233 s to 55 s for 3,000 frames, byte-identical).
- **A planetary master is sharpened by `PlanetarySharpening`, ONE routine for `planetary stack`, `planetary sharpen` and the live view's
  Derive** (`PlanetaryBestStack.DeriveGains` seeds the wavelet dials through `WaveletDerivation`, ONE for the viewer's stacked view and
  the GUI's capture, and keeps the limb it fitted, `PlanetaryLiveLimb`, so every later master, whatever the dials, is drawn outside the
  limb as the batch draws it, through the batch's own window, `PlanetaryLimbWindow`: equal to it outside the limb on every twin and the real
  Red, #1201; the limb belongs to the capture, so Reset keeps it and another file or capture start clears it) (#1159): a trous gains derived through the limb's edge against the limb fit's sharp model through the pupil's diffraction, the stack's
  white noise floor and the planet's disk, with **no sharpening drawn outside the limb** (#1171, `PlanetaryLimbFix.ModelToFrame` since
  #1681): there the planet's own model through the pupil, the truth's smooth diffraction glow, to the frame's edge, handed back to the
  stack only near a window edge the frame runs past, its faint sources laid on it as stacked (feathered back from 1.5 radii to the
  window's inscribed circle before, `ModelFeathered`, an option), but for a moon (a local maximum of the stack keeps its sharpening, `PlanetaryMetrics.CompactSources`,
  #1181, wherever it lies: one beyond the window is sharpened by the same gains in a window of its own, the live view's by its dials,
  `PlanetaryLimbWindow.PasteMoonsBeyond`, #1211). **A moon is a source above the PLANE its surroundings make, never only above its box's
  median, and is kept as its own light on what is drawn about it** (#1301, `PlanetaryMetrics.PeakAbovePlane`, `PlanetaryDering.KeepMoon`): on a
  steep glow a noise maximum stands above the median, and blue's beside a ring tip was kept whole, glow and all, a hard-edged disc; read every
  CHANNEL's moons, since one colour's glow alone can raise one. **A diffraction PSF's grid spans twice the extent it is used over** (`PlanetaryRender.DiffractionGridFor`: the renderer's fine
  frame, the model's window): an aperture's edge spread falls only as one over the distance, and on 128 samples the truth's glow died past
  1.6 radii while the model's ran 12 to 25 % short (#1213); a twin's frames carry the pupil's far wing only with `--far-wing`
  (`DegradeOptions.FarWing`, #1222), since the twins' calibrated scatter stands in for that light and no one fraction fits both. The sharpening's side lobes outside the limb WERE the dark limb: bounded (#1168) floored the negative one at the sky, a black
  band, and let the positive ones through up to the stack's seeing glow, faint arcs, strongest on the lit side (the twins show the same,
  so it is never a capture's misfit). A model swapped in without the feather left a square seam at the window's edge at a deep stretch,
  and anything divided by a model that falls to nothing rang. Without a telescope `PlanetaryDefault` with the limb kept as
  stacked. **The derived gains are the truth's, and anything past it is the strength OPTION, never the default** (the owner, #1251;
  `PlanetarySharpenOptions.Strength`, `--strength`): the gains fitted to a texture target with bands 2 and 3 at that many times the
  truth (`PlanetaryWaveletGains.Boost`), the disk still to its own model and the finest band at its truth gain; never multiply
  derived gains (the layers overlap, and it multiplies their oscillation). **"The truth" is the planet through the pupil's own
  diffraction**: undoing the telescope too (`PlanetarySharpenTarget.Aperture`, `--target aperture`, #1366) is an option, never the
  default, since it divides by the edge's kernel where that kernel is a guess and lost on three twins of five, though it lands
  nearest the posts on real captures; score such an arm with `--score-against aperture`. **Read a gain set by its FILTER**
  (`PlanetaryWaveletGains.Transfer`, printed by `planetary sharpen`): a negative band 3 beside a large band 2 makes no dip, and the
  truth's own joint gains swing so too (#1251). The posts sit at about 1.5 to 2.5; the panel's
  `PlanetaryStrength` is never saved, so a launch starts at the truth. **One Derive fits every stop**
  (`PlanetarySharpening.StrengthStops`, `DerivedGains.GainsAt`, #1314), each bit for bit a derivation's at that strength, so a stop
  chosen after it switches the dials at once (`ViewerState.ChooseStrength`). **Every channel keeps its own derived gains**
  (`DerivedGains.ChannelGainsAt`, `WaveletSharpenOptions.ChannelGains`) while the dials hold the derivation's: one set for all put a colour
  master's green and blue 3e-3 and 5.5e-3 of the disk from the batch; a new stop goes into that list, never a second one. **A
  planetary master opened as a file gets the stacked view's own layer** (`LiveStackPreviewSource` on a `FixedMaster`, `OBJECT` naming the
  planet, sharpening off until asked), never a second sharpening path, and **a Save writes what is on show** (`ShownDocument`). **A SER's
  view is one switch, Frames / Live / Best** (`ViewerState.ChoosePlanetaryView`, #1314 part 2): Best runs `PlanetaryBestStack` once and
  shows its master behind the same layer with the run's own stops (`PlanetaryBestStackResult.Layer`), never opens the sharpened file, and
  each view keeps its own dials. **The derived dials never clamp at a master's peak** (`SliderOptions`, `Clamp = false`): the batch keeps
  what it lifts past it, and the ceiling put a Best view 0.27 of the disk from the batch at strength 1.5. **Saturn is sharpened
  as Jupiter is** (S4, #1184): the sharpening is kept inside the globe and the rings' footprint
  (`ClearRadiiAt` at most 1) and the model is drawn past it; its limb's edge is the polar arcs alone, true to about 0.15 cycles a pixel, and
  the raw edge still beat a physical kernel fitted short of that. **Its globe turns under rings that stay where they lie** (S5, #1234):
  a de-rotation never moves a `RingTouched` pixel nor reads a source under one, and its colours are read by their ringed limbs, a ringed
  fit starting from `StartRinged`. **The window is the frame MIRRORED, never zero-padded**: zeros
  gave the moon finder a noiseless sky and it freed a tight crop's border (2022-10-09, `ATightCropsSharpeningLiftsNoSkyAboveTheStackOutsideTheLimb`),
  and **the metrics' sky on a crop with none past 2.5 radii is the farthest tenth past 1.3** (`PlanetaryMetrics.SkyLevel`, which errs large).
  **A colour master's finest band is kept as stacked** (`PlanetarySharpenOptions.ColourFinestBand`, #1187), the other gains fitted around
  it: it lies above a colour plane's own Nyquist, and its derived gain (12 to 20) lifted the CFA's residue into a lattice. Read a colour
  lattice PER CHANNEL: it cancels in the luminance. **A colour master of Jupiter or Saturn is balanced to that planet's own colour AFTER the
  sharpening** (`PlanetaryColourBalance`, #1212: one gain a channel to OPAL's reflectance through the eye's response, and a saturation about
  that colour only when asked, never about grey, which turned the whole disk yellower; the sharpening reads each channel's edge through its own
  diffraction, and a saturation mixes the channels; the live view's Derive keeps the same balance with its limb and every master it draws takes
  it last, `PlanetaryLiveLimb.Balance`). **Its saturation is 1 by default and 1.4 an option** (the owner, 2026-10-06; `EyeSaturation`,
  `--colour-saturation`): shown, 1.4 moved each pixel 0.002 to 0.003 in OKLab, a tenth of what the eye tells, and the camera's own matrix
  (`planetary colour --camera`, `PlanetaryColourBalance.GainsThrough`, #1279 rule E) lifts the chroma 1.45 to 1.52 times as invisibly; Jupiter's
  true colour is that pale, and what is SEEN is the look (#1273, #1277). **The balance goes through that matrix by default** (the owner,
  2026-10-12), found by the camera the master's `INSTRUME` names, which a stack carries over from its SER header; a camera with no QE curve
  is balanced by its gains alone (the ASI224MC and ASI678MC have their own curves since 2026-10-16, #1525, #1526): "The camera's own colour
  matrix (#1279, rule E)" above. **A camera matrix from spectral curves is a least-squares FIT onto the CIE functions**
  (`CameraColorMatrix.ComputeCamXyz`, through their Gram inverse), never the curves' projections, which read red as green (a 5D Mark II's red
  row came out 11.99 and -12.07 against dcraw's measured 2.07 and -1.32; pinned against dcraw in `CameraColorMatrixTests`). **Saturn's globe is read where its rings leave it clear** (S6, #1235; `MetricDisk.RingTouched`, the rings
  take the globe's gains), and **an OPAL apparition's I/F factors come from its own readme** (`PlanetaryColour.ReadmeFilters`), never a
  constant: Saturn's move 15 % between years. **A balanced master's planetary stretch takes ONE black point** (`ImageMeta.IsColourBalanced`,
  read from CBALSAT and set by `PlanetaryColourBalance.Apply`, #1229): its sky is zero in every channel and only its noise differs, so a
  black point a channel rendered it navy; an unbalanced one keeps a black point a channel. **A master's colour is compared with a post
  AS SHOWN, never by its linear planes** (`PlanetaryReferenceJudge.ReadShown`, #1273): the preview's mid-tone lift bends each channel
  before the sRGB curve, so a master is shown at 1.7 to 2 times the chroma its planes read, and a study read linear against shown was void
  for it. **A colour look is a RENDERING, never a master** (`PlanetaryColourLook`, `tianwen planetary look`): a curve on each pixel's OKLab
  chroma about GREY, its hue kept (about the planet's mean it pushed every zone and ring past grey to blue); `ColourLook.Boosted` is the
  owner's S-curve by eye, a taste four posts share (built from three, it met the fourth within 25 % on three captures of four);
  `ColourLook.Posted` moves each pixel about the PLANET's own colour (C2, a (spread, mean) per planet, resolved by `For(planet)`, #1305),
  **fitted through the routine that ships**: ported from a fit read as shown it missed a post by 26 %, since the look works linear. The
  linear masters are what is processed further; in the viewer it is the tone popover's choice (#1277), a looked COPY swapped in for a master on show and back, never the file, made by `PlanetaryColourLook.Prepare` / `OnMaster`, the one routine `planetary look` runs. **Every twin is sampled coarser than its optics resolve**
  (the pupil's cutoff `p / (lambda N)` past Nyquist, 0.61 to 0.94 cycles a pixel; `PlanetarySharpenResult.Cutoffs` reports it), while the
  outside captures are sampled finer (0.23 to 0.53): anything acting near the cutoff is unread on those twins (#1279), and `--finish cutoff`
  (the low-pass there) stays an option: on the one oversampled twin (#1281) it took 12 % of red's band error and 2 to 4 % of green's and
  blue's. **A twin that stands in for a long capture is calibrated at that capture's length**: trial 11's, met at 300 frames, read 0.87 to
  0.93 of the real's single-frame edge width at 2,600. **The derived gains are already a Wiener**, so a
  finish that shrinks the noise again (`--finish wiener`) or moves their strength to where the stack has contrast (`--finish adaptive`) made
  every twin worse (#1279). **Nor does shrinking each band against the master's own noise before them pay** (#1313, `--shrink`, an option:
  within 0.3 % on the twins, less shared detail on the real captures): a master's two halves (`planetary stack --halves`) read its noise
  band by band, and every master read holds at least 6 times its noise from band 2 up, so a shrink takes detail, not noise. **Nor does
  reading the Wiener target's noise off those halves, ring by ring** (#1373, `PlanetarySharpenOptions.NoiseHalves`, `--noise halves`, an
  option), though a demosaiced plane's noise is not white: it closed a ninth of the colour twins' gap to their own best gains and cost the
  mono twins 5 to 21 %. That gap is the gains' SHAPE (the twins' own take a colour master's finest band to nothing and lift band 3, the
  derived lift band 2), not the noise. **Check what a reference IS before reading it**: the
  12-inch SCT Jupiter's PNG is its raw stack, not a post (scale and band energy said so; the source thread's post #6 confirms it).
  **It needs the planet, the instant and the telescope** (a master carries its capture's span, DATE-OBS to EXPTIME, for the
  instant). Measured on the twins it leaves under a third of legacy's error; the free gain fit oscillates where the edge reads the finest
  band low and still lands near the truth, while the non-negative fit leaves every twin worse than unsharpened. **Floored alone rang
  OUTSIDE the limb, above the sky, on a twin with no ghost too**, where the band error (inside 0.9 radii) and the undershoot (below the
  sky) never read: judge a limb fix by `LimbProfileError` on the twins AND by eye on a real capture, hard-stretched about its sky, since
  the limb channel read truest on the twins and rang out to 1.3 radii on 2022-09-03 Red. `LimbRebound` reads a ring above the sky but
  not a soft limb, so it failed R3's rule; a dark trough at the limb is left (#1171). **The edge reads its own noise floor where the seeing passes little at 0.3 cycles a pixel**, so judge it on
  a core-and-halo kernel, never a single Gaussian.
- **A stack is scored through `PlanetaryMetrics` and `tianwen planetary measure`** (R3), and **a truth-free metric judges a real
  capture only once it ranks candidate stacks as its truth-based twin does on a synthetic one** (Spearman at least 0.8). The limb's
  undershoot does (+0.95); the two halves' agreement does not (it sees noise, never a per-band gain or the blur), and waits on R7's
  measured PSF. **A real capture is judged against its own `_stack`/`_post` through `tianwen planetary judge`** (`PlanetaryReferenceJudge`,
  #1250), never by a display picture's raw values: the reference is placed (scale, turn, mirror) on each plane's detail equalised by rank and
  band-passed at matched PHYSICAL scales, clear of the limb, then tone-matched by histogram before any band is read.
- **A frame's quality is read in the MID bands, never the finest, and `tianwen planetary grade` measures an estimator** (R4). At
  8 bits a frame's finest scale is its noise: the Laplacian (the stack's default until #1159) ranks the twin's frames at +0.19 against their
  true transfer, its score is white from frame to frame (lag 1 0.01, the real capture 0.08) where the seeing is coherent, and its
  selection stacks no better than none. The gradient, `FftHighBandEstimator` at 0.06 to 0.12 cycles a pixel and the **reference
  gain** (a frame's least-squares gain per a trous band on the stack of every frame, noise-unbiased) rank at +0.87 to +0.99. **Never
  judge a quality statistic read by the Laplacian**: R2's quality spread and lag 1 were noise. **Register onto a truth with
  `CorrelationRegistrar`** (not whitened, peak climbed by Newton's method), never a phase correlation, which follows the noise.
  **A keep is chosen where it is used, after the sharpening** (#1083, `planetary keeps`): a raw stack's best band 1 keep is 5 to 10 %,
  a sharpened one's about half the frames (through the limb's edge a third less error on every twin). Per-frequency selection gains
  little once restored, and Fourier burst accumulation's weights read each frame's own noise, so a Wiener on their transfer over-restores.
- **A twin's blur varies over the disk only with a layer at an altitude** (#1071, `planetary degrade --high-r0`, `PlanetaryDegrade.Layered`):
  each field point's PSF splits into its tilt (the warp) and its tilt-removed blur, blended by tents; without the layer every frame is made
  byte for byte as before. **A real capture's coherent quality needs the still layer to renew in place** (`--local-renew-ms`, about 200 ms):
  no wind at the pupil gives the real capture's band 2 lag 10 (0.35).
- **On a single 8-bit frame phase correlation places a patch 3 times worse than a plain cross-correlation** (R5: 1.11 against
  0.35 px, `AlignmentPointMatchingTests`), and every stack is worse for it. `PlanetaryStackOptions.WhitenedCorrelation` and
  `CaptureStatisticsOptions.WhitenedCorrelation` switch the global aligner and the alignment points (the stack plain by default
  since #1159, the statistics since #1394; R2's calibration read them whitened). **A warp statistic read whitened is the matching's noise**
  (1 px injected moved it 0.04): read it plain, the default (`--whitened-correlation` reads it as R2 did), and with the one alignment-point
  default both verbs take (`CaptureStatisticsOptions.DefaultAlignmentPatchSize`).
- **A dewarp is judged against the TRUE warp, at the mesh the stack applies, never at the points alone** (R5 part 2): `planetary degrade`
  writes `<capture>.warp`, `tianwen planetary dewarp` scores against it. On 2022-09-03 the points read 11 to 19 % of the warp and
  the mesh (48 px reach) applies 0 to 3 %, so the stacks never moved; pooling (`WarpPoolFrames`) and the median geometry
  (`MedianGeometry`) change neither. A warp that varies over less than a patch cannot be followed by that patch.
- **A stack's resampling kernel is its own blur, and a correlation's peak is CLIMBED** (R5 part 3). Bilinear at sub-pixel phases
  spread evenly averages to its triangle, sinc^2 an axis in transfer (0.81 at 0.25 cycles a pixel): `PlanetaryStackOptions.Interpolation`
  (Lanczos-3 lifts band 1 10 to 12 %; it and a stacked reference are the defaults since #1159), pinned by `PlanetaryResamplingTests`. A disk's correlation peaks in a
  cone, and a parabola through it locked frames 0.2 px off along the belts, so the unwhitened path climbs the Fourier-interpolated
  surface (`PhaseCorrelation.ClimbPeak`, the one climb; never a second). **The three-cornered hat (`tianwen planetary registration`)
  credits two estimators that share an error with too little, SILENTLY**: rank registrations with no truth only in a triple the
  twin's recorded motion clears (a limb fit and AutoStakkert's track both read the outline). The literature behind all of R4 to
  R9: `docs/architecture/planetary-literature.md`.
- **A frame the camera corrupted in readout scores zero, everywhere a frame is graded** (R5a): `FrameGrader.IsCorruptReadout` (a band
  of full-scale rows ending abruptly; an overexposed Moon's fade is never one) is what the batch stacker, the live one and the capture
  statistics grade through (`FrameGrader.Grade`). Four frames in 30,000 of the Uranus-C capture carry their top rows at 255, the
  Laplacian's sharpest line, so one was every stack's reference and pulled the statistics' disk a quarter radius off. **So does a frame
  whose planet the frame's edge cuts, or which holds none** (#1237, `FrameGrader.IsCutOrEmpty`), while one frame in twenty is whole
  (`DropsCutFrames`): an untracked Dobsonian drifts the planet out of its field, and 2022-10-09's Saturn stacked a second, partial planet
  from such frames. The planet is its largest blob, so a moon at the edge cuts nothing, **found at a level set from the sky and its own
  peak** (0.3 of the way from the 10th percentile to the 99.9th, `PlanetaryDisk.SkyQuantile`, `SmearLevel`), **never from the frame's
  mean or spread**, which a disk filling much of the frame lifts: at the mean plus three deviations every frame of the owner's 2021-08-19
  Jupiter and of the three outside Jupiters read as EMPTY, so with none whole the test was off without a word and half a planet was a
  stack's reference (#1307); the cut test's `lit` is the lower of the mean plus one deviation and that level. The blob holds half the light
  above the level (`PlanetShare`) or the level lies in the noise, and a stack that keeps its cut frames says so (`FramesCutKept`).
  `SelectBest` keeps no zero while any frame scores above it. **A straight line INSIDE the frame cuts it too** (#1291, `PlanetaryDisk.CutInside`): a planet that ran off the camera's sensor
  and that PIPP's crop re-centred has its cut away from the frame's edge, and the gradient took that straight edge for the run's
  sharpest (one such frame was the reference of every stack of the owner's 2021-08-19 Saturn, and every stack carried the seam). No blurred
  limb steps from the dark into the planet along a line, so it is read at one deviation above the mean, where a cut through a ring's dim
  light still shows. **So does a frame the telescope's MOTION smeared** (#1300, `FrameGrader.SmearRatio`, `PlanetaryDisk.Elongation`): its
  planet more than 1.5 times as elongated as the run's median, read from the same blob as the cut test. **And so does a frame whose planet
  is DIM** (#1307, `FrameGrader.DimRatio`): its peak above the sky under half the run's median, from cloud, a bump or defocus. The
  grader divides by the frame's brightness squared, so a dim frame's noise reads as detail (a blurred last frame was 21:54:54's reference
  once its planet was found at all); and **a frame whose box finds no planet is graded over its planet's own blob**, never the whole frame. A frame smeared as the scope moved was 2021-08-01's
  reference, and every frame registered against it left the master's edges covered by none; no frame of four tracked captures passes
  1.06. **A batch master is cropped to where 0.95 of the frames' weight reached** (`CropToCoverage`, `--no-crop`; the deep-sky
  `LargestCoveredRectangle(coverage)`), read off a tally of the frames' FOOTPRINTS (`PlanetaryCoverage`), never the weight the stack
  folds, which per-point quality weighting makes lower on the sky (read off it, the crop cut down to the planet); after the demosaic
  and never into the planet's `Footprint`, so one night's mono stacks differ in size and `PlanetaryComposition.Register` moves each
  onto the reference's grid. **A capture's span is its frames' earliest and latest TIMES, never its first and last frames** (#1292,
  `CaptureSpan`): PIPP writes a capture sorted by quality, whose first frame was taken mid-run, and every epoch, quarter, turn and DATE-OBS
  reads the span; a de-rotation whose north the run cannot tell is not done (`NorthUnread`). **A long run saved as many files is
  one SESSION** (`PlanetaryCorpus.Sessions`: one folder, frame size and colour, each file within 10 minutes of the last; `planetary stack
  --session`, `--epoch`, #1308): stacked as one run carried to its middle, 2022-09-29's 46 minutes had 5 to 6 times less noise than one file
  and kept all of its detail. **A mono chain is split by the filter its file names say AFTER it is chained** (#1336): a filter wheel keeps
  every filter in one folder, so a chain of every file mixed red, green and blue, and a filter's own files lie further apart than the gap.
  **A file stacked as part of a session takes the session's north** (#1347; `PlanetaryDerotationOptions.North`,
  `LuckyImagingStacker.ReadNorthAsync`, `planetary stack --session NAME --each-file`): read once from the session's first and last files,
  hours apart, where one file's own quarters, minutes apart, can tie on a bland globe (one Saturn file of 30 read it turned over, 0.02008
  against 0.02009). A given north keeps the limb fit's axis and takes, of its two ways round, the one nearer it.
  **A keep sweep grades a capture file once** (`planetary stack --grade-cache DIR`, `FrameGradeCache`, #1351): what is each frame's OWN
  (its score, a cut planet, its elongation, its brightness) is kept per file, keyed by the file's path, size and time, the estimator's
  `CacheKey` and the layout and region; what depends on the run (smeared, dim, the cut frames dropped) is decided again, so a session reads its
  files' grades. A second arm on a 70,000-frame session skipped 101 s of its 448 and gave the same master bit for bit. **A new estimator owes
  a `CacheKey` naming every parameter that moves a score**, or a cached grade answers for a different one.
- **A colour master is sharpened per channel, and that UNMIXES colour, it does not add it** (#1295): on the twins it moved the globe, the
  rings and the gap toward the truth, where sharpening the luminance alone and keeping the stack's colour (`LuminanceOnly`,
  `--sharpen-luminance`, an option) left them as mixed as the blur made them. Read a colour change against a truth
  (`ColourAgainstTruth`, printed by `--truth`), never by eye on one capture: a real Saturn's teal gap fringe, which the option removes,
  appears on no twin.
- **An alignment point's patch is cut at the EXACT global shift** (`PlanetaryTile.ExtractLumaAt`), and a mesh is built on it: a residual
  is the local warp alone. Cut at the rounded shift, a residual had to carry the fraction, which a patch along the belts cannot place,
  so every mesh locked to the whole pixel: a mesh stack off by up to half a pixel, and a 3x Bayer drizzle with 17 % of red and blue empty.
  **A point's plain correlation SHRINKS the shift it reads** (#1081): its two Hann windows, fixed where the point is, pull the peak
  toward no shift, so a clean 16 px patch reads 0.54 of a rigid shift and the twin's points a sixth of its warp, with little scatter.
  Shifting the window undoes the shrink and lifts the noise more; a gain on the readings leaves less warp at the points and a worse
  stack (`PlanetaryStackOptions.MeshGain` stays one). **Dense points pay instead** (16 px patches 4 px apart: band 1's error 0.020 to
  0.042 under a global stack on two twins, adoption #1195), and **`MaxAlignmentPoints` (64) caps any grid**, which hid it while the cap was silent; every host now says when it cut one, in ONE
  wording (`FeatureDetector.PointsInWords`: "64 alignment points of 112, capped", #1412).
  **Judge a point estimator against its Cramer-Rao bound** (#1082, `AlignmentPointMatcher.Bound`, `planetary dewarp`): plain sits 4.6
  to 11 times it on the twins; the maximum-likelihood weight IS plain against a stacked reference (identical readings); Loefdahl's
  square difference (`PlanetaryPointEstimator.SquareDifference`) reads the shift unshrunk and reaches the bound on a clean rigid shift,
  but scatters a pixel on a twin (#1207), and beats plain only on the dense grid, so it goes with #1195 or not at all.
  **Each point keeping its own best frames is an option, never the default** (Strata's Warp+; `PlanetaryStackOptions.PointKeep`,
  `--point-keep`, #1350): on #1071's layered twin it lost to the frame's own keep at every keep (1.2 to 1.9 % more band error, 2 to 7
  times the time), and **even an oracle that knew each point's true quality lost to one that knew each frame's** (0.3 to 1.0 %): 73 % of a
  point's quality is its frame's, and choosing point by point and blending between the points gives back what the own part gains. Strata's
  gain is a lunar field's, many isoplanatic patches wide; a planet's disk is one or two. **A point's choice blends between neighbours only**
  (the tents reach one `AlignmentPointSpacing`): reaching the mesh's 48 px, a pixel took a vote of a dozen points' sets and half the loss was that.
  **Bayer drizzle to the sensor grid beats the demosaic above a plane's Nyquist, UNSHARPENED; nothing past the sensor grid pays** at a
  warp of 0.6 px. **Sharpened as the pipeline sharpens, the demosaic stays the colour default until the owner says otherwise** (#1091):
  on 2026-10-03, once a colour master's finest band was kept as stacked (#1187), drizzle lost seed 1 (4.49 against 4.37); re-read on
  today's pipeline (#1092) it wins both seeds, at a whole photosite and at the half photosite that is now **drizzle's default drop**
  (`PlanetaryDrizzleOptions.DefaultPixfrac`, 4.01 and 4.41 against the demosaic's 4.24 and 4.59). Read those margins against the
  derived gains' own swing: every drop's unsharpened stack is within 0.4 % of a whole photosite's, while the finest-band edge reading
  the gains are fitted through moves 0.01 to 0.12 between them and one drop's error 17 %. Drizzle does not remove the CFA lattice; the
  gain did, by lifting it. **A luminance from the drizzle's planes in the demosaic's colours is a verb, not the default** (`planetary compose
  luminance` then `lrgb`, #1330): on the twins its mono sharpening lifted the CFA residue 28 times near Nyquist (0.02 to 0.56 %) and red took
  green's detail; on the real captures its lattice was half to a twentieth of the demosaic's, and its detail against the posts did not beat it.
- **A planet is de-rotated through the spheroid, as ALBEDO, and only from sources inside 0.9 radii** (R6, `PlanetaryDerotation`,
  `PlanetaryProjection`, which the render shares): the limb darkening and the Sun's lighting belong to the viewing geometry, so each
  sample is relit by Minnaert's law (carried as brightness, 46 % of a rendered rotation went, as albedo 99.3 %), and nearer the limb a
  stack is its blurred edge, which a relight blew to 195 times its peak. **North comes from agreement, never the limb fit alone**: two
  stacks' (`planetary derotate`), or a run's first and last quarters inside the stacker, or two stacks of ONE filter in a compose, all
  through `PlanetaryDerotation.AgreementBothWays`; turned over, the planet turns backwards. **A mono camera's stacks are composed by
  `PlanetaryComposition`** (`planetary compose` and its step verbs, #1278): each moved onto the reference's disk by its own limb fit
  FIRST, then de-rotated on that shared disk, since a de-rotation turns only what lies inside 0.9 radii and leaves the limb and the
  rings where they were. Its IR luminance is an option (`--lrgb`), never the default: IR blurs a thin ring feature more than blue does.
  **Each frame is carried inside the stacker** (`PlanetaryStackOptions.Derotation`, part 2): its field beneath the registration in the
  mesh, registered against the reference turned to its own instant, the disk fitted on a STACK of the best frames (one 8-bit frame's
  north scattered 8 degrees). **Two stacks of one camera are moved onto each other with ONE north**: each its own turned the image by
  the fits' difference, 2.9 degrees, which alone read as a de-rotation worse than none. **A night's zonal drift is below what two
  stacks of that night agree on** (part 3, `planetary drift`): stacks of different frames differ in local geometry by about half a
  pixel (0.2 at one instant), both colours alike, more than a jet moves in any run here, and a red-green floor cannot see an
  achromatic error. A belt's latitude is right to half a degree (`planetary belts`); no wind is read from one night.
- **The spectral ratio (R7 part 1, `planetary spectral-ratio`) cancels a static CONVOLUTION, never a static phase**: the telescope's
  still layer adds to the air's phase before the PSF forms, so read as free air alone it put the calibrated twin's 8.5 cm at 5.71.
  **An 8-bit sky's noise is its pixels' own spread from frame to frame**, never the camera model's rounding twelfth (a sky that rounds
  to one value nine times in ten spreads half as much, and took the ratio over one). And a warp the registration leaves cannot be
  told from the seeing over the band an 8-bit capture's noise leaves (to about 0.12 cycles a pixel).
- **A stack's blur is its lucky frames' own** (R7 part 2, `planetary blur`): the frames ranked 1 to 5 % add 0.33 to 0.43 px of
  equivalent Gaussian to the best 1 %. **The limb fit's kernel is not the stack's in the finest bands**: its halo sits at the
  two-Gaussian model's bound (49.9 %) on every capture measured and it reads bands 1 and 2 at 0.61 to 0.83 of the true transfer,
  so it is never an inverse's kernel as fitted. **A limb kernel is the TOTAL blur, the telescope's diffraction included** (part 3): it
  is fitted against a sharp disk, while a twin's truth is rendered through the diffraction limit, so set it against the scene rendered
  WITHOUT diffraction (`planetary blur --map`), never against the truth; there it holds within 6 % in bands 2 to 4. **An inverse
  with it lands as far past the truth as the kernel is too wide** (part 4, `planetary inverse`, the kernel over the pupil's own
  diffraction): Richardson-Lucy restores bands 2 to 4 about 4 % past the truth with 7.6 times the oracle's undershoot, and band 1's
  kernel is the model's tail, not a measurement (0.05 to 0.19 at 0.3 cycles a pixel against a true 0.28; #1120).
- **A per-band gain is fitted JOINTLY over the a trous bands, never one band at a time** (R8 part 1, `planetary ceilings`, on the
  twins' per-frame PSFs from `planetary degrade --psf-truth`): the bands overlap in frequency, and band by band the gains left 40 %
  more error than the best isotropic filter on the calibrated twin, jointly 4 %. An exact 2-D kernel is worth 13 to 21 % beyond that
  filter, and weighting each frame per frequency only 2 to 4 % on the kept frames.
  **An inverse set to one band 3 is judged by what its knob does to the OTHER bands** (part 2, `planetary inverses`): one noise scale
  on a power-law prior, holding band 3 down against a kernel about 5 % too blurred there, cut band 1 until the Wiener did worse than the
  stack it restored, while Richardson-Lucy's count lifted every band together. Its sky held at zero is what keeps Richardson-Lucy and
  L1-L2 out of the limb's trough, and that trough is (b')'s r^-3 wing more than any gain's ringing: a single Gaussian rang less.
  **Wavelet gains derived from the blur and the noise are only as good as the kernel's finest bands** (part 3, `planetary gains`,
  `PlanetaryWaveletGains`): with a twin's true kernel they come within 3 to 11 % of the per-band ceiling, with the limb's they put 11 to
  19 on the finest layer, whose transfer is the model's tail (#1120). A gain fit also needs the planet's DISK as a term of its own
  (the limb fit's sharp model through the kernel): no spectrum of the interior sees the limb, and without it the gains oscillate.
  **A ring below the sky is a composite kernel's negative lobe, and two things make one** (follow-up 1, `planetary ringing`): a band lifted
  past the truth (every linear filter that did, rang) and a steep cut (a hard-regularised Wiener rang with no band above 1.013). So hold
  the COMPOSITE non-negative, never just the transfer under one; a floor at the sky stops both. Read a composite through a twin's true
  kernel: through a transfer measured against the truth, its noise sets the negative mass (the stack's own blur read 0.88).
  **Sharpen the limb as its own channel** (follow-up 2, `planetary dering`, `PlanetaryDering.LimbChannel`): take the limb fit's model
  through the kernel out, sharpen the residual, put the model back through the diffraction alone. The presets' ring fell under 0.015 of
  the disk and their limb profile became 11 to 64 times truer; feathering the gains at the limb removes the ring but not the rind.
- **The finest band is read off the limb's EDGE, never the limb fit's kernel** (R8 follow-up 3, `planetary finest-band`,
  `PlanetaryFinestBand`): bin the stack by distance from the limb fit's outline at a tenth of a pixel, 16 px either side, the belts
  flattened by the zonal brightness, and divide its line spread's transform by the sharp model's through the diffraction. It reads 0.3
  cycles a pixel within 0.011 of a twin's oracle where the kernel said a fifth of it; check it on the truth's own edge first (a warped
  stack's limb fit fails that). Another year's spectrum is no object below 0.2 cycles a pixel: the belts change by a third.
  R8's gains through the edge improve a stack (0.92 against 1.415) where the kernel's doubled its error, but miss the true kernel's by a
  quarter to two fifths: band 1 runs to 0.5 cycles a pixel and the edge is noise past about 0.3 (step 4, #1140, is the kernel there).
- **A moon read is the kernel's SHAPE and DIRECTIONS, never its level** (R8 follow-up 4, `planetary finest-band --moons`,
  `PlanetaryMoonProbe`, `GalileanMoons`): its model is analytic in frequency (a disk drawn in pixels and moved by a phase read a blur 4 %
  high), and its normalisation is the light in its square, which a halo leaves (the twins' square held 66 to 83 % of the moon), so it
  read every twin's oracle too high; a wider square lands its rim on the planet's glow. Three moons at three distances read the
  registration's tilt anisoplanatism on a real capture, so a moon bounds the disk's kernel, never gives it. Every stack's kernel is wider
  along the planet's EQUATOR (only the limb places a frame along the belts): read a kernel in sectors before calling it round. But
  that anisotropy is not measurable off the limb (part 2, `planetary elongated`): the POLAR limb is a poor edge (darker, past the zonal
  profile's reach), and an oracle read along the equator is starved of the planet's power past 0.4 cycles a pixel, so never trust a 2-D
  oracle interpolated from it. A blind multi-frame deconvolution (torchmfbd, run as a reference through `planetary lucky-frames` and
  `planetary score`, part 3) leaves its PSFs at the diffraction limit on these undersampled 8-bit frames: the kernel past 0.3 cycles a
  pixel is unmeasured on a real capture, and the one probe left is a defocused burst on a night (#1155).
- **A ghost is taken out as what is NOT ROUND, never as a fitted copy's strength** (R7a, `planetary ghost`, `PlanetaryGhost`): no round glow
  tells a copy's round part from scatter, so read and remove the copy's non-round part (`PlanetaryGhost.Shell`), from where the planet's own
  blurred limb has died away (8 px past the 2 % edge), with the moons out of the copy and out of every read. A non-round read about that edge
  is biased by whatever moves it: judge a removal against the plane before the ghost through the SAME source. The 2022 shell is a smear
  along one axis of the alt-az mount (L only; every filter's blur is elongated that way next to the limb, so that night's kernel must be).

### The rules as CLAUDE.md carried them on 2026-11-03

CLAUDE.md was cut to one line per rule on 2026-11-03 (it had passed the 150,000-character limit), and the rules added there since 2026-10-09 lived only in it. This is the section's full text as it stood, moved verbatim, so nothing it said is lost; where it and the 2026-10-09 text above differ, this one is the later.

A CPU-first planetary stacker, **completely separate** from the deep-sky `Imaging.Stacking` pipeline
(star-quad align + sigma-clip rejection don't apply to a featureless disk). Batch pipeline, live
streaming stacker, benchmarks: `docs/plans/planetary-stacking.md`. Live-capture drivers, controls, the
fake's noise model, the recenter loop: `docs/plans/live-planetary-capture.md`. The restoration programme
(R0 to R9, Saturn S1 to S6, the enhanced pipeline): `docs/plans/planetary-restoration.md`; its literature:
`docs/architecture/planetary-literature.md`. **Every rule below in full, with the measurement behind it:
`planetary-restoration.md` and `live-planetary-capture.md`, "Rules in full (moved from CLAUDE.md,
2026-10-09)"**; read it before changing what a rule names. One line per rule here:

- **`PlanetaryMaster` is the single shared "accumulators -> master" finalize**, so the batch and live
  masters can never drift.
- **Live capture: camera ADU normalises to [0,1] at the stream boundary** (`LiveCameraFrameStream.DeepCopy`);
  the stream layout derives from the ACTUAL frame, **NOT** the camera's `SensorType`; **no driver call crosses
  onto the render thread** (it stages, the capture loop drains + applies). Preview defaults to **linear**
  (`StretchMode.None`).
- **The planetary corpus is read, never written** (R0, `planetary survey` / `convert` / `crop`): a crop keeps
  EVERY frame, the Bayer phase and the source's header and trailer BYTE FOR BYTE (`SerReader.CropTo`, never a
  `SerWriter` copy); every write goes through `ScratchSpace`, which keeps the drive's 109 GB reserve.
- **A planet's orientation comes from `PhysicalEphemeris`, never from an image**: the pole angle is referred to
  the pole of DATE, and Meeus's central meridians are corrected for phase.
- **Saturn's rings are drawn from the ephemeris, never fitted** (`SaturnRings`, #1231), and **the limb fit models
  them** (`LimbFitOptions.Rings`, `StartRinged`, #1232: a ring's covered and shaded shares NESTED, never
  multiplied); **B and A carry a slope** (`LimbFit.RingSlopes`, #1184). **A metric reads Saturn as globe and
  rings** (`MetricDisk.Rings`, `ClearRadiiAt`, `RingTouched`), **a limb profile compares the same PIXELS**
  (`PlanetaryMetrics.LimbReachPx`), and **an OPAL Saturn map is read through `PlanetMap.FilledZonally`**.
- **A disk's centre and scale come from `PlanetaryLimbFit`, never the centre of mass or an edge detector**;
  **always model the phase** (10 degrees ignored put a centre 2.7 px off); start from `PlanetaryLimbFit.Start`,
  never `PlanetaryDisk.BoundingBox`. Its evaluation runs on every core with one walk's bits (#1106; never a
  reduction across bands). **Each COLOUR is placed by its own limb fit** (`PlanetaryChannelAlignment`, #1202),
  never by correlation or any measure that weighs brightness; **a live view reads its colours ONCE, by its
  Derive** (`PlanetaryLiveLimb.Channels`, `TryAlign`).
- **Which telescope took a capture is read off its frames, one-sided** (`planetary aperture`): a measured cutoff
  is only a LOWER bound; spikes say Newtonian, their absence says nothing. A plain FFT screen is 28 % short of
  Kolmogorov without subharmonics; a small render grid prints a four-fold halo.
- **A synthetic capture is compared through `PlanetaryCaptureStatistics`, one routine for twin and real**
  (`planetary degrade`): the disk's motion is the limb fit's (`LimbSeeingRms`); an 8-bit sky is fitted through
  the rounding (`SkyByPixels`); **a statistic is read against its spread over seeds** (`--seed`: lag-1 wanders
  67 %, so a 10 % band tests nothing); a twin's level is the planet's own (`PlanetaryDegrade.ShownLevelGain`,
  #1233); a warped frame keeps the pupil's light; a Saturn twin's rings are structured (`SaturnRings.Structured`,
  `RingFootprint`).
- **The stack's defaults ARE the measured best, and the recipe before is one switch away**
  (`PlanetaryStackOptions.Legacy`, `--legacy`, #1159). **The rolling stack takes the gradient and plain
  correlation, never Lanczos-3** (`RollingWindowOptions`, #1272), **folds its best quarter and keeps its
  reference in place** (`KeepFraction` 0.25, `ReReferenceInPlace`, #1174), and **a pixel no folded frame reaches
  reads 0** (`RollingWindowStacker.UncoveredWeight`, #1319). **Judge a live stack by the frames it GRADES a
  second and its rebuilds by cause (`RebuildCauses`), never by how far its window's end moved.** **No step may
  grow faster than linearly in frames** (the user, 2026-10-02). **A test that depends on one of these choices
  pins it.** **Lanczos-3's clamp applies only where every tap is non-negative** (`Image.Lanczos3Finish`). A run
  is de-rotated unasked only past `PlanetaryDerotationOptions.MinimumTurnPx`, its north decided by the run's
  quarters, never the limb fit.
- **A recorded capture's best stack is `PlanetaryBestStack`, ONE routine for `planetary stack` and `tianwen-fits`'
  Full view** (Shift+K, #1159; `DerotationFor`, `Sharpen`, `OutputPaths`, `PupilFor`,
  `PlanetaryTelescopePersistence`, #1179), which identifies the capture first as `planetary stack --auto` does
  (`PlanetaryAuto`, `PlanetaryIdentification`; the Best view folded in, #817): the panel's choices are GIVEN, a telescope
  only once set on that capture (`PlanetaryTelescopeSetHere`), the viewer's last one only where the capture names none.
  **A master names its planet in `OBJECT` and opens in `StretchMode.Planetary`** (`StretchMode.ForFrame`, ONE rule
  for the viewer, the thumbnail and `tianwen view`). **The batch stack runs on every core with one walk's bits**
  (`ParallelFor.RunBands`, `PlanetaryFrameBatches`): **never split a fold across FRAMES**, whose sum is ordered.
- **AUTO is ONE routine, `PlanetaryAuto`, for `planetary stack --auto` and the viewer's Full view** (#1391): the capture
  read by `PlanetaryIdentification` (each fact's source said in words, written into the master), then Best at the
  defaults. **The frames only tell Jupiter from Saturn** (a crescent Venus is as elongated as the rings); **a mount's
  pointing and the path that disagree name neither**; a telescope is remembered per CAMERA (`PlanetaryTelescopeMemory`).
- **A planetary master is sharpened by `PlanetarySharpening`, ONE routine for `planetary stack`, `planetary
  sharpen` and the live view's Derive** (`PlanetaryBestStack.DeriveGains`, `WaveletDerivation`,
  `PlanetaryLiveLimb`, `PlanetaryLimbWindow`, #1201: the limb belongs to the capture, so Reset keeps it):
  - **No sharpening is drawn outside the limb** (#1171): the planet's model to the frame's edge (`PlanetaryLimbFix.ModelToFrame`,
    #1681; `ModelFeathered` an option), **the model's sky beyond a window the frame runs past, never a hand-back to the stack** (#1692: it
    showed the stack's glow as two bands), but for a moon (`PlanetaryMetrics.CompactSources`, #1181; `PlanetaryLimbWindow.PasteMoonsBeyond`,
    #1211) and **a faint source found ONCE on the luminance and laid as stacked in every channel** (`PlanetaryDering.FaintSources`; found a
    channel at a time, one colour's noise was carried as a speck), **beyond the window on the frame mirrored about its edges**
    (`FaintSourcesBeyond`: a finder reads one pixel in, so a moon the edge cut was erased), and **a pixel inside the
    outline the sharpening drives below the sky takes that model** (#1471, `PlanetaryUnderSky`). **A moon is a
    source above the PLANE its surroundings make, never only above its box's median** (#1301,
    `PlanetaryMetrics.PeakAbovePlane`, `PlanetaryDering.KeepMoon`); read every CHANNEL's moons.
  - **A diffraction PSF's grid spans twice the extent it is used over** (`PlanetaryRender.DiffractionGridFor`,
    #1213); a twin carries the pupil's far wing only with `--far-wing` (`DegradeOptions.FarWing`, #1222).
  - **The limb fit's sharp model is a reference or a target only through `PlanetaryLimbFit.DetectorPixel`**
    (#1468): its pixel is a 2x2 cell mean, half a pixel short of a detector's box, and the kernel took the gap for blur.
  - **The derived gains are the truth's; anything past it is the strength OPTION, never the default** (#1251,
    `PlanetarySharpenOptions.Strength`, `--strength`, `PlanetaryWaveletGains.Boost`); **never multiply derived
    gains**. **"The truth" is the planet through the pupil's own diffraction**, and **the gains undo the telescope
    too, by ONE rule** (`PlanetarySharpenTarget.Auto`, the default: the aperture wherever every channel's cutoff is known,
    `PlanetarySharpening.TargetFor`, #1632, #1668; `--target telescope|aperture` forces either, #1366; score it
    `--score-against aperture`), **band-limited by a Hann taper that ends at the lesser of the cutoff and the grid's Nyquist,
    never a Tukey, whose own edge response overshot 7.9 % and rang past Saturn's limb** (`PlanetaryApertureTaper`,
    `PlanetaryFinishing.GridNyquist`, `--aperture-taper`,
    #1661); gains given or learned take that default too (R10 step A, #2112; they kept the telescope they were fitted toward before, whose model
    drawn outside the limb left the edge's halo; `--target telescope` still asks for it). **Read a gain set by its FILTER** (`PlanetaryWaveletGains.Transfer`). The
    panel's `PlanetaryStrength` is never saved.
  - **Learned gains are an OPTION, applied only inside what their twins covered** (`--learned-gains`,
    `PlanetaryGainsModels`, `PlanetaryGainsModel.Predict`, #1552): every reading inside the twins' range and the
    pupil cutoff within 10 % of theirs, else the derived gains stand and each channel says why
    (`PlanetarySharpenResult.LearnedInWords`). **A model's blur reading is the light just outside the limb
    (`PlanetaryPicture.NearGlow`), never the limb's edge**, which reads real Jupiter's darker limb as blur (#1561);
    its constant is generated by `training/planetary/l_gains_s_model_cs.py`, never edited by hand. **A deconvolution
    is Richardson-Lucy with the capture's OWN pupil diffraction, after the gains, an option at 20 steps**
    (`--finish deconvolve`, `PlanetaryFinishing.Deconvolve`, L-DECONV): the twins' truth asks 20 **on the learned gains
    and none on the derived gains**, which it overshoots (L-DECONV-L: 11 of 14 twins further off), the posts 0 to 80 by
    capture; `--finish kolivas` is one fixed Moffat on every capture, a reference, never a deconvolution.
  - **One Derive fits every stop** (`PlanetarySharpening.StrengthStops`, `DerivedGains.GainsAt`,
    `ViewerState.ChooseStrength`, #1314); **every channel keeps its own derived gains**
    (`DerivedGains.ChannelGainsAt`, `WaveletSharpenOptions.ChannelGains`); a new stop goes into that list,
    never a second one.
  - **The derivation swings with the limb fit's Minnaert k** (#1498): an A/B between near-identical stacks reads the
    UNSHARPENED masters, or holds k on both sides (`--fit-k`); `--fit-channels`, `--edge-reach` and `--plate-scale` (the radius held,
    #1498: 2 % off costs up to 41 %) are options, none adopted.
  - **The limb options are four families, one name across `stack`, `sharpen` and `limb`** (#1479): the limb FIT `--fit-k`
    / `--fit-channels`, the edge the gains are read off `--edge-reach` / `--edge-rings`, the gains' own fit `--gains-fit`,
    what a limb pixel takes `--limb-fix` / `--limb-floor`. A new limb option joins its family's prefix.
  - **A master opened as a file gets the stacked view's own layer** (`LiveStackPreviewSource` on a
    `FixedMaster`), never a second sharpening path; **a Save writes what is on show** (`ShownDocument`); **a
    SER's view is one switch, Raw / Live / Full** (`ViewerState.ChoosePlanetaryView`,
    `PlanetaryBestStackResult.Layer`); **the derived dials never clamp at a master's peak** (`SliderOptions`,
    `Clamp = false`).
  - **Saturn is sharpened as Jupiter is** (#1184, `ClearRadiiAt` at most 1); **its globe turns under rings that
    stay** (#1234: a de-rotation never moves a `RingTouched` pixel nor reads a source under one).
  - **The window is the frame MIRRORED, never zero-padded**; on a crop with no sky past 2.5 radii the metrics'
    sky is the farthest tenth past 1.3 (`PlanetaryMetrics.SkyLevel`).
  - **A colour master's finest band is kept as stacked** (`ColourFinestBand`, #1187); read a colour lattice PER
    CHANNEL, since it cancels in the luminance.
  - **A colour master of Jupiter or Saturn is balanced to the planet's own colour AFTER the sharpening**
    (`PlanetaryColourBalance`, #1212, `PlanetaryLiveLimb.Balance`; Saturn's globe where its rings leave it clear,
    #1235), never a saturation about grey; **saturation 1.1 by default, the colour contrast the twins' truth says the blur
    took, 1.4 an option** (`DefaultSaturation`, `EyeSaturation`, `--colour-saturation`, #1664; the Enhance panel's `Truth 1.1` / `Eye 1.4` stops, `ViewerState.PlanetaryColourSaturation`, taken by the next Full stack and Derive, dim on a mono source, #1880), **and the white point the planet's
    own, grey an option** (`--white-point neutral`, `CBALWP`). **The balance goes through the camera's own matrix by default, found ONCE by the camera the
    master's `INSTRUME` names** (`PlanetaryColourBalance.CameraColourAsync`, `CBALCAM`, #1279; `--colour-matrix none` is the
    balance before): a stack carries its SER's camera into `INSTRUME` (`IPlanetaryFrameStream.Camera`), and a camera with no
    QE curve is balanced by its gains alone, in ONE wording (`WithoutMatrix`). **A camera matrix from spectral curves is a least-squares FIT onto the CIE functions**
    (`CameraColorMatrix.ComputeCamXyz`, `CameraColorMatrixTests`), never their projections. **OPAL's I/F factors come
    from its readme** (`PlanetaryColour.ReadmeFilters`), never a constant. **A balanced master's stretch takes ONE
    black point** (`ImageMeta.IsColourBalanced`, CBALSAT, #1229). **Colour is compared with a post AS SHOWN**
    (`PlanetaryReferenceJudge.ReadShown`, #1273). **A colour look is a RENDERING, never a master**
    (`PlanetaryColourLook`, `planetary look`, `ColourLook.Boosted` / `Posted`, #1305; a looked COPY in the viewer,
    `Prepare` / `OnMaster`, #1277).
  - What was measured and NOT adopted, so do not re-run it as new: `--finish cutoff` / `wiener` / `adaptive`
    (#1279, #1281; **the derived gains are already a Wiener**), `--shrink` (#1313, read off `planetary stack
    --halves`), `--noise halves` (#1373, `PlanetarySharpenOptions.NoiseHalves`), `--colour-finest bounded` and
    `--colour-target cut` (#1376: the colour gap is the KERNEL; a true kernel closes 80 % of it, no reshaping
    half), `--wiener-floor tikhonov` (#1406, `PlanetaryWienerFloor`), `--limb-floor band` (#1329, `PlanetaryLimbBand`), `--fit-k opal` (#1221, `PlanetaryLimbDarkening`). **Every twin is sampled coarser
    than its optics resolve** (`PlanetarySharpenResult.Cutoffs`), so anything near the cutoff is unread there;
    **a twin standing in for a long capture is calibrated at that capture's length**.
  - **Check what a reference IS before reading it** (the 12-inch SCT Jupiter's PNG is its raw stack). The
    sharpening **needs the planet, the instant and the telescope**. **Judge a limb fix by `LimbProfileError` on
    the twins AND by eye on a real capture hard-stretched about its sky** (`LimbRebound` failed R3's rule; the
    dark trough at the limb is left, #1171), and judge the edge on a core-and-halo kernel, never a single Gaussian.
- **A stack is scored through `PlanetaryMetrics` and `planetary measure`; a truth-free metric judges a real
  capture only once it ranks candidates as its truth-based twin does** (Spearman at least 0.8: the limb's
  undershoot does, the halves do not). **A real capture is judged against its own `_stack`/`_post` through
  `planetary judge`** (`PlanetaryReferenceJudge`, #1250), never by a display picture's raw values.
- **A frame's quality is read in the MID bands, never the finest** (`planetary grade`): at 8 bits the Laplacian
  ranks frames at +0.19 against +0.87 to +0.99 for the gradient, `FftHighBandEstimator` and the reference gain;
  **never judge a quality statistic read by the Laplacian**. **Register onto a truth with
  `CorrelationRegistrar`**, never a phase correlation. **A keep is chosen after the sharpening** (#1083,
  `planetary keeps`: about half the frames, against a raw stack's 5 to 10 %).
- **A twin's blur varies over the disk only with a layer at an altitude** (#1071, `--high-r0`,
  `PlanetaryDegrade.Layered`); a real capture's coherent quality needs the still layer to renew in place
  (`--local-renew-ms`, about 200 ms).
- **On an 8-bit frame phase correlation places a patch 3 times worse than plain cross-correlation**
  (`AlignmentPointMatchingTests`; `PlanetaryStackOptions.WhitenedCorrelation` /
  `CaptureStatisticsOptions.WhitenedCorrelation`, plain by default in both, #1394); **a warp statistic read whitened is the
  matching's noise** (`--whitened-correlation` reads it as R2 did; `CaptureStatisticsOptions.DefaultAlignmentPatchSize`).
- **A dewarp is judged against the TRUE warp, at the mesh the stack applies, never at the points alone**
  (`<capture>.warp`, `planetary dewarp`; `WarpPoolFrames` and `MedianGeometry` change nothing).
- **A stack's resampling kernel is its own blur** (`PlanetaryStackOptions.Interpolation`,
  `PlanetaryResamplingTests`), **and a correlation's peak is CLIMBED** (`PhaseCorrelation.ClimbPeak`, the one
  climb; never a second). **The three-cornered hat (`planetary registration`) credits two estimators that share an
  error with too little, SILENTLY**: rank only in a triple the twin's recorded motion clears.
- **A frame the camera corrupted in readout scores zero everywhere a frame is graded**
  (`FrameGrader.IsCorruptReadout`, `FrameGrader.Grade`), **and so does a frame whose planet is cut or absent**
  (#1237, `FrameGrader.IsCutOrEmpty`, `DropsCutFrames`), **cut by a straight line INSIDE the frame** (#1291,
  `PlanetaryDisk.CutInside`), **smeared** (#1300, `FrameGrader.SmearRatio`, `PlanetaryDisk.Elongation`) or **DIM**
  (#1307, `FrameGrader.DimRatio`). **The planet is found at a level set from the sky and its own peak**
  (`PlanetaryDisk.SkyQuantile`, `SmearLevel`, `PlanetShare`, `FramesCutKept`), **never from the frame's mean or
  spread**, and a frame whose box finds no planet is graded over its planet's own blob; `SelectBest` keeps no zero
  while any frame scores above it.
- **A batch master is cropped to where 0.95 of the frames' FOOTPRINTS reached** (`CropToCoverage`, `--no-crop`,
  `PlanetaryCoverage`, `LargestCoveredRectangle(coverage)`), never the weight the stack folds, and never into the
  planet's `Footprint`; `PlanetaryComposition.Register` moves one night's mono stacks onto one grid.
- **A capture's span is its frames' earliest and latest TIMES, never its first and last frames** (#1292,
  `CaptureSpan`; a de-rotation whose north the run cannot tell is not done, `NorthUnread`). **A long run saved as
  many files is one SESSION** (`PlanetaryCorpus.Sessions`, `--session`, `--epoch`, #1308), **split by filter
  AFTER it is chained** (#1336), **each file taking the session's north** (#1347,
  `PlanetaryDerotationOptions.North`, `LuckyImagingStacker.ReadNorthAsync`, `--each-file`). **A keep sweep grades a
  file once** (`--grade-cache DIR`, `FrameGradeCache`, #1351), and **a new estimator owes a `CacheKey` naming every
  parameter that moves a score**.
- **A colour master is sharpened per channel, which UNMIXES colour** (#1295; `LuminanceOnly`,
  `--sharpen-luminance`, an option): read a colour change against a truth (`ColourAgainstTruth`, `--truth`),
  never by eye on one capture.
- **An alignment point's patch is cut at the EXACT global shift** (`PlanetaryTile.ExtractLumaAt`). **A point's
  plain correlation SHRINKS the shift it reads** (#1081; `PlanetaryStackOptions.MeshGain` stays one), **and the mesh's 48 px reach
  dilutes it again, its `+0.25` does not** (#1412 F3, `MeshRegularization`): neither moves the stack. **Dense
  points pay** (#1195), and **`MaxAlignmentPoints` (64) caps any grid, which every host says in ONE wording** (`FeatureDetector.PointsInWords`, #1412). **Judge a point estimator
  against its Cramer-Rao bound** (#1082, `AlignmentPointMatcher.Bound`; `PlanetaryPointEstimator.SquareDifference`
  goes with #1195 or not at all). **Each point keeping its own best frames is an option, never the default**
  (`PlanetaryStackOptions.PointKeep`, `--point-keep`, #1350: 73 % of a point's quality is its frame's), and **a
  point's choice blends between neighbours only** (`AlignmentPointSpacing`).
- **Bayer drizzle to the sensor grid beats the demosaic UNSHARPENED; nothing past the sensor grid pays.**
  **Sharpened, the demosaic stays the colour default until the owner says otherwise** (#1091, #1092;
  `PlanetaryDrizzleOptions.DefaultPixfrac`). **A drizzle luminance in the demosaic's colours is a verb, not the
  default** (`planetary compose luminance` then `lrgb`, #1330).
- **A planet is de-rotated through the spheroid, as ALBEDO, only from sources inside 0.9 radii**
  (`PlanetaryDerotation`, `PlanetaryProjection`, Minnaert's law). **North comes from agreement, never the limb fit
  alone** (`PlanetaryDerotation.AgreementBothWays`, `planetary derotate`). **A mono camera's stacks are composed by
  `PlanetaryComposition`** (`planetary compose`, #1278): each moved onto the reference's disk FIRST, then
  de-rotated; IR luminance (`--lrgb`) is an option. **A stack's sharpness is read off its limb BEFORE any turn**
  (`ImageMeta.LimbEdge`, `LIMBEDGE`, #1349), against the reference's model, never its own fit's; `--viewing-weights limb` leaves
  the limb to the stacks that kept it unturned, an option. **A compose relights a turned stack above its OWN sky, by its own
  core-blurred globe model** (`PlanetaryTurnRelight.Blurred`, #1349): Minnaert's law relit the sky and a limb with no blur, a
  circle at 0.8 to 0.9 radii (`--relight minnaert` keeps it). Its fitted k is the relight's: the 2026-10-07 night's own agreement
  confirms it, and a twin's bias came from the twin's guessed ring zones (#1542). **A feather beside Saturn's rings is an option for
  a nearly zonal night, never the default** (`--ring-feather 2,4`, #1537): it keeps a spot there where it was. **Each frame is
  carried inside the stacker**
  (`PlanetaryStackOptions.Derotation`); **two stacks of one camera are moved with ONE north**; **a night's zonal
  drift is below what two stacks agree on** (`planetary drift`, `planetary belts`).
- **The blur and its inverse (R7, R8), when re-measured**: the spectral ratio (`planetary spectral-ratio`) cancels a
  static CONVOLUTION, never a static phase, and an 8-bit sky's noise is its pixels' own spread from frame to frame;
  **the limb fit's kernel is the TOTAL blur and not the stack's in the finest bands**, so never an inverse's kernel
  as fitted (`planetary blur`, `--map`, `planetary inverse`, #1120); **a per-band gain is fitted JOINTLY over the a
  trous bands** (`planetary ceilings`, `planetary gains`, `PlanetaryWaveletGains`, the DISK a term of its own); **an
  inverse is judged by what its knob does to the OTHER bands** (`planetary inverses`); **a ring below the sky is a
  composite kernel's negative lobe: hold the COMPOSITE non-negative** (`planetary ringing`); **sharpen the limb as
  its own channel** (`planetary dering`, `PlanetaryDering.LimbChannel`).
- **The finest band is read off the limb's EDGE, never the limb fit's kernel** (`planetary finest-band`,
  `PlanetaryFinestBand`; noise past about 0.3 cycles a pixel, #1140). **A moon read is the kernel's SHAPE and
  DIRECTIONS, never its level** (`--moons`, `PlanetaryMoonProbe`, `GalileanMoons`; `planetary elongated`,
  `planetary lucky-frames`, `planetary score`, #1155). **A ghost is taken out as what is NOT ROUND** (`planetary
  ghost`, `PlanetaryGhost.Shell`), judged through the SAME source.
- **Read the plan doc before touching the Canon path** (`docs/plans/planetary-stacking.md`, "Live-capture drivers
  and the recenter loop (shipped)": five things that fail SILENTLY). **Recentering is opt-in**, and so is the
  mount jog, whose **sign is uncalibrated**.
- **A stream's depth, high-speed readout and USB bandwidth are its own** (`VideoCaptureOptions`), never the
  camera's settings; **a frame declares the full scale of the depth it was READ OUT in**
  (`DALCameraDriver.MaxAduFor`).
- **The capture loop is `PlanetaryCapture` (Lib), ONE for the GUI, the node and the Preview's live view**
  (`LiveCaptureKind.LiveView`, `NodeLiveView`, #1111); the GUI's `PlanetaryCaptureController` sends controls only as
  they CHANGE (`NodePlanetaryCapture`) and shows the node's masters (`NodeMasters`). **A live view STREAMS and the
  client ASKS for each frame** (`FrameStreamWire`, drop-to-latest); **over this machine's socket every frame goes
  through shared memory** (P4b, #932; `FrameSlotDto`, `NodeFrameSlots`, `AddNodeSharedMemory`). **A recording
  (`SerRecording`) never slows the capture** and **says what it was taken of and through** (#1179,
  `PlanetaryCaptureName.RecordingFileName`). It claims only the camera, so **a recenter nudge asks
  `DeviceOwnershipGate` over the mount first**.

## Rules carried over

- Pre-register each phase's predictions and kill lines in its run script before the run.
- Seed everything and report several seeds wherever a draw is involved (R2's synthesis).
- Compare only at a matched operating point: sharpenings at matched noise, stacks at matched frame count.
- A metric is validated against a truth before a conclusion rests on it, in this domain as in every new one.
- Judge at 1:1 with labelled comparisons.
- Long runs are detached and stopped through their stop file.
- One tool: the C# verbs measure and Python only plots.
- **The sources on `D:/` are never written.** Scratch is the scratch root (open question 4).
- **Licences:**
  - OPAL and WFCJ are CC BY 4.0: credit them in anything derived.
  - PDS data is public domain in practice.
  - AutoStakkert, RegiStax, WinJUPOS and PVOL results are comparisons only, never truth and never training targets.
  - PlanetarySystemStacker (GPL-3.0) and DIPLI are studied, never copied.

## Open questions for the user

1. ~~The telescope and aperture~~ **answered 2026-09-28:** a 10 inch f/4.7 Newtonian (the Saxon DeepSky collapsible, 1200 mm) with a Celestron Omni 2.5x Barlow for most sessions, and a Skymax 102 Maksutov for some. R1 tells them apart from the data.
2. **Which captures first:** agreed 2026-09-28, the Uranus-C Jupiter run of 2024-12-15 first. It was taken with the 10 inch after it came off its Dobsonian base. The order R1 onwards follows:
   - the Uranus-C Jupiter run of 2024-12-15 (the longest, timestamped, raw);
   - the ASI462MC Jupiter and Saturn of 2021-12-16 (raw);
   - the 2022-10-09 Jupiter, for its AutoStakkert and WinJUPOS references.
3. ~~The scratch root~~ **answered 2026-09-28:** `D:/Astro-Dataset/planetary`, keeping 109 GB free on `D:`. The 7z archives are unpacked one member at a time and cropped (R0). **2026-09-29:** the originals are kept, and the crops are working copies on the SSD.
4. ~~May the synthetic capture choose a parameter measured on the disk alone, while its sky's finest bands stay unmatched?~~ **Answered yes
   2026-10-02**, with the goal of adopting the measured defaults (#1072 is no longer blocked). The question as it stood: R2's kill line fired on the sky ring's bands 1 to 3 (1.4 to 1.5 times the real, beyond their sampling noise) and on nothing measured on the disk (R2 part 2, the verdict). Every parameter R3 to R8 names is measured on the disk. Until this is answered, R3 builds its metrics on the synthetic capture but chooses nothing on it. **R4 asks it first:** which estimator replaces the Laplacian, and at what keep. On the twin the gradient, fft3 and the reference gain rank frames at +0.87 to +0.99 against the Laplacian's +0.19, and on the real capture the same three agree with each other truth-free while the Laplacian agrees with none, so the estimator's choice does not rest on the twin alone; the keep does.

## Sources

- **Truth:**
  - [OPAL](https://archive.stsci.edu/hlsp/opal).
  - [WFCJ](https://archive.stsci.edu/hlsp/wfcj).
  - [Cassini ISS global maps](https://atmos.nmsu.edu/data_and_services/atmospheres_data/Cassini/sat_global_map.html).
  - [LROC WAC mosaic](https://astrogeology.usgs.gov/search/map/moon_lro_lroc_wac_global_morphology_mosaic_100m).
  - [SLDEM2015](https://pgda.gsfc.nasa.gov/products/54).
  - [SDO data rules](https://sdo.gsfc.nasa.gov/data/rules.php): too coarse for granulation at these scales, but same-time truth for sunspot geometry.
- **The literature, reviewed and verified 2026-09-30:** [`docs/architecture/planetary-literature.md`](../architecture/planetary-literature.md), with its three reviews in full (Fourier-domain lucky imaging and speckle; registration and dewarping; the blur, its inverse and learned restoration).
- **Method:**
  - [PlanetarySystemStacker](https://github.com/Rolf-Hempel/PlanetarySystemStacker).
  - [Hirsch et al. 2011, online MFBD](https://www.aanda.org/articles/aa/full_html/2011/07/aa13955-09/aa13955-09.html).
  - MOMFBD, van Noort et al. 2005.
  - Fried 1978 on the probability of a lucky exposure.
  - [PlanetMapper](https://github.com/ortk95/planetmapper) (MIT) for navigation and mapping.
  - [WinJUPOS](https://grischa-hahn.hier-im-netz.de/astro/winjupos/tutorials.htm).
  - [ASTRA-SR](https://arxiv.org/abs/2609.26731).
  - The [BlurXTerminator manual](https://www.rc-astro.com/blurxterminator-technical-manual/): sharp images convolved with synthetic PSFs, reconstruction losses only.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Planetary Lucky-Imaging Stack (`TianWen.Lib.Imaging.Planetary`) (from CLAUDE.md)

- **A master is sharpened by ONE routine, `PlanetarySharpening`** (`planetary stack`, `planetary sharpen`, the live
  Derive):
  - **No sharpening is drawn outside the limb**: the planet's model to the frame's edge, moons and faint sources laid
    as stacked (found ONCE, on the luminance); a pixel the sharpening drives below the sky takes the model.
  - **The derived gains are the truth's; anything past it is the strength OPTION, never the default, and derived gains
    are never multiplied.** The truth is the planet through the pupil's own diffraction, and the gains undo the
    telescope too (`PlanetarySharpenTarget.Auto`), band-limited by a Hann taper, never a Tukey.
  - **Learned gains and a deconvolution are options** (`--learned-gains`, applied only inside what their twins
    covered; `--finish deconvolve`, on the learned gains only). One Derive fits every stop, and each channel keeps
    its own gains.
  - **The limb options are four families, one name across `stack`, `sharpen` and `limb`** (`--fit-*`, `--edge-*`,
    `--gains-fit`, `--limb-*`); a new one joins its family's prefix.
  - **The window is the frame MIRRORED, never zero-padded**; a colour master's finest band is kept as stacked.
  - **A colour master of Jupiter or Saturn is balanced to the planet's own colour AFTER the sharpening, through the
    camera's own matrix** (`PlanetaryColourBalance`, saturation 1.1 by default); **a colour look is a RENDERING, never
    a master**.
  - **What was measured and not adopted is listed in the rules in full; do not re-run it as new** (the derived gains
    are already a Wiener). Every twin is sampled coarser than its optics resolve.
