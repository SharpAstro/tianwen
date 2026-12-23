using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry.MeteorShowers;
using TianWen.Lib.Devices;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices.Weather;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The night calendar: a month of NIGHTS in a popover under the status-bar date. A cell carries the evening's day
/// number, the Moon's phase, and the night's <see cref="NightVerdict"/> as a word and a tint; a click plans that
/// night. A strip along the bottom details the night under the pointer, or the planned one
/// (docs/plans/night-calendar.md, P2).
/// </summary>
/// <remarks>
/// <para>
/// A widget of its own rather than chrome painted by the status bar, for the one reason it has to be: the Moon is
/// DRAWN (a disc, its lit half clipped to one side, and a terminator ellipse), and the clip and ellipse helpers
/// that does it with are the widget base's. A phase glyph from the emoji face was the alternative; since the
/// palette's colour glyph tint (#2848) a colour glyph follows the night hue too, so that is no longer the reason.
/// The drawn disc stays because it shows the exact phase, where the emoji has eight.
/// </para>
/// <para>
/// The host paints it LAST, over everything, every frame; closed, it begins its frame and paints nothing, which
/// is what retires last frame's regions. The detail strip resolves the hovered night from the cell rects the
/// previous frame arranged, since hover is decided before this frame's tree exists; the grid does not move
/// between frames, so the answer is the current one.
/// </para>
/// </remarks>
public sealed class NightCalendarPopover<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>(renderer)
{
    // Design units, scaled by DpiScale in the arrange.
    private const float CellW = 62f;
    private const float CellH = 44f;
    // The least a cell is squeezed to in a window too small for the full grid is the engine's measurement of what a
    // squeezed cell holds: its day number and pin strip inside their padding and the planned night's ring (_floorCellH).
    // The verdict word joins where the rows are tall enough for it too (_showWord); without it the cell's tooltip names
    // the verdict, so its tint never says it alone (#2665). The rest of the popover (header, weekday row, detail, credit,
    // padding, gaps) is the engine's measurement of the content less its six rows, taken each frame: a constant read off
    // a painted calendar fell short once DIR.Lib drew a row taller, and the forecast line ran past a short window. Where
    // even the rows at their floor leave too little room, the detail strip shows fewer lines (_detailLineCap).
    private const float MinCellW = 34f;
    private const float WindowMargin = 8f;

    // The cell size of this frame: the design size in a roomy window, less in one that cannot seat the full grid.
    private float _cellW = CellW;
    private float _cellH = CellH;
    // How many lines of the detail strip this frame shows: all of them, but in a window too short for the rows at their floor.
    private int _detailLineCap = int.MaxValue;
    // This frame's floor for a cell (design units) and whether its rows are tall enough for the verdict word as well.
    private float _floorCellH = CellH;
    private bool _showWord = true;
    private const float Gap = 2f;
    private const float FontSize = 13f;
    private const float SmallFontSize = 11f;
    private const float MoonSize = 12f;
    private const float PinStripH = 4f;
    private const int MaxPinLines = 3;
    private const string MoonKeyPrefix = "moon:";
    private const string PinsKeyPrefix = "pins:";
    private const string ShowerKeyPrefix = "shower:";
    private const float ShowerMarkSize = 9f;
    private const int MaxShowerLines = 3;
    private const string MajorPeakKind = "major";
    private const string MinorPeakKind = "minor";
    private const string NightActionPrefix = "Night:";

    private readonly List<(DateOnly Night, RectF32 Rect)> _cells = new List<(DateOnly, RectF32)>(NightCalendarActions.GridDays);
    private NightCalendarData _painted = NightCalendarData.Empty;
    private bool _southern;
    private bool _pinsCurrent;
    private (NightPinsKey Key, long Generation, DateOnly Month)? _pinsRequested;

    // What the calendar's keys act on, refreshed every paint: the popover asks its content for a key through one
    // delegate bound once (ContentKeys), so it reads these rather than capturing a frame's arguments.
    private PlannerState? _keyState;
    private ITimeProvider? _keyTimeProvider;
    private SignalBus? _keyBus;
    private SkyMapState? _keySkyMap;

