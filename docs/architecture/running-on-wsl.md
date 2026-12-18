# Running the GUI under WSL, on the Adreno, with the validation layer

Set up and measured on the win-arm64 laptop (Snapdragon X Elite, Adreno X1-85), 2026-09-23:
WSL 2 Ubuntu 24.04 aarch64, Mesa `dzn` 26.x built from source, .NET SDK 10.0.401.

## Why bother, and what it cannot tell you

Two things the Windows host cannot do:

- **The Khronos validation layer runs here.** On Windows this box answers `layerAvailable: false`
  to `validation_report` even under `-Validation -SyncValidation`, so a GPU-side fault cannot be
  named there at all. The guest has `VkLayer_khronos_validation.json` installed.
- **Real pointer motion.** The SDL inspector has click, drag, scroll and keys but **no bare
  mouse-move verb**, and a drag presses a button, which is a pan rather than a hover. Under WSLg,
  `xdotool mousemove` produces a genuine X11 motion event that XWayland forwards and SDL turns into
  an ordinary `SDL_EVENT_MOUSE_MOTION`. That is the one gesture the atlas's hover path needs and
  the one no synthetic-input route on Windows has ever reached.

**What it cannot do is reproduce the 2026-09-22 wedge.** The guest does not have Qualcomm's native
Vulkan driver. It reaches the same silicon through Mesa's `dzn`, which translates Vulkan to D3D12,
so the whole Vulkan implementation is different from the one that returned `ErrorInitializationFailed`
from `vkQueueSubmit`. Treat this as a second, independent implementation to validate our own usage
against, never as the driver under investigation, and never as an oracle: `dzn` reports
`conformanceVersion 0.0.0.0` and says so at every launch. See `docs/plans/gpu-device-recovery.md`.

The driver build itself (Mesa from source, the ICD symlink, the arm64 differences) is written up
once, in `drawboard/pdf-viewer`'s `docs/running-on-wsl.md`. Do not duplicate it here; this file is
only what TIANWEN needs on top.

## What TianWen needs on top, and why each one

Each of these cost time to find, and each fails in a way that does not name itself.

