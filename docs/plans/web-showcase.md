# Web Showcase + In-Browser Planner & Atlas

Status: IN PROGRESS (2026-07-17). P0 + P1 functionally proven end-to-end in the browser on
branch `feat/web-showcase` (planner renders, geolocation, full-viewport hi-dpi canvas,
keyboard/mouse via the real `HandleInput` path). Perf + deploy work in flight - see
"P0/P1 findings" below.

Goal: a static GitHub Pages site for TianWen with (1) a **showcase landing page** (no WASM,
fast, real screenshots) and (2) a **live in-browser app** exposing the **Planner** and the
**Sky Map ("atlas")**, rendered through the new `WebGl.Renderer` (`Renderer<WebGlContext>`, the
Blazor-WebAssembly / WebGL2 sibling of `SdlVulkan.Renderer`). Mirrors the shipped
`sebgod/chess` -> `Chess.Web` pattern.

Deploy target: `https://sharpastro.app/tianwen/`.

## Why this is feasible

TianWen's GUI tabs are already generic over the render surface: every tab is
`class XxxTab<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>` in
`TianWen.UI.Abstractions`, with a single Vulkan concretion (`Vk*Tab : XxxTab<VulkanContext>`)
in `TianWen.UI.Gui`. `WebGl.Renderer` implements the full `Renderer<TSurface>` abstract/virtual
surface (rects, ellipses, lines/polylines + dashed, MTSDF text, clip, scrim). So a browser build
instantiates the same generic tabs with `TSurface = WebGlContext` instead of `VulkanContext`.

Catalog data is embedded in `TianWen.Lib` and read through `DataFiles.Source`, which answers from
the embedded files unless a host puts its own source behind it (#2161, under the Lightweight item
below). That works unchanged under Blazor WASM - it only adds to the download payload (see Tycho-2
gating below).

## Portability findings (per render-architecture audit)