    /// <summary>
    /// Paints the calendar under <paramref name="anchor"/> (the date label's painted rect) when it is open, over
    /// <paramref name="window"/>. Closed, it only begins the frame.
    /// </summary>
    public void Render(PlannerState state, RectF32 anchor, RectF32 window, ITimeProvider timeProvider,
        SignalBus? bus = null, SkyMapState? skyMap = null)
    {
        var hovered = HoveredNight();
        BeginFrame();

        var calendar = state.Calendar;
        if (!calendar.Popover.IsOpen || string.IsNullOrEmpty(FontPath))
        {
            _cells.Clear();
            return;
        }

        if (calendar.Month == default)
        {
            calendar.Month = NightCalendarActions.FirstOfMonth(NightCalendarActions.PlanningEveningDate(state, timeProvider));
        }

        _keyState = state;
        _keyTimeProvider = timeProvider;
        _keyBus = bus;
        _keySkyMap = skyMap;
        calendar.Popover.ContentKeys ??= HandleContentKey;

        _painted = calendar.Data;
        _southern = state.SiteLatitude < 0;

        // The pins half is computed only while the calendar is open, so this is where it is asked for: once per pin
        // set, forecast and month, off the render thread through the same signal paging posts.
        var pinsKey = NightCalendarActions.PinsKey(state);
        _pinsCurrent = _painted.PinsKey == pinsKey;
        if (!NightCalendarActions.HasPins(_painted, pinsKey, calendar.Month)
            && _pinsRequested != (pinsKey, _painted.Generation, calendar.Month))
        {
            _pinsRequested = (pinsKey, _painted.Generation, calendar.Month);
            bus?.Post(new NightCalendarMonthSignal(calendar.Month));
        }
        var planned = NightCalendarActions.PlanningEveningDate(state, timeProvider);
        var tonight = NightCalendarActions.TonightEveningDate(state, timeProvider);

        // The grid is its design size where the window seats it (below the anchor, inside the margin) and its cells give
        // way where it does not, so the calendar never runs past the window.
        var dpi = DpiScale;
        var roomW = (window.Width / dpi) - (2f * WindowMargin) - 16f - (6f * Gap);
        _cellW = Math.Clamp(roomW / 7f, MinCellW, CellW);
        // Every frame starts from the open values: a cap or a row height left by the frame before would size this one.
        _cellH = CellH;
        _detailLineCap = int.MaxValue;
        _showWord = true;
        var detailNight = hovered ?? calendar.Cursor ?? planned;
        // Everything but the six rows, as the engine measures the content at this width: the rows give way to what is left.
        // The strip is measured at the most lines any night of the grid gives, never at the hovered night's, so the rows
        // hold still as the pointer moves between nights; where the window seats the rows above their floor, no night's
        // detail runs past it, and below that the strip's last lines give way (_detailLineCap).
        var content = BuildContent(state, calendar.Month, planned, tonight,
            TallestDetailNight(state, calendar.Month, calendar.Cursor ?? planned), timeProvider, bus, skyMap);
        var besidesRows = (MeasureLayout(content, new Layout.Size<float>(window.Width, float.MaxValue)).Height / dpi) - (6f * CellH);
        var roomH = ((window.Y + window.Height - (anchor.Y + anchor.Height)) / dpi) - WindowMargin - besidesRows;
        _floorCellH = MathF.Min(CellContentHeight(word: false) / dpi, CellH);
        var fitted = Math.Clamp(roomH / 6f, _floorCellH, CellH);
        _cellH = fitted;
        _showWord = fitted >= CellContentHeight(word: true) / dpi;
        _detailLineCap = int.MaxValue;
        if (roomH / 6f < _floorCellH)
        {
            // The rows are at their floor, which holds a cell's day number and pin strip, and the window still cannot
            // seat the strip: the strip gives way instead, every night's to the same number of lines, so the calendar stays
            // inside the window and nothing moves under the pointer.
            var room = (window.Y + window.Height - (anchor.Y + anchor.Height)) - (WindowMargin * dpi);
            var tallest = TallestDetailNight(state, calendar.Month, calendar.Cursor ?? planned);
            for (var cap = DetailLines(state, tallest, _painted, _pinsCurrent).Count - 1; cap >= 1; cap--)
            {
                _detailLineCap = cap;
                var measured = BuildContent(state, calendar.Month, planned, tonight, tallest, timeProvider, bus, skyMap);
                if (MeasureLayout(measured, new Layout.Size<float>(window.Width, float.MaxValue)).Height <= room)
                {
                    break;
                }
            }
        }

        content = BuildContent(state, calendar.Month, planned, tonight, detailNight, timeProvider, bus, skyMap);
        var tree = Layout.Builder.Popover(anchor, content, calendar.Popover);
        var arranged = ArrangeLayout(tree, window);
        CollectCells(arranged);
        PaintLayout(arranged, drawFill: DrawFill);
    }

