# Comet Ephemeris & Small-Body Support

Add JPL comets as a **dynamic, ephemeris-computed catalog**, searchable (F3), plottable on the sky
map, scorable by the planner (with a brightness boost), and with realistic time-varying V-magnitude
curves, alongside the existing VSOP87 planets. Unlike a fixed star/DSO, a comet's RA/Dec **and**
brightness are functions of time, computed locally from cached orbital elements.

## Data model decision

- **Discovery source = JPL SBDB query API** (`ssd-api.jpl.nasa.gov/sbdb_query.api?sb-kind=c`), keyless
  HTTPS GET. SBDB is continuously updated from MPC observations, so **no separate MPC file** is needed.
  One bulk fetch (~4000 comets, designation + common name + M1/K1 + osculating elements) IS the
  "database". With the elements cached locally, **position and magnitude at any time are pure local
  computation**: the sky-map date slider, multi-night vmag curves, F3 search, and scoring all work
  offline with no per-object round-trip. (Per-object Horizons `OBSERVER` fetches are a deferred
  precision upgrade, see Phase 4.)
- **Identity = `Catalog.Comet`** (a dedicated catalog, not reused `Pl`) + `ObjectType.Comet`.
  `IsSolarSystemObject` now covers `Catalog.Comet` too, so the sky-map live-position path applies for
  free.
- **Packing = structured Base91 bit fields** (the same mechanism as `Tycho2`/`PSR`/`WDS`): 1-bit
  numbered/provisional discriminant + 3-bit kind + 11-bit fragment + either a 14-bit periodic number or
  (13-bit year + 10-bit half-month letters + 10-bit order) = ≤ 48 bits, Base91-encoded.
  A first cut used a readable plain-7-bit-ASCII index (`cC2024A1`), but the longest real designations
  (asteroid-style two-letter half-months of dual-designated active asteroids, e.g. `C/2001 OG108`,
  compact 10 chars) overflow the 9-char ASCII ceiling. The data settled it: **max compact length is
  exactly 10 chars and orders/years/numbers all sit in small ranges**, so structured bits reach
  **100% of the catalog** with no length ceiling. Trade vs. plain ASCII: the raw index is an opaque
  Base91 value, but `ToCanonical` still round-trips to `C/2024 A1` (what surfaces in search/display).

## Magnitude & position math

- **Position:** universal-variable (Stumpff-function) two-body Kepler propagation from the perihelion
  state, so one code path covers elliptic / parabolic / hyperbolic orbits (most observable comets sit at
  e ≈ 1). Earth from `VSOP87a`, light-time corrected, rotated to J2000 equatorial with the same matrix
  the planet path uses. Arcminute-class near the element epoch. **Does not** model non-gravitational
  (outgassing) forces or planetary perturbations.
- **Magnitude:** the IAU total-magnitude law `m = M1 + 5·log₁₀(Δ) + K1·log₁₀(r)`; exactly what
  Horizons' own T-mag column uses, so the curves are "realistic(ish)" by construction.
- **Validation:** pinned against JPL Horizons geocentric astrometric positions, 12P/Pons-Brooks
  (elliptic) and C/2023 A3 Tsuchinshan-ATLAS (near-parabolic) reproduce RA/Dec within 1 arcmin at their
  element epochs, and 12P's predicted T-mag matches Horizons' 15.037.

## Phasing

