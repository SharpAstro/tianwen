# Moonlight and the cloud grade's sky level (2026-12)

Two rules of the cloud grade read how bright a light's sky is: against its night's darkest tenth (`LightGrading.NightSkyCloudFrom`, 1.8x)
and against its own trend (`LightGrading.SkyRiseFrom`). Both took the Moon's light for a cloud's. This page measures how often, what the
rules do now that they ask the Moon, and what they still cannot tell. The rule is `LightGrading.Moon.cs`, the moonlight `Astrometry/Moonlight.cs`.

## What was wrong

A night's darkest tenth is taken with the Moon down where it is down for part of the night, and a clear light under a bright Moon stands far over
that. In a run that is a clear target given up after a quarter of an hour (`MAYBE_CLOUD_` names, then the condition pause); in the stacker it is a clear
night's lights left out. A darker site has it worse, since the same moonlight is a larger multiple of its sky: at a town's 18.5 magnitudes per
square arcsecond it is a few nights of a lunation, at a mountain's 22 about two in three.

## The rule

1. **What the Moon makes expected** is the night's darkest sky plus the frame's own moonlight. The moonlight comes from where the Moon and the target
   stood (Krisciunas and Schaefer 1991), in nanolamberts. **What a nanolambert is in counts is read off the night's own frames**, never off a sky model: it
   is the lowest tenth of what it added on the frames lit at least half as much. The lowest, because cloud only adds light; a tenth, because a
   passing bank then does not raise it.
2. **A light is cloud past both bars**: 1.8x its night's darkest, as before, and 1.5x what the Moon makes expected (`MoonlitSkyCloudFrom`). A light the
   Moon put no more on than on the night's darkest is read as before.
3. **Two airs, and the more of the two.** In clean air (0.172 magnitudes per airmass) and in a hazy one (0.35) the light climbs differently as the Moon
   rises, and which it was the frames do not say. With the clean one alone, clear nights at dark sites were still called.
4. **A clear night of the rig on file bounds it.** A run cloudy since the Moon rose has only cloud to read a nanolambert from. So
   `Viewer/clear-sky.json` now keeps the moonlight of each night's darkest sky and what a nanolambert added, and the night's own reading is held
   between that and 1.5 times it.
5. **A rise of the sky is one only past the most the Moon can have added** since the line it is read against. There the bound is what the darkest sky on
   Earth allows, 1.5 times over: when the Moon comes up, no frame has shown yet what it adds. A Moon that sets is asked nothing: the sky had been
   falling with it and stops, over a line that goes on falling, so a frame taken with the Moon down is judged as any other.

## Method

- **Simulated nights** (`SimulatedNights`, the test project). The archive has nine nights with marks, all from one suburban site, too few for a
  rate. Each simulated night has nine dark hours, one to three targets, a town's glow towards the horizon, the camera's offset, and the Moon of one
  day of a lunation. Its moonlight is drawn in OTHER air than the rule holds: an extinction of 0.12 to 0.35, dust that throws half to three
  times as much light forward, molecules of another depth. A rule that only took its own model back out would fail here.
- **Noise** is 0.15 % of the level from frame to frame, as the recorded nights show (0.08 to 0.21 %).
- **Cloud** is lit from below: 1.9 to 3.5 times the clear sky, uneven by 15 %, as a passing bank, to the night's end, or since moonrise. **Haze**
  brightens the sky by 15 to 100 % over 10 to 60 minutes and stays; two times in three it begins as the Moon rises.
- **Before** is the same light saying nothing of where it pointed, which is the rule as it was. "Still called" is what is called now as a share of
  what was called before, on the cloudy lights alone.
- **On file** are five clear nights of the rig from the five weeks before, each at a day of the lunation of its own.
- `TIANWEN_MOON_PROBE=1`, `MoonlitSkyProbe`; the same nights each time.

## Results

### As the lights land, 10 minute subs, 60 clear nights

