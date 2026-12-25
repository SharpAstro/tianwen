# One colour core across the org site, the GUI and the viewer

Status: **C0, C1 and C2 are DONE (2026-08-07/08).** Three palettes ship on one 16-role `UiPalette`,
F12 toggles Night, and the sweep is down to **98 literals from the original 317**, all of them
deliberate and noted at their declaration. C3 to C5 are open, and C4 has shrunk.

Three surfaces carry three unrelated palettes today. This unifies them on one token set with
four states (System / Light / Dark / Night), where Night is a dark-adaptation mode for use at
the mount, not a restyling of dark mode.

## Why now

The immediate trigger was wanting the desktop's own light/dark setting to drive the app, which
the sibling `pdf-viewer` recently gained. But following the desktop is meaningless without a
light theme to follow it to, and adding a second theme to the app exposes the real problem:
the theme records only cover the eight shared chrome roles, and **317 colour literals outside
tests** sit outside them.

```
266  TianWen.UI.Abstractions
 43  TianWen.UI.Gui
  6  TianWen.Cli
  1  TianWen.UI.FitsViewer
  1  TianWen.Lib
```

Both `GuiTheme` and `ViewerTheme` say in their doc comments that tab-specific colours
"deliberately stay local to their owner". That was correct for a single fixed dark theme and is
exactly wrong for a second one, because a state switch has to reach every literal. Turning those
into role lookups is the bulk of this work; the palette values are an afternoon.

**And the blast radius does not stop at this repo.** `DIR.Lib` already carries `UiPalette`, but it
*also* carries concrete colours of its own that a state switch has to reach, baked as
`private static readonly` with no seam to override them:

- `TabBar` holds eight (`BarBg #14141c`, `ActiveBg #2c2c3c`, `Separator #3a3a48`,
  `ActiveAccent #4488ff`, and so on). Those values are not arbitrary; they are the sibling
  `pdf-viewer`'s dark palette, baked into a shared widget from its first consumer.
- `MenuColors` is a `record` with five defaults, so it is at least overridable per instance, but
  its defaults are `VkMenuWidget`'s original palette rather than anything role-derived.

`pdf-viewer` has already solved the TabBar half in the `drawboard` fork, and the shape is the one
to copy rather than reinvent: a `TabBarColors` record with a `FromPalette(UiPalette)` factory, plus
a settable `TabBar.Colors`, derived by the consumer **only when the theme moves** rather than per
frame. Porting that upstream is a small, well-specified change with a working reference. `TabBar`
is consumed beyond TianWen, so it wants to land as a DIR.Lib minor rather than as a local patch.

## The three palettes as they stand

| Role | Site dark | `GuiTheme` | `ViewerTheme` |
|---|---|---|---|
| Deepest bg | `#070a12` | `#16161e` | `#1a1a1a` |
| Panel | `#0d1220` | `#1e1e28` | `#262626` |
| Header / strip | `#111829` | `#22222c` | `#2e2e33` |
| Body text | `#dbe2ee` | `#cccccc` | `#e6e6e6` |
| Dim text | `#8895ac` | `#888888` | `#b3b3b3` |
| Accent | `#66ddcc` teal | `#88aadd` blue | `#99ccff` cyan |
| Separator | `#1b2334` | `#333344` | `#4d4d59` |

Three accents with nothing tying them together, and three neutral ramps that differ in hue bias:
the site's is strongly blue, `GuiTheme` faintly blue, `ViewerTheme` pure neutral grey (R=G=B
exactly). The GUI hosts the viewer in a tab, so the last two sit side by side and the viewer
reads visibly colder and flatter than its host.

Two smaller findings, both fixed by the table below:

- `GuiTheme.HeaderText` is doing double duty as header colour and de-facto accent, while
  `Selection` (`#203050`) is a near-black navy that barely registers.
- The org profile README has no colour surface at all. GitHub renders it, so the only levers
  there are the avatar and the images. Nothing to do.

## Candidates

`tools/theme-mocks.py` renders three candidate cores, each in Light / Dark / Night, as the same
slice of the GUI (rail, header, mount telemetry, guide graph, severity trio, progress) so they are
comparable. Output plus a contact sheet and an `index.html` contact sheet land in
`docs/plans/colour-theme-mocks/`. Re-run it after changing any value; it also prints the contrast
and rod numbers.

| Core | Argument | Night rod index |
|---|---|---|
| **A. Observatory** | The site palette extended to the app. Teal reads as instrument readout, and it is continuous with what ships at `sharpastro.github.io`. | 0.034 |
| **B. Plate** | Cool neutrals, one accent, no secondary. Closest to today's `GuiTheme`, so the lowest visual shock, and the strictest Night (nearest to R-only). | **0.024** |
| **C. Ember** | Warm neutrals, amber-led. Dark to Night becomes a shift in degree rather than in kind, so the app keeps one identity across all four states. | 0.053 |

The numbers say what the pitches cannot. C. Ember's continuity is real but it is the most
rod-stimulating Night of the three, by roughly 2.2x over B, because the warmth it carries into Dark
is green-channel content it then cannot drop. B. Plate wins Night on the metric and loses on
identity, being the least distinguishable from any other dark tool. A sits between them and is the
only one already shipping somewhere.

Night body-text contrast tracks the same axis: B `#cc0f00` is 3.60:1, A `#d92200` is 4.13:1, C
`#e04a00` is 4.98:1. Only C clears AA, and it clears it by spending exactly the green the rod index
is penalising. That trade is the decision.

## The core

Twelve roles, four states, identical role names on every surface so consumers are state-blind.

**CHOSEN 2026-08-07 (user, from the studio): B. Plate for Light and Dark, C. Ember for Night.**

| Role | Light | Dark | Night |
|---|---|---|---|
| `ContentBg` | `#f2f4f6` | `#101318` | `#000000` |
| `PanelBg` | `#ffffff` | `#171b22` | `#0c0400` |
| `HeaderBg` | `#e9edf1` | `#1e232c` | `#180800` |
| `Separator` | `#d8dee5` | `#2a3039` | `#2e1200` |
| `SeparatorStrong` | `#bcc5cf` | `#3c444f` | `#4d1e00` |
| `BodyText` | `#14181d` | `#e2e6ec` | `#e04a00` |
| `DimText` | `#5a626c` | `#8b939f` | `#b83c00` |
| `Accent` | `#b83c00` | `#ff5e00` | `#ff6a00` |
| `AccentAlt` | `#b83c00` | `#ff5e00` | `#a83c00` |
| `Info` | `#0a63a8` | `#7cc4ff` | `#8c3000` |
| `Warn` | `#7a5c00` | `#ccac18` | `#cc5c00` |
| `Error` | `#b02a20` | `#ff7a70` | `#ff1500` |

`HeaderText` folds into `Accent` (see the widening section: they were the same field, which is why
the app had no accent). Light and Dark share one accent, so `AccentAlt` equals `Accent` there and
the guide graph's two traces separate by dash rather than hue; Night gives `AccentAlt` a muted
variant so it does not collide with `Warn`.

