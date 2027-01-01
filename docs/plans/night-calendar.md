# Night calendar and a verdict per night (plan)

**Status: DONE 2026-09-19. P0 to P2 in #311, P3 and P4 on their own branches; what stays open is calibrating the
verdict's thresholds. Written 2026-09-19**, raised by the user while looking at the planner under a
Melbourne sky ("a calendar view would be great too, for places like this that see a clear sky once a full
moon"; "making the date in the top clickable, and showing a calendar which shows score/weather etc/moon and
can be clicked (and set the date)"; "maybe we also show a verdict of the day somewhere").

Companions: [seeing-forecast](seeing-forecast.md) (the seeing class a cell shows),
[moon-avoidance](moon-avoidance.md) (the moon model the planner already scores with).

## The idea

The planner answers "what should I shoot on THIS night". At a site that sees a clear night a few times a
month the first question is "WHICH night", and today the only way to ask it is to press the arrow beside the
date once per night and read each chart. A month view answers it at a glance: per night, the moon, the
forecast where there is one, and one verdict, and a click on a night plans it.

## What we have

- **The date is already a control.** The GUI status bar draws `[<] Tonight 19:24-04:46 [>]`
  (`VkGuiRenderer.RenderStatusBar`); the arrows call `PlannerActions.ShiftPlanningDate`, and the label itself
  is clickable only while a date is pinned, where it resets to tonight (`ResetPlanningDate`). Both hide while
  a session runs.
- **Per-night astronomy is cheap and needs no network.** `ObservationScheduler.CalculateNightWindow` (with its
  no-astro-dark fallback chain) and `PlannerActions.ComputeMoonData` (moon altitude profile, illumination,
  waxing, hemisphere-aware phase glyph) run for one night today; running them for 42 nights is a loop.
- **The popover primitive exists**: `Layout.Builder.Popover` + `PopoverState` (the viewer's tone and white
  balance panels), which brings dismissal, Escape and pointer ownership with it.
- **The forecast is fetched one night at a time.** Both drivers take a `(start, end)` range and cache per range
  (`Weather/<lat>_<lon>_<start>_<end>.json`), and the planner asks for the planning night only.
- **Horizons differ by provider.** Open-Meteo gives hourly data for 16 days in ONE request and is keyless.
  OpenWeatherMap One Call 3.0 gives 48 hours hourly and 8 days daily (our request excludes `daily`), and has
  no upper-air wind at all. The wind half of that is already bridged:
  `IWeatherDriver.GetHourlyForecastWithUpperAirAsync` fills an OpenWeatherMap night's missing upper-air winds
  from Open-Meteo (2026-09-19, see the seeing plan), but it adds no hour OpenWeatherMap lacks, so the range
  half is still P0's.

## Design

### A night, summarised (pure, `TianWen.Lib`)

Tracked by #877.

`NightSummary` per evening date: the dark window (and which twilight it fell back to), moon illumination and
phase, **moon-free dark hours** (dark hours with the moon below the horizon), and, inside the forecast
horizon, the cloud cover and precipitation over the dark window and the median `SeeingForecast` class.

`NightVerdict.For(summary)` is the one verdict function, used by the calendar cell AND the status bar so the
two can never disagree:

- **Inside the forecast horizon**: Go / Marginal / No-go from the **clear dark hours** (dark hours with cloud
  under a threshold), with the moon counting against them and seeing shading a Go. Starting thresholds are
  round numbers, not a fit, exactly as `SeeingForecast` started; calibrating them against nights we actually
  imaged is later work.
- **Beyond it**: no weather verdict at all, only the moon ("dark" / "moonlit"). A calendar that shows a
  confident green square 12 days out is lying; the cell says what is knowable.

### The calendar (GUI first)

- **The date label opens it** (a popover anchored under the status-bar date), whether or not a date is
  pinned. The reset-to-tonight it does today moves INTO the calendar as a "Tonight" button, so no behaviour
  is lost. Hidden while a session runs, like the arrows.
- **A month grid of NIGHTS, labelled by the evening date** (`CoordinateUtils.AstronomicalEveningDate`), with
  month paging. A cell carries the day number, the moon glyph, the verdict as its tint (grey beyond the
  horizon), and the clear dark hours when known. Hover shows the detail: dark window, moon illumination and
  rise/set, cloud, seeing class. A click sets `PlanningDate` to that night and closes the popover.
  In a window too short for the full grid the cells give way to their floor, the engine's measurement of a day
  number and the pin strip inside the padding and the ring: the verdict word leaves the cell for its tooltip (the
  owner's choice, 2026-12-07, #2665), and where even the floor leaves too little room the detail strip under the
  grid shows fewer lines. Nothing in it is a constant read off a painted calendar.
- **Built off the render thread** with the Task hand-off (`SkyMapTab`'s Milky Way load is the pattern), keyed
  on (site, month, forecast generation), and never blocking the popover from opening: cells fill in as the
  summaries land.

### The forecast behind it

- **One multi-day fetch, not one per night**: Open-Meteo's 16-day hourly range in one request, cached like
  today's per-night file.
- **An OpenWeatherMap profile also asks Open-Meteo** (keyless) and merges PER FIELD, the rule the seeing plan
  already states: the profile's own provider wins inside its horizon, Open-Meteo fills what it lacks. The
  upper-air wind is done (`GetHourlyForecastWithUpperAirAsync`); what remains is days 3 to 16, whole HOURS the
  provider does not cover. The tooltip names the source of each field, so a mixed forecast never passes for
  one provider's; the wind fill needs no marker yet because Open-Meteo is today the only source of an
  upper-air wind at all.

### The verdict in the status bar

The verdict of the planning night sits beside the date (a coloured word, the same `NightVerdict`), so "is
tonight worth it" is readable from every tab without opening anything.

### The pinned targets on each night (P3)

**The verdict stays about the SKY.** It compares nights with each other and must not move when a target is
pinned or unpinned; a Go that meant "clear" on one night and "clear and your targets are up" on the next would
mean nothing. The pins are a SECOND mark beside it, and a night with no pins shows no mark at all.

**What is computed, per night and per pinned POINTING.** The pins go through
`FramingPlanner.CollapseForSchedule` first, exactly as the scheduler takes them, so a mosaic or a co-framed pair
("M8 + M20") counts once. Each pointing is sampled on the scheduler's own 15-minute grid over the night's dark
window:
- **up**: above the profile's minimum altitude;
- **clear**: that and a clear forecast hour (the verdict's rule);
- **the Moon**: its closest approach while above the horizon, as the scheduler's Moon-avoidance grid measures
  it.

Then two numbers:
- **per pointing**: its first and last usable instant, hours up, hours clear, and the Moon's closest approach;
- **per night**: the UNION of the pointings' usable samples, never the sum. There is one mount, so the union is
  how much of the night the pins can keep it busy.

**A planet or a comet is placed per NIGHT**, by its catalogue index at the night's middle (VSOP87 for a planet,
`ICometRepository.TryGetPosition` for a comet), never from the pinned `Target`'s stored RA/Dec. That position
was resolved on a different night (the planner's pin-identity rule), and a planet sits in the object database at
NaN.

**Where it shows:**
- **in the cell**: a thin strip along the bottom, dusk to dawn left to right, filled where at least one pointing
  is usable. It is the accent colour where the hour is clear or past the forecast, and dimmed where the forecast
  says cloud.
- **in the detail strip**: one line per pointing, three at most and then "+N more": its window, its hours (and
  clear hours inside the forecast), the Moon's closest approach, or that it never rises above the minimum.

**Computed only while the calendar is open**, and kept apart from `NightSummary`:
- the key is the pin set, the framing groups and the minimum altitude;
- pinning or unpinning recomputes only the pins' half;
- a new forecast drops both halves, since the clear hours changed;
- the status bar never needs it.

## Phasing

| Phase | Scope | Hosts |
|---|---|---|
| P0 | Open-Meteo side-fetch for OpenWeatherMap profiles, merged per field: the upper-air wind DONE 2026-09-19; the 16-day range DONE 2026-09-19 | all (driver code is shared) |
| P1 | `NightSummary` + `NightVerdict` (pure, tested), the verdict beside the status-bar date. DONE 2026-09-19 | GUI |
| P2 | The calendar popover off the date label, click to plan a night. DONE 2026-09-19 | GUI |
| P3 | Per-night score for the PINNED targets (their usable hours that night), shown in the cell. DONE 2026-09-19: `NightPins`, the cell strip, a detail line per pointing | GUI |
| P4 | The web planner and the TUI. DONE 2026-09-19 | web, TUI |

## What shipped (2026-09-19, #311)

P0 to P2 as designed above, with these decisions and departures:

- **One forecast, not two.** The design had the calendar fetch its own multi-day forecast beside the
  planner's per-night one. That doubles the requests. In the build, the planner's band is a SLICE of the
  calendar's forecast (`NightCalendarActions.RefreshAsync`, called where the planner used to fetch its one
  night). Stepping the date through the next two weeks now asks nothing, where every step used to be a new
  request under a new cache file. The forecast is reused in memory for an hour, the drivers' own cache
  lifetime, so a recompute does not even read the cache file. The request is
  `ExtendedForecast.RangeFor`: from yesterday (UTC) to the last day Open-Meteo accepts, today (UTC) plus 15,
  measured the same day; one day more is a 400. Only a night BEFORE that range still makes its own
  single-night request, and a night after it makes none.
- **The provider split is per hour, at one instant.** `WeatherForecastMerge.Extend` keeps every hour the
  profile's provider covers (upper air filled, as before), and adds Open-Meteo's hours after its last one.
  A night on either side of the split has one provider's cloud, and a night across it has both.
  `ExtendedForecast.SourceFor` names which: the calendar's detail strip always, the band's tooltip only
  for a mixed band (`Forecast:` line).
- **The verdict** (`NightVerdict.For`) runs on useful dark time: clear time, which is cloud under 30
  percent and no precipitation, sampled every 10 minutes. A moonlit hour counts at the unlit fraction of the
  Moon, but never below a quarter, so a clear full-Moon night is Marginal, not No-go (narrowband still
  works). The grades:
  - **Go:** 3 useful hours, or 60 percent of the dark window, so a short high-latitude night can still
    be a Go. A Bad seeing class takes a Go to Marginal.
  - **Marginal:** 1 hour, or 25 percent.
  - **A weather verdict at all** needs a forecast for 75 percent of the dark window. Short of that, the
    night is Dark or Moonlit (60 percent moon-weighted dark), which is what the horizon's edge and every
    night past it get.

  All of these are round numbers, not a fit.
- **The Moon is drawn, not a glyph**:
  - How: a dark disc, its lit half clipped to one side, and a terminator ellipse |1 - 2k| of the diameter
    wide, which makes the lit area k exactly. It is lit on the left for a waxing Moon in the south, like
    `MeeusMoon.GetPhaseEmoji`.
  - Why not a glyph: a colour emoji cannot take the palette, so in Night mode it would be the brightest
    thing on screen.
  - Consequence: this is why the calendar is its own widget (`NightCalendarPopover`). The clip and ellipse
    helpers it uses belong to the widget base.
- **Hover detail is a strip, not a tooltip.** The GUI paints no node tooltip (only the sidebar draws its own),
  so the calendar's bottom strip details the night under the pointer, or the planned one: the dark window
  and its twilight, the Moon, clear hours, cloud, rain, seeing and the source.
- **The label always opens the calendar.** Its old reset-on-click is the calendar's Tonight button, and
  picking tonight un-pins the date rather than pinning today. Picking another night keeps the time of day the
  planner was looking at and clears a sky-map scrub.
- **Found on the first live run:** Open-Meteo's surface arrays were `List<double>`, and the far end of a 16-day
  request is null (`cloud_cover[403]`), so the first request lost all 408 hours to one null. Every hourly array
  is now nullable per element, and the band no longer draws a no-cloud-value hour as clear.
- **Cost** (until 2027-01-01, see [web-showcase.md](web-showcase.md), "What a returning visitor waits for"): about 20 ms a night in a Debug test run, so a month is under a second, off the render thread, and
  only nights not already summarised are computed.

## P4 as shipped: the TUI and the web

**One widget on three hosts.** Neither host got a copy of the calendar:
- the TUI paints `NightCalendarPopover` over its planner chart on the same Sixel canvas;
- the web paints it over whichever view is on the WebGL canvas.

A text-cell calendar in the terminal would have been a second answer to what a night looks like, and it could not
draw the Moon, the tints or the pins strip.

**Keys, because a terminal has no hover.** The popover's content-key hook (`PopoverState.ContentKeys`) gives the
calendar its own keys, and the GUI got them too:
- the arrows move a cursor a night or a week, taking the month along when it leaves the grid;
- PageUp and PageDown move it a month;
- Enter or Space plans the night under it, T plans tonight;
- Escape stays the popover's.

The cursor is ringed in the body text (the planned night keeps the accent ring). The detail strip follows the
pointer, else the cursor, else the planned night. Every trigger opens through `PrepareToOpen`, so a reopened
calendar starts on the planned night.

**The TUI:**
- the top bar carries the planned night and its verdict;
- PageUp and PageDown step the night as the GUI planner's keys do, T returns to tonight, and C opens the calendar;
- a click reaches the widget through a router over it, in canvas pixels.

The TUI already ran the shared `AppSignalHandler`, so its calendar data was being filled all along and simply never
shown.

**The web:**
- **No profile:** `RefreshAsync` and `EnsureMonth` gained overloads taking the site as a `Transform` and a weather
  URI, and the page hands them keyless Open-Meteo. It answers a browser origin with
  `access-control-allow-origin: *` (checked 2026-09-19), so there is no bake and no proxy, unlike JPL.
- **The weather band arrives too:** the planner chart on the web gains the band it never had.
- **Refresh off the critical path:** it runs after every compute, in the background, so the plan paints before the
  forecast lands.
- **The date control is DOM:** the toolbar has [<] date [>] and the verdict, coloured by the shared
  `NightCalendarActions.VerdictColour`. The label toggles the canvas calendar, and the calendar joins the router's
  widgets while open.
- **The bus is pumped again after the calendar paints:** it asks for its pins as it paints, and this host has no
  next frame coming to deliver the request.
- **Pinned by** `TianWen.UI.Web.E2E/NightCalendarTests` (label, verdict, keys, and a capture for a person to look
  at).

## What bites

- **A night is an EVENING date.** It spans midnight, so a cell keyed on the calendar date shows the wrong
  night's moon for half of it.
- **No weather verdict past the horizon.** Moon only.
- **High latitude has no astro dark in summer.** Use `CalculateNightWindow`'s fallback chain and say which
  twilight the window came from, never demand `-18 deg`.
- **Colours come from the palette**, and Night mode has no blue: the verdict tints are derived, never literals.
- **Nothing here touches the session.** The verdict is a forecast for a person deciding; the session never
  reads it.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Night Calendar (one forecast, one verdict) (from CLAUDE.md)

The GUI status-bar date opens a month of NIGHTS (`NightCalendarPopover`, `NightCalendarActions`; pure
`NightSummary` + `NightVerdict` in `TianWen.Lib.Sequencing`). Design, thresholds and what is still open:
this document. The rules:

- **Every Open-Meteo hourly array is nullable per element.** The far end of a 16-day range is null, and one null
  in a `List<double>` fails the whole response.
- **A night is its EVENING date** (`NightCalendarActions.PlanningEveningDate`: the pinned `PlanningDate.Date`,
  else `AstronomicalEveningDate`).
- **The Moon mark is DRAWN from the palette, never an emoji glyph**, which Night mode cannot tint.
- **The pinned targets are a SECOND half (`NightPins`), never part of the verdict.** They are computed only while
  the calendar is open, keyed on the pin set (`NightPinsKey`), and unioned across pointings (one mount), never
  summed. A planet or comet is placed per night by its catalogue index, never from the pin's stored RA/Dec.