| Need | Why it is not optional |
|---|---|
| **.NET SDK at or above the floor** (10.0.403, the CVE-2026-111497 Brotli fix) | An older SDK's Roslyn silently DROPS the source generator. Ubuntu's `dotnet` is 10.0.110, whose compiler is 5.0, and `TianWen.Lib.SourceGenerators` references 5.9. **`global.json` now declares the floor**, so this states itself ("A compatible .NET SDK was not found. Requested SDK version: 10.0.403") instead of producing one `CS9057` warning followed by 146 errors about partial members that never mention the generator, which is what it cost to find. Install with `dotnet-install.sh --version 10.0.403 --install-dir "$HOME/.dotnet"` and put it first on `PATH` with `DOTNET_ROOT` set. Do **not** "fix" it by pinning `Microsoft.CodeAnalysis.*` down. |
| **`pwsh` 7.6 or later, from the release tarball** | `TianWen.Lib.csproj`'s `ExpandTycho2` target shells out to `tools/expand-tycho2.ps1`. Without it the build dies with `MSB3073 ... exited with code 127`. It must run on .NET 10 or later: the script `Add-Type`s `Lzip.Lib`, which targets `net10.0`, and 7.5 runs on .NET 9, so the build dies with `MSB3073` again and the script's own line is `Unable to find type [SharpAstro.Lzip.LzipDecoder]`. The global tool no longer works for this either (2026-11-26): the newest `PowerShell` tool package has no `DotnetToolSettings.xml` and fails to install, and 7.5's needs the .NET 9 runtime. Unpack the self-contained `powershell-<version>-linux-x64.tar.gz` (or `-arm64`) from the PowerShell releases into `~/.pwsh` and link `~/.pwsh/pwsh` onto `PATH`; no Microsoft apt repo needed. |
| ~~`LD_PRELOAD=/lib/aarch64-linux-gnu/libudev.so.1`~~, **fixed at the source in ZWOptical.SDK 4.4** | `libEFW1.7.so` and `libEAFFocuser1.6.so` call fifteen udev functions each and declare no dependency on libudev, so the first call into either one killed the PROCESS with `undefined symbol: udev_new` before a frame was drawn. The SDK now loads libudev with `RTLD_GLOBAL` from those two classes' static constructors, which is the only way the symbols reach a library the runtime loads afterwards. **Until this repo's pin moves from `4.3.*` to `4.4`, a GUI build still needs the preload.** `tianwen-fits` never did: it references no vendor drivers. |
| **`libicu`**, or `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | A stock WSL image ships none and the app `FailFast`s inside logger construction, before its first frame. Present on this box already. |
| **`xdotool`**, and **`SDL_VIDEO_DRIVER=x11`** for the app | The input driver, above. Needs an X11 or XWayland session, which WSLg provides, AND the app's window on it: WSLg offers Wayland as well, SDL3 takes Wayland when it is there, and a Wayland window is one `xdotool search` never finds (2026-11-26). Without sudo, `apt-get download xdotool libxdo3` and `dpkg -x` each into a folder, then run its `usr/bin/xdotool` with `LD_LIBRARY_PATH` at its `usr/lib/<arch>-linux-gnu`. |
| **`vulkan-validationlayers`** | The whole point. Turn it on with `SDLVK_VALIDATION=1 SDLVK_SYNC_VALIDATION=1`. |

## Which app to run

`tianwen-fits` is the cheaper target: no vendor natives, so no preload, and it still builds the same
`VkSkyMapTab` over the same `VkSkyMapPipeline` and the same shaders for its sky backdrop, hover wash
included. Use it for a validation smoke.

**It is the wrong target for the wedge**, and that is not a detail. The viewer ran the same renderer
and the same wash for an hour beside the wedged atlas on 2026-09-22 and did not wedge. The asymmetry
the desktop identified is the HORIZON CULL: in Horizon mode the star shader sends every below-horizon
star down the cull path, thousands of primitives a frame, and the viewer's backdrop never does that.
So a wedge hunt runs `tianwen-gui`, on the Sky Map tab, in Horizon mode, with the preload.

## Build on ext4, and let the siblings be absent

Two rules, for different reasons.

**Copy the tree into the guest's own filesystem** rather than building over `/mnt/c`. A .NET build
is a storm of small files and the 9p mount is slow at exactly that; worse, Windows and Linux builds
sharing one `obj/` will confuse each other's asset files. `rsync -a --exclude bin/ --exclude obj/
--exclude .git/ --exclude artifacts/` from the Windows checkout is enough, about 2.6 GB.

**Do not copy the sibling repos.** `UseLocalSiblings` is all-or-nothing and self-enables only when
EVERY sibling working copy is present, so with none of them there it answers false and the build
restores the published packages. That is usually what you want here: the guest then compiles
against exactly what CI and a user's install would, and the copy cannot drift from the Windows
working tree while you are testing. Confirm with:

```sh
dotnet msbuild TianWen.Lib/TianWen.Lib.csproj -getProperty:UseLocalSiblings   # answers true, or nothing
```

If you DO need a local sibling change under validation, copy every sibling in the list, not one.

## Running it

```sh
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"
cd ~/tw/src && dotnet build TianWen.UI.Gui/TianWen.UI.Gui.csproj -c Release

cd ~/tw/src/TianWen.UI.Gui/bin/Release/net10.0
DISPLAY=:0 \
LD_PRELOAD=/lib/aarch64-linux-gnu/libudev.so.1 \
VK_DRIVER_FILES=$HOME/mesa-dzn/share/vulkan/icd.d/dzn_icd.aarch64.json \
SDLVK_VALIDATION=1 SDLVK_SYNC_VALIDATION=1 \
./tianwen-gui
```

The `LD_PRELOAD` line goes away once the `ZWOptical.SDK` pin is 4.4 or later; see the table above.

`VK_DRIVER_FILES` is pinned deliberately: leave it off and `llvmpipe` is enumerable beside `dzn`, and
a software run proves nothing about the GPU. The launch is correct when the log carries

```
[VulkanDevice] selected Microsoft Direct3D12 (Qualcomm(R) Adreno(TM) X1-85 GPU)
               (IntegratedGpu, driver 109051912, Vulkan 1.2.335), queue family 0, from 1 enumerated.