    /// <summary>
    /// The night whose detail strip has the most lines among the month's grid and <paramref name="resting"/> (the cursor
    /// or planned night, which the strip shows with no hover and which may lie in another month than the grid on screen);
    /// the first of equals, <paramref name="resting"/> first. The strip is measured at its tallest, so the rows do not
    /// follow the hover and neither the hovered nor the resting strip runs past the window.
    /// </summary>
    private DateOnly TallestDetailNight(PlannerState state, DateOnly month, DateOnly resting)
    {
        var best = resting;
        var most = DetailLines(state, resting, _painted, _pinsCurrent).Count;
        foreach (var night in NightCalendarActions.MonthGrid(month, NightCalendarActions.FirstDayOfWeek))
        {
            var count = DetailLines(state, night, _painted, _pinsCurrent).Count;
            if (count > most)
            {
                most = count;
                best = night;
            }
        }
        return best;
    }

    /// <summary>The calendar's keys, through the popover (<see cref="NightCalendarActions.HandleKey"/>).</summary>
    private bool HandleContentKey(InputKey key)
        => _keyState is { } state && _keyTimeProvider is { } timeProvider
            && NightCalendarActions.HandleKey(state, key, timeProvider, _keyBus, _keySkyMap);

    /// <summary>The night whose cell the pointer is over, from the cells the previous frame arranged.</summary>
    private DateOnly? HoveredNight()
    {
        if (Pointer is not { } p)
        {
            return null;
        }

        foreach (var (night, rect) in _cells)
        {
            if (rect.Contains(p.X, p.Y))
            {
                return night;
            }
        }
        return null;
    }

    private void CollectCells(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        _cells.Clear();
        foreach (var node in arranged)
        {
            if (node.Node.Hit is HitResult.ButtonHit { Action: var action }
                && action.StartsWith(NightActionPrefix, StringComparison.Ordinal)
                && DateOnly.TryParseExact(action.AsSpan(NightActionPrefix.Length), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var night))
            {
                var r = node.Bounds;
                _cells.Add((night, new RectF32(r.X, r.Y, r.Width, r.Height)));
            }
        }
    }