| Phase | Scope | Status |
|-------|-------|--------|
| **A: identity + math core** | `Catalog.Comet` + `ObjectType.Comet`; `CometDesignation` parse/pack/canonical (structured Base91 bit fields, prefix+pdes reconstruction, BC years, 2-letter half-months, 100% coverage); `IsSolarSystemObject`; `CometElements`; `CometEphemeris` (universal-variable Kepler + M1/K1 vmag). Horizons-pinned tests. | **DONE** (commit `beab45ed` + packing follow-up) |
| **B: data source + cache + registry** | `SbdbCometSource` (bulk fetch, `prefix`+`pdes` reconstruction, pure `Parse`, skip+count); `SbdbJsonContext` (source-gen, AOT); `CometRepository` cache `AppData/SmallBodies/comets.json` (weather-pattern TTL 7d + stale fallback, `FetchedUtc` envelope, `ITimeProvider`-driven); `CometDesignationJsonConverter`; `TryGetPosition`. DI in `AddAstrometry`. Live-validated: **4068/4068 comets mapped**. | **DONE (data layer)** |
| **C1: sky map** | Sky-map dynamic comet markers (ephemeris-computed from the cached `ICometRepository`, filtered to a zoom-aware magnitude limit `max(CometBaseMagnitudeLimit=12, EffectiveMagnitudeLimit)`) drawn as a cyan coma dot + ring + anti-solar tail + name/mag label (the comet twin of `DrawPlanetLabels`); `com[e]t` (E key) toggle (`ShowComets`); clickable label → info panel with LIVE position/mag/alt-az/rise-transit-set (re-resolved per frame like a planet, since a comet moves AND brightens) + a **vmag sparkline** (state-cached `GetCometMagnitudeCurveCached`, +/-45-day window, brighter-up, "now" marker); click-select hit-test pass in `SkyMapSearchActions.SelectObjectByClick`. `PlannerState.Comets` wired + background `EnsureLoadedAsync` in `InitializePlannerAsync`. `CometEphemeris.SampleMagnitudeCurve` (pure, tested). **Live-validated via the SDL inspector: 5D/Brorsen renders at the correct ecliptic position (mag 11.4), the info panel + sparkline populate, and `[K]` hides/shows.** | **DONE** |
| **C-MCP: agent lookup** | The `tianwen-mcp` `catalog.lookup` tool is comet-aware: a comet designation (numbered `10P`, `12P/Pons-Brooks`, provisional `C/2023 A3`) resolves to a LIVE two-body ephemeris (J2000 RA/Dec, predicted vmag, r/delta, perihelion date + brightening/fading trend) instead of `NOT FOUND`/a static row. Supplying `latitude`+`longitude` adds observability: a comet gets tonight's dark window + peak altitude and a weekly outlook with the recommended BEST night over ~6 months (brightest night clearing the horizon floor while dark -- the brightness-vs-altitude tradeoff), in the site's LOCAL timezone; a fixed object gets rise/transit/set. Backed by the pure, tested `CometObservability` (Lib) over `CometEphemeris` + `ObservationScheduler.CalculateNightWindow`; `AddExternal()` added to the MCP host for the comet cache's `IExternal`/`ITimeProvider`; MCP globalization enabled so IANA timezones resolve. Also fixed `Transform.TryGetSiteTimeZone` to not throw on an unresolvable tz (it now falls back cleanly). **Smoke-validated over stdio JSON-RPC** (12P from Sydney across its 2024 apparition; 10P/Tempel; M31 fixed-object). | **DONE** |
| **C2a: sky-map F3 search** | Comets are searchable in the sky-map F3 modal by designation AND common name, resolving + committing (slew + info panel + sparkline) through the comet repository -- WITHOUT touching the `CelestialObjectDB` immutability invariant. `SkyMapSearchActions.OpenSearch` merges comet keys into the search index + a `SkyMapSearchState.CometEntries` name->index map; `FilterResults` resolves a comet-only string via that map (a real catalog object still wins a name tie); `CommitResult` has a comet branch (live `TryGetPosition` -> `CometInfoPanel`). **Inspector-validated: searching "Pons-Brooks" commits to 12P (Scorpius) with the comet info panel + vmag sparkline.** | **DONE** |
| **C2b-scoring: planner proposals + boost** | `ObservationScheduler.TonightsBest` now sweeps the comet repository after the DB/circumpolar sweeps: a cheap static candidacy gate (peak-ish `M1 + K1*log10(q)`) skips comets that could never reach the floor, survivors are resolved at astronomical midnight (`ICometRepository.TryGetPosition`), and scored via the existing `ScoreTarget` with `ObjectType.Comet` + a **vmag-driven `objectBonus`** (`(CometPlannerMagnitudeFloor 15 - m) * CometBonusScale 30`, so a naked-eye comet lands ~300 -- comparable to a top named DSO -- and a mag-15 comet drops off). Threaded through `PlannerActions.ComputeTonightsBestAsync` (+ `EnsureLoadedAsync`) and both GUI callers + the CLI `tianwen plan`. **Inspector-validated: 10P/Tempel appears in Tonight's Best (type Com, 68deg, rating 4.7 stars) with its altitude profile on the schedule chart, selectable/pinnable like any DSO.** Pinned comets carry their plan-time position (plate-solve centering handles the intra-plan drift; nightly re-resolution deferred). | **DONE** |
| **C2c: planner-tab search (+ vmag chart)** | The planner TAB's own search/autocomplete now includes comets. New shared `CometSearchKeys` (the four accepted key spellings -> `CatalogIndex` + `DisplayName`) is the single source the sky-map F3 search AND the planner tab consume. `PlannerActions.BuildAutoCompleteList` merges comet keys into the `SetAutoCompleteCache` list (rebuilt once the background comet load completes -- atomic `string[]` swap); `SearchTargets`/`CommitSuggestion` resolve a comet query via `CometSearchKeys.TryResolve` -> `ICometRepository.TryGetPosition` -> a scored `ObjectType.Comet` target (shared `AddCometSearchResult`; search results bypass the rating filter, so the vmag boost stays the scheduler's job). **Inspector-validated:** typing "Brorsen" in the planner search suggests 5D/Brorsen + 23P/Brorsen-Metcalf (all key forms); committing adds 5D/Brorsen as a scored target with its altitude curve on the schedule chart. `CometSearchKeysTests` (14). A dedicated `MagnitudeChartRenderer` for a selected comet is deliberately **deferred** -- the sky-map info-panel vmag sparkline already covers the curve. The `ISolarSystemEphemeris` resolver was NOT needed (sky map, planner, MCP all use `ICometRepository` directly). | **DONE (search); chart deferred** |
| **D: object paths on selection** | On selecting a solar-system object (planet OR comet), draw its motion across the sky as a thin polyline under the reticle. `SkyMapState.GetSelectedPathCached` samples `SkyPathSampleCount=49` J2000 positions over a body-appropriate window (Moon 5 d, comet 45 d, planet 120 d) -- planets via `VSOP87a.ReduceJ2000`, comets via `CometEphemeris` -- cached by `(index, day)` like the vmag sparkline; `SkyMapTab.DrawSelectedObjectPath` projects + polylines it with the wrap-guard, in the object's colour. Cache hits on `(index, day)` regardless of sample count (an empty result must still cache, else it re-samples every frame -- fixed). **Inspector-validated: Mars draws its ecliptic-hugging arc; 12P/Pons-Brooks draws a distinct cyan arc through the reticle, clearly its own motion (not the ecliptic), under the reticle in comet-cyan.** Path cache later keyed on a per-body time bucket (Moon 6h / comet 1d / planet 10d) after `EphemerisBenchmarks` showed a planet path costs ~10 ms to rebuild (vs ~1.4 ms comet) -- so a planet path no longer rebuilds every day-scrub frame. Render-thread sampling cost is tracked for an off-thread move (task #26). | **DONE** |
| **D-events: orbital event markers** | The selected object's path is annotated with its notable events, detected locally from the sampled positions by the pure `SkyPathEventDetector` (unit-tested): **stations** (apparent RA-rate sign reversal -> retrograde "R" / direct "D"), **greatest elongation** ("GE", inferior planets) / **opposition** ("Opp", outer planets) from a Sun track sampled at the same instants, and comet **perihelion** ("q", from the element perihelion instant). Cached with the path (`SkyMapState.SelectedPathEvents`, same bucket; Sun track sampled only for planets) and drawn as labelled rings along the arc by `DrawSelectedObjectPath`. **Inspector-validated:** selecting Saturn on a July-2026 night draws the retrograde-loop cusp with the gold "R" (StationRetrograde) ring sitting exactly on the cusp, at the astronomically-correct date (Saturn's 2026 station is mid-July). Task #27. | **DONE** |
| **E: docs + memory** | This plan, `summary.md` row, `CLAUDE.md` "Comet & Small-Body Ephemeris" section, `project_comet_ephemeris.md` memory. | **DONE** |