```

**A Release build still validates**, because the gate is `DEBUG || SDLVK_VALIDATION=1`. What a
Release build does NOT have is the inspector, so validation findings are read from the log (the
renderer's 4xx events) rather than from `validation_report`.

## Measuring the idle load on a software renderer

The guest is also the nearest thing on this desk to a Raspberry Pi with no GPU driver: pin the driver to llvmpipe
instead of `dzn` and every frame is rasterised on the CPU, so the app's idle load is its frame count made visible.

```sh
VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json TIANWEN_FRAME_LOG=1 TIANWEN_LOCAL_ONLY=1 \
TIANWEN_DATA_ROOT=$HOME/twd DISPLAY=:0 ./tianwen-gui
```

- A released `tianwen-gui-linux-arm64.tar.gz` runs as it is; nothing needs building in the guest.
- **Read the load from `/proc/<pid>/stat`** (`utime + stime`, in clock ticks) over 30 s or more, as a share of one
  core. The rasteriser's threads are named `llvmpipe-N` under `/proc/<pid>/task`.
- **`TIANWEN_FRAME_LOG=1` says why**: every 5 s the GUI's log (`<data root>/Logs/<date>/GUI_*.log`) carries a
  `Frames in 5 s on <tab>` line. Its fields: frames drawn full and partial (and how many of those were the clock alone);
  `asked full=`, `narrow=`, `tick=`, `time-driven=` and `moving=`, the causes the loop's frame schedule counted; the time-driven
  interval used and what a full frame costs in CPU; `settling=` and `flagged=` (tianwen's own); the frames that found each redraw flag
  set; the atlas hover counts; the cost of the redraw checks, frames, process, GC and paints. It works in Release.
- **Switch tabs by clicking**, `xdotool mousemove --window <id> 40 <y>` then `xdotool click 1`, and confirm by the
  window title, which names the tab. Key chords sent with `xdotool key` do not arrive. Park the pointer and keep the
  real one off the window: a pointer moving over it is a frame per move, and shows in the log as `asked narrow=` when the tab
  stated the move's rectangle and `asked full=` when a taken move stated none.
- Measured on the 10.1 release at 1200x800 (2026-11-16): every tab idled at 1 to 3 % of a core but the Sky Map,
  which sat at 15 %, a full frame a second for the sky's drift and another for the clock. The atlas is now drawn
  when its sky has moved a pixel (`GuiTimeCadence.SkyDrift`; half a pixel until 2026-11-25) and no time-driven frame is drawn faster than the
  renderer can afford (the loop's `FrameSchedule.PacedForCost`, SdlVulkan.Renderer 9.2), which measured 6 %.
- **`TIANWEN_FRAME_LOG=2` writes a line per frame**: when it began (ms on a monotonic clock), the paint, the whole
  frame, the region it repainted, and the time before the paint and after it. What is left of the whole is the
  submit and present, which on a software rasteriser is where the drawing is done: the paint only records it.
- **Time a phase on the monotonic clock** (`/proc/uptime`), never `date`: the guest's wall clock is stepped while it
  syncs to the host, and a 20 s sleep has read as 17.8 s. Gaps between frames come from the trace's own clock.
- **Build nothing on the host while a run measures**: a `dotnet publish` beside it showed as 60 ms frames in a pan.
- **A partial frame still shades every vertex drawn under its scissor.** The atlas's clock frame took 12 ms where any
  other tab's took 3, because at a display scale of 1.15 the bar ends at 32.2 px, the clock's region was rounded out
  to 33 rows, and the one row it shared with the map had the whole star field drawn for it. The clock's region is now
  the rows the bar paints (`GuiChromePixels.PaintedRows`) and the map's draws are left out of a frame that misses it
  (`VkSkyMapTab.RegionMissesMap`). Found by leaving the atlas's parts out in turn, ten seconds each, with the part
  named in the trace.
- Measured on renderer 7.98 from NuGet with both in (2026-11-17, 1200x800, 4 processors): every tab idles at 1.5 to
  3 %, the atlas at 3.2 %; a pan is held to half the machine's processors (194 % of a core) at 30 frames a second
  with no gap over 90 ms in a dozen pans; atlas hover 15 %, wheel zoom 29 %, planner chart hover 16 %.

## On the x64 laptop (Iris Xe), and with the siblings' sources

Set up 2026-11-26: WSL 2 Ubuntu 24.04 x86_64, 4 processors, Mesa 25.2.8 from Ubuntu's packages. There is no `dzn` in the
guest, so only `llvmpipe` (`/usr/share/vulkan/icd.d/lvp_icd.json`) runs, which is what a computer with no GPU driver
has. `vulkan-validationlayers` and `xdotool` from apt.

- **A sibling change in the guest is all the siblings, copied beside the tree** (`~/tw` and `~/DIR.Lib`,
  `~/SdlVulkan.Renderer` and the rest of `src/Directory.Build.props`' list, `rsync` without `bin/`, `obj/` and `.git/`);
  `UseLocalSiblings` then answers true by itself.
- **SdlVulkan.Renderer also builds for Android when no runtime identifier is given**, and the guest has no Android
  workload (`NETSDK1147`). Drop its `net10.0-android` `TargetFrameworks` line in the guest's copy. Do not build with
  `-r linux-x64` instead: `tianwen-server` is placed beside the GUI only in the plain output, so a `-r` build's GUI finds
  no node ("tianwen-server is not beside this program"), never gets its profile, and holds itself on the Equipment tab.
- **The window title says when it is ready**: `Sky Map - <profile>` once the node has answered; a bare `Equipment` is a
  GUI with no profile, which no click moves off that tab.
- **What the X server and the compositor spend is measurable too.** WSLg runs `Xwayland` and `weston` (its RDP
  compositor) in its own system distro, which `wsl --system -d <distro> -- sh -s < script` reaches, with the same
  `/proc/uptime` as the guest: sample their `utime + stime` there across the same window as the app's.

Measured on the Sky Map left idle, 120 s after 150 s of settling, share of one core (`docs/plans/damage-based-repaint.md`,
"A clock tick paints the clock"):

| | app | Xwayland | weston |
|---|---|---|---|
| retained frame (the default on a software rasteriser), the clock alone | 3.32 % | | |
| the swapchain instead (`SDLVK_RETAINED_FRAME=0`) | 7.80 % | | |
| retained, every clock frame painting the window | 3.52 % | | |
| retained, the clock alone, incremental present (SdlVulkan.Renderer 7.119) | 3.31 % | 1.91 % | 0.45 % |
| the same, incremental present refused (`SDLVK_INCREMENTAL_PRESENT=0`) | 3.47 % | 1.86 % | 0.45 % |

Under `SDLVK_VALIDATION=1 SDLVK_SYNC_VALIDATION=1` (set `VK_LOADER_DEBUG=layer` to see the loader insert the layer,
which otherwise says nothing), through idle clock frames, a pan, hover moves and two tab switches, in both frame modes
and with incremental present: no validation messages.

## Two things that will waste your time

**WSLg goes stale, and the symptom is a window that never appears.** The process runs, the log looks
healthy, and nothing is drawn. `wsl --shutdown` and start the distro again; this has now happened
twice. It also stops every other distro, Docker Desktop's included, so do it deliberately.

**Do not read a dzn run's exit code.** Qualcomm's shader compiler, which the guest gets through WSL's
driver mirroring, unloads with a use-after-free in its own `fini()`, so a process that shut down
perfectly can still end in `exit 134` (`corrupted double-linked list`) or `exit 139`, after `main`
has returned and after every Vulkan object is destroyed. The log is complete; the exit code is not
ours. Established in detail, with the cores, in `drawboard/pdf-viewer`'s `docs/running-on-wsl.md`,
and reported as microsoft/wslg#1513.
