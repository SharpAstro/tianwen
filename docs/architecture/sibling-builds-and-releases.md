# Sibling builds, CPM, the web projects in CI, and releasing

The reasoning behind the build wiring TianWen shares with its SharpAstro siblings. `CLAUDE.md` keeps
the rules and the sibling table; this file keeps the history that explains them. The org-wide
mechanism itself is documented once, in the org root's `.github` clone (`../.github/CLAUDE.md`
"Versioning" + `../.github/docs/dotnet-ci-pattern.md`), NOT here and not in this repo's own
`.github/`.

## Central package management: no opt-outs left, in `src/` OR `tools/`

**A new one needs a real technical justification, not "this project is not in the solution".**
`TianWen.UI.Web` + `.E2E` were the two opt-outs and each drifted exactly as you would expect: a
sibling-family bump sweeping `Directory.Packages.props` cannot see an inline pin, so WebGl.Renderer sat
two minors behind and became the last consumer on DIR.Lib 7.0 after the rest moved to 7.4 (the graph
then unified DIR.Lib by highest-version rather than by intent), and `Microsoft.NET.Test.Sdk` sat at
18.6.0 inline against 18.3.0 centrally.

**Being outside a solution never had any bearing on CPM**, which resolves by walking directories, so
the opt-out bought nothing.

**2026-09-16: `Directory.Packages.props` moved from `src/` to the repo root, and `tools/` came under it.**
The heading above said `src/` because that is as far as the file reached, and the same drift the section
describes then happened one directory over: `tools/lavapipe-repro` pinned `SdlVulkan.Renderer 7.37.*`
inline while the central pin beside it read `7.38.*`, and the sibling-family sweep could not see it --
"a version the sweep cannot see is a version that drifts", for the third time now. `tools/BakeShaders`
had the same shape with `Vortice.ShaderCompiler`. Both are versionless now and both versions are central.
The move costs four `Directory.Packages.props` path references in the workflows (three
`cache-dependency-path`, one `pages.yml` path filter); CPM itself needed no change, since it resolves by
walking directories. SdlVulkan.Renderer did exactly this in `81f7a78` for the same reason.

## The `UseLocalSiblings` gate, and the two ways it drifts

**A sibling gated on the switch must also be in that property's own `Exists(...)` list.**
WebGl.Renderer was gated but absent from the list, so a box with every *other* sibling cloned resolved
it to `true` and aimed a `ProjectReference` at a path that was not there.

`QHYCCD.SDK` (`../QHYCCD.SDK/QHYCCD.SDK.csproj`) and `FITS.Lib`
(`../FITS.Lib/CSharpFITS/CSharpFITS.csproj`) used to be outliers (the latter via a separate
`UseLocalFitsLib` switch) and were folded into the one switch; **there is no per-library switch
anymore.** Trade-off: a missing checkout of *any* listed sibling flips the whole set back to packages
(all-or-nothing), which is fine on a dev box that has them all.

**`open-vs.ps1` generates `TianWen.local.slnx`** at the repo root (gitignored) by re-rooting
`src/TianWen.slnx` and appending a `/Siblings/` folder, so Go To Definition lands in sibling *source*.
Its project list **must** contain every project of the `UseLocalSiblings` `Exists(...)` conjunction, and
`LocalSiblingsListsTests` enforces that direction (gate subset of script). The gaps left: the script may list
more than the gate, and an entry whose project no longer exists on disk is not checked. The list had drifted to
`../StbImageSharp` for all seven codec projects (that repo is `../Codecs` now) and was missing three others. A
generated solution with unresolvable entries loads with them silently unloaded rather than failing, so touch
one file and re-read the other.

