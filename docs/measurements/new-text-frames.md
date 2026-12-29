# The longest frame when new Chinese text arrives

Tianwen #3018: text with characters that were not drawn before (a notification from elsewhere, a name typed into the
planner's search box) held the window while their glyphs were made, and the first Chinese character cost tens of
megabytes of managed memory. This page holds what was measured before and after the pins moved to DIR.Lib 14.15,
SdlVulkan.Renderer 9.9 and WebGl.Renderer 3.3, and then what the web page did after the move to WebGl.Renderer 3.5
(#3034).

**The published site ships no face with Chinese.** Every web figure here is with a Chinese face that the probe puts in
place of the page's own. A visitor of the site today sees no Chinese characters drawn on the canvas.

## In short

The web page with WebGl.Renderer 3.5, against 3.3 built from the same source
([the figures](#webglrenderer-35-on-the-web-2026-12-29)):

| | 3.3 | 3.5 |
|---|---|---|
| Longest gap between animation frames (median) | 0.15 to 0.28 s | 0.10 to 0.15 s |
| Until every character is drawn (median) | 3.3 to 13.5 s | 2.2 to 8.1 s |
| Frames with characters waiting, 40 and 100 new characters | 39 and 99 | 39 and 99 |
| Loading the page: frames with a character left out | none | none |

With 3.5 the text appears sooner than with 3.3 and the longest gap is shorter, at both widths and both counts. It is
still not smooth, and a character is still made per frame.

The first move, from WebGl.Renderer 3.0 to 3.3 (measured before the second one; its figures are a set of their own and
are not compared with the table above):

| | Before | After |
|---|---|---|
| Desktop, longest frame (median) | 1.4 to 3.3 s | 6 to 8 ms |
| Web, longest gap between animation frames (median) | 4.0 to 12.0 s | 0.25 to 0.38 s |
| Web, until every character is drawn (median) | 4.1 to 12.0 s | 5.0 to 17.9 s, **1.2 to 1.5 times longer** |
| Web, loading the page: frames with a character left out | none | none |
| First Chinese character, managed memory (desktop) | 44.2 MB | 1.4 MB |

The window no longer froze. On the web it was still not smooth, and the text as a whole took longer to appear than
with 3.0. Whether 3.5 is quicker overall than 3.0 was not measured: the two were never run side by side.

## WebGl.Renderer 3.5 on the web (2026-12-29)

The same probe, page, face and viewports as under [Web](#web). Both sides are this branch published as `pages.yml`
publishes it, with only the pins different:

| | 3.3 side | 3.5 side |
|---|---|---|
| SharpAstro.WebGl | 3.3.991 | 3.5.1041 |
| SharpAstro.DIR | 14.15.17151 | 14.16.17241 |
| SharpAstro.Fonts | 3.7.2311 | 3.10.2541 |

The three moved together, so what follows is what the set does; the share of each was not measured.

The two sites were served side by side and the probe run against them in turn (3.3, 3.5, three times each, five rounds
a run), then the page loads once a side. The whole job was done twice. In the first, on a machine shared with other
builds and tests (processor load read between 3 and 100 % at the start and end of the runs), the second pair of runs
disagreed with the other two at 480 px (100 new characters were all drawn after 6.6 s with 3.3 and 7.9 s with 3.5), so
it was repeated with the machine's other pilot jobs held. That repeat gives the tables below. Its load read 3 to 18 %
until the end of the third 3.3 run and then 96 to 100 % to the end of the job, from something outside those jobs, which
fell on the whole third 3.5 run and little of the third 3.3 run. No load was made on purpose. The medians are the median
of the three runs' medians, the worst is the worst of all rounds.

| Viewport | New characters | Longest gap 3.3, median | worst | Longest gap 3.5, median | worst | All drawn 3.3, median | worst | All drawn 3.5, median | worst |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 150 ms | 317 ms | 100 ms | 233 ms | 3.3 s | 5.1 s | 2.2 s | 4.1 s |
| 480 x 900 | 100 | 183 ms | 1617 ms | 100 ms | 183 ms | 9.3 s | 12.5 s | 5.4 s | 10.4 s |
| 1600 x 1000 | 40 | 283 ms | 450 ms | 150 ms | 300 ms | 4.9 s | 7.6 s | 2.9 s | 5.4 s |
| 1600 x 1000 | 100 | 267 ms | 433 ms | 150 ms | 317 ms | 13.5 s | 20.6 s | 8.1 s | 15.3 s |

| Viewport | New characters | Longest long-animation-frame 3.3, median | worst | 3.5, median | worst | Frames with characters waiting, 3.3 and 3.5 |
|---:|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 139 ms | 315 ms | 110 ms | 233 ms | 39 |
| 480 x 900 | 100 | 177 ms | 1617 ms | 88 ms | 184 ms | 99 |
| 1600 x 1000 | 40 | 233 ms | 409 ms | 123 ms | 248 ms | 39 |
| 1600 x 1000 | 100 | 242 ms | 380 ms | 124 ms | 265 ms | 99 |

The first job, on the shared machine, the same way:

| Viewport | New characters | Longest gap 3.3, median | worst | Longest gap 3.5, median | worst | All drawn 3.3, median | worst | All drawn 3.5, median | worst |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 217 ms | 300 ms | 100 ms | 283 ms | 4.7 s | 6.0 s | 2.1 s | 5.1 s |
| 480 x 900 | 100 | 233 ms | 317 ms | 100 ms | 183 ms | 11.7 s | 15.6 s | 5.4 s | 9.4 s |
| 1600 x 1000 | 40 | 317 ms | 433 ms | 150 ms | 317 ms | 5.8 s | 7.3 s | 3.2 s | 5.4 s |
| 1600 x 1000 | 100 | 333 ms | 400 ms | 167 ms | 300 ms | 15.9 s | 21.1 s | 8.4 s | 15.5 s |

- **Better with 3.5:** in both jobs the median and the worst of the longest gap and of the time until all is drawn are
  lower at both widths and counts.
- Run against run it is not always so. In the repeat, the third pair at 480 px and 40 characters is level (gap 150 ms
  on both sides, all drawn 3.28 s with 3.3 and 3.32 s with 3.5), with the full processor on the 3.5 run.
- **The number of frames did not change.** In every run of both sides the page reported characters waiting in 39 frames
  for 40 new characters and in 99 for 100. WebGl.Renderer 3.5 gives glyphs as long as the page needs for the rest of
  its frame (4 to 100 ms) in place of a fixed 4 ms, and a dense character still costs more than that. The time saved is
  in what each frame costs.
- The one gap of 1617 ms is a single round of 3.3; the next worst there was 233 ms.
- No load, in either job or on either side, had a frame with characters waiting, nor did the first switch to the other
  view after it.
- **Captures at 1:1, at 480 and 1600 px:** no letter is missing, cut, moved or drawn differently. The frames at 1600 px
  with the text arriving and finished are the same pixel for pixel where both captures had the same weather forecast;
  such a pair at 480 px differs by at most 1 in a pixel value in a few rows. The other differences are the forecast and,
  on the sky just loaded, the clock.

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

The figures from here to the end of this section are the move from 3.0 to 3.3.

Longest gap between animation frames (median of the three runs' medians, and the worst of all):

| Viewport | New characters | Before, median | worst | After, median | worst |
|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 4000 ms | 6283 ms | 317 ms | 767 ms |
| 480 x 900 | 100 | 9516 ms | 19949 ms | 250 ms | 483 ms |
| 1600 x 1000 | 40 | 4567 ms | 6967 ms | 383 ms | 2933 ms |
| 1600 x 1000 | 100 | 12000 ms | 15199 ms | 383 ms | 2600 ms |

Longest long-animation-frame and the time until every character is drawn (the same way):

| Viewport | New characters | Frame before | worst | Frame after | worst | All drawn before | worst | All drawn after | worst |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 480 x 900 | 40 | 3994 ms | 6200 ms | 317 ms | 478 ms | 4.1 s | 6.3 s | 5.0 s | 8.1 s |
| 480 x 900 | 100 | 9517 ms | 19079 ms | 234 ms | 439 ms | 9.5 s | 20.0 s | 12.5 s | 16.0 s |
| 1600 x 1000 | 40 | 4525 ms | 6749 ms | 350 ms | 2266 ms | 4.6 s | 7.1 s | 6.8 s | 18.2 s |
| 1600 x 1000 | 100 | 11886 ms | 15157 ms | 341 ms | 1177 ms | 12.0 s | 15.3 s | 17.9 s | 36.3 s |

The machine was busy during the third run: the worst figures after, at 1600 px, are all from it. In the other two runs no
gap after was over 517 ms.

- Before, the page was frozen while it painted: every glyph was made in the one frame that drew them.
- After, the page reported characters waiting in 39 frames for 40 new characters and in 99 for 100, in every run: **one
  glyph is made per frame**. WebGl.Renderer gives glyphs 4 ms of a frame and always makes at least one. The before
  figures work out to roughly 90 ms a glyph, so one glyph is already far past that budget.
- That is why the total is longer: each of those frames also repaints the page, and it is repainted once per glyph.
- Why the longest gap is a few hundred milliseconds rather than about one glyph and one repaint was not looked into.
- The memory of the first Chinese character was not measured on the web.

### Loading the page

With the site's own font. A load is a new browser context, so nothing is cached and no glyph is made yet; five loads of
each view at each width in each of the three runs, so every row is over 15. "Loaded" is when the view is chosen and the
catalogue's loading notice is gone.

| Viewport, view | Frames painted, before | after | Paint time, median before | after | Loaded after, median before | after |
|---|---:|---:|---:|---:|---:|---:|
| 480 x 900, planner | 3 to 6 | 4 to 5 | 927 ms | 956 ms | 8.1 s | 8.7 s |
| 480 x 900, sky | 7 to 10 | 6 to 10 | 1531 ms | 1384 ms | 9.8 s | 11.5 s |
| 1600 x 1000, planner | 3 to 4 | 2 to 4 | 994 ms | 1056 ms | 8.0 s | 14.4 s |
| 1600 x 1000, sky | 4 to 7 | 4 to 7 | 1457 ms | 1485 ms | 8.9 s | 10.0 s |

- **After, none of the 60 loads had a frame with characters waiting**, and neither did the first switch to the other view
  after any of them. The build before cannot report it: it made every glyph in the frame that drew it.
- **The load times cannot be compared.** A run's median went from 6.4 s to 22.5 s with how busy the machine was, on both
  sides. The frame counts and paint times are the like-for-like figures.
- This is why the page fills text in over several frames only while a text box has the focus. Doing it on every frame
  took a load from 4 frames to 52 or more, and text read with letters missing ("Cali ornia Nebula") for several seconds.
  Turning it on once the page was first painted whole still left the first switch of view with 3 to 11 such frames.


The desktop and web figures are not comparable with each other: the face, the surface and the runtime differ.

## What the captures show

Desktop at 760 and 1400 px, web at 480 and 1600 px: the frame in which the text arrives, against the finished one, and
before against after; on the web also each view just loaded. The captures are kept outside the repository, with the flight's scratch files.

- **While characters arrive, their place is left free and nothing else moves.** Rows, timestamps, the field and the list
  under it are where the finished frame has them.
- **Desktop, before against after: byte for byte the same**, both the arriving frame and the finished one, at both widths.
- **Web, before against after: only the colour weather icons differ.** Before, faint seams showed between the layers of a
  cloud; after, they are gone. This is WebGl.Renderer's fix ("What is white in a colour glyph stays white, and its edge
  has no dark rim"). Nothing moved.
- The 20 Chinese characters of a desktop row fit on one line at both widths, so these captures do not show the wrapping
  that DIR.Lib 14.14 brought. A long Chinese notification that wraps where it was cut before is checked by
  `ChineseTextWrapsTests`.
- A view just loaded looks the same before and after at both widths; the sky's captures differ by their clock time.
- One before capture at 480 px (of three) has no weather strip: the forecast had not arrived when it was taken.

Not covered by any of this: a real input method typing Chinese into a field of the GUI window.

## How it was measured

The move from 3.0 to 3.3 (desktop and web). The 3.5 runs are described in their own section.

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
- **After:** this branch. The web figures are from the build that fills text in only while a text box has the focus. The desktop probe turns `VkRenderer.RasterizeGlyphsInBackground` on (it is off by default for
  an off-screen renderer) and waits 16 ms between frames, as a window would; the wait is not counted in a frame. The web
  page sets `WebGlRenderer.RequestFrame` only while a text box has the focus: the renderer then takes another frame for
  glyphs that wait, and reports how many frames left one waiting. Otherwise every glyph is made in the frame that draws
  it.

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
