# Widgets and Controls

Taxonomy of the UI component layers (2026-07-21, post interaction-primitives P4). The distinction is
load-bearing: **widgets** own a screen region and receive host-routed input; **controls** are reusable
interaction/display elements a widget delegates to, and never receive host routing themselves. The
interaction-primitives project ([../plans/interaction-primitives.md](../plans/interaction-primitives.md))
is exactly the control layer -- "needs treatment" always means *a widget hand-rolling logic that should
be a control*.

## Contracts

| Layer | Contract | Input | Paint |
|---|---|---|---|
| Widget (pixel hosts) | `PixelWidgetBase<TSurface>` (DIR.Lib) | every host routes through `DIR.Lib.InputRouter`, which walks the regions the last paint registered and offers what none of them claimed to the widget's own `HandleInput`. `IPixelWidget.HitTestAndDispatch` is GONE (10.0) -- a widget that hit-tests AND runs the handler is a second dispatcher over the same rects, and the two `tianwen-fits` and the GUI tab carried disagreed about what a toolbar press means. `HitTest` stays, for asking WHAT is under a point without running it | layout DSL / draw helpers; registers clickables |
| Widget (TUI) | `ITuiTab` / `TuiTabBase` (TianWen.Cli) | keyboard only, over Console.Lib widgets | Console.Lib |
| Control | plain class/struct/static, no base | the OWNING widget forwards events (`controller.HandleInput(evt)`) or wires callbacks | either draws via caller-passed delegates (`DrawScrollBar(FillRect)`) or is state-only |

Input flow (pixel hosts):

```mermaid
flowchart LR
    SDL[SDL event] --> Pump[SdlEventLoop pump]
    Pump --> DP["SdlWindowView.DispatchPointer*<br/>(one fan-out: legacy callbacks + OnPointerInput)"]
    Insp[DebugInspector click/drag/scroll/press_hold] --> DP
    DP --> App["app OnPointerInput switch (Program.cs)"]
    App --> Host["GuiEventHandlerBase / viewer self-dispatch"]
    Host -->|registered clickable wins| Click[ClickableRegion OnClick / HitResult]
    Host -->|unclaimed press falls through| HI["widget HandleInput"]
    HI --> Ctl["controls: ListScrollController / TapOrDragGesture / PanZoomController / TrackSlider"]
```

`SdlWindowView.DispatchPointer{Down,Move,Up,Wheel}` is the single synthesis point (SdlVulkan.Renderer
6.28): real release coordinates on MouseUp, SDL button byte mapped to `MouseButton`, and the
DebugInspector routes through the same methods -- synthesized input can never drift from real input.

## Widget inventory

Re-counted 2026-10-10 against DIR.Lib 11.8, when the "none" this table used to give the four tabs was found
to be out of date: it counted inline scroll, drag and gesture math, and the hand-placed rows were never in it.