    private Layout.Node BuildContent(PlannerState state, DateOnly month, DateOnly planned, DateOnly tonight,
        DateOnly detailNight, ITimeProvider timeProvider, SignalBus? bus, SkyMapState? skyMap)
    {
        var palette = GuiTheme.Palette;
        var calendar = state.Calendar;
        var gridW = (7 * _cellW) + (6 * Gap);

        // Header: [<] Month Year [>] ........ [Tonight]
        var headerBg = palette.HeaderBg;
        var prev = FormRowLayout.StepMark("◀", FontSize, palette.BodyText)
            .WFixed(26f).HStar().Bg(headerBg).BgHover(GuiTheme.Hover(headerBg))
            .Clickable(new HitResult.ButtonHit("CalendarPrev"), _ => Page(calendar, -1, bus));
        var next = FormRowLayout.StepMark("▶", FontSize, palette.BodyText)
            .WFixed(26f).HStar().Bg(headerBg).BgHover(GuiTheme.Hover(headerBg))
            .Clickable(new HitResult.ButtonHit("CalendarNext"), _ => Page(calendar, +1, bus));
        var title = Layout.Builder.Text(month.ToString("MMMM yyyy", CultureInfo.CurrentCulture), FontSize,
                palette.BodyText, TextAlign.Center, TextAlign.Center, widthSample: "September 0000")
            .WAuto().HStar();
        var tonightButton = Layout.Builder.Button("Tonight", Layout.ButtonKind.Subtle,
            () => NightCalendarActions.PickNight(state, tonight, timeProvider, skyMap), GuiTheme.Theme,
            hit: new HitResult.ButtonHit("CalendarTonight")).WAuto();
        var header = Layout.Builder.HStack(prev, title, next, Layout.Builder.Spacer().WStar(), tonightButton)
            .RowH(MathF.Max(26f, GuiTheme.Metrics.ButtonHeight)).WithGap(Gap * 2f);

        // Weekday names, starting where the user's week starts.
        var firstDay = NightCalendarActions.FirstDayOfWeek;
        var names = CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames;
        var weekdays = new Layout.Node[7];
        for (var i = 0; i < 7; i++)
        {
            weekdays[i] = Layout.Builder.Text(names[((int)firstDay + i) % 7], SmallFontSize, palette.DimText,
                TextAlign.Center, TextAlign.Center).WFixed(_cellW).HStar();
        }
        var weekdayRow = Layout.Builder.HStack(weekdays).RowH(18f).WithGap(Gap);

        // Six weeks of nights.
        var grid = NightCalendarActions.MonthGrid(month, firstDay);
        var rows = new Layout.Node[6];
        for (var week = 0; week < 6; week++)
        {
            var cells = new Layout.Node[7];
            for (var day = 0; day < 7; day++)
            {
                var night = grid[(week * 7) + day];
                cells[day] = BuildCell(state, night, month, planned, tonight, timeProvider, skyMap);
            }
            rows[week] = Layout.Builder.HStack(cells).RowH(_cellH).WithGap(Gap);
        }

        var detail = BuildDetail(state, detailNight);

        // Open-Meteo's data is CC BY 4.0: a calendar showing any of it says whose it is, and one without it
        // (OpenWeatherMap alone, the Moon alone) says nothing.
        var body = _painted.Forecast?.Credit is { } credit
            ? new Layout.Node[]
            {
                header, weekdayRow, Layout.Builder.VStack(rows).WithGap(Gap).WAuto(), detail,
                Layout.Builder.Text(credit, SmallFontSize, palette.DimText, TextAlign.Far, TextAlign.Center).WStar(),
            }
            : new Layout.Node[] { header, weekdayRow, Layout.Builder.VStack(rows).WithGap(Gap).WAuto(), detail };

        return Layout.Builder.VStack(body)
            .WithGap(Gap * 2f)
            .WFixed(gridW + 16f)
            .Pad(8f)
            .Bg(palette.PanelBg);
    }

    private static void Page(NightCalendarState calendar, int months, SignalBus? bus)
    {
        NightCalendarActions.ShiftMonth(calendar, months);
        bus?.Post(new NightCalendarMonthSignal(calendar.Month));
    }

