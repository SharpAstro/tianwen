# When is the sky clear again: starlight against star counts (2026-12)

A run that pauses for cloud takes a short frame now and then and goes on once the sky is clear. That was asked of the NUMBER of stars: at least half
(`SessionConfiguration.ConditionDeteriorationThreshold`) of what the target's baseline had, on a 5 s frame, scaled by the exposure. This page
measures what a short frame shows of a field, clear and under cloud, by that count and by the light of its brightest stars
(`Imaging/Grading/Starlight.cs`), which is what is asked now.

## Why the count says little

The star detector starts at the level that the brightest thousandth of a frame lies above. On a starry field that level is a star's, so a
short frame shows many stars or few whatever the sky is like, and a long one is cut off by how many the detector was asked for. The two do
not scale by the exposure, or by anything.

## Method

- **Lights.** Nine lights of the archive: colour and mono cameras, broadband and dual-narrowband filters, 30 s to 30 minutes. The files are read only.
- **Short frames** are made from a light: its own signal for a share of its time, and the noise such a frame has, the sky's, the stars' and the camera's
  read noise. The pedestal is taken as the darkest thousandth of the light, a little high, so the sky's noise is slightly low.
- **Cloud** takes 0.5 to 3 magnitudes from what stands above the sky around it, photosite colour by photosite colour, and makes the sky 1.2 to 2.5
  times as bright, as over a town.
- **The rule**: the light per second of the 30 brightest stars that are saturated in neither frame, rank against rank, the median of the ratios. The
  test frame is as long as `Starlight.TestExposure` asks: whole seconds, 5 to 60.
- One draw of the noise per cell. `CloudRecoveryProbe`, with `TIANWEN_RECOVERY_PROBE` naming the lights.

## Results

### The share of the starlight, by the light it is compared with

| field | light | stars | test frame | clear | 0.5 mag | 1.0 mag | 1.5 mag | 2.0 mag | 3.0 mag | stars of a 5 s frame: clear | 1.0 mag | 3.0 mag |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| *what gets through* | | | | 1.00 | 0.63 | 0.40 | 0.25 | 0.16 | 0.06 | | | |
| Sculptor Galaxy, L-Quad, 12 September | 120 s | 778 | 9 s | 1.00 | 0.62 | 0.39 | 0.24 | 0.15 | 0.06 | 89 % | 50 % | 12 % |
| Sculptor Galaxy, L-Quad, 17 October | 120 s | 792 | 8 s | 1.00 | 0.62 | 0.39 | 0.25 | 0.16 | 0.06 | 88 % | 49 % | 13 % |
| Helix, L-Ultimate | 60 s | 534 | 11 s | 0.99 | 0.63 | 0.40 | 0.24 | 0.15 | 0.07 | 42 % | 19 % | 5 % |
| M33, L-Quad | 60 s | 984 | 5 s | 1.00 | 0.63 | 0.40 | 0.25 | 0.15 | 0.06 | 87 % | 47 % | 12 % |
| Lagoon, L-Ultimate | 60 s | 1978 | 6 s | 1.00 | 0.62 | 0.39 | 0.25 | 0.15 | 0.06 | 24 % | 9 % | 2 % |
| Centaurus A, LPS-D3 (QHY294C) | 60 s | 3522 | 5 s | 1.00 | 0.64 | 0.40 | 0.25 | 0.16 | 0.06 | 47 % | 49 % | 10 % |
| Centaurus A, luminance (ASI294MM) | 30 s | 2537 | 5 s | 1.01 | 0.64 | 0.40 | 0.25 | 0.15 | 0.06 | 97 % | 100 % | 22 % |
| M33, luminance (STL-6303) | 180 s | 1400 | 12 s | 0.92 | 0.51 | 0.33 | 0.22 | 0.13 | 0.05 | 10 % | 5 % | 1 % |
| LDN 1622, Ha (QSI 683) | 1800 s | 1516 | 60 s | 0.97 | 0.61 | 0.37 | 0.23 | 0.14 | 0.05 | 3 % | 1 % | 0 % |

### Against a light eight times as long, its brightest stars saturated