| site (mag) | clear lights called before | now | now, rig on file | cloud still called, bank | to the end | since moonrise | with the rig on file, bank | to the end | since moonrise |
|---|---|---|---|---|---|---|---|---|---|
| 18.5 | 70 on 6 | 0 on 0 | 0 on 0 | 90 % | 81 % | 12 % | 98 % | 97 % | 124 % |
| 19.5 | 293 on 14 | 0 on 0 | 0 on 0 | 91 % | 82 % | 11 % | 99 % | 101 % | 121 % |
| 20.5 | 455 on 19 | 0 on 0 | 0 on 0 | 92 % | 82 % | 11 % | 98 % | 101 % | 117 % |
| 21.5 | 585 on 21 | 0 on 0 | 0 on 0 | 93 % | 84 % | 17 % | 97 % | 101 % | 113 % |
| 22.0 | 609 on 23 | 0 on 0 | 0 on 0 | 95 % | 91 % | 29 % | 96 % | 100 % | 112 % |

### The whole night at once, 5 minute subs, 120 clear nights

| site (mag) | clear lights called before | now | now, rig on file | cloud still called, bank | to the end | since moonrise | with the rig on file, bank | to the end | since moonrise |
|---|---|---|---|---|---|---|---|---|---|
| 18.5 | 348 on 14 | 6 on 1 | 6 on 1 | 100 % | 86 % | 23 % | 96 % | 97 % | 116 % |
| 19.5 | 1232 on 36 | 6 on 1 | 41 on 2 | 100 % | 85 % | 15 % | 97 % | 100 % | 105 % |
| 20.5 | 2833 on 61 | 6 on 1 | 6 on 1 | 100 % | 85 % | 10 % | 99 % | 98 % | 84 % |
| 21.5 | 3902 on 72 | 6 on 1 | 6 on 1 | 100 % | 86 % | 11 % | 99 % | 99 % | 84 % |
| 22.0 | 4210 on 80 | 6 on 1 | 51 on 3 | 100 % | 90 % | 20 % | 99 % | 99 % | 85 % |

### Against the rig's clear nights on file, 200 nights

| site (mag) | clear nights called cloud before | now | nights twice as bright called before | now |
|---|---|---|---|---|
| 18.5 | 0 | 0 | 22 | 17 |
| 19.5 | 1 | 0 | 21 | 16 |
| 20.5 | 4 | 0 | 20 | 14 |
| 21.5 | 5 | 0 | 20 | 16 |
| 22.0 | 5 | 0 | 20 | 18 |

### The sky's trend, 1 minute subs, 30 clear nights

| site (mag) | alarms before | now | 15 minutes or more before | now | haze seen in the dark, before / now | under the Moon | at moonrise |
|---|---|---|---|---|---|---|---|
| 18.5 | 42 on 1 | 0 on 0 | 1 | 0 | 68 % / 61 % | 67 % / 59 % | 65 % / 14 % |
| 19.5 | 42 on 1 | 0 on 0 | 1 | 0 | 68 % / 61 % | 66 % / 57 % | 65 % / 14 % |
| 20.5 | 268 on 6 | 0 on 0 | 5 | 0 | 68 % / 61 % | 63 % / 63 % | 75 % / 14 % |
| 21.5 | 307 on 7 | 0 on 0 | 6 | 0 | 66 % / 61 % | 59 % / 59 % | 75 % / 14 % |
| 22.0 | 408 on 8 | 0 on 0 | 8 | 0 | 62 % / 61 % | 59 % / 59 % | 75 % / 25 % |

### The sky's trend, 5 minute subs, 120 clear nights

