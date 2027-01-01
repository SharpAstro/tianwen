# Plate-solver performance: closing the gap to ASTAP

Status: **A, C', D, C, F and G SHIPPED**, B obsolete, E replaced by G. It began as performance only; G
(2026-12-31) is about which frames have a solution at all.

## The governing rule

**Optimise only where it is provably free of accuracy cost. Where it is not, take the slower path
and say so.** A plate solve here is not a yes/no answer, it is a MEASUREMENT: the comet
ephemeris-to-pixel conversion, the polar-alignment error vector and mosaic panel placement all
consume the WCS quantitatively. ASTAP is free to trade centroid precision for speed because
"solved" is its whole output; we are not.

That distinction has teeth. ASTAP binned this very field 2x and solved it fine -- and we
deliberately will not (see phase D). Every phase below therefore states what it costs accuracy,
and the answer has to be "nothing" before it ships.

## Where this came from

A 135-frame 10P/Tempel stack (QHY294C, SV 545 f/4.5, 5.4 deg field at 4.72"/px) exposed a real
solver bug: a seeded solve re-opened the blind match tolerance, so `CatalogPlateSolver` failed on
4 of 10 frames that ASTAP solves 10 of 10. Fixed. While measuring that fix the timings turned out
to deserve their own plan.

## The measured budget

Whole-process wall clock, AOT-published `tianwen solve`, frame 0018, fresh file per rep, median of
4. Stage numbers come from `PlateSolveFailureProbe` (`TIANWEN_STAR_PROBE_FITS`).

| | wall (median) |
|---|---|
| ASTAP `astap_cli`, 5 deg hint | **162 ms** |
| `tianwen` AOT, same 5 deg hint | **1158 ms** |
| `tianwen` AOT, blind | 1203 ms |
| `tianwen` via `dotnet run`, blind | 2412 ms |

Read two things off that before optimising anything. **AOT is half the story**: 2412 -> 1203 ms is
pure managed startup, and the shipped artifact is the AOT one, so 1.2 s is the honest user-facing
number. And **a hint buys us only 45 ms**, so the remaining 7.1x is structural, not an artifact of
how the two were invoked. (An earlier comparison was invalid because ASTAP was hinted and ours was
not; that is why the hinted row exists at all.)

The 1158 ms decomposes:

**The init row below is superseded -- see phase B.** "Tycho-2 bulk decode dominant" was wrong even
when written, or became wrong immediately after: that decode costs 0.3 ms of init, and the 270 ms
inside init is a different phase entirely.

| stage | time | share |
|---|---|---|
| fixed init (~~Tycho-2 bulk decode dominant~~) | ~590 ms | 51% |
| matching iterations | 446 ms | 39% |
| star detection (1600 stars, 4164x2795) | 83 ms | 7% |
| catalog query (2694 stars, R=4.04 deg) | 54 ms | 5% |

## What ASTAP does differently

From `C:/temp/astap/command-line_version/unit_command_line_solving.pas`. Four decisions, each
mapping onto one phase below.

1. **Bin before detecting.** `report_binning` returns 2 when image height exceeds 2500 px. Our
   frames are 2795 high, so ASTAP detects on 2082x1397: a quarter of the pixels.
2. **Cap the star list hard.** `get_brightest_stars(max_stars {500}, ...)`. It solved this field
   from 527 stars where we carry 1600 into matching.
3. **Match scale-invariant quad DESCRIPTORS, not positions.** `find_quads` stores six values per
   quad: index 0 the longest side, indices 1..5 the other five distances *scaled to it*.
   `find_fit` is a double loop over ~409 image quads x ~275 database quads of five cheap `abs`
   compares with early-out: about 110k comparisons, once.
4. **Derive scale from the match.** The median longest-side ratio over matching quads IS the plate
   scale, with outlier rejection on that ratio. The header focal length is never trusted.
5. **The search moves the CATALOGUE, never the image.** `bin_and_find_stars` and
   `find_quads(starlist2, ...)` run once, BEFORE the spiral; inside it (lines 1590-1657) only
   `read_stars` at the trial centre, `find_quads` on the database stars, and
   `find_offset_and_rotation`. A quad descriptor does not depend on where you think you are pointing,
   so a trial centre costs one catalogue fetch and nothing else.

**Point 5 is the one that decides a wrong hint, and it is three advantages compounding.** Measured
2026-09-01 on the Vela panel 10 crop, whose header points 93 arcmin away (Release AOT, quiet box):
ASTAP 1537 ms against our 3170 ms.

| | ASTAP | TianWen |
|---|---|---|
| step between trial centres | `STEP_SIZE := search_field`, a **full FOV** (2.14 deg) | `0.35 x` the short axis (0.75 deg) |
| how coverage is bought | `oversize` inflates the DATABASE READ to up to 2x image height, so a full-FOV step still overlaps | a finer step -- **8x more centres** for the same radius (0.35^-2) |
| centres to reach a 1.55 deg error | first square-spiral ring, <= 9 | ring 2, ~20 of 39 |
| parities per centre | **1** | 2 |
| work at one centre | ~500-star read + ~110k `abs` compares | a RANSAC seed, <= 20,000 hypotheses x a 250-star verify |

**Parity is free for a quad matcher, and that is not a tuning choice.** The descriptor is the six
pairwise distances SORTED and divided by the longest (lines 445-460), and a reflection preserves every
pairwise distance -- so a mirrored field matches the same quad. ASTAP recovers parity afterwards from
the sign of `solution_vectorX[0]*solution_vectorY[1] - solution_vectorX[1]*solution_vectorY[0]` (line
1701) and spends it only on the CDELT/CROTA signs. We search both halves on every candidate, which is
what the light-path parity cache exists to claw back -- against a solver that never pays it at all.

So roughly 9 cheap steps against ~40 expensive ones. The measured 2.1x is if anything flattering to
us, and it was 4.9x before phase D's cap.

Ours runs a pair-RANSAC seed (up to 916k hypotheses on the parity that does not lock) and then an
O(n^2) proximity loop of 1600 detected x ~2000 projected, ~3.2M distance computations **per
iteration, times four iterations, times two parities**. That is the gap: ASTAP does ~110k cheap
comparisons once; we do millions, repeatedly.

**We already own a quad matcher.** `FrameRegistration.TryMatchAsync` and
`SortedStarList.FindQuadsAsync` do exactly this for frame-to-frame stacking registration (the
`--quad-stars` knob). ~~It has never been pointed at the catalog side.~~ **It has, and that
sentence was stale when written** -- `StarReferenceTable`'s own XML doc had said so since
`edd18996`. What the two claims cost, and what the measurement settled, is phase C below.

## Phases

Ordered by return per unit of risk; each independently shippable and measurable.

| # | change | saves | costs accuracy? | risk |
|---|---|---|---|---|
| A | Cancel the losing parity (916k wasted hypotheses) -- **SHIPPED** | ~200 ms | nothing | low |
| B | ~~Tycho-2 pre-baked region index~~ -- **OBSOLETE: already done, worth 0.3 ms** | ~~500 ms~~ 0 | n/a | n/a |
| C | Quad-descriptor matching -- not replacing the refinement loop (that reading was measured dead at 15.8% shared quads) but as the SEED ahead of the parity race -- **SHIPPED 2026-09-02** (C0-C3 below) | relocating crop 10.85 s -> 0.28 s, 1,094x fewer seed hypotheses; a good hint hands the race its scale and parity | nothing: the pair-lock still seeds and the gate still decides | low |
| C' | Quads for the SCALE only: recover it with no prior, narrow the seed's window 5% -> 0.25% -- **SHIPPED** | 7.4x fewer seed hypotheses | nothing, and it *removes* our reliance on `FOCALLEN` | low |
| D | Cap the star list to ~500 -- **SHIPPED**; bin -> only on MEASURED FWHM, not on frame size or plate scale | ~60 ms | binning can, so it is gated on measured FWHM and default off | low |

Target after A-C: **~260 ms**, against ASTAP's 162 ms -- **written before B was measured to be
already done.** With B worth 0 and the warm solve now benchmarked at 331 ms, the reachable target is
whatever C takes off that, and the 1158 ms headline figure is itself stale: it bundled a cold start
that no longer blocks. Re-derive the goal from `PlateSolveBenchmarks` rather than from this table.

### A. Short-circuit the losing parity

Both parities run as `Task.Run` siblings and the loser is pure waste: on frame 0018 the correct
parity locked after **32,179 hypotheses** while the wrong one ground through **915,994**, twice
(anchor margin 0% and 10%). Cancel the sibling once one seeds with consensus far above chance.
This is the only phase that helps the FIRST solve of a session, which is why it leads.

**Open (#1803):** `PlateSolveParityRaceTests`' flipped-field case reads "abandoned" false once in a while on an arm64 runner,
with the right parity winning: the loser seems to finish before the winner can stop it, so the assertion is about timing,
not the race's logic.

Parity can also be carried rather than rediscovered, and `WCS.HasCDMatrix` plus
`sign(CD1_1*CD2_2 - CD1_2*CD2_1)` IS the parity. `searchOrigin` is already a parameter on
`SolveFileAsync` / `SolveImageAsync`, and today a hint is used for POSITION only while its
orientation is discarded. A header hint carries no CD matrix (the probe prints `hasCD=False`), so
this pays off only where a caller feeds back a previous solve, which `IncrementalSolver` and the
polar-align loop already do.

**Key it by the LIGHT PATH: the (OTA, camera) pair. Never by rig, and neither half alone.** Parity
is set by the number of reflections between sky and sensor, plus the sensor's own row-order
convention -- and those two facts live on different objects, which is why neither is a sufficient key.

- **Not per rig.** An off-axis guider's pick-off prism is a single reflection before the imaging
  plane, so on a refractor + OAG the main camera is even-parity and the guide camera is ODD --
  opposite parity, same rig, at the same time. Not hypothetical: the polar-align loop solves GUIDER
  frames while the session solves IMAGING frames, so one parity per rig is actively wrong for one of
  them.
- **Not per OTA alone**, for the same reason -- that OAG guide camera is on the same OTA as the main
  camera and must not share its answer.
- **Not per camera alone.** The optical train is the OTA's, not the camera's: swapping a camera body
  onto the same scope changes no reflection, while moving one camera from a refractor to an SCT with
  a diagonal changes parity for that same camera. A camera-only key gets both of those backwards.

So the key is the pair. The cost of getting it slightly wrong is deliberately low -- parity stays a
HINT, so a miss costs one unnecessary both-parity solve and self-corrects -- but a key that is wrong
by CONSTRUCTION would be wrong on a whole class of rigs forever, which is a different thing.

Store it the way per-focuser backlash is stored in `Profiles/BacklashHistory/`, keyed on the pair.

**Do not try to infer parity from the declared optical train.** Counting reflections is
insufficient even in principle, because FITS ROW ORDER contributes: a `BOTTOM-UP` frame read as
`TOP-DOWN` is a vertical flip, i.e. a parity change with no mirror anywhere in the optics.
Conventions differ across capture software. Learning parity from the first successful solve
captures optics and convention together, needs no user declaration, and is self-correcting.

**Parity stays a hint, never a constraint.** A stale cached parity (someone added a diagonal, moved
the camera to the OAG port, changed capture software) must not turn a solvable frame into a
permanent failure. Skip the other branch speculatively; fall back to trying both on failure. That
costs nothing in the common case and stays correct in the rare one.

#### What phase A measured, and what it actually did

Tracked by #881.

The one-frame anecdote above (32,179 vs 915,994) understated it. `PlateSolveParityWasteProbe`
(`TIANWEN_PARITY_WASTE=1`) walks all 96 frozen Vela frames through both parities and reports:

| | hypotheses |
|---|---|
| winning parity | 8,089,876 |
| **losing parity** | **259,493,292** |
| waste share | **97.0%** |
| worst single loser | 2,977,624 (P13, summed over its three pool policies) |

And the structural fact that makes the phase safe: **exactly one parity locks on every one of the 96
frames -- never both, never neither.** So a claim can be granted on the first seed clear of chance
without any real risk of stopping the eventual winner.

**A claim stops the sibling at equal EFFORT, never at once (#1556, 2026-10-13).** The fact above holds on
the Vela frames, not on every frame. With the local-sky star trigger's stars (#1545), the 28-star
fixture's right parity locks in 145 hypotheses, and the wrong one reaches a chance seed past the 10x
claim bar after 278,246: a 10x bar admits that over that many tries. Cancelling at once made the answer
the scheduler's. Under load the right parity could start late and be cancelled before its 145, and the
solve came back 0.16 degrees off with 7 matched instead of 60. A throwaway probe of 24 concurrent solves
over 8 rounds measured it: 0 of 192 wrong before #1545, 17 to 25 with it, 0 with this fix. So a claim
now caps the sibling's seed at the claimer's own hypothesis count (`ParityEffortCap`), checked at the
same 4,096 cadence. Past the cap the sibling cancels its own token, so the abandoned path, the gate's
re-run and `Cancelled` read as before. A sibling already past its seed is not stopped: both finish and
the pick reads their evidence. `PlateSolveParityRaceTests.WhicheverParityRunsFirstTheSolveIsTheSame`
runs the parities one after the other in each order (`CatalogPlateSolver.ParityOrderForTest`).

Three things the implementation had to get right, none of them in the original sketch:

- **The acceptance gate CONSUMES the loser.** `ApplyAcceptanceGate` falls back to the losing parity
  when the winner fails the chance test, and logs "parity pick overturned" when it does -- so
  cancelling the loser removes a correctness fallback. An abandoned attempt's null WCS means "never
  finished looking", not "nothing there", so the gate re-runs it, uncancelled, in exactly that case.
  That re-run is what makes cancelling safe rather than a gamble; it costs a whole extra attempt and
  is reached only when the winner has already failed.
- **At most one attempt may ever be abandoned.** Two unguarded claims would cancel each other and
  lose both halves, failing a solvable frame. An `Interlocked` single-winner claim makes that
  unreachable rather than merely unlikely.
- **`SolveAttempt` is a `readonly record struct`, so `ReferenceEquals(loser, std)` is always false.**
  Which parity won is carried as a flag. The boxed-identity version compiles, runs, and picks the
  wrong half of the time.

`PairRansacLock.TryLock` now takes a token and checks it every 4096 hypotheses (not every one: it is
the innermost loop of the solve), leaving by the same path as the hypothesis cap and reporting
`Cancelled` so a caller can tell an abandoned scan from an exhausted one. `TrySeedPairLock` stops
descending its pool-policy chain once cancelled -- three pools each abandoned mid-scan would save
nothing.

**Coverage, stated exactly.** `PlateSolveParityRaceTests` solves the synthetic field twice, once
upright and once flipped on Y -- a parity change with no mirror in the optics, which is the same
thing a BOTTOM-UP frame read as TOP-DOWN is. The mirror attempt wins the first and the standard
attempt the second, so the pick demonstrably reads the image and neither parity is hard-wired.

**What no test here covers, checked rather than assumed:** the winner flag's two consumers (which
half counts as abandoned, which sign is re-run) sit inside the gate's fallback, and a solvable field
never reaches it. Reintroducing the `ReferenceEquals`-on-a-record-struct bug leaves both parity tests
GREEN -- verified, because a pair that watches each parity win looks like it must cover the flag and
does not. Reaching that branch needs a frame whose seed locks convincingly and whose refinement then
fails the chance test, which is not constructible on demand without fabricating it. The failure mode
if it is wrong is a recoverable miss (the factory falls through to ASTAP), never a wrong WCS.

**Not yet measured: the wall-clock saving on a real frame.** The 97% figure is the seed stage's
hypothesis count, which is deterministic and machine-independent; converting that to the plan's
~200 ms estimate needs the benchmark harness below, on a real FITS. `PlateSolveParityRaceTests`
proves the cancellation FIRES end to end (and fails when it is disabled -- the solved WCS is
byte-identical either way, so nothing else could).

#### The cache half -- **SHIPPED 2026-09-01**, and it is a BUDGET, not a skip

Tracked by #882.

`SolveHintCache` remembers, per light path, what an ACCEPTED solve answered: the plate scale (as the
header-over-solved RATIO, the same quantity `QuadScaleRecovery.Recovery` carries, so it consumes
through the existing two-tier seed with no new path) and the parity. Keyed
`(Telescope, Instrument, RowOrder, BinX, BinY)` -- the pair as argued above, plus row order because it
is a parity determinant in its own right and belongs in the key rather than being learned, plus
binning because the same camera at 1x1 and 2x2 is two plate scales. In-memory on the solver, which is
a DI singleton, so a session's second and later solves benefit; persisting it the way
`BacklashHistory` is persisted would extend that to the first solve of a night and is not done here.

**A remembered parity SHRINKS the doubted half's hypothesis budget; it never skips it.** Skipping is
the obvious form and it is wrong in exactly the place this is meant to help. With one parity gone, a
frame that seeds on neither runs the two halves in SERIES -- the believed one, then the gate's re-run
of the other -- where today they overlap. The doomed path would get twice as long in wall clock to
save half the CPU, which is the opposite of the goal. Capped and still parallel, the wall time stays
the believed half's while the doubted half stops early. When the cache is stale the capped half simply
finds nothing, and it is marked abandoned, so the gate's existing re-run picks it up uncapped -- the
same fallback an abandoned parity has always used. `DoubtedParityHypothesisBudget = 100_000` is sized
off what a real lock costs (Vela panels 235-567, P10's relocated solve 749, phase A's own frame
32,179), not off what a scan can afford.

**Measured on the P10 crop, second solve on the same solver: 9,165,717 -> 5,813,171 hypotheses, 1.6x.**
Two things that measurement says, both worth keeping:

- **The saving is the PARITY half only, on a frame that fails.** A remembered scale cannot help a
  doomed pass by construction: the narrow tier is tried first, does not lock, and falls through to the
  header's +/-5% window, which is the expensive scan it was meant to avoid. That fallback is what
  stops a stale scale from turning a solvable frame into a failure, so the ordering stays.
- **The scale half is a net NEGATIVE on a doomed frame, at +13.6%** (9,165,717 -> 10,418,023 with the
  parity cap disabled): the narrow tier's own pass is pure addition when nothing can lock. The parity
  cap more than pays for it, and the scale's win lands on a frame that SOLVES while its quad recovery
  declines -- a real combination (2 of 5 archive frames decline) that no committed fixture reproduces,
  so it is deliberately not asserted. Worth revisiting: bounding the *cached-scale* tier the same way
  the doubted parity is bounded would make its failure cost negligible while keeping its win, since
  the wide-window fallback already covers a narrow scan cut short.

**The parity travels ON `SolveAttempt` (`IsStd`), not beside it.** The consumer that matters reads it
AFTER the acceptance gate, and the gate is the one place the pick gets overturned -- so a flag tracked
alongside the race would teach the cache the wrong half in exactly the case the gate exists to catch.
It also keeps phase A's own bug fixed for the same reason it was a bug: which half won has to be DATA,
never `ReferenceEquals` on a record struct.

Guarded by `SolveHintCacheTests` (learning, light-path separation, and that an unidentified frame or a
non-positive ratio teaches nothing) plus the second solve in
`RealFrameSolveTests.TheCropWhoseHeaderPointsElsewhereStillSolves`, which asserts on
`CatalogPlateSolver.LastSeedHypothesesByParity` (the winning half is deterministic, unlike wall clock;
the abandoned half is not, see the 2026-09-01 note under C3) and was seen to FAIL with the cap disabled.

### B. Tycho-2 pre-baked region index -- **OBSOLETE, the work is already done**

**Measured 2026-08-31 and it invalidates this phase.** The Tycho-2 bulk load, budgeted here at
~500 ms and called the largest single line item, costs **0.3 ms** of init. It runs to completion on a
background task before init needs it, and the region index this phase proposed BUILDING already
exists: `tyc2.bin` is stream count + per-GSC-region offset table + region-major 17-byte records, and
the build's `ExpandTycho2` target expands the `.lz` so reaching one region's ~59 KB no longer costs
decompressing all 43.5 MB. Both landed after this plan was written. Nothing here is left to do.

Full init breakdown, `InitDBAsync(waitForTycho2BulkLoad: true)`, 587 ms total:

| phase | ms |
|---|---|
| **tycho2-cross-ref-join** | **269.9** |
| hd-hip-cross (2A snapshot applying -- the FAST path) | 114.8 |
| ngc-csv | 66.5 |
| simbad-total (2B snapshot applying) | 54.5 |
| shapes | 38.3 |
| cross-ref-json | 17.9 |
| predefined | 16.9 |
| **tycho2-bulk-wait** | **0.3** |

#### What was actually wrong, and the fix (SHIPPED 2026-08-31)

`LoadCrossRefBinFile` still lzip-decompressed `hip_to_tyc.bin.lz` and `hd_to_tyc.bin.lz` on every
start. `tyc2.bin` got the build-time expansion and these two never did, and that was the entire gap:

| file | records | decompress | decode loop |
|---|---|---|---|
| `hip_to_tyc` | 120,404 | 83.9 ms | 39.9 ms |
| `hd_to_tyc` | 359,083 | 190.8 ms | 91.5 ms |
| total | 479,487 | **274.7 ms** | 131.4 ms |

`ExpandTycho2CrossRef` reuses the existing (already generic) `expand-tycho2.ps1`, and the loader
prefers the expanded resource with the `.lz` kept as fallback. **LFS-neutral by construction**, which
is the point: the committed `.lz` are LFS objects and are untouched read-only inputs, while the
expansion lands in `obj/` and is never tracked. Expanded they are 0.57 + 1.71 = 2.29 MiB, against the
43.5 MiB expansion already accepted next door.

Result:

| phase | before | after |
|---|---|---|
| tycho2-cross-ref-join | 269.9 ms | **0.0 ms** |
| **total init** | **587 ms** | **343 ms** |

#### The string round trip: "saves nothing" was measured on the wrong axis (FIXED)

I first argued this half was pointless, because with the join at 0.0 ms its ~131 ms runs in the shadow
of the main-thread phases. That is true of WALL CLOCK and false of everything else. Measured with
`GC.GetAllocatedBytesForCurrentThread`, the per-record round trip allocated **twice** per star:

| | before | after |
|---|---|---|
| `hip_to_tyc` (120,404 records) | 8,301,888 B | 963,640 B |
| `hd_to_tyc` (359,083 records) | 25,394,712 B | 2,872,728 B |
| **total allocated** | **33.7 MB** | **3.84 MB** |
| **Gen0 collections** | **11** | **4** |
| decode loop | 164.8 ms | 117.6 ms |

70 bytes per star, to produce eight. The two allocations were the base91 **string**, and a **box**:
`AbbreviationToEnumMember<T>` ends in `(T)Enum.ToObject(typeof(T), ...)`, which boxes the ulong and
unboxes it back. `CatalogUtils.Tyc2CatalogIndex` avoids both -- the chars go to a `stackalloc` via a
new span-writing `Base91.EncodeBytes` overload, and knowing the concrete type (`CatalogIndex : ulong`)
makes the enum conversion a free cast where the generic helper must box.

**The remaining 3.84 MB is exactly the output**: 479,487 x 8 = 3,835,896 B against 3,836,368 measured.
Transient allocation is now zero, which is the useful stopping condition -- not a ratio.

Two things worth carrying forward. **Gen0 is stop-the-world**, so those 11 collections were pausing the
main thread while it did ngc-csv and simbad work; "off the critical path" was never quite true even for
wall clock. And the boxing is in the GENERIC helper, so every other
`AbbreviationToEnumMember<ObjectType|Constellation|OpenNGCObjectType>` caller in the catalog parse pays
it too -- deliberately not touched here, because that helper is used across several enums of different
widths and a wrong reinterpret there corrupts identifiers silently. Fix it separately, with its own
proof.

`Tyc2CatalogIndexTests` pins the new path byte-identical to the string round trip across ~49,000
(TYC1, TYC2, TYC3) combinations plus the boundaries base91's own 13-vs-14-bit branch keys on. A
`CatalogIndex` indexes every catalog dictionary, so one differing value is a star that can never be
looked up again and nothing would throw.

**Since 2027-01-01 the decode loop is gone as well**: a record is read when its number is asked for
(`Tycho2CrossReference`, over the file's own bytes), so the two files cost a start their reading and nothing
more, and hold 2.3 MB where the two arrays held 3.84. What asks for a star by its HIP or HD number goes from
the record to the star's own row without an index in between. The browser's build (`Lightweight`) embeds the
expanded files too; it had been left out of the expansion above and decompressed both on its one thread at
every page load ([web-showcase.md](web-showcase.md), "What a returning visitor waits for").

The new largest item is `hd-hip-cross` at 121.8 ms, and note that is already the 2A snapshot's FAST
path (read 48.8 + apply 72.0), so it is a different kind of target from a decompression that should
never have been happening.

**The original bottleneck claim, for the record:** (`hip_to_tyc` + `hd_to_tyc`), and note what the
270 ms IS: a `await tycho2CrossRefTask`, i.e. the main thread BLOCKED. That task is already kicked off
first and already overlapped with every other main-thread phase, so the 270 ms is what remains after
all the overlap there is -- its own wall is ~446 ms. Making init faster therefore means making that
task cheaper (a 2A/2B-style pre-baked snapshot of its output is the obvious move), not indexing
Tycho-2, which is done. The code comment calling those arrays "cheap to decompress" is the assumption
this measurement contradicts.

**Whether to do it at all is a separate question, and the answer is probably not yet.** Init is paid
ONCE per process; phase C is paid per solve. A night solving ten frames saves ~270 ms from a perfect
init fix and ~3,000 ms from phase C. Init only wins on PERCEIVED latency, since the first solve is the
one a user is watching.

### C. Quad-descriptor matching against the catalog

**Issue:** #2249 (a frame that states no scale was refused by the catalogue solver, though the seed finds its scale
from a hint twice wrong: the Sagittarius Triplet master, 2026-11-19, solves to 5.983 arcsec/px from `--scale 3.1`
and was not tried at all with no scale; ASTAP then solved it, so a machine without ASTAP had no solution). Done
2026-11-20: "The scale ladder" below; replaced 2026-12-31 by the search of "G." #2269 stays open.

**Measured 2026-08-31 by `QuadCatalogFeasibilityProbe` (`TIANWEN_QUAD_FEASIBILITY=1`), and it splits
this phase in two: the matching half is dead, the SCALE half is alive and is the half this plan
actually cared about.**

The phase was written as: build quads from the top-K detected stars, build quads from the catalog
window, match on the five scaled distances, take the plate scale from the median longest-side ratio,
and let that replace the iterative proximity loop -- removing the dependence on the header scale on
the way, since `FOCALLEN` is only ever a hint.

The premise needed checking first, because this plan and `StarReferenceTable`'s XML doc contradicted
each other outright: the plan said the quad matcher had never been pointed at the catalog side, and
that doc said it had, with the answer "no quad lock at any K from 50 to 500 in either parity". So the
probe grants quad matching **every** confound in its favour -- the catalog is projected through each
frame's OWN frozen solution, so the two point sets share a pixel frame exactly: same scale, same
rotation, same translation, same parity, zero hint error. The headline is then tolerance-free, because
under a shared frame a genuinely corresponding quad has the same CENTRE, so coincidence can be counted
with no matcher and no threshold in the way.

| top-K | image quads | catalog quads | stars shared | **quads shared** | existing `FindFit` |
|---|---|---|---|---|---|
| 100 | 1,629 | 1,217 | 63.2% | **42 (2.6%)** | 0/24 panels |
| 200 | 3,414 | 2,624 | 63.4% | **124 (3.6%)** | 0/24 |
| 300 | 5,230 | 4,242 | 66.8% | **414 (7.9%)** | 0/24 |
| 500 | 8,989 | 7,898 | 73.2% | **1,419 (15.8%)** | 6/24 |

**Both documents were partly right, and neither conclusion was safe.** Quads ARE shared, so "no lock
at any K" was not a property of the data -- at K=500 the existing matcher locks 6 of 24 panels. But it
locks them only because the oracle projection makes `Dist1` comparable to 0.1%: `StarQuad.WithinTolerance`
compares `Dist1` in absolute px against the same tolerance as the five ratios, a mixed-unit test its own
doc admits "works because stacking images have near-identical Dist1 values". Under a real hint it does
not, which is what the earlier probe was measuring.

And the population argument holds where it matters: 73.2% of stars are shared but only 15.8% of quads,
far below the 0.73^4 = 28% that independent membership would give. One interloper in a neighbourhood --
a catalog star too faint to detect, a detected artefact absent from the catalog -- re-wires which four
stars are mutually nearest, so the quad is not the same quad. **That is why the matching half cannot
replace the refinement loop**, on two counts: 15.8% under the most favourable conditions obtainable
against the pair seed's 96/96, and a quad match yields quad CENTRES, where the CD matrix and the SIP
fit consume hundreds of sub-pixel STAR correspondences (the loop produces 300-1,400 per frame).

**What the shared quads do say is that the descriptor and the scale are excellent when the four stars
survive:** worst-of-five-ratios error median 0.0004-0.0010 and p90 <= 0.0039 against the 0.008 default
tolerance, with the implied scale (the `Dist1` ratio) at median 0.9998-1.0001 and p10-p90 inside +/-0.14%.

#### C'. What survives: recover the plate scale with no prior

The seed needs a scale prior *because a pair length has units* -- `MinPairLockScaleTolerance`, +/-5%,
and the comment there already names quads as the structural answer. A quad descriptor is five ratios,
which are scale-free, so a matched quad hands the scale back as the ratio of the two longest sides.
This needs a HANDFUL of matched quads, not hundreds of correspondences, which is exactly the regime the
table above says is available.

Measured under the production condition rather than a favourable one -- catalog through the header hint
(pointing wrong by up to 40 arcmin across this mosaic, unrotated where the real fields are rotated) and
the pixel scale deliberately wrong by **3.9%**, the marketed-versus-actual focal length this plan
already records, with `Dist1` **never compared** so no scale is assumed:

| ratio tolerance | comparisons | candidates | recovered (truth 1.039) | panels within 1% |
|---|---|---|---|---|
| 0.002 | 2,919,284 / 24 panels | 44/panel | **1.0360** | **23/24** |
| 0.004 | " | 52/panel | **1.0361** | **23/24** |
| 0.008 | " | 56/panel | **1.0362** | **23/24** |

~122k comparisons per panel, which is the same order as ASTAP's ~110k, and the answer lands 0.27% low
on a prior that was 3.9% wrong. Rotation is not a confound and that is the point: a distance is
invariant under rotation.

**What it buys, measured on the same frames.** A window is a WIDTH and a CENTRE, and sweeping the
width alone measures the centre -- which is how the first version of this table read as a floor that
was not there:

| scale window | declared centre | recovered centre |
|---|---|---|
| +/-5% (shipped) | 24,923,440 / 23 locked | 24,928,390 / 23 |
| +/-2% | 16,085,840 / 24 | 16,113,394 / 24 |
| +/-1% | 8,835,750 / 23 | 8,841,502 / 23 |
| +/-0.5% | 5,165,820 / 23 | 5,187,187 / 23 |
| +/-0.25% | 5,440,956 / **10** | **3,350,087 / 23** |
| +/-0.1% | 4,173,986 / **2** | **2,239,472 / 23** |

Hypotheses over 48 parity attempts; locks flat at 23-24, i.e. exactly one parity per panel, the fact
phase A rests on. Against the DECLARED scale locks survive to +/-0.5% and then collapse, because the
declared scale is itself 0.26-0.31% off the solved one on every panel of this mosaic, so a +/-0.25%
window excludes the answer. Against a recovered centre all six hold and hypotheses fall
monotonically to **11.1x**. The reason the shipped window is 5% is the unreliability of `FOCALLEN`,
not any property of the sky.

An earlier note here predicted a floor at ~0.5% from the `+/-3 px` absolute term in
`PairRansacLock`'s admission band, reasoning from the 601 px minimum baseline where 3 px IS 0.5%.
Measured, that is wrong: the pair POPULATION is mostly much longer baselines (to the ~4,000 px
diagonal, where the fractional half-width at 0.5% is 20 px against the same 3 px), so the fraction
still rules for most pairs. The floor binds the shortest baselines only.

The correctness half is the better argument. The header said 205 mm because that was typed into the
profile by mistake while the optics are 202.5 mm (1.2%), and a 130 mm lens was entered as its
MARKETED 135 (3.9%) -- which is systematic rather than a typo, so it recurs, and it put a 3,065-star
frame with 1,197 catalog stars in it outside the old 3% window entirely, so it did not solve at all.
A scale read off the stars removes that failure class rather than widening a window to survive it.

**Two things quads cannot do, so nothing downstream should be built expecting them.** They cannot
settle the PARITY -- reflection preserves distances, so a mirrored field has identical descriptors and
the parity race stays exactly as phase A left it. And they cannot supply the refinement loop's
correspondences, per the table above.

#### What shipped

`QuadScaleRecovery` (`Astrometry/PlateSolve/`), wired into `CatalogPlateSolver`:

- **The recovery runs ONCE, before the parity race.** It is parity-blind, so computing it inside each
  attempt would do identical work twice and could disagree with itself.
- **The guard is the SPREAD, and the candidate count is INVERTED.** `MaxRelativeSpread` = 0.01 (MAD
  about the median over the median). Across the 24 panels the 23 accurate ones sit at 0.0004-0.0014
  and the one bad one at 0.3699 -- a 264x gap. That bad panel produced **92** candidates, more than
  any good one (26-74), so a count threshold would have singled out the only untrustworthy recovery
  as the most trustworthy: contamination is chance ratio agreement, which is plentiful and scatters,
  where real shared quads are scarce and agree. `IQR/median` fails too (0.2968 and 0.1583 on panels
  that recover to 0.006% and 0.001%) because its percentiles sit in the contaminated tails.
- **`RecoveredScaleTolerance` = 0.25%, not the 0.1% the sweep permits.** The sweep centred on each
  frame's own SOLVED scale; the recovery delivers 0.065% worst case, so 0.1% would leave 0.035
  percentage points of slack over a one-dataset error estimate. 0.25% keeps 3.8x margin for 7.4x
  fewer hypotheses, and the last 1.5x is what an EXACT prior would earn -- a scale carried forward
  from a previous solve, which belongs with phase A's unshipped per-(OTA, camera) parity cache rather
  than with a fresh estimate.
- **The correction applies to the WHOLE attempt, not just the seed.** The seed's transform, the origin
  `InverseTanProject` derives from it and the CD matrix `AttachCDMatrix` builds all live in one
  projection's space; correcting the seed alone mixes two, which is the shape of both bugs the
  acceptance gate originally found here (the origin-convention bias and the SIP reference-pixel
  mismatch).
- **A failed narrow seed RETRIES on the header's scale at +/-5%.** That is what makes the narrow
  window safe to attempt at all: a stale or unlucky recovery costs one extra pass that is cheap by
  construction (2.2M hypotheses against 24.9M) and can never turn a solvable frame into a failure.

On the committed NGC 3576 frame the recovery fires and beats the header by 2.5x: `FOCALLEN` implies
2.8724"/px, the recovery returns 1.00269 from 27 candidates at spread 0.0017 (2.8647"/px), and the
solve lands at 2.8669 -- 0.077% out, inside the 0.25% window with 3.2x margin.

**`PlateSolveBenchmarks` cannot resolve this, and hypotheses stay the unit.** Run after the change it
reports the full hinted solve at a MEAN of 272.9 ms with an Error of **+/-98.3 ms** (36%) and a 514 ms
outlier, on a box that had been building all session. The 331 ms this plan quotes above is a MEDIAN on
a quiet box, so the two are not comparable -- reading a 331 -> 273 improvement off them would be
precisely the cross-build wall-clock comparison that is wrong here. The harness's resolution was
always stated as right for a 2-4x whole-solve target and not for a 10% delta, and the seed is only a
part of the solve, so a 7.4x cut in SEED hypotheses is expected to sit under that floor. Anyone
wanting the ms must run before and after in one sitting on an idle machine.

**The negative case for a SCALE estimator is not the obvious one.** Asserting that an unrelated field
must yield NO scale is wrong, and writing it that way is how this got found: 8 of 24 non-overlapping
panel pairs answer confidently and every answer is RIGHT, because both panels come from the same
camera through the same optics, so two unrelated patches of sky genuinely share a plate scale.
Positional unrelatedness is `PairRansacLock`'s problem. The hazard that matters is a confident ratio
that is not the true one, so `QuadScaleRecoveryTests` shifts the second field's scale instead: at
x0.80 the answer tracks the shift, at x1.25 it declines outright, and it never invents ~1.0 from
chance agreement.

#### The scale ladder: a frame that states no scale (2026-11-20, REPLACED 2026-12-31)

**Replaced by the search of ["G."](#g-where-a-frame-lies-asked-of-its-stars-alone-2026-12-31)**, which needs no place either, reads wide frames and is
faster. `ScaleLadder`, its probe and its tests are gone; what follows is what it was and what was measured with it.

**Issues:** #2249 (done here); #2268 (wide-lens frames get no answer; done by "G."); #2269 (the solver's own recovery, cut to
equal counts).

A frame with no `PIXSCALE`, no `FOCALLEN` with a pixel size and no solved matrix was refused in a few
milliseconds, before a star was detected. The owner, 2026-11-19, on the Sagittarius Triplet master: it "should
still work with the tycho stars, that is yet another defect we need to fix". The recovery above needs no scale to
compare quads, but it does need the two star sets to be about the same stars, and which catalogue stars are "in
the frame" depends on the scale believed. So the scale is searched: `ScaleLadder` walks believed scales from a
12 degree frame down, a factor of 1.25 a rung, and asks the recovery at each.

**It answers a scale, never a solution.** `CatalogPlateSolver` takes the answer as the frame's `ImageDim` and
solves as it would from a header's: its own recovery, quad seed, parity race and acceptance gate all run. A wrong
answer costs one failed solve. Nothing in the gate moved.

**How far one rung reaches, which sets the step** (`ScaleLadderProbe.ReportHowFarOneRungReaches` on nine masters;
the believed scale over the true one at which the recovery answers, and its candidates):

| master | true scale, field | answers from, to (as shipped) | answers from, to (equal counts) | candidates at 0.8, at 1.0 (equal counts) |
|---|---|---|---|---|
| Sagittarius Triplet | 5.98, 5.1 deg | 0.5 to 1.0 | 0.5 to 1.0 | 49, 15 |
| Andromeda | 6.91, 8.0 x 5.6 deg | 0.6 to 1.0 | 0.6 to 1.0 | 45, 11 |
| Tarantula | 2.87, 2.4 deg | 0.6 to 1.1 | 0.6 to 1.1 | 42, 25 |
| Centaurus A | 1.58, 1.8 x 1.2 deg | never (8 candidates at best) | 0.7 to 1.25 | 49, 33 |
| Horsehead | 2.87, 2.4 deg | 0.7 to 1.1 | 0.7 to 1.1 | 55, 24 |
| M83 | 5.98, 5.0 deg | 0.6 to 1.1 | 0.6 to 1.1 | 103, 24 |
| Helix | 1.71, 1.6 x 1.1 deg | never | never | 66 catalogue stars in the frame |
| Orion wide, 35 mm lens | 21.2, 18 deg | never | never | 3 at 1.0 |
| Carina wide, 24 mm lens | 23.9, 26 x 15 deg | never | never | 0 at 1.0 |

The table's believed scales are 0.25, 0.33, 0.4 and then tenths to 1.1, 1.25, 1.5 and up, so an edge is known to
the next of those. The span from first to last answer is 1.57 on the narrowest frame (Horsehead) and 2.0 on the
widest, which a step of 1.25 fits into at least twice. Three things the table says beyond the step:

- **The recovery answers best under the true scale, not at it** (42 to 103 candidates at 0.8, 11 to 33 at 1.0).
  At the true scale the detections' brightest 500 share most quads with a catalogue cut that starts 100 to 250
  ranks down on three of the five masters with over 400 catalogue stars in the frame
  (`ReportWhichCatalogueDepthAnswersAtTheTrueScale`), which a narrower believed frame gives.
- **"Equal counts" is the ladder's, and it is what makes a narrow frame answer.** The solver's own recovery takes
  the brightest 500 of each side independently, so on the Centaurus A master 500 detections meet the 288 catalogue
  stars the frame holds and it never answers. Cut to the smaller count on both sides it answers from 0.7 to
  1.25. The ladder hands the recovery equal spans; the solver's own call is unchanged and is #2269.
- **Two kinds of frame get no answer at any rung.** Too few catalogue stars (Helix, 66 Tycho-2 stars in the
  frame), and the two wide-lens masters, on which no catalogue depth from rank 0 to 8000 answers at the true scale
  either (#2268; #402 is the acceptance gate's own trouble with very wide fields). So the ladder starts at a
  12 degree frame, whose rung reaches frames to about 20 degrees, and ends at the first rung whose frame holds
  under the 50 catalogue stars the recovery needs: a narrower frame holds fewer still.

**An answer is believed when a second question agrees within 1 %.** The second is asked at 0.8, 0.9, 0.7 and then
1.0 of the implied scale, leaving out any that stands within 5 % of the rung itself (the same stars would agree
with themselves). The first form asked 0.8 and then 1.0 only, and declined 7 of the 24 frozen Vela panels on a
right first answer: their rung had landed at 0.79 of the truth, so 0.8 was left out, and at 1.0 the recovery does
not answer on those panels. With the four fractions all 24 answer.

**What the ladder answers** (`ScaleLadderProbe.ReportWhatTheLadderAnswers`: told the hint and nothing else; the
hint exact, then moved north by a quarter, a half and three quarters of the frame's long side):

| master | off the truth: hint exact | a quarter off | a half off | three quarters off | rung that answered |
|---|---|---|---|---|---|
| Sagittarius Triplet | -0.02 % | +0.02 % | +0.01 % | +0.01 % | 5 |
| Andromeda | +0.01 % | -0.03 % | -0.49 % | none | 3 (4 at a half off) |
| Tarantula | -0.01 % | +0.03 % | -0.01 % | none | 8 |
| Centaurus A | -0.03 % | -0.04 % | none | none | 9 |
| Horsehead | -0.03 % | -0.02 % | -0.01 % | none | 8 (9 at a half off) |
| M83 | -0.01 % | -0.01 % | 0.00 % | -0.03 % | 5 |
| Helix, Orion wide, Carina wide | none | none | none | none | |

The walk takes 6 to 42 ms and its one catalogue query 8 to 119 ms (11,000 to 61,000 stars); the star detection
before it, on the whole frame, 100 to 725 ms. On the frozen Vela mosaic (`ScaleLadderTests`) it answers all 24
panels, the worst 0.067 % off its solved scale, and declines all 22 panels pointed at a field that shares no sky
with them.

**The issue's own cases** (`tianwen solve`, no `--scale`, the hint of the issue): the Sagittarius Triplet master
solves at 5.983 arcsec/px with 488 matches and the Andromeda master at 6.910 with 409, each the solution the same
frame gives with its scale stated. The ladder's part was 410 to 750 ms on the first (three runs) and 604 and
625 ms on the second, most of it the detection (8,507 and 14,716 stars). The committed NGC 3576 frame with its focal length taken out of the
header solves in about 0.5 s at the 2.8669 it solves at with the header's scale; the ladder's answer was 2.8657
(`RealFrameSolveTests.TheRealFrameSolvesWithNoScaleStatedAnywhere`).

**What it does not do.**

- It is asked only where NO scale is stated. A stated scale that is far wrong is still believed: the Andromeda
  master told `--scale 3.0` fails as before.
- The detection runs on the whole frame, since the bin the solve proposes is read off the scale. On a very large
  frame that is seconds, once, on a path that used to refuse.
- It needs the hint. With the hint half a frame off five of the six masters still answer; three quarters off, two.
- **It leaves the light path's remembered scale alone** (`SolveHintCache`, #2273). That entry is how wrong a typed
  focal length is. A solve whose scale the ladder supplied has no typed focal length behind it, so it neither
  applies the remembered ratio nor stores one: its own would be about one, and the next frame of that light path
  that does state a focal length would read it as its own error. The entry holds its ratio and its parity together,
  so such a solve does not teach the parity either; it still reads it.
- **Tried and not kept:** cutting both sides to the disc that is in frame at any camera angle. It moves the
  answering span up (0.7 to 1.25 on three masters) and narrows it on every one (1.38 to 1.79 against 1.57 to 2.0).

#### What a solve costs now, cold and warm (measured 2026-09-01)

`SolveTimingProbe` (env-gated `TIANWEN_SOLVE_TIMING`) solves five committed real frames six times over
per process, three processes, medians. It exists because the two costs a session pays are different
and **BenchmarkDotNet can only ever see one of them**: the catalog is cached per process, so a BDN
second iteration is already a warm start, and the cold half is the 51% row in the budget above.

Cold -- first frame in a fresh process (NGC 3576, the most expensive of the set). Excludes host startup:

| stage | ms |
|---|---|
| catalog init (ONCE per process) | 266 |
| FITS load, 10 MB gz -> 3008x3008 | 184 |
| solve (query 30 / detect 110 / quad 13 / seed+refine 134) | 312 |
| **cold, to a WCS** | **762** |

Warm -- the same process, solve only:

| frame | scale | detected | warm | cold pass 1 |
|---|---|---|---|---|
| NGC 3576, SH61 270 mm, 3008x3008 GRBG | 2.87"/px | 8103 | **221 ms** | 312 ms |
| HD 71216, Samyang 130 mm, 3008x3008 | 5.97 | 1932 | **106** | 168 |
| Horsehead, Samyang 135 mm, 3008x3008 (SharpCap) | 5.74 | 2227 | **60** | 165 |
| Vela P8 crop, 2354x2150 mono | 5.97 | 4003 | **120** | 248 |

Cold-to-warm on the solve alone is 1.4x-2.7x and it is **all JIT** -- the second solve of ANY frame is
warm, not only of the same one. Share of a warm solve: seed+refine 43-61%, detection 34-47%, catalog
query 1.4-3.7%, quad recovery 0.9-2.0%. So **phase B really is finished** (2-6 ms), and **C' costs
1-2 ms to remove 7.4x of the seed's work**.

**Recovery fires on 2 of these 5 frames, and the gate that refuses is the CANDIDATE COUNT, never the
spread.** Where it answers: 27 and 18 candidates at spread 0.0017 / 0.0004 against the 0.01 bar. Where
it declines: 8, 6 and 4 candidates against `MinCandidates = 10`, deterministically, same counts every
run. The guard that protects correctness is therefore carrying 6-25x of margin while the count gate
does all the refusing, which makes `RatioTolerance = 0.004f` the knob worth loosening -- coverage
would rise and the spread guard would still refuse a wrong answer. It matters because the frame it
declined on is the one that needed it most: the SharpCap Horsehead states `FOCALLEN = 135`, implying
5.7449"/px against a solved 5.9744 -- **4.0% wrong**, saved only by the +/-5% fallback. The same
recovery fires on 94 of 96 frozen Vela frames, so the low coverage is a property of real captured
frames, not of the method.

**The failure path costs 4.0 s, 65x a warm success**, because the refinement loop runs to exhaustion
before the acceptance gate refuses. The frame that prices it, the `Vela_SNR_Panel_10` crop, turns out
to be a real gap in this solver -- and **the obvious experiment gives the wrong answer about it**. It
does not solve at any search radius out to 12 deg (75,062 catalog stars) nor at any scale from 0.5x to
2x the declared one, which reads as "not pointing, not scale". Both sweeps are misleading. ASTAP
solves the same file in 0.7 s with 71 of 72 quads matched, and its solution says why: the crop's
header points **93 arcmin** from where the frame actually is, on a **2.17 deg** field. That is 70% of
the frame width, leaving the hint-projected frame overlapping the real one by **26%**. Hand our own
solver ASTAP's centre and it solves in **23 ms** with 613 stars matched -- faster than anything else
in the set.

**A wider search radius cannot fix a bad hint, which is the whole trap.** `searchRadius` widens the
catalog QUERY, while the seed's anchor pool is the brightest catalog stars that project INSIDE THE
FRAME from the hint -- so the pool's footprint is the hint's own frame however wide the query gets,
and three quarters of it is off-frame and undetectable by construction. That is the same failure mode
the margined anchor pool exists for, at an offset far past what a 10% margin reaches. ASTAP does not
have it because its `-r` means "search a spiral of sky POSITIONS around the hint", not "query wider".
The control sits right beside it: the P8 crop's header is 12 arcmin off (5% of its frame width, 93%
overlap) and solves normally. **So the missing capability is a positional search around the hint**,
not a bigger radius and not a bigger catalog -- worth its own phase if a wrong-by-a-field-width hint
is a case worth serving, which for a mosaic crop or a badly-synced mount it is.

**The header is not mis-annotated -- it is accurate about a different thing.** `OBJECT = HD 72800`
with `OBJCTRA`/`OBJCTDEC` at 08 32 56 / -47 36 17, and the catalogued HD 72800 sits **0.4 arcmin**
from exactly that (P8's `HD 74167` likewise, 0.3 arcmin). The pointing record is faithful; it records
where the SCOPE WAS AIMED for the panel, and these pixels are 93 arcmin from it. The frozen star lists
settle where that came in: the full panel 10 has a hint error of **0.3 arcmin**, so the mount's own
pointing was excellent and the offset is introduced by the crop, which kept the panel's header. A
consumer cannot tell: nothing in a FITS header states that `OBJCTRA` still describes the frame after
someone crops it, which is the same class of trap as `RA`/`DEC` not being the frame centre.

**What actually predicts a seed failure is hint error as a FRACTION OF FRAME WIDTH**, and the frozen
set brackets it:

| | hint error | frame | as % of width | seeds? |
|---|---|---|---|---|
| P8 crop | 8.1 arcmin | 3.90 deg | 3.5% | yes |
| worst full panel (P15b), of 96 | 58.7 arcmin | 4.98 deg | 19.6% | yes |
| P10 crop | 93.0 arcmin | 2.17 deg | **71.4%** | no |

The seed's two anchor-pool policies carry margins of 0% and 10%, so tolerating ~20% is about what the
margined pool plus the frame's own slack buys, and 71% is far outside it. **That is the number to
design against** -- not the absolute arcminutes, which is why a 4.98 deg panel survives an error seven
times larger than the one that kills a 2.17 deg crop.

**Narrowband is NOT implicated, and the quad-candidate count is not an independent signal.** These
panels are HOO (Ha into R, OIII into G and B), so "the anchor pool is ranked by a broadband magnitude
the image does not measure" was the natural competing explanation, and P10's 4 agreeing quad
candidates against P8's 18 looked like its evidence. It is not: `QuadScaleRecovery` projects the
catalog through the SAME hint the seed does, so a 74%-off-frame projection starves the quad list by
exactly the same mechanism. Re-hinted, the identical HOO pixels give **17 candidates at spread
0.0005**, an rms of 0.19 px and 613 matched stars. **So read a declined recovery as evidence about the
HINT as much as about the frame** -- which is worth remembering next to the real-frame decline counts
above, where the header's pointing was never separately checked.

Nothing regressed: P10 had never been asked for a WCS before (it is a stretch / colour / codec fixture
everywhere else), which is exactly why the gap had gone unmeasured.

#### "The matching half is dead" is contradicted by an existence proof, and the difference is HOW the quads are built

**ASTAP solves both Vela crops, from quads, in 0.66 s and 1.54 s** (measured 2026-09-01 against
CLI-2025.11.19 with the D80 database, on the identical files, agreeing with us to 3.2 arcsec and to 4
significant figures of plate scale). Our probe says quad matching against the catalog shares 2.6% of
quads under conditions granted every confound in its favour. Both are real, so **the verdict above is
about OUR QUAD CONSTRUCTION, not about quad matching**, and it should not be read as closing the idea.

The likely mechanism, from the source rather than from theory. `find_quads` builds each quad from a
star **plus its three nearest neighbours** (lines 380-413), deduplicated by quad centre. A
nearest-neighbour graph is only reproducible between two star lists drawn from **comparable
populations**: one extra faint star in the image that the catalog lacks re-points its neighbours'
quads and the descriptor changes completely. ASTAP therefore matches the DENSITIES explicitly ---
`nrstars_required := round(nrstars*(height2/width2))`, scaled by `oversize2^2`, with the comment "So
the star density will be the same as in the image to solve" (line 1633) --- on top of the hard
`max_stars` cap that keeps both sides shallow.

**C0, run 2026-09-01, settles it: the phase is ALIVE and the builder was never the problem.**
`ReportWhetherSharedQuadsAreAPopulationOrAConstructionProblem` adds three arms to the probe --- the
shipped baseline, a CEILING that builds both quad lists from only the mutually matched stars (not
achievable at solve time, it reads the answer; it exists to test the builder), and a sweep of the
catalog cut, which is the only knob a real solve has.

| image top-K | baseline shared | **ceiling** | stars det->cat | cat->det |
|---|---|---|---|---|
| 200 | 3.6% | **99.7%** | 63.4% | 94.5% |
| 500 | **15.8%** | **99.8%** | 73.2% | 91.8% |

- **The builder is sound.** Given the same stars on both sides the quad lists agree 99.8%, so nothing
  about the three-nearest-neighbour construction is unstable. Every point of the shortfall is
  population.
- **2.6% is the K=100 row, and the rate climbs steeply with K.** At the 500 we already cap at it is
  **15.8%**, which is ~59 shared quads per panel against ASTAP's own bar of
  `minimum_quads = 3 + nr_quads/100` ~= 7. An 8x margin, not a marginal pass. **Do not quote the 2.6%
  without its K.**
- **The catalog cut has an OPTIMUM, and it is not "more".** At K=200 the best cut is 1.5x the image
  count (10.1% against 3.6% at 1x); at K=500 it is 1x. Past the peak the shared fraction FALLS --- 4.5%
  at 2x, 1.2% at 3x --- while star overlap keeps rising to ~84%. Extra catalog stars the image never
  detected re-point the catalog-side neighbour graph and destroy quads rather than adding them. So the
  cut is a tuned quantity, and "query more catalog" is actively wrong.
- **`cat->det` sits near 92% throughout**: almost every catalog star IS detected. The asymmetry is
  ours --- we detect far deeper than Tycho-2 --- which is why the cut has to come down to meet it
  rather than the catalog reaching up.

**This also identifies the real blocker, and it is C1 rather than anything about quads.** Under these
conditions both sides share a pixel frame exactly, so `Dist1` agrees to well under a pixel --- and
`FindFit` still locked only **6 of 24 panels** at K=500 and **none at K<=300** (the table above). Its
`quadTolerance` (0.008 default) is applied to `Dist1` in ABSOLUTE PIXELS beside five dimensionless
ratios, exactly as `StarReferenceTable`'s own doc warns ("this tolerance has mixed units: it works
because stacking images have near-identical Dist1 values"). 1,419 quads coincide at K=500 and the
matcher passes 73 of them as pairs, i.e. rejects 19 in 20. A ratio-only match with `Dist1` demoted to
windowing plus scale recovery is the whole fix.

**C1, also 2026-09-01: the matcher was the whole blocker, and it is fixed.**
`FindFit`/`FindFitWithDiagnostics` take an optional `scaleTolerance`. Null keeps the shipped
behaviour exactly -- an ABSOLUTE `quadTolerance` window on `Dist1` plus the six-value
`WithinTolerance` -- so every stacking caller is unchanged by construction. Supplied, the candidate
window becomes MULTIPLICATIVE (`Dist1 / (1+s) .. Dist1 * (1+s)`, still monotonic, so the two-pointer
walk is untouched) and the descriptor test drops to `StarQuad.RatiosWithinTolerance`, the five
scale-free values.

| image top-K | `scaleTolerance` | locks | raw quad pairs |
|---|---|---|---|
| 500 | none (shipped) | 6 / 24 | 73 |
| 500 | **0.01** | **24 / 24** | **1,368** |
| 500 | 0.05 | 24 / 24 | 1,384 |
| 500 | 0.10 | 24 / 24 | 1,392 |
| 200 | none (shipped) | 0 / 24 | 6 |
| 200 | 0.01 | 14 / 24 | 122 |

**The sweep is the finding, not the on/off.** From 1% to 10% the pair count moves 1.8% and the locks
not at all, so what blocked them was the window's SHAPE -- absolute pixels against a dimensionless
quantity -- and not its width. A wider absolute tolerance would never have found this; only changing
the units does. Implied scale comes back at 1.0001, as it must for two fields sharing a pixel frame.

**The `none` rows are deterministic, and the 6 is a noise floor, not a fluctuation** (corrected
2026-09-02). `FindFit`'s RANSAC is seeded (`new Random(42)`), so one input locks the same panels every
run: the C0 baseline probe and this probe both report exactly 6/24 at K=500 and 0/24 at K=200 in the
same process. An earlier draft of this section quoted "0 of 24" beside the K=500 figures and explained
the mismatch as RANSAC noise -- both halves were wrong, and the mechanism had not been checked against
the code (the seed carries a comment saying the matcher must be reproducible). What the 6 IS fragile
against is the input set, a different cut or detector, not a re-run. The 24/24 is a different regime
altogether: 1,368 pairs against 73.

**C2', the measurement the whole phase actually rests on: a WRONG HINT costs a quad match nothing.**
C0 and C1 both projected the catalog through each frame's own solution, which is a perfect hint --
and the case phase C exists for is the one where it is not. Re-run with the window centred on a
DELIBERATELY WRONG hint, widened by 0.6 frame so the true field is still covered, the catalog cut
scaled by AREA so the density matches the image, and the scale prior wrong by 3.9%:

| hint error | parity | locks | raw pairs | implied scale |
|---|---|---|---|---|
| 0.00 frames | std | 24 / 24 | 431 | 1.0389 |
| 0.25 frames | std | 24 / 24 | 479 | 1.0383 |
| 0.50 frames | std | 24 / 24 | 566 | 1.0374 |
| **0.70 frames** | std | **24 / 24** | 594 | 1.0365 |
| **0.70 frames** | **mirrored** | **24 / 24** | 595 | 1.0364 |

- **0.70 frame widths is exactly the panel 10 condition** -- the crop whose header points 93 arcmin
  away, which starves the pair-lock anchor pool and costs 3.17 s in the positional search. The quad
  match locks every panel at that error. The geometry never degrades, because a descriptor built
  from ratios cannot care where the projection was centred.
- **The raw pair count rises with the offset (431 -> 594), and it is not more catalog stars.** An
  earlier draft said the widened window admitted more; the window is the same 0.6 margin on every row
  and the cut sat at its 1,452 cap on every panel at every offset (measured 2026-09-02). What moves is
  how many of that fixed cut land on the TRUE frame -- 294, 305, 317, 311 per panel across the four
  offsets, against 300 detected -- because the brightest 1,452 of a shifted window are a different
  1,452. Inliers rise with the raw pairs (349 -> 485) and catalog quads move 2%, so the extra pairs
  are genuine, not chance. The density match by window AREA is therefore approximate at the 10% level,
  and the pair count is sensitive to the catalog's depth on the frame at that level -- slightly deeper
  being slightly better here, which does not contradict C0's collapse at 2x and 3x.
- **Parity is free, and this measures it rather than arguing it.** Mirrored and standard differ by one
  or two pairs in ~595 and both lock 24 of 24. The two-parity race the seed runs today is pure waste
  for a quad matcher; `SolveHintCache`'s parity half exists to claw back a cost this does not pay.
- **The 3.9% scale error is irrelevant AND recovered**: implied scale 1.0389 against the 1.039
  injected.

**Cut the catalog by DENSITY, not by count -- C0's sweep conflated two things.** Adding catalog stars
at the same area means going DEEPER, which re-points neighbours and destroys quads (the 15.8% -> 4.5%
-> 1.2% collapse). Adding them by WIDENING the area does not touch the neighbours of the stars already
inside, which is why a 4.84x window at 4.84x the count behaves like the 1x case. The rule is
`catalogCount ~= detectedCount * areaRatio`.

Worth the effort because of what point 5 above says it buys: not a constant factor, but a positional
search whose expensive half stops depending on the trial centre, and the deletion of the parity race
outright. The two things we measure worst at are the two things it addresses. **C2' is the evidence
that both actually follow** -- a hint wrong by most of a field is what the positional search exists to
repair, and a quad match simply does not need repairing.

**Revised phasing, in dependency order.** C1 first because it is a latent bug independent of all this;
C0 is done.

| | step | gate |
|---|---|---|
| ~~C0~~ | ~~is it population or construction?~~ | **DONE: population, ceiling 99.8%** |
| ~~C1~~ | ~~ratio-only descriptor match; `Dist1` demoted to the sliding window and to scale recovery~~ | **DONE: 24 of 24 panels lock** |
| ~~C2'~~ | ~~does it survive a wrong hint and the wrong parity?~~ | **DONE: 24 of 24 at 0.70 frames, either parity** |
| C3 | quad seed as an ALTERNATIVE to `PairRansacLock`, ahead of the parity race (attempt 1 placed it after, and REVERTED -- see below) | it fires at all on a committed real frame |
| C4 | quads in the positional search: build image quads once, move only the catalogue | the 93-arcmin crop under 1 s (it is 3.17 s today, ASTAP 1.54 s) |

**C3 is where the risk moves from "does it work" to "does it work on OUR inputs".** Everything above
runs on frozen star lists whose detections are already clean and whose catalog is Tycho-2 projected by
the test. A real solve adds the things the frozen set cannot: nebulosity ranked as bright by flux
(`SolverAnchorQualityProbe` exists for exactly this), a catalog query whose region and epoch the solver
picks, and the acceptance gate's own verdict. Keep `PairRansacLock` -- the quad seed is an alternative
route to an ORIGIN, judged by the same gate, so a quad failure costs the old path and nothing else.

#### C3, attempt 1: REVERTED, and it moved the target

Wired as an extra tier ahead of the positional search -- reached only where both parities have already
failed, so a frame that solves today could not pay for it -- and pointed at the Vela panel 10 crop, the
93-arcmin-off frame the whole phase is aimed at. **It declined, and two measurements came out of the
attempt that matter more than the feature did.**

**1. The positional search is 48 ms, not seconds.** Instrumented on that frame it seeds at
*candidate 2, 0.75 deg from the hint, in 47.7 ms*. So the 3.17 s a relocating solve costs is almost
entirely the two FAILED pair-lock parities that run before it, and **anything placed after them saves
nothing by construction**. That invalidates C3's placement rather than its idea: a quad seed has to run
INSTEAD OF the parity race, not after it. It also re-reads the phase-D cap measurement -- the 3.8 s the
cap saved on this frame was seed cost, not search cost.

**2. Quads that lock 24 of 24 on the frozen lists find ZERO pairs on the real crop.** 442 catalog quads
against 96 image quads, 0 raw pairs, in both parities. Three fixes were tried and none of them was it:
its own wider catalog query (the ordinary one is sized to the frame, so a window 0.6 frames wider runs
off the end of it -- a real bug, and worth keeping in mind); cutting the catalog to the image's count;
then cutting the IMAGE to the catalog's density, since the catalog is the shallower side here (589
stars over 4.84x the frame is ~122 per frame area against 300 detected, and a 2.5x density gap means
~1.6x longer nearest-neighbour distances, which a 5% `Dist1` window cannot bridge). With densities
matched it is still 0 pairs, and the distributions say why: `Dist1` spans 7.4-187.8 px for the catalog
against 60.4-333.8 px for the image. They overlap, so the ratios simply never agree -- **the two sides
are not the same four stars**, on a frame where the hint is 93 arcmin off and the catalog window is
therefore centred on the wrong sky.

**What the frozen set could not have told us, stated plainly.** C2' offset the hint by up to 0.70
frames and still locked 24/24 -- but it projected through a RECTANGLE built by the test around the
frame, and cut both sides from that same footprint. Production projects through
`ProjectCatalogStars(rotationInvariant: true)`, a DISC centred on the hint, and ranks by catalog
magnitude while the image ranks by measured flux on an HOO narrowband crop. Those are exactly the
"does it work on our inputs" differences this section warned about, and they were enough. **The C2'
result is not wrong, but it does not transfer as written**, and the next attempt should reproduce the
production projection inside the probe before touching the solver again.

The attempt order that followed: (a) make the probe use `ProjectCatalogStars` rather than the test's own
projection, so the frozen set measures what production does; (b) settle whether the ranking mismatch
(flux against V on narrowband) is what breaks membership; (c) only then wire it, and wire it AHEAD of
the parity race, where the time actually is. (a) and (b) are answered below.

#### C3, attempt 2 (a): through the production projection it locks, the crop included (2026-09-02)

`ReportWhetherTheQuadMatchSurvivesTheProductionProjection` runs the ratio-only match through the
solver's own `ProjectCatalogStars`, inside the solver's own query box, on the REAL header hints -- the
24 frozen panels first, then the panel-10 crop itself through the real catalog. **Attempt 1's zero was
a density mismatch in the attempt, not a property of the inputs.**

**The frozen panels' header hints are nearly perfect** (median 0.001 frames, p90 0.004, max 0.128), so
they do not exercise the relocating case at all; C2' and the crop are the wrong-hint evidence. Image
top-K 300; the two parities give identical rows, as a mirror-invariant descriptor must:

| query box | pool | locks | raw pairs | inliers | projected / panel | cut | on the true frame |
|---|---|---|---|---|---|---|---|
| 0.75 x FOV (the default) | disc (seed pool 1) | 24/24 | 315 | 303 | 2,791 | 235 | 233 |
| 0.75 x FOV | rect, margin 0 | 24/24 | 387 | 371 | 3,547 | 300 | 293 |
| 0.75 x FOV | rect, margin 0.1 | 24/24 | 451 | 426 | 5,104 | 432 | 307 |
| 0.75 x FOV | rect, margin 0.6 | 24/24 | 223 | 187 | 8,032 | 1,452 | 652 |
| 0.75 x FOV | rect, margin 1.0 | **0/24** | 65 | 24 | 8,032 | 2,700 | 1,211 |
| 1.6 x FOV | rect, margin 0.6 | 24/24 | 579 | 497 | 17,063 | 1,452 | 317 |
| 1.6 x FOV | rect, margin 1.0 | 24/24 | 765 | 631 | 30,530 | 2,700 | 339 |

**The one failure is the density rule applied to the wrong area.** A 1.0-margin window is 9x the
frame, but the 0.75 x FOV query box covers only 2.25x of it, so a cut of 300 x 9 = 2,700 lands 1,211
stars on the true frame against 300 detected -- 4x deeper than the image, which is C0's collapse. The
same window with a box that covers it puts 339 on the frame and locks 24/24 with the most pairs of any
row. **Rule: the cut scales by the area actually COVERED -- the window intersected with the query box
-- never by the nominal window.**

**The crop.** 1310x1291 at 5.966"/px (a 2.17 deg field), 1,569 detected, header 0.71 frames from
ASTAP's centre. Every policy locks, in both parities, and every locked affine puts the frame centre
0.0-0.1 arcmin from ASTAP's 08:41:47.5 -48:02:24, at 0.01-0.09 px rms on the quad centres:

| query box | image K | pool | raw pairs = inliers | implied scale | `Dist1` image / catalog (px) |
|---|---|---|---|---|---|
| 0.75 x FOV (2,436 stars) | 300 | disc | 6 | 0.9986 | 39.9-231.7 / 14.5-307.7 |
| 0.75 x FOV | 300 | rect, margin 0 | 13 | 0.9986 | 39.9-231.7 / 14.5-265.5 |
| 0.75 x FOV | 300 | rect, margin 0.6 | 38 | 0.9982 | 39.9-231.7 / 7.4-295.4 |
| 0.75 x FOV | 500 | rect, margin 0.6 | 34 | 0.9984 | 22.3-218.1 / 7.4-296.8 |
| 1.6 x FOV (7,961 stars) | 300 | rect, margin 0.6 | 41 | 0.9983 | 39.9-231.7 / 4.4-303.0 |
| 1.6 x FOV | 300 | rect, margin 1.0 | 49 | 0.9983 | 39.9-231.7 / 4.4-395.8 |
| 1.6 x FOV | 500 | rect, margin 1.0 | 60 | 0.9985 | 22.3-218.1 / 4.4-241.5 |

Implied scale 0.9985 against the header's 5.966"/px is 5.975"/px; the accepted solve reports 5.9734.
The disc -- production's first pool, centred 0.71 frames from the truth -- still finds 6 quads in the
sliver it shares with the real frame, and they are enough. **What attempt 1 measured was its own cut**:
`Dist1` of 60-334 px on the image side against 7-188 on the catalog side says the image carried far
fewer stars than the catalog cut (96 image quads is roughly 130 stars at the ~0.7 quads per star the
frozen panels build, against ~450 catalog stars in the disc), and a 3.5x density gap re-points every
neighbour. Cut by covered area, both sides span the same range and the ratios agree.

**(b) is answered in passing.** The crop is an HOO narrowband frame ranked by measured flux against a
V-ranked catalog, and it locks with 34-60 inliers. Ranking is not what breaks membership.

#### C3, attempt 2 (c): SHIPPED 2026-09-02 -- the quad seed runs AHEAD of the parity race

`CatalogPlateSolver.TrySeedByQuadMatch`: one ratio-only quad match, one parity (`xSign = +1`), through
a rectangle `QuadSeedMarginFraction` (0.6) wider than the hinted frame on each side, cut to the image's
density over the area the query box actually covers, `QuadSeedMinimumPairs` (6) raw pairs before RANSAC
is asked. A lock answers the three things the race is expensive without, and the race then runs from
them: the ORIGIN (the frame centre mapped through the affine and inverse-projected), the SCALE (the
median `Dist1` ratio in `QuadScaleRecovery.Recovery`'s convention, superseding the recovery's histogram
and the cache's memory alike, since it is a verified consensus on THIS frame) and the PARITY BELIEF (the
affine determinant's sign, feeding the same doubted-half budget the cache feeds). It moves only what the
race STARTS from: the pair-lock still seeds at full fidelity and the acceptance gate still decides, so a
wrong quad seed costs a pass, never a wrong WCS. The caller's hint is kept for the positional search and
its radius check, which are statements about the hint.

| panel-10 crop (Debug, one box, one session) | before | after |
|---|---|---|
| first solve, wall clock | 10,851 ms | 280 ms |
| second solve on the same light path | 9,868 ms | 65 ms |
| seed hypotheses, first solve | 9,165,717 | 8,381 |
| seed hypotheses, second solve | 5,813,243 | 8,381 |
| what relocated the frame | the positional search, after both parities had failed at the hint | the quad seed: 20 of 20 pairs, 92.9 arcmin, mirror parity read off the determinant |
| first solve, Release build | 3.17 s as recorded in the attempt-1 section (configuration not noted there) | 217 ms |
| second solve, Release build | not measured | 46 ms |

The 1,094x in hypotheses is the number to quote (counts compare across builds; the wall clock is one
box). ASTAP solves this file in 0.7 s (`RealFrameSolveTests`), so the relocating frame that was our
worst case against it now comes in 3x ahead; the good-hint NGC 3576 frame is 156 ms warm in Release.
The seed itself costs a projection, two quad lists and one two-pointer match, and reports its own time
on the `quad seed ... in {Ms}ms` debug line.

Two consequences worth recording:

- **The cache's end-to-end pin on this frame is gone, and that is correct.** The second solve used to
  spend 1.6x fewer hypotheses because the remembered parity capped the doubted half; the seed now tells
  the FIRST solve the parity and the scale, so both solves spend the same on the half that answers, and
  `RealFrameSolveTests` pins that no material saving is left. The cache still earns its keep wherever
  the quad seed declines; no committed fixture reproduces that.
  **The abandoned half is not deterministic, and a band on the total cannot hold (2026-09-01).** The
  first CI run after this landed read 8,381 hypotheses on the first solve and 8,381 on the second on
  every leg but one; the ubuntu x64 leg read 12,477 then 8,381 and failed the +/-25% band, and the
  next run's x64 leg read 13,031 then 8,935 on the hint-cache test's easy field. Both differences are
  exactly 4,096: the losing parity reads its cancellation token every 4,096 hypotheses, so whether
  the winner's claim catches it just before or just after a check boundary costs one whole quantum,
  which on an 8,381 total is 49% and no band under that is safe. The counter is now split by parity
  (`LastSeedHypothesesByParity`); the tests pin the winning half EXACTLY (it is the deterministic
  part, and the part a cache could change) and bound the abandoned half by the doubted-parity budget,
  which is what "nothing material left to add" means operationally. The 8,381 quoted above is 189
  hypotheses for the half that answered plus 8,192 (two quanta) for the loser, and the 12,477 was the
  same 189 plus three; the easy hint-cache field splits 743 plus 8,192. The winning half is the figure
  to compare across machines, and it says the relocated solve costs 48,000x fewer hypotheses than it
  did, not 1,094x: the total was always mostly the loser waiting to notice it had been cancelled.
- **The frozen-panel pins all hold** -- 24 of 24 seed from the header hint and agree with the frozen
  solution, and the unrelated-field, triple-overlap and anchor-pool tests are unchanged -- so a
  near-perfect hint loses nothing: the seed relocates by ~0 and hands the race the scale and parity it
  would otherwise have raced for.

Not done, deliberately: the pair-lock still runs after the quad seed rather than being replaced by the
quad affine (that affine is fitted on quad CENTRES from a handful of pairs, where the pair-lock's
transform is verified star by star over the whole field and everything downstream is built on it), and
`QuadScaleRecovery` still runs first although the seed's ratio supersedes it whenever the seed locks.
Both are removals to measure separately, not to assume.

### D. Cap the star list; bin ONLY where sampling allows it

Two halves with very different risk, and they must not be conflated.

**Cap the star list -- SHIPPED 2026-09-01.** `MaxStarsCarriedIntoMatching = 500`, applied in
`SolveFromOriginAsync` once detection and the binned-centroid rescale are done. The number is not new:
the detection call has passed `maxStars: 500` all along, and `FindStarsAsync` documents that parameter
as "**Caps nothing**" -- its only effect is to supply the default for `minStars` -- so a dense frame
has been handing the solver everything it found. 8,103 stars on the NGC 3576 frame, where ASTAP solves
the same field from 527.

The faint tail is not what a fit is anchored on, but it is not inert either: it is the verification
census every hypothesis is scored against, the population the proximity loop re-matches each
iteration, and the density `PairRansacLock` derives its Poisson chance rate from.

**That last one is the risk, and it is the one worth stating precisely: truncating the list LOWERS the
accept threshold**, because the bar is `max(max(10, 5 x chance), 0.15 x census)`. A looser bar on
dense fields is exactly where the dense-field false-lock failure mode lives, so this needed measuring
rather than asserting. Capped against uncapped over the same 96 frozen Vela frames (1,394-1,755
detections each, so the cap discards about two thirds of every list):

| | uncapped | capped at 500 |
|---|---|---|
| frames that seed | 96 / 96 | **96 / 96**, none lost |
| hits kept, vs the uncapped seed | -- | **100%** at min, median AND max |
| false locks over 272 disjoint pairs | 0 | **0** |

**Not one hit is lost anywhere**, and for a reason rather than by luck: the anchors are the brightest
CATALOG stars, so the detections a true hypothesis lands on are the bright ones the cap keeps.

**What it is worth in wall clock** (Release AOT `tianwen solve`, whole process including catalog init,
median of 5 interleaved runs on a quiet box, 2026-09-01). Measure this in RELEASE: the same A/B in
Debug reads 2.3x on the dense frame, about twice the truth.

| frame | uncapped | capped | |
|---|---|---|---|
| NGC 3576, 8,103 detections, hint good | 839 ms | **711 ms** | 1.18x |
| Vela panel 10 crop, hint 93 arcmin off | 6,931 ms | **3,170 ms** | **2.19x, -3.8 s** |

**The cap pays in proportion to HYPOTHESES TRIED, not to detections discarded** -- which is why the
frame with 8,103 of them barely notices while the 1,569-star crop saves 3.8 seconds. A frame that
seeds immediately never reaches the population the cap thins; a frame that has to relocate scores
every one of its candidates against it. Read the dense-frame row as the cost ceiling of the cap, and
the crop row as its purpose.

**What the frozen set does NOT cover, stated so nobody reads it as more than it is.** At Vela
densities the accept bar is the `0.15 x census` floor (24, from 160 anchors) and not the chance term,
so the cap cannot move it there. The bar only falls on a frame dense enough for `5 x chance` to exceed
that floor -- 8,103 detections against these panels' ~1,500 -- and in that regime the spurious hits
thin out with the population they are drawn from. The guard is
`GivenDenseFieldAndWrongSearchOriginWhenCatalogPlateSolvingThenItFailsInsteadOfReturningGarbage`,
which refuses at 22 hits against a threshold of 24 on 3,250 detections: a two-hit margin, so it is the
test that goes red first if this ever loosens the gate.

`VelaMosaicFieldTests` now seeds through the cap, since an uncapped seed there would guard a path
production no longer takes. `UnrelatedDenseFieldsMustNotLock` deliberately stays UNCAPPED: more
detections is more freedom to pile up a spurious consensus, so the uncapped list is the harder
question and the one that test exists to ask.

**Bin before detection: gate it on MEASURED SAMPLING, and never on frame size.** ASTAP's
`report_binning` gates on image HEIGHT (> 2500 px -> bin 2), which is a proxy for "big sensor,
therefore probably oversampled" -- and a proxy is the wrong shape of rule for a library that solves
whatever optics and seeing its user has. The right gate is the physical one: bin only while the binned
FWHM stays comfortably above Nyquist, roughly **FWHM >= 4 px before binning**. Detection already
measures FWHM/HFD, so the input is in hand.

The frame that made this concrete is one instance of the rule rather than the rule itself: on frame
0018 the median star **FWHM is 2.15 px** (10.16" at 4.7172"/px; HFD 2.65 px, from
`solve --export-stars`), already AT critical sampling, so binning 2x lands at 1.08 px -- below
Nyquist. The cost there is not a softer centroid but aliasing, and a 1 px FWHM star stops being
reliably separable from a hot pixel; the unbinned SIP rms of 0.11 px (0.52") is what downstream
consumers rely on. A 0.5"/px setup in 3" seeing (FWHM ~6 px) bins to 3 px for free. Same rule, opposite
answer -- which is the point.

**A gate on the declared plate scale is the same mistake in a better disguise, and we already shipped
one -- FIXED 2026-09-01.** `SolveFromOriginAsync` downsampled to ~1.5"/px whenever `dim.PixelScale`
was finer, on the stated grounds that 1.5"/px is "still well above seeing". That is a claim about a
quantity the gate never looked at. Binned `FWHM_px = FWHM_arcsec / 1.5`, so the target lands **under
two pixels per FWHM for any seeing better than 3"** -- most usable nights, not a corner case. Two rigs
at one scale on nights an arcsecond apart want opposite answers, and scale cannot tell them apart.

The fix keeps the scale as a **proposal** and makes the measurement the **verdict**, in the one
direction that is safe: `MinSampledFwhmPx = 2.0` un-does a bin, and never imposes one. Detection runs
on the binned raster, the median `StarFWHM` is compared against the floor, and a frame that came back
aliased is re-detected at full resolution. Worst case is one wasted pass on the *cheap* image, in
exactly the case whose alternative is a fit built on aliased centroids; a frame that measures nothing
leaves the proposal standing. `LastDetectionBinning` reports `(Proposed, Used)` because `Used == 1`
alone cannot separate "never a candidate" from "vetoed".

**What the committed fixtures could and could not answer** (`SolverBinningSamplingProbe`, gated on
`TIANWEN_BINNING_PROBE`):

| frame | "/px | gate | stars @1 | FWHM @1 | stars @2 | FWHM @2 |
|---|---|---|---|---|---|---|
| NGC 3576 (0058) | 2.872 | 1 | 8103 | 2.15 | 3123 | 1.85 |
| Vela panel 8_1 crop | 5.966 | 1 | 4003 | 1.75 | 2240 | 1.31 |
| Vela panel 10 crop | 5.966 | 1 | 1569 | 1.94 | 749 | 1.37 |
| 0002 | 5.966 | 1 | 1932 | 2.00 | 1106 | 1.80 |
| PlateSolveTestFile | 4.250 | 1 | 11 | 3.20 | 7 | 1.72 |

Three things fall out, and the third is a limit on the change rather than support for it:

- **Every committed fixture is 2.87-5.97"/px, so the gate proposes 1 on all of them** and always did.
  The shipped behaviour is unchanged on every frame in the repo, which is what makes this safe to land
  -- and it also means **the class of frame the gate exists for is not represented here at all**.
- **Binning's measurable cost is the star COUNT, not the width**: roughly half the detections go
  (8103 -> 3123, 4003 -> 2240), and `PlateSolveTestFile` falls 11 -> 7 -> **3** at bin 3, under
  `MinStarsForMatch = 6`. A bin can turn a solvable frame into a failure outright.
- **Measured FWHM floors near 1.2 px**, so a binned width cannot be multiplied back to recover the
  unbinned one (2.15 px at bin 1 reads 1.85 px at bin 2, not 1.08). Only the comparison against the
  floor is sound, which is why the fallback re-measures at full resolution instead of solving for a
  better factor.

**The one open risk, stated rather than hidden.** The gate was tuned for a 0.97"/px 9576x6388 polar
preview whose 5.5 s rung-1 budget depends on the 4x speedup. If that frame's binned stars land under
the floor -- which they do for seeing better than ~3" -- it now re-detects unbinned and blows that
budget. No committed fixture is oversampled and there is no such frame on the dev box, so this is
reasoned, not measured. It is also the case where the old path was returning aliased centroids to a
routine whose whole output is a small angular difference between two solves, so the trade is the right
way round; the follow-up is to buy the budget back with a **central CROP at full resolution** (same
pixel count as bin 2, same cost, sampling intact) rather than by binning. Wanted:
[`docs/todo/hardware-validation.md`](../todo/hardware-validation.md) -- an oversampled real frame
(<1.5"/px) with a recorded FWHM, which is the missing evidence for both halves.

### E. Positional search around the hint -- **SHIPPED, and REPLACED 2026-12-31**

**Replaced by the search of ["G."](#g-where-a-frame-lies-asked-of-its-stars-alone-2026-12-31)**, which looks over the whole sky where this one reached a frame's
width. That a caller's radius is a boundary stayed; the rest of this section and the next two are its history.

A hint wrong by a large fraction of a frame width is unsolvable today however generous the catalog
query, because the seed's anchor pool is the brightest catalog stars that project INSIDE THE FRAME
from the origin: the pool's footprint IS the origin's frame. `searchRadius` widens the QUERY, which
is why sweeping it to 12 deg (75,062 stars) changes nothing. So the fix is a search over POSITIONS.

`SolveImageAsync` now delegates to `SolveFromOriginAsync(..., allowPositionalSearch)`. When a solve
fails, `TryFindOriginByPositionalSearch` walks candidate centres outward from the hint until one
seeds, and the solve re-enters ONCE with that origin -- re-entering rather than resuming mid-solve
because everything downstream of the query is a function of the origin, and `FindStarsAsync` is
cached on the `Image`, so the retry pays the query, the quad recovery and the race but not detection.

**The search returns an ORIGIN, not a solution**, and that is what licenses everything below. Whatever
it finds is re-seeded at full fidelity by the retry and still has to clear the acceptance gate, so a
coarse search can MISS a lock but cannot admit a wrong one.

**Geometry, not constants.** A frame reaches `0.5 * pixelScale * hypot(w, h)` from its own centre, so
the query covers `searchRadius + halfDiagonal` exactly. The `0.75 * max(fov)` the ordinary query uses
is the single-centre form of that same quantity (1.628 deg against a true 1.524 deg, ~7% slack).
Candidate spacing is `0.35 * min(fov)`: on a square grid the worst distance to a node is `step/sqrt(2)`,
so every point sits within ~25% of a frame width of some candidate, and the frozen mosaic brackets the
tolerance at 19.6% seeding / 71.4% not.

**Sizing the query is a CORRECTNESS requirement, not an optimisation**, and this is worth writing down
because the instinct is the opposite. Measured, the query is sub-linear in area and its cost per star
FALLS as the radius grows:

| radius | area | stars | ms | us/star | vs area-proportional |
|---|---|---|---|---|---|
| 1.63 deg | 8.3 | 2,436 | 5.2 | 2.14 | 1.00x |
| 3.69 deg | 42.8 | 9,605 | 13.7 | 1.43 | 0.51x |
| 12.0 deg | 452.4 | 75,062 | 66.0 | 0.88 | 0.23x |

13.7 ms against a 60-220 ms solve. Do not spend a day optimising it. (The general query path does
re-read each overlapping GSC region's whole entry list per 1x1 deg cell, where the polar path collects
unique regions and walks each once -- real, and paid for by locality, so not worth chasing either.)

**Getting the cost down took three measured rounds and the first estimate was 60x wrong**, which is
the part worth remembering:

| | failure path |
|---|---|
| before phase E | 4.0 s |
| naive search (full-fidelity seed per candidate) | **230 s** |
| + one anchor-pool policy, 250-star verification set | 15.9 s |
| + a 20,000-hypothesis budget per candidate | **5.8 s** |

Two facts behind that. `PairRansacLock` verifies every hypothesis against the WHOLE detected list
(1,569 stars on this frame) while capping ANCHORS at 48, so the verification set is what scales with
field density -- truncating it is the single biggest lever. And `MaxHypotheses` is **1,000,000**; the
"4096" in the diagnostics is a cancellation-check interval, not a budget, so a candidate centred on
empty sky was free to spend the real seed's entire allowance. A candidate centred on the truth locks
in the low hundreds (195 on the frame this exists for).

**An explicitly supplied `searchRadius` is a BOUNDARY, and bounding the candidates is not enough.**
`PlateSolverTests.GivenDenseFieldAndWrongSearchOriginWhenCatalogPlateSolvingThenItFailsInsteadOfReturningGarbage`
caught this: it hints 6 deg off with `searchRadius: 2.5` so that no correct correspondence is in
scope, and the search found the true field anyway. A frame centred at the edge of the search area
still reaches half a diagonal beyond it, and the disc anchor pool reaches further again -- so the
ANSWER is checked too, and a relocated solution outside the caller's radius is discarded. A caller who
passes a radius is saying "the truth is within this of my hint"; a field outside it, however real, is
not an answer to their question. (The ring loop also had to clamp: `ceil(radius/step)` puts the
outermost ring past the radius.)

### Gating the search on the seed's signal: TRIED, and the premise is wrong

The obvious way to remove the remaining +1.8 s was to gate the search on the direct seed's own
signal -- "a misplaced hint scores above chance, a frame with nothing in it scores AT chance, so
read `SeedCost.BestHits`/`ExpectedChanceHits`". It was built (threaded up through `SolveAttempt` to
the gate) and then **reverted, because measurement refuted every leg of it.** Three findings, and
the third one is the one that settles it.

**1. The populations do not separate, under any normalisation.** Three frames, the seed's best
consensus at the hint, against both the chance rate and against `PairRansacLock`'s own accept bar
(which is `max(max(10, 5 x chance), 0.15 x census)`):

| frame | detected | best hits | chance | bar | vs chance | vs bar |
|---|---|---|---|---|---|---|
| P10 crop -- hint 71% of a frame off, RELOCATABLE | 1,569 | 32 | 7.5 | 37.3 | 4.3x | **0.86** |
| dense field solved 6 deg off -- real sky, elsewhere | 3,250 | 22 | 2.9 | 24.0 | 7.6x | **0.92** |
| random 48-star field -- NO sky in it at all | 48 | 8 | 0.0 | 10.0 | 8.0x | **0.80** |

By chance ratio the frame with no sky in it scores the **highest** of the three: the model assumes an
independent field, so a real one clusters above it, and a sparse one drives chance to ~0 where 8 hits
is an enormous multiple of nothing. Against the bar -- the composite that stays meaningful in both
regimes, which is why the lock uses it -- the no-sky frame lands at 0.80 against the 0.86 of the case
that must never be refused. There is no threshold in that gap worth a shipped capability.

**2. The middle row is not noise, it is the shape of the problem.** A real star field scores high
whether or not it is *this frame's* field, because the seed measures "do these detections correlate
with a star field" and not "is that field mine". So a gate tight enough to refuse the 6-deg-off case
would refuse relocation too. That case is also the one where the search is *right* to run: there is a
field, it simply is not within the radius the caller allowed, and the radius check is what refuses it.

**3. The case it was written for never reaches the gate.** A cloudy frame mid-session has a GOOD
hint, so it does not fail the way the premise assumed. Measured on `FakeCameraDriver`'s cloud model at
the correct pointing: 0%, 70%, 85%, 93% and 97% coverage all **solve**, in 168-334 ms, still finding
90-130 stars through the worst of them. A frame with too few stars to seed exits before the race on
`detectedStars < MinStarsForMatch`, which is also before the search. The +1.8 s is paid only by a
solve that genuinely fails with a real field on the sensor -- which is the case that deserves it.

So **the regression is narrower than it looked, and the seed cannot be the discriminant.** What
remains available, in order of how much it would buy:

- **Bound the cost rather than predicting the outcome.** The failure path spends 4.0 s in proximity
  refinement before the acceptance gate refuses it, which is 2.2x what the search costs on top.
- **Let the caller state its pointing uncertainty.** An explicit `searchRadius` already clamps the
  candidate walk, and today exactly one production caller passes one at all (`Session.Focus.cs:882`,
  at 10 deg); polar alignment, `MasterPostProcessor` and the viewer pass none, so every session solve
  searches the full frame width. A session that has just slewed knows better than that.

**One thing the attempt did find, worth keeping:** on the random 48-star field the positional search
**seeded** -- it returned an origin for a frame with no sky in it, and only the acceptance gate on the
retry refused the result. That is the "returns an ORIGIN, not a solution" design being load-bearing
rather than decorative, and it is an argument against ever letting a search result skip the gate.

### Where a doomed solve actually spends its time -- it is the SEED, not the refinement

Measured 2026-09-01 off the solver's own stage logs (Debug build, so read the SHARES, not the
absolute times):

| stage | P10 crop, doomed pass at the header hint | dense field, hint 6 deg off |
|---|---|---|
| catalog query + detect + quad recovery | 195 ms | 377 ms |
| **seed + refine** (the one stage log) | **20,483 ms (98%)** | **8,669 ms (91%)** |
| positional search | 54 ms (0.3%) | 423 ms (4.5%) |
| relocated retry, whole solve | ~60 ms | n/a |

**Two attributions in this plan were wrong, and both pointed at the wrong lever.**

**The refinement loop does not run to exhaustion.** Both doomed frames exit it after **3** iterations
on each parity (P10: std 534 matches / 3 iters, mirror 518 / 3; the dense one: 2,652 / 3). The
divergence and convergence breaks already work. What fills that stage is the pair-lock SEED: with no
lock to be had it runs all three anchor-pool policies on both parities to 100% pair coverage --
1.39M-1.62M hypotheses per pool-parity, ~9.2M in total on P10. Nothing cancels, because the parity
race only cancels the loser when the winner seeds clear of chance, and on a doomed frame neither does.

**The positional search is not the +1.8 s regression it was recorded as**, at 54 ms on P10 (it seeded
at candidate 2) and 423 ms walking all 34 candidates on the dense one. Whatever produced the 4.0 s ->
5.8 s delta above does not reproduce here; the search is 0.3-4.5% of a failure path that is ~95% seed.
So the thing task #25 was written to remove was ~2% of the cost, and the thing to remove is the seed's
doomed scan.

**Which does NOT mean lowering `MaxHypotheses`.** The counter-evidence is already in this file: 400k
"stopped at 37-41% of pairs on real Vela frames and found no seed on fields that do have one". A hard
frame can need deep coverage, so the budget is load-bearing for exactly the frames it looks wasteful
on. The lever that survives is **phase A's unshipped half, the per-(OTA, camera) parity cache**: the
parity is a property of the optical train, not of the frame, so a rig that solved once has already
answered it -- and it is the doomed path that needs it, since a successful solve already cancels its
loser mid-seed. **Shipped, and it came in at 1.6x rather than the 2x this predicted** (the doubted
half is capped, not skipped, and the retry after a relocation runs a race of its own): see the cache
subsection under phase A.

### F. A blind solve of last resort: nova.astrometry.net (2026-10-19)

**Issue:** #1684 (finding a planet at the planetary focal length, whose first step this is).

The owner's planetary rig, a 1780 mm Newtonian with a 2 um G3M678M, could not be solved by any local solver on 2026-10-07, and
that night it was solved on nova.astrometry.net by hand. Measured on two of its frames (2 s and 4 s, 3840x2160):

- **There are only 8 or 9 real stars in each.** The detector reported 246 and 404: hot pixels and noise. A 3x3 median and a
  4x4 bin (0.93"/px) with a minimum blob size finds the real ones.
- **The brightest are G 10.9 to 12.2**, the faintest about G 15. Tycho-2 holds 1 to 3 stars in a 15' x 8.5' field, so no
  shipped catalogue can solve it; Gaia to about G 15 can.
- **The field was 8.71 degrees from the mount's position on BOTH frames**, RA -30.8 minutes of time and Dec -4.08 degrees: a
  constant setup error (an RA error of half an hour of time is a clock, time zone or longitude off by about that), outside
  every solver's search radius. Saturn, which the mount believed centred, was 9 degrees away.
- **Ground truth from two independent methods agrees to the arcsecond**: a pair search against Gaia DR3 over a 16-degree box in
  3-degree tangent tiles (self-tested on frames made from Gaia at a known solution) and nova.astrometry.net, blind. Both
  frames: 0.2316"/px = **1780 mm** (the header said 2400), rotation 97.3 degrees, flipped, centres 0h12m49.8s -2d24'55" and
  0h22m18.4s -1d40'42" (J2000).

**`NovaAstrometryPlateSolver`** is the blind solve of last resort: tried after every local solver (priority 0.05), offered only
once the user has stored a key (`BlindSolveService.CredentialKey`, set through the node's socket-only
`PUT /api/v1/platesolve/blind/key` from the Equipment tab's profile panel). It uploads the frame binned by the MEDIAN of each
block to about 1000 px, never the frame: a hot pixel at full scale lifts a block's MEAN by thousands of counts, which reads as a
star, while a block's median drops it. Not public, a linear fit, scale bounds half to twice the nominal where the frame has one,
no position unless the caller gives one. On frame 1 it solves blind in 23 s to the ground truth. **A shipped or downloaded
Gaia band is the offline answer and a later option** (the owner, 2026-10-19: #1685); the pair search above is its prototype.

### G. Where a frame lies, asked of its stars alone (2026-12-31)

**Issues:** #2637 and #2268 (done here), #1528 (its first two parts; the third is how ASTAP reads a float master whose peak is just over 1).

The owner, 2026-12-31: "we shouldnt have a single frame in the dataset of proper exposed cloudless lights that should fail our build in solver". What another program solves does not count.

**What failed** (`ArchiveSolveSurvey` over the archive's open nights, our solver alone, with the program of 30 December): of up to four lights of each of 97 folders 340 of 388 had a place, of every
tenth light 887 of 936. All the others lay in these nights:

| night | camera and scale | what its lights state | had a place |
|---|---|---|---|
| Eta Carinae, 2023-02-24 | Uranus-C, 2.24"/px | no place, or one that is 5.8 degrees off | 0 of 16 |
| Orion, 2021-11-28 | ASI294MC and ASI294MM, 3.58"/px | no focal length; the colour camera's no place either | 0 of 10 |
| Orion, 2022-12-03 | QHY178M, 3.58"/px | neither | 0 of 3 |
| Orion, 2022-12-03 | ASI533MC, 2.90"/px | a place 4.5 degrees off, and 250 mm where it is 267 | 0 of 2 |
| Rosette, 2021-12-31 and 2022-01-09 | ASI183MM, ASI294MC and ASI294MM, 3.58"/px | no focal length; two of the cameras' no place either | 0 of 5 |
| Carina, 2025-03-19 | ASI585MC and a 24 mm lens, 23.92"/px | one place for the whole night, from which two of its series lie 7 and 10 degrees off | 10 of 21 |
| Orion in H-alpha, 2020-12-07 | FLI at 2,262 mm, 1.09"/px | both, and rightly | 0 of 2 |
| Triangulum Galaxy, 2021-12-29 (first run only) | STL-6303 at 2,541 mm, 0.73"/px | both, and rightly; the catalogue has nine or ten stars in the field | 0 of 16 |

**What asks now** (`StarPatternFinder`, whose remarks say how it works). Four stars are a pattern: the two farthest apart are its ruler, the other two give four numbers that no shift, turn or scale
alters. The patterns of the frame's 60 brightest stars go into a table; the sky is walked patch by patch, and the patterns of each patch's brightest stars are looked up in it, as they are and
mirrored. A hit lays the frame on the sky, and the other stars of that place say whether it is right: the logarithm of how unlikely so many are by chance has to beat that of the places asked about
by 9. It is asked near the hint first, for the fewer places are asked about the fewer stars settle it, then over the whole sky; at the stated scale first, then at any.

**It answers how a frame lies, never a solution.** Place, scale, turn and mirroring together are where the fit starts, one attempt in one parity with nothing left to seek, and the acceptance
gate decides as for any other solve. So a wrong answer costs a failed solve. It is asked where the header states no place, no scale, or a place with hardly a star of the catalogue, and where the
place that it does state leads nowhere.

| drawn frames of the real sky (one star in twelve missing, 0.4 mag and 0.3 px of noise, one in eight false), nothing stated | found | a search |
|---|---|---|
| 1.0 degree wide | 20 of 20 | 0.8 s |
| 1.6 degrees | 20 of 20 | 0.35 s |
| 2.6 degrees | 20 of 20 | 0.2 s |
| 5, 8, 12, 18, 26, 45 degrees | 20 of 20 each | 0.04 to 0.1 s |
| 0.7 degrees | 9 of 20: the others hold too few stars of the catalogue | 1.4 s |
| 0.7 degrees, place and scale stated | 77 of 120: of those with nine or more stars of the catalogue 72 of 72, of those with fewer 5 of 48 | 0.07 s |

None of them was given a wrong place, and of 16 pictures that show no sky (stars strewn at random and in clumps) none was given any. To give up takes 0.1 to 0.3 s and about half a second of processor
time near a place, and 1.3 to 4 s and 8 to 14 s of processor time over the whole sky (four processors, three kinds of camera, 8 to 300 stars).

**Twenty photos of these nights**, by our solver alone. Told nothing at all, neither a place nor a scale, all twenty are solved, in 0.1 to 1.4 s with the finding of their stars, the Triangulum Galaxy's two
by nine stars of the catalogue. With a place that is seven tenths of a frame or 40 degrees off, or a scale that is a fifth too large or too small, it is 80 of 80, to within three pixels of the same
place. And 20 of 20 are answered with nothing where the caller says that the frame lies within three degrees of a place that it does not.

**A second look for stars.** The two H-alpha photos of Orion were no question of where: beside so bright a nebula the first pass, which starts at 30 times the noise, found 33 and 37 stars, most of them
the nebula's own texture. The deeper pass finds 148 and 158, of which 38 and 34 are the catalogue's. The solver had forbidden itself that pass since a pass over a polar alignment's 61 megapixels took one to two
seconds of the 5.5 that a step has; it takes 22 ms now (`FirstPassDetectionLevelTests.TheSolverLooksDeeperWhereTheFirstPassFindsTooFewStars`).

**A third, with the star remover's eyes** (`NebulaInShortLightSolveTests`). The solver's own finder holds a star against the noise of the whole frame, which a glow makes larger. `FrameStarFinder`, made
for the star remover and the star overlay, holds it against the sky beside it, and finds 59 of the 60 stars of the catalogue in each of the two photos. Cut to an eighth and a sixteenth of their light,
as a shorter exposure has it, they show the solver's own finder 7 to 12 stars, which say nothing, and this one still enough for a place and a scale out of nothing. It is asked last, for it takes three
times as long and finds nothing on a drawn frame without noise:

- Only those of its marks count that stand out from a ring drawn closely round them (`FindStandingOut`). Its sky is of blocks eight stars wide and does not follow the top of a glow, where each ripple of
  the noise then counts as a star: a glow drawn without a single star gave up to 2,137. Of the marks on the two photos at an eighth of their light a third stand out (122 of 366, 111 of 294), with 30
  of 32 and 28 of 30 stars of the catalogue among them.
- It looks at the picture as the solve reads it, so at a binned one where the solve bins.
- It is not asked where the solver's own finder sees fewer stars than a solve needs. Such a photo is under-exposed, and the ramp of a polar alignment is to go on to its next exposure.

**A wrong place where the sky is full of stars.** The race tries every pair of stars about the place that it is told: in the Carina Nebula, from three degrees off, nine million of them in 12 to 24 s,
for a photo whose stars alone say in a tenth of a second where it lies. So the race has a short first go now (`QuickRaceHypothesisBudget`), then the stars are asked, and only where they say nothing
does it run to its end: 0.3 s (`AWrongPlaceAmongManyStarsIsGivenUpSoon`). Of 900 drawn frames, 0.4 to 1 degree wide and told a place up to a whole frame off, none had its place by that end alone;
`ArchiveSolveSurvey` says of each light whether it did.

**A radius says how far off the answer may lie**, and not how much of the sky there is to read. Read as the circle itself, a narrow one hid the frame's own stars and a wide one brought tens of thousands
that the race never looks at. The catalogue is read as far as a frame at the radius's edge reaches, and never farther than one and a half times the frame's longer side
(`ANarrowRadiusHidesNoStarOfThePhotoAndAWideOneBringsNoMoreThanTheSolveReads`).

**A polar alignment gives one**, 15 degrees about the mount's word for each exposure under a second, and about the last solved place for the frames of its live loop: `docs/plans/polar-alignment.md`, "What a solve that finds
nothing costs".

**What is not asked any more.** The scale ladder and the positional search of "E.", with `LastScaleLadder` and the two flags that kept them apart. And nothing refuses a photo for want of a place:
a stack's master, a mosaic's panels (which were laid flat), the bake's masters, a comet's reference.

**What stays as it was.** The quad seed, the scale recovery and the race run first where the header states a place and a scale, so a photo that locks in the race's first go is solved as before. A caller's radius
is a limit: nothing outside it is looked for or answered, by the quad seed and the race neither, whose answer farther from the hint than the radius is dropped. Of a circle of the sky only the patches
about it are kept, never all round its declinations (a narrow field rented 600 to 800 MB for that), the whole sky is cut no smaller than 0.2 degrees, and a part of it no smaller than what 2.5 million
patches hold. A solve by the stars alone neither reads nor teaches what a light path remembers (#2279).

**Found on the way:** the directions of two stars a tenth of a degree apart are as long as each other to seven digits only, which tilted the ruler between them by up to 4 arc seconds. The frame was laid
up to eleven pixels beside its stars at 0.6 arc seconds a pixel (`TenStarsAreEnoughWhereTheFrameSaysWhereItPoints`).

**Open.** Whether the race's long go is still needed is the census's to say. The new search could then go first for every photo and leave one path in place of the quad seed, the recovery and the race;
that has to be measured over the archive too. #2269 is about speed only now. A frame with fewer than nine stars of the catalogue in it has hardly a chance, and away from the Milky Way a field of
half a degree has no more: it needs a deeper catalogue than Tycho-2 (#1685).

### The installed rung of the Gaia ladder: ASTAP's star database, read in place (2026-11-19, #1685)

The owner's wish for the Gaia stars of a field is a ladder of sources, the one already on the machine first: an
installed ASTAP keeps a Gaia DR3 extract beside `astap_cli` (`d50_*.1476`, 951 MB), so nothing has to be downloaded.
`AstapStarDatabase` (`TianWen.Lib.Astrometry.Catalogs`) reads it: `FindInstalled()` looks in the folder
`TIANWEN_ASTAP_FOLDER` names, then the installer's folder on Windows and `/opt/astap` on Linux; `ReadConeAsync` gives
the stars of a cone and `ReadFrameAsync` those of a plate-solved frame with their pixel positions. `tianwen solve
<fits> --export-gaia <csv>` writes them (x, y, ra_deg, dec_deg, mag).

- **Written from the format's description, not from ASTAP's source,** which is GPL: a 110-byte text header whose last
  byte is the record size, then 5-byte records; FF FF FF opens a section header that carries the declination's high
  byte and the magnitude, and every star after it inherits both. The ring and cell geometry is read off the files
  the first time a ring is needed, so no layout is assumed. Only 5-byte records are read; the 6-byte kind (with a
  colour) was not at hand to check and is refused.
- **Measured against the sky** (Gaia DR3 from VizieR, 29.5 square degrees of Carina): positions to a median 0.19
  arcsec, the magnitude is Gaia's BP to within 0.04, and 98.7 to 99.8 % of Gaia's stars from BP 8 to 14 are there.
  On the held-out Tarantula master the exported positions sit on the master's stars to a median 0.1 to 0.2 px. An
  earlier note that the reader found only 23 to 40 % of the stars at BP 13 to 15 does not reproduce; the decode and
  the file walk are both right.
- **Its limit is the density cap.** The database is cut brightest-first at 5,000 stars a square degree, cell by
  cell: in Carina that is BP 15 (90 % of the stars at 14 to 15, 21 % at 15 to 16, none past 17), and the Tarantula
  master's field holds 45,844 stars in 9.1 square degrees, at the cap. `AstapStarField.DensityLimited` says when a
  field ran into it, which is the ladder's signal to go to the next rung. Positions are at the database's epoch
  (2025), not J2000.
- **Not built yet:** the next rung (VizieR over TAP, cached, complete to about magnitude 21; the research scripts
  `training/denoise/gaia_vizier.py` do it in Python), the ladder that chooses between the rungs, and the solver's
  own use of these stars for a deep field offline.

## Correctness gates

Speed that costs accuracy is a regression, so every phase is measured against the same oracles.

1. **`VelaMosaicFieldTests`** -- 24 real pointings / 96 frames / 78k catalog stars with
   gate-verified WCS as ground truth, including 106 overlapping and 272 disjoint panel pairs. The
   disjoint pairs are the negative case: none may start locking.
2. **This comet field** -- 10 of 10 frames, plate scale within 4.7160-4.7180 (ASTAP: 4.7172 +/-
   0.0013), SIP rms 0.11 px at order 3, and the 135-frame master solving blind at 457/1680.
3. **The acceptance gate stays exactly as strict.** It behaved correctly throughout: it refused a
   27.75 px fit rather than emit a wrong WCS. Nothing here may loosen `GateTolerancePx` or the
   chance threshold to make a number look better.

**`PlateSolveBenchmarks` SHIPPED** (2026-08-31), so these figures are no longer hand-timed. Frame:
NGC 3576, SVBONY SV605CC / IMX533 3008x3008, SH61 EDPH 270 mm f/4.5, 60 s, N.I.N.A. -- already
committed for `FindStarsBenchmarks`. Solved as a raw GRBG mosaic, which is the shipped path
(`FindStarsAsync` debayers to mono internally); `SensorType.RGGB` means only "this is a CFA mosaic",
the pattern riding in the Bayer offsets.

Warm-catalog baseline, Release, medians (see below on why the median):

| | median |
|---|---|
| full hinted solve | **331 ms** |
| detect stars (incl. mono debayer) | 36-48 ms |
| catalog region query | 7.1 ms |

Plus, from `RealFrameSolveTests`, the two things BDN cannot report: **catalog cold start ~530-690 ms**
(51% of the budget, all of phase B -- once per process and cached after, so a second BDN iteration of
it is a warm start) and the scale the stars recover, **2.8669"/px against the 2.8724"/px `FOCALLEN`
implies**. That 0.19% gap is this plan's own point about the header scale being a hint: 270 mm was
typed in, the optics are ~269.5 mm, and the solver found it without being told.

**Two traps this harness hit, both worth knowing before writing another one.**

`Image` caches its `StarList` in a single slot keyed on the detection parameters, so the first version
measured a cache-key comparison: **50.87 ns to find 1,377 stars in a 9 MP frame**, and the "full
solve" silently stopped including detection from its second iteration. `[IterationSetup]` invalidating
the cache fixes it and is also the honest model, since a session solves a different frame every time.
A benchmark that measures nothing is worse than no benchmark, because someone will optimise against
it.

And **read the median, on a quiet box.** One invocation per iteration (forced by `[IterationSetup]`)
on work this long is high-variance: medians repeated to within ~3% across runs while the means moved
12%, and the detect benchmark under `ShortRunJob` reported an Error larger than its own mean. Hence
`RunStrategy.Monitoring` with 12 iterations. The resolution is right for what the phases target
(2-4x), not for calling a 10% delta.

## Explicitly not in scope

Matching 162 ms exactly. ASTAP is a mature dedicated solver with its own on-disk catalog format;
the goal is to stop being 7x slower, not to win. Phases A and B alone reach roughly 460 ms with no
algorithmic risk, which is already the difference between "noticeable" and "unnoticed" in a session
that solves once per target.

## The frozen Vela star lists, and why they are lists rather than frames

`TianWen.Lib.Tests/Data/vela-mosaic-starlists.json.gz` (2.1 MiB) holds STAR LISTS -- not FITS -- from
24 real Vela mosaic pointings / 96 frames / 78k catalog stars: per-frame detected centroids + the
gate-verified WCS (incl. SIP) as an oracle, plus one mosaic-wide catalog so a catalog index is the same
physical star in every panel. `VelaMosaicFieldTests` drives `CatalogPlateSolver.TrySeedPairLock` and
`PairRansacLock` over them; `VelaMosaicStarListExport` (env-gated, needs the user's archive)
regenerates the file.

**The suite costs 24 s, and exactly ONE test still searches a wide scale window.** It cost 115 s until
`SeedsFromHeaderHintAndAgreesWithTheFrozenSolution` and `BothAnchorPoolPoliciesAreNecessary` were
re-pointed at the SHIPPED two-tier seed -- quad recovery, then `RecoveredScaleTolerance` about the
recovered scale, falling back to `MinPairLockScaleTolerance` about the header's when it declines --
which is 6.7x and 5.2x faster AND more faithful, since the +/-3% they used was a window of the tests'
own invention that production never ran. It also turns these 96 frames into a LOCK-level guard on C'
(94 of them take the quad tier). That the recovery keeps FIRING is guarded next door by
`QuadScaleRecoveryTests`' recovered-panel count -- without it, a recovery that started declining
everywhere would quietly fall back to +/-5% here and still pass.

`UnrelatedDenseFieldsMustNotLock` keeps +/-3% deliberately, and is the one that must: a false lock is
what the pair matcher exists to refuse, and a WIDE scale search is the adversarial condition for it,
handing the matcher the most freedom to find a spurious consensus. Narrowing it to the shipped
+/-0.25% takes it from 45 s to 3 s and makes the pass mean strictly less. Its time came back instead
from the two things that were never the assertion: each panel's field was being re-projected out of
78k catalog stars once per PARTNER rather than once, and the pairs are independent pure computations
over frozen data, so they run under a bounded `Parallel.For` with the assertions replayed serially
afterwards -- which also reports EVERY false lock rather than whichever one a worker threw from first.
5.1x, same claim.

Star lists because the dense-field failure was purely geometric -- reproducing it needs the positions
and the DENSITY, not the pixels, and 96 frames of FITS is ~9 GB against 2 MiB of lists.

**Three of the four bugs this data set found would have passed a synthetic suite**, because a
synthetic field is built from a transform the test already knows: the origin-convention bias below,
the SIP fit's reference-pixel mismatch, and the seed's anchor pool being diluted by undetectable
off-frame stars. What it covers that synthetic fields cannot: ~4,000 catalog stars per 5-degree frame,
a bright end scrambled by saturation, mount hints wrong by up to 40 arcmin, a meridian flip
mid-mosaic, and 106 overlapping / 272 disjoint panel pairs (the disjoint ones being the
dense-unrelated-field negative case at real density; none of them lock).

### A solver-built WCS answers in DETECTED-CENTROID coordinates

**Never subtract 1 from `SkyToPixel`.** `AttachCDMatrix` derives the CD matrix from the affine that
maps projected pixels onto detected centroids, and re-derives CRVAL per iteration as the sky at the
frame-centre pixel in that same space, so the emitted WCS is self-consistent with the centroids and
needs no 1-based-to-0-based conversion.

Applying one (the plausible-looking `px.X - 1.0`) injects a constant (+0.91, +0.89) px bias --
measured over 1,209 mutual matches on Vela panel 3 and 1,225 on panel 11, where a shift sweep put the
mean residual at (-0.07, -0.10) px unshifted and growing monotonically with any shift. It had cost the
acceptance gate 1.27 px of its 3 px tolerance, and `ReProjectionError` the sharpness of the parity
comparison it exists to make.

### ...and the header is 1-based, so the FITS boundary converts (2026-09-05)

The rule above made the in-memory `WCS` 0-based and self-consistent, and left one consequence unpaid:
`WriteToHeader` wrote those 0-based numbers under a "1-based" comment, and `FromHeader` read whatever a
header held as if it were already in memory's frame. The FITS standard centres the first pixel at
(1, 1). So every file TianWen solved was one pixel off for astropy, PixInsight, Siril and ASTAP, and
every third-party WCS (a `.wcs` from ASTAP or astrometry.net, a N.I.N.A. sub solved elsewhere) was one
pixel off inside TianWen.

**How it surfaced.** The denoiser campaign's Gaia star mask (`training/denoise/gaia_starmask.py`)
projects Gaia DR3 through a TianWen-solved master with astropy and matches detected peaks at 2.5 px. A
peak is an integer pixel and a Gaia position is not, so a real match sits within 0.71 px of quantisation
plus the WCS residual. On eval4b's four fields the excess of real over chance matches sat instead at:

| ring | share of real matches |
|---|---|
| 0.00 to 0.50 px | 1.6 % |
| 0.50 to 1.00 px | 16.5 % |
| 1.00 to 2.00 px | 80.9 % |
| beyond 2.25 px | 0 |

The median offset vector was (+0.95, +0.91) px in (x, y): the same on all four sessions, for stars above
SNR 100, and in the left, right, top and bottom halves of each frame, so a constant and not a fit,
scale or distortion error. With one pixel put back, 96.7 percent of real matches fall inside 1.0 px and
99.6 inside 1.5. The 2.5 px tolerance had been covering the offset at 6.25 times the coincidence floor,
which on eta Car (1,275 catalogue stars per 224 px cell) meant 40 percent of any position "matching".

**The fix is at the boundary and nowhere else.** `WriteToHeader` adds one and stamps `PIXORIG = 1`;
`FromHeader` and `FromAstapIniFile` subtract one; the in-memory frame, the solver and every consumer are
untouched. A file TianWen wrote before the marker (`STACK_N`, or a `TianWen.` SWCREATE, and no
`PIXORIG`) is read verbatim, because its numbers already are the in-memory values. Two cases stay
undetectable and read one pixel off exactly as before, until re-solved: a legacy master whose WCS came
from the ASTAP or astrometry.net fallback (compliant numbers all along), and a foreign frame solved in
place with `solve --update-fits` under its author's SWCREATE. `IncrementalSolver.CanonicaliseToFrameCentre`
and the solver's nominal `(Width + 1) / 2` reference sit one pixel from the true 0-based centre; CRVAL
is re-derived at whatever pixel CRPIX names, so that is a one-pixel shift in what `CenterRA` /
`CenterDec` mean (about a plate scale of arcseconds), left alone deliberately rather than moving every
solve. Pinned by `WcsPixelOriginTests`; the Gaia tooling refuses a solved file without the marker.

### ...and the viewer kept ten private copies of the old conversion (2026-09-11)

The boundary fix changed what `SkyToPixel` and `PixelToSky` mean, and could not reach anything that had
compensated locally. Everything downstream of a WCS in the viewer had. `OverlayEngine` drew a catalogue
marker at `origin + (px.X - 1) * zoom`; the grid's labels and the selection ring did the same; the
annotation layer used `+ 0`; the hover readout asked `PixelToSky(x + 1, y + 1)`; the off-raster click
added one before asking; and in `TianWen.Lib`, SPCC's matcher, the plate-solve annotator and `solve`'s
star export all asked `PixelToSky(centroid + 1)`. The GPU grid in `image.frag` added one in three
places. All written between March and May 2026, all correct on the day, all a whole pixel wrong from
2026-09-05 -- and none visible to a test, because `Tycho2MatchStarsTests` placed its synthetic
detections at `px - 1` "since MatchStars adds +1", so the suite stayed green with the bias in.

**What a pixel coordinate is on screen.** The picture is a quad `Width * zoom` wide from the placement's
origin, so pixel `i` covers `[origin + i * zoom, origin + (i + 1) * zoom)`. A frame coordinate puts the
centre of pixel `i` at `i`. On screen that centre is `origin + (i + 0.5) * zoom`: half a cell in, never
a whole one out. Two paths had it right all along (`RenderStarOverlay`, `SkyBackdropView.CameraDirection`),
which is what made the bug measurable without an argument about conventions: a plate solve fits the WCS
so that `SkyToPixel(catalogue)` IS the detected centroid, so the star overlay's circle and the selection
ring for the same star have to be drawn at one point. At 8:1 they were 12 screen pixels apart -- 1.5
image pixels, the stale minus one plus the missing half. Dropping the minus one on its own would have
left the ring 1.5 px from the marker it sits on, which is why the ring shipped keeping it.

**The fix is one rule in one place, and one origin.** `WcsAnnotationLayer.ImageToScreen` (`+ 0.5`) and
`ScreenToImage` (`- 0.5`) are the only two conversions, `IsOnImage` and `PixelIndex` the only bounds and
rounding, and `wcsPixel` in `image.frag` the shader's statement of the same expression (re-baked). Every
consumer above routes through them and the private arithmetic is gone. The origin those functions read
is `ViewportLayout.ImageOrigin`, which `ImageRendererBase.CurrentViewportLayout` sets from the placement
the quad was drawn with. Three overlays and the readout used to re-derive it from `Zoom` and
`PanOffset`, which is the geometry of the centred UNCROPPED frame, so under an off-centre display crop
each sat the crop's own offset away from the picture (100 image pixels on the test's crop; centred crops,
which most auto-crops nearly are, hid it).

**Pinned against the picture, not against the rule.** `ViewerObjectSelectionTests`: the star circle at
the centre of its pixel on the quad the renderer was asked to draw (the one assertion against the
picture itself; drop the half pixel from the helper and exactly that, the unit rule and one marker pin
fail, 5 of 198), the ring, the catalogue marker and both readouts on the star, and the same under the
off-centre crop (put a private `- 1` back on the ring and exactly those two fail, 2 of 172).
`WcsAnnotationLayerTests` carries the unit rule; `Tycho2MatchStarsTests` now places its detections where
it projects them.

**SPCC, measured on a real master rather than argued.** The 10P/Tempel drizzle master (4114 x 2711,
4.718 arcsec/px, 1,746 detections), matcher with its `+ 1` and without, same file, same catalogue:

| | matched | probe median | effective radius |
|---|---|---|---|
| `PixelToSky(centroid + 1)` (before) | 558 | 4.912 arcsec | widened to 5.843 arcsec |
| `PixelToSky(centroid)` (after) | 576 | 0.198 arcsec | the caller's 5.000 arcsec |

The old query position sat a full plate scale from every star, so the probe pass measured that
displacement instead of the solve's residual and widened the tolerance to absorb it, spending most of
the 5 arcsec radius on a bias -- which is how a close pair could hand a detection the wrong star. The
matched set itself says which position is the star's: over the 576 matches the residual at the
centroid is 0.68 arcsec and at `centroid + 1` it is 7.04, on both runs. (The table's probe medians are
smaller than that because the matcher counted what lies between two stars in right ascension a fifteenth,
until 2026-12-31: `docs/architecture/stacking-render-pipeline.md`, "A star is matched with the catalogue by
its distance on the sky".)

### The header hint: `OBJCTRA`/`OBJCTDEC` first, and `RA`/`DEC` is NOT the frame centre

`RA`/`DEC` is the position the *mount reported*; `OBJCTRA`/`OBJCTDEC` is the target the framing put on
the sensor. They agree only on a synced mount, nothing in the header says whether it was, and only the
second one describes the frame.

Why it is load-bearing: the pair-lock anchor pool is the brightest catalog stars that *project inside
the frame from the hint*, so a hint off by most of a field fills the pool with stars the image does not
contain and the seed never reaches consensus. Measured on an SMC integration whose mount was unsynced
by 2.4 deg -- `RA`/`DEC` gave 11-13 hits of 160 against a threshold of 24 (chance 0.9) and fell through
to ASTAP, and widening the search radius to 8 deg did not help because coverage was never the problem;
`OBJCTRA`/`OBJCTDEC` locked at 104/160 and passed the acceptance gate 116/120. TianWen writes both
keywords from the same `ImageMeta.TargetRA/TargetDec`, so the order is invisible on our own files.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Plate Solving (from CLAUDE.md)

`IPlateSolverFactory` selects in priority order: `CatalogPlateSolver` (built-in, ~6 matched stars),
`AstapPlateSolver` (wraps `astap_cli`, ~44 stars), `AstrometryNetPlateSolver` (wraps `solve-field`,
slower fallback). Every measurement, the dataset rationale and the quad-seed/parity-cache design:
this document. Rules that bite:

- **A header hint comes from `OBJCTRA`/`OBJCTDEC` first, and `RA`/`DEC` is NOT the frame centre**
  (`RA`/`DEC` is what the mount reported). `WCS.FromHeader` and `Image.Fits.ParseTargetCoords` must
  read CRVAL -> OBJCTRA/OBJCTDEC -> RA/DEC in that order and must not diverge.
- **A remembered parity (`SolveHintCache`) is a hypothesis BUDGET, never a skip**, keyed on
  `(Telescope, Instrument, RowOrder, Bin)` -- the LIGHT PATH, since an OAG guide camera is the opposite
  parity to the main camera on the same rig.
- **A ctor with a non-generic `ILogger` parameter silently gets `null` from DI.** Take `ILogger<TSelf>`
  or register with a factory lambda: `docs/architecture/dependency-injection.md`.
- **An external tool never outlives the call that started it** (`BoundedProcess.WaitForExitOrKillAsync`, ONE rule
  for the plate solvers and the planetary corpus's 7-Zip: the probe and a path translation are bounded by `ProbeTimeout`,
  a solve by the caller's token, and either way the whole process tree is killed). `PlateSolverFactory` awaited EVERY solver's probe before solving, so an
  unbounded `wsl solve-field -h` against a wedged WSL blocked all plate solving, the built-in solver
  included, and every process that probed stranded its `wsl.exe` pair (2,444 of them on 2026-09-27; an
  orphan also holds its caller's output pipe). `tools/restart-wsl.ps1` clears a wedged service.
- **A solver is asked whether it is there only when its turn comes** (`PlateSolverFactory`, 2026-12-31), the best one first. The bounded probe still
  made the first solution of a program wait for the slowest answer. On the desktop, where astrometry.net is not installed at all, `wsl` answers so after 5 to 7 seconds
  where WSL is asleep and after 0.2 to 0.4 where it is awake: of the 8.5 seconds of a `tianwen solve` 7.0 went by before our own solver, which is always there, was given the picture.
- **The factory's question outlives a caller that stops waiting** (the one exception to the rule above). It was asked under the solve call's own token, and a polar
  alignment rung has 5.5 seconds where a hanging WSL is given up after `ProbeTimeout`: the rung cancelled the question, no answer was kept, and the next rung asked and
  waited again. Now the question runs to its own end, the next caller takes it up, and its process is killed if the program ends first (`ProcessExit`).