| field | light | saturated stars | test frame | clear | 0.5 mag | 1.0 mag | 1.5 mag | 2.0 mag | 3.0 mag |
|---|---|---|---|---|---|---|---|---|---|
| Sculptor Galaxy, L-Quad, 12 September | 960 s | 180 | 60 s | 1.13 | 0.70 | 0.43 | 0.28 | 0.19 | 0.08 |
| Sculptor Galaxy, L-Quad, 17 October | 960 s | 179 | 60 s | 1.07 | 0.68 | 0.43 | 0.28 | 0.18 | 0.07 |
| Helix, L-Ultimate | 480 s | 4 | 51 s | 1.01 | 0.64 | 0.40 | 0.25 | 0.16 | 0.06 |
| M33, L-Quad | 480 s | 163 | 60 s | 1.12 | 0.70 | 0.44 | 0.28 | 0.19 | 0.08 |
| Lagoon, L-Ultimate | 480 s | 36 | 35 s | 1.11 | 0.71 | 0.46 | 0.28 | 0.17 | 0.06 |
| Centaurus A, LPS-D3 (QHY294C) | 480 s | 647 | 60 s | 1.10 | 0.69 | 0.43 | 0.27 | 0.17 | 0.06 |
| Centaurus A, luminance (ASI294MM) | 240 s | 1009 | 60 s | 1.10 | 0.70 | 0.44 | 0.28 | 0.18 | 0.07 |
| M33, luminance (STL-6303) | 1440 s | 30 | 60 s | 1.03 | 0.66 | 0.39 | 0.24 | 0.15 | 0.06 |
| LDN 1622, Ha (QSI 683) | 14400 s | 94 | 60 s | 0.98 | 0.59 | 0.36 | 0.00 | 0.00 | 0.00 |

### Two real lights of one field

| field | apart | share of the starlight | number of stars |
|---|---|---|---|
| Sculptor Galaxy, L-Quad, 12 September | 32 min | 1.02 | 0.94 |
| Sculptor Galaxy, L-Quad, 17 October | 37 min | 0.92 | 1.10 |
| Helix, L-Ultimate | 33 min | 1.04 | 0.98 |
| M33, L-Quad | 11 min | 1.02 | 1.47 |
| Lagoon, L-Ultimate | 38 min | 0.95 | 0.97 |
| Centaurus A, LPS-D3 (QHY294C) | 71 min | 1.13 | 0.87 |
| Centaurus A, luminance (ASI294MM) | 75 min | 0.92 | 0.96 |
| M33, luminance (STL-6303) | 1520 min | 1.01 | 0.90 |
| LDN 1622, Ha (QSI 683) | 31 min | 0.99 | 1.02 |

## Reading them

- **A clear sky reads clear on all nine**: 0.92 to 1.01 against the light itself, 0.98 to 1.13 against one eight times as long.
- **A magnitude of cloud reads as cloud on all nine**: 0.33 to 0.46, where 0.40 gets through. The bar is 0.5, so a pause does not end under one, nor
  under anything thicker.
- **The count could not tell the two apart.** A clear sky failed it on five of the nine: 3 and 10 % on lights of half an hour and three minutes, 24 to
  47 % on rich fields and dual-narrowband filters. Such a run waited its ten minutes out and gave the target up. A magnitude of cloud still showed
  every star the light had on one field (Centaurus A in luminance) and half of them on another.
- **Two real lights of one field**, 11 minutes to a day apart: 0.92 to 1.13 by starlight, 0.87 to 1.47 by count.
- **The test frame**: 5 to 12 s for lights of up to three minutes, the full minute for the half-hour narrowband one.
- **Against a light of four hours** (the last row of the second table) a minute no longer shows the stars that are not saturated there once cloud takes
  1.5 magnitudes, and the share reads 0. That is still cloud.

## What this does not say

- The cloud is even over the frame. A broken one shows some stars at full light and others not at all; the median rank then reads between.
- Fog and dew spread a star's light as well as taking it, so more is lost than their magnitudes say. That reads as cloudier, which is right.
- The stored threshold (0.5) lets a thin cloud of about half a magnitude through. It is the setting's to say, not this page's.