**After a rebase, a build failure in sibling code is usually the SIBLING, not the rebase.** A local
build compiles against whatever each clone has checked out, so main moving to a newer sibling API
fails here as a missing member even though the tianwen side merged cleanly. Seen twice: `Codecs` 13
commits behind with `DIR.Lib` parked on a feature branch that predated the palette main needed
(2026-09-12), and the DIR.Lib 10 APIs after #292 (2026-09-17). The fix is to fast-forward or switch
the siblings to their mains, never `-p:UseLocalSiblings=false`, which builds against published
packages and hides whether the local sources agree.

**A Debug build against packages references the `.Debug` twins, so a plane has the inspector.** When
`Configuration` is Debug and `UseLocalSiblings` is not true (a worktree or flight plane, where the siblings are
not found), every project that references DIR.Lib, Console.Lib or SdlVulkan.Renderer as a package references
`DIR.Lib.Debug`, `Console.Lib.Debug` and `SdlVulkan.Renderer.Debug` instead and defines
`SIBLING_DEBUG_INSPECTORS`; `TianWen.UI.Web` is excepted. Each twin is published at the MAJOR.MINOR of its plain
package, so the pins stay aligned and Release is untouched. The sibling sources still win in a normal checkout.
Proven from a plane on 2026-10-29: a Debug `tianwen-fits` started local-only was found by the sidecar's
`list_instances` and answered `press_key` unfocused ([unattended-ui-driving.md](unattended-ui-driving.md)).

## The web projects: out of the solution, in CI

**They were both out of `TianWen.slnx`, treated as one decision, and only one of them earned it.**
`TianWen.UI.Web.E2E` genuinely must stay out: it is `IsTestProject` + Playwright, so a solution-wide
`dotnet test` would sweep a suite that needs a browser and a served app. Run it explicitly:
`dotnet test TianWen.UI.Web.E2E`.

**`TianWen.UI.Web` is IN the solution as of 2026-08-31.** Its exclusion rested on the *deploy* being
heavy -- `pages.yml` is a mono AOT publish, far too heavy for the per-push loop -- but that is an
argument about `publish`, not about `build`. A plain solution build compiles it interpreted, with no
AOT. Where the `wasm-tools` workload is not installed, as in CI, it does not relink either and needs no
workload; measured cost is **+4 s on a no-op incremental build** (5.1 s -> 9.1 s).

