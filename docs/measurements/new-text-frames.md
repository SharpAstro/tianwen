# The longest frame when new Chinese text arrives

Tianwen #3018: text with characters that were not drawn before (a notification from elsewhere, a name typed into the
planner's search box) held the window while their glyphs were made, and the first Chinese character cost tens of
megabytes of managed memory. This page holds what was measured before and after the pins moved to DIR.Lib 14.15,
SdlVulkan.Renderer 9.9 and WebGl.Renderer 3.3.

**The published site ships no face with Chinese.** Every web figure here is with a Chinese face that the probe puts in
place of the page's own. A visitor of the site today sees no Chinese characters drawn on the canvas.

## In short

| | Before | After |
|---|---|---|
| Desktop, longest frame (median) | 1.4 to 3.3 s | 6 to 8 ms |
| Web, longest gap between animation frames (median) | 4.0 to 11.9 s | 0.23 to 0.38 s |
| Web, until every character is drawn (median) | 4.0 to 11.9 s | 4.8 to 17.9 s, **1.2 to 1.5 times longer** |
| First Chinese character, managed memory (desktop) | 44.2 MB | 1.4 MB |

The window no longer freezes. On the web it is still not smooth, and the text as a whole now takes longer to appear.

## Desktop

The Notifications tab drawn off screen at 1400 x 900, Chinese face `msyh.ttc` through the fallback chain. A frame is from
`BeginOffscreenFrame` to `EndOffscreenFrame`. Each run has five rounds of each count; there were three runs of each side,
so every row is over 15 rounds.

| New characters | Longest frame before, median | worst | Longest frame after, median | worst | Frames until all are drawn, before | after |
|---:|---:|---:|---:|---:|---:|---:|
| 40 | 1351 ms | 1749 ms | 5.5 ms | 89.5 ms | 2 | 43 to 47 |
| 100 | 3308 ms | 4892 ms | 7.5 ms | 34.8 ms | 2 | 84 to 96 |

- Before, none of the new characters were on screen in the first frame and all of them in the second. After, they come in
  over the frames counted above (the median of each run; the most was 140), and `FontAtlasDirty` was false at the end of
  every round.
- The 89.5 ms is one round of 15; the next worst at 40 characters was 19.6 ms. The machine was shared, so it is not
  put down to anything.
- The first Chinese character, looked up and drawn: managed memory (full collection) went from 8.3 MB to 52.5 MB before
  (**44.2 MB more**), and from 6.7 or 6.8 MB to 8.1 MB after (**1.4 MB more**). Its longest frame was 15.5 to 16.8 ms
  before and 13.1 to 19.8 ms after. All three runs of a side gave the same memory figures.

## Web

The planner's search box on the page published as `pages.yml` publishes it (`Lightweight`, `RunAOTCompilation`), served
locally, headless bundled Chromium 151. The page's `Fonts/DejaVuSans.ttf` is answered with `NotoSansSC-Regular.ttf`. Each
round puts 40 or 100 new characters in the field; 15 rounds of each, as above.

Longest gap between animation frames:

| Viewport | New characters | Before, median | worst | After, median | worst |
|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 3950 ms | 5200 ms | 250 ms | 333 ms |
| 480 x 900 | 100 | 9400 ms | 13350 ms | 233 ms | 333 ms |
| 1600 x 1000 | 40 | 4617 ms | 5366 ms | 367 ms | 450 ms |
| 1600 x 1000 | 100 | 11899 ms | 15166 ms | 383 ms | 450 ms |