**2026-11-05, #2025: the accent is the logo's orange in Light and Dark** (it was blue, `#0a63a8` /
`#7cc4ff`; the web planner's CSS was teal). Light takes the site's darker shade `#b83c00` (5.70:1 on
`PanelBg`, 4.84:1 on `HeaderBg`; the logo's own `#e04a00` is about 4:1 on white), Dark `#ff5e00` (5.63:1
and 5.15:1), hues 19.6 and 22.1 degrees against the logo's 19.6. Night is untouched, pinned by its exact
values. What moved with it, and why:
- **`Warn` moved towards yellow** (Light `#8a5000` to the olive-ochre `#7a5c00`, Dark `#e8a33c` to the
  yellow-amber `#ccac18`). The old amber was 16 degrees from the orange accent, so a highlighted
  control read as a warning; it is now 26 degrees clear of `Accent` and at least 41 clear of `Error`
  (`GuiThemeTests.AccentWarnAndErrorStayApartByHue`). Dark's is held dark enough that BodyText on `ConfirmForceBg` stays at 4.71:1 (the first
  pick, `#dcb81c`, dropped it to 4.29:1) and the Caution mix carries a white label at 5.3:1.
- **`Info` is no longer `Accent`**: it stays the blue, because `SkyBand` draws the twilight ramp from its
  hue and the home board's dot needs Info, Success and DimText three ways apart.
- **`Selection` went from a blue wash to a warm neutral** (Light `#f6e6da`, Dark `#302820`): accent text
  on the old blue measured 4.48:1 and 4.40:1, under AA, and it is the same subtle 1.2:1 band as before.