**Where `wasm-tools` is installed, a plain build links with emcc too**, because the project sets
`InvariantGlobalization`. The emscripten packs bring their own Node, which refuses options meant for the
machine's Node: a machine that sets `NODE_OPTIONS=--use-system-ca` failed there, with node returning 9
and then `MSB3073` from `BrowserWasmApp.targets` (#2906). The web project therefore blanks
`NODE_OPTIONS` for the emscripten steps only, with an `EmscriptenEnvVars` item; the machine's variable is
left as it is. CI has no workload, so no build there would see that item go, and
`EmscriptenNodeOptionsTests` guards it. A second build skips the link as up to date, so a check of it
needs `--no-incremental -p:BuildProjectReferences=false`.

What that buys is the failure it now catches. The web host consumes `TianWen.UI.Abstractions` from
`.razor` files, and those sit in exactly the blind spot of both local checks: a rename sweep filtered
to `--include=*.cs` cannot see a `.razor` call site, and an out-of-solution project is not compiled by
`dotnet build`. The two overlap precisely, so `MarkSessionSaved` -> `MarkSaved` passed a clean grep AND
a clean solution build, then failed CI ~15 min later on two lines of `Planner.razor`. With the project
in the solution the same edit fails locally in 9 s, with the identical `CS1061` -- verified by
reintroducing it.

`dotnet.yml`'s extra step is therefore now E2E-only; the `Build` step covers the web app. `open-vs.ps1`
re-roots the base slnx, so the generated local solution picks it up with no change there -- which also
makes it coherent with `WebGl.Renderer`, already in that solution precisely because `TianWen.UI.Web`
consumes it.

**Being outside the solution is not a reason to be outside CI, and for a while it was treated as one.**
`dotnet.yml`'s `build` job now compiles both projects explicitly, after its artifact uploads, the QUICK
way: interpreted, no AOT, no relink (the runner has no `wasm-tools` workload), reusing the libraries the job just
built, and passing the same `-p:Version` so nothing rebuilds. That closes the hole where a change to
`TianWen.UI.Abstractions` -- or a sibling pin bump moving `WebGl.Renderer` -- broke the web host and no
PR check could say so; it surfaced only in `pages.yml`, after merge, as a broken deploy of main. It
does NOT cover the AOT leg, trimming, or anything at runtime, and it compiles `TianWen.UI.Web.E2E`
without running it.

**Keep the version properties in that step identical to the `Build` step above**: a different
`-p:Version` regenerates AssemblyInfo and turns a ~1 min incremental compile into a full rebuild of the
graph.

## Releasing a sibling: four traps the org doc does not cover

- **`DOTNET_NOLOGO: 1` must be in the workflow `env:`.** The version is captured from `dotnet msbuild
  -getProperty` stdout, so the SDK's first-run banner must not be able to land in it. Pair it with a
  shape check that *fails the run*, so a renamed or unresolvable property cannot quietly stamp every
  package as `.<run>`.
- **Release notes go in `CHANGELOG.md` at the repo root, never beside the number.** They used to live
  in the workflow's `env:` comment block, justified by the double hyphen several entries contain, which
  XML forbids inside a comment -- but that only ever ruled out the *csproj*, and markdown has neither
  problem. Nothing read them there (no `PackageReleaseNotes`, no read-back), so they were 90% of a CI
  file: DIR.Lib's `dotnet.yml` was 612 comment lines of 674. Converted for `DIR.Lib`, `Console.Lib`,
  `SdlVulkan.Renderer`, `WebGl.Renderer` and `Fonts.Lib`; newest entry first, one `## Major.Minor`
  section each.
- **A test step that rebuilds a `GeneratePackageOnBuild` project without `-p:Version` publishes a
  second, stray package.** It packs again at the csproj default `X.Y.0` into the same `bin/Release` the
  publish job globs with `**/*.nupkg`; both get pushed and `--skip-duplicate` hides it by making the
  re-push a no-op rather than an error. This cost WebGl.Renderer a stray package on every run for
  fifteen releases. Pass `--no-build` to `dotnet test` (what most repos do) or
  `-p:GeneratePackageOnBuild=false`. To audit: list a package's versions and look for a bare `X.Y.0`
  beside the run-numbered ones.
- **nuget.org serves the packages of one release minutes apart, in no order.** A restore of a floating pin that falls
  into the gap fails with NU1102 ("Unable to find package"), in whatever is being built at that moment. In tianwen's CI
  only the five jobs that build can still meet it: `ci-test-times.md`, "The shards restore nothing".

`LALR.CC` is deliberately exempt from the shared shape (tag-driven, version guarded against the pushed
`vX.Y.Z`); leave it alone.

## TianWen's own conversion to that shape (2026-08-09)

It was seven hand-edited places until then. `<VersionMajorMinor>` lives in `src/Directory.Build.props`
and everything derives: `VersionPrefix` for every project (guarded on empty so CI's `-p:Version` wins),
`AssemblyVersion` for every project as `$(VersionMajorMinor).0.0`, and CI's `VERSION_PREFIX`.
`/bump-version` edits the one line. **A version literal in a csproj or the workflow is a regression**;
delete it and let it derive.

Four things specific to this repo:

- **The read-back writes BOTH `$GITHUB_ENV` and a `build` job output**, because `$GITHUB_ENV` is
  **per-job** and five jobs here consume `VERSION_PREFIX` (`build`, `test-unit`, `test-functional`,
  `publish-apps`, `release`). The bare-step form that single-job repos use (Lzip.Lib, the reference
  implementation) would have set it for `build` only and left the rest empty, silently malforming
  `-p:Version=` and tagging a release `v.`. So `build`'s "Resolve version prefix" step exports
  `version-prefix`, and every consumer declares `needs: build` plus a job-level
  `env: VERSION_PREFIX: ${{ needs.build.outputs.version-prefix }}`, which leaves all the `run:` lines
  untouched. **A new job that builds or publishes needs both halves.** It lives in `build` rather than
  a dedicated `version` job on purpose: `build` already checks out and sets up the SDK, so a separate
  job would only serialise its own runner startup onto every push and PR.
- **It closed a latent bug.** `TianWen.Lib` sets `GeneratePackageOnBuild` but had no `VersionPrefix` of
  its own, so a local `dotnet build` packed it at the SDK default **1.0.0** while its `AssemblyVersion`
  read 6.1; there was a 43 MB `TianWen.Lib.1.0.0.nupkg` sitting in `bin/Release` to prove it. The
  shared `VersionPrefix` now covers every project.
- **The assembly version is `Major.Minor.0.0` in every project, never made from the package version.** A part of an
  assembly version ends at 65534, and the patch CI stamps is `<run><attempt>`. Until 2026-12-26 only `TianWen.Lib` and
  `TianWen.Devices.Native` set their own; the SDK made the others' from `-p:Version`, so from run 6554 on (12.0.65541) every
  build failed with CS7034, on every PR, in the merge queue and on main. The package version and the informational version
  have no such limit. What is left at 65535 is the run number alone, in the file version (`<run>.<attempt>`) and in the Store
  package's version.
- **A push to main does not test a tree its PR already tested** (#1287). `build`'s "Was this tree
  already tested on its PR" step exports `tested-on-pr`, and `test-unit` and `test-functional` skip on
  it. It is true only when the pushed tree is the tree of the merged PR's head and that PR's own CI/CD
  run passed; branches need not be up to date with main, so the step compares trees rather than
  assuming. `publish-nuget` accepts a skipped test job on that verdict alone (`!cancelled()` plus the
  result checks). A pull_request run and a `workflow_dispatch` release always test. **A new job that
  needs the test jobs owes the same condition**, or a skip on main skips it too.

## What processor an x64 program asks for (2026-12-31)

**SSE4.2, no less and no more.** `src/Directory.Build.targets` gives every project that sets `PublishAot` the set `x86-64-v2`
(`IlcInstructionSet`) where it is published for an `-x64` runtime, so the programs that travel beside another one get it as well. On a
processor without it such a program ends at its start and says "The required instruction sets are not supported by the current CPU".
CI reads out of each publish that the compiler was given that set (`packaging/check-instruction-set.sh`), because a program made for any
x64 processor works just as well and is only slower.

**Who has it:** every computer that Windows 11 runs on. Microsoft makes the same set the least that .NET 11 itself asks for on x64, and says of it: "This
guarantee is required by Windows 11 and by all x86/x64 CPUs officially supported on Windows 10. It includes all chips still officially
supported by Intel/AMD, with the last older chips having gone out of support around 2013."
([.NET 11, minimum hardware requirements](https://learn.microsoft.com/en-us/dotnet/core/compatibility/jit/11/minimum-hardware-requirements)).
The small computers people put beside a telescope have it too: the Celerons N4000, N4020, J4125 and N5105 and the N100.

**Why.** Told nothing, the ahead-of-time compiler makes a program for any x64 processor there ever was. Rounding a number down or off is then a call
of a function (3.1 ns a value instead of 0.2), and the stacker does that for every pixel of every photo. The three kinds of program
of one commit on an i7-10700, with 4 threads and no graphics card, in seconds of processor time:

| | any x64 | SSE4.2 | AVX2 |
|---|---|---|---|
| `stack`, 80 photos of 9 megapixels, drizzled | 637 | 503 | 501 |
| `stack`, 24 photos, demosaiced, aligned, outliers rejected | 447 | 423 | 390 |
| `planetary stack`, 800 frames of 480 x 480, two runs | 259, 261 | 268, 242 | 265, 238 |
| `solve`, two runs | 3.7, 3.5 | 2.3, 2.2 | 2.3, 2.2 |
| `image stats` (finds and measures the stars), two runs | 2.3, 2.0 | 0.8, 0.8 | 0.8, 0.9 |
| `image render`, two runs | 8.9, 8.4 | 6.9, 6.7 | 6.5, 7.5 |
| `image debayer --algorithm AHD`, three runs | 11.0, 10.4, 11.0 | 10.5, 10.9, 10.7 | 9.3, 9.1, 9.2 |
| `image debayer --algorithm VNG`, three runs | 0.9, 0.8, 0.8 | 0.8, 0.6, 0.7 | 0.6, 0.7, 0.5 |
| `image debayer --algorithm MHC`, three runs | 0.6, 0.5, 0.6 | 0.4, 0.4, 0.4 | 0.6, 0.4, 0.4 |
| `image flatten --backend Classical`, two runs | 2.5, 2.6 | 3.2, 2.4 | 2.7, 2.4 |

(The SSE4.2 program was also compiled with `OptimizationPreference=Speed`, which by itself brought nothing: 648 seconds for the first line.)
The stacks, the planet, the demosaiced photos and the flattened one were compared: with SSE4.2 every one is the same to the bit as before. With AVX2 the last digits of
both stacks differ.

**Why there is no second download for AVX2.** It is on top only where the AHD demosaic runs, by a seventh. That demosaic asks for fused multiply-adds, which
are one instruction with AVX2 and a function call each without it, whatever else the processor has (14 ns instead of 0.3); written without them it does not
need AVX2 for that. None of the Celerons above has AVX2, only the N100 has. Our loops over `Vector<T>` take eight values at once instead of four
as soon as a program is made for AVX2, without a second line of code, so a second download would cost one property (`x86-64-v3`) and two more
legs of `publish-apps`. Time the three kinds again when more of the stacker goes by such loops, and add it when it pays.

**A build is no measure of a released program.** What `dotnet build` makes is compiled while it runs, for all that the processor at hand can do: the first line of the
table takes such a build 493 seconds, and the program published for any x64 processor 637. So what a release costs is timed on a published program.

## The sibling table (moved verbatim from CLAUDE.md, 2026-09-12)

TianWen depends on in-house libraries published to nuget.org under the **SharpAstro** org. Their
source repos live as siblings under the same parent directory (`../`). csproj layout varies, not
every sibling uses `src/<Lib>/<Lib>.csproj`.

| Package | Source Repo | csproj path | Auto-detect |
|---------|-------------|-------------|:-----------:|
| `DIR.Lib` | `../DIR.Lib` | `src/DIR.Lib/DIR.Lib.csproj` | ✅ |
| `SdlVulkan.Renderer` | `../SdlVulkan.Renderer` | `src/SdlVulkan.Renderer/SdlVulkan.Renderer.csproj` | ✅ |
| `Console.Lib` | `../Console.Lib` | `src/Console.Lib/Console.Lib.csproj` | ✅ |
| `SharpAstro.FITS` | `../FITS.Lib` | `CSharpFITS/CSharpFITS.csproj` (package was `FITS.Lib` up to 6.4) | ✅ |
| `FC.SDK`, `FC.SDK.Raw` | `../FC.SDK` | `src/FC.SDK/FC.SDK.csproj`, `src/FC.SDK.Raw/FC.SDK.Raw.csproj` | ✅ |
| `SharpAstro.ZWOptical.SDK` | `../ZWOptical.SDK` | `ZWOptical.SDK.csproj` (repo root; package was `ZWOptical.SDK` up to 6.4) | ✅ |
| `SharpAstro.QHYCCD.SDK` | `../QHYCCD.SDK` | `QHYCCD.SDK.csproj` (repo root; package was `QHYCCD.SDK` up to 2.4) | ✅ |
| `SharpAstro.Fonts` | `../Fonts.Lib` | `src/SharpAstro.Fonts/SharpAstro.Fonts.csproj` | transitive |
| `SharpAstro.Ser` | `../SER.Lib` | `src/SER.Lib/SER.Lib.csproj` (package was `SER.Lib` up to 1.2) | ✅ |
| `SharpAstro.Lzip` | `../Lzip.Lib` | `src/Lzip.Lib/Lzip.Lib.csproj` (package was `Lzip.Lib` up to 1.1) | ✅ |
| `SharpAstro.Serial` | `../Serial.Lib` | `src/Serial.Lib/Serial.Lib.csproj` (package was `Serial.Lib` up to 1.2) | ✅ |
| `SharpAstro.Usb` | `../USB.Lib` | `src/USB.Lib/USB.Lib.csproj` | ✅ |
| `SharpAstro.LAN` | `../LAN.Lib` | `src/LAN.Lib/LAN.Lib.csproj` (package was `LAN.Lib` up to 2.5) | ✅ |
| `SharpAstro.Node`, `SharpAstro.Node.Hosting` | `../Node.Lib` | `src/Node.Lib/Node.Lib.csproj`, `src/Node.Lib.Hosting/Node.Lib.Hosting.csproj` (packages were `Node.Lib`, `Node.Lib.Hosting` up to 1.6) | ✅ |
| `WebGl.Renderer` | `../WebGl.Renderer` | `src/WebGl.Renderer/WebGl.Renderer.csproj` | ✅ |
| `SharpAstro.AppShell` | `../AppShell` | `src/SharpAstro.AppShell/SharpAstro.AppShell.csproj` | ✅ |
| `SharpAstro.TianWen.DAL` | `../TianWen.DAL` | `TianWen.DAL.csproj` (repo root; package was `TianWen.DAL` up to 4.4) | ✅ |

## Sibling libraries and auto-detection, the CLAUDE.md text in full (moved 2026-09-29)

TianWen depends on in-house libraries published to nuget.org under the **SharpAstro** org.
Siblings, each at `../<repo>` (csproj layout varies; the full table with paths and the auto-detect
column: `docs/architecture/sibling-builds-and-releases.md`): `DIR.Lib`, `SdlVulkan.Renderer`,
`Console.Lib`, `FITS.Lib` (`../FITS.Lib`, csproj `CSharpFITS/CSharpFITS.csproj`), `FC.SDK` and
`FC.SDK.Raw` (`../FC.SDK`), `ZWOptical.SDK` (`../ZWOptical.SDK`, csproj at the repo root),
`QHYCCD.SDK` (csproj at the repo root), `SharpAstro.Fonts` (`../Fonts.Lib`, transitive), `SER.Lib`,
`Lzip.Lib`, `Serial.Lib`, `USB.Lib`, `LAN.Lib`, `Node.Lib` (and `Node.Lib.Hosting`), `WebGl.Renderer`, `SharpAstro.AppShell`
(`../AppShell`), `TianWen.DAL` (csproj at the repo root).

**Auto-detection** (`Directory.Build.props`): a **single** property `UseLocalSiblings` gates them all.
The build switches to ProjectReference when **every** sibling working copy exists; `DIR.Lib`,
`Console.Lib`, `SdlVulkan.Renderer`, `WebGl.Renderer`, the `Codecs`-repo codec family (`SharpAstro.Tiff`,
`SharpAstro.Exif`, `SharpAstro.Png`, `SharpAstro.Raster`, `SharpAstro.Color.Icc`, `SharpAstro.Jxr`,
`SharpAstro.Jpeg.IccInjector`, `SharpAstro.Exr`, `SharpAstro.Codecs`), `QHYCCD.SDK`, `TianWen.DAL`,
`ZWOptical.SDK`, `FITS.Lib`, `SER.Lib`, `Lzip.Lib`, `Serial.Lib`, `USB.Lib`, `LAN.Lib`, `Node.Lib` (both projects) and
`SharpAstro.AppShell`; otherwise it falls through to PackageReference. **A sibling's FOLDER must carry its repo's current name**: the check is a
path, so a clone still under a renamed repo's old name (`zwo-sdk-nuget` for `ZWOptical.SDK`, found
2026-09-19) is a missing sibling, and one missing sibling silently puts EVERY library back on the
published package. `dotnet msbuild src/TianWen.Lib/TianWen.Lib.csproj -getProperty:UseLocalSiblings`
answers `true` or nothing. Override: `dotnet build -p:UseLocalSiblings=false`. CI always uses
PackageReference. `Fonts.Lib` is transitive via DIR.Lib's own `UseLocalFontsLib` switch. There is **no**
per-library switch anymore, so a missing checkout of *any* listed sibling flips the whole set back to
packages (all-or-nothing), which is fine on a dev box that has them all.

**The history behind the rules below -- the CPM drift, the web projects in CI, the `open-vs.ps1` /
`Exists(...)` divergence and the release traps -- is in
`docs/architecture/sibling-builds-and-releases.md`.**

**One declaration per sibling (#2645).** Each csproj used to hold a pair of `ItemGroup`s per sibling, a
`ProjectReference` under the switch and a `PackageReference` otherwise, and the two halves drifted (a path typo
or a missing package half built on one box and failed on the other). A project now lists a sibling once as
`<SiblingReference Include="<package id>" />` (`Repo=` and `Project=` where the clone folder or csproj path
differs from the default; the syntax is documented in `src/Directory.Build.props`), and
`Directory.Build.targets` makes the `ProjectReference` or `PackageReference` from it, ahead of the
`SiblingDebugTwinIds` swap. What is not a switched pair stays a hand-written `ProjectReference`: `TianWen.DAL` in
`TianWen.Devices.Native` (it has a package twin, but this project only names it under the switch and takes
the package transitively through `TianWen.Lib`) and the `DIR.Lib.SourceGenerators` analyzer in
`UI.Abstractions` (no package twin).
`tools/compare-sibling-references.ps1` proves a change to this machinery left every project's evaluated
references as they were.

The rules:

- **No CPM opt-outs left in `src/`**, and a new one needs a real technical justification, not "this
  project is not in the solution" (being outside a solution never had any bearing on CPM).
- **A sibling is one `SiblingReference` line in the consuming csproj, and must also be in `UseLocalSiblings`'s own
  `Exists(...)` list**, and `open-vs.ps1`'s project list must contain the same conjunction.
  `LocalSiblingsListsTests` enforces the `open-vs.ps1` half; nothing yet checks that a `SiblingReference` has its
  project in the `Exists(...)` list. A generated solution with unresolvable entries loads with them silently unloaded.
- **`TianWen.UI.Web` is IN `TianWen.slnx`; only `.E2E` stays out** (`IsTestProject` + Playwright, so a
  solution-wide `dotnet test` would sweep a suite needing a browser) and `dotnet.yml` compiles it. The
  web host consumes `UI.Abstractions` from `.razor`, which no `--include=*.cs` grep sees and no
  out-of-solution project compiles: a rename passed both and broke CI. Run E2E explicitly:
  `dotnet test TianWen.UI.Web.E2E`.

For a library without auto-detection (none is left: `FC.SDK` joined on 2026-09-30),
prefer to extend the `UseLocalSiblings` switch in
`Directory.Build.props` + add a `SiblingReference` line in the consuming `.csproj`
rather than reaching for local nupkg feeds. When that's not viable (e.g. cross-team release
cadence forces a version bump), commit + push + wait for NuGet publish; **do not** create
local nupkg feeds or run `dotnet pack` to short-circuit the release dance, since CI builds
will still pull from nuget.org and a local-only nupkg will mask version-skew bugs.