| site (mag) | alarms before | now | 15 minutes or more before | now | haze seen in the dark, before / now | under the Moon | at moonrise |
|---|---|---|---|---|---|---|---|
| 18.5 | 16 on 2 | 0 on 0 | 2 | 0 | 57 % / 55 % | 55 % / 49 % | 58 % / 13 % |
| 19.5 | 122 on 17 | 0 on 0 | 16 | 0 | 57 % / 55 % | 56 % / 47 % | 58 % / 14 % |
| 20.5 | 213 on 30 | 0 on 0 | 27 | 0 | 56 % / 55 % | 53 % / 47 % | 58 % / 14 % |
| 21.5 | 279 on 42 | 0 on 0 | 37 | 0 | 55 % / 55 % | 50 % / 47 % | 58 % / 20 % |
| 22.0 | 329 on 49 | 2 on 1 | 44 | 0 | 53 % / 55 % | 51 % / 47 % | 59 % / 23 % |

### The sky's trend, 10 minute subs, 150 clear nights

| site (mag) | alarms before | now | 15 minutes or more before | now | haze seen in the dark, before / now | under the Moon | at moonrise |
|---|---|---|---|---|---|---|---|
| 18.5 | 21 on 6 | 6 on 2 | 6 | 2 | 43 % / 40 % | 42 % / 39 % | 43 % / 8 % |
| 19.5 | 82 on 25 | 6 on 2 | 25 | 2 | 43 % / 40 % | 41 % / 38 % | 45 % / 8 % |
| 20.5 | 113 on 36 | 6 on 2 | 36 | 2 | 41 % / 40 % | 41 % / 37 % | 45 % / 9 % |
| 21.5 | 160 on 54 | 6 on 2 | 52 | 2 | 41 % / 40 % | 37 % / 36 % | 45 % / 9 % |
| 22.0 | 167 on 57 | 7 on 3 | 55 | 2 | 41 % / 40 % | 36 % / 35 % | 45 % / 11 % |

### The first verdict of a new snapshot (its baselines), least of 40 builds

| lights | without the Moon | with it |
|---|---|---|
| 100 | 0.23 ms | 0.31 ms |
| 300 | 1.22 ms | 1.44 ms |
| 999 | 11.03 ms | 12.29 ms |

## Reading them

- **Clear nights are left alone.** As the lights land none is called on any of 60 clear nights, where it was some on 6 nights at a town's site and on 23 at a
  mountain's. Over a whole night of 5 minute lights 6 lights on 1 of 120 nights are left, where it was 348 on 14 to 4210 on 80; with nights on file up to
  51 on 3. A clear night held against the rig's others is never called, where up to 5 of 200 were.
- **The sky's trend no longer follows the Moon up.** With 1 minute lights it raised no alarm on 30 clear nights, where it was on 1 to 8 of them; with
  5 minute lights 2 lights on 1 of 120 nights, where it was on 2 to 49; with 10 minute lights 6 or 7 on 2 or 3 of 150, where it was on 6 to 57.
- **Cloud that comes and goes is still called**: nine lights in ten of a passing bank and eight in ten of a cloud that stays, judged as they land; with a
  clear night of the rig on file nearly all.
- **Cloud since moonrise cannot be told by the night alone.** Every moonlit light of it is cloudy, so what the Moon adds is read off cloud. One to three in
  ten are still called. With a clear night of the rig on file more are called than before as the lights land (112 to 124 %), since that night also shows up
  the cloud that did not reach the old bar; over a whole night 84 to 116 %.
- **A haze that comes up with the Moon is mostly missed by the trend**: one in seven to one in four at 1 minute lights, where it was two in three, and one
  in ten at 10 minutes. A level cannot tell the two apart while the Moon's own share is not known yet. In the dark and with the Moon well up a haze is
  seen nearly as often as before (61 % against 62 to 68 in the dark at 1 minute, 40 % against 41 to 43 at 10).
- **What the Moon costs** a new snapshot's first verdict: a third more for 100 lights, a tenth more for 999, under 1.3 ms in all.

## On the recorded nights

The frames of the nine nights of `sky-trend-2026-11.md`, read back from its tables (`tools/sky-trend-probe --replay`), before and now. Nights with no
line in bold changed nothing.