- **The guide frame's crosshair and the scatter's latest dot are `Success`, not `Accent`**: the RA/Dec
  literals keep their hues (the calibration reticle's RA arm and the Dec label are orange), and an
  orange crosshair beside them was no mark at all. Night has no green, so there `Success` is its accent,
  which is what both drew before.

**Dark is `GuiTheme` retuned, not replaced.** Same cool-neutral family, but the ramp gains a real
blue bias (today's `#1e1e28` has R=G with only blue lifted, which reads faintly violet; `#171b22`
steps R<G<B and reads as a true cool grey), and every text pair gains contrast: body 10.29:1 ->
13.78:1, dim 4.66:1 -> 5.57:1, accent 6.96:1 -> 9.21:1.

**Mixing cores across states is deliberate.** Taking Ember's Night loses its Dark-to-Night
continuity, which was that core's whole pitch. That is the right trade: continuity is only a virtue
if Dark and Night should feel like the same place, and Night is a mode that must never be entered
by accident and must be unmistakable once entered. A visible discontinuity at that boundary is
doing useful work.

**The site keeps its own Dark and Light** (`#070a12` void, teal `#66ddcc`, amber `#ffb35c`). The
original plan had the app adopt them; the studio comparison went the other way. So the site and the
app now share the token *vocabulary* and the four-state model but not the values, and that is a
deliberate split rather than drift: a landing page wants a memorable identity, and an instrument
panel wants neutral surrounds that do not tint the images and charts on top of them. Do not
"reconcile" them later without re-reading this paragraph.

Mapping onto `DIR.Lib.UiPalette`'s eight roles:

```
ContentBg   -> void
PanelBg     -> panel
HeaderBg    -> panel-2
HeaderText  -> accent
BodyText    -> text
DimText     -> dim
Separator   -> line
Selection   -> line-strong, or the desktop accent where one is published
```

`ViewerTheme` keeps its own `UiMetrics` (18px base font against the GUI's 14px) and its five
translucent panel fills. Those are alpha decisions rather than colour ones and do not map onto
the opaque shared roles.

## Widening `UiPalette` (in scope, and cheapest now)

**Nothing outside this repo consumes `UiPalette` yet.** Declared in one DIR.Lib file, referenced by
zero files in `Console.Lib`, `SdlVulkan.Renderer` and `WebGl.Renderer`, and by three in TianWen
(`GuiTheme`, `ViewerTheme`, `EquipmentPanelLayout`), plus `pdf-viewer`'s `ChromePalette` in the
`drawboard` fork. So the "cut an API in one wave, no shims" rule costs about four files here. It
will not stay that cheap: the moment the other renderers adopt it the same change becomes a
coordinated multi-repo release. Widen it before they do.

Eight roles cannot express a four-state theme. What is missing:

| Add | Why |
|---|---|
| `Accent` | `HeaderText` is currently doing double duty as both, which is why `GuiTheme.Selection` ended up a near-black navy with no accent anywhere. Splitting them is finding 4 above. |
| `AccentAlt` | The guide graph needs two traces. Today they are literals. Defaults to `Accent` for a single-accent core like B. |
| `SeparatorStrong` | Two rule weights, which the site already uses (`line` against `line-strong`). Defaults to `Separator`. |
| `Focus` | Keyboard focus is not selection, and conflating them means a focus ring that vanishes on the selected row. Defaults to `Accent`; Night states an amber of its own ("What is chosen at night, and what has the focus"). |
| `Info` / `Warn` / `Error` | See below. |
| `IsDark` | `pdf-viewer` threads a separate `dark` bool through every draw call because the palette cannot answer it. A palette that knows what ground it is makes overlay alpha, shadow direction and icon inversion derivable instead of parameters. |

**The semantic three belong on the palette, and the current reasoning against it does not hold.**
`GuiTheme` keeps them out on the grounds that `UiPalette` "lives in DIR.Lib and knows nothing about
notifications". But info / warn / error are generic UI severity, not a notification concept; the
notifications feed is merely the first consumer. More decisively, the moment a second state exists
they must switch in lockstep with everything else, so leaving them out means every consumer
re-derives three colours per state by hand. That is the same duplication the theme records were
extracted to kill.

**Change the shape too: `readonly record struct` to `sealed record`.** Three reasons, and the
middle one is the one that bites:

- **Additive growth stops breaking call sites.** A positional record means every new role edits
  every construction. Fifteen positional arguments is also unreadable.
- **`required` becomes enforceable.** A record *struct* always has an implicit parameterless
  constructor that property initializers do not run, so `default(UiPalette)` and `new UiPalette()`
  both yield all-zero, which for a palette is transparent black painted silently everywhere. This
  is the recorded record-struct default-constructor gotcha, and a palette is the worst possible
  place for it: the failure is invisible rather than loud. A `sealed record` makes the omission a
  compile error and a null a clean throw.
- **It is cheaper to pass.** A reference against fifteen inline fields, provided the palette is
  derived when the theme *moves* rather than per frame, which `pdf-viewer` already learned and
  documented.

Roles that default to another role need a nullable backing field rather than a property
initializer, since an initializer cannot reference a sibling:

```csharp
private readonly RGBAColor32? _separatorStrong;
public RGBAColor32 SeparatorStrong
{
    get => _separatorStrong ?? Separator;
    init => _separatorStrong = value;
}
```

`MenuColors` in the same library is already a `record` class with defaulted init properties, so
this is the library's own established shape rather than a new one.

**Then give the widgets the seam.** `TabBarColors.FromPalette(UiPalette)` plus a settable
`TabBar.Colors`, ported from the `drawboard` fork; `MenuColors` gains the same factory so its
defaults stop being `VkMenuWidget`'s frozen palette. Both are additive.

## Night mode

### It is a fourth state, never what "dark" resolves to

Most TianWen hours are desk hours: planning, stacking, reviewing subs, in a normally lit room.
Red on black there is fatiguing for no benefit, because dark adaptation only matters within a few
metres of the eyepiece. So Night must be unreachable by accident (System-dark must never resolve
to it) and reachable in one keystroke at the mount.

This mirrors what `pdf-viewer/src/PdfViewer/View/ContentTheme.cs` concluded for its own four
states: "four states rather than a toggle, so 'follow the desktop' is a real choice and not merely
the initial value of a boolean the reader then has to keep in step by hand."

### Red is the only cheap channel. Green and blue are both expensive

The rule that shapes the whole Night column: **B = 0 everywhere, and G is the scarce currency you
spend to buy hue separation.**

Rods peak near 507 nm, but neither sRGB primary sits there. Taking the scotopic luminous
efficiency V'(lambda) at each primary's dominant wavelength:

| Primary | Dominant | V'(lambda) | Relative cost |
|---|---|---|---|
| Red | ~611 nm | 0.0155 | 1x |
| Green | ~549 nm | 0.49 | 32x |
| Blue | ~464 nm | 0.61 | 39x |

So the framing is not "avoid blue". Blue is marginally *worse* than green per unit radiance, and
both are roughly 30 to 40 times worse than red. The popular "blue light" advice is about circadian
melatonin, a different mechanism, and following it here would protect the wrong thing by implying
green is safe. It is not.

Green-channel budget in the table above: text 34, dim 24, accent 59, info 48, warn 92, error 21.
Blue is zero in every one.

`tools/theme-mocks.py` computes this as a **rod index** per palette so the trade-off is read rather
than guessed. What it shows for the candidates: warn `#cc5c00` costs 0.062 against error
`#ff1500` at 0.019, so the hue separation between them is bought at roughly 3.3x the rod
stimulation. That is the price of a distinguishable warn, stated rather than hidden.

### Semantic hue survives, which is why Night is worth doing

Hue discrimination continues inside the long-wavelength band because cones keep working there
while rods do not. Of the three current accents only `SeverityInfo` `#5588cc` is blue-dominant
and has to change character; `SeverityWarn` `#cc9933` is already amber and needs its green
restrained; `SeverityError` `#cc4444` is already red.

One trap, because it inverts the obvious choice. Green carries 71.5% of relative luminance, so a
true amber warn out-shouts a red error:

| Role | Night | Relative luminance |
|---|---|---|
| `info` `#993000` | recedes, as it should | 0.088 |
| `warn` `#cc5c00` | burnt orange | 0.205 |
| `error` `#ff1500` | red | **0.218** |

Dialing warn back from amber to burnt orange restores the ordering on luminance while keeping the
hues apart. That pair is the tightest call in the palette (about 22 degrees of hue) and wants
validating at the mount, so error should also carry a form cue (filled stripe against warn's
outline) as cheap insurance.

Anything that currently encodes meaning in hue needs the same treatment: cooling state, the flip
countdown. In Night they take positions in the warm band plus a dash or weight difference. Cooling
has it since 2026-12-23: a camera's temperature is the accent and its cooler's power the accent's
dim weight (`LiveSessionTab.CoolingColors`), and the temperature's line is the heavier one in every
state. Which camera it is stands over its column, so Night loses nothing with the camera's hue.

**The guide graph is the exception, by the user's call (2026-08-08): RA and Dec keep their blue and
orange in every state.** The two traces are the one place where a Night-safe pair genuinely cannot
be found, since neither blue nor green is available and two warm hues 20 degrees apart are not
separable at speed on a scrolling plot. Recolouring them would have meant inventing a dash or
weight distinction for the sake of a rule, on the surface most likely to be read at a glance.
Leaving them is a deliberate hole in Night's coverage rather than an oversight, and it is a small
one: the guide graph is a bounded region, not a full-screen ground.

### In Night, labels use BodyText. DimText is for chrome nobody reads

Found by eye in the studio, then confirmed as structural rather than as a bad hex. Pure red on
black caps at 5.25:1, so the **entire** Night text ladder has to fit between 1:1 and that ceiling.
Body sits at 4.98:1, close to it. Any `DimText` that clears AA at 4.5:1 is then within a hair of
body and stops reading as secondary at all, while anything clearly secondary falls under AA. Both
cannot hold. Lifting Ember's dim from `#a83500` (3.07:1) to `#b83c00` (3.57:1) is the whole
available margin.

So the rule, not the colour, carries it: **anything that has to be read uses `BodyText` in Night.**
In the Mount card, "RA" and its value both need reading and are already separated by position (left
label, right value), so the label does not need to be dimmer as well. `DimText` survives in Night
only for chrome that genuinely need not be read.

This is the same "encode in form, not in colour" principle the section above applies to hue,
extended to luminance. It is also why the Light and Dark states keep a normal three-step text
ladder: they have the headroom, and Night does not.

### Contrast ceiling, stated plainly

Red's luminance coefficient is 0.2126, so **pure red on black tops out at 5.25:1 and AAA is
structurally unreachable in Night.** `text` at `#d92200` on black is 4.16:1, just under AA.

Night buys dark adaptation by spending measured contrast. The compensation is type size and
weight, not a brighter palette. Dark adaptation responds to absolute luminance while WCAG measures
a ratio, and the two are orthogonal: a global brightness control preserves every ratio in the
palette while dropping the absolute level, which is the lever that actually matters at the mount.

### The image is left alone

No red render path for frames, and therefore no work in the GLSL or CPU stretch paths and no risk
to the pipeline. Astro exposures are faint by nature, so the bright surface at the mount is the
chrome, not the picture.

The one case that is genuinely not dark is a hard autostretch of a bright target, which lifts the
background to mid-grey. If that ever proves annoying in the field the answer is the window-level
luminance scale above, which recolours nothing.

## System theme detection

Not in `SdlVulkan.Renderer`; it carries no theme code at all. Everything `pdf-viewer` built sits
in its own `View/` directory on four primitives, three of which we already have:

| Piece | Mechanism | Status here |
|---|---|---|
| Light/dark detection | `SDL3.SDL.GetSystemTheme()` | Available. `TianWen.UI.Gui` and `.FitsViewer` both reference `SDL3-CS` directly. |
| Title bar follows theme | `DwmSetWindowAttribute`, `DWMWA_USE_IMMERSIVE_DARK_MODE` (20, falling back to 19) | Win32 P/Invoke, app-local, about 40 lines. |
| Desktop accent | `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent\AccentPalette` | Registry read, app-local. |
| Palette roles | `DIR.Lib.UiPalette` | Already in use by both theme records. |

Two details worth copying rather than rediscovering:

- **Resolve the theme once per frame and pass the answer down.** It reaches a P/Invoke and the
  draw asks "am I dark" per element.
- **Take the right entry from the accent ramp.** Windows publishes eight colours, not one. Dark
  chrome takes `Light2` (index 1) and light chrome takes `Dark1` (index 4), the pairing WinUI
  itself applies, because the user picked their accent against a wallpaper rather than against our
  panels. The fourth byte of each entry is not an alpha; passing it through as one paints nothing.

The three Windows-specific pieces have a genuine claim on `SdlVulkan.Renderer` (a windowing
library is the right home for "what theme is the desktop" and "theme the title bar"), and the
accent reader arguably belongs in `DIR.Lib`. Neither is a blocker; upstream them once the shape
has settled in one consumer.

## Phases

Tracked by #834, #835, and C6 below by #2125 and #2126.

| Phase | Work | Blocks |
|---|---|---|
| C0 | **DONE 2026-08-07. DIR.Lib**: `UiPalette` widened to 16 roles as a `sealed record` with computed `IsDark`; new `TabBarColors` + `FromPalette` and a settable `TabBar.Colors`; `MenuColors.FromPalette`. Pinned by `UiPaletteTests` (11). | C1 |
| C1 | **DONE 2026-08-07.** `GuiTheme` now carries all three palettes plus `Apply`/`Resolve`; `ViewerTheme` follows it instead of holding a second scheme. | everything |
| C2a | **DONE 2026-08-08.** Unfreeze the palette snapshots: 34 `static readonly` fields initialised from `GuiTheme.Palette` across six tabs, plus `EquipmentPanelStyle.Default` and `HomeBoardStyle.Default`, to computed properties. This was the actual reason F12 only moved the Home board. | C2b |
| C2b | **DONE 2026-08-08.** Window chrome (`VkGuiRenderer`) onto roles: 17 literals to 0. `GuiTheme.InkOn` for ink on a semantic fill. A 16-pair contrast matrix pinned in `GuiThemeTests`. | |
| C2c | **DONE 2026-08-08.** The sweep proper: 300 literals to 98. Adds the derivations it needed (`Mix`, `AltRowBg`, five named button fills, `SkyBand`/`SkyInk`) so a tint stays derived instead of becoming a new literal. What remains is categorical series and the two-trace exemption, noted at each declaration. | C4 |
| C3 | `SDL3.SDL.GetSystemTheme()`, title bar, desktop accent. Persist the choice; add the state cycle. **The keystroke half is done** (F12 toggles Night, restoring the state it came from). | |
| C4 | Non-hue reinforcement wherever meaning was carried by hue: cooling (**done 2026-12-23**, and a polar alignment's lights: filled once it is so, an empty outline until then), flip countdown, severity fill-vs-outline. **Guide RA/Dec is out of scope** (user, 2026-08-08: stays as is). | |
| C5 | Field-validate Night at the mount, especially the warn/error pair, and tune. | C1 to C4 |

`profile/README.md` needs no change. The site was said here to need none either; C6c below is the change it came to need
once the accent moved to the logo's orange.

## C6. The brand orange is the colour of an action

Raised by the owner on 2026-11-14, reviewing the surfaces after #2025 gave Light and Dark the logo's orange as their accent.
What that left: the buttons that START something were still green, the TUI had no palette at all, and the org site's accent
was still teal. One rule for all three: **the accent is the colour of the primary action, and green means a state that is
good** (online, guiding well, a clear frame, a pinned target).

tianwen does not take the desktop's accent colour (the last third of C3 as first written): the orange is the brand's, on
purpose. An app with no brand of its own does take it: the PDF viewer (`SystemAccent` there) and pilot.

### C6a. Primary actions take the accent, green stays status

Tracked by #2125.

- `GuiTheme.GoButtonBg` is the accent at FULL strength, and its label is `GuiTheme.GoButtonInk` (`InkOn` of the fill), never
  a text role. A mid orange (the 55 % mix the green had) carries neither ink at 4.5:1 once hovered; the full accent carries
  one in every state, and which one differs: the dark ink in Dark and Night, white in Light.
- Solid where `GuiTheme.Chosen` (the selected segment) is a mix by day and an edge at night, so "start" outranks "selected".
- Connect All and Start Session, which were a solid `Success`, ask `GoButtonBg`.
- A choice that is ON (the planetary panel's checks, the planner's rating filter) is a selection: `GuiTheme.Chosen`. By day that is
  a wash of the accent under the body text (7.1:1 in Light, 5.5:1 in Dark), never under the accent: on a wash of itself that is 2.3:1
  and 2.2:1, and the planetary panel wrote every chosen value in it. Under the pointer the fill steps away from its ink, not toward it.
  At night it is a dark fill with an edge: "What is chosen at night, and what has the focus" below.
- An ink of one's own is asked for with the fill it stands on, `GuiTheme.ReadableInk`: "Every word is measured where it stands"
  below.
- Kept green, as states: the status dots, the guide scatter and crosshair, a light's grade, the altitude chart, a pinned
  row and the atlas's Pin button, the session toggles' on and off pair.
- Night's go buttons were the same 55 % mix (its `Success` falls back to the accent) under a `BodyText` label, about 1.8:1.
  They are the solid accent under the measured ink now, which is the one change Night takes.

### C6b. The TUI has a role palette

Tracked by #2126. Each row picked a 16-colour name at its call site (green for an action in one row and a state in the
next, 70 uses, no orange anywhere). `TuiRowPalette` (`src/TianWen.Cli/Tui/RowPen.cs`) states the roles now, as `GuiTheme`
does, and `TuiPaletteSourceTests` fails on a terminal colour named anywhere else under the TUI's folders.

- The accent is `GuiTheme.DarkPalette.Accent`. An action named in text is `Accent`; a button that starts something, and
  an action row under the cursor, is `ActionFill` (the accent under `GuiTheme.InkOn` of it). Capture and Done were white
  on green.
- A terminal with sixteen colours gets the nearest of them, which `VtStyle` picks: the dark yellow (SGR 33) under black.
  No pen carries a second value. A test rounds every pen both ways and fails where its two halves land on one colour.
- Green is `Good`, a state: connected, aligned, the active profile, a pinned target (cyan before, green in the GUI),
  progress. A connection in transit is `Warn`; it was the dark yellow that is the accent's 16-colour form now.
- The jog, Save and Solve buttons, which were blue, magenta and cyan for no stated reason, are the neutral `Button`.

Open: the selection bar stays white on blue and the headings cyan, and the TUI states black as its ground whatever the
terminal's own. Whether those follow the GUI's Dark palette is a look at a real terminal, not done here.

### C6c. The org site's accent is the logo's orange

Tracked by SharpAstro/sharpastro.github.io#4, in that repository.

## What C0 and C1 actually landed (2026-08-07)

Three things came out of building it that the design above did not predict.

**`Success` had to join the semantic set.** The home board draws a green online dot, and green is the
one channel Night cannot spend. So `UiPalette.Success` exists and, alone among the semantic roles,
defaults to `Accent` rather than being `required`. That default is the substance, not a placeholder:
a palette with the headroom states a green, and one without gets the accent, which is the correct
positive mark there.

**The optional roles resolve through nullable backing fields, and `with` had to be checked.** A record's
copy constructor copies *fields*, so an unstated `AccentAlt` stays unstated through a clone and keeps
tracking `Accent`. Had it copied resolved property values instead, the first `with` would have frozen
every default. Pinned by `CloningKeepsAnUnstatedRoleUnstated`.

**Two consumers were already frozen, and both would have failed silently.** `NotificationsTab` held its
colours in `private static readonly` fields initialised from `GuiTheme.Palette`, and
`HomeBoardStyle.Default` was a `static readonly` instance built the same way. A field initialiser
snapshots at type-init, so both would have gone on painting the old scheme through every theme switch,
with nothing to show for it but two screens that did not change. Both are computed properties now.
**This is the shape C2 has to hunt**, and it is worse than a bare literal: a literal is visible in a
grep for colour constants, whereas a field initialised *from the palette* looks correct.

`GuiTheme` resolves once in `Apply` and swaps a single `UiTheme` reference, so `Palette` is one
reference read and can never be observed torn between a state change and the desktop's light/dark
answer. `Apply` returns whether the palette actually moved, which is the signal a consumer needs to
rebuild anything it projects (a `TabBarColors`, a cached gradient) without doing it per frame.

## What C2 landed, and what it did not (2026-08-08)

Shipped as PRs #143 and #144 against DIR.Lib 7.11.1921.

**Be clear about the scope, because the phase name oversells it.** C2 was written as "sweep the 317
literals". The literal count today is **300**, so the sweep moved about 17. What actually shipped is
the part that was blocking everything else, and it is worth separating the two:

| | Then | Now |
|---|---|---|
| Frozen palette snapshots | 34 fields + 2 style `Default`s | 0 |
| `VkGuiRenderer` literals | 17 | 0 |
| Literals everywhere else | ~300 | ~300 |

**The frozen snapshots were the whole reason F12 appeared broken, and they are worse than a
literal.** `private static readonly RGBAColor32 X = GuiTheme.Palette.Y;` and
`public static Style Default { get; } = new(...)` both run once at type-init, so six tabs captured
the startup palette and painted it forever. A literal shows up in a grep for colour constants; a
field initialised *from the palette* reads as correct. C0/C1 had already found two of these and
predicted more, and there were 34. Fix is a computed property (`=>`); `RGBAColor32` is four bytes,
so there is nothing to weigh.

Grep for them **loosely** (`static readonly RGBAColor32.*Palette\.`). A pattern anchored on
`= GuiTheme.` misses a fully-qualified `= TianWen.UI.Abstractions.GuiTheme.Palette.X`, which is
exactly how one survived the first pass.

**Four defects, and every one was found by running the app or computing a number.** None was
visible in the source, and two of them had been introduced within the hour:

- The Home board's online dot went blue. `Success` was unstated in Light and Dark so it fell back
  to `Accent`, and in Dark `Info` *is* `Accent`, which collapsed "online" and "running" onto one
  colour. Both states now state a green.
- The `Connect All` button measured about 1.4:1 (dim label on the green fill).
- `PlaceholderText` measured 1.50 to 1.89:1 in all three states, from mapping it to
  `SeparatorStrong`.
- Night's `Info` sat at 2.46:1.

So the lesson is procedural rather than technical: **a role lookup makes a colour consistent, not
legible. Only the pairing is legible**, and nothing in the type system checks a pairing.

**Two rules now enforced by tests** in `GuiThemeTests`, which is what stops the above recurring:

- A **contrast matrix**: 16 text pairs x 3 states, floor 4.5 (Night 3.4, per the ceiling above).
  Worst pair per state today: Light 5.02, Dark 5.08, Night 3.43.
- **`GuiTheme.InkOn(fill)`** is the single ink-on-a-filled-chip rule, and it *measures both
  candidates* rather than branching on `RGBAColor32.Luminance`. That property is a gamma-encoded
  NTSC approximation, which is not the quantity a contrast ratio is defined on, and it guessed the
  crossover wrong. Any *fixed* ink is wrong too, because a semantic fill's lightness flips between
  states. Night has no white to answer with: there it is the palette's text or its black ground, and a
  fill half way between the two carries neither (2.5:1), so a fill of one's own is near the panel or near
  its full colour (`DangerButtonBg`, `LiveSessionActions.PhaseColor` and `ModeColor`).

Two things deliberately sit outside the matrix. The locked-tab icon is around 1.5:1, because WCAG
exempts inactive components and a locked tab should read as unavailable. And a selection fill is
*supposed* to be subtle against its panel: 1.27 Light, 1.28 Dark, 1.21 Night. Do not "fix" Night's
by lightening it, which drops BodyText-on-Selection from 4.11 to about 2.9. Both are pinned as
tests stating the intent, so a later reader finds the reasoning instead of the number.

## What C2c landed (2026-08-08)

300 literals to 98, and the 98 are the point: each is either a **categorical series** (schedule
target N, camera N, weather class, sky-map object class) where a role lookup would collapse
distinct things onto one colour, or the **two-trace exemption**. Every one carries a comment
saying which, so a future sweep does not "finish the job" by breaking them. (Each of the four has colours for
the night by now: "The atlas at night" and "The planner's curves at night".)

**A tint has to stay derived, or the sweep just relocates the problem.** Replacing
`#1a1a24` with a hand-picked "slightly lighter than the panel" is the same frozen literal in a new
place. So the sweep added the derivations first: `Mix(a, b, t)`, `AltRowBg`, five named button
fills (neutral / primary / go / caution / danger), and `SkyBand` + `SkyInk`. Every call site then
names an intent rather than a colour, and a theme switch reaches all of them.

**Two surfaces DEPICT the sky rather than framing it**, and they need the opposite treatment from a
panel: the altitude chart's plot area and the session timeline's twilight bar stay dark in every
state, exactly as image data is never recoloured. What the theme changes there is the *hue*, which
`SkyBand` takes from `Info`, so Night gets a warm sky instead of the one colour it cannot afford.

`SkyBand` is anchored on **black, not `ContentBg`**, and that is load-bearing. Anchoring on the page
inverts the twilight ordering in Light, where further from the ground means darker while on a dark
ground it means brighter, so civil twilight would have rendered darker than astronomical in exactly
one state. A test pins the ordering in all three.

**The frozen-snapshot bug had a second costume, and only running the app found it.** After the
sweep, F12 turned every surface red except the planner's altitude chart, which stayed blue.
`VkPlannerTab` renders that chart to a **cached GPU texture** keyed on the data it draws, and a
theme switch changes none of that data. So `GuiTheme` now exposes `PaletteGeneration`, bumped
whenever the resolved palette moves, and the cache key carries it. Note why `Apply`'s existing
boolean was not enough: it tells the caller who asked, and a cache is usually held by someone who
did not. **Anything caching a projection of the palette owes that generation in its key.**

Three tests added, all pinning things a role lookup cannot guarantee on its own: every derived
button fill can carry its `InkOn` label in all three states, the twilight ramp keeps its ordering,
and an alternate row is visible against the panel but quieter than a selection.

## Every word is measured where it stands (2026-12-23)

The matrix above asks whether the palette's pairs can be read. It cannot say which pair a tab draws, and the tabs drew others:
an ink made for the panel on a slot's fill, a role made for Light's white page on a chart that is dark in every state, a fixed
hue for a camera. `WireframeSweepTests.EveryWordIsReadOnWhatItStandsOn` draws every scenario of the sweep in each state, the window's
chrome, the notifications and the FITS viewer's chrome among them, and compares each word's ink with the pixels behind it just
before it was drawn, so a translucent panel or a band of a chart counts as the eye gets it. The floor is `GuiTheme.WordContrast`
(4.5:1, Night 3.4:1), and 3:1 in a control that takes no press.

What it found: the word on a state's or a mode's colour (from 1.0:1), the seconds left on an exposure's bar (1.8:1 once the fill
had passed under them), white words at night, the atlas' time steps in Light (1.06:1), camera temperatures, guide numbers and
target names in Light (from 1.9:1), the dim ink on the Equipment tab's slots, the slot and the device being assigned (2.2:1),
the names of the chart's twilight zones (1.5:1), a pinned target's name on its row (3.6:1 in Light, its hour 2.5:1 at night), and the
warning of a short window in the planner's details, a fixed gold that was 1.3:1 on Light's strip.

The rule it leaves: **a word on anything but the panel or the page names what it stands on.**

- The word has no colour of its own: `GuiTheme.InkOn(fill)`.
- Its colour says something (a camera, an axis, a target, a warning, a lesser weight): `GuiTheme.ReadableInk(fill, ink)`, the ink
  itself where it is read and else the nearest step toward `InkOn` that is.
- It has another role to fall back on: `GuiTheme.ReadableInk(fill, ink, otherwise)`. So the dimmed text of a chosen settings row
  stays dimmed by day (5.1:1 and 4.7:1) and is body text at night, where dimmed is 2.9:1.
- No word stands on a bar whose fill moves under it: no one ink is read on both halves. What it says stands beside the bar.
- A control on a ground that is dark in every state (the atlas' strip) takes `GuiTheme.DarkTheme` by day.
- It stands on a control that lights under the pointer: `GuiTheme.ReadableInkWhenLit(fill, ink)`, read on the resting fill and on
  the lit one. A mark whose hue is what it says (a channel's red, a Bayer tile): `GuiTheme.SeenOn(fill, lit, mark)`, 3:1 on both.

**The light under the pointer takes contrast away.** `GuiTheme.Hover` steps a fill 16 % toward the body text, so a colour measured on
the resting fill is not read on the lit one, just while someone is looking at it. `WhatStandsOnAControlIsReadWhenItIsLit` reads every
painted node's ink, words and marks, against its fill and its lit fill. It found the marks that pin and unpin a target (2.3 to
2.7:1), the date's arrows and "Tonight" in the window's bar (2.9 and 3.3:1), the night calendar's days at night (2.8:1), a section's
`[+]` (3.7:1), a home card's dimmed words at night (3.1:1) and the map panel's "Pin" (4.1:1). `Hover(fill)` now takes a shorter
step, down to half, where the whole one would lose the body text itself, as on the night's chosen card. One gap is the library's own
and named in the test: a segmented control's unchosen words are 4.3:1 on the pill that lights under them, in Dark.

**The viewer's chrome had colours of its own.** Its toolbar, sliders, file list and transport bar were fixed greys and blues with
white words, from before there was a theme: in Light the words of a button that is on went to 1.0:1 under the pointer, "LOG" stood
at 2.4:1 and the file names at 1.6:1, and at night they were white on blue. They are the palette's roles now. A button that is on
stands as everything chosen does (`GuiTheme.Chosen`), where it was blue; the swatches keep
their hues, moved until each is seen on its button. A panel over the picture is 95 % opaque where it was 85 %: with that much of a
black or a white picture showing through, its headings were 4.0:1 in Light and its dimmed words 3.5:1 in Dark.

`NoScreenSpendsBlueAtNight` reads the pixels of every screen the sweep draws, which `NightSpendsNoBlue` (the palette alone) could
not: a cooling chart on a ground of its own had kept its blue-black there, and was a black slab in Light. It began with a running
session's view, and has read all of them since 2026-12-25. Two things in them may have blue, by what is decided here: the three dials of
the white balance, and the two numbers written in the colours of the guide graph's traces.

## What is chosen at night, and what has the focus (2026-12-23)

A chosen segment, a toolbar button that is on and the slot being filled stood on a wash of the accent in every state. At night that
wash (`#913c00`) lies half way between the palette's two inks and carries neither: black is 2.9:1 on it and the body text 1.8:1, both
under Night's own floor of 3.4:1. No ink mends that, so the fill had to go. The owner chose among four drawings on 2026-12-23. The light
is the rod index of `tools/theme-mocks.py` times the area of a control of 100 by 28 units:

| What is chosen | Its words | Seen beside an unchosen cell | Light |
|---|---|---|---|
| The wash as it was, dark words | 2.9:1 | 2.4:1 | 74 |
| A quarter of the accent, the body text | 3.5:1 | 1.2:1 | 21 |
| The full accent, dark words (what a go button is) | 7.3:1 | 6.1:1 | 241 |
| **The header's dark fill, the accent round it and on it** | 6.8:1 | 6.1:1, its edge | 46 |

- **`GuiTheme.Chosen` is one value, a `ControlLook`: the fill, the fill under the pointer, the ink, and the edge.** The dark fill says
  nothing by itself, so a place that takes the fill alone shows no choice at all. A control is given the edge by
  `control.WithEdgeOf(look)`, the last call of its chain, a group of segments the whole look by `look.InGroup(...)`.
- The edge lies over the control and takes no room, so nothing moves when a choice does. It is two units wide, where a button that can
  be pressed has an edge of one: the accent and that edge's colour are only 2:1 apart. It goes round the corners the control has. A tree
  laid out in device pixels hands on its scale. A cell grid draws none, where a border costs a column either side, and the accent words
  say it.
- A place whose choice has a fill of its own by day keeps it: `GuiTheme.ChosenOr(byDay)`.
- **A button that shows a value and changes it is no choice** (a flat's source, a filter's offset, a device setting's - and +):
  `GuiTheme.ValueButtonOr(byDay)`, at night the standard button's fill, edge and words. Those of the Equipment tab stood on a wash of
  45 %, 2.3:1.
- A list's row, a card and a menu's row keep `Palette.Selection`, which the body text is read on (4.1:1).
- The sweep has no exception for the night any more. `WhatStandsOnAControlIsReadWhenItIsLit` also reports a control that stands and
  lights as what is chosen, or as a button that shows a value, and has no edge round it. Of 32 places put back to their old look one at a
  time it missed ten, since no frame of the sweep showed them: those states are drawn for it now (`Dressed`), each with the names of the
  buttons that have to have an edge there. They found words too faint in every theme as well, in the planetary panel: a depth, a filter or a
  planet that is not chosen, and a tick box that was off (3.1:1 at night and 2.5:1 under the pointer; 4.3:1 and 2.8:1 in Dark; 3.3:1 under the
  pointer in Light).
- **What is on or off is no choice either.** The planetary panel's High speed and the viewer's Reduce background were the last two tick boxes
  of the app: ticked, their whole row stood as something chosen, edge and accent words. They are DSN-1's switch now, as every other setting
  is, in every theme (the owner, 2026-12-23), so an edge at night says "this one of a few" or "this button is on" and nothing else.

**The focus has a shade of its own at night.** The ring round the control the keyboard is on, and the border and the caret of the field
being typed in, were the accent, which is what the edge of a choice is now. Night states `UiPalette.Focus` as an amber, `#ffb000`: 1.6
times the accent's contrast and 16 degrees of hue from it, 11:1 on the panel. It costs 2.7 times the accent's light for its area, which is a ring of two
units or a field's border and nowhere a fill. By day the focus stays the accent, where what is chosen is a fill.

**Blue that was left at night.** The pictures of these controls showed two more places that spent it:

- **A list's scroll bar.** DIR.Lib's own track and thumb are a fixed blue-grey (`#22222a`, `#444455`), which is near black on a light page
  too. A list had to state the palette's colours for itself, and five of them did not (the device list, the viewer's file list, the Tone
  popover, the notifications, the planner's targets), nor did any menu. All of them go through `GuiTheme.Themed(scroll)` or
  `GuiTheme.Themed(menu)` now, and `EveryScrollBarIsThemedTests` reads the source for one that does not.
- **The dials of the Tone and the Background popover and the wavelets.** Their hue sets a group of dials apart (violet, gold, blue, teal,
  green), and the words beside them name each. At night the played part is the accent, and the dim ink for a wavelet band that is off. The
  white balance's red, green and blue stay, as the guide graph's do: there the hue is what the dial is.

The sky atlas had only its info panel take part in this: "View in Planner" and "Pin" stand there as the standard buttons beside them do,
round corners too. The rest of it followed two days later ("The atlas at night").

## The atlas at night (2026-12-25)

The atlas kept its own colours at night, by the decision of 2026-08-08. That looked at the sky's background, which is near black once the
Sun is down. What stood on it was another matter: blue figures and a blue grid, pale names, white marks, grey panels, the grey glow of the
Milky Way and, with an object open, its photo. The owner asked for drafts to decide by, and four were drawn by the real tab, for one in the
morning in Melbourne in December: a wide view to the south-east, down to the ground, and a view of Orion with an object's panel open. Each
draft goes a step further than the one before. The light is the rod index of `tools/theme-mocks.py` over the whole picture:

| Draft | What it puts in the night's colours | Wide view | Orion, a panel open |
|---|---|---|---|
| Before | The object panel only | 100 % | 100 % |
| 1 | The strip and every panel | 83 % | 90 % |
| 2 | And the lines, the names and the marks | 49 % | 71 % |
| **3** | **And what glows: the Milky Way, the sky, the ground, an object's photo** | **29 %** | **26 %** |
| 4 | And the stars and the planets | 18 % | 17 % |

**The owner chose the third.** The stars are what a chart is looked at for, red Betelgeuse and blue Rigel among them, and they are points.
The photo alone was a fifth of the Orion view's light.

- **Every colour the atlas draws with is in one table, `SkyMapColors`, with a column for the day and one for Night.** The day's is what the
  atlas always had, in Light too, since a star chart is dark in every theme. The night's is made of the palette's roles. A colour is a
  `required` member, so a new one states both columns or does not compile; `SkyMapColorsTests` reads that the night's column has no blue
  and that every word is at least 3.4:1 on every sky of the night, and refuses a colour written in a file of the atlas.
- **A colour is asked for where it is drawn, never kept.** A marker keeps which KIND of object it is, so F12 reaches the ones that were
  gathered by day and gathers nothing again. The instance buffer of the markers has the column in its key.
- **What glows is its own light in one hue**, Night's accent (`SkyMapColors.Tint`). The shaders get it in the view's block (`SkyMapUbo`), and
  what is drawn on the CPU asks `OneHue`. They give it to the stars only where the block says so (`tintsStars`), which is the solar system's
  backdrop, where the stars are scenery.
  An object's photo is recoloured as it is loaded (`ObjectPicture.InHue`), so F12 loads it again out of the store's file.
- **The sky is black while the Sun is below -18 degrees**, and lighter by a step for each twilight, up to a tenth of the text's hue by day:
  as light as leaves the dimmest name at 3.4:1.
- **A name keeps its whole alpha at night where the view is wide.** Past 120 degrees the markers that are not pinned fade, down to 0.55, and
  by day their names with them. At night the dim ink would be 2.1:1 there, so only the markers fade (`SkyMapColors.NameAlpha`).
- **The mount's reticle, the line of a slew and the scheduled targets are in the table too** (amber, green, grey). By day they are the dark
  theme's roles, in Light too, whose own amber and grey are made for a white page (about 3.3:1 on this sky).
- **Night has room for five hues of object.** A planetary nebula shares the red with the other nebulae that shine. The second line of a name
  is the dim ink, whole: by day it is the first line's colour fainter, which at night would be 2.9:1.
- **The FITS viewer's grid, objects and hover over a photo are the atlas's**, so they follow it. The photo there is the user's own and is
  never recoloured, and a saved annotated picture has the day's marks whatever the theme is.
- By day, what was stated twice has one colour now: a pinned target's halo and a pinned star's cross in the desktop's atlas have the
  atlas's own orange (they had the theme's accent, in Light an orange made for a white page), and so has a pinned target's name in the
  browser. In Light the mount's reticle and its words, the slew line and its ETA and the scheduled targets take the dark theme's amber,
  green and grey, as above.
- **The mount's coordinate line is whole at night** (by day it is 80 % of the name above it). The grey of an idle mount would be 2.6:1 at
  80 %, so it asks `SkyMapColors.NameAlpha` as a name at a wide view does.

What the shaders draw is held by `SkyMapNightGpuTests`: the glow without blue, the stars byte for byte the day's, and no blue on the whole
tab from the first frame after F12.

## The planner's curves at night (2026-12-25)

The altitude chart draws each target in one of six colours, blue, purple, teal, gold, orange and dark teal, and kept them at night, since a
target has no role for the palette to look up. The owner asked to look first for colours that work, and to fall back on something else, a line
pattern say, only where there are none. There are. The search ran over the colours without blue that are 3:1 on each twilight zone of the
chart and cost about the light of the focus's amber at the most, for the six whose closest two are furthest apart (CIEDE2000):

| Six colours | Closest two | Light, a curve | On the chart |
|---|---|---|---|
| The day's | 16 | 0.296 | |
| From red to amber only | 15 | 0.094 | Three of the six run together |
| With two that lean to green, as far apart as can be | 21 | 0.116 | Three equally light |
| **The same hues, no two equally light** | **21** | **0.125** | |

- **`AltitudeChartRenderer.NightTargetColors` is the last of them**: amber, red, olive, orange, dim yellow, brown. Green is spent here because
  it is what buys the difference. How light a curve is differs from every other's by 3.6 steps of L* or more, since hue is what a
  dark-adapted eye loses first. The first three are 35 apart, and most nights have no more.
- **The selected curve is told by its width at night**, 4 units where the others have 2, in its own colour. By day it is a step brighter as
  well; at night that step is another target's colour.
- **A category that something else tells apart needs no set of its own**: `GuiTheme.InHueAtNight` gives its own light in the night's hue.
  The weather band's fills take it (#2856), where the glyph on each says which weather it is.
- **The Moon's phase is drawn at night, not an emoji** (`MoonPhaseDisc`, which the night calendar's cells are drawn with). A tinted glyph is as bright
  as its own brightest pixels, so a new Moon came out as bright as a full one. What is lit has the colour of the Moon's curve, and a line round the disc
  is what a new Moon is seen by. By day it is the emoji it was.
- `AltitudeChartNightTests` holds the measures, and reads the pixels of a chart with nine targets, every weather and the Moon for blue.

The cameras' traces on the Live Session tab were done before this: the accent and the dim ink, where the column says which camera it is. The
guide graph's two keep the day's, as decided below.

## The viewer at night (2026-12-25)

The picture is the user's own and keeps its colours ("The image is left alone", above). Round it and over it the FITS viewer, and the
camera's picture on the Live Session tab with it, still had the day's: a grey ground, the red, green and blue of the channels, and the marks
of a polar alignment. The light of the whole window at night, by the rod index as for the atlas:

| The window | What is left | Where the most of it was |
|---|---|---|
| No picture open | 17 % | The grey ground, 81 % |
| A bright photo in a small window (860 x 640) | 53 % | The histogram, half: where the three curves overlap they made a light grey |
| The same photo in a large one (1600 x 900) | 86 % | The photo itself, 81 % |
| A polar alignment (1600 x 900) | 7 % | The grid, which covered the picture (`polar-alignment.md`, "The grid at a pole") |

- **What lies round a picture is black** (`ViewerTheme.Ground`). A host states the day's colour, `CanvasBackground`, and whatever paints the
  ground asks `CanvasGround`: the pane, the cached layer, which is drawn again when it changes, and a host that clears its window to it, asked
  before every frame, since the theme can change under a window. The histogram's box is as black, so it has an edge at night, round the box
  and not on it: its first column is the picture's blacks.
- **A picture's channels are red, olive and brown** (`ViewerTheme.ChannelMarks` on the toolbar, `HistogramCurves`; #2858). They were searched
  for as the planner's curves were. The closest two are 27 steps of CIEDE2000 apart, for a fifth of the light of the day's three; in the
  night's one hue red and blue would be two steps apart. That brown is blue is said by the order they stand in. Each is seen on a button at
  rest and lit as it is: a mark that is not is moved toward the orange of the ink there (`GuiTheme.SeenOn`), which took a darker red and
  olive to two oranges. Where curves overlap the histogram draws the stronger of each primary, never the sum, or the overlap would be a
  yellow brighter than anything on the screen.
- **The white balance's dials stay red, green and blue**, as said above, and so do the guide graph's traces, the star profile's and the
  guider's marks on its frame.
- **The marks of a polar alignment are in `SkyMapColors`**, a day's and a night's column as for the atlas: the refracted pole and its rings
  olive, the axis red, the correction amber. `PolarAnnotationBuilder` states no colour of its own.
- **The baked marks need nothing** (#2857 asked): each is drawn in a role of the palette, and the sweep's frame with a mark of every kind and
  no emoji face has no blue.
- By day one word changed: "Quality:" in Light, whose green was 4.49:1 on the strip with black behind it (`ViewerTheme.ReadableOnPanel`).

`ViewerNightTests` holds what the colours were chosen for. `ViewerNightGpuTests` reads the viewer as the GPU draws it, with a histogram, a
grid, the stars found and a polar alignment, which the sweep's surface does not draw. It found that a tick on a button had a line of white
under it, by day too: `SharpAstro.SdlVulkan` guessed from each pixel whether a glyph has colours of its own (fixed in its 9.4).

## Decisions taken

- **A new shared core rather than one surface adopting another**, designed against all four states
  and all three surfaces at once, so Light and Night are not retrofits.
- **Chrome only. The image is never recoloured.**
- **The app gets a light theme**, because system detection without one is a no-op for half its
  users, and daytime planning and stacking are real work.
- **F12 toggles Night**, matching SharpCap. Toggling off restores the *state* it came from, not the
  resolved palette, so a rig sitting on System stays on System.
- **The guide graph's RA and Dec keep their hues in Night** (user, 2026-08-08). See the Night
  section for why this is the one place the encode-in-form rule is not worth applying.
- **The sky atlas is in the night's colours but for its stars and the planets' dots** (the owner, 2026-12-25, from four drafts: "The atlas
  at night"; replaces the decision of 2026-08-08 that it keeps its own entirely). That one judged by the background, a ramp keyed on the
  Sun's altitude, which is near black whenever F12 is used, and left out what stands on it. What it said about judging still holds:
  **before judging any Night surface, check whether its colour is a function of something other than the theme, and reproduce that
  state** (`TIANWEN_NOW` anchors the clock to a real night).
- **The tab emoji are recoloured in Night's hue, through the palette's colour glyph tint** (2026-12-19; replaces the 2026-08-08
  decision that they stay full-colour). That one was taken only because a colour glyph could not be recoloured then (the owner,
  2026-12-19); its alternatives, a monochrome fallback or shapes drawn by hand, traded a legible icon for a compliant one, and the
  tint keeps both. `GuiTheme.NightPalette.ColorGlyphTint` is `new GlyphTint(ContentBg, Accent)`: black up to the accent, both
  named by role, so a glyph keeps its shape and its light and dark and takes Night's one hue. Chosen by its rod index
  (`tools/theme-mocks.py`'s weights) over tianwen's emoji: 8.7 % of what the full-colour emoji cost then. SeparatorStrong to
  Accent (10.8 % then) is the fallback if the darkest outlines are lost at the mount. It is the same Accent tint the orrery backdrop and
  planet bodies are drawn in. Light and Dark state no tint, so their emoji keep their own colours.
  - **The wiring:** the palette states the tint, and the frame calls DIR.Lib's `Renderer.UsePalette` where it picks its palette
    (`VkGuiRenderer.Render` right after `BeginFrame`, before the tab content paints; `VkPlannerTab` on the renderer of its altitude
    chart). No app sets a renderer's tint itself (SharpAstro/.github#33, #35); `GlyphTintSourceTests` holds it. Files written
    to disk (`AnnotatedRasterExport`, `ReportChart`) keep the glyphs' own colours; the web host takes the tint with
    SharpAstro/WebGl.Renderer#28.
  - **An icon has to be read at night, not only be in its hue** (2026-12-26). The tests asked for the hue, which a glyph that is nearly
    black has too: of the emoji that the UI draws twelve had less than a quarter of their solid pixels in a colour with 3:1 on a selected
    row, the tabs of the sky map (1.4:1) and of the session setup among them, and a first repair of the emoji's edges made it worse with
    every test green. SharpAstro.Fonts 3.4 lifts each glyph until a quarter of those pixels is 0.7 of the way to the accent, 3.1:1 on a
    selected row and 3.9:1 on black. By that the house of the side bar lost its roof and the target its outer ring, so 3.5 draws all but
    the darkest 0.15 of a glyph 0.4 of the way or further (1.5:1 on a selected row), but for what is less bright than that beside its
    brightest part. The icons' light is 10.3 % of the full colours' for both. `EveryEmojiIsSeenAtNightTests` reads the emoji from the
    sources of the UI and asks for the bright quarter and for the outline on every ground they can rest on.
  - Tracked by #2848.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Colour Theme (`GuiTheme`, four states incl. Night) (from CLAUDE.md)

`GuiTheme` (`TianWen.UI.Abstractions/GuiTheme.cs`) owns the one palette; `UiThemeState` is **System /
Light / Dark / Night**, `GuiTheme.Apply(state, desktopIsDark)` swaps it in as one reference write and
`Palette` is one reference read. The source XML comments carry the rationale (scotopic numbers
included); design + phasing: this document.

- **Anything that CACHES a projection of the palette owes `GuiTheme.PaletteGeneration` in its cache
  key** (the planner chart's GPU texture kept the old palette after F12; `Apply`'s `bool` return
  cannot fix a cache the consumer never asked).
- **Judge Night at night**: anchor the clock with `TIANWEN_NOW` before concluding a Night colour is
  wrong.
- **The accent is the colour of an ACTION, green of a state that is good** (#2125): a button that starts something is
  `GuiTheme.GoButtonBg` (the accent, solid) under `GuiTheme.GoButtonInk`, never a `Success` fill nor a text role as its
  label; a choice that is on is `GuiTheme.Chosen`. tianwen never takes the desktop's accent: the orange is the brand's.
  **A TUI row asks `TuiRowPalette` for a role and never names an `SgrColor`** (#2126, `TuiPaletteSourceTests`).