| Widget | Project | Interactive surfaces | Hand-rolled logic left |
|---|---|---|---|
| `PlannerTab` | UI.Abstractions | target list, handoff sliders, search box + autocomplete, chart (display) | the details panel's rows (nodes, but their heights are shared out beside the tree) and the list header strips placed by offset; sliders/search are controls |
| `EquipmentTab` | UI.Abstractions | device list, segment buttons, confirm strips | the device-list rows (badge, name, source and dot as hand columns) |
| `SessionTab` | UI.Abstractions | config panel, text inputs | whether a row's words are cut, asked by a second measurement (`WidthOfWords`) for the tooltip that says them whole; the form and the observation list both scroll in the engine |
| `LiveSessionTab` | UI.Abstractions | exposure log, preview pan/zoom, charts (display) | the solve readout, and the cursor the exposure log and the focus history stand by (`viewer-layout-engine.md` P3). Scroll is `ListScrollController` (P4), preview `PanZoomController` (P5) |
| `NotificationsTab` | UI.Abstractions | DIR.Lib's list frame (`NotificationsLayout.BuildList`, drawn from `NotificationsProjection`: heading, Clear, scrolled rows), the desktop-alert choice above it | none. It has no row, heading, Clear or scroll code; above the list it keeps only the alert choice and, on a rig's view, the rig's name. Clear on a rig's view hides its notes on this computer only (the node keeps them) |
| `GuiderTab` | UI.Abstractions | none (`HandleInput => false`) | none |
| `SkyMapTab` | UI.Abstractions | map pan + click-vs-drag, wheel/pinch FOV zoom, F3 search modal | none (click-vs-drag on `TapOrDragGesture`, P5); FOV zoom stays custom by design (unproject-based, not pixel pan-zoom) |
| `ImageRendererBase` -> `VkImageRenderer` | UI.Abstractions -> UI.Shared | file list, WB/wavelet/scrub sliders, viewport pan/zoom, resize divider, before/after split divider, toolbar dropdown, histogram | no drag flags (#1489): the WB, wavelet and scrub drags are `Content.Slider` leaves and both dividers self-dragging `Layout.Builder.Split`s (DIR.Lib 11.18); the toolbar buttons, the file list's header and rows and the info panel's headings are nodes, while the info panel's body and the transport's readout are still hand-painted (T3); the split's state is `SplitCompareController`'s |
| `VkPlanetaryTab` (extends `VkImageRenderer`) | UI.Gui | PiP ROI drag + inherited viewer surfaces | PiP drag (drag-to-position; gesture adoption optional) |
| `PixelMenuWidget` | DIR.Lib | dropdown menu list | clip-only by design |
| `TuiPlanner/Equipment/Session/LiveSession/GuiderTab`, `TuiTabBar` | Cli/Tui | keyboard | n/a (pointer primitives do not apply) |
| `TuiNotificationsTab` | Cli/Tui | DIR.Lib's list frame (`NotificationsLayout.BuildList`) drawn in cells from the same `NotificationsProjection` as the GUI's tab, arranged pixel-authored; one status-bar row below, and on a rig's view a one-row line naming the rig | Up/Down one row, PgUp/PgDn a page, Home/End, wheel; all through the list's `ListScroll` (Mode None, atom one cell row). C and a click on the list's Clear both end in `NotificationsProjection.ClearShown`, on every view. No ScrollableList, no row type of its own |

Viewer hosts: the ONE `ImageRendererBase` serves tianwen-fits (standalone), the GUI viewer tab, and the
chromeless Live Session / polar / guide-cam previews (`ViewerState.HideChrome`).

## Control inventory

| Control | Lives in | Used by | Notes |
|---|---|---|---|
| `ListScrollController` | DIR.Lib | Planner, Equipment, Session config, LiveSession log, FITS FileList | the "atom" scroll model; fully adopted (5/5 lists; the Notifications tab's list scrolls through DIR.Lib's `NotificationsState`). Its bar has the library's fixed blue-grey unless the palette's colours are stated: `GuiTheme.Themed(scroll)`, and `GuiTheme.Themed(menu)` for a drop-down (`EveryScrollBarIsThemedTests`) |
| `TapOrDragGesture` | DIR.Lib | `ListScrollController` (internal), `SkyMapTab` click-vs-drag | adopted (P5) |
| `PanZoomController` | DIR.Lib | `ImageRendererBase` viewport, `LiveSessionTab` preview | adopted (P5); gesture on the controller, display transform stays on `ViewerState` (seed per gesture, write back) |
| `ClickableRegion` / `HitResult` + Layout `.Clickable` | DIR.Lib | everything | the universal button/row primitive |
| `TextInputState` | DIR.Lib | planner search, sky-map F3, session config, equipment | state + callback contract (`OnCommit/OnCancel/OnTextChanged/OnKeyOverride`) |
| `DropdownMenuState` | DIR.Lib | viewer toolbar dropdowns, `PixelMenuWidget` | clip-only; controller adoption deferred until a menu overflows |
| `TrackSlider` (`DrawTrackSlider` + `TrackFrac`) | **DIR.Lib** (`PixelWidgetBase`, U1 of [../plans/controls-upstreaming.md](../plans/controls-upstreaming.md)) | WB, 6 wavelet layers, SER scrub | promoted; there is no `ImageRendererBase.TrackSlider.cs` any more. A new track-style control calls `DrawTrackSlider` / `TrackFrac`, never re-triplicates the bar/fill/handle/clamp math |
| `TextInputInteraction` | **DIR.Lib** (U6, shipped 2026-08-14) | all text inputs, all three hosts | key routing/clipboard/suggestion-cycling over `TextInputState`; reads the focused field from `ctx.Focus.Current` and takes `KeyContext.TabFields` as a callback, so no `IPixelWidget` appears in it |
| `PlannerSearchInteraction` | tianwen (UI.Abstractions) | planner search box | callback wiring over `TextInputState`; candidate subclass of a DIR.Lib search base |
| sky-map F3 search (`SkyMapSearchState` + `SkyMapTab.Search`) | tianwen (UI.Abstractions) | sky map | same shape as planner search (input + results + selected index + key-nav + commit); second subclass candidate |
| `PlannerSliderInteraction` | tianwen (UI.Abstractions) | planner handoff sliders | click-to-place semantics; deliberately NOT on `TapOrDragGesture` |
| `SplitCompareController` | tianwen (UI.Abstractions) | viewer before/after split | owns divider position + drag + mode + pinned settings; arms its own drag from the region it paints. DIR.Lib promotion candidate (the drag half has no domain dependency) |
| `AltitudeChartRenderer`, `GuideGraphRenderer` | tianwen (UI.Abstractions) | planner, guider | display-only |
| `ScrollableList` | Console.Lib | TUI tabs | keyboard row scroller; thumb formula already unified into `ListScrollController` at P1 |
| `Layout.Builder.ButtonGroup<T>` | **DIR.Lib** (11.1) | Home view selector, Tie breaker, device On/Off | segmented control; the style owns the chosen fill, every segment swallows its press, only an actionable one lights, a null `onSelect` is a display (press falls through) |
| `Layout.Builder.Checkbox` | **DIR.Lib** (11.1) | none: what is on or off is a `Switch` (DSN-1's family, below) | drawn `IconKind.Check` in a well, whole row toggles; same hover / disabled / display rules as the group |
| `Node.DoubleClickable` | **DIR.Lib** (11.1) | Home cards and rows, Session exposure cell | runs on the second press IN PLACE of the click; no press handler reading `Clicks` |

## Rules

1. **Widgets delegate; controls implement.** A widget carrying inline scroll/drag/tap/pan-zoom math is a
   defect of layering -- adopt (or create) a control.

   **A drag is not just math, it is state plus three handler branches, and that is the part that bites.**
   The shape to avoid is a flag on the shared view state (`IsResizingFileList`, `WaveletDragBand`
   (since converted), `IsScrubbing`) plus a press, a move and a release branch. It costs more than it
   looks, because **the viewer has TWO press dispatchers** -- the embedded host routes through
   `HandleInput`, and `tianwen-fits`'s `Program.cs` has its own for dropdowns and DI-backed actions -- so
   every such branch has to be written twice and nothing connects the copies. The before/after split
   divider was added to one of them and silently did nothing in the other: it drew, it stated a resize
   cursor, and it could not be dragged.

   **A control avoids every branch.** Declare it, and let the press it declares own the drag: a node's
   `OnPress` returns a `DragCapture`, and the router delivers that capture's moves and release in every host, so
   "draw == hit" (rule 3) extends to "draw == drag" and no dispatcher has a line for it. All three drag flags
   above are gone (#1489): `WaveletDragBand` and `IsScrubbing` went to `Content.Slider` leaves (the transport's
   scrub is DIR.Lib's slider over the frame indices), and both dividers, the file list's and the before/after
   split's, are `Layout.Builder.Split`s whose divider drags itself (DIR.Lib 11.18, `onResize`): the engine reports
   the first pane's extent in design units, relative to the press, with a grab band wider than the drawn line.
   `SplitCompareController` keeps the split's state and takes each step as `DragTo`; `IsResizingFileList` survives
   only as the divider's active colour.

   **A `Layout.Content.Slider` leaf is the finished form of this** (DIR.Lib 9.2): the engine paints the
   track, registers it, and arms a `DragCapture` holding the rect it was just painted into, so "draw ==
   drag" is a property of the declaration rather than of a rect someone keeps in step. The tone popover's
   three dials and the white balance's three channels went that way and took two flags, two hit types,
   two `UpdateXDrag` methods and two track-rect lookups with them. **Only `InputRouter` honours
   `Node.OnPress`**, so a host not yet on the router needs a place to hold the capture --
   `ImageRendererBase.TryBeginRegionDrag` is the viewer's, and it goes when the toolbar goes on the
   tree.
   **A choice, a checkbox and a double-click are declarations, not patterns** (DIR.Lib 11.1). A row of
   buttons where one is "active" is `Layout.Builder.ButtonGroup`; a hand-picked fill per segment is how
   the site tie-breaker drew both halves in the same colour and said nothing about which side won
   (2026-09-23). What is on or off is a `Switch` (DSN-1's family, below), and a tick among several is
   `Layout.Builder.Checkbox`, never `"[x] "` in a label. A double-click is
   `.DoubleClickable(...)` on the node that was pressed, never a host arm on `clicks >= 2` that then
   searches the arranged tree for what was under the pointer (the Session tab did exactly that, by Fill
   key prefix). Still hand-built, deliberately or pending: the polar panel's cycling pills (a cycle, not a
   set of segments), the TUI's `[On|Off]` strip (colour-only, not clickable), and the viewer's toolbar
   toggles (independent, not one choice).
2. **Generic controls live in DIR.Lib** (the widget-framework layering rule): if a control has no
   TianWen domain dependency, it belongs next to `PixelWidgetBase`/`TextInputState`. Domain-specific
   interaction glue (planner slider placement, catalog search resolution) stays in UI.Abstractions --
   ideally as a thin subclass/wiring over a DIR.Lib base.
3. **Draw == hit**: controls that paint do it through caller-passed delegates and register hits from the
   same rects (`DrawScrollBar(FillRect)`, `DrawTrackSlider(..., hitBand, hit)`), so placement and hit
   regions cannot drift.
4. **Hosts route, apps wire one callback**: pointer wiring goes through `SdlWindowView.OnPointerInput`
   (never four hand-wired lambdas), and any new inspector input command must go through
   `SdlWindowView.DispatchPointer*`.

   **A touch gesture is NOT a pointer event and is not carried by that callback.** `OnPinch` /
   `OnPinchEnd` are their own pair, so a host that wires only `OnPointerInput` has no pinch zoom at all
   -- the renderer recognises the gesture, classifies the device and raises into a null delegate.
   `tianwen-fits` shipped that way, and it presents as the touchscreen not being read rather than as a
   missing branch: **a dropped event and an unread device are indistinguishable from the glass.** Check
   both ends when a gesture does nothing -- the host's wiring AND the widget's input switch.
5. **Place by arrangement, not arithmetic** (goal: ~99% layout-driven,
   [../plans/layout-driven-ui.md](../plans/layout-driven-ui.md)): chrome geometry comes from an
   arranged `Layout` tree; hand-computed `pad * dpiScale` offsets and `cursor +=` stitching are the
   placement-layer analogue of rule 1's inline scroll math. Direct pixel drawing is reserved for
   raster content inside keyed `Fill` leaves (charts, histogram, image, sky map, on-image overlays)
   and control internals.

---

## One dispatcher, DIR.Lib's, on every surface

**Since T1 every host hands its events to `DIR.Lib.InputRouter`** (`GuiEventHandlerBase` on the
desktop, `Planner.razor` in the browser), and the order is the engine's, fixed and tested there:

1. an overlay that has claimed the keyboard (`WindowUiSettings.KeyboardClaimant`),
2. any PAINTED node whose declared `Shortcut` equals the chord, gated on
   `KeyChord.BeatsFocusedField || Focus.Current is null`,
3. the focused field, through `TextInputInteraction.HandleKey`,
4. the host's `Unhandled`, which is where the active tab's own `HandleInput` lives.

Pointer events walk the regions the last paint registered, top-most first across the widgets the host
names in `Widgets` -- on the desktop that is one entry, the chrome, which is a `CompositeWidget` and
therefore yields its own regions and the active tab's from a single `CollectPaintedRegions`.

What each host keeps is only what is genuinely the platform's: the `FocusChanged` binding (SDL
`StartTextInput` / the floating `<input>`), the clipboard delegates, the pointer position the tabs
read, the navigation rail's hover repaint, the browser's rAF coalescing and its ctrl+wheel pinch. Both
call `router.AfterPaint()` once the frame is drawn, which is where `BlurIfUnpainted`, the
once-per-open focus request and the tooltip expiry live, all three needing a fact only a finished
frame has.

**Back and Forward have ONE owner for the history and ONE for the move** (#1821). The history is
`GuiAppState.ActiveTab`'s setter, which records the place left; `GuiEventHandlerBase` owns `CanGoBack` /
`CanGoForward` / `GoBack()` / `GoForward()` (as `IGuiNavigation`), and the rail's strip
(`GuiNavigationStrip`, DIR.Lib's `NavigationStrip` at the top of the rail, `GuiNavigationStrip.BaseHeight` tall),
Alt+Left / Alt+Right and the mouse's back and forward buttons all call those four. A new way to go back calls
them, and never a history of its own. The GUI has no shortcut list to extend; the strip's tooltips ("Back
(Alt+Left)", "Forward (Alt+Right)") are where the keys are said.

### A press that lands on a clickable region never reaches the tab's own mouse-down

Unchanged, and now the router's rule rather than a host's: the topmost region under the pointer owns
the press, its handler runs, and the tab's mouse-down path is skipped. Only a press that hits nothing
reaches `Unhandled`, and the tab's own answer goes back from there. There used to be an
`ISelfDispatchingInputWidget` marker on that path, meaning "hand this widget the RAW press because its
toolbar and sliders need the coordinates"; the router makes that true of every widget and a slider's
`OnPress` carries the position, so the premise went twice over and the marker was deleted. It had been
reduced to reshaping a return value that nothing reads.

**Anything that used to run AFTER a hit test therefore has to run before the router**, off a
non-dispatching `HitTest`. One site is left -- the planner's handoff-divider drag, which arms from a
press and needs its position -- and DIR.Lib 9.2's `Layout.Node.OnPress` plus `Content.Slider` delete
it in T2.

Two consequences worth knowing before building anything draggable:

- **A drag whose handle is a region must START from that region's own click binding.** The sky map's
  layer palette learned this the expensive way: its grip hit-tested a stashed rect on mouse-down,
  which never ran, so the panel drew a `CursorKind.Move` cursor over something that could not be
  moved -- and the map did not pan either, because the region had swallowed the press.
- **A click binding is handed modifiers and nothing else** -- no position, no click count -- but a
  node can now declare `.Pressable(hit, onPress)` instead, which IS handed a `PointerPress` (position,
  button, modifiers, click count) and may return a `DragCapture` that owns every move until the button
  comes up. That is the seam a draggable control should use; `OnClick` stays the answer for a button.
- **A hover text makes a region, and a press ends there.** In a list whose rows are taken by its `ListScrollController`
  through the tab's `HandleInput` (a tap chooses, a drag scrolls), `.WithTooltip` on a part of a row takes the presses that
  land on it: a tap on a target's name would have chosen nothing, and a drag begun on a line of the exposure log scrolled
  nothing. Such a part is `.WithTooltip(...).InScrolledRow(hit, list, redraw)` (`ScrolledRows.cs`), which hands the press on to
  the controller. Over a region of the same widget (a button's label, a clickable row) the router passes it on by itself. A test
  presses ON the part, through the router: `PlannerTabScrollTests` pressed beside it and `HandleInput` never saw a region.

## The layout DSL: the engine features TianWen relies on

The engine and its DSL reference live in **DIR.Lib's README** under "Declarative Layout
(`DIR.Lib.Layout`)"; it owns the engine and TianWen is a consumer. What follows is the part a
consumer has to know, and the part that was learned by being bitten. `CLAUDE.md` keeps the one-line
form of each rule; the reasoning is here.

- **Alias, don't import.** Keep `using DIR.Lib;` and add a per-project
  `global using Layout = DIR.Lib.Layout;` (or a csproj `<Using ... Alias="Layout"/>`), then write the
  qualified `Layout.Node` / `Layout.Builder`. Do NOT `using DIR.Lib.Layout;`: it drops the
  collision-prone barewords (`Node`, `Content`, `Size<T>`) into scope. A consumer that already owns
  its own `Layout` type must rename it (PTV did: `Layout` -> `ElementGrid`).
- **Conditional background:** `.Bg(color)` always sets a value, so for a nullable background build
  the base node then `if (cond) n = n.Bg(color);`; never `.Bg(default)`, which paints transparent
  rather than leaving the property null.
- **Responsive primitives (DIR.Lib 6.14):** `Sizing.Star(weight, min, max)` clamps
  (`.WStar/.HStar(w, min, max)`, `.WClamp/.HClamp`) -- a min-clamped Star holds its floor and
  overflows *visibly* instead of starving to zero when Fixed siblings eat the container, a
  max-clamped Star's surplus redistributes to its Star siblings; `.CollapseBelow(u)` drops a Stack
  child entirely (no paint, no hit, no gap) when its arranged main extent lands under the threshold;
  `Layout.Builder.WrapH/WrapV` flow containers wrap children into new lines when out of extent
  (toolbars / chip rows). The tree is rebuilt per frame, so orientation is a plain C# branch -- no
  media-query machinery. Canonical consumer: `PlannerTab.BuildFrameLayout` (landscape = left-list
  dock, portrait = chart / collapsible compact details / list stack), pinned by
  `PlannerTabLayoutTests` (arranged rects + an offline `RgbaImageRenderer` pixel render at phone +
  desktop resolutions, the chess `PixelGameDisplayLayoutTests` pattern).
- **Five silent traps, all found on the Home board**; the measured detail is in
  [../plans/remote-profile.md](../plans/remote-profile.md).
  1. `.RowH(h)` sets `Width = Star` and silently eats a `.WFixed(w)` before it -- it means "a
     full-width row of fixed height", so anything genuinely fixed on both axes needs
     `.WFixed(w).HFixed(h)`.
  2. A `Stack` places children at the cross-axis START, so centring a row's controls needs
     `.CrossCenter()`; do NOT re-solve it with container padding or spacer sandwiches, which
     re-derive at the call site a position the engine already knows.
  3. A `Node`'s default `Width` is `Sizing.Auto`, so a container whose children are all Star
     measures to a near-zero intrinsic width and arranges to nothing -- state `.WStar()` explicitly.
  4. `.CollapseBelow(u)` must **not** be paired with a Star *minimum* on the same node (a
     min-clamped Star holds its floor and overflows, so the threshold never trips), and the engine
     prunes every under-threshold child in ONE pass rather than shedding the least important first,
     so a child that must survive takes **no** threshold rather than a small one.
  5. An icon draws at the size it DECLARES and every kind inks that full square (DIR.Lib 7.20 +
     7.21), so size a mark to the text it sits beside; both of those were measured from rendered
     ink, which is the only way to see either.
- **A mark is an `Icon`, never a symbol character in a `Text` run.** `Layout.Content.Icon` names a
  MEANING and each surface constructs what it can draw (the GPU fills rows of rectangles,
  `CellLayout` picks a block element), whereas a caret glyph in a label asks whichever face the host
  resolved to have that codepoint and draws .notdef where it does not. `IconKind.CaretUp/CaretDown`
  (DIR.Lib 7.23) are the drop-chip marks -- filled, not chevrons, because at the ten-or-fewer pixels
  a chip affords a stroked mark is two hairlines and the hole between them disappears first.
  Consumer: the Live Session mode pill.
- **A sentence that may need more than one line is `FormRowLayout.Paragraph`, never a `Text` in a tall row.** A
  `Layout.Content.Text` is ONE line however tall its box is, and ends in an ellipsis where it does not fit. The flats panel's
  hint, a flat run's status and a polar alignment's were given two or three rows and lost their ends all the same, the reason
  an alignment failed among them. `Paragraph` is a word a node in a `WrapH`, star in width only, so its height is what the
  wrap measures. `.HClamp(min)` keeps what stands under it in place while the sentence changes, and a panel whose rows can
  outgrow a short window has them in a scroll with its buttons docked outside it, in a strip the engine measures
  (`LiveSessionTab.SidePanel`: the flats' setup and run, a polar alignment's setup and run). What such a panel paints is one
  `Fill` a mark, in a row of the mark's own height. An alignment's gauges were one `Fill` with ten rows of text in it that took
  what the rows above left, so in a short window they were painted on over Cancel and Done. Where there is room for
  one line only, the text keeps its ellipsis and has the whole sentence as its tooltip. `LiveSessionSentencesTests`.
- **What is asked over a tab, or refused there, stands on a `QuestionCard`**: a session's prompt, the quit's question, a request
  for control, the equipment tab's refused profile switch. It is one tree of a dimmed backdrop that takes a press itself and a
  card up to 560 units wide, centred, whose sentences are `Paragraph`s and whose height is the engine's measure of them. There
  were two before it. The questions' card was as wide as its longest line, 1290 units for a request for control, so at 150 % a
  window under 1950 px cut off what allowing it gives. The refusal's was six rows high whatever it said, so in a window under
  about 740 units its notice ran over the OK button, and a press beside it reached the switches of the devices under it.
  `QuestionCardTests`.
- **The words in a plot are placed by the engine, on a ground of their own, and painted last.** The altitude chart's
  (`AltitudeChartRenderer.DrawPlotWords`: a target's name and its hour at the top of its curve, a handoff's hour on the
  altitude limit's line) are `Anchored` leaves inside the plot, written in the order of what matters most. One whose place is
  taken stands a row further off, or is left out, since the list names every target (the legend up to six, by its room, and the
  number of the others, whose room comes off first except where one name is all there is room for). They come after the shade
  over the hours that have passed, which takes a word from 4.5:1 to about 2.2:1. So a host that keeps the chart as a picture and
  lays the shade over it (`VkPlannerTab`) renders it with `withPlotWords: false` and calls `DrawPlotWords` after the shade. A
  scale names every step, every second, every third, by the room its names need (`NameEvery`). `AltitudeChartPlotTests`,
  `AltitudeChartLegendTests` and the sweep's night of pinned targets.
- **A name cut to a column of letters says so**: `ColumnText.Of` (the terminal's exposure log, the `plan` table's types, the
  workbench's step titles). On a pixel surface no name is cut by its letters at all: a `Text` in a star column ends in the
  engine's ellipsis, with the whole of it on hover.
- **`.PadX(u)` / `.Pad(across, down)` for a FIXED-height bar** (DIR.Lib 7.24; `PaddingY` null =
  "same as `Padding`", so every existing tree is unchanged). A bar with no vertical room to give
  away, padded symmetrically, loses its icon first: text overflows its rect and goes on looking
  correct, while an icon -- square by its smaller side -- collapses to a stub. That asymmetry is why
  the failure hides.
- **`PushClip(x, y, w, h)` / `PopClip()` on the widget base** (DIR.Lib 7.25), never
  `Renderer.PushClip` with a hand-built `RectInt`: that struct takes `(LowerRight, UpperLeft)`, the
  opposite order to every other rect a widget states, and the five sites here each spelled the
  inversion out. **Clips NEST and NARROW** (DIR.Lib 7.27): a push inside a push draws in the
  INTERSECTION, and a pop restores the enclosing clip rather than the whole surface, so an inner
  widget states only its own bounds and cannot escape the parent's. It was single-level until then
  (a second push replaced the first, and any pop opened all the way up), which is why nothing here
  nests today -- the five sites are one level each, and behave identically under both models. Worth
  knowing the direction of the change if you find one that does nest: under the old contract the
  rest of an outer panel painted UNCLIPPED after an inner pop, so 7.27 can only fix such a case,
  never break it. `Renderer.ClipDepth` is assertable if a widget wants to prove it left the renderer
  as it found it.
- **`Renderer.DrawTriangles`** (DIR.Lib 7.26) means a mark that is not rectangles, ellipses or text
  no longer has to reach past the abstract renderer to a backend with a triangle pipeline; the base
  has a scanline default and `VkRenderer` overrides it with one draw call. Nothing in TianWen calls
  it directly.
- Engine geometry is headless-testable (stub `Layout.IMeasureContext`); `EquipmentPanelLayoutTests`
  / `SessionConfigLayoutTests` pin arranged rects. Shipped DIR.Lib 6.0 / Console.Lib 3.3 /
  SdlVulkan.Renderer 6.7. **The offline `RgbaImageRenderer` honours clipping since DIR.Lib 7.25**,
  so a headless render finally agrees with the app about what was drawn; before that a clip the app
  applied was ignored and a control trimming to its bounds drew over the whole picture, which reads
  as a widget bug rather than a missing backend feature.

## TUI list and tree rows are trees too, never formatted strings

Console.Lib 4.10. A `ScrollableList<T>` item implements `IRowLayout.BuildRow(in RowContext)` and a
`TreeView` node `ITreeNode.BuildNodeContent`, both returning a `Layout.Node`; the widget arranges it
into the row's rect and paints it via `CellLayout`, so a row states structure and colour and **never
pads, truncates, or emits an escape code**. Authored in CELLS (`TuiRowPalette.CellFontSize` = 1
design unit = 1 cell, `CellMeasureContext.CellAuthored`) unless the tree is shared with a GPU
surface (`TuiHomeTab` overrides `MeasureContext` to `PixelAuthored`). Three rules this replaced,
each of which had cost a real bug:

- **An inline button on a row is a `.Clickable(...)` NODE**, resolved through
  `ScrollableList.DispatchRowHit` against the rect that was painted -- never a column range computed
  alongside the code that draws it. `EquipmentFieldItem.DeleteActionColumns` and
  `InfoRowItem.ButtonRegion` were exactly that, and `StepperRow` derived four offsets *twice*. A row
  also cannot see its own usable width (the list yields a column to the scrollbar once it
  overflows), so a right-anchored span drifted by one column exactly when the list scrolled -- which
  is why the OTA `[X]` used to be pinned beside the title instead of at the row's edge, where it now
  is.
- **A cell states its own pen** (`RowPen`, foreground AND background together). Foreground-only
  writes relied on whatever SGR state a previous write left in effect; the diffing cell buffer
  stores a colour per cell, so an inheriting row recorded cells with no colour and painted as a gap.
  This also retired `VisibleOverhead`/`StyleSegment` -- a nested run's closing reset used to wipe
  the enclosing row's background, so each segment re-applied the outer style on exit and the row
  scanned its own escape bytes to know how far to pad.
- **Width arithmetic becomes sizing.** `Math.Max(18, width / 2)` is a min-clamped Star
  (`.WStar(1f, 18f)`) stated once in `TuiRowPalette.LabelMinColumns`, not recomputed per row shape;
  a content column is `.WStar`, so a fixed-column budget (`width - 19`) and the comment that had
  already drifted from it both disappear.

Selection comes from `RowContext.Selected` **only when the list cursor is the truth**. Where the
selected index lives in shared state instead (`PlannerState.SelectedTargetIndex`,
`SessionTabState.SelectedFieldIndex` -- both moved by the keyboard independently of the cursor), the
row reads its own `IsSelected` and the tab writes the state from `ScrollableList.HitTestRow` on
mouse-up. Adding a capability adds a **field to `RowContext`**, never an overload: the shape this
replaced grew one rung per capability (`(width, mode)` -> `(.., isSelected)` -> `(..,
selectedColumn, columnCount)`) and every rung let an implementation silently opt out of the newest
information by overriding an older one.

## DIR.Lib's `ListCursor` and our virtualised lists (the 8.20 verdict, and what 9.2 changed)

DIR.Lib 8.20 (`SharpAstro/DIR.Lib#75`) makes a declared list keyboard-navigable with no state beside
it: a row saying `.Clickable(new HitResult.ListItemHit("views", i), ...)` is row `i`, and
`PixelWidgetBase.ListCursor` + `HandleListKey` + `.BgFocus(colour)` are the whole contract.
**Evaluated for TianWen 2026-09-12 and declined.** Written down because the reason is not visible
from either side on its own, and the evaluation is expensive to repeat.

**The cursor steps to the nearest row the LAST PAINT REGISTERED** (`TryStepListCursor` walks
`RegisteredRegions`), and **every list we have registers only the rows currently on screen**. So the
arrows stop at the edge of the viewport instead of scrolling. Measured on the Session config panel:
a 200 px-tall viewport over 25 fields, walking `Down` 24 times landed on **field 5**, not 24
(`SessionTabTests.KeyboardDown_ScrollsSelectedFieldIntoView`, which is what caught it).

**That virtualisation is OURS, not a DIR.Lib limitation** -- the mistake worth not repeating.
`PaintLayout` registers every node it is handed and `RegisterClickable` does no clip test;
`SessionTab.RenderConfigForm` drops the non-intersecting nodes itself, before painting, precisely so
off-screen rows do not become clickable outside the panel. The viewer's file list virtualises the
same way through `ListScrollController.VisibleRows()`. Restoring the cursor's reach would mean
scrolling and re-rendering mid-step, which needs the list's length -- reintroducing the
`SessionTabState.FieldCount` that adopting `ListCursor` was meant to delete.

**DIR.Lib 9.2 answered both halves of that, and the verdict above is now historical for a counted
list.** `ListCursor.Open(listId, index, count)` lets the cursor step onto a row the last paint never
registered -- the painted span stays the reachability filter wherever there IS evidence, and the count
is what says a row beyond it exists at all -- and `event Action<int> Moved` is where
`ListScrollController.EnsureVisible` hangs. `ActivateListCursor` also stopped claiming a row that
carries no handler. The Session config form runs on it now (`SessionTab.SyncFieldCursor`), with
`SessionConfigLayout.FieldListId` naming the list beside the rows that declare it.

**Two of our lists still do not fit, for reasons that are theirs rather than the cursor's:**

- **The GUI planner's target list registers NOTHING for a row body, on purpose**, but its name, a region
  for its hover text that hands its press on (`InScrolledRow`). An unclaimed press falls through to `ListScrollController` for tap-on-release and drag-to-scroll, pinned by
  `PlannerTabScrollTests.RowBodyIsUnclaimed_ButPinButtonStaysRegistered`. A cursor cannot walk a list
  nothing painted, counted or not, and registering the rows to give it one would claim the press and
  take the scroll gesture away. What it needs is a row declaration that is reachable by the keyboard
  and transparent to the pointer, or the rows to arm the scroll drag themselves through `OnPress`.
- **The terminal session form's `ScrollableList` interleaves group HEADERS with fields in one item
  space**, while the selection is indexed by FIELD (`SessionTabState.SelectedFieldIndex`, shared with
  the GUI). `MoveCursor` would step onto a header. It needs the two index spaces reconciled first --
  which is also what would fix `FindSelectedItem`, whose headers default to `FieldIndex` 0 and so
  shadow the first real field.

The terminal PLANNER list has none of that (one item per target, 1:1 with the index) and walks itself
through `ScrollableList.MoveCursor` since T1.

## DSN-1's family of stateful controls: a switch, a confirm, a busy button, a segmented choice

Design DSN-1 (version 4) is a family of rounded controls that DIR.Lib draws from the theme's roles alone (`Builder.Switch`,
`Builder.ConfirmStrip` and `ConfirmChoices`, `Builder.BusyButton`, `Builder.Segmented`), so Dark, Light and Night follow with
no code in tianwen. These are the rules for using them, and the places that do.

- **An on/off preference is a `Switch`, and only the switch is the hit**, never its row or its label. A state that the
  switch alone does not say is spelt in words beside it (`Connected`, `Connecting…`, `Not connected`), so the state never
  rests on colour. Regular size for settings (the Session tab's Unpark mount, Refocus on a new target and Save
  intermediate frames, the polar setup's Save frames and Incremental, the planetary panel's High speed, the viewer's Reduce
  background), Small for dense rows (the Equipment tab's connect switch). A running session locks the page: the switches take
  the locked look and keep their value. A change in flight shows the knob in the middle and takes no press.
- **A setting's row across a panel is `FormRowLayout.SwitchRow`**: its name at the left, the switch at the right edge, 30 units
  high. A switch that is locked has its reason on the name as well, where the pointer is as likely to rest. The knob slides
  for 150 ms after a press, so a host that paints it draws a frame a refresh meanwhile: tianwen-fits holds what moves to twenty a
  second only while an enhance runs (`StandaloneViewerHost.MotionFrameMilliseconds`).
- **An action with a cost asks in place**, through `ConfirmStrip` (the button turns into a question, the confirming button
  after it, Cancel last) or `ConfirmChoices` (a question with several answers under the row). Never a relabel
  ("Confirm?"), a status-bar warning or a second click inside a time window. The second press of a double-click never
  confirms; Cancel, Escape and a press elsewhere put the button back. Used by the profile panel's OTA Remove, the sky-map
  panel's Goto when the object is the Sun (the handler still refuses an unconfirmed Sun slew on every route), the live
  session's Abort, and a cooled camera's switch and the telemetry panel's cooler-off strip (`ConfirmChoices`). A question
  wider than the button's place takes its row while it asks, given the row's width so the question ends in an ellipsis:
  Remove takes the OTA header (the question names the OTA), the Sun's Goto the info panel's button row, and Abort the
  room of the guide readout beside it. A press anywhere else cancels, so nothing it covers could be pressed meanwhile.
- **A long task is a `BusyButton`.** Pressed, it keeps its place and size, shows the spinner before the verb in progress
  in DimText and takes no press. A Stop segment grows from its left edge only where the task already has a cancel the GUI
  can reach (tianwen draws none today: a slew, a solve and a discovery have no abort route from their button). An estimate
  sits to its left only where one is known (the slew's, from the reticle's motion). Done holds a Success tick with the
  result for three seconds, then the button rests; Failed rests at once with the reason beside it in Error. Used by the
  sky-map panel's Goto (Slewing…, after the Sun's confirm too), Solve & Sync (Solving…) and the Equipment tab's Discover
  (Discovering…). The viewer toolbar's plate solve keeps its compact tri-state mark, since a toolbar slot cannot hold a
  busy button with its Stop and estimate.
  - **The viewer's Enhance popover runs its program through one** (`ImageRendererBase.BuildEnhanceRunRow`, 2026-12-02): Run
    at rest; running, Enhancing… with a Stop segment, since the run CAN be stopped (the pipeline kills the vendor's process,
    the press E makes); Cancelling… (`ViewerState.IsCancellingEnhance`) until the run lets go. The progress is the row's own
    text left of the button with its room kept at rest ("100%"), not the button's estimate, a star leaf the popover does not
    widen for (it was cut to "5…"). While the frame on show IS the enhanced one the button holds its Done look, Enhanced with
    the tick, for as long as that lasts rather than three seconds: resting as Run would offer the press that reverts under the
    name of the one that runs. Off is a plain `Builder.Button`, disabled with its reason when there is nothing to revert. A
    failure stays in the status line. The popover's deep-sky half has one width (`EnhancePopoverMaxWidth`), as the planetary
    half has, so the Stop segment growing at a run's start cannot widen it and slide the button from under the pointer.
  - **Its program is DIR.Lib's step list** (`Builder.StepList`, `StepMark`, DIR.Lib 11.113): at rest the steps with no
    mark, their marks' room kept, so no name moves when a run starts; running, a tick on each step finished, the spinner on
    the one running (dimmed while cancelling) and the spinner's empty ring on each to come, the running step's name in
    BodyText; a tick on every step while the frame is the enhanced one. A run lists its own steps
    (`ViewerState.EnhanceRunSteps`, written once the run has shaped its program) and how many it has finished
    (`EnhanceStepsDone`, from the progress), so a backend chosen meanwhile does not relabel what runs. The frame's white
    balance, multiplied in first, is no row (`EnhanceChoices.Rows` and `RowsBefore`), as it is not in the choice's program.
    A list or tree of a task's steps elsewhere (the workbench's) takes `StepMark` for its marks.
  - **The outcome is `BusyOutcome`**, kept on a state class (`SkyMapState.GotoOutcome`, `SolveOutcome`,
    `EquipmentTabState.DiscoverOutcome`) and stamped by the handler that ends the task from its `ITimeProvider`
    (`BusyOutcome.Done` / `Failed`), never by a state class holding a clock. The painting tab reads the same clock back from
    `Ui.MotionMilliseconds`, and `BusyOutcome.StateFor` turns task and outcome into the `BusyState` (`BusyState.HoldsDone`
    is the three seconds).
  - **A held outcome owes the frame that ends it**: nothing moves while Done is held, so the redraw check passes it to
    `GuiTimeCadence.Interval` (`busyDoneHeld`), which asks for a frame on `GuiTimeCadence.Progress` for as long as the tab on show holds one.
- **A choice of a few is `Segmented`**: the planetary capture panel's recenter mode and the home board's theme selector
  (and the workbench's view selector, which took the restyle through the package). An on/off pair is a switch, never a
  two-segment control. Groups of more than three or four stay `ButtonGroup`.
  - **The viewer's popovers take one through `ImageRendererBase.PopoverChoice`** (2026-12-02), in the viewer's theme
    (`ViewerTheme.Theme`, one instance per palette): the Enhance popover's backend, the planet, the telescope's design, the
    sharpening strength and the colour saturation, the tone popover's star stretch and colour look, and the background
    popover's neutralisation. Each option keeps its own hit, which tests and inspector scripts press it by, and that puts it
    off Segmented's arrow walk: Left and Right step none of these, as they stepped none of the button groups. The segments
    share the row unless their words differ much in length (`equalSegments: false`, the neutralisation's Off and Green
    pivot): an equal share does not make room for a long word. The planetary filter (six) stays `ButtonGroup`.
- **A host that paints a moving control sets the motion clock and owes frames while `IsMoving`.** `tianwen-gui` sets
  `Ui.MotionMilliseconds` once a frame from its `ITimeProvider` (`MotionClock.MillisecondsAt`) and passes
  the event loop reads `Ui.IsMoving` itself; a spinner or a sliding knob is a full frame for as long as it moves, and an idle window costs
  none. `tianwen-fits` paints the Enhance popover's busy button and its running step's spinner, so its host sets the clock too
  (`StandaloneViewerHost.BeforeFrame`, off the controller's `ITimeProvider`) and asks for a frame while `IsMoving`, but twenty
  a second (`MotionFrameMilliseconds`), not the display's rate, since the enhance runs on the GPU the window draws with, and
  over the two spinners' rects alone, the run control's and the step list's (`ImageRendererBase.RequestMotionDamage`, each
  declared once however often the loop asks without drawing, as it does minimised). It asks only when nothing else wants the frame; a frame whose state changed after the ask
  (a progress report from the pool) repaints whole, and so does one the loop owes for a cause of its own (an expose, a
  restore, a key), which `Program.cs` reads off the loop as it asks (`StandaloneViewerHost.LoopOwesAFrameOfItsOwn`). `tianwen-edit` and the web host
  paint none of the busy buttons (their info panels never set a
  goto or solve state), so none of them sets the clock; a host that starts to paint one wires it the same way.

Every text button is `Layout.Builder.Button`, never a `Builder.Text` leaf made clickable with a `HitResult.ButtonHit` (#2611). Its
kind says what it does: `Accent` for a page's one primary action, `Destructive` for one that destroys, `Standard` or `Subtle` for
the rest (a toolbar or a time step is `Subtle`). A button that cannot be pressed now takes `disabledReason`, never a dimmed leaf, and
its width comes from its label (`.WAuto()`), never `WFixed` or a hand-scaled font. A button that takes its row's width instead (a panel's
one action, the two answers of a question) is given `fill: true`, which keeps its words in the middle: a `.WStar()`, `.RowH(...)` or
`.Stretch()` on the finished button leaves them at its left edge (`AButtonWiderThanItsWordsCentresThem`). A row that holds a button is at least a button tall
(`MathF.Max(its height, GuiTheme.Metrics.ButtonHeight)` or `HAuto`), so nothing is cropped at DPI 1 or 1.5.
`EveryTextButtonIsABuilderButtonTests` guards it: it fails on a hand-made text button outside its `NotAButton` list, whose every entry
says why it is not a button (a list row, a cycle or step cell, a glyph mark). A strip is a design-unit tree arranged at the tab's scale
(the Sky Map's info strip and the orrery's, whose width fitting is measured through the engine at that scale), so its buttons are the
theme's at any DPI. The list only shrinks.

## The pointer's appearance is a property of a region, never a host predicate

`CursorKind` + `ClickableRegion.Cursor` + `RegisterCursor` / `HitTestCursor` (DIR.Lib 7.22), mapped
to SDL by `CursorKind.ToSystemCursor` (SdlVulkan.Renderer 7.16) -- the one place in the stack that
knows SDL calls the hand cursor `Pointer`. Both hosts here previously answered the question
themselves, and each was wrong in the way the enum's own doc predicts:

- **The FITS viewer** tested an X-band around the file-list edge **plus** a
  `ToolbarDropdown.IsOpen` negation, because the dropdown draws over that band. That is one term per
  overlay, and every overlay added later silently invalidates it -- the predicate keeps saying
  "resize handle" while something else is on top.
- **The GUI** hit-tested for `LinkHit` and could answer nothing else, so every text field in the app
  showed an arrow. `RenderTextInput` now registers `CursorKind.Text` itself, which is where the
  I-beams came from.

**Declare the cursor beside the click** (`RegisterClickable(..., cursor:)` / `.Clickable(hit,
onClick, cursor)` / `.WithCursor(kind)`), on the same reasoning that binds a click to the rect its
content was painted in (rule 3 above). A region that states nothing is **transparent** to the query,
so a row inherits its card's and a panel declares it once; `null` means "nobody had a view", **not**
Default, so a plain button cannot stamp the arrow over a host that wanted a crosshair.

- **The host asks, and picks its own default**: `guiRenderer.CursorAt(x, y) ?? CursorKind.Default`.
  `CursorAt` lives on `VkGuiRenderer` because the composition (active tab paints over chrome, so it
  is asked first) is the renderer's own knowledge; a host reconstructing that order would keep a
  second copy of it.
- **`HitTestCursor` is on `PixelWidgetBase`, not on `IPixelWidget`**, so a caller holding the
  interface cannot ask. `IGuiChrome.ActiveTab` is `IPixelWidget?` by contract, hence the
  concretely-typed `_activeTab` field behind it. Upstream gap, not a local preference.
- **A drag is the one legitimate host-side term**: once the file-list grab starts the cursor stays
  `ResizeEW` wherever the pointer travels, which no region under it can express.
- **`Layout.Builder.Split` has no `dividerCursor` yet**, so the viewer's resize handle states no
  cursor and its `ResizeHandleHit` is mapped by the host as a fallback. This still beats geometry:
  an open dropdown registers a full-viewport backdrop above everything, so it answers the hit and
  the handle correctly stops claiming the pointer.
- **Buttons deliberately keep the arrow.** `CursorKind.Pointer` documents "a link, a button", but
  this app's convention is hand-on-links-only; adopting it per-button would be a UX change, not an
  adoption.

**Superseded (DIR.Lib 11.14): an open popover's claim now reaches what is painted before it**
(`WindowUiSettings.PointerClaim`, carried across the frame while the popover stays open, with one extra frame the
frame it opens), so a declared `.BgHover` is confined with no prediction, and hand-painted chrome asks the same rule
(`PointerHovers`, `HoverAllowedAt`). `OverlayOwnsPointer` is gone, and the sky palette's term that outlived it
(`ViewerState.SkyPaletteOwnsPointer`) went with #1513, once the viewer painted the palette as its own chrome. What follows is
the reasoning that held until then.

**The same lesson, one level down: HOVER needs a z-order answer too, and it is
`ViewerState.OverlayOwnsPointer`.** DIR.Lib 9.2 has its own half of this, `WindowUiSettings.PointerOwner`,
which an open `Popover` sets as it paints -- but the two answer different questions and the flag is not
yet replaceable by it. **`PointerOwner` is a RECORD and `OverlayOwnsPointer` is a PREDICTION**: the
engine's version confines hover for anything painted AFTER the popover, which is what a `PaintLayout`
tree gets for free, while the viewer's toolbar, histogram and file list are hand-painted and resolve
their hover BEFORE any overlay has drawn. They need "will something cover me this frame", which only the
state can answer. The flag goes when the chrome goes on the tree. Clicks never need either one (paint
order IS hit-test z-order, so an
overlay's regions already win), but hover is decided at PAINT time from mouse-vs-rect, *before* the
overlay above has registered anything. The viewer toolbar, the histogram LOG button and the
file-list rows each carried their own copy of the dropdown-is-open negation, so a second overlay
would have had to find all three. **Add an overlay to that one property, never to a call site.** The
per-element hover rects themselves stay by design (the
[../plans/layout-driven-ui.md](../plans/layout-driven-ui.md) DoD tolerates interactive controls
whose look needs their own arranged rect); it is the z-order term that must not be duplicated.

## The wireframe sweep (`WireframeSweepTests`, #2139)

Every tab is drawn at one window size after another on DIR.Lib's `WireframeRenderer`, which records each text (its ink, the
part of it visible, its paint order) and each registered region without painting a pixel, and `Wireframe.Check` judges the
frame: no text over text, no text half on a control, no control over a control, nothing off the surface, no text cut
without an ellipsis. The sizes are scales 1 and 1.5, heights 520 and 900 and widths from 560 to 2400, because a row packed
from both ends draws over itself only at the width where the two meet. A tab, a chrome state or a popover that passes at
one size can fail at the next, and nothing else in the suite looks.

**What it judges.** Each tab as a scenario (`Scenarios`), the window chrome in its states (`ChromeStates`: a long status
message, everything connected, a session running, a pinned date with a verdict, the night calendar open under the top bar),
the Notifications tab, and the FITS viewer's chrome with its popovers open in turn. The states that stress a layout are
scenarios of their own: the Sky Map with its search window open, its layer palette up and an object selected (the info
panel), the Planner with its suggestion dropdown open and with a night as the app computes one (`PlannerNight`: five targets
pinned in Melbourne, two of them highest at either end of the chart and two at one time and height, and a forecast with an hour
on the axis' first minutes) alone and with the pointer on a name and on the forecast, and the Equipment and Live Session tabs on a rig whose device names
are what a vendor gives (model, serial number, port). DSN-1's stateful controls are swept in the states that open them: the
Session tab running, the polar setup, the flats' setup and a run of them, an alignment that failed and one being refined, the
four questions that stand on a card, and each question asked in place after the press a host routes (`PressThenRedraw`: a
cooled camera's switch turned off, its device rows shown through the tab's `ReachabilityOverride`; an OTA's Remove; the
Sun's Goto; Abort). A session is swept at work with two telescopes, waiting for dark and just focused: until those three were
added only its question was, and the right panel stood on the second telescope's readouts in a window under 885 units. The
Planner was swept with a chart that held no curve, and passed with names over each other and past the window's edge. `MustShow` names what a tab is opened for and must be on screen whole at every size: a row left
undrawn overlaps nothing, so the overlap rules cannot see it go.

**The words' colours.** `EveryWordIsReadOnWhatItStandsOn` draws each scenario once more in each theme, painted, and asks of every
word whether it is read on the pixels behind it: `GuiTheme.WordContrast`, and 3:1 in a control that takes no press. What is
painted over a word since does not count against it, and neither does the map's own text. `WhatStandsOnAControlIsReadWhenItIsLit`
asks the same of what no pointer is there to light: it walks the nodes the frame painted (`IPixelWidget.CollectPaintedNodes`) and
reads each word and each icon against the declared fill round it, resting and lit (`HoverBackground`, `HitHoverBackground`), a mark at
3:1. It also asks that what is chosen at night has the edge that goes with its fill. Both run over `Frames`: the tabs, the window's
chrome, the notifications and the viewer's chrome, and the states of `Dressed`, which are drawn for their colours alone and are not
swept over the sizes. **They see a control's look only in a state some frame shows**: a new one goes into `Dressed`, with the names of
the buttons that have to have an edge at night. How to pick an ink, and what they found: `docs/plans/colour-theme.md`, "Every word is
measured where it stands".

**The Sky Map's own text.** The map draws where the sky puts things, so most of its text is not a layout: a constellation name
runs off the edge, a grid number sits under the palette. `SkyChromeOnly` keeps everything painted before the first control
that is not of the map out of the judgement, with one exception: a catalogue label that `OverlayEngine.PlaceLabels` placed.
That placer promises no two labels overlap and none lies under what is drawn after it, so the promise is checked.
`PlaceLabelsBestEffort`, which the CPU atlas uses, is Stellarium-style: labels overlap by design and one under a panel is
covered, not cut, so it stays out, as do the planet, comet and constellation names, the grid numbers and everything a GPU
pipeline draws. `SkyMapTab.PlacedMapLabels` records which placer put each label where, and each entry carries its
`LabelPlacement`. Today the CPU map records only best-effort labels, so the collision-placed judgement has nothing to judge
on this renderer until a painter that places with collision avoidance records `LabelPlacement.Collision` entries (the viewer's
overlay engine and the GPU atlas place that way, and neither records here, nor does the sweep see the GPU one). The mechanism
is in place and the doc says so rather than pretending.

**Adding a tab or a state.** Add a `Draw` to `Scenarios` under the name the report will use (a tab-wide state is its own
entry, such as `sky map, search open`), putting the state on screen the way a user would (open the popover through its
state object, give the tab the long names). A chrome state goes into `ChromeStates` and `ChromeScenario`. Run
`dotnet test TianWen.Lib.Tests -c Release --filter FullyQualifiedName~WireframeSweep`, see it fail first if it can, and fix
the finding through the engine (a star width, a trim with an ellipsis and the whole text on hover, a clamp to the room the
window has), never by excluding it. A finding that is DIR.Lib's gets an issue there (from a pilot flight, a `pilot
follow-up` on DIR.Lib) and is excluded by the issue's name in the test, so the exclusion goes when the issue does.
DIR.Lib's `ConfirmStrip` and `ConfirmChoices` take a narrow form (the question wrapped above the buttons) in a room
narrower than the whole question plus the buttons, since 11.109 (SharpAstro/DIR.Lib#345), and a host gives such a
strip a row that grows (the device list measures its choices strip). `PanelTallerThanTheShortestMap` lets one region
through for one scenario: the Sun's info panel is 2 units taller than the shortest map at 1.5, where `SkyMapTab`'s
clamp keeps the object's name and gives up the panel's bottom, so its backdrop region lies over the map's bottom bar.

**Looking at what a finding names.** Set `TIANWEN_WIREFRAME_PICTURES` to a folder outside the working tree and every frame
is also painted and saved there as `<scenario>_<width>x<height>_<scale>.png`. A finding names the size and the rectangles; the
picture says what they are. Two tests outside the sweep save into the same folder, for what the sweep cannot show: the
Session tab at DSN-1's 1280 by 720 at rest and running in Dark, Light and Night
(`SessionSettingsSwitchTests.TheLockedPagesBannerIsTheThemesWarnWashOnlyWhileASessionRuns`; a theme is process-wide, so
it cannot be swept beside other tests), and the planetary capture panel's recenter segments
(`PlanetaryControlPanelTests.TheChosenRecenterModeIsThePill`; the planetary panels are not swept).

**What it cannot see.** Anything a GPU pipeline draws (the image quad, the histogram quad, the GPU atlas and its labels), the
planetary panels, the help panel and the context menu, the contrast of a line, a control's edge or a mark drawn by hand (the
words' is measured, and a declared icon's on a declared fill; `ui-changes.md` has the rest), what a word painted by hand stands on
once the pointer lights it, a fill drawn over a chart or a bar that holds no text, and any state no scenario puts on screen. A sweep
that is green says that the states it draws fit at the sizes it draws, no more.

### The face it measures in

Every text is measured in the face the apps draw, the bundled DejaVu Sans
(`TestFonts/DejaVuSans.ttf`, from the one helper `AppFace.Text`), never the platform's monospace default. Consolas on Windows
and DejaVu Sans Mono on Linux CI answer differently, so a Windows run could not see the Linux overflow that turned TIA2507's
CI red four times (#2560). The sweep was first; since #2562 it is every test of `TianWen.Lib.Tests`, the ones that assert no fit
too, because a new test is written by copying another. `SweepMeasuresInTheAppFaceTests` (Category Invariant) guards it: no source of the project names a
platform face (`ResolveSystemFont`, `FontResolver`, a call of `BundledFonts.Resolve()`, a Consolas or DejaVu Sans Mono name; `BundledFontsTests` alone is exempt, by file name, because it tests that resolution), the face file sits beside the test binary (a missing face measures every text as nothing and every fit
passes), and it is byte for byte the file the Gui and Web apps ship.

## The FITS viewer widget: partials, one layout root, one slider, the live-preview host, the `?` menu

Moved here verbatim from `CLAUDE.md` on 2026-09-12; the rules that bite stay there as one-liners.

The renderer-agnostic viewer (`tianwen-fits` and the GUI 🪐 tab via `VkImageRenderer`) is a `partial
class` split by concern (`.Layout`, `.Toolbar`, `.FileList`, `.Overlays`, `.Histogram`, `.InfoPanel`,
`.StatusBar`, `.Transport`, `.Input`); add a concern as a new partial, never grow the core file back
into a monolith. All chrome is arranged from ONE layout pass rooted at `ContentRegion`; never
hand-place chrome at `(0,0,Width,...)`. One slider (`DrawTrackSlider` / `TrackFrac`, DIR.Lib's
`PixelWidgetBase`) serves WB, wavelet and SER scrub; never re-triplicate it. Details:
[docs/architecture/widgets-and-controls.md](docs/architecture/widgets-and-controls.md).

**One viewer, no mini viewer.** The Live Session pane (preview, polar alignment, a session's frames) hosts this
viewer WITH its own toolbar and status line, offering `ToolbarOffer.LivePreview`; the tab is its host (it runs the
solve through the node, `ToolbarPressPolicy` and `HostCanRun`), lists it as a routed child, and hands it the pointer
and every key but the window's (P1 of `docs/plans/live-session-preview.md`). The guide cam still hosts it chromeless
(`ViewerState.HideChrome`). Both are fed by `LiveFramePreviewSource : IPreviewSource` (normalises to
`[0,1]` by `Image.UnitScaleDivisor`, the divisor a document of the same frame uses, never the observed peak,
subsampled median/MAD stats taken over those normalised planes, `AcceptFrame(image, freezeStats)` for
`ViewerState.FreezeStretchStats`, delegates to the shared `AstroImageDocument.ComputeStretchUniforms`;
the WCS is the source's own, `IPreviewSource.Findings`, which the host sets on `LiveFramePreviewSource.Findings`
when a solve of the frame on show lands and `AcceptFrame` drops with the next frame). Embedded hosts call `SetSurfaceSize(w,h)` each
frame, not `Resize`. **`LiveFramePreviewSource.PerChannelBackground` must be non-empty and
channel-sized** (`ComputePostStretchBackground` indexes `[0]`; an empty array crashed the GUI;
`LiveFramePreviewSourceTests`).

- **There are TWO live sources and they are not interchangeable.** `LiveFramePreviewSource` is
  per-EXPOSURE (Live Session, guider, polar-align) and holds no document; `LiveStackPreviewSource` is
  the video-rate one (planetary), and it wraps an `AstroImageDocument`, which is where its histograms
  and info-panel stats come from. Cost arguments about "the live path" have to name which: a statistics
  pass that is free at one frame per 120 s is not free at 60 fps, and the per-frame path is the one that
  does NOT go through `LiveFramePreviewSource`.
- **What a display CHANNEL is has one definition per kind, in `StretchSolver`:**
  `CollectPerChannelStats` (the medians/MADs the curve is solved from) and `CollectChannelHistograms`
  (what the panel and the overlay draw), both three-for-a-mosaic and both taking a `pixelStride`. The
  document and the live preview call them rather than deciding for themselves, which is what stops the
  GUI and `tianwen-fits` disagreeing about the same frame. They are two collectors and not one because
  the two want DIFFERENT histograms -- the stats are taken with the pedestal removed (the shader
  subtracts it before the curve, so the median positioning that curve must be in the same space) while
  a viewer draws the frame's own levels; conflating them would be a silent numeric bug.
- **The "?" panel is a MENU** (`HelpPage`), because it had grown past a laptop screen and is the one
  panel opened when the viewer has misbehaved. Row 0 of a sub-page is the way back. **A page change
  re-opens the dropdown NEXT frame** (`PumpHelpPanel`): the dropdown closes itself after its
  selection callback returns, so opening from inside that callback just makes the panel vanish. Its
  tests drive ONE page at a time, on a FRESH viewer per row, and call `BuildHelpLines()` first --
  indices are assigned at build.

- **A toolbar button whose label changes width drags every button after it sideways** -- the run is
  packed left to right, and Zoom relabels continuously as the wheel turns ("Fit" / a ratio / a
  percentage). `ReservedLabelWidth` gives Zoom and Enhance their widest label so the text changes
  inside a fixed box; the rest change on a discrete action, where a re-layout is the button reporting
  what it did. Measured at 26.4 px of travel across ten buttons. **This is NOT the damage tracker** --
  per-swapchain-image damage is a real flicker mechanism (P15's tooltip) and the wrong suspect here.

## The star overlay: stars found, and the catalogue's (#2206)

`S` marks stars in two ways, the owner's choice of 2026-12-17 ("how nova does it, green and red"): a **red ring** round each star
found in the frame, **green ticks** about each star the catalogue puts there. A star that is both has both. The shape says which and the
colour repeats it, so the marks are told apart without seeing red and green, and in the Night palette, whose two marks hold no blue.

| What | Where |
|---|---|
| The marks of a frame | `FrameFindings.Marks` (`StarMarks`): found, catalogued and not found, the solution they were placed by, why there is no catalogue |
| Finding the frame's stars | `FrameStarFinder`: the star remover's `PointSourceFinder` over the luminance, in tiles |
| When it runs | `ViewerController.TickStarMarks`, once the overlay is on and the measured stars are in; never on the render thread |
| Drawing, clicking | `ImageRendererBase.StarMarks.cs`; the details panel is `StarInfoPanel` |
| The legend | `StarMarkLegend`, one declared tree: the marks, the counts, what is missing and why |

- **`FrameFindings.Stars` is something else**: the stars a frame is MEASURED by. `FindStarsAsync` leaves out every star whose size cannot
  be trusted, which is right for HFD and the grade and wrong for "what is in this picture": 2,786 against 18,782 on the 10P/Tempel 2
  star master. Nothing measured reads the marks.
- **The catalogue is Tycho-2, never an installed ASTAP database**: the marks of one frame are the same on every computer, and an ordinary
  frame shows what Tycho-2 has, so a star with ticks alone means something.
- **A star's two marks are drawn together or not at all.** A fitted view of a rich field has no room for every mark. The most
  significant stars are drawn and the legend says how many; a star that lost only its ring would read as "not found".
- **Catalogue entries at one place are one star** (`StarMarks.WithCatalogue`). The catalogue lists a bright star once per designation
  (#2808), and before the copies were merged the overlay called 47 stars "not found", down from magnitude 6.4, every one of them in the picture.
- **A lone bright pixel is no star.** An uncalibrated light has about a thousand hot ones, which `FindStarsAsync` counts as stars (#2809).
- **A mosaic is searched through a running 2 by 2 mean**, which has no colour pattern. Its last row and column have no whole square and
  are absent; averaged by halves they read as a line of stars.
- A source with no controller behind it (the live preview) shows its measured stars as rings, and its legend says "measured".
- **What is drawn is what is clickable, from one pass.** `RenderStarOverlay` records each mark it draws (`DrawnStarMarks`, replaced whole
  each frame and tied to the `StarMarks` it drew); `FindStarMarkAt` reads that and never works out the cap again. A star left out for want
  of room is not under the pointer, so a click on bare sky clears the selection and reaches the object behind it. A ring is hit inside its
  radius, a catalogue's ticks out to their far ends (`radius + 6.5 dpi`).
- **`OfFrame` is a frame's stars with no catalogue**: it clears each star's catalogue link, so a solution whose catalogue cannot be read
  leaves no tick and no "matched" count from the one before. The legend says "No Tycho-2 catalogue stars on this frame" for a solved frame
  the catalogue has none on (never "all of them found"), says so when the read failed (`FindStarMarksAsync` notes its own failure, stamped with the solution it asked; a later solution asks
  again), and never names ASTAP on a host with no catalogue.
- **The S button works on any frame the measuring detector ran on** (`Findings.Stars is not null`, as `TickStarMarks` asks), including one
  that found no star: the deeper finder helps most there. Its number is the measured count until the overlay has looked, then the found count.
- **The legend's swatches are the picture's marks** (`DrawFoundMark`, `DrawCatalogueMark`), drawn from the fill rect's middle at the layout's
  `Scale`, never the DPI's.

The tests are `StarMarksTests` and `StarMarkOverlayTests`. `StarOverlayPictures` writes the viewer's pictures of any frame
(`TIANWEN_STAR_OVERLAY_FRAMES`, `TIANWEN_STAR_OVERLAY_OUT`): look at them after a change, the duplicate catalogue entries and a legend
that ran over the info strip were both found that way.

## Rules in full (moved from CLAUDE.md, 2026-10-09)

CLAUDE.md keeps one line per rule for the four UI sections below; this is their full text as it stood, moved verbatim.

### The FITS viewer widget (`ImageRendererBase<TSurface>`)

Partial-class structure, one layout root, the shared slider, the live-preview host, the `?` menu and
toolbar label-width rule: `docs/architecture/widgets-and-controls.md` § The FITS viewer widget.

- **Two live sources, not interchangeable.** `LiveFramePreviewSource` is per-EXPOSURE (Live Session,
  guider, polar-align), holds no document; `LiveStackPreviewSource` is the video-rate one (planetary)
  and wraps an `AstroImageDocument`. A cost argument about "the live path" has to name which: free at
  one frame per 120 s is not free at 60 fps. `StretchSolver.CollectPerChannelStats` (pedestal-removed,
  what the curve solves from) and `CollectChannelHistograms` (the frame's own levels, what the panel and
  overlay draw) are two collectors on purpose, for the same reason. Detail moved to
  `docs/architecture/widgets-and-controls.md`.
- **A | B on a planetary stack compares the sharpening** (`SplitCompare.Unsharpened`, #1883): the stack's unsharpened master goes
  into the before slots once per master (`IUnsharpenedPreview.UnsharpenedGeneration`, never on a dial move), from `PrepareFrame`
  only, and is built only while the split asks for it. `docs/plans/before-after-slider.md`, "A planetary stack compares the sharpening".
- **A | B on a stack also compares Raw | Stack** (`SplitCompare.RawVsStack`, #1883): the playhead's frame is drawn where the
  stack's own registration puts its disk (`PlanetaryRawFrame`, `GlobalAligner`), never from a centre of mass, and a declared
  `ButtonGroup` over the split chooses between the planetary comparisons. `docs/plans/before-after-slider.md`, "Raw | Stack".
- **And Live | Full** (`SplitCompare.LiveVsFull`, #1883): the capture's other stack is the left half, placed by the same
  registration (`PlanetaryRawFrame.RegisterOnto`) and sharpened by the same routine; offered only once the Full master exists, built or
  beside the SER. `docs/plans/before-after-slider.md`, "Live | Full".
- **GPU resource lifetime**: `docs/architecture/viewer-gpu-lifetime.md`. Never call
  `UploadDocumentTextures` outside `PrepareFrame`; never destroy a bound Vulkan object or write a shared
  descriptor set from an upload path (`VulkanContext.DeferDestroy`); a resize is its own GPU-lifetime
  path; the cached image layer samples in TEXTURE space (divide UVs by CAPACITY). Run under
  `SDLVK_VALIDATION=1 SDLVK_SYNC_VALIDATION=1` and read `validation_report` whenever this area is touched.
- **Auto-crop, two tiers**: `Image.CoverageCropRectangle` goes by the area the master states (`STACKSEC`, what every frame
  reaches, #2952) less the holes in its coverage plane, and without that card by the plane alone
  (`MAPKIND=COVERAGE` sidecar: every frame on a count plane, by block median; 0.95 by block mean on a drizzle
  weight). It falls back to `CoverageEdgeWalk`; a master with no coverage plane can
  defeat the walk (V1045 Ori). A crop is a CLIP every draw path owes (destination AND source UVs),
  reaching the enhance INPUT too (`WCS.CroppedTo`, `AstroImageDocument.SourceCrop`, remembered across
  the toggle). Full rules and measurements: `docs/plans/viewer-prerelease-fixes.md` P25.
- **Absence is BORDER-REACHABLE for NaN as much as zero, and a weight deficit in the MIDDLE of a frame
  is not an edge**: only reachability from the border counts, or a saturated core (the Great Orion
  Trapezium) reads as an uncovered rim. `Image.FillInteriorHolesInPlace` then fills every interior hole
  (never the ring) so nothing downstream sees a NaN; three callers, no fourth implementation. The
  `BitMatrix` flood, its word-level perf and the full incident: `docs/plans/viewer-prerelease-fixes.md`,
  issue #250.
- **The sky behind the frame is its own toolbar button and key (`Y`, `ToolbarAction.SkyBackdrop`), not
  the annotation ladder's next rung**: a rung ANNOTATES the photograph from its own solution; the
  backdrop puts a second view BEHIND it and needs a WCS, which a rung has no precondition slot for.
  `ViewerState.ShowSkyBackdrop` is intent, `SkyBackdropActive` is capability (map + clock + catalog + a
  CD matrix); keep them apart so an unsolved frame remembers the request. Every other rule (grid
  ownership, pan clamp, site/instant provenance, object selection, the info panel, and why a click
  resolves against what is DRAWN rather than the catalogue) is shipped and pinned exactly as designed:
  `docs/plans/in-app-sky-atlas.md` § What shipped in the viewer, and P28 / P34 in
  `docs/plans/viewer-prerelease-fixes.md`.
- **Read the object catalogue through `ImageRendererBase.LoadedCatalog`, never
  `CelestialObjectDB.Value.Value`.** `AsyncLazy<T>.Value` is a non-blocking PEEK (`Result<T>?`); `Value`
  RETHROWS a failed load on every frame, so `LoadedCatalog` asks with `TryGet` instead.
- **The docked info strip REPORTS; settings live in toolbar popovers, never a panel of them in the strip.**
  Statistics collapse to a heading and open as a measured-column TABLE (`InfoPanelData.GetStatisticsTable`);
  the white balance and the tone are popovers. The rule was always about ROOM: it was written down when the
  owner asked for the statistics to stop taking "a shitton of space" and the white-balance sliders to move
  out (2026-09-11, "feat(viewer): the info strip reports"). So a verdict on what a section reports may sit
  on that section's line, which takes no room a reading needs: the Grade section's verdict, Good or a
  rejection's cause (#1951, `VerdictButtons`), drawn only once the frame is graded. A thin veil the star and patchiness tests cannot see is found against the expected sky for where the frame pointed (`LightGrading.ExpectedSkyCloudFrom`, #1974): the site's stored `ExpectedSkyModel` when the store has one for the rig, else the night's own frames fitted robustly, else no term, and the Cloud words name which. A stored model reads only frames inside what it was fitted on (`SkyCoverage`: the meridian sides and Moon states it saw, its airmass and hour range, with a margin); outside, the excess is NaN, never an extrapolation. The session's `LiveCloudJudge` reads the stored models like the viewer, and the stacker and the judge leave the night self-fit to the viewer (`selfFit: false`), where it is fitted off the render thread (#2069): the first verdict that asks starts the fit on the pool and reads no term (NaN) until it lands, one fit per object-night is reused by every snapshot whose samples for it are unchanged, a changed set refits only after the fit in flight has landed, and the viewer's frame loop repaints when `LightGrading.SelfFitGeneration` moves. The fit itself costs 39 to 298 ms for 300 to 2000 frames (`docs/measurements/sky-self-fit-cost.md`), now paid on the pool. A frame with a WCS also gets an absolute transparency from its Tycho-2 zero point against the stored model's clear line for its airmass (`PhotometricZeroPoint`, #1974); under 0.7 it reads Cloud, worded "transmits N % of a clear night's light", and the viewer awaits the catalogue only for such frames and never starts a plate solve. **The live rolling stack adds one wrapped "Live stack" line** (#1881):
  which raw frame its picture was built at, how far behind the playhead and how old, set on
  `ViewerState.LiveStackBuiltLine` by the controller's playback tick only while the Live view is on show
  (never Raw, never the Auto view's `FixedMaster`) and only when its wording changes, so the age costs
  one redraw a second and the strip needs no clock.
- **A popover is a `Layout.Builder.Popover` node plus a `PopoverState`, nothing else to declare.**
  DIR.Lib 10.0 retired the five-obligations-per-panel `IKeyboardClaimant` pattern for a topmost-first
  stack of painted popovers (`WindowUiSettings.PaintedPopovers`). A viewer toolbar button is a node declaring its
  own press (`ToolbarButtonNode`), so the handler-less region that is silently dead under the router cannot be
  written for one any more. Design + the incident: `docs/plans/dir-lib-10.md`.
- The **tone popover** (`ToolbarAction.Tone`) covers curves boost/mode and the highlight soft clip; the
  math (`HdrAmount`/`HdrKnee`/`Image.ApplyHdr`) is untouched, only the panel changed. Full design:
  `docs/plans/hdr-display.md`.

### Layout DSL (`DIR.Lib.Layout`)

GUI/TUI panels are immutable `Layout.Node` trees: `Layout.Engine.Arrange` measures,
`PixelWidgetBase.PaintLayout` draws and binds clicks **from the same arranged rect** (draw == hit by
construction). Engine + DSL reference: DIR.Lib's README; the engine features TianWen leans on, the five
traps in full, the alias and conditional-background rules, the TUI row contract and the pointer-cursor
rule: `docs/architecture/widgets-and-controls.md`, read it before any layout work. The short form:

- **Build trees with `Layout.Builder`** (`VStack/HStack/Text/Box/Fill/Spacer/Grid/Overlay/Split/Dock`)
  and the fluent `Layout.Node` methods, never `new Layout.Node.X { }` or `cursor += h`.
- **Alias, don't import**: `global using Layout = DIR.Lib.Layout;` and the qualified `Layout.Node`;
  `using DIR.Lib.Layout;` drops the `Node`/`Content`/`Size<T>` barewords into scope.
- **Conditional background**: `.Bg(color)` always sets a value, so `if (cond) n = n.Bg(color);`, never
  `.Bg(default)`.
- **Interactive sub-widgets** emit `Layout.Builder.Fill(key: "...")` and draw via `drawFill`; **a text
  field is NOT one**, it is `Layout.Builder.TextInput(state, fontSize)` (see below).
- **Responsive sizing is `Sizing.Star(weight, min, max)` + `.CollapseBelow(u)` + `WrapH`/`WrapV`**;
  orientation is a plain C# branch (canonical: `PlannerTab.BuildFrameLayout`).
- **Five silent traps** (all found on the Home board), in full in the doc above: `.RowH(h)` eats a
  preceding `.WFixed(w)`; a `Stack` places children at the cross-axis START; a `Node`'s default
  `Width` is `Auto`; never pair `.CollapseBelow(u)` with a Star minimum; an icon inks the full square
  it DECLARES.
- **A mark is a `Layout.Content.Icon`, never a symbol character in a `Text` run** (a glyph draws
  .notdef where the face lacks it); every step/jog/pan mark resolves in ONE place,
  `FormRowLayout.StepMark`.
- **A choice, a checkbox and a double-click are DECLARATIONS** (DIR.Lib 11.1):
  `Layout.Builder.ButtonGroup` (never per-segment hand-picked fills), `Layout.Builder.Checkbox` (never
  `"[x] "` in a label) and `.DoubleClickable(...)` (never a host arm on `clicks >= 2`). What is still
  hand-built and why: `docs/architecture/widgets-and-controls.md` rule 1.
- **`.PadX(u)` / `.Pad(across, down)` for a FIXED-height bar**, or the icon becomes a stub while the
  text overflows and goes on looking correct.
- **`PushClip(x, y, w, h)` / `PopClip()` on the widget base**, never `Renderer.PushClip` with a
  hand-built `RectInt`.
- **TUI rows are trees too** (Console.Lib 4.10): `IRowLayout.BuildRow(in RowContext)`, inline buttons
  via `.Clickable(...)` resolved by `ScrollableList.DispatchRowHit`; a new capability is a **field on
  `RowContext`**, never an overload.
- **A box should be the engine's MEASUREMENT of its content, not a sum of the constants the body draws
  with.** State a control's widest state as `widthSample:` ON the node. What still does this by hand:
  `docs/plans/viewer-layout-engine.md` (HIGH PRIORITY).
- **A tree shared by a window and a terminal is measured by each host's own context**, never summed: a row is a whole
  cell there and a small gap or padding is nothing. A builder that must know a height before arranging takes the
  measure from its host (`DesignHeight.Of`, as `HomeBoardLayout.Build` does).
- **A declared node takes DESIGN units**: a `Base*` constant, never a `Foo => BaseFoo * DpiScale` property,
  which the engine would scale a second time (the LOG label read "L..." at 2x), unless the tree is arranged
  at `DesignScale.One`. `DeclaredLayoutTakesDesignUnitsTests` fails on a device-pixel property named where a
  node is built; `/chrome-review` reads a diff for the rest (a value carried through a local, a box summed
  beside a node, a test seam that measures instead of reading the painted region).

### UI primitives: the cursor, a text field, and who holds focus

Full reasoning: `docs/architecture/widgets-and-controls.md` (cursor) and `docs/plans/automatic-text-input.md`
(field, focus, key routing). **Where this went is `docs/plans/dir-lib-10.md` (planned 2026-09-15)**: the pointer
rule (click places the caret, a second click selects the word, a drag extends), a shortcut declared on its node, and
popovers and sliders as nodes all landed by DIR.Lib 10 (2026-09-17), and no host hand-rolls `clicks >= 2 ->
SelectAll()` any more, and a field that takes the keyboard as its editor opens declares `focusOnOpen` (#1491). What
is left is the viewer chrome on the engine (#1489). A new field, popover or drag follows the rules below; do not add
a fourth key router.

- **The pointer's appearance is a property of a REGION, never a host predicate**: declare it beside the click
  (`RegisterClickable(..., cursor:)` / `.Clickable(hit, onClick, cursor)` / `.WithCursor(kind)`); the host asks
  `guiRenderer.CursorAt(x, y) ?? CursorKind.Default`; a region stating nothing is transparent (`null`, not
  Default), so a row inherits its card's cursor.
- **HOVER's z-order answer is the engine's** (DIR.Lib 11.14): an open popover's claim reaches what is painted BEFORE
  it (`WindowUiSettings.PointerClaim`), so `.BgHover` needs nothing, and hand-painted chrome asks `PointerHovers(rect)` /
  `HoverAllowedAt(x, y)`, the same rule. Never a list of open overlays (that was `OverlayOwnsPointer`, gone, and the sky
  palette's `SkyPaletteOwnsPointer` after it, #1513).
- **A child drawn in two passes is not a child.** The FITS viewer's sky backdrop draws under the photograph and its layer
  palette over the viewer's panels, which one `ChildrenUnderOwn` split cannot describe, so the map is a child painted UNDER
  (`ChildrenUnderOwn => 1`) and the viewer paints the palette itself at its place in the frame
  (`SkyMapTab.LayerPaletteTree` / `NoteLayerPaletteArranged`), its regions the viewer's own in that order: a menu opened over
  the palette takes its press. The grip drags as a `DragCapture` (`FloatingPalette.Build` taking a `DesignScale`, DIR.Lib
  11.28), so no host routes a move or a release to it, and a label under the photograph registers only its seen part
  (`SkyLabelRegions.Outside`, against `SkyMapState.OccludedByHost`). Pinned by `ViewerSkyPaletteRoutingTests` and
  `SkyMapPlanetDiscTests.APlanetsLabelTakesNoPressWhereAHostsPhotographCoversIt` (#1513).
- **Every host routes through `DIR.Lib.InputRouter`, and the ORDER is the engine's**: an open popover, then
  any PAINTED node whose declared `Shortcut` matches, then the focused field, then the widget. The desktop
  (`GuiEventHandlerBase`) and the browser (`Planner.razor`) keep only what is theirs (platform binding,
  pointer position, the rail's hover repaint, rAF coalescing) and call `AfterPaint()` once the frame is
  drawn. **A key binding that belongs to a CONTROL is declared with it**: a `.WithShortcut(key, mods)` on its
  node, or in the viewer its row in `ViewerShortcuts`, the one table its arms, its buttons' keys and its `?`
  panel come from; a key that is no control's stays an arm, since a declaration pays only where it removes a
  second copy (measured: `docs/plans/dir-lib-10.md`, "Shortcut adoption, measured"). Whether a binding beats
  a focused field is `KeyChord.BeatsFocusedField` (Ctrl, Alt or F1..F12 do; a bare letter does not). Matching
  against the PAINTED tree makes a binding inside a closed panel, or a chord for a locked tab, inert.
  - Ctrl+Tab / Ctrl+Shift+Tab name the NEXT tab rather than a tab, so they are answered before the router in
    `GuiEventHandlerBase`.
  - **A press on a region is CONSUMED there**, so anything that used to run after a hit test runs before the
    router, off a non-dispatching `HitTest` (the planner's handoff-divider drag, the last such site).
- **A text field is a declaration**, `Layout.Builder.TextInput(state, fontSize)` (`TextInputRenderer`,
  `TextInputHit`, `CursorKind.Text`; `CellLayout` on a terminal); `fontSize` is in DESIGN units; intrinsic
  width comes from the placeholder.
- **Focus is global but not settable, and there is ONE owner per window**: `DIR.Lib.TextInputFocus` owns the
  transition, the host binds `FocusChanged` ONCE (SDL `StartTextInput`/`StopTextInput`, web
  `CanvasTextOverlay`); `Focus` is idempotent and SELECTS its seed, so `Focus(input, value)` is the whole of
  "open an editor on this value". The instance is `WindowUiSettings.Focus` (`GuiAppState.AdoptWindowSettings`,
  `WebSkyMapTab.ShareWindowWith`). **Two owners is the bug class.**
- **`BlurIfUnpainted` is the router's `AfterPaint()`**, once per frame after the paint, with everything
  painted.
- **`TextInputInteraction` reads `ctx.Focus.Current`**, takes `KeyContext.TabFields` as a callback, and
  **swallows every key while a field is focused**, which is why a binding that must survive one is a
  `.Shortcut`, not a case in the host's key switch.

### Per-window widget state: `DpiScale` / `FontPath` / `EmojiFontPath` are properties, not parameters

A value constant for the whole window is a `virtual` property on `PixelWidgetBase<TSurface>` (DIR.Lib):
set once by the host, propagated by a composite widget overriding the setter, resolved by
`RenderLayout`/`ArrangeLayout`/`PaintLayout` as `?? DpiScale` / `?? FontPath`; `dpiScale: 1f` is the
device-px escape hatch and a `PixelMeasureContext` overload covers a per-axis scale or a cell-authored
tree (build it ONCE and pass the same instance to Arrange and Paint). **Do NOT reintroduce these as
`Render`/helper parameters**: per-window constant -> property, per-call derived -> parameter; `fontSize`
is NEVER a property (`AltitudeChartRenderer` keeps its own). Breakdown:
`docs/plans/dpi-scale.md`.

**Widgets in one window do NOT share a scale.** The GUI's chrome and tabs carry `GuiTheme.InterfaceScale` (1.15) over
the window's DPI (DIR.Lib 11.8's per-widget `InterfaceScale`, set in `VkGuiRenderer`); the viewers they embed (the Live
Session preview, the guide camera, the planetary view) do not, so a viewer's toolbar keeps its `tianwen-fits` size. A
widget's `DpiScale` and `Scale` include its own scale: **never read `Ui.DpiScale`** (the window's) in a widget
(`DeclaredLayoutTakesDesignUnitsTests.NoWidgetReadsTheWindowsDpiStraight`), and never carry one widget's scale or metrics
into another's layout (`chrome-review` rule 7); a rect handed over in surface pixels is fine.

**Which FACE they get is one decision, `BundledFonts.Resolve()`**, returning `(Text, Emoji, Fallback)`
together for all three hosts; **a direct `FontResolver.` call in production code is a regression**
(tests exempt). Resolving a subset is the bug it prevents (the viewer had faces but no
`FontFallback`, could not ask `CanRender`, and every missing glyph was found by eye); bundled first
because only a bundled face has known COVERAGE. **Both viewer and GUI bundle both faces**, and
which one draws a given rune is Unicode's DEFAULT PRESENTATION, not coverage order (DIR.Lib 8.15's
`EmojiPresentation`): a pictograph comes from the emoji face even where DejaVu has an outline for
it, while text-default marks (checks, stars, arrows, the warning sign) stay on the text face. So a
NEW mark is picked by what the codepoint IS, and a colour glyph cannot be tinted or dimmed, which
is what a baked icon is for. The `Lazy<FontSet>` cache and what is outstanding:
`docs/plans/font-roles-and-icon-baking.md`.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### FITS Viewer Widget (`ImageRendererBase<TSurface>`) (from CLAUDE.md)

- **A light's grade is its sharpness AND what the sharpness cannot see** (#1951): `LightGrading.Verdict` is the ONE place
  a frame is judged, in the LIB (`TianWen.Lib.Imaging.Grading`, #1981) so the stacker and the node read the same verdict, which
  a caller outside the viewer takes BEFORE background normalization (it erases the night-sky term); only its colours stay in the
  UI (`LightGradeColours`, the file list's row and the Grade line). The verdict is capped by the sky's patchiness against the group's
  clearest tenth (`Image.SkyPatchiness`: cloud is unevenness LARGER than a tile, which a uniform dimming and the star score
  never show; 1.3x, and only where it is also 1.2x the 20th percentile of the frames within 60 minutes, `LocalCloudFrom`,
  which is what stops a rising target's first hour reading as cloud), by the sky LEVEL against the NIGHT's darkest tenth
  across targets (`NightSkyCloudFrom` 1.8x, grouped per rig, `LightGrading.RigOf`: gain, offset, ISO, instrument and telescope as well as the
  group's sensor, filter, exposure (to two figures, `LightGradeKey.ExposureKeyMs`) and bin, since a level in counts scales with all of them; the patchiness baselines
  (`ClearestPatchiness`, `LocalFloor`) are per rig too; it sees a target cloudy from
  its first frame to its last; a frame the Moon lit more than the night's darkest is cloud only where its sky is also 1.5x what the Moon
  makes expected, `MoonlitSkyCloudFrom`, below) and by twilight (`SolarAltitude.Twilight`, the frame's DATE-OBS and site, past -18 degrees;
  the Sun is a twilight frame's ONLY cause, neither cloud term judges it). A row's marks
  are colour emoji in the file list, and baked masks only in Night or with no emoji face, and on the verdict buttons
  (`ImageRendererBase.GradeMarks.cs`, `GradeMarksInColour`); a reject is the `BAD_` rename the stacker reads, its CAUSE in the
  name (`BAD_CLOUD_`, `BAD_STREAKY_`, `BAD_DEFOCUSED_`, `BAD_OBSTRUCTION_`; a bare `BAD_` is N.I.N.A.'s, unspecified), Good takes
  both off (`CaptureRejection.TryMark` / `CauseOf`, this name only, the count of other hard links said). **A run is not its own clear baseline** (#1976): a group or night baseline far above the rig's clear reference from another night (`Viewer/clear-sky.json`, `LightGradeReferenceStore`, recorded from folders at least half of whose frames graded clear) is replaced by it, said in the tooltip, and with none the run is judged on its own baselines alone and says so. **A frame is scored on its stars over SNR 30** (`LightGrading.ScoredSnrFloor`; detection depth flips a raw count 2.5x, #2010) **and as a share of the best CLEAR frame**. **Cloud is also a sky that turns against its OWN trend**
  (`SkyOverTrend`, `SkyRiseFrom` 4 % and 6x the line's scatter, the line fitted to the hour before, from ten clear frames or four spanning 20 minutes, so a held rise reads for 51 minutes at 1 minute subs, about 30 at 10 and none at 20 minute subs; a smooth climb or fall is a
  target, never cloud), **and every frame between two cloud frames within `CloudBracketSpan` (15 min) is cloud** (broken cloud
  leaves clear-looking frames inside a bank): on the owner's 2026-09-12 marks 17 of 42 caught became 37, 09-10 40 of 44 became 42.
  **A sky the Moon lit is not a cloudy one** (2026-12, `LightGrading.Moon.cs`, `docs/measurements/moonlit-sky-2026-12.md`). A night's darkest
  tenth is taken with the Moon down where it is down for part of the night, so whole clear moonlit runs read as cloud. What a frame's own moonlight
  is comes from where it pointed and the Moon stood (`Astrometry/Moonlight.cs`, 0 where the frame does not say); what a nanolambert of it adds in
  counts is the rig's own, so it is read off the night's frames, never off a sky model. The tooltip says both, "3.1x as bright as the
  night's darkest, 1.9x what the Moon explains". A rise of the sky the Moon can have made is no rise (`MostTheMoonAdded`). A clear night on file
  keeps its darkest sky's moonlight and what a nanolambert added (`LightGradeReference.Moonlight`, `MoonResponse`), and is asked before the
  newest where it was as moonlit as this one; with none that can say, the run is judged on its own baselines alone and says so.
  **A thin smooth veil is read against the EXPECTED sky** (#1974, `LightGrade.Surface`/`Covariates`, `ExpectedSkyModel`): the summed level and gradient excess, in the model's own clear sigma, at `ExpectedSkyCloudFrom` (5) is Cloud; the site's stored model for the rig first (`ViewerState.ExpectedSky`, loaded off the render thread once per folder), else one fitted robustly from the night's, rig's and OBJECT's own frames (`SelfFitMinFrames` 30 over `SelfFitMinAirmassSpan`), fitted OFF the render thread, a FIRST fit reading NO term until it lands and a refit the object-night's previous fit (#2069: `LightGrading`'s `SelfFitMemo`, one fit per object-night reused while its samples are unchanged, the viewer's idle loop woken by `SelfFitGeneration`, `ViewerController.SelfFitWantsFrame`), else NO term, never a guess. A stored model reads only frames inside its `SkyCoverage`, else NaN; the session's judge reads the stored models, the stacker and the judge never self-fit (`selfFit: false`). **Transparency is absolute and read from the STORED model only** (`PhotometricZeroPoint`, shared with SPCC: median of V + 2.5 log10 flux over Tycho-2 matches, against the rig's clear line `zp0 - k X`; `LightGradeVerdict.Transparency`, `TransparencyCloudBelow` 0.7): a frame needs a WCS, a group is never its own reference, so a uniformly dim run reads Cloud where its own baseline would not.
  **A `MAYBE_CLOUD_` name is the session's SUSPICION, never a reject** (#1977, `CaptureRejection.IsSuspectedCloud`;
  `IsRejectedAtCapture` is false for it): the stacker leaves it out unless `--include-maybe-cloud`; the row carries its own mark
  (`GradeMark.SuspectedCloud`, a sun behind cloud, the cloud mask at half ink), neither thumb is inked as its state, Cloud confirms
  it as `BAD_CLOUD_` and Good drops the prefix, through the same rename; and the Grade section counts the folder's suspected
  frames apart from the rejected and the unmarked (`FolderMarkTally`, by name alone).

### UI Primitives: the cursor, a text field, and who holds focus (from CLAUDE.md)

- **The pointer's appearance is a property of a REGION, never a host predicate** (`RegisterClickable(...,
  cursor:)` / `.Clickable(hit, onClick, cursor)` / `.WithCursor(kind)`; the host asks `guiRenderer.CursorAt(x, y)
  ?? CursorKind.Default`; a region stating nothing is transparent, `null`).
- **A tooltip is a declaration** (`.WithTooltip(text)`, or `(text, side)`, on the node or its region), and a host paints
  the router's due one LAST in its frame through DIR.Lib's `Layout.Builder.Tooltip`, with `InputRouter.TooltipNeedsFrame`
  in its redraw check (#1446); never a box measured and placed by hand, which is how three painters with no hover delay
  came to exist while every `.WithTooltip` was dead.