| night | frames | Moon up | marked cloud | called cloud, before / now | of them marked | for too bright a sky | for a rising sky | called live | targets given up live |
|---|---|---|---|---|---|---|---|---|---|
| 2025-03-07 | 53 | 29 | 0 | 7 / 7 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |
| 2026-05-11 | 603 | 85 | 0 | 25 / 25 | 0 / 0 | 25 / 25 | 0 / 0 | 8 / 8 | 0 / 0 |
| 2026-05-14 | 898 | 106 | 89 | 159 / 159 | 36 / 36 | 53 / 53 | 2 / 2 | 112 / 112 | 4 / 4 |
| **2026-07-06** | 700 | 310 | 3 | **100 / 95** | 0 / 0 | **73 / 64** | 27 / 27 | **100 / 93** | **3 / 1** |
| 2026-07-17 | 770 | 104 | 0 | 15 / 15 | 0 / 0 | 0 / 0 | 0 / 0 | 13 / 13 | 0 / 0 |
| 2026-08-31 | 430 | 388 | 20 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |
| 2026-09-10 | 220 | 0 | 44 | 43 / 43 | 42 / 42 | 5 / 5 | 0 / 0 | 38 / 38 | 4 / 4 |
| 2026-09-12 | 350 | 0 | 42 | 47 / 47 | 37 / 37 | 0 / 0 | 4 / 4 | 22 / 22 | 0 / 0 |
| 2026-10-17 | 250 | 156 | 0 | 14 / 14 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |

- **Of the marked cloud nothing is lost**: 36, 42 and 37 marked lights are called on 05-14, 09-10 and 09-12, and none on the two other nights with
  marks, all as before.
- **One night changes, and for the worse.** The LMC run of 2026-07-06 was cloudy from its first light to its last by the owner's later marks, with the Moon 30
  degrees up and 60 % lit. 64 of its 73 lights are still called for their bright sky, 5 are called by nothing any more, and live it would have been given up
  once instead of three times. That is the price of the rule, on the one recorded run that has both a Moon and a cloud that never parts.
- **The rule's gain does not show here.** Every night is from one suburban site, where the Moon is a small multiple of the sky, and the one night under a
  nearly full Moon (2026-08-31) was lit almost from its first light, so its darkest tenth was too.
- The eleven folders of single targets among November's tables (595 lights) had their Moon down. They change nothing: 6 lights are called, on one of them.

November's four modelled moonrises (`--synthetic-moon`), laid on the clear night 2026-10-17:

| Moon | lights with it up, of 250 | called cloud, before / now | for too bright a sky | for a rising sky | called live | targets given up live |
|---|---|---|---|---|---|---|
| a quarter lit, rises mid-run | 129 | 14 / 14 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |
| a quarter lit, rises before dawn | 63 | 14 / 14 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |
| half lit, rises mid-run | 129 | 71 / 14 | 18 / 0 | 39 / 0 | 58 / 0 | 3 / 0 |
| half lit, rises before dawn | 63 | 49 / 14 | 0 / 0 | 35 / 0 | 35 / 0 | 2 / 0 |

- **Every call that was the Moon's is gone**, and the 14 lights left are those the night has called without it, by other terms.
- November's own table has more calls, 35 to 59 live and on the crescents too: its Moon was brighter than the tool's present one, which is the grade's own
  model (`Astrometry/Moonlight.cs`). "Before" above is the old rule under the present Moon. For the same reason this table shows that the rule takes its own
  Moon out again, and no more. The simulated nights above draw theirs in another air.

## What this does not say

- The nights are simulated. The recorded ones agree where they can, and no recorded night is dark, long and moonlit at once.
- Narrowband lights: the Moon's light is broadband, and a nanolambert is read per rig and filter, so the rule should hold through any filter; no
  narrowband night with a Moon has been judged.
- The viewer's expected-sky term (#1974, a fitted model per site) has the Moon in it already and is not touched.