| Surface | Verdict | Detail |
|---|---|---|
| **Planner** | Portable, low risk | `PlannerTab<TSurface>.Render`, target list, details panel are pure Layout-DSL / `Renderer<TSurface>` draws. `AltitudeChartRenderer` is a generic `static` class already proven against two surfaces (TUI `RgbaImageRenderer` + GUI `VkRenderer`). The only Vulkan bit, `VkPlannerTab.RenderChart` (caches the chart as a GPU texture via `VkRenderer.DrawTexture`), is a pure perf optimization - a `PlannerTab<WebGlContext>` that does **not** override it draws correct pixels through WebGl.Renderer's existing pipelines. |
| **Sky Map (atlas)** | Needs new code | Base `SkyMapTab<TSurface>.RenderSkyMap` draws **only a sky-colour background fill**. All stars/grid/constellation-lines/DSO-markers/Milky-Way are issued straight to Vulkan in `VkSkyMapTab` via `VkSkyMapPipeline` (instanced buffers, raw `vkCmd*`). Labels (constellation names, grid/planet/comet labels, mount reticle, info strip) ARE portable (drawn in the base `Render` via `DrawText`/`DrawLine`). The projection math every host uses is `SkyMapProjection`; `SkyMapRenderer` keeps only the orrery backdrop's star field and the planet colours. There is no second `TSurface` concretion today, so the seam is untested for the sky map. |
| Equipment / Session / LiveSession / Notifications | Portable | Empty `Vk*Tab` subclasses; all logic in the generic base. (Out of scope for v1 - listed for completeness. LiveSession's embedded preview is a `VkImageRenderer` / `VkFitsImagePipeline`, GPU-locked, not ported.) |
| FITS viewer / Planetary / Guider preview | Not ported | `VkImageRenderer` / `VkFitsImagePipeline` (image quad + stretch/curves/HDR shader) - image-raster GPU pipeline with no WebGl.Renderer analog. Out of scope. |

## The atlas decision (owner, 2026-07-17)

Chosen: **proper GPU pipeline, no Tycho-2 stars for now.** Build the real instanced GPU sky
pipeline for WebGL (so adding the full Tycho-2 catalog later is a data + payload change, not a
re-architecture), but source the star geometry from the **HR bright-star catalog (~9k stars,
494 KB embed)** for v1 rather than the 30 MB / ~2.5M-star `tyc2.bin.lz` firehose.

Rejected alternatives: CPU immediate-mode bright-star draw (would not carry over to Tycho-2 scale);
full Tycho-2 parity now (30 MB WASM payload + far larger up-front effort).

### What "proper pipeline" requires

`WebGl.Renderer` today has a fixed 8-int32-slot command stream, four compiled pipelines
{Flat, Ellipse, Stroke, Sdf}, `drawArrays(TRIANGLES)` only, and uniforms limited to
`uProj`/`uColor`/`uExtra` (`Opcode.cs`, `WebGlPipelines.cs`, `webgl-renderer.js`). `VkSkyMapPipeline`
needs, at minimum: per-instance star attributes (J2000 unit-vector + magnitude + B-V), a
custom UBO (112 bytes: view matrix + viewport, GPU stereographic projection in the vertex shader),
instanced draw, point-sprite/quad expansion, and a texture beyond the SDF glyph atlas (Milky Way).

None of that is exposed to consumers today. So P2 adds a **general custom-pipeline extensibility
seam to `WebGl.Renderer`** (a reusable feature, not TianWen-specific - any consumer wanting custom
GPU effects benefits):

- `RegisterPipeline(vs, fs, vertexLayout, instanceLayout?, topology, blend)` -> handle, extending
  the compiled-pipeline table past the fixed 4 (the shim's `compilePipelines` already takes arrays).
- Persistent GPU buffers: upload instance/vertex data **once** and reference it across frames
  (analogous to the atlas texture living outside the per-frame vertex stream), so a pan/zoom only
  re-uploads the UBO, not the star buffer.
- `DrawInstanced` opcode -> `gl.drawArraysInstanced`.
- Custom-uniform / UBO upload for the active custom pipeline.
- A general texture-upload path (reuse the `CreatePage`/`UploadTexSubImage` machinery) for the
  Milky Way underlay (Milky Way itself is optional for v1).

`WebGlSkyMapPipeline` (the shaders, geometry build, UBO layout) then lives in TianWen, on top of
that seam - mirroring `VkSkyMapPipeline` in `TianWen.UI.Shared` over `SdlVulkan.Renderer`'s
`VulkanContext`. Layering stays correct: general primitives in the renderer, the sky-specific
pipeline in TianWen.

**Cross-repo consequence:** P2 is a `WebGl.Renderer` sibling change. Local dev uses ProjectReference
(the `UseLocalSiblings` switch); tianwen CI consumes it as a NuGet PackageReference, so P3 cannot be
pushed until a `WebGl.Renderer` minor is published to nuget.org (the standard release-lib dance,
never a local nupkg feed).

## Infra adapters (both modest)

1. **Browser `IExternal`** - the desktop `External` bundles `System.IO` atomic-JSON writes,
   serial-port enumeration/open, and a TCP guider socket, none of which exist in the WASM sandbox.
   A `BrowserExternal` provides in-memory + `localStorage` (or IndexedDB) for the JSON persistence
   the Planner touches (`PlannerPersistence`), and **no-ops / throws** on serial + TCP members
   (Planner + Atlas never call them). Site lat/lon via manual entry (no profile-folder enumeration)
   for v1.
2. **Lightweight build gate** - `tyc2.bin.lz` (30 MB) is an `EmbeddedResource` in `TianWen.Lib` and
   would otherwise ship inside the WASM download. A `Lightweight` MSBuild property (default `false`;
   full builds keep everything) gates the `EmbeddedResource Include`; no code change is needed
   because `ReadTycho2Bulk` already no-ops when the manifest entry is absent. The gate MUST be passed
   as a GLOBAL publish property - `dotnet publish ... -p:Lightweight=true` - so it flows across the
   ProjectReference into `TianWen.Lib`'s own build; a property set only on the consuming Blazor
   project (or the target RID) does NOT reach the referenced build. Result: the deploy payload drops
   from ~45 MB to ~16 MB brotli. The bright-star atlas uses the HR catalog (naked-eye sky); the DSO
   planner never needs tyc2. Note (see the atlas section): HR resolves the bright HIP stars by
   cross-identity, but the deeper HIP/Tycho field is only available WITH tyc2 - there is no small
   HIP-only middle tier in the repo. The `hip_to_tyc`/`hd_to_tyc` cross-ref maps are embedded expanded, as in
   every build, and not as `.lz` (2027-01-01, "What a returning visitor waits for"): since the atlas loads its
   stars tile by tile they name what is clicked. `hd_hip_cross` must STAY (bright HIP<->HR identity).
   **What the browser never reads is trimmed by group instead (#2155)**: the web project sets
   `TianWen.Lib.EmbeddedData.Imaging` and `.FakeDevices` false (filter curves, sensor QE, the Pickles
   spectra, the fake camera's Jupiter), and the trimmer drops them from `TianWen.Lib`. Measured on an
   interpreted Release publish: `TianWen.Lib.wasm` 12.35 MB to 7.52 MB brotli. That needs no global
   property and no second build of the library, so new exclusions go there, not on `Lightweight`.
   **A file a build no longer embeds can come from the host (#2161)**: every reader in TianWen.Lib asks
   `DataFiles.Source` (`IDataFileSource`, `TianWen.Lib/IO/DataFiles.cs`) for a file by its name, and the
   default source is the embedded resources. A host puts its own behind it once at startup
   (`DataFiles.Source = DataFiles.FirstOf(DataFiles.Embedded, mine)`). The source is asked
   asynchronously (`OpenAsync`), so a browser fetch fits; a reader that cannot wait (a render, the
   synchronous Tycho-2 injection's region bounds) takes `OpenIfAtHand` and has a load step the host
   awaits first (`JupiterTextureRenderer.LoadAsync`, awaited by the fake camera's video capture). A
   snapshot is still checked against its inputs as the source has them, so files served stale beside
   new code fall back to the live merge instead of applying a wrong snapshot.
   **The web app serves the sky's catalogues as plain files (#2161)**: its project switches
   `TianWen.Lib.EmbeddedData.Sky` off, and the `StageSkyDataFiles` target puts that group's 21 files
   into the published `wwwroot/data`, each under a name with its content's hash in it, with an `index.txt`
   that gives the published name of each, reading the list from
   TianWen.Lib's `ILLink.Substitutions.xml`, the same list the trimmer acts on. `Program.cs` stands
   `HttpDataFiles` (`TianWen.Lib/IO`) behind the embedded files: it reads the index, fetches
   everything on it at once, keeps it, answers null without a request for a name not on the index,
   and tries a failed fetch again, one that timed out as much as one that was refused. A file the
   catalogue can do without (the article table, the outlines) that still does not arrive is gone
   without, as the `object-articles:unreadable` or `shapes:unreadable` init phase; a catalogue it
   needs fails the init naming the file. A run that is not published (`dotnet run`, the E2E fixture) is not
   trimmed, embeds everything and has no `data/`, so nothing is fetched. Measured on an ahead-of-time
   publish, win-arm64: `TianWen.Lib.wasm` 7.07 MB to 4.77 MB brotli, 2.32 MB in `data/`, 22 requests
   (each file once), planner ready in 9 s in headless Chromium as before. The first visit downloads
   the same bytes; what is gained is that a deploy of new code leaves the catalogues in the
   visitor's cache, for good since each is named by its content (`ContentNamedFilesHandler`). Not done yet,
   and tracked on the same issue: Tycho-2 moving onto this seam so `Lightweight` can go. The browser does need
   the HD and HIP cross-references, and they no longer cost a start anything (2027-01-01).

## Minimal DI graph for the browser

`ITimeProvider` + `BrowserExternal` (as `IExternal`) + `AddAstrometry()` (`ICelestialObjectDB`
from embedded resources, `ICometRepository` via a JPL SBDB `fetch`, CORS permitting) + optionally
`AddOpenMeteo()`/`AddOpenWeatherMap()` (HTTP weather band on the planner chart). Everything else in
the desktop `Program.cs` (ZWO/QHY/Canon/ASCOM/Alpaca/Meade/OnStep/iOptron/Skywatcher/Gemini/PHD2/
BuiltInGuider/Devices/SessionFactory/FitsViewer/PlanetaryCaptureController) is native-SDK / serial /
COM / session machinery - inherently non-browser and irrelevant to Planner + Atlas.

## Project shape (mirrors Chess.Web)

As first planned. Since then the project has moved into `TianWen.slnx` and under Central Package
Management ([sibling builds](../architecture/sibling-builds-and-releases.md#the-web-projects-out-of-the-solution-in-ci)).

New `TianWen.UI.Web` (`Microsoft.NET.Sdk.BlazorWebAssembly`, net10.0), **outside** `TianWen.slnx`
and outside CPM (`ManagePackageVersionsCentrally=false`, versions inline), `InvariantGlobalization`,
`TrimMode=partial`, `TrimmerRootAssembly` for TianWen.Lib / TianWen.UI.Abstractions / DIR.Lib /
WebGl.Renderer. Sibling `WebGl.Renderer` ProjectReference under `UseLocalSiblings`, else
`PackageReference` (floating minor). Fonts + a pre-baked `.sdfg` glyph atlas staged into the WASM
in-memory FS at startup (chess's `LoadFontsAsync`/`LoadSdfCacheAsync` + `BakeSdfAtlas` tool pattern).
Render-on-demand (no RAF spin loop). Canvas mouse/scroll/key routed into the tab hit-test /
clickable-region system.

## Code reuse (chess vs dotcc)

`sebgod/dotcc` -> `DotCC.Web` is **not** renderer-reusable: it is a plain Blazor WASM app with
DOM/HTML UI (MainLayout + Pages, CodeMirror + wabt), no `WebGl.Renderer` or canvas rendering. It
shares only the generic Blazor-on-Pages shell conventions with chess (opt out of CPM,
`TrimMode=partial`, `TrimmerRootAssembly`, `index.html` + base-href) - the pattern diverges by app.

`sebgod/chess` -> `Chess.Web` is the real template and the only current `WebGl.Renderer` consumer.
Reusable pieces, all small: `Play.razor`'s `LoadFontsAsync` + `LoadSdfCacheAsync` (stage `.ttf`/`.sdfg`
into the WASM in-memory FS), `WebGlRenderer.CreateAsync` + `PrimeFonts`, the render-on-demand loop
(~150 lines); `tools/BakeSdfAtlas` (already generic - out-dir + font paths as args); `pages.yml`.

Decision: **copy the chess recipe for P0/P1** (fast, only two consumers so rule-of-three is not met,
no shared lib yet). The pure-boilerplate bits - the WASM font/SDF-staging helper and a `<WebGlCanvas>`
host component that every WebGl.Renderer Blazor consumer needs - are the clean factoring, and belong
**in `WebGl.Renderer`** (already an `Sdk.Razor` static-web-assets package). Fold them into the P2
custom-pipeline release (near-zero marginal cost, one source of truth); chess adopting them later is
optional. `BakeSdfAtlas` similarly could move into the renderer package at that point.

## Showcase landing page

Static `index.html` + CSS at the site root (no WASM download): hero, one-line pitch, a feature
grid (device management across ASCOM/Alpaca/native SDKs; the Planner; the Sky Map / atlas; deep-sky
stacking + AI enhance; planetary lucky-imaging; the session automation), and a "Launch the live app"
button into the Blazor app. Real screenshots captured from the running **Debug** GUI via the
`sdl-ui-inspector` MCP: `run-gui`, drive to each state with `post_signal`/`describe`, `screenshot`,
and commit the PNGs under `wwwroot/img/`. Captured during the build, not in CI.

## Phasing

| Phase | Scope | Repo | Risk | Ships |
|---|---|---|---|---|
| **P0** | Web host skeleton: `TianWen.UI.Web`, `BrowserExternal`, minimal DI, `WebGlRenderer.CreateAsync` + render-on-demand loop, font/SDF staging, Tycho-2 embed gated off, canvas input plumbing. Placeholder tab renders. | tianwen | Low | - |
| **P1** | **Planner** tab: `PlannerTab<WebGlContext>` (no chart-texture override), `InitDBAsync`, comets, `ObservationScheduler`, manual site lat/lon, localStorage pins, optional weather. | tianwen | Low | Interactive planner |
| **P2** | **WebGl.Renderer extensibility**: general custom-pipeline registration + persistent instance/vertex buffers + `DrawInstanced` + custom UBO/uniform upload + general texture path. Minor NuGet release. | WebGl.Renderer | Med-High | Renderer feature |
| **P3** | **Atlas**: `WebGlSkyMapPipeline` (port `VkSkyMapPipeline` shaders/geometry) + `WebSkyMapTab<WebGlContext>` (8 render hooks), star source = HR bright stars, grid + constellation line-lists, DSO overlay ellipses, labels via base. Milky Way optional. | tianwen | Med | Interactive atlas |
| **P4** | **Showcase landing page** + inspector screenshots. Independent of P2/P3. | tianwen | Low | Landing page |
| **P5** | **Deploy**: `pages.yml` (ubuntu, wasm-tools workload, bake SDF atlas, publish `-p:UseLocalSiblings=false`, rewrite `<base href>` to `/tianwen/`, `.nojekyll` + `404.html` SPA fallback, upload + deploy pages). | tianwen | Low | Live site |

Incremental value: **P0 -> P1 -> P4 -> P5** ships a live site (planner + showcase) before the atlas
lands; **P2 -> P3** then adds the atlas. P2 gates P3 across the NuGet release boundary.

## P0/P1 findings (2026-07-17, measured in-browser)

- **It works end-to-end.** `PlannerTab<WebGlContext>` renders + interacts with ZERO changes to the
  tab/chart code. Host shell is ~350 lines of Blazor glue (`Planner.razor` + `BrowserExternal`).
- **Init-order gotchas fixed in the shell** (each was a real crash/hang):
  - `Transform.DateTime` must be seeded from the time provider before `CalculateNightWindow`
    reads `transform.DateTimeOffset` (unset JD = year -4712 -> `Arg_OleAutDateInvalid` in
    `DateTime.FromOADate`). Desktop's `RefreshDateTimeFromTimeProvider` is Lib-internal.
  - Blazor's `firstRender` fires during the first `await` in `OnInitializedAsync` (font fetch), so
    an `if (firstRender && ready)` render guard NEVER fires - paint explicitly after init.
  - Geolocation permission prompts outlive any fixed timeout: check the Permissions API state;
    granted -> fetch before first compute, prompt -> compute with default site and recompute in
    the background when the grant lands. A 📍 re-locate toolbar button reuses the same path. Since
    2027-01-01 the granted position is waited for only where no last site is known.
  - The single browser thread means `Task.Run` work QUEUES on the UI thread: the tyc2 "background"
    bulk decode wedged the page (motivating `Lightweight`), and status lines need an explicit
    yield (`StateHasChanged` + `Task.Delay`) to paint before a synchronous compute block.
- **Lightweight fallout in `CelestialObjectDB`**: the hd-hip-cross snapshot hash guard reads
  tyc2 as an input - with tyc2 stripped, verification is impossible, so the snapshot applies
  UNVERIFIED in Lightweight builds (full builds still verify; the staleness invariant is a
  dev/CI-time concern). Call-site fallback likewise skips the tyc2-dependent live compute.
- **Perf: WASM AOT is the deploy recipe, measured A/B in-browser (2026-07-17).** Interpreted
  (Release + jiterpreter + Lightweight): catalog init **13.6 s**, tonight's-best sweep +
  profiles **24.9 s** - unshippable. AOT (`RunAOTCompilation=true`, same Lightweight publish):
  init **554 ms (24x)**, sweep **591 ms (42x)** - native-desktop-class (desktop init is ~500 ms).
  Payload cost: 16 -> 21 MB brotli (the AOT native code rides `dotnet.native.wasm`). Verdict
  closes the alternatives: no decoded-DB IndexedDB snapshot, no sweep web-tuning, no
  workers/WASI/React needed. Deploy = `dotnet publish -c Release -p:Lightweight=true
  -p:RunAOTCompilation=true`.
  Local win-arm64 caveat: the mono AOT cross-compiler fail-fasts (sgen assertion, 0xC0000409) on
  the P/Invoke-dense vendor SDKs + the WasmDedup `aot-instances.dll`; worked around via
  `_AOT_InternalForceInterpretAssemblies` (ZWO/QHY/LibUsb - browser dead weight anyway, zero perf
  impact) + `-p:WasmDedup=false` locally. CI (ubuntu-x64) should first try WITH dedup (smaller
  output) and only add the flag if the linux toolchain also crashes. Follow-up: find why the
  trimmer keeps the vendor SDKs in the web bundle at all (payload + AOT both win when they go).
- **Publish-time fingerprinting**: `index.html` MUST carry the `OverrideHtmlAssetPlaceholders`
  markers - `<link rel="preload" id="webassembly" />`, an empty `<script type="importmap">`, and
  `_framework/blazor.webassembly#[.{fingerprint}].js` - or the published page 404s (only
  fingerprinted asset names exist in `_framework`). The dev server tolerates plain names, so this
  only bites on publish. Mirrors Chess.Web.
- **JPL has no CORS headers, from EITHER comet host** - browser-side fetch is impossible,
  permanently. The repository degrades gracefully (DSO-only). Fix = **bake comets in CI**:
  `tools/bake-comets` runs on the runner before publish and writes both assets into `wwwroot`, which
  `Program.cs` points `AddAstrometry` at as plain same-origin URLs.
  - `comets-sbdb.json` - the bulk query response, verbatim, so `SbdbCometSource` parses it unchanged.
  - `comets-apparitions.json` - the per-object **Horizons** current-apparition overlay. This was
    missed for a long time, because it is a *different JPL host* reached from a *different* class:
    the deployed atlas kept retrying it forever, since only a SUCCESSFUL fetch was recorded and the
    single-flight key cleared on failure. Measured on the live site: **45 requests, 50 s of
    cumulative request time, in one four-minute session, all for comet 5D**. The asset carries
    `NoRemoteRefresh`, which switches the per-object fetch off rather than merely feeding it.
  - **Incremental, seeded from the deployed site**: entries carry their own `FetchedUtc` and are
    re-resolved on a per-comet TTL tiered by peak-ish magnitude (daily <=12, weekly <=15, monthly
    <=18, once beyond). ~30 requests on a day that deploys, against 518 stale comets in total. The
    tiers are a *relevance* budget, not physics - elements decay with time, not with brightness.
  - **`NoRemoteRefresh` is a policy, not a completeness claim**, which is what lets the bake be
    partial: an unbaked comet keeps its bulk record and stays flagged approximate.
  - The backstop for hosts with no seed (the dev server below, an offline desktop, a JPL outage) is
    a per-comet retry cooldown in `CometRepository` - the actual bug, and platform-independent.
- **Caching layers**: browser HTTP cache already covers the payload (fingerprinted assets); the
  site + planner-session persistence SHIPPED via localStorage (see the interaction round below);
  the comets are fetched from the CI bake and no file is written for them (`IExternal.AppDataIsKept`,
  2027-01-01); a decoded-DB snapshot (generalize the
  hd-hip-cross snapshot pattern to the whole DB, IndexedDB-stored) stays deferred unless AOT'd
  init is still too slow.

## P1 interaction + persistence round (2026-07-17, second session)

- **Handoff-divider drag is host-shared code now.** The slider state machine (SliderHit grab,
  click-to-place, XToTime move, release) lived only in `GuiEventHandlerBase` - the SDL host's
  event router, which the web host does not use - so divider clicks silently no-op'd in the
  browser (`Planner.razor` discarded the `HitTestAndDispatch` result). Extracted to
  `PlannerSliderInteraction` (Abstractions); the desktop handler delegates (semantics preserved,
  incl. the active-tab gate on click-to-place) and `Planner.razor` feeds it the hit result / the
  moves / the release. **Rule for future tab ports: interaction logic in `GuiEventHandlerBase`
  is INVISIBLE to the web host** - anything a ported tab needs must live in a shared
  Abstractions helper, so audit `GuiEventHandlerBase` for tab-specific blocks when porting.
- **Pointer capture** (`tianwenDragCapture` in index.html): `setPointerCapture` on pointerdown
  retargets the compatibility mousemove/mouseup back to the canvas, so drags keep tracking after
  the pointer leaves the canvas (the SDL mouse-capture analogue). Without it a swipe-style
  divider drag drops mid-gesture and can wedge in the dragging state.
- **localStorage persistence shipped** (was the P1-polish open item):
  - Last-used site (`tianwen.site`): loaded as the FIRST init step (kills the default-site flash
    on F5), saved after every compute. Geolocation / manual entry refine and overwrite it.
  - Planner session (`tianwen.planner`): pins + handoff sliders + settings. Reuses the desktop
    DTO + restore logic - `PlannerPersistence` split so `TryRestoreFromDto` (site invalidation,
    target matching, slider-window checks) is public with `SerializeToJson`/`TryRestoreFromJson`
    wrappers; the file-store `TryLoadAsync` delegates to it. The save trigger is the SAME wiring
    as desktop: `PlannerState.Bus` gets a `SignalBus`, the `IsDirty` setter auto-posts
    `SavePlannerSessionSignal`, the razor host subscribes (new public
    `PlannerState.MarkSessionSaved()` clears the assembly-internal flag) and the bus is pumped in
    `RenderFrame` - every event ends in one; the web host has no frame loop. Restore runs after
    EVERY compute, deliberately: the first compute may run before geolocation lands (saved pins
    get site-invalidated at >1 deg drift) and the post-geolocation recompute then restores them.
- **Local servers.** Local dev = `dotnet run` on :5099 (always interpreted - `RunAOTCompilation`
  has NO effect on `dotnet run`); the AOT publish is CI's artifact (P5). A second local AOT
  instance on :5100 is legitimate for realistic perf comparison, but ONLY brought up together
  with a fresh publish and torn down afterwards - the trap is STALENESS, not the port: a
  left-running stale copy cost a full debugging round ("the fix doesn't work" = testing
  yesterday's publish).
- Tab title is text-only ("TianWen") in both `<PageTitle>` and the index.html fallback: the
  favicon IS the telescope emoji (inline SVG data URI), so a title emoji renders twice.

## WebGlCanvas 1.1 assessment (2026-07-17, do NOT migrate yet)

WebGl.Renderer 1.1 ships `<WebGlCanvas>` - the reusable hi-dpi canvas host that folds in the
metrics/resize/dpr pattern this repo pioneered (see `webglcanvas-1.1-findings.md`, uncommitted).
Chess.Web migrated; **TianWen.UI.Web must NOT migrate onto 1.1**: the component only binds
`@onclick` (fires on RELEASE - cannot start a drag) + `@onkeydown`, with no pointer-move/up, no
wheel, no text input, and no attribute splatting - the planner would lose the divider drag, hover
follower, and list scroll. Migration is gated on a WebGl.Renderer 1.2 that adds true
`pointerdown`/`pointermove`/`pointerup`/`wheel` callbacks (backing-space mapped like
`OnPointerDown`) + built-in `setPointerCapture` on press (subsumes `tianwenDragCapture`); planned
in `WebGl.Renderer/docs/plans/webglcanvas-1.2-input.md`; then
Planner.razor's `tianwenCanvasMetrics`/`tianwenWatchResize`/`tianwenDragCapture` helpers and the
resize plumbing all delete in favour of `OnReady`/`OnResized`. Also in 1.1: DIR.Lib 6.11's
read-only `SdfGlyphDiskCache` mode (the single-threaded-WASM-friendly variant).

## P2+P3 findings (2026-07-17, sky map SHIPPED)

- **P2 shipped as WebGl.Renderer 1.3**: RegisterPipeline (custom GLSL ES 3.00, split
  vertex/instance layouts, topology, additive blend, per-pipeline std140 UBO binding points),
  persistent buffers, DrawBuffer/DrawInstanced opcodes, attributeless (gl_VertexID) pipelines.
  Attribute-state hygiene matters: divisors are context-global per location (explicit reset per
  draw), stale enabled arrays disabled, dynamic VBO re-bound after custom draws.
- **P3 shipped**: `WebGlSkyMapPipeline` + `WebSkyMapTab` (TianWen.UI.Web/SkyMap) over the new
  shared `SkyMapGpuGeometry` + `SkyMapUbo` (TianWen.UI.Abstractions) - the Vulkan pipeline now
  delegates to the same builders (one geometry path). Star field = the HR catalog (~8.6k stars,
  enumeration only); `TryGetHipStarLite` gained the HR/HD cross-ref fallback (Lightweight has no
  Tycho-2, so the O(1) HIP path misses for every figure star). Horizon ground fill ported
  (attributeless full-screen inverse-projection pass). Validated interpreted AND AOT.
- **Port gotchas (browser GPU)**: GLSL ES defaults `int` to highp in VS but mediump in FS - a
  uniform block used in BOTH stages fails to LINK on an int member unless `precision highp int;`
  is declared (the fill pass was the first two-stage block). GL NDC Y is up (negate vs Vulkan in
  the final mapping; gl_VertexIndex -> gl_VertexID). Input ordering is load-bearing: hit-test
  clickable regions BEFORE HandleInput (the sky map consumes every press for drag tracking).
- **Local AOT publishes are isolated** (`obj-aot`/`bin-aot` via a project-scoped
  Directory.Build.props block + symmetric DefaultItemExcludes): a publish sharing the dev obj/bin
  regenerates fingerprinted assets under the running dev server (404s), and a GLOBAL
  -p:BaseIntermediateOutputPath poisons sibling root-csproj globs (CS0579).
- **Deferred from the sky map v1**: `RenderObjectOverlay` port (DSO/star markers + click-select
  via OverlayEngine), schedule/mount/fixed-point marker overlays, Milky Way texture, F3 search
  index wiring, comet markers (repo loads; markers draw via base labels only).

## Deep links + text-input/search round (2026-07-17, third session)

- **Deep-linkable views**: `/` or `/planner`, and `/sky-atlas` (aliases `skymap`, `sky`). All
  routes map to the same `Planner` component, so the router updates the route param in place
  (no re-init/recompute); `OnParametersSet` syncs the view, the chips navigate via
  `NavigationManager`, and browser back/forward works for free. Pages' SPA 404 fallback serves
  deep loads under the `/tianwen/` subpath.
- **Branding**: titlebar `🔭 天文` with pinyin tooltip (`tiānwén`); chips carry the GUI tab
  emoji (`📅 Planner`, `🌌 Sky Atlas`, from the `VkGuiRenderer` registry).
- **Text input + search are host-shared code now** (the second instance of the
  GuiEventHandlerBase-invisible-to-web rule; the planner search box was inert in the browser):
  - `TextInputInteraction` (Abstractions): the per-keystroke machinery moved verbatim out of
    `GuiEventHandlerBase` (suggestion/result arrow nav, Tab cycling, OnKeyOverride, clipboard,
    commit/cancel dispatch). Desktop delegates with its signal-based context; the web page
    calls it with a field-based one. Focus BOOKKEEPING stays host-owned by design (SDL needs
    StartTextInput; the browser doesn't).
  - `PlannerSearchInteraction` (Abstractions): the search-input callback wiring moved out of
    `AppSignalHandler.Planner`, parameterized on transform creation (desktop: active profile;
    web: lat/lon fields).
  - Sky-atlas F3 search wired on the web bus to the shared `SkyMapSearchActions`
    (open/filter/commit/close).
  - Web keydown nuance: the browser's keydown carries the printable character itself, so the
    page inserts it via `HandleText` after `HandleKey`; the SDL host gets a separate TextInput
    event instead. (This canvas keydown path is now the FALLBACK - while the CanvasTextOverlay
    below holds focus, editing is native and the canvas never sees the keys.)

## CanvasTextOverlay round (2026-07-17, fourth session)

- **Native text entry over canvas widgets** (WebGl.Renderer 1.4 `CanvasTextOverlay`): a REAL
  focusable `<input>` floated over the active canvas text widget - the standard canvas-UI
  companion (Figma / Docs / xterm.js all do this) - so the web app gets IME composition, native
  clipboard (Ctrl+V works), autocorrect, and the mobile soft keyboard (the driver: no mobile
  app yet, so the web build IS the mobile story). v1 is a visible, theme-styled input covering
  the widget (robust for every input source), not the invisible-mirror caret-fidelity variant.
- **Host wiring** (`Planner.razor` + `.canvas-text-input` in app.css; `.canvas-host` is now
  `position:relative`): `ActivateTextInput` shows the overlay over the widget's clickable-region
  rect (a `GetRegisteredRegions()` scan, backing px -> CSS px via dpr; the accessor is not on
  `IPixelWidget`, so the host types the active tab as `PixelWidgetBase<WebGlContext>`). While
  editing, the browser input owns the TEXT: `OnInput` mirrors value+caret into `TextInputState`
  and fires `OnTextChanged` (autocomplete); ArrowUp/Down/Enter/Escape/Tab are intercepted
  JS-side (preventDefault, never during IME composition) and routed into the shared
  `TextInputInteraction.HandleKey`, so suggestion nav / commit / cancel are the same code path
  as desktop; a canvas-side rewrite (suggestion Enter-commit) pushes back via `SetValueAsync`;
  `SyncOverlayRect` re-anchors after every RenderFrame (regions re-register per paint).
- **Blur deactivation is deferred + epoch-guarded**: a blur caused by clicking ANOTHER canvas
  input arrives around the same time as the re-activation - deactivating immediately would kill
  the new focus. Only a blur that stays unanswered for ~100 ms (tap on toolbar/browser chrome)
  deactivates.
- **Known caveat**: iOS Safari may need a second tap for the soft keyboard on first activation
  (focus() runs on an async continuation of the pointer gesture; Chrome/Android honour the
  transient-activation window). Hardware-verify on a phone against the live site.
- **Autocomplete cache must stay off the first-paint path**: `BuildAutoCompleteList` walks every
  catalog designation (x2 canonical forms) + sorts - measured 7.4 s INTERPRETED on :5099 (fine
  under AOT). It builds in the background task after first paint (search commit works without
  it) and rebuilds with comet designations once comets load.
- **Local dev comets**: `wwwroot/comets-sbdb.json` and `comets-apparitions.json` are CI-baked and
  gitignored, so :5099 404s both by default (comet-less dev session). Bake them locally with
  `dotnet run --project tools/bake-comets/BakeComets.csproj -- --out src/TianWen.UI.Web/wwwroot`;
  the dev server serves the source wwwroot directly, no rebuild. **Nothing detects the host** - dev
  and Pages differ only in whether the assets are there, so a dev session degrades along exactly the
  path a seed-less host takes rather than down a branch that production never exercises.

## Selectable text + fullscreen round (2026-07-20, fifth session)

- **Details enrichment first** (all surfaces, not web-specific): `PlannerDetails.GetLines` now
  appends the full catalog record for the selected target - object type + constellation (friendly
  names), V mag, surface brightness (mag/arcsec^2), B-V, and size via
  `ICelestialObjectDB.TryGetShape` (Stellarium-parity for the IC 1297 style panel).
  `SkyMapInfoPanelData` carries `SurfaceBrightness` into the atlas info panel + F3 search line.
  Pinned by `PlannerDetailsTests`.
- **Selectable DOM text over the canvas** (DIR.Lib 6.12 + WebGl.Renderer 1.6): the browser renders
  the planner details panel's text as REAL selectable DOM spans instead of rastered glyphs. Seam:
  `PixelWidgetBase.DrawSelectableText` registers a `SelectableTextRegion` per frame (zero-copy
  `CollectionsMarshal.AsSpan` view over the frame list, mirroring the clickable tracker's
  lifecycle - and kept OUT of it so text never shadows click hit-testing);
  `Renderer.HostRendersSelectableText = true` (set once in `Planner.razor`) makes the widget skip
  the glyph raster so the DOM copy is the only text on screen. `CanvasTextLayer` (WebGl.Renderer)
  is the retained span layer: pure Blazor, no JS interop; pointer-events:none container with
  pointer-events:auto runs so canvas drags pass through everywhere except over text; Near/Center/Far
  -> flex mapping; invariant-culture inline styles. Host sync (`SyncSelectableTextLayer`)
  double-buffers two run lists and only calls StateHasChanged when the runs actually changed, so
  pointer-move repaints cost no Blazor re-render. An `@font-face` for DejaVu Sans points at the
  SAME ttf the glyph atlas fetches (browser reuses the HTTP-cached bytes) so DOM text matches
  canvas text metrics. Desktop GUI/TUI stay byte-identical (flag default-off: DrawSelectableText
  rasters exactly like DrawText). Deliberately NOT used for high-churn scene labels (sky-map
  star/constellation names) - stable info/detail panels only.
- **Fullscreen (the F11 finding)**: plain F11 is browser-reserved and unobservable by the page (no
  event, no API) - its viewport resize is already handled by the ResizeObserver like any window
  resize, which is why F11 "works" but can't be intercepted or improved. For a real edge-to-edge
  mode the toolbar gains a fullscreen button -> `WebGlCanvas.ToggleFullscreenAsync()` ->
  Fullscreen API on the canvas's PARENT (`.canvas-host`), so DOM overlays (text layer, text input)
  stay anchored and the UA's :fullscreen object-fit letterboxing of a bare canvas never applies;
  an attach()-installed `fullscreenchange` listener re-measures immediately (no stale frame while
  the ResizeObserver waits for its next rAF tick).
- **Console follow-up idea** (from the same seam, deferred): a terminal host can walk the same
  `SelectableTextRegions` to register native drag-select / double-click word-select + OSC-52
  auto-yank in Console.Lib.

## Portrait reflow round (2026-07-20, sixth session)

The iPhone-portrait finding (chart squashed beside the fixed 330-unit list) root-caused NOT to
Blazor/web but to `PlannerTab`'s landscape-only top-level layout - the same squash reproduces in a
portrait-resized desktop SDL window. Fixed once in the shared widget, so GUI + web + any host get it:

- **DIR.Lib 6.14 layout primitives** (built for this, generic to every consumer - tianwen, chess,
  PTV): `Sizing.Star(weight, min, max)` clamps with iterative-freeze redistribution (a min-clamped
  Star overflows visibly instead of starving to zero - the negative-width bug class chess hit;
  a max-clamped Star's surplus flows to its siblings), `.CollapseBelow(u)` (a Stack drops a child
  arranged under its threshold and redistributes - the declarative form of chess's manual
  "history strip only if >= min height" gate), and `Node.Wrap` / `Builder.WrapH/WrapV` flow
  containers (toolbar/chip-row wrapping; Auto-height reflows as the container narrows).
- **`PlannerTab.BuildFrameLayout`**: the top-level frame migrated from `PixelLayout` cursor docks to
  a `Layout.Builder` tree branched on the content rect's aspect (immediate mode: the tree rebuilds
  every frame, so the "media query" is a C# `if`). Landscape keeps the shipped geometry (left list -
  now capped at 42% width so tiny windows can't starve the chart - bottom-right details, chart
  fill). Portrait stacks: full-width chart at natural aspect (`min(0.72 x W, 0.45 x H)`), a compact
  details strip under it (max-clamped star, `CollapseBelow(48)` when squeezed), target list fills
  the rest (min-clamped). Region rects come off the arranged tree via keyed `Fill` leaves - and the
  frame tree is now visible to the DEBUG inspector's `describe_layout`.
- **`PlannerDetails.GetLines(maxLines:)` line budget**: portrait's compact strip sheds lines
  least-important-first (size, photometry, alias, type/constellation, rating, imaging, coords - the
  name never drops) instead of cramming all 8 into unreadable rows. Content selection, not truncation.
- **Tests** (`PlannerTabLayoutTests`, the chess `PixelGameDisplayLayoutTests` pattern): arranged-rect
  assertions at 1600x1000 / 600x400 / 390x844 (iPhone 12 Pro logical) / 780x1688@2x / 200x260
  (collapse case), plus an offline `RgbaImageRenderer` pixel render on both orientations asserting
  <2% of a magenta sentinel prefill survives (catches the zero-width-region-paints-nothing class);
  PNGs dumped beside the test binary for eyeballing. `PlannerDetailsTests` pins the shed order.
- **Toolbar on a phone (#1818 item 1)**: the HTML toolbar (`Planner.razor`, `app.css`) was a loose
  column at 390 px, a fifth of the screen. Under 600 px it is ONE row: Lat/Lon a compact pair (their
  labels hidden, placeholders and `aria-label` name them), Recompute and Locate icon buttons (titles
  name them), the verdict word shrunk to a dot in the verdict's colour (its label is the dot's title). Desktop width is
  unchanged. `PlannerToolbarPhoneTests` measures the toolbar's height and the Lat/Lon boxes at 390x844.
- **Not yet**: list fling/momentum scrolling on touch (named cost, shared-code addable).

## Sky-atlas interactions round (2026-07-20, seventh session)

The atlas shipped with stars + lines + F3 search but no object overlay and no way to select/pin from
the map (the click-select + pin/view signals had no subscriber on web, and `RenderObjectOverlay` was
the no-op base). All three now work on web, built by SHARING the desktop logic, not copying it:

- **Object overlay ([O] catalog markers + [D] dark nebulae + pinned landmarks)**: new shared
  `SkyMapTab.RenderObjectOverlayPrimitive` (base partial `SkyMapTab.ObjectOverlay.cs`) draws the
  overlay with the surface-agnostic `DrawLine`/`DrawCircle`/`DrawText` primitives over the SAME shared
  `OverlayEngine` gather/project/place-labels the desktop GPU path uses, only the rasterisation
  differs (CPU primitives vs the Vulkan instanced-ellipse pipeline, which WebGL has no analogue for; a
  hand-maintained mirror exactly like `TryDrawShapeMarker` mirrors the GPU selection ellipse). Ellipses
  are traced via `OverlayEngine.ComputeEllipseScreenAxes` (true sky PA, from the candidate, the
  projected `OverlayItem` drops PA), stars as crosses, labels via `PlaceMapLabels` (since 2026-12-28). Candidate
  gather is cached on a quantized-centre/FOV/layer/pins key (synchronous, single-threaded WASM has no
  background thread, so unlike VkSkyMapTab's async gather it walks inline, but only on a meaningful view
  change; panning within a cell just re-projects). `WebSkyMapTab` overrides `RenderObjectOverlay` to
  call it; TUI + GUI unchanged (base virtual stays no-op, VkSkyMapTab keeps its GPU override).
- **Click + Ctrl-click select**: `SkyMapClickSelectSignal` (posted by `TryEmitClickSelect` on map
  mouse-up + by planet/comet label clicks, carrying the Ctrl modifier the web already plumbs through
  `RememberMouseDown`) now has a web subscriber. The desktop handler's projection/pinned-set boilerplate
  was EXTRACTED to the shared `SkyMapSearchActions.SelectAtScreenPoint` (derives ppr/centre from
  `SkyMapState.LastContentRect` + `CurrentViewMatrix`, preferPointSource from the modifier), both
  `AppSignalHandler` (desktop, rewired, verified unchanged) and `Planner.razor` call the one path. Ctrl
  picks a star under an enclosing DSO ellipse. Populates `State.Search.InfoPanel`.
- **Pin from atlas + view-in-planner**: `Planner.razor`'s new `WireSkyMapInteractions` subscribes
  `SkyMapPinObjectSignal` (`PlannerActions.TogglePinFromExternal` + re-posted `SavePlannerSessionSignal`,
  drained in the same pump), `ViewInPlannerSignal` (`CommitSuggestion` + select + a DEFERRED
  `InvokeAsync(SwitchView)`: SwitchView navigates -> re-enters the pump otherwise), and
  `SkyMapSlewToObjectSignal` (no browser mount -> a status note, not a dead button). The info panel with
  its Pin / View in Planner / Goto buttons is drawn by the shared `DrawInfoPanel`, so once a click
  populates `InfoPanel` the buttons are already live; the only gap was the missing subscribers.
- **Tests**: `SkyMapSearchActionsTests.SelectAtScreenPoint_DerivesViewportAndCtrlFromState` pins the
  extracted helper (nebula vs Ctrl-star pick via `LastContentRect`); `SkyMapObjectOverlayRenderTests`
  offline-renders the primitive overlay over the Sagittarius Milky Way on the CPU `RgbaImageRenderer`
  and diffs overlay-off vs overlay-on (the diff IS the overlay footprint), PNG dumped for eyeballing.
- **Fourth GuiEventHandlerBase-invisible-to-web incident** (after divider drag, TextInputInteraction,
  planner search): the sky-map signal subscribers lived only in the desktop-only `AppSignalHandler`.
  Resolved by the same rule; extract the pure body to a shared helper, re-wire on web.
- **Still deferred on web**: mount reticle, schedule-target markers, NCP/SCP/Zenith fixed-point
  clickable markers, Milky Way texture (all `RenderMountOverlay`/`RenderFixedPointMarkers`/etc. no-op
  overrides; no device layer / cosmetic); the sky-flat sky-map group-frame rendering.

## A quantized cache key must not derive its grid from a continuous input (2026-08, from CLAUDE.md)

The object-overlay candidate cache exists twice -- `SkyMapTab.BuildOverlayKey` (CPU/browser) and the
`OverlayGatherKey` of `VkSkyMapTab` (desktop GPU), hand-maintained mirrors -- and **both** quantized
the view centre into `FOV/8` cells using the **raw** FOV while separately bucketing the FOV itself
into ~10% steps. So during a zoom the grid rescaled continuously and the rounded centre moved on
**every event** even with the centre held perfectly still: the "quantization" quantized nothing, and
the FOV bucketing right beside it bought nothing. Take the step from the **bucketed** value.

- **Measured, CPU path, a 60->30 degree pinch with a fixed centre: 69 gathers against 8.** A pure pan
  of 1.4h of RA costs 3. That asymmetry is the tell -- the cache was designed for pan, tested by
  panning, and a *zoom* is what broke it.
- **It presented completely differently on each path, which is why one is easy to miss.** The browser
  gathers inline, so it stalled frames (touchmove p95 91 ms, max 246 ms, 91% of the busy time of the
  main thread inside move handling). The desktop gathers on a background task and keeps drawing the
  last-good list, so it showed as no jank at all -- just a 60-170 ms catalog walk re-running forever
  without settling, which is precisely the "slow gather -> the view had already moved -> cache miss ->
  slow gather" loop that async design was introduced to escape.
- **Assert the gather COUNT, never the output.** A stale-keyed rebuild draws the byte-identical frame,
  so nothing observable -- pixels included -- separates a cache that holds from one that misses per
  event. Hence `SkyMapTab.PrimOverlayGathers`, the same reasoning as
  `SkyMapState.PlanetCacheRebuilds`.
- **A bound like `gathers <= 12` passes on `gathers == 0`.** `ShowObjectOverlay` is **off by default**,
  so the first version of the E2E turned nothing on, measured nothing, and passed with the fix
  reverted. Any such test needs `gathers > 0` beside the bound, and must be seen to FAIL with the fix
  removed.
- **A burst test must dispatch its events inside ONE JS task** (`CanvasGestures.TrackpadPinchAsync`
  with `burst: true`), or the browser paints between them and the assertion becomes timing-dependent.
  The paced variant (`burst: false`) is the opposite tool: it is what lets per-repaint work like this
  gather be measured at all, since a burst collapses it to a single repaint and hides it.

## A kept layout's key is not nested in a generic widget (2026-11-30, #2598)

**The deployed site trapped in the WebAssembly runtime ("function signature mismatch") the first time
the object panel was drawn**, so the Sky Atlas stayed on "Loading star catalog..." for good: the
runtime was dead, and no `catch` or `finally` in the app could run to take the overlay down. An atlas
opened with nothing selected loaded its stars; a link with an object in it, or the first object
selected, killed the app. It was served from at least the deploy of 2026-11-29 (the oldest whose files
could still be downloaded) to the fix, and every deploy went green, because nothing in the deploy
opened the atlas and the trap happens only on the AOT build the deploy makes.

- **The cause, named on a publish built like the deploy's with the function names kept**
  (`-p:WasmNativeStrip=false -p:WasmEmitSymbolMap=true`): the trapping frame was
  `SkyMapTab<TSurface>.ObjectPanelKey.Equals`, called from the interpreter through a
  `gsharedvt_out` wrapper. A struct nested in a generic class is itself generic over that class's
  parameters, so the panel's `KeptLayout<ObjectPanelKey>` was a generic instantiation over a struct
  shared over every reference-type surface; Mono's AOT left it to the interpreter, and the wrapper the
  interpreter called the compiled `Equals` through had another signature than the method. The key
  (a large struct of structs, strings and floats, added by #2526 and kept by #2535) uses nothing of
  `TSurface`.
- **The fix: the key and its button states are top-level types** (`ObjectPanelKey.cs`), so the kept
  layout is a closed instantiation the AOT compiler compiles directly. The same publish, with the
  object selected, then built the star buffer in 7.9 s with no error. The other kept-layout keys nested in a generic widget
  (`SkyMapTab.LayerPaletteKey`, `SkyMapTab.InfoStripKey`) did not trap and were left where they are;
  a new one goes at the top level.
- **The deploy now opens the atlas before it serves the site** (`DeployedAtlasSmokeTests`, run by
  `pages.yml` on the published folder): the star buffer must be built and the page must show no runtime
  death (a console error naming a trap, a page error, or a failed or 4xx/5xx same-origin request; other console
  errors are printed, not counted), with an object selected and without. A failure prints the browser's console, and on a build
  that keeps the names, the trap's stack names the call.
- **The page says when the runtime dies** (`index.html`, outside the runtime): a
  `WebAssembly.RuntimeError` replaces the loading overlay's text with what happened and shows the error
  banner with it (`RuntimeDeathIsSaidTests`).
- **Whether the Node.Lib 1.3 bump of #2591 was to blame, measured: it was not.** Node.Lib is not in the
  site at all, and the native runtime of the deploy before #2591 is byte-identical to the one after it
  apart from twelve assembly ids; that earlier deploy traps the same way.

## A browser without its WebAssembly compiler is told so (2026-12-01)

**The owner's Edge on the development machine took 46 s to draw a sky link**: the catalog in 20 s and
tonight's best in 26 s, where the same machine in a fresh Edge profile took 1.3 s and 1.8 s. The site was
fine. Edge's "Enhance your security on the web" was on in that profile, and with it Edge runs WebAssembly
on an interpreter (on its Balanced level it applies to sites you rarely visit, which is why the owner's
Surface was quick). Reproduced headless, `--js-flags=--wasm-jitless` on a fresh profile: catalog 12.6 s,
tonight's best 24.7 s, autocomplete 4.0 s, Milky Way 4.5 s, against 1.3, 1.8, 0.24 and 0.9 s with the
compiler. Plain `--jitless` removes WebAssembly altogether, so it does not reproduce this. A warm cache
cannot explain the difference: the planner's costs are computed, never fetched (`PlannerRecomputeCostProbe`).
No page can switch the compiler back on, so two things changed.

- **A sky link draws the sky before tonight's best is worked out.** The boot used to await the catalog
  and the plan together before its first paint, so a sky link showed a blank canvas for both. It now reads
  the catalog (`ReadCatalogForSiteAsync`, which also puts the site into the state: the sky's interactions
  read it), paints the sky, and then works out the list (`ComputePlanAsync`). The loading hint beside the
  chips stays up until the list has landed (its text says which step), so its going away still means the
  page is loaded, which the E2E suite waits on; `_busy` holds Recompute, Locate and a date change until
  then. The planner view still waits for the list, which is its first picture. The site's time zone needs
  only the site and the date, so the same first half resolves it (`ResolveSiteTimeZone`) and the first sky
  frame shows local time; the plan resolves it again once the night window has moved the date. Dusk and Dawn
  in the time menu stay disabled on that first frame ("The night is not computed yet"): they need the night
  window, which only the plan computes. The boot logs `sky first frame presented` after that frame, and the deploy's smoke test
  checks that line comes before tonight's best on the published build (the geometry line would not do: any
  queued repaint builds the geometry).
- **Edge is told when its load was three times what the computer should take.** No browser says whether
  its compiler is on. A check of its own was written first and dropped at the owner's word (no busy loop on
  a visitor's machine): a WebAssembly loop timed against a built-in sort for 20 ms separated the two cleanly
  (ratio 118 to 142 compiled, 3.2 to 3.5 interpreted) but spun on every load. The owner's terms instead:
  judge the work the page does anyway, and spend under a millisecond on anything else. So the AOT build
  (`JudgeTheCatalogLoadAsync`, once) sets its catalog load against what this computer should take: one sort
  of 4096 numbers (`index.html`'s `tianwenReferenceSortMs`), a builtin that runs at the same speed with the
  compiler on or off: 0.2 to 0.5 ms in Edge compiled, with `--wasm-jitless` and with `--jitless
  --wasm-jitless` (JavaScript off its JIT too, the closest headless stand-in for enhanced security), and in
  Chromium, five or six loads each. One sort keeps within the owner's word (under a millisecond); a reading
  of 1 ms or more is a stall and is taken again, up to three, the least counting, since a stall only
  lengthens a reading and a lengthened one would make the load look as expected. **The span
  timed carries no download.** The published build fetches `data/` (2.32 MB, 22 requests), so the load is
  timed only once `HttpDataFiles.WhenFetchedAsync` says every file is in: it is decoding and building the
  catalog, and a slow link is not read as a slow browser. The numbers below were taken on localhost, where
  the download was nothing; the sort reading in an Edge with enhanced security is still to be taken from the
  console line in the owner's own browser. `CatalogLoadPerReferenceSort` is the compiled load in such
  sorts: on two local AOT publishes (before and after the review round), twelve compiled loads in Edge and
  Chromium read 1950 to 3700 (median about 2600), and it is set at 3000, leaning toward not alarming, so
  they judge 0.6 to 1.2 times; three times or more is slow, and Edge interpreting the same builds (catalog
  12.3 to 16.2 s) judged 10.3 to 18 times and was shown the notice. On the final build every load presented
  its first sky frame before tonight's best, and the interpreting Edge showed its sky 21.5 s before its list
  landed. The site zone's lookup before that frame sits inside the 0.09 s (compiled) and 0.83 s
  (interpreting) between the judgement and the frame's start, with the deep link's object. Every browser
  judges and logs it (`[tianwen-web] catalog load ... as expected`); only Edge is shown the notice, whose
  setting it names (`tianwenShowSlowBrowserNotice(seconds, times)`): a fixed surface over the foot of the
  page with the measured time, the multiple and where the exception goes, dismissed for good in that
  browser by its ✕. Only the AOT build judges (`WASM_AOT`, defined by `RunAOTCompilation`): the
  interpreted dev build takes about 23 s in any browser.
- **A browser with no WebAssembly at all is told the site cannot run**, by `index.html` asking whether
  `WebAssembly` exists: .NET cannot start there to say it.
- Tests: `SlowBrowserNoticeTests` (no WebAssembly; the notice's text, Edge only and its dismissal, with
  Chromium saying it is Edge; Edge interpreting the published AOT build, which runs where Edge is and needs
  a published folder), and the deploy's `DeployedAtlasSmokeTests`, which also checks that the runner's
  browser judges its load "as expected" and shows no notice: a false alarm there would greet every visitor.
  `SlowBrowserNoticeCaptureProbe` captures the notice at three widths.

## What a returning visitor waits for (2027-01-01)

The owner timed repeated visits and asked why a few requests still miss the cache, and why the catalogue is slow when it
should be in IndexedDB already.

**What is kept where.** Only the star tiles are in IndexedDB (decompressed, [web-tycho2.md](web-tycho2.md)). The site, the
pins and last visit's candidates are in localStorage. Everything else is in the browser's HTTP cache, and .NET's own file
system in a page is memory, gone with the page. So the deep-sky catalogue is files in the HTTP cache, a millisecond or two
each, and its time is decoding them and building the catalogue in memory, at every load.

**A page has one thread, so the console's lines are mostly waiting.** "Fetched in 350 ms" was 3 ms of fetching and the rest
waiting for the thread. What holds the thread shows only in a CPU profile, and a profile has names only from a build
published with `-p:WasmNativeStrip=false`. That is where the largest item came from, which no line mentioned:

| Work in one warm load of the atlas, ms (mean of two profiles, both builds side by side) | before | after |
|---|---|---|
| the night calendar's month | 2340 | 430 |
| the list the search completes from | 850 | 530, in parts |
| the catalogue, from its files to ready | 800 | 650 |
| of that, the star cross-references | 250 | 1 |
| the sky's first picture | 600 | 480 |
| the comets | 320 | 130 |
| the star tiles of the view, read and keyed | 270 | 170 |
| everything the page's thread did | 7600 | 4800 |

Without the profiler, both builds loaded side by side on the desktop, medians of four: the stars are in after 4.0 s
instead of 7.4 s, and the longest standstill is 0.9 s (the catalogue and the first picture) instead of 2.4 s (the calendar).
The first picture comes after 2.8 s instead of 3.0 s: about a second of it is .NET starting, and nothing in it is waiting.

- **The night calendar summarised its whole month on the way in**: for each of 42 nights it asked every ten minutes
  whether the Moon is up, and each answer summed the Earth's whole orbit series three times. The Moon's altitude cannot
  change faster than the sky turns (`NightSummary.MoonFastestDegreesPerHour`), so a Moon 30 degrees up is not asked for
  again for two hours; the Earth's place is worked out once an instant (`VSOP87a.GetBodyAndEarth`); sunrise and every
  twilight read the Sun at the same hours of the same day (`HourlyAltitudes`, kept by `Transform`). Every answer is the
  one it was (`NightSummaryTests`, `TransformTests`). Every host gains; in a page the month also yields between nights.
- **The star cross-references were decompressed at every load**, in this build alone: the desktop's had them expanded
  since 2026-08-31. Now every build embeds them expanded, a record is read when its star is asked for, and the phase is
  called `tycho2-cross-ref-join:packed` if a build ever unpacks them again, which the deploy's smoke test looks for.
- **The search list was made before the sky's first picture and sorted twice more** before the stars were in, without the
  comets and with them. It is made once, after the stars, or when somebody types first; the comets and the showers are
  merged into the catalogue's sorted list (`SortedNames`), not sorted together with it. And it is made in parts that give
  the thread back (`PrepareAutoCompleteListAsync`), for in one piece it was the longest standstill left, just when the
  stars had come and somebody drags the sky.
- **The sky's first picture walked every object of the catalogue** to pick the 9,000 bright stars, and built the set of
  all indices for it. It takes them by their numbers.
- **The comets were written to a file that dies with the page** (`IExternal.AppDataIsKept`).
- **The star tiles were read one by one**, now eight at a time.
- **The page waited for the browser's position** (up to ten seconds) before it read the catalogue, with the last site in
  hand. The position is asked for and not waited for; one that is another place is applied when it comes.

**GitHub Pages and its ten minutes.** It sends `max-age=600` with every file and no header of ours. Past that the browser
asks about each file again, and was sent about half of them anew: a deploy lies on two sets of servers that give an
unchanged file two different ETags (their timestamps differ by seconds), and whichever one refreshes the CDN's copy decides.
Measured on the site, eleven minutes after the first load: 55 of 116 files sent again, 10.6 MB, and the catalogue ready
3.4 s later than with everything kept. So the page says itself what may be kept:

- **A file named by its content is taken from the cache whatever its age** (`force-cache`): the boot files in
  `index.html`'s `loadBootResource`, the sky's data files through `ContentNamedFilesHandler`. An answer that is not OK is
  asked for again past the cache, or a 404 from the minute of a deploy would be kept for good. The smoke test checks it.
  With that, the same visit eleven minutes later was sent 16 files on the site, 3.0 MB, and had its stars after 4.9 s. The
  Milky Way's and the planets' pictures were 2.6 MB of it, so they have such names as well: `data/index.txt` lists them with
  `when-asked`, and they are fetched as the atlas first opens, not with the catalogue (`HttpDataFiles`). The drawing library
  loads a picture with a fetch of its own, which cannot be told to trust the cache, so the page fetches the Milky Way and
  hands it an address (`tianwenKeptFile` in `index.html`). What is still asked about are the page and what it names without a
  hash: fonts, a few scripts, the comets.
- **What the boot asks for one after the other is asked for at once**: scripts, fonts and the data index by the links
  after the import map in `index.html`, the drawing library's three scripts by the program as it starts (`WebGlScripts`),
  because their address carries the library's version. Each was a round trip of its own behind the one before. A link
  with another address than the import's fetches the file twice and gains nothing; the smoke test looks for that.

What the two are worth, with the work saved above, against a local server that behaves as GitHub's (HTTP/2, 250 ms an
answer, 50 Mbit/s, half the ETags changed): the sky's first picture comes after 3.1 s instead of 8.0 s and its stars after
4.6 s instead of 12.4 s, with 3 to 4 MB sent instead of 23 to 25 MB. (The builds measured have the function names in them,
which the site's has not, so the megabytes are larger there than on the site.)

**Cloudflare changes nothing here as the domain is set up** (`cloud-ops`, `sharpastro.app/README.md`): the records are "DNS
only", so a visitor reaches GitHub directly and Cloudflare caches nothing. Hosting the files there would bring headers of our
own, ETags that are a hash of the file, and a better compression than gzip (the boot files are 20.7 MB as GitHub sends them
and 16.3 MB as the Brotli files the publish makes). Two files are over its 25 MiB a file, and neither has to be:

- `tyc2.bin.lz` (28.8 MiB) is only the fallback for the 166 tiles, which are the same bytes, so it can go.
- `dotnet.native.wasm` (29.4 MiB) is one module and cannot be linked in two, but it need not be fetched as it is: the
  publish already makes a `.gz` of it, 10.5 MB, and `loadBootResource` can hand the runtime
  `new Response(answer.body.pipeThrough(new DecompressionStream("gzip")), ...)` with the type `application/wasm`, which it
  compiles as it arrives. Two halves joined in a `ReadableStream` work as well. Both were tried on a published build, with
  the integrity check, five warm loads each: the program began after 1.0 s and 1.1 s, and after 1.1 s with the file whole.

Not done: the move is the owner's to decide. Serving `/tianwen/` alone from there needs the domain's records to go through
the proxy (a Worker's route does), which `cloud-ops` avoids for the sake of GitHub's certificate. An address of its own
needs neither, Cloudflare makes its certificate itself, but there a visitor's pins and star tiles start afresh.

**To measure it again**: publish with `-p:RunAOTCompilation=true -p:WasmNativeStrip=false`, and load it in a Chromium over the
DevTools protocol, once cold and then warm in the same profile. Ten minutes later is another case than at once: a server with
a short `max-age` and changing ETags shows it, over HTTP/2, and with a certificate the browser trusts, since Chromium keeps
nothing from one it does not. The browser's own list of long tasks says when the page stands still; the console's lines do not.

**Still the longest after this**, for whoever goes on: the catalogue's other phases (the console names them: the NGC list,
the HD to HIP snapshot, the check of the SIMBAD snapshot against its 15 inputs), and the first picture's letters, whose
outlines are turned into distance fields at every visit (`SdfFontAtlas`, DIR.Lib).

## llms.txt, what an agent reads instead of the page (2026-12-16)

The site is one canvas, so a coding agent or a chat assistant that fetches it gets an empty shell. `wwwroot/llms.txt`
(<https://llmstxt.org>) is what it reads instead: what TianWen is, the package ids, how to link into the atlas, and the
raw markdown of the documents worth reading. It is written by hand and deploys with the site. `index.html` names it
twice: with `<link rel="describedby">`, and with a plain link in a `<noscript>`, because a fetcher that turns HTML into
text drops the first and keeps the second.

- **It repeats the atlas link's parameters for a reader with no source.** `SkyAtlasLink` defines them; a change there is
  a change here, above all that `ra` is in degrees.
- The org site's `llms.txt` (`SharpAstro/sharpastro.github.io`) lists the libraries and links this one. A package id
  or a program renamed here is an edit in both.

## Related research plans

- [web-tycho2.md](web-tycho2.md): the concrete implementation plan for full Tycho-2 in the atlas
  (the "data source swap" the deferred item below promises), phased P1 lazy-fetch+serial-decode →
  P2 wasm-threads parallel decode → P3 IndexedDB cache → P4 tiling.
- [web-multithreading.md](web-multithreading.md): real browser parallelism (wasm-threads / Web
  Workers / second-runtime), the GitHub-Pages COOP/COEP wall, and the "do we still need Blazor"
  question. Verdict: AOT already fixed the freeze; build none now (except the tyc2 parallel-decode
  consumer in web-tycho2).
- [web-webgpu.md](web-webgpu.md): a WebGPU render backend + shader reuse (GLSL→WGSL) + GPU compute
  to parallelize the sweep without the SharedArrayBuffer wall. Verdict: defer until interactive
  re-scoring (or a heavier GPU workload) justifies it.

## Deferred

Tracked by #906.

- Full Tycho-2 catalog in the browser. The render pipeline is **ready**; the instanced
  `DrawInstanced` path renders 2.5M stars fine (WebGL2; the desktop Vulkan proves the scale), so
  this is a data + payload change, not a code change. But it's a **data-delivery problem, not a
  compute/GPU one** (evaluated 2026-07-18 in [web-multithreading.md](web-multithreading.md) +
  [web-webgpu.md](web-webgpu.md)): the ~30 MB payload is the real blocker (untouched by threads or
  WebGPU); the lzip decompress is parallel across members (Lzip.Lib `LzipDecoder` `Parallel.For`) but
  only speeds up under **wasm-threads** + a **multi-member bake** (`LzipOptions.MemberSize`); a
  ready-made wasm-threads consumer, zero new code (GPU compute is still the wrong tool: LZMA is
  sequential-within-member). Payload levers: lazy fetch (on atlas open / zoom past HR density) /
  decoded IndexedDB snapshot / spatial tiling.
- Milky Way texture underlay (needs the general texture path from P2; cosmetic).
- FITS viewer / Planetary / Guider preview (image-raster GPU pipeline, no WebGl.Renderer analog).
- Equipment / Session / LiveSession tabs in the browser (portable but device-control-oriented,
  no value without a device layer).
- IndexedDB-backed profile storage (v1 uses manual site entry + localStorage pins).

## Open items

None left. What #907 tracked:

- **JPL sends no CORS headers**, so the deploy bakes its answers and the page fetches those ("Infra adapters").
- **The payload, measured on the site on 2027-01-01.** A first visit that opens on the atlas downloads 35.7 MB in 166
  requests: 20.7 MB of boot files (74 of them, 49.2 MB unpacked; `dotnet.native.wasm` is 10.3 MB of it and
  `TianWen.Lib.wasm` 5.3 MB), 9.4 MB of star tiles for the view, 2.3 MB of catalogues, 2.3 MB for the Milky Way and 1 MB
  of everything else. What a later visit downloads is under "What a returning visitor waits for".
- The plan is in `docs/plans/summary.md`.
