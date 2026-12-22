# The chrome should not be doing its own arithmetic

Status: P0, P1, P2 and P4 DONE (2026-09-16; P2 keeps `ReservedLabelWidth` on measurement, a labelled workaround,
#604); P5 DONE 2026-10-13 (DIR.Lib 11.20, a text measured by its line box rather than its ink, #1490). Left: P3, the
viewer's own core file, the sky-map tab and the live-session panels, lower value and ratcheted by P4 (#367; the panels
#1455).
Planned 2026-09-15 (user, high priority); the header said NOT STARTED until 2026-09-24.
**P0 (the measure seam) now ships as part of [dir-lib-10.md](dir-lib-10.md) D1**, the same DIR.Lib release
that adds the input router. That plan's T3 is this plan's P3 and P5, plus the chrome lines of its Acceptance this plan
does not cover (hover from the tree, the drag flags: #1489; the one tooltip painter landed with DIR.Lib 11.12, #1446).
The tone popover (`ImageRendererBase.TonePanel.cs`, shipped 8.1) is the worked example of the target
shape and the only viewer overlay already in it.

## The problem, in the user's words

> "that thing where we widen all buttons to avoid flicker is a bit of a hack but i do see it helps
> keeping mouse clicks stable so we can keep it. I just don't like its actually just a work-around"

> "there's still a lot of box calc going on for my tests"

> "its not just cursor += h, but box width calc, non-DIR.Lib etc side text measurements, unions of all
> possible values, etc, all should be handled by the engine"

> "no need to fix this all now but we should have a plan for this, high prio"

## What the engine already does

`DIR.Lib.Layout` measures and places a tree of `Layout.Node`, and `PixelWidgetBase` binds each node's
`Hit` to the rect the engine arranged for it, so **draw position and hit region cannot drift**. It
already owns every part of what the chrome is doing by hand:

| the chrome does | the engine offers |
|---|---|
| `y += rowH + gap` down a panel | `VStack(...).WithGap(g)` |
| summing a box height from the same constants the body draws with | `Layout.Engine.Measure(tree, available, ctx)` |
| `MeasureText(label, size)` to place the next thing | intrinsic `Auto` sizing, `Star(weight, min, max)` |
| a union of every label a control can show | `widthSample:` on the node |
| `RegisterClickable(x, y, w, h, hit, onClick)` beside a `DrawText` at the same numbers | `.Clickable(hit, onClick, cursor)` on the node |
| ellipsising against a budget worked out at the call site | `TextTrim` on the run |

## The four smells, counted 2026-09-15

Across `TianWen.UI.Abstractions`, `TianWen.UI.Shared` and `TianWen.UI.Gui`:

| smell | count | where the worst of it is |
|---|---|---|
| `MeasureText` outside the engine | 47 call sites in 16 files on 2026-09-15 morning; **55 in 16** by the same evening's recount in [dir-lib-10.md](dir-lib-10.md) (45 / 6 / 4 across Abstractions / Shared / Gui) | `ImageRendererBase.cs` (11), `VkSkyMapTab.cs` (6), `ImageRendererBase.Toolbar.cs` (6), `.WhiteBalancePanel.cs` (5) |
| hand-advanced cursor (`y +=`, `ref float y`) | 31 lines in 8 files | `ImageRendererBase.cs` (9), `LiveSessionTab.Polar.cs` (7), `.InfoPanel.cs` (5) |
| width union over every possible value | 3 | `ReservedLabelWidth` (Zoom, Enhance), `ResetLabels`, `SpccLabels` |
| a test that SWEEPS the surface to find regions | 2 files | `ViewerWhiteBalancePopoverTests`, `ViewerInfoPanelCollapseTests` |

Adoption for contrast: 22 of 165 files in `TianWen.UI.Abstractions` call `RenderLayout` /
`ArrangeLayout` / `PaintLayout` at all. The Equipment tab, the planner frame and the Home board are on
the engine; the viewer chrome, the live-session panels and the sky-map tab are not.

## Why it is worth doing, measured rather than argued

Two bugs, both of the same shape, both found by eye rather than by a test:

- **The toolbar drift.** The bar is one left-packed run, so a button's x is the sum of every width
  before it. A wheel zoom walked the Zoom label across "Fit", a ratio and a percentage, and **Crop,
  Overlays, Stars and Enhance each moved by exactly 26.4 px**, measured from two inspector snapshots
  one zoom apart. `ReservedLabelWidth` freezes the inputs to that sum for the two buttons someone
  noticed; every other stateful label still moves the run, just less often.
- **A line out of its own box.** The tone popover's first draft sized itself from a hand-kept list of
  the strings it might show, and the soft-clip heading was not on the list, so the heading ran past the
  right edge of the panel drawing it. Rebuilt as a tree, the box IS the measure and the case cannot
  arise. Pinned by `ViewerTonePopoverTests.EveryArrangedNodeFitsInsideThePanelAndThePanelFitsOnScreen`.

And the cost the user actually named: **a hand-laid-out panel forces its test to redo the arithmetic**.
`ViewerWhiteBalancePopoverTests` sweeps 900 x 700 pixels asking `HitTest` at every point, because there
is no other way to learn where the panel put anything -- and its own remarks record a day lost to that
scan guessing a column. The tone tests ask `ToneLayoutForTest` instead and name nodes.

## Phasing

Each phase is independently landable and independently useful; none is a big-bang rewrite.

### P0: a measure seam on the widget base (SMALL, unblocks the rest)

**DONE (shipped in DIR.Lib 9.2), and ADOPTED 2026-09-16.** The seam existed but the two panels it was
added for still built a `PixelMeasureContext` by hand -- the "second statement of the font and the scale"
its own remarks warn about. Both now call `MeasureContext()`; there is no `new PixelMeasureContext` left
in tianwen.

`Layout.Engine.Measure` is public but `PixelWidgetBase.DefaultContext` is private, so a consumer that
wants "how big is this tree" has to build a `PixelMeasureContext` by hand (which is what the tone panel
does today). Add `protected Size<float> MeasureLayout(Layout.Node root, Size<float> available)` beside
`ArrangeLayout`, and a `protected PixelMeasureContext<TSurface> MeasureContext()` for the case where
measure, arrange and paint must share one context.

**This is a DIR.Lib change, so it rides the release chain** (`/release-lib DIR.Lib` then Console.Lib
and SdlVulkan.Renderer, then the pin here). Nothing else in this plan needs a sibling release.

### P1: the popovers and the info strip (MEDIUM)

**DONE 2026-09-16.** The white-balance panel and both sweeping tests were already converted by T2 -- they
read arranged regions now, not a 900x700 pixel scan. What remained was the wavelet block in
`InfoPanel.cs`, and it was the whole smell at once: a `ref float y` cursor, `MeasureText` per button
width, and `FillRect` + `DrawText` + `RegisterClickable` written separately so the drawn rect and the hit
rect could drift. It is `Content.Slider` now, and the drag machinery behind it -- `WaveletSliderHit`
(the type), `ViewerState.WaveletDragBand`, `BeginWaveletDragAt`, `WaveletTrackRect`,
`UpdateWaveletDrag`, and four dispatcher blocks across two hosts -- is deleted rather than moved.
`InfoPanel.cs`: `MeasureText` 4 -> 0, `RegisterClickable` 2 -> 0.

**The rest of the strip, 2026-10-24.** It was still laid by hand around those trees: a `ref float y` cursor through
`DrawSectionHeading`, `DrawTable`, `DrawWrappedTextLine` and `TextLineAdvance`. Asked to open the Statistics table
only when the strip has the room for it, the first cut summed the table, the room below it (measured off the PREVIOUS
frame's paint) and a hand reserve for the Cursor readout, and the review rightly called that the engine's job. The strip
is one tree now (`BuildInfoStrip`): the table opens when the engine's measure of the strip WITH it fits the panel, the
Cursor readout sits at the bottom under a spacer with its room kept by the readout's own widest lines
(`InfoPanelData.GetWidestCursorLines`), and every hand-laid helper above is deleted (`y +=` in `InfoPanel.cs` and
`ImageRendererBase.cs`: 5 and 9 -> 0). One engine limit was met on the way: a Stack measures each child against the WHOLE
available width, not what its siblings leave, so a `WrapH` beside a label in a row measures a line short whenever it
wraps near the edge, and a line is wrapped whole instead. That is DIR.Lib's to fix.

`ImageRendererBase.WhiteBalancePanel.cs` and `ImageRendererBase.InfoPanel.cs`, the two that already
have a tree-shaped body and a hand-summed box. The white-balance panel is the direct analogue of the
tone popover and should end up looking like it: one `BuildWhiteBalanceTree`, the box from the measure,
the sliders as keyed `Fill` leaves, `ResetLabels` / `SpccLabels` replaced by `widthSample:` on the
button nodes. **Its test then stops sweeping**, which is the acceptance test for this phase: delete the
window scan, read arranged nodes, and the suite must still be green.

### P2: the toolbar, which is where `ReservedLabelWidth` dies (MEDIUM, the visible win)

**Layout half DONE 2026-09-16.** The run is a flow the engine lays out; `WalkToolbarRows` and the
`_toolbarSlots` cache are gone, and all 16 `ViewerToolbarLayoutTests` pass UNCHANGED. It needed three
additions to `Node.Wrap`, because the bar was hand-writing three things the engine could not say:

| the bar's rule | now |
|---|---|
| only row one stops short of the help button | `FirstLineReserve` |
| a group gap that does not lead a wrapped row | `LeadingGap` (on the child) |
| past two rows the tail is DROPPED, not clipped | `MaxLines` |

**None of the three is a `Dock`, and that is the point.** A dock reserves its strip on EVERY line, so
the wrapped row narrows and buttons that fit today start being dropped --
`AnOrdinaryWindowWrapsToASecondRowInsteadOfDroppingButtons` is the pin that catches it. `MaxLines`
drops rather than clips for the same reason a dropped button must not be merely invisible: a clipped
child still registers its region and keeps taking the clicks aimed at whatever covers it.

**`ReservedLabelWidth` stays, and the reason is now MEASURED on both sides rather than argued.** This
document said deleting it follows from every button being at its widest state. The method's own remarks
said the opposite -- that "reserving room for every variant would spend width the run does not have --
it already wraps to a second row on a narrow window". **The remarks are right and this document was
wrong**, and the first probe of it was wrong too, for the ordinary reason: it was taken at one width.

Built the whole thing to find out (2026-09-16). Every varying button got a candidate list -- the zoom
menu, the three link modes wrapped in "Auto (x)", the debayer algorithms, the `ChannelView` enum, the
solve glyphs, the enhance backends, the neutralisation method with its percentage, and the
`StretchParameters` PRESETS, which turn out to enumerate after a free-text guess had cost 92 px for
nothing. `ReservedLabelWidth` was deleted and the width rule became one universal
`max(live, widest candidate)`.

| | left run, 19 buttons | placed at 1400 | at 1150 | **at 800** |
|---|---|---|---|---|
| reserving two buttons (today) | 1250.7 px | 19 | 19 | **19** |
| reserving every varying button | 1646.5 px | 19 | 19 | **16** |

**+395.8 px, +31.6%, and at an 800 px window three buttons drop off the end** -- one of them
`WhiteBalance`, caught by `ViewerWhiteBalancePopoverTests` at its `windowW: 800` case rather than by
anything in the toolbar's own suite. A dropped button is not a smaller button: `MaxLines` removes it
from the tree, so it is unreachable, and trading a drift nobody dies of for a control that is simply
gone is the wrong way round.

Two things worth keeping from the attempt:

- **The `StretchParams` label enumerates** (`StretchParameters.Presets`), so the "not all of them
  enumerate" objection is smaller than it looked -- it is really only `Stars`, a count with no bound.
- **`ViewerToolbarLayoutTests.TheHelpButtonDoesNotMoveWhenANeighbourRelabels` fails against the fix**,
  because its guard-the-guard line asserts the button WIDENS on a relabel. Under widest-state sizing it
  cannot, so the test has to be rewritten to assert three equal widths across `Linked` / `Unlinked` /
  `Auto` -- `Auto` being the longest label, which is what stops three equal widths being a coincidence.
  That rewrite is right whenever this does land.

**So the deletion is not blocked on width alone, it is blocked on the narrow case having an answer
other than dropping.** That answer is `TextTrim` on a declared button -- ellipsise the label when the
run runs out of room instead of losing the whole control -- and `Text.Trim` has zero uses anywhere in
tianwen today. Which puts the removal back where the paragraph below already puts it: it needs the
buttons to BE nodes.

**Superseded by the measurement above** (2026-09-16): `ReservedLabelWidth` stays, labelled in the code as a
workaround kept on purpose (#604). The design below is the one that would let it go, once a declared button can trim
its label rather than drop off the run; it is kept for that, not as a step to take.

Lay the bar out as a `WrapH` of buttons (it already wraps by hand on a narrow window) with each button
a node carrying its own `widthSample` -- its widest state, stated once, on the node, rather than
computed in a switch. Two consequences worth stating in advance:

- **`ReservedLabelWidth` is then unnecessary rather than merely narrow.** The reservation exists to
  stop a width change propagating; if every button's width is already its widest state, nothing
  propagates and the workaround has nothing to do. Delete it in the same commit; leaving it would be
  two mechanisms for one rule.
- **`ViewerToolbarLayoutTests` is the pin and must stay green unchanged.** It already asserts that the
  help button does not move when a neighbour relabels -- the exact property this phase makes
  structural. If it needs editing to pass, that is a signal the layout changed meaning, not a chore.

### P3: the live-session panels and the sky-map tab (LARGER, lower value)

**Re-counted 2026-09-16: the named targets are already clear.** `LiveSessionTab.Polar.cs` (7 cursor
lines when this was written), `.Panels.cs`, `.Flats.cs` and `GuiderTab.cs` no longer call `MeasureText`
or carry a `ref float y` at all -- earlier waves took them. What is actually left, ranked:

| file | `MeasureText` | `ref float y` |
|---|---|---|
| `ImageRendererBase.cs` | 11 | 5 |
| `VkSkyMapTab.cs` | 6 | 0 |
| `ImageRendererBase.Toolbar.cs` | 6 | 0 |
| `ImageRendererBase.Overlays.cs` | 5 | 0 |
| the other nine | 1-3 each | 0 |

**Corrected 2026-10-10: the live-session panels are NOT clear.** The 2026-09-16 recount counted only the two
smells above, and these files got past both: they place text by `DrawText` at hand coordinates, which neither
a `MeasureText` count nor a `ref float y` count sees. A review of the UI against DIR.Lib 11.8 found, still
hand-placed:

| file | what is still placed by hand |
|---|---|
| `LiveSessionTab.Panels.cs` | the solve readout, and the `y +=` cursor and hand-computed first row the exposure log and the focus history stand by. **Their lines are declared since 2026-12-23** (columns as shares, a name's ellipsis with the whole of it on hover, where `[..10]` cut it) |
| `LiveSessionTab.Flats.cs` | **Done 2026-12-23**, with the other half of the same panel: the running rows were a `y` cursor and a hand `buttonY` |
| `LiveSessionTab.Polar.cs` | **Done 2026-12-23**: about ten text and LED rows were drawn inside one raster `Fill`; only a bar's needle is painted now |
| `GuiderTab.cs` | the calibration table (`RenderCalibrationText`, `y` anchored from the bottom, `y += lineH`) |
| `LiveSessionTab.cs` | **Done 2026-12-23**: the frame (strips, the telescopes' panels, picker, picture, right panel) was carved by arithmetic and is one tree of leaves (`Frame`). The panels are `WStarUpToContent`, so the picture gives way first, then the panel without the buttons |
| `SessionTimelineRenderer.cs` | **Done 2026-12-23**: the bars, the needle and the hours each worked out the strip's place; it is one tree (`Strip`) with two leaves left to paint, the needle over the bars and the hours under them |

**Tracked by #367; the live-session and guider panels by #1455.** Re-counted 2026-10-11: `MeasureText` 39 calls
across 11 files (`VkSkyMapTab.cs` down to 4, `ImageRendererBase.Overlays.cs` to 3), and `ref float y` in 8
signatures: `ImageRendererBase.cs` 5, the best-stack panel 2 and the info panel 1.

So P3's scope is the viewer's own core file, the sky-map tab, and these panels. They are still reports rather
than controls, so the drift costs less, and they can still come piecemeal. P4's ratchet does not cover them,
since it counts the same two smells.

### P4: a guard, so it does not come back (SMALL)

**DONE 2026-09-16** -- `ChromeMeasuresThroughTheEngineTests`. It could not demand zero (46 calls across
13 files), so it is a RATCHET: a per-file allowance that fails on any increase, a hard refusal for any
NEW file, and a third test that fails when an allowance is no longer earned -- debt that has been paid,
where leaving the number behind lets it be re-spent silently. Verified to bite both ways before being
trusted.

A test over the widget assemblies asserting that a file which paints chrome does not call `MeasureText`
-- allow-listed for the genuine escape hatches (an overlay label placed against a star's ellipse, the
file list's ellipsis budget, anything inside a `drawFill`). Without it the count goes back up one
convenient call at a time, which is how it got to 47.

### P5: a text leaf measures its line box, so a button needs no RowH (DIR.Lib)

**Added 2026-10-02, tracked by #1490** (split from #367 on 2026-10-11). The engine measures a text by its INK: both renderers' `MeasureText`
(`RgbaImageRenderer`, SdlVulkan.Renderer's `VkRenderer`) return the widest ascent plus descent of the glyphs drawn, so
"LOG" measures its cap height (11 px at 18 px type), a label with a descender measures more, and two buttons side by
side measure differently by what they say. So every declared text control states its height by hand, as a line box:
`.RowH(BaseFontSize + gap)`, 31 sites across 11 files on 2026-10-02 (the tone, white balance and best-stack panels,
the histogram's LOG toggle, the equipment tab's tables and forms). That is the same arithmetic this plan exists to
remove, one level down: when the histogram's LOG button became a node whose box the engine measures, its width came
from the label and its height still had to be written out, or it shrank from 22 px to 15.

The fix is in DIR.Lib, not here: a text leaf measures to its FACE's line box (the font's ascent plus descent at that
size, whatever glyphs it holds), and the ink stays available to what needs it (a label placed against a star's
ellipse). Then a text button is `.PadX(gap)` plus a vertical padding of its own, and the `RowH` constants go. The
cost is that it moves the measured height of every text node in every layout, the GUI's, the viewer's and the web
host's, so it is a DIR.Lib release with a sweep of what moved (the viewer and GUI tabs compared before and after),
never a quiet change; a terminal's cell-authored tree measures in cells and should not move at all.

**Where the change sits, and what waits on it (read 2026-10-12, #1489).** The height a text leaf gets is
`PixelMeasureContext.MeasureText`'s, which returns the renderer's ink (and one em, not a line box, when there is no
font); the line box is `TextBaseline.LineHeight`, the 1.3 em every renderer's `DrawText` already lays a line out in.
So the change is that context returning the line box for the height while the renderers' `MeasureText` keeps the ink.
The file list's rows wait on it: a row is a node since #1489, but its name is still drawn into its fill at `RowTextY`,
because no leaf reproduces that pixel today. Centred by `vAlign: Center` in the row's rect, `DrawText` centres the
line box inside a `RectInt` whose top was truncated, so the run starts at `(int)rowY + (rowH - 1.3 em) / 2`, where the
hand-drawn row truncates the centred top itself, `(int)(rowY + (rowH - 1.3 em) / 2)`: a pixel apart on a row whose top
is fractional. Once a leaf measures its line box, its own rect is 1.3 em tall, the row's `CrossAlign.Center` places it
at the centred top, and it draws top-aligned from there, which is the hand row to the pixel. The file list's header and
the info panel's section headings are text leaves already (top-aligned with `vAlign: Near`, which needs no line box).

**Shipped 2026-10-13 (#1490, PR #1555).** DIR.Lib 11.20 measures a pixel layout's text leaf by its face's line box
(`TextBaseline.LineHeight`, 1.3 em) for its height; the renderers' `MeasureText` still answers ink. TianWen pins
`11.20.*`, and no other sibling needed a bump. Every hand line box around a text leaf is gone:

| form | where | now |
|---|---|---|
| `.RowH(BaseFontSize + gap)` | best-stack panel (5), info panel's wavelet rows and wrapped words (3), white balance (2), tone (1) | `.WStar()`: the row is its line box (RowH also made the width Star) |
| the tone panel's local `rowH`, `.RowH(small + gap)` | tone popover (6) | `.WStar()` |
| `.RowH(fontSize + n)` | histogram's LOG (1), night calendar (4) | LOG is its padding; the calendar's lines `.WStar()` |
| `.RowH(fontSize * k)`, `lineH = fontSize * k` | guider's "Star Profile", the profile switch notice's words | a plain line box |
| a `*LineH` constant on text | the guider's stats table | the 1.6 em pitch is a CONTAINER's height with its text centred in it (`StatsPitch`), never a padding worked out from the line box |
| `HFixed(fontSize * k)` | the file list's hover plate (`* 1.3f`), the planner's Show in atlas (`* 1.6f`) | deleted (exactly the line box); `.Pad(8f, 3f)`, the same 22.4 |
| a hand-measured advance | white balance provenance lines, `RowH(TextLineAdvance)` | `.WStar()` |

A text button is its padding (`PanelButton` lost its `.HStar()`, whose reason was the ink). Every rect the change moved
is in [viewer-layout-engine-p5/](viewer-layout-engine-p5/): `LayoutRectSweep` (Lib.Tests) arranges the viewer (info
panel, histogram, planetary panels, tone and white balance popovers), the night calendar and the Guider and Live
Session tabs at DPI 1 and 1.5 and dumps every arranged node (`TIANWEN_LAYOUT_SWEEP` names the file). `before.txt` is at
11.18, `after-bump.txt` at 11.20 with no edit (90 text leaves grow, clamped by their hand rows; no container moves),
`after.txt` after the edits. What moved, all of it to the line box (heights in device pixels, as the dumps give them):

| what | 1x | 1.5x | why |
|---|---|---|---|
| a viewer panel row (wavelet, white balance, tone dials, best stack) | 24 to 23.4, adding up down a panel (the sixth wavelet band 8.1 higher) | 36 to 35.1 (12.15 higher) | the hand box was 18 + 6; an 18 px face's line box is 1.3 em |
| the tone popover's 0.85 em rows | 24, 18.3 or 21.3 to 19.89 | x 1.5 | each takes its own line box, not the body text's |
| the histogram's LOG | 22 to 23.4 | 33 to 35.1 | the hand box was shorter than the line its text draws in |
| the white balance provenance lines (calibrated only) | 22 to 23.4 a line; the popover 152 to 152.4 | 46.5 to 35.1 a line; the popover 255 to 228.6, its buttons 25.5 higher | the old row, `TextLineAdvance`, was DEVICE pixels (the face plus 2, 31 at 1.5x) handed to `RowH` as design units, so scaled twice: 1.5 x 31 = 46.5 against the right 1.5 x 23.4 = 35.1 |
| the night calendar | detail block 4.5 shorter, cells 0.1, grid unmoved | 6.75, 0.15 | its lines take their line box |
| the guider | stats rows unmoved; "Star Profile" 19.6 to 15.47 | 29.4 to 23.21 | the stats keep their 1.6 em pitch; the heading is its line box (`GuiderTabLayoutTests` reads it so) |

Left, and why:
- **The toolbar label's `HFixed(ToolbarFontSize)`** (`ImageRendererBase.Toolbar.cs`, `ToolbarButtonNode`): a one-em box
  centred in the button on purpose, where the hand painter put it. Without it every label's ink moves about 0.15 em, a
  visible change for the owner to decide; a follow-up of #1555.
- **`ObjectInfoPanel`'s `RowH(DesignRowHeight)` rows** (1.35 em): the panel's height is summed by hand from that
  constant (`DesignTitleRowHeight + DesignRowHeight * (RowCount - 1)`), so a padding would only restate it. P3's.
- **Literal row heights** not derived from a font (the calendar's 26 header and 18 weekday strip, `BaseRowHeight`,
  `BaseItemHeight`, `SharingRowHeight`) and spacers: not line boxes.
- **The file list's rows (`RowTextY`, #1489)** are UNBLOCKED, by the reasoning above: a name leaf is now 1.3 em tall, so
  the row's `CrossAlign.Center` puts it where `RowTextY` draws. Not converted here.

## The unit rule this uncovered, which is the cost of adopting the engine

**A declared tree is authored in DESIGN units.** The measure context turns them into device pixels,
so a value that is ALREADY device pixels gets the scale applied a second time. The viewer's
`FontSize` is `BaseFontSize * DpiScale`, and P0/P1 handed it straight to a tree measured through
`MeasureContext()`, whose scale is `DpiScale`: the popover text rendered at
`BaseFontSize * DpiScale^2`.

Measured at 2x DPI, before the fix: the tone popover was **3.85x wider and 3.26x taller** than at 1x
instead of 2x. The two ratios differ because the gaps beside the text (`ToneGap`, `WbGap`,
`WaveletGap`) are plain constants and scaled only ONCE -- so every part of the panel was internally
consistent, it simply did not match the chrome around it. `.Pad(PanelPadding / Scale.X)` was the same
fact half-discovered: the padding had already been divided back out by hand and the fonts left alone.

**Every viewer test runs at `DpiScale = 1f`, where squaring the scale is the identity.** That is why
it shipped, and why the regression test (`ThePanelScalesLinearlyWithTheDpiScale`) renders at 1x AND
2x -- a single scale can never see it.

What this means for the phases still to come: converting a hand-laid panel is not only "move the
arithmetic onto the tree". The constants the old painter used are device pixels by the time they
reach it, and each one has to go back to its `Base*` form on the way onto a node. The exception is a
tree arranged at `DesignScale.One` -- which is what `ImageRendererBase.Toolbar.cs` does, because
every measurement in that file is already device pixels and there is no `Base*` form to return to.

A sweep for the rest of it -- every property whose body multiplies by `DpiScale`, matched against the
extents handed to declared nodes -- found no other site on 2026-09-16. `SessionConfigStyle` already passes
`BaseFontSize`, which is the shape to copy. **It came back anyway**: the histogram's LOG label, made a node
on 2026-10-01, was given `ToolbarFontSize` and read "L..." at 2x. So the sweep is a test now,
`DeclaredLayoutTakesDesignUnitsTests`: a statement that builds a node may not name a device-pixel property
of its own class unless the tree is arranged at `DesignScale.One` (the toolbar's file is listed, with its
reason). A pattern misses a device-pixel value carried through a local or a parameter, and a box summed by
hand beside a declared node is not a pattern at all, so the `/chrome-review` skill runs a reviewer agent
(Sonnet, read-only, `.claude/agents/chrome-review.md`) over a branch's diff for those. Nobody has to remember
to: CI runs it on every non-draft PR that touches a `.cs` or `.razor` file of the five UI projects
(`.github/workflows/chrome-review.yml`, which replaced a session Stop hook on 2026-11-19) and fails the check on a
high-confidence finding. A later push that leaves the PR's UI diff as it was is not reviewed again (the UI
projects' files and the changed tests that use a `TianWen.UI` namespace, the chrome tests the agent's rule 4 reads):
the review's comment carries a hash of the diff it read and the count it found, and the check answers from that. The
count is read
off the report's own `confidence:` lines, one per finding, not from a second tally the agent writes (#2295). A PR
that changes the workflow file itself cannot be reviewed there (the review action refuses a workflow that differs from
the default branch's); its check says so and fails, and the workflow change belongs in a PR that touches no UI file.
Measured on its first two runs, a review costs one to two minutes and 105k to 165k tokens; it found nothing in
the fixed branch and, blind to which commit was wrong, all three faults of the one that shipped the LOG label
(its own instructions describe that incident, so this shows the checklist reads the shape, not that it finds a new one).

## What this does NOT do

- **It does not touch the picture.** Every number in the image pipeline, the stretch and the overlays
  is unaffected; this is about where chrome rectangles come from.
- **It does not make the engine draw the sliders, the sky map or the chart.** Those stay `Fill` leaves
  the engine places and the widget paints, which is what the escape hatch is for.
- **It does not chase the 47 call sites for their own sake.** A measurement inside a `drawFill`, or one
  placing a label against a rotated ellipse on the image, is not chrome arithmetic and is fine.
- **It is not a visual redesign.** Every phase should be pixel-boring; the tone popover was the one
  place a layout change was also a design change, and that shipped with 8.1.

## Where the pieces are

| piece | where |
|---|---|
| the engine | `DIR.Lib.Layout` (`Builder`, `Node`, `Engine.Measure` / `Engine.Arrange`) |
| the widget seam | `DIR.Lib.PixelWidgetBase` (`ArrangeLayout`, `PaintLayout`, `RenderLayout`) |
| the worked example | `TianWen.UI.Abstractions/ImageRendererBase.TonePanel.cs` + `ViewerTonePopoverTests` |
| the workaround kept on purpose (P2, #604) | `ImageRendererBase.Toolbar.cs`, `ReservedLabelWidth` |
| the panels to convert | `ImageRendererBase.WhiteBalancePanel.cs`, `.InfoPanel.cs`, `LiveSessionTab.*` |
| the rules | `CLAUDE.md`, "Layout DSL"; the five traps are listed there and all still apply |