## Deferred (Phase 4 / later)

Tracked by #836, #838.

- **Per-object Horizons ephemeris** for a *pinned* comet over the plan window (sub-arcsec vs the
  arcminute two-body approximation); mainly buys accurate **non-sidereal tracking rates**
  (`IMountDriver.SetRightAscensionRateAsync` / `SetDeclinationRateAsync` exist but nothing calls them
  yet). Two-body + plate-solve centering is sufficient for GoTo without it.
- **Intra-night non-sidereal tracking** during long exposures (the Session currently treats a target as
  a fixed RA/Dec captured at plan time; nightly re-resolution needs no Session change, per-frame does).
- **Bright asteroids** via the identical pipeline (`sb-kind=a` + an H/G magnitude law + `Catalog.MinorPlanet`).
- **Off-thread sky-map path sampling** (task #26): **DONE** -- `GetSelectedPathCached` dispatches the
  ~49-sample VSOP/Kepler solve + event detection to a background `Task<SelectedPath>` and draws the last
  adopted snapshot until it lands (mirrors the Milky Way / Tycho-2 async swaps; the solve is pure so it
  races nothing the render thread also computes). The vmag sparkline (`GetCometMagnitudeCurveCached`) stays
  synchronous by design -- comet-only, 32 samples ~0.7 ms, never a render-thread jank source. Inspector-
  validated: a bucket-crossing day-scrub of a selected planet holds frame time flat.

## Shipped operational invariants

Moved out of `CLAUDE.md` on 2026-08-20, which had accumulated the whole operational story inline.
These are the facts that cost real debugging; the sections above are the design.

### A failed per-object Horizons fetch MUST be remembered (`ApparitionRetryCooldown`)

`RequestCurrentApparition` is called **per drawn marker per frame**, and its single-flight key is
released in the `finally` while only SUCCESS writes an entry. So before the cooldown existed nothing
recorded that the last attempt had failed, and an endpoint that can never answer was retried at
whatever rate the request settled at. Measured on the deployed web build: **45 requests and 50 s of
cumulative request time in one four-minute session, all for comet 5D.** An offline desktop and a JPL
outage take the same path. The comment in `SkyMapTab` that calling it per drawn marker per frame is
free is true only once a fetch *can* succeed.

### A REQUEST TIMEOUT IS NOT A CANCELLATION, and only the token can tell them apart

Both Horizons call sites carried `catch (Exception ex) when (ex is not OperationCanceledException)`,
written to mean "a real cancellation is a teardown and must propagate". **`HttpClient.Timeout`
reports itself by throwing `TaskCanceledException`, which DERIVES from `OperationCanceledException`**
-- so that filter excluded, by type, exactly the failure mode each catch had been written for. The
two sites failed differently, which is why only one was visible:

- **`tools/bake-comets` (fatal).** The throw is not inside a discarded task, so one slow Horizons
  request ended the process with **exit 134**, the pages build failed and the deploy was skipped.
  Observed 2026-09-09: `comets-sbdb.json` and the 484-entry seed both written, then a single request
  hit the 120 s client timeout four minutes in and took the whole bake with it. The comment beside
  that catch already said "one comet Horizons will not answer for must not fail the deploy".
- **`CometRepository` (silent).** The fetch runs in a discarded `Task.Run`, so an escaped timeout
  became an unobserved exception. The `finally` records the backoff stamp whether or not the catch
  ran, so there was never a retry storm -- the only symptom was that **JPL being SLOW left no trace
  in the log while a 404 from the same endpoint logged normally**, which is precisely backwards.

**The discriminator is the TOKEN, never the type.** In the bake, `catch (OperationCanceledException)
when (ct.IsCancellationRequested) { throw; }` ahead of an unfiltered catch. In the repository there is
no filter at all and there should not be: every call on that path takes `CancellationToken.None`, so
an OCE reaching it *can only* be a timeout. (Since .NET 6 the inner exception is a `TimeoutException`,
a second discriminator -- but the token works regardless of runtime detail, and is the same rule the
remote-rig client already follows for its per-request budgets.)

Pinned by `CometRepositoryTests.AHorizonsTimeoutIsLoggedAndBackedOffRatherThanEscaping`, whose fake
throws the exact shape `HttpClient` produces and which asserts on the LOG -- the elements survive
either way, so an assertion on them cannot see this.

### A comet is asked for through `HorizonsComet.Command`, which says `NOFRAG` (#3037)

`DES=73P;CAP;` matches the comet AND its fragments, 74 records, and Horizons answers a request that matches several with
the list of them: HTTP 200, `Matching small-bodies`, no `$$SOE` block. The parser found no orbit in it, so **14 comets that
broke up never got their current elements** (51P, 57P, 73P, 73P-A, 73P-B, 79P, 128P, 141P, 157P, 205P, 213P, 323P, 332P and
P/2013 R3) and stayed 5 to 270 days off in perihelion time. A comet that breaks up today joins them: C/2026 X2 had a second
record within days of its discovery.

- **`DES=<designation>;CAP;NOFRAG;` returns the one record.** A fragment asked for by its own name (`73P-B`) is still found,
  and a comet with no fragments gets the same answer as before. Both sources send it, the elements and the track of a stack.
- **A reply without an ephemeris is read for its reason** (`HorizonsComet.ReadRefusal`), since Horizons says all of it with
  HTTP 200. "No matches found" and "No ephemeris for target ... after" are about the comet and are settled. Several matches
  is our request's fault and stays a failure, and so does anything unknown: an outage must never be remembered as "no such
  comet".

Pinned on frozen replies in `HorizonsCometTests`.

### JPL sends no CORS headers from EITHER comet host, so the browser bakes BOTH

SBDB (the bulk fetch) was baked long ago. **Horizons -- the per-object apparition refinement -- is a
different host reached from a different class**, and was missed; that omission *was* the retry storm
above. `tools/bake-comets` writes `comets-sbdb.json` (the verbatim query response) **and**
`comets-apparitions.json` (the overlay, resolved on the runner) into `wwwroot`, and
`AddAstrometry(cometQueryUri:, apparitionSeedUri:)` takes both as plain same-origin URLs.

**Nothing detects the host.** A dev server 404s both and degrades along the identical path, which is
the point: a host check would make dev diverge from production at exactly the place the bug lived.

- **`ApparitionCacheFile.NoRemoteRefresh` is a POLICY ("do not ask"), not a completeness claim.** As a
  completeness claim it would need a hash guard tying it to the bulk snapshot (the
  `SimbadMergeSnapshot` pattern), and a missing comet would then be a correctness bug. As policy, an
  unbaked comet simply keeps its bulk record and stays flagged approximate. That is what lets the bake
  be partial, which it must be: **518 of 4,071 comets are stale enough to warrant an upgrade.**
- **The bake is incremental and seeds from the LIVE SITE**, so the published assets are their own CI
  state, with no `actions/cache` to be evicted between infrequent deploys. Per-comet TTL is tiered on
  peak-ish magnitude `M1 + K1*log10(q)` -- the planner's own gate, not a new threshold: daily <=12,
  weekly <=15, monthly <=18, once beyond. About 30 requests per deploying day. **The tiers are a
  relevance budget, not physics**: osculating elements decay with time, not with brightness.
- **The bake names every comet it did not resolve, with the reason** (#3037). It used to print a count, and `15 failed` stood
  in every deploy's log with nobody the wiser. A settled refusal is kept in the file (`ApparitionCacheFile.Refusals`) and
  asked again on the comet's own interval, so `D/1993 F2-P1`, a piece of Shoemaker-Levy 9, is asked once. `0 failed` is
  therefore the normal line, and any other number is something to look at.

### Comets are NOT in `ICelestialObjectDB`

The DB is immutable after init, so every consumer augments at its own layer from `ICometRepository`:
the sky-map F3 search merges comet keys into its index (`SkyMapSearchActions.BuildSearchIndex` +
`SkyMapSearchState.CometEntries`), the planner sweeps the repository directly
(`ObservationScheduler.TonightsBest`), and the planner-tab search threads the repo into
`PlannerActions.SearchTargets` / `CommitSuggestion`. Never try to inject comets into the DB.

### The path and sparkline caches must hit regardless of sample count

They key on `(index, time-BUCKET)` -- Moon 6 h, comet 1 d, planet 10 d ticks -- and an
all-failed-to-solve **empty** result must still cache, or it re-samples ~49 ephemerides every frame.
The planet path costs ~10 ms to rebuild (49 x VSOP series, per `EphemerisBenchmarks`), so the coarse
bucket is what keeps a day-scrub from rebuilding it per frame. The solve runs OFF the render thread:
`GetSelectedPathCached` dispatches a background `Task<SelectedPath>` and draws the last adopted
snapshot until it lands (VSOP87a and CometEphemeris are pure, stackalloc over static-readonly tables,
so it races nothing). The vmag sparkline stays synchronous: comet-only, ~0.7 ms.

### Consuming surfaces (all shipped, inspector-validated)

- **Sky map** (`SkyMapState` / `SkyMapTab`): dynamic markers (coma dot + ring + anti-solar tail +
  label, zoom-aware mag limit), `com[e]t` (E key) toggle, click to an info panel with live alt-az /
  rise-set plus a vmag sparkline, F3 search by designation or common name, and a selection path
  (body-appropriate window: Moon 5 d, comet 45 d, planet 120 d) annotated with orbital events via
  `SkyPathEventDetector` (station R/D, greatest elongation GE, opposition Opp, perihelion q).
- **Planner** (`ObservationScheduler.TonightsBest`, gated on an `ICometRepository?`): comets sweep in
  after the DB and circumpolar sweeps, behind a cheap static candidacy gate (peak-ish
  `M1 + K1*log10(q)`), resolved at astro-midnight and scored through
  `ScoreTarget(ObjectType.Comet, ...)` with a vmag-driven bonus
  (`(CometPlannerMagnitudeFloor 15 - m) * CometBonusScale 30`, so a naked-eye comet lands near 300).
- **MCP** (`tianwen-mcp catalog.lookup`): a comet designation resolves to a live ephemeris plus, given
  lat/lon, tonight's dark window and a ~6-month best-night outlook, via the pure `CometObservability`.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Comet & Small-Body Ephemeris (`TianWen.Lib.Astrometry.Comets`) (from CLAUDE.md)

JPL comets are a **dynamic, ephemeris-computed catalog**: a comet's RA/Dec AND brightness are
functions of time, computed locally from cached orbital elements, alongside the VSOP87 planets.
`Catalog.Comet` + `ObjectType.Comet`, covered by `CatalogIndex.IsSolarSystemObject` so the sky-map
live-position path applies for free. One keyless bulk SBDB fetch (~4000 comets) IS the database,
cached to `AppData/SmallBodies/comets.json`; position and magnitude are then pure local computation,
offline. Consumed by the sky map, the planner and `tianwen-mcp catalog.lookup`.