    private Layout.Node BuildCell(PlannerState state, DateOnly night, DateOnly month, DateOnly planned,
        DateOnly tonight, ITimeProvider timeProvider, SkyMapState? skyMap)
    {
        var palette = GuiTheme.Palette;
        var inMonth = night.Month == month.Month && night.Year == month.Year;
        var known = _painted.Nights.TryGetValue(night, out var summary);
        var verdict = known ? NightVerdict.For(summary) : (NightVerdict?)null;

        var fill = verdict is { } v ? CellTint(v) : GuiTheme.Mix(palette.PanelBg, palette.Separator, 0.35f);
        var dayColour = GuiTheme.ReadableInkWhenLit(fill, night == tonight ? palette.Accent : inMonth ? palette.BodyText : palette.DimText);

        // The mark joins the row only on a night with a shower, so every other cell keeps its old geometry.
        var topChildren = new List<Layout.Node>(4)
        {
            Layout.Builder.Text(night.Day.ToString(CultureInfo.CurrentCulture), FontSize, dayColour,
                TextAlign.Near, TextAlign.Center, widthSample: "00").WAuto().HStar(),
            Layout.Builder.Spacer().WStar(),
        };
        if (ShowerMark(night) is { } mark)
        {
            topChildren.Add(mark);
        }

        topChildren.Add(known
            ? Layout.Builder.Fill(MoonSize, MoonSize, MoonKeyPrefix + night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .WFixed(MoonSize).HFixed(MoonSize).CrossCenter()
            : Layout.Builder.Spacer().WFixed(MoonSize));
        var top = Layout.Builder.HStack([.. topChildren])
            .WithGap(3f)
            .WStar();

        var word = verdict is { } w
            ? Layout.Builder.Text(w.Label, SmallFontSize, GuiTheme.ReadableInkWhenLit(fill, w.IsForecast ? palette.BodyText : palette.DimText),
                TextAlign.Near, TextAlign.Center)
            : Layout.Builder.Text(string.Empty, SmallFontSize, palette.DimText);

        // The pinned pointings' strip, dusk to dawn: drawn by DrawFill, and a plain spacer with nothing pinned so
        // every cell keeps one height.
        var strip = _pinsCurrent && _painted.Pins.TryGetValue(night, out var pins) && !pins.Pointings.IsEmpty
            ? Layout.Builder.Fill(0f, PinStripH, PinsKeyPrefix + night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            : Layout.Builder.Spacer();

        var inner = (_showWord ? Layout.Builder.VStack(top, word.WStar(), strip.RowH(PinStripH)) : Layout.Builder.VStack(top, strip.RowH(PinStripH)))
            .Pad(4f, 2f)
            .WStar().HStar()
            .Bg(fill)
            .BgHover(GuiTheme.Hover(fill));

        // The planned night is ringed in the accent: a two-unit frame of it around the cell, so the tint inside
        // still says the verdict. The keyboard cursor, once an arrow has moved it, is ringed in the body text and
        // wins where the two meet, since it is the one being moved.
        var ring = night == state.Calendar.Cursor ? palette.BodyText
            : night == planned ? palette.Accent
            : (RGBAColor32?)null;
        var cell = Layout.Builder.VStack(inner)
            .Pad(ring is null ? 0f : 2f)
            .Bg(ring ?? fill)
            .WFixed(_cellW).HStar();
        if (CellTooltip(night, _painted, withVerdict: !_showWord) is { } tooltip)
        {
            cell = cell.WithTooltip(tooltip);
        }

        return cell
            .Clickable(new HitResult.ButtonHit(NightActionPrefix + night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                _ => NightCalendarActions.PickNight(state, night, timeProvider, skyMap));
    }

    /// <summary>
    /// The shower mark of a night: only the night of a PEAK is marked, a ring around a solid dot for a major one
    /// (<see cref="MeteorShowerNight.IsMajorPeak"/>) and a ring for a minor one. Shape carries the difference, never colour.
    /// Some shower is active on nearly every night from July to December, so an active night is named in the tooltip and
    /// the detail strip only, and reserves nothing here.
    /// </summary>
    private Layout.Node? ShowerMark(DateOnly night)
    {
        if (!_painted.Showers.TryGetValue(night, out var showers) || showers.IsDefaultOrEmpty
            || !showers.Any(s => s.IsPeakNight))
        {
            return null;
        }

        var kind = showers.Any(s => s.IsMajorPeak) ? MajorPeakKind : MinorPeakKind;
        return Layout.Builder.Fill(ShowerMarkSize, ShowerMarkSize,
                ShowerKeyPrefix + kind + ":" + night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .WFixed(ShowerMarkSize).HFixed(ShowerMarkSize).CrossCenter();
    }

    /// <summary>One shower of a night in words: its name, and on its peak night the rate expected at the site, else how far the peak is.</summary>
    internal static string ShowerLine(MeteorShowerNight night)
    {
        var name = night.Shower.Name;
        if (night.IsPeakNight)
        {
            return $"{name} peak tonight, {MeteorShowerText.Rate(night)}";
        }

        // No rate off the peak: the table knows a shower's maximum, not how fast it falls away from it.
        var days = Math.Abs(night.PeakOffset.TotalDays);
        var when = night.Peak is null ? ""
            : night.PeakOffset < TimeSpan.Zero ? $", peak in {days:0} d"
            : $", peak {days:0} d ago";
        return $"{name} active{when}";
    }

    /// <summary>The cell's tooltip for a night with showers, else null: every shower on its own line.</summary>
    internal static string? CellTooltip(DateOnly night, NightCalendarData data, bool withVerdict = false)
    {
        var lines = new List<string>(4);
        // A squeezed cell draws no verdict word: its tooltip says it, so the tint does not carry it alone.
        if (withVerdict && data.Nights.TryGetValue(night, out var summary))
        {
            lines.Add(NightVerdict.For(summary).Label);
        }

        if (data.Showers.TryGetValue(night, out var showers) && !showers.IsDefaultOrEmpty)
        {
            lines.AddRange(PeaksFirst(showers).Select(ShowerLine));
        }

        return lines.Count > 0 ? string.Join('\n', lines) : null;
    }

    /// <summary>
    /// How tall a cell's content is, in device pixels, as the engine measures it: the day number, the verdict word where
    /// <paramref name="word"/> holds, and the pin strip, inside the cell's padding and the planned night's ring.
    /// </summary>
    private float CellContentHeight(bool word)
    {
        var palette = GuiTheme.Palette;
        var day = Layout.Builder.Text("00", FontSize, palette.BodyText);
        var strip = Layout.Builder.Spacer().RowH(PinStripH);
        var content = word
            ? Layout.Builder.VStack(day, Layout.Builder.Text("Moonlit", SmallFontSize, palette.BodyText), strip)
            : Layout.Builder.VStack(day, strip);
        // The ring is a wrapper of its own around the padded content, as BuildCell draws it: a second Pad on one node would
        // replace the first, not nest around it.
        var ringed = Layout.Builder.VStack(content.Pad(4f, 2f)).Pad(2f);
        return MeasureLayout(ringed, new Layout.Size<float>(float.MaxValue, float.MaxValue)).Height;
    }

    /// <summary>This frame's floor for a cell (design units), whether the cells draw their verdict word, and how many lines the detail strip may show.</summary>
    internal (float FloorCellH, bool ShowsWords, int DetailLineCap) CellFit => (_floorCellH, _showWord, _detailLineCap);

    /// <summary>A night's showers with those at their peak first, the major ones ahead, the table's order kept otherwise.</summary>
    private static ImmutableArray<MeteorShowerNight> PeaksFirst(ImmutableArray<MeteorShowerNight> showers)
        => [.. showers.OrderBy(s => s.IsMajorPeak ? 0 : s.IsPeakNight ? 1 : 2)];

    /// <summary>The verdict's tint, from the palette: green, amber and red for a forecast, none for the Moon alone.</summary>
    /// <remarks>At night a shallower one, as deep as the night's text is read on, lit or not: the day's depth left the days that are a go 2.8:1.</remarks>
    private static RGBAColor32 CellTint(NightVerdict verdict)
    {
        var palette = GuiTheme.Palette;
        var depth = GuiTheme.State is UiThemeState.Night ? 0.55f : 1f;
        return verdict.Outlook switch
        {
            NightOutlook.Go => GuiTheme.Mix(palette.PanelBg, palette.Success, 0.35f * depth),
            NightOutlook.Marginal => GuiTheme.Mix(palette.PanelBg, palette.Warn, 0.3f * depth),
            NightOutlook.NoGo => GuiTheme.Mix(palette.PanelBg, palette.Error, 0.25f * depth),
            _ => GuiTheme.Mix(palette.PanelBg, palette.Separator, 0.35f),
        };
    }

    /// <summary>The strip under the grid: everything the cell cannot fit, for one night.</summary>
    private Layout.Node BuildDetail(PlannerState state, DateOnly night)
    {
        var palette = GuiTheme.Palette;
        var all = DetailLines(state, night, _painted, _pinsCurrent);
        var lines = all.Count > _detailLineCap ? all.GetRange(0, _detailLineCap) : all;
        var nodes = new Layout.Node[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            nodes[i] = Layout.Builder.Text(lines[i], i == 0 ? FontSize : SmallFontSize,
                i == 0 ? palette.BodyText : palette.DimText).WStar();
        }
        return Layout.Builder.VStack(nodes).WStar();
    }

    /// <summary>
    /// The detail for one night: the verdict, the dark window and the Moon, then the forecast or why there is
    /// none. Pure, so the wording is tested without a surface.
    /// </summary>
    internal static List<string> DetailLines(PlannerState state, DateOnly night, NightCalendarData data,
        bool pinsCurrent = false)
    {
        var lines = new List<string>(3);
        var date = night.ToString("ddd d MMM", CultureInfo.CurrentCulture);
        if (!data.Nights.TryGetValue(night, out var summary))
        {
            lines.Add(date);
            lines.Add("Working this night out...");
            return lines;
        }

        var verdict = NightVerdict.For(summary);
        lines.Add($"{date}: {verdict.Label}");

        var tz = state.SiteTimeZone;
        var twilight = summary.DarkBoundary switch
        {
            EventType.NauticalTwilight => " (nautical twilight only)",
            null => " (no twilight)",
            _ => "",
        };
        var phase = summary.MoonIllumination < 0.02 ? "new Moon"
            : $"Moon {summary.MoonIllumination:P0} {(summary.MoonWaxing ? "waxing" : "waning")}";
        lines.Add($"Dark {summary.DarkStart.ToOffset(tz):HH:mm} to {summary.DarkEnd.ToOffset(tz):HH:mm}{twilight}, "
            + $"{summary.Dark.TotalHours:0.0} h; {phase}, moon-free {summary.MoonFreeDark.TotalHours:0.0} h");

        if (summary.Forecast is { } f && verdict.IsForecast)
        {
            var seeing = f.Seeing is SeeingClass.Unknown ? "" : $", seeing {f.Seeing}";
            var source = data.Forecast is { } origin ? $" ({origin.SourceFor(summary.DarkStart, summary.DarkEnd)})" : "";
            lines.Add($"Clear {f.ClearDark.TotalHours:0.0} h, cloud {f.MeanCloudCover:0}%, rain {f.Precipitation:0.0} mm{seeing}{source}");
        }
        else if (data.Forecast is null)
        {
            lines.Add("No forecast: the Moon alone");
        }
        else if (summary.Forecast is not null)
        {
            lines.Add("The forecast covers too little of this night: the Moon alone");
        }
        else
        {
            lines.Add("Beyond the forecast: the Moon alone");
        }

        if (data.Showers.TryGetValue(night, out var showers) && !showers.IsDefaultOrEmpty)
        {
            // A peak first: it is what the cell's mark announces, and the cap below must never be what hides it.
            var ordered = PeaksFirst(showers);
            for (var i = 0; i < Math.Min(ordered.Length, MaxShowerLines); i++)
            {
                lines.Add(ShowerLine(ordered[i]));
            }

            if (showers.Length > MaxShowerLines)
            {
                lines.Add($"+{showers.Length - MaxShowerLines} more showers active");
            }
        }

        if (pinsCurrent && data.PinsKey is { } key && data.Pins.TryGetValue(night, out var pins))
        {
            AddPinLines(lines, pins, key.MinAltitude, tz);
        }

        return lines;
    }

    /// <summary>One line per pinned pointing, <see cref="MaxPinLines"/> at most and then how many more.</summary>
    private static void AddPinLines(List<string> lines, NightPins pins, byte minAltitude, TimeSpan tz)
    {
        var shown = Math.Min(pins.Pointings.Length, MaxPinLines);
        for (var i = 0; i < shown; i++)
        {
            var p = pins.Pointings[i];
            if (!p.Located)
            {
                lines.Add($"{p.Name}: no position for this night");
            }
            else if (p.From is not { } from || p.To is not { } to)
            {
                lines.Add($"{p.Name}: never above {minAltitude}° in the dark");
            }
            else
            {
                var clear = p.Forecast > TimeSpan.Zero ? $" ({p.Clear.TotalHours:0.0} h clear)" : "";
                var moon = double.IsNaN(p.MinMoonSeparationDeg) ? "" : $", Moon {p.MinMoonSeparationDeg:0}°";
                lines.Add($"{p.Name}  {from.ToOffset(tz):HH:mm} to {to.ToOffset(tz):HH:mm}, "
                    + $"{p.Up.TotalHours:0.0} h{clear}{moon}");
            }
        }

        if (pins.Pointings.Length > shown)
        {
            lines.Add($"+{pins.Pointings.Length - shown} more pinned");
        }
    }

    private void DrawFill(Layout.Content.Fill fill, RectF32 rect)
    {
        if (fill.Key is { } showerKey && showerKey.StartsWith(ShowerKeyPrefix, StringComparison.Ordinal))
        {
            DrawShowerMark(showerKey, rect);
            return;
        }

        if (fill.Key is { } pinsKey && pinsKey.StartsWith(PinsKeyPrefix, StringComparison.Ordinal))
        {
            DrawPinStrip(pinsKey, rect);
            return;
        }

        if (fill.Key is not { } key || !key.StartsWith(MoonKeyPrefix, StringComparison.Ordinal)
            || !DateOnly.TryParseExact(key.AsSpan(MoonKeyPrefix.Length), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var night)
            || !_painted.Nights.TryGetValue(night, out var summary))
        {
            return;
        }

        var palette = GuiTheme.Palette;
        DrawMoonPhase(rect, summary.MoonIllumination, litOnRight: _southern ? !summary.MoonWaxing : summary.MoonWaxing,
            lit: palette.BodyText, dark: GuiTheme.Mix(palette.PanelBg, palette.BodyText, 0.18f));
    }

    /// <summary>
    /// A ring (a minor peak) or a ring around a solid dot (a major peak), in the body text: the palette's most legible ink on the panel the
    /// cell tints are mixed into, so it holds 3:1 against the cell in every theme, Night included. The ring is STROKED, so
    /// whatever the cell shows behind it (its tint, the hover tint, the planned-night ring) shows through its middle.
    /// </summary>
    private void DrawShowerMark(string key, RectF32 rect)
    {
        var peak = key.AsSpan(ShowerKeyPrefix.Length).StartsWith(MajorPeakKind, StringComparison.Ordinal);
        var palette = GuiTheme.Palette;
        var d = MathF.Min(rect.Width, rect.Height);
        var cx = rect.X + (rect.Width / 2f);
        var cy = rect.Y + (rect.Height / 2f);
        var ring = MathF.Max(1.5f, d * 0.16f);
        DrawCircle(cx, cy, (d / 2f) - (ring / 2f), palette.BodyText, ring);
        if (peak)
        {
            var dot = d * 0.4f;
            FillEllipse(cx - (dot / 2f), cy - (dot / 2f), dot, dot, palette.BodyText);
        }
    }

    /// <summary>
    /// The pinned pointings' night, dusk to dawn: a faint track the width of the dark window, and over it every slice
    /// at least one pointing can use, in the accent where it is clear or past the forecast and dimmed where the
    /// forecast says cloud.
    /// </summary>
    private void DrawPinStrip(string key, RectF32 rect)
    {
        if (!DateOnly.TryParseExact(key.AsSpan(PinsKeyPrefix.Length), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var night)
            || !_painted.Pins.TryGetValue(night, out var pins)
            || pins.End <= pins.Start)
        {
            return;
        }

        var palette = GuiTheme.Palette;
        FillRect(rect.X, rect.Y, rect.Width, rect.Height, GuiTheme.Mix(palette.PanelBg, palette.BodyText, 0.15f));

        var span = (pins.End - pins.Start).TotalSeconds;
        var cloudy = GuiTheme.Mix(palette.PanelBg, palette.DimText, 0.6f);
        for (var i = 0; i < pins.Timeline.Length; i++)
        {
            if (pins.Timeline[i] is PinCoverage.None)
            {
                continue;
            }

            var x0 = rect.X + (float)(rect.Width * (NightPins.SampleStep * i).TotalSeconds / span);
            var w = (float)(rect.Width * pins.SliceAt(i).TotalSeconds / span);
            FillRect(x0, rect.Y, w, rect.Height, pins.Timeline[i] is PinCoverage.Cloudy ? cloudy : palette.Accent);
        }
    }

    /// <summary>
    /// The Moon as the sky shows it: a dark disc, its lit half clipped to one side, and a terminator ellipse
    /// |1 - 2k| of the diameter wide, which carves the crescent out of the lit half (k under a half) or carries the
    /// gibbous into the dark one (k over it). The lit area is k of the disc, exactly, for every k.
    /// </summary>
    /// <param name="litOnRight">Which limb is lit AS SEEN: the waxing limb is on the right in the north and on the
    /// left in the south, the rule <c>MeeusMoon.GetPhaseEmoji</c> states for the glyphs.</param>
    internal void DrawMoonPhase(RectF32 rect, double illumination, bool litOnRight, RGBAColor32 lit, RGBAColor32 dark)
    {
        var d = MathF.Min(rect.Width, rect.Height);
        if (d <= 0f)
        {
            return;
        }

        var x = rect.X + ((rect.Width - d) / 2f);
        var y = rect.Y + ((rect.Height - d) / 2f);
        var half = d / 2f;
        var cx = x + half;
        var k = (float)Math.Clamp(illumination, 0.0, 1.0);
        var litX = litOnRight ? cx : x;
        var darkX = litOnRight ? x : cx;
        var terminatorW = MathF.Abs(1f - (2f * k)) * d;

        FillEllipse(x, y, d, d, dark);

        PushClip(litX, y, half, d);
        FillEllipse(x, y, d, d, lit);
        if (k < 0.5f)
        {
            FillEllipse(cx - (terminatorW / 2f), y, terminatorW, d, dark);
        }
        PopClip();

        if (k > 0.5f)
        {
            PushClip(darkX, y, half, d);
            FillEllipse(cx - (terminatorW / 2f), y, terminatorW, d, lit);
            PopClip();
        }
    }
}
