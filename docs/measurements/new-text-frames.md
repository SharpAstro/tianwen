# The longest frame when new Chinese text arrives

Tianwen #3018: text with characters that were not drawn before (a notification from elsewhere, a name typed into the
planner's search box) holds the window while their glyphs are made, and the first Chinese character costs tens of
megabytes of managed memory. This page holds what was measured **before** the pins move to DIR.Lib 14.15,
SdlVulkan.Renderer 9.9 and the new WebGl.Renderer, and how to measure the same after.

## Before

Measured 2026-12-28 on the desktop machine: Windows 11 x64, 16 cores, NVIDIA GTX 1070 (driver 582.66). The machine was
shared with other work during both runs and no load was made on purpose, so compare medians and take the worst figures
as noisy.

Pins: SharpAstro.DIR 14.11.16811, SharpAstro.SdlVulkan 9.4.7451, SharpAstro.WebGl 3.0.871.

### Desktop

The Notifications tab drawn off screen at 1400 x 900, Chinese face `msyh.ttc` through the fallback chain. A frame is from
`BeginOffscreenFrame` to `EndOffscreenFrame`. Five rounds of each count.

| New characters | Longest frame, median | Longest frame, worst | Frames until `FontAtlasDirty` is false |
|---:|---:|---:|---:|
| 40 | 1592 ms | 1936 ms | 2 |
| 100 | 3728 ms | 5464 ms | 2 |

In the first of the two frames none of the new characters are on screen; they all show in the second.

The first Chinese character, looked up and drawn: managed memory (full collection) went from 8.3 MB to 52.5 MB, **44.2 MB
more**. Its longest frame was 18 ms.

### Web

The planner's search box on the page published as `pages.yml` publishes it (`Lightweight`, `RunAOTCompilation`), served
locally, headless bundled Chromium 151. The page's `Fonts/DejaVuSans.ttf` is answered with `NotoSansSC-Regular.ttf`, since
the site ships no face with Chinese. Each round puts 40 or 100 new characters in the field. Five rounds of each count.

| Viewport | New characters | Longest gap between animation frames, median | worst | Longest long-animation-frame, median | worst |
|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 3800 ms | 5300 ms | 3797 ms | 5295 ms |
| 480 x 900 | 100 | 9516 ms | 13349 ms | 9502 ms | 13335 ms |
| 1600 x 1000 | 40 | 4617 ms | 5283 ms | 4572 ms | 5267 ms |
| 1600 x 1000 | 100 | 11966 ms | 14933 ms | 11905 ms | 14883 ms |

The app's own paint time over each round is within a few tens of milliseconds of the gap, so the page is frozen while it
paints: glyphs are made in the one frame that draws them.

The desktop and web figures are not comparable with each other: the face, the surface and the runtime differ.

The captures of both (desktop at 760 and 1400 px, web at 480 and 1600 px) and the published site of the before side are
kept outside the repository, with the flight's scratch files.

## Running the probes

Both skip unless their variable is set. `TIANWEN_PROBE_OUTPUT` names a folder outside the repository for captures and
reports. Run from `src/`, in PowerShell.

Desktop (needs a Vulkan device and a system face with Chinese):

```powershell
$env:TIANWEN_FRAME_PROBE = "1"
dotnet test --project TianWen.Lib.Tests.Gpu -c Release --filter-class "*NewTextFrameProbe"
```

**After the pins move**, the probe must set `VkRenderer.RasterizeGlyphsInBackground = true` (SdlVulkan.Renderer 9.9
leaves it off for an off-screen renderer), or it measures the old behaviour. The comment at the place in
`NewTextFrameProbe` says so.

Web: publish the page the same way, serve its `wwwroot` with any static server, and point the probe at it. The machine's
`NODE_OPTIONS` must be unset for the publish if it holds `--use-system-ca`, which Emscripten refuses.

```powershell
dotnet publish TianWen.UI.Web/TianWen.UI.Web.csproj -c Release -p:UseLocalSiblings=false -p:Lightweight=true -p:RunAOTCompilation=true -o <folder>
python -m http.server 5299 --bind 127.0.0.1 --directory <folder>/wwwroot   # in another terminal

$env:TIANWEN_WEB_PROBE = "1"
$env:TIANWEN_WEB_BASEURL = "http://127.0.0.1:5299"
$env:TIANWEN_E2E_PAGE_FONT = "<path of NotoSansSC-Regular.ttf>"
dotnet test --project TianWen.UI.Web.E2E -c Release --filter-class "*NewTextFrameProbe"
```