Longest long-animation-frame (median of the three runs' medians, and the worst of all) and the time until every character
is drawn (the same way):

| Viewport | New characters | Frame before | worst | Frame after | worst | All drawn before | worst | All drawn after | worst |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 3943 ms | 5202 ms | 239 ms | 324 ms | 4.0 s | 5.3 s | 4.8 s | 6.4 s |
| 480 x 900 | 100 | 9396 ms | 13345 ms | 230 ms | 311 ms | 9.5 s | 13.4 s | 12.2 s | 15.9 s |
| 1600 x 1000 | 40 | 4587 ms | 5332 ms | 326 ms | 402 ms | 4.6 s | 5.4 s | 6.9 s | 7.8 s |
| 1600 x 1000 | 100 | 11851 ms | 15120 ms | 336 ms | 402 ms | 11.9 s | 15.3 s | 17.9 s | 21.1 s |

- Before, the page was frozen while it painted: every glyph was made in the one frame that drew them.
- After, the page reported characters waiting in 39 frames for 40 new characters and in 99 for 100, in every run: **one
  glyph is made per frame**. WebGl.Renderer gives glyphs 4 ms of a frame and always makes at least one. The before
  figures work out to roughly 90 ms a glyph, so one glyph is already far past that budget.
- That is why the total is longer: each of those frames also repaints the page, and it is repainted once per glyph.
- Why the longest gap is a few hundred milliseconds rather than about one glyph and one repaint was not looked into.
- The memory of the first Chinese character was not measured on the web.

The desktop and web figures are not comparable with each other: the face, the surface and the runtime differ.

## What the captures show

Desktop at 760 and 1400 px, web at 480 and 1600 px: the frame in which the text arrives, against the finished one, and
before against after. The captures are kept outside the repository, with the flight's scratch files.

- **While characters arrive, their place is left free and nothing else moves.** Rows, timestamps, the field and the list
  under it are where the finished frame has them.
- **Desktop, before against after: byte for byte the same**, both the arriving frame and the finished one, at both widths.
- **Web, before against after: only the colour weather icons differ.** Before, faint seams showed between the layers of a
  cloud; after, they are gone. This is WebGl.Renderer's fix ("What is white in a colour glyph stays white, and its edge
  has no dark rim"). Nothing moved.
- The 20 Chinese characters of a desktop row fit on one line at both widths, so these captures do not show the wrapping
  that DIR.Lib 14.14 brought. A long Chinese notification that wraps where it was cut before is checked by
  `ChineseTextWrapsTests`.
- One before capture at 480 px (of three) has no weather strip: the forecast had not arrived when it was taken.

Not covered by any of this: a real input method typing Chinese into a field of the GUI window.

## How it was measured

Measured 2026-12-29 on the desktop machine: Windows 11 x64, 16 cores, NVIDIA GTX 1070 (driver 582.66). Before and after
were run in turn, three times each, inside one job, so that whatever else the machine was doing fell on both. It was
shared with other flights' builds and tests and with other work, and no load was made on purpose: compare medians and
take the worst figures as noisy.

| | Before | After |
|---|---|---|
| SharpAstro.DIR | 14.11.16811 | 14.15.17151 |
| SharpAstro.SdlVulkan | 9.4.7451 | 9.9.7871 |
| SharpAstro.WebGl | 3.0.871 | 3.3.991 |

- **Before, web:** the published site kept from the first measurement (2026-12-28).
- **Before, desktop:** that measurement kept no test program, so it was built again from the source of the commit just
  before the pin change. Its own figures of the day before (40 characters: median 1592 ms, worst 1936 ms; 100: median
  3728 ms, worst 5464 ms; 44.2 MB) agree with these.
- **After:** this branch. The desktop probe turns `VkRenderer.RasterizeGlyphsInBackground` on (it is off by default for
  an off-screen renderer) and waits 16 ms between frames, as a window would; the wait is not counted in a frame. The web
  page takes another frame for glyphs that wait (`WebGlRenderer.RequestFrame`), and reports whether any still do.

## Running the probes

Both skip unless their variable is set. `TIANWEN_PROBE_OUTPUT` names a folder outside the repository for captures and
reports. Run from `src/`, in PowerShell.

Desktop (needs a Vulkan device and a system face with Chinese):

```powershell
$env:TIANWEN_FRAME_PROBE = "1"
dotnet test --project TianWen.Lib.Tests.Gpu -c Release --filter-class "*NewTextFrameProbe"
```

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
