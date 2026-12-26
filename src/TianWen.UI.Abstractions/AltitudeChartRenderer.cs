using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib;
using TianWen.Lib.Astrometry.Lunar;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Weather;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Stat;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Renders an altitude-over-time chart for a scheduled observation night
/// onto any <see cref="Renderer{TSurface}"/> (TUI Sixel, Vulkan GPU, etc.).
/// </summary>
public static class AltitudeChartRenderer
{
    // Categorical, not semantic: index N of the schedule, with no severity or state to express. A
    // role lookup would collapse them onto one another, so these stay local, a set for the day and
    // one for the night.
    // Kept in step with ObservationScheduleVisualizationTests.
    internal static ImmutableArray<RGBAColor32> DayTargetColors { get; } =
    [
        new RGBAColor32( 69, 123, 157, 255),  // Steel blue
        new RGBAColor32(200, 100, 200, 255),  // Magenta/purple
        new RGBAColor32( 42, 157, 143, 255),  // Teal
        new RGBAColor32(233, 196, 106, 255),  // Gold
        new RGBAColor32(244, 162,  97, 255),  // Orange
        new RGBAColor32( 38,  70,  83, 255),  // Dark teal
    ];

    /// <summary>
    /// The targets' colours at night: no blue, each at least 3:1 on every twilight zone of the chart, and told apart better than the day's are (the closest two
    /// are 21 steps of CIEDE2000 apart, the day's 16). That takes the two that lean to green: six between red and amber alone come no further than 15, and on the
    /// chart three of them run together. No two are equally light either, since hue is what a dark-adapted eye loses first. The first three are the furthest
    /// apart, most nights having no more. Searched for, not picked by eye; <c>AltitudeChartNightTests</c> holds the measures.
    /// </summary>
    internal static ImmutableArray<RGBAColor32> NightTargetColors { get; } =
    [
        new RGBAColor32(0xff, 0xb0, 0x00, 0xff),  // Amber
        new RGBAColor32(0xd8, 0x00, 0x00, 0xff),  // Red
        new RGBAColor32(0x68, 0x7c, 0x00, 0xff),  // Olive
        new RGBAColor32(0xff, 0x6c, 0x00, 0xff),  // Orange
        new RGBAColor32(0xb0, 0xb4, 0x00, 0xff),  // Dim yellow
        new RGBAColor32(0xa8, 0x74, 0x00, 0xff),  // Brown
    ];

    private static bool IsNight => GuiTheme.State is UiThemeState.Night;

    private static ImmutableArray<RGBAColor32> TargetColors => IsNight ? NightTargetColors : DayTargetColors;

    // This plot DEPICTS the sky rather than framing it, so it takes GuiTheme's sky ramp (dark in every
    // state, hue from the theme) rather than the panel roles. Shared with SessionTimelineRenderer's
    // twilight bar so the two cannot drift apart.
    private static RGBAColor32 Sky(float t) => GuiTheme.SkyBand(t);
    private static RGBAColor32 SkyInk => GuiTheme.SkyInk();
    private static RGBAColor32 SkyInkAlpha(byte a) => GuiTheme.SkyInk(a);

    // Background fill for the whole chart surface
    private static RGBAColor32 BackgroundColor    => Sky(0.09f);

    // A colour that says something (a target's, a limit's, how humid the hour is) as a WORD on the chart, which is dark in every state: Light's
    // roles are made for a white page and the blues and teals of the targets for a line, and neither is read here as it is.
    private static RGBAColor32 WordInk(RGBAColor32 color) => GuiTheme.ReadableInk(BackgroundColor, color);

    // A lesser word on the chart: its ink at a weight, and no lighter than it is read at.
    private static RGBAColor32 LesserInk(byte weight) => WordInk(GuiTheme.Mix(BackgroundColor, SkyInk, weight / 255f));

    // Twilight zone colours
    private static RGBAColor32 CivilZoneColor     => Sky(0.26f);
    private static RGBAColor32 NauticalZoneColor  => Sky(0.19f);
    private static RGBAColor32 AstroZoneColor     => Sky(0.13f);

    // Grid / axis / label colours
    private static RGBAColor32 GridColor          => SkyInkAlpha(48);
    private static RGBAColor32 AxisColor          => SkyInkAlpha(96);
    private static RGBAColor32 TextColor          => SkyInkAlpha(204);
    private static RGBAColor32 WhiteColor         => SkyInk;
    private static RGBAColor32 GrayColor          => LesserInk(180);
    private static RGBAColor32 ZoneLabelColor     => LesserInk(80);
    private static RGBAColor32 ZoneEdgeColor      => SkyInkAlpha(80);

    // Subtle solar-midnight marker (a touch brighter than the plain hourly grid)
    private static RGBAColor32 SolarMidnightColor => GuiTheme.Palette.Info.WithAlpha(110);

    // Min-altitude threshold line colour
    private static RGBAColor32 MinAltColor        => GuiTheme.Palette.Error.WithAlpha(200);
    private static RGBAColor32 MinAltLabelColor   => WordInk(GuiTheme.Palette.Error);
    private static RGBAColor32 MinAltShade        => GuiTheme.Palette.Error.WithAlpha(30);

    // Slider / handoff colours
    private static RGBAColor32 SliderColor        => SkyInkAlpha(180);
    private static RGBAColor32 SliderLabelColor   => SkyInkAlpha(220);
    private static RGBAColor32 ConflictColor      => GuiTheme.Palette.Warn;

    // Weather band colours. Categorical (clear / cloud / rain / snow / storm / fog), so they stay
    // local for the same reason the target colours do. At night each is its own light in the night's
    // one hue (GuiTheme.InHueAtNight), and the glyph on it says which weather it is.
    private static readonly RGBAColor32 WeatherClearBg      = new RGBAColor32( 20,  50,  40, 180);
    private static readonly RGBAColor32 WeatherPartlyBg     = new RGBAColor32( 60,  60,  30, 180);
    private static readonly RGBAColor32 WeatherOvercastBg   = new RGBAColor32( 50,  50,  55, 180);
    private static readonly RGBAColor32 WeatherRainBg       = new RGBAColor32( 40,  30,  60, 180);
    private static readonly RGBAColor32 WeatherSnowBg       = new RGBAColor32( 50,  55,  70, 180);
    private static readonly RGBAColor32 WeatherThunderBg    = new RGBAColor32( 55,  30,  50, 180);
    private static readonly RGBAColor32 WeatherFogBg        = new RGBAColor32( 55,  55,  60, 180);

    // Default font family: callers may prefer to pass one via fontPath parameter
    private const string DefaultFontFamily = "monospace";

    // --- Vertical band geometry above the plot ------------------------------------------------
    // The rows above the plot are anchored from OPPOSITE ends: the title hangs down from the top of
    // the chart area, while the twilight-zone labels are anchored UP from the plot. Nothing
    // reconciled the two, so they only cleared each other above roughly 2370 px of chart height,
    // i.e. they collided at every real size (the reported "Civ" / "Naut." drawn over the title).
    // VerticalLayout now reserves both bands explicitly, and DrawTwilightZones anchors its rows off
    // these same constants, so the reservation provably matches what is drawn.
    private const int TitleTopGap = 2;
    private const int TitleBottomGap = 2;
    private const int ZoneLabelRow0Offset = 24;  // top label row, measured up from plotY
    private const int ZoneLabelRow1Offset = 10;  // bottom label row, measured up from plotY
    private const int ZoneLabelTextH = 14;
    private const int TwilightLabelBandH = ZoneLabelRow0Offset + ZoneLabelTextH;

    // Under this the bands cannot all fit (the portrait planner layout renders the chart about
    // 117 px tall), and the plot is what has to survive. The top margin is shaved and the title is
    // then dropped rather than drawn over the labels, which is what keeps "no two rows share
    // space" true at every size instead of only at comfortable ones.
    private const int MinPlotH = 24;

    // -----------------------------------------------------------------------
    // Public entry point
    // -----------------------------------------------------------------------

    /// <summary>
    /// Renders the complete altitude chart to <paramref name="renderer"/>.
    /// Works with any <see cref="Renderer{TSurface}"/> implementation.
    /// </summary>
    /// <param name="renderer">Target renderer (RgbaImageRenderer for TUI, VkRenderer for GUI).</param>
    /// <param name="state">Planner state containing twilight times, schedule, and altitude profiles.</param>
    /// <param name="fontFamily">Font family name to pass to <see cref="Renderer{TSurface}.DrawText"/>.</param>
    /// <param name="highlightTargetIndex">
    ///     When set, that target's curve is drawn with a thicker/brighter line.
    /// </param>
    /// <summary>
    /// Renders the chart filling the entire renderer surface.
    /// </summary>
    public static void Render<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        string fontFamily = DefaultFontFamily,
        int? highlightTargetIndex = null,
        string? emojiFontPath = null,
        float dpiScale = 1f)
        => Render(renderer, state, fontFamily, 0, 0, (int)renderer.Width, (int)renderer.Height, highlightTargetIndex, emojiFontPath: emojiFontPath, dpiScale: dpiScale);

    /// <summary>
    /// Renders the chart within a specific area of the renderer surface.
    /// Use this when the chart is embedded in a tab layout with surrounding panels.
    /// </summary>
    /// <param name="withPlotWords">False for a chart a host keeps as a picture and lays the elapsed time's shade over: it calls <see cref="DrawPlotWords"/> after that.</param>
    public static void Render<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        string fontFamily,
        int areaX, int areaY, int areaW, int areaH,
        int? highlightTargetIndex = null,
        DateTimeOffset? currentTime = null,
        (float X, float Y)? mouseScreenPosition = null,
        string? emojiFontPath = null,
        float dpiScale = 1f,
        bool withPlotWords = true)
    {
        // Guard: no data loaded yet (AstroDark is default = 0001-01-01)
        if (state.AstroDark == default)
        {
            FillRect(renderer, areaX, areaY, areaW, areaH, BackgroundColor);
            return;
        }

        var w = areaW;
        var h = areaH;

        // --- Layout (proportional to area size, offset by areaX/areaY) ---
        var xMargin = Math.Max(Px(48, dpiScale), w / 14);
        var (yMarginTop, _, legendH, plotH, titleVisible) = VerticalLayout(state, h, dpiScale);

        var plotX = areaX + xMargin;
        var plotY = areaY + yMarginTop;
        var plotW = w - xMargin * 2;

        // --- Time range (the early return above guarantees a real window here) ---
        var (tStart, tEnd) = TimeAxis(state);
        var tRange = (tEnd - tStart).TotalHours;

        // --- Coordinate helpers ---
        int TimeToX(DateTimeOffset t) =>
            plotX + (int)Math.Round((t - tStart).TotalHours / tRange * plotW);

        int AltToY(double alt) =>
            (plotY + plotH) - (int)Math.Round(alt / 90.0 * plotH);

        // --- Background ---
        FillRect(renderer, areaX, areaY, w, h, BackgroundColor);

        // --- Twilight zones ---
        DrawTwilightZones(renderer, state, tStart, tEnd, TimeToX, plotX, plotY, plotW, plotH, fontFamily, dpiScale);

        // --- Grid ---
        DrawGrid(renderer, state, tStart, tEnd, TimeToX, AltToY, plotX, plotY, plotW, plotH, fontFamily, dpiScale);

        // --- Min altitude threshold (dashed red line + shaded area below) ---
        var minAltY = AltToY(state.MinHeightAboveHorizon);

        // Shade the area below minimum altitude
        var shadeH = (plotY + plotH) - minAltY;
        if (shadeH > 0)
        {
            FillRect(renderer, plotX, minAltY, plotW, shadeH, MinAltShade);
        }

        DrawDashedHLine(renderer, plotX, plotX + plotW, minAltY, MinAltColor, dashLen: 6, gapLen: 4);

        // Label on the RIGHT side (avoids overlap with grid's degree scale on the left)
        var minAltLabelRect = MakeRect(plotX + plotW + Px(4, dpiScale), minAltY - Px(8, dpiScale), Px(40, dpiScale), Px(16, dpiScale));
        renderer.DrawText(
            $"{state.MinHeightAboveHorizon}°",
            fontFamily, FontSize(h, 10, dpiScale), MinAltLabelColor,
            minAltLabelRect, TextAlign.Near, TextAlign.Center);

        // --- Pinned target viable windows + handoff sliders ---
        // highlightInList is the selected target's index WITHIN allTargets (-1 if none) --
        // distinct from highlightTargetIndex, which indexes the filtered list. The chart only
        // contains pinned + selected, so the two index spaces diverge for any selection past
        // the pinned section; DrawAltitudeCurves must use the allTargets-space index.
        var (allTargets, highlightInList) = BuildTargetList(state, highlightTargetIndex);
        var targetColorMap = BuildColorMap(allTargets);

        if (state.PinnedCount >= 1)
        {
            DrawPinnedTargetWindows(renderer, state, allTargets, targetColorMap,
                tStart, tEnd, TimeToX, AltToY, plotX, plotY, plotW, plotH);
        }

        // --- Altitude curves ---
        DrawAltitudeCurves(renderer, state, allTargets, TimeToX, AltToY, highlightInList);

        // --- Moon curve ---
        if (state.MoonAltitudeProfile is { Count: > 1 } moonProfile)
        {
            DrawMoonCurve(renderer, moonProfile, state, TimeToX, AltToY, h, emojiFontPath ?? fontFamily, dpiScale);
        }

        // --- Title (top band; the weather band and the twilight labels are reserved below it) ---
        // MakeRect takes areaX, NOT 0: this was the file's only MakeRect(0, ...) while every other
        // element offsets by areaX / plotX, so a centre-aligned title landed at areaW / 2 instead of
        // areaX + areaW / 2 and slid left out of the chart column, under the planner's target list.
        if (titleVisible)
        {
            var titleRect = MakeRect(areaX, areaY + TitleTopGap, w, TitleTextHeight(h, dpiScale));
            var latSign = state.SiteLatitude >= 0 ? "N" : "S";
            var lonSign = state.SiteLongitude >= 0 ? "E" : "W";
            renderer.DrawText(
                $"Observation Schedule; {Math.Abs(state.SiteLatitude):F1}°{latSign}, {Math.Abs(state.SiteLongitude):F1}°{lonSign}",
                fontFamily, FontSize(h, 16, dpiScale), WhiteColor,
                titleRect, TextAlign.Center, TextAlign.Near);
        }

        // --- Weather band (above the twilight zone labels) ---
        if (state.WeatherForecast is { Count: > 0 } forecast)
        {
            var bandH = WeatherBandHeight(h, dpiScale);
            var weatherBandY = areaY + TitleBandHeight(h, dpiScale);
            DrawWeatherBand(renderer, state, forecast, tStart, tEnd, TimeToX,
                plotX, weatherBandY, plotW, bandH, h, fontFamily, emojiFontPath ?? fontFamily, dpiScale);
        }

        // --- Current time shade (grey out elapsed time) ---
        if (currentTime is { } now && now >= tStart && now <= tEnd)
        {
            var nowX = TimeToX(now);
            if (nowX > plotX)
            {
                FillRect(renderer, plotX, plotY, nowX - plotX, plotH, new RGBAColor32(0, 0, 0, 100)); // elapsed-time scrim: darkens whatever sky is beneath
                DrawVLine(renderer, nowX, plotY, plotY + plotH, SkyInkAlpha(120));
            }
        }

        // --- The words in the plot, over the shade: an elapsed hour's are read like any other ---
        if (withPlotWords)
        {
            DrawPlotWords(renderer, state, fontFamily, highlightTargetIndex, areaX, areaY, areaW, areaH, dpiScale);
        }

        // --- Mouse follower (vertical line with time label near 90° mark) ---
        if (mouseScreenPosition is { } follower)
        {
            DrawFollower(renderer, state, fontFamily, follower, areaX, areaY, areaW, areaH, dpiScale);
        }

        // --- Legend (sorted by score, highest first) ---
        var legendTargets = allTargets
            .OrderByDescending(t => state.ScoredTargets.TryGetValue(t, out var s) ? s.CombinedScore : 0)
            .ToArray();
        DrawLegend(renderer, legendTargets, targetColorMap,
            new RectF32(plotX, areaY + h - legendH - 4, plotW, legendH), fontFamily, h, WeatherCredit(state), dpiScale);

        // --- Weather hover, last so its box lies over the plot and the legend ---
        if (mouseScreenPosition is { } mouse)
        {
            DrawWeatherTooltip(renderer, state, fontFamily, mouse, areaX, areaY, areaW, areaH, dpiScale);
        }
    }

    /// <summary>
    /// What the weather band must credit, or null: only a band that is drawn, and only when Open-Meteo's data is
    /// in it (<see cref="ExtendedForecast.Credit"/>), never for an OpenWeatherMap band with none of it.
    /// </summary>
    internal static string? WeatherCredit(PlannerState state)
        => state.WeatherForecast is { Count: > 0 } ? state.WeatherForecastOrigin?.Credit : null;

    // -----------------------------------------------------------------------
    // Twilight zones
    // -----------------------------------------------------------------------

    private static void DrawTwilightZones<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        DateTimeOffset tStart,
        DateTimeOffset tEnd,
        Func<DateTimeOffset, int> timeToX,
        int plotX,
        int plotY,
        int plotW,
        int plotH,
        string fontFamily,
        float dpiScale)
    {
        var xAstroDark     = timeToX(state.AstroDark);
        var xAstroTwilight = timeToX(state.AstroTwilight);
        var x0             = timeToX(tStart);
        var xEnd           = timeToX(tEnd);

        var zones = new List<(int X1, int X2, RGBAColor32? Color, string Label)>();

        // Evening zones
        if (state.CivilSet.HasValue)
        {
            var xCivSet = timeToX(state.CivilSet.Value);
            zones.Add((x0, xCivSet, CivilZoneColor, "Civil"));

            if (state.NauticalSet.HasValue)
            {
                var xNautSet = timeToX(state.NauticalSet.Value);
                zones.Add((xCivSet, xNautSet, NauticalZoneColor, "Naut."));
                zones.Add((xNautSet, xAstroDark, AstroZoneColor, "Astro"));
            }
            else
            {
                zones.Add((xCivSet, xAstroDark, NauticalZoneColor, "Naut."));
            }
        }

        // Night zone: transparent (background is already the night colour)
        zones.Add((xAstroDark, xAstroTwilight, null, "Night"));

        // Morning zones
        if (state.CivilRise.HasValue)
        {
            var xCivRise = timeToX(state.CivilRise.Value);

            if (state.NauticalRise.HasValue)
            {
                var xNautRise = timeToX(state.NauticalRise.Value);
                zones.Add((xAstroTwilight, xNautRise, AstroZoneColor, "Astro"));
                zones.Add((xNautRise, xCivRise, NauticalZoneColor, "Naut."));
            }
            else
            {
                zones.Add((xAstroTwilight, xCivRise, NauticalZoneColor, "Naut."));
            }

            zones.Add((xCivRise, xEnd, CivilZoneColor, "Civil"));
        }

        // Draw zone fills
        foreach (var (x1, x2, color, _) in zones)
        {
            if (color.HasValue)
            {
                FillRect(renderer, x1, plotY, x2 - x1, plotH, color.Value);
            }
        }

        // Draw zone boundary markers and labels above the plot (staggered two-row layout)
        var fs = FontSize((int)renderer.Height, 10, dpiScale);
        // Anchored UP from the plot, from the same constants the top margin reserves (see
        // TwilightLabelBandH) so the labels cannot climb into the title band.
        var labelRow0Y = plotY - Px(ZoneLabelRow0Offset, dpiScale); // top row (even zones)
        var labelRow1Y = plotY - Px(ZoneLabelRow1Offset, dpiScale); // bottom row (odd zones)
        var labelTextH = Px(ZoneLabelTextH, dpiScale);
        var labelGap = Px(3, dpiScale);

        // Where the last label drawn on each row ends. A narrow zone (Naut. and Astro are 30 and 60 minutes
        // wide, a few pixels on a phone) centres a label wider than itself on a neighbour's, so the words
        // piled up at the left edge; a label that would start inside its row's previous one is dropped.
        var rowRight = new[] { int.MinValue, int.MinValue };

        for (var zi = 0; zi < zones.Count; zi++)
        {
            var (x1, x2, _, label) = zones[zi];
            var bandW = x2 - x1;

            // Thin boundary lines (even for narrow zones)
            if (bandW > 3)
            {
                DrawVLine(renderer, x1, labelRow0Y + 4, plotY, ZoneEdgeColor);
                DrawVLine(renderer, x2, labelRow0Y + 4, plotY, ZoneEdgeColor);
            }

            if (bandW < 10) continue;

            // Stagger: even zones on top row, odd on bottom row
            var row = zi % 2;
            var labelY = row == 0 ? labelRow0Y : labelRow1Y;
            var cx = (x1 + x2) / 2;
            var inkW = InkWidth(renderer, label, fontFamily, fs);
            var left = cx - inkW / 2;
            if (left < rowRight[row] + labelGap)
            {
                continue;
            }

            rowRight[row] = left + inkW;
            var lRect = MakeRect(cx - Px(60, dpiScale), labelY - labelTextH, Px(120, dpiScale), labelTextH);
            renderer.DrawText(label, fontFamily, fs, ZoneLabelColor, lRect, TextAlign.Center, TextAlign.Far);
        }
    }

    // -----------------------------------------------------------------------
    // Grid
    // -----------------------------------------------------------------------

    private static void DrawGrid<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        DateTimeOffset tStart,
        DateTimeOffset tEnd,
        Func<DateTimeOffset, int> timeToX,
        Func<double, int> altToY,
        int plotX,
        int plotY,
        int plotW,
        int plotH,
        string fontFamily,
        float dpiScale)
    {
        var h = (int)renderer.Height;

        // Altitude grid lines every 10°, each with its degrees where the lines are a line of text apart: in a short chart every second or third is named.
        var degreeFontSize = FontSize(h, 10, dpiScale);
        var degreesEvery = NameEvery(plotH / 9f, degreeFontSize * 1.3f, DegreeSteps);
        for (var alt = 0; alt <= 90; alt += 10)
        {
            var y = altToY(alt);
            DrawHLine(renderer, plotX, plotX + plotW, y, GridColor);
            if (alt / 10 % degreesEvery != 0)
            {
                continue;
            }

            var labelRect = MakeRect(plotX - Px(44, dpiScale), y - Px(8, dpiScale), Px(40, dpiScale), Px(16, dpiScale));
            renderer.DrawText($"{alt}°", fontFamily, degreeFontSize, TextColor,
                labelRect, TextAlign.Far, TextAlign.Center);
        }

        // Time grid lines every hour
        var firstHour = new DateTimeOffset(
            tStart.Year, tStart.Month, tStart.Day,
            tStart.Hour + 1, 0, 0, tStart.Offset);

        // Every hour has its grid line; a label only where there is room for one. On a narrow chart an hour is
        // narrower than "00:00" and the labels ran into each other (found by WireframeSweepTests), so every second,
        // third, fourth or sixth hour is named instead, counted from local midnight so the named hours are round.
        var hourFontSize = FontSize(h, 10, dpiScale);
        var hourPitch = timeToX(firstHour.AddHours(1)) - timeToX(firstHour);
        var hourLabelW = fontFamily.Length > 0 ? InkWidth(renderer, "00:00", fontFamily, hourFontSize) + Px(6, dpiScale) : 0;
        var labelEvery = NameEvery(hourPitch, hourLabelW, HourSteps);

        for (var t = firstHour; t < tEnd; t = t.AddHours(1))
        {
            var x = timeToX(t);
            DrawVLine(renderer, x, plotY, plotY + plotH, GridColor);

            // Axis is "Local Time": label hour ticks in the site timezone, never the
            // machine TZ (a bare ToString would render the stored UTC offset).
            var local = t.ToOffset(state.SiteTimeZone);
            if (local.Hour % labelEvery != 0)
            {
                continue;
            }
            var labelRect = MakeRect(x - Px(24, dpiScale), plotY + plotH + 2, Px(48, dpiScale), Px(16, dpiScale));
            renderer.DrawText(local.ToString("HH:mm"), fontFamily, hourFontSize, TextColor,
                labelRect, TextAlign.Center, TextAlign.Near);
        }

        // Subtle "middle of the night" marker: solar midnight (the Sun's lower culmination,
        // when it is darkest) -- NOT clock midnight. It is the midpoint between end-of-evening
        // and start-of-morning astronomical twilight; those two solar events are symmetric
        // about the Sun's lowest point, so their midpoint is solar midnight with the equation
        // of time, longitude-within-timezone, and DST already baked in (the twilight times come
        // from the real solar ephemeris).
        var solarMidnight = state.AstroDark + (state.AstroTwilight - state.AstroDark) / 2;
        if (solarMidnight > tStart && solarMidnight < tEnd)
        {
            DrawDashedVLine(renderer, timeToX(solarMidnight), plotY, plotY + plotH,
                SolarMidnightColor, dashLen: 3, gapLen: 5);
        }

        // Axes
        DrawVLine(renderer, plotX, plotY, plotY + plotH, AxisColor);
        DrawHLine(renderer, plotX, plotX + plotW, plotY + plotH, AxisColor);

        // Axis label
        var axisLabelRect = MakeRect(plotX, plotY + plotH + Px(20, dpiScale), plotW, Px(18, dpiScale));
        renderer.DrawText("Local Time", fontFamily, FontSize(h, 12, dpiScale), TextColor,
            axisLabelRect, TextAlign.Center, TextAlign.Near);
    }

    private static ReadOnlySpan<int> HourSteps => [1, 2, 3, 4, 6, 12];

    private static ReadOnlySpan<int> DegreeSteps => [1, 2, 3, 9];

    /// <summary>
    /// Every how many steps of a scale one is named, of the round numbers <paramref name="of"/>: the first at which names that take
    /// <paramref name="room"/> keep clear of each other where the steps are <paramref name="pitch"/> apart.
    /// </summary>
    private static int NameEvery(float pitch, float room, ReadOnlySpan<int> of)
    {
        foreach (var every in of)
        {
            if (pitch * every >= room)
            {
                return every;
            }
        }

        return of[^1];
    }

    // -----------------------------------------------------------------------
    // Pinned target windows + handoff sliders
    // -----------------------------------------------------------------------

    private static void DrawPinnedTargetWindows<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        Target[] allTargets,
        Dictionary<Target, int> colorMap,
        DateTimeOffset tStart,
        DateTimeOffset tEnd,
        Func<DateTimeOffset, int> timeToX,
        Func<double, int> altToY,
        int plotX, int plotY, int plotW, int plotH)
    {
        var pinnedCount = state.PinnedCount;
        var minAlt = (double)state.MinHeightAboveHorizon;
        var minAltY = altToY(minAlt);

        // Accumulate every target's per-column fill rectangles and emit them in ONE FillRectangles call
        // (batched into one GPU draw per same-color run) instead of a FillRectangle per pixel column --
        // the web planner chart re-renders every frame, and each pinned window was hundreds of draws.
        // List/draw order is preserved (target 0 first), so the alpha=45 overlap blending is unchanged.
        var columnRects = new List<(RectInt Rect, RGBAColor32 Color)>();

        for (var i = 0; i < pinnedCount && i < allTargets.Length; i++)
        {
            var target = allTargets[i];
            if (!state.AltitudeProfiles.TryGetValue(target, out var profile) || profile.Count < 2)
            {
                continue;
            }

            // Determine this target's time window from sliders. Both bounds are guarded against
            // HandoffSliders being shorter than pinnedCount - 1: PinnedCount is recomputed on EVERY
            // render (GetFilteredTargets), but HandoffSliders only in RecomputeHandoffSliders, so a
            // proposal that becomes resolvable between the two (e.g. CommitSuggestion adds a scored
            // entry that resolves a previously-unmatched restored pin) transiently grows PinnedCount
            // past the slider count. windowEnd already guarded this; windowStart must too, or the
            // ImmutableArray index throws (the sky-map "View in Planner" crash). The array self-heals
            // on the next proposal mutation; until then a desynced pin renders over the full night.
            var windowStart = i == 0 || i - 1 >= state.HandoffSliders.Length
                ? state.AstroDark
                : state.HandoffSliders[i - 1];
            var windowEnd = i >= pinnedCount - 1 || i >= state.HandoffSliders.Length
                ? state.AstroTwilight
                : state.HandoffSliders[i];

            var xStart = timeToX(windowStart);
            var xEnd = timeToX(windowEnd);
            var colorIdx = colorMap.GetValueOrDefault(target, 0) % TargetColors.Length;
            var baseColor = state.PinnedTargetConflicts.Length > i && state.PinnedTargetConflicts[i]
                ? ConflictColor
                : TargetColors[colorIdx];
            var fillColor = baseColor with { Alpha = 45 };

            // Column-by-column fill between curve and min-altitude line
            for (var px = Math.Max(xStart, plotX); px < Math.Min(xEnd, plotX + plotW); px++)
            {
                // Interpolate altitude at this pixel's time: the axis', which starts before the profile and ends after it. (Taken over the
                // profile's own hours, the window stood up to a quarter of an hour beside its curve.)
                var alt = InterpolateAltitude(profile, XToTime(px, tStart, tEnd, plotX, plotW));

                if (alt > minAlt)
                {
                    var curveY = altToY(alt);
                    var fillH = minAltY - curveY;
                    if (fillH > 0)
                    {
                        columnRects.Add((MakeRect(px, curveY, 1, fillH), fillColor));
                    }
                }
            }
        }

        if (columnRects.Count > 0)
        {
            renderer.FillRectangles(CollectionsMarshal.AsSpan(columnRects));
        }

        // Draw handoff slider lines
        for (var i = 0; i < state.HandoffSliders.Length; i++)
        {
            var sliderX = timeToX(state.HandoffSliders[i]);
            if (sliderX >= plotX && sliderX <= plotX + plotW)
            {
                // Vertical line
                var isHighlighted = state.DraggingSliderIndex == i || state.SelectedSliderIndex == i;
                var lineColor = isHighlighted
                    ? WhiteColor
                    : SliderColor;

                DrawVLine(renderer, sliderX, plotY, plotY + plotH, lineColor);

                // Handle diamonds at top and bottom (its hour is one of the plot's words)
                FillRect(renderer, sliderX - 2, plotY - 2, 5, 5, lineColor);
                FillRect(renderer, sliderX - 2, plotY + plotH - 3, 5, 5, lineColor);
            }
        }
    }

    private static double InterpolateAltitude(List<(DateTimeOffset Time, double Alt)> profile, DateTimeOffset t)
    {
        if (t <= profile[0].Time) return profile[0].Alt;
        if (t >= profile[^1].Time) return profile[^1].Alt;

        for (var k = 0; k < profile.Count - 1; k++)
        {
            if (t >= profile[k].Time && t <= profile[k + 1].Time)
            {
                var span = (profile[k + 1].Time - profile[k].Time).TotalSeconds;
                if (span <= 0) return profile[k].Alt;
                var frac = (t - profile[k].Time).TotalSeconds / span;
                return profile[k].Alt + (profile[k + 1].Alt - profile[k].Alt) * frac;
            }
        }

        return 0;
    }

    /// <summary>
    /// The chart's time axis: civil dusk to civil dawn where those are known, else the astro-dark
    /// window widened by an hour either side, plus a 15-minute margin at each end.
    /// <para>
    /// <b>Returns a ZERO-LENGTH range when the night window has not been computed yet</b>, which is the
    /// whole reason this exists as one function. <see cref="PlannerState.AstroDark"/> and
    /// <see cref="PlannerState.AstroTwilight"/> are non-nullable and so default to
    /// <see cref="DateTimeOffset.MinValue"/>; subtracting an hour from that UNDERFLOWS and throws
    /// <see cref="ArgumentOutOfRangeException"/> from the <c>DateTime</c> operator. That is not
    /// hypothetical -- it crashed the web planner on a pointer move during startup, because the pointer
    /// can reach the chart before the first sweep has resolved a window.
    /// </para>
    /// <para>
    /// The guard had been written SEVEN times at call sites (<see cref="Render"/>, the weather band,
    /// both GUI hosts, the TUI planner, the session timeline) and the expression itself three times,
    /// while the two public layout helpers that actually perform the arithmetic carried neither. So
    /// every new caller had to know; the interaction helpers driving slider hit-testing and dragging
    /// did not, and those are exactly the ones a pointer reaches first. It belongs HERE, where the
    /// hazard is, not in the callers.
    /// </para>
    /// <para>
    /// A zero-length range is chosen over a fabricated fallback window because downstream code already
    /// copes with it and a made-up axis would silently draw a plausible, wrong chart:
    /// <see cref="PlannerSliderInteraction.GetHitBands"/> reports no bands when the range is not
    /// positive, and <see cref="XToTime"/> clamps its fraction, so it returns the range start.
    /// </para>
    /// </summary>
    private static (DateTimeOffset TStart, DateTimeOffset TEnd) TimeAxis(PlannerState state)
    {
        if (state.AstroDark == default)
        {
            return (default, default);
        }

        var tStart = (state.CivilSet ?? state.AstroDark - TimeSpan.FromHours(1)) - TimeSpan.FromMinutes(15);
        var tEnd = (state.CivilRise ?? state.AstroTwilight + TimeSpan.FromHours(1)) + TimeSpan.FromMinutes(15);
        return (tStart, tEnd);
    }

    /// <summary>
    /// Returns the chart's time-to-pixel layout parameters for external hit testing (slider drag).
    /// The time range is zero-length until a night window exists -- see <see cref="TimeAxis"/>.
    /// </summary>
    public static (DateTimeOffset TStart, DateTimeOffset TEnd, float PlotX, float PlotW) GetChartTimeLayout(
        PlannerState state, int areaX, int areaW, float dpiScale = 1f)
    {
        var xMargin = Math.Max(Px(48, dpiScale), areaW / 14);
        var plotX = areaX + xMargin;
        var plotW = areaW - xMargin * 2;
        var (tStart, tEnd) = TimeAxis(state);
        return (tStart, tEnd, plotX, plotW);
    }

    /// <summary>
    /// Returns the full plot area layout for drawing overlays (time shade, mouse follower)
    /// on top of a cached chart texture.
    /// </summary>
    public static (DateTimeOffset TStart, DateTimeOffset TEnd, int PlotX, int PlotY, int PlotW, int PlotH)
        GetChartPlotLayout(PlannerState state, int areaX, int areaY, int areaW, int areaH, float dpiScale = 1f)
    {
        var xMargin = Math.Max(Px(48, dpiScale), areaW / 14);
        var (yMarginTop, _, _, plotH, _) = VerticalLayout(state, areaH, dpiScale);

        var plotX = areaX + xMargin;
        var plotY = areaY + yMarginTop;
        var plotW = areaW - xMargin * 2;

        var (tStart, tEnd) = TimeAxis(state);
        return (tStart, tEnd, plotX, plotY, plotW, plotH);
    }

    /// <summary>
    /// Everything <see cref="DrawFollower"/> paints with the pointer at <paramref name="mouse"/>, or null where it paints
    /// nothing (the pointer is off the plot). The ONE statement of the follower's extent: the painter clips to it, so
    /// nothing it draws can lie outside, and a host that repaints only what a pointer move changed (the GUI, #2130)
    /// repaints this for where the pointer was and where it is.
    /// </summary>
    public static RectInt? FollowerRect(
        PlannerState state, (float X, float Y) mouse, int areaX, int areaY, int areaW, int areaH, float dpiScale = 1f)
    {
        if (state.AstroDark == default)
        {
            return null;
        }

        var (_, _, plotX, plotY, plotW, plotH) = GetChartPlotLayout(state, areaX, areaY, areaW, areaH, dpiScale);
        var (mx, my) = mouse;
        if (mx < plotX || mx > plotX + plotW || my < plotY || my > plotY + plotH)
        {
            return null;
        }

        // Room for the time label each side of the line: five characters at the label's own size.
        var half = Math.Max(Px(FollowerLabelHalfDesign, dpiScale), (int)MathF.Ceiling(FontSize(areaH, FollowerLabelFont, dpiScale) * 2f));
        var left = Math.Max(areaX, (int)mx - half);
        var right = Math.Min(areaX + areaW, (int)mx + half + 1);
        return MakeRect(left, plotY, right - left, plotH);
    }

    private const float FollowerLabelHalfDesign = 20f;
    private const float FollowerLabelFont = 10f;

    /// <summary>
    /// The pointer's follower: a vertical line down the plot with the time under the pointer at its top. One painter for
    /// every host; it draws inside <see cref="FollowerRect"/> and nowhere else.
    /// </summary>
    public static void DrawFollower<TSurface>(
        Renderer<TSurface> renderer, PlannerState state, string fontFamily,
        (float X, float Y) mouse, int areaX, int areaY, int areaW, int areaH, float dpiScale = 1f)
    {
        if (FollowerRect(state, mouse, areaX, areaY, areaW, areaH, dpiScale) is not { } extent)
        {
            return;
        }

        var (tStart, tEnd, plotX, plotY, plotW, plotH) = GetChartPlotLayout(state, areaX, areaY, areaW, areaH, dpiScale);
        var mx = mouse.X;
        renderer.PushClip(extent);
        DrawVLine(renderer, (int)mx, plotY, plotY + plotH, SkyInkAlpha(50));
        var label = XToTime(mx, tStart, tEnd, plotX, plotW).ToOffset(state.SiteTimeZone).ToString("HH:mm");
        // On a ground of its own, as every word in the plot is: a target that culminates high has its name there.
        var painter = ChartLayout<TSurface>.For(renderer);
        painter.FontPath = fontFamily;
        painter.Paint(
            Layout.Builder.HStack(
                Layout.Builder.Spacer().WStar(),
                Layout.Builder.Text(label, FontSize(areaH, FollowerLabelFont, dpiScale), LesserInk(160)).PadX(Px(2, dpiScale)).Bg(BackgroundColor),
                Layout.Builder.Spacer().WStar()),
            new RectF32(extent.UpperLeft.X, plotY + 2, extent.Width, plotH - 2));
        renderer.PopClip();
    }

    /// <summary>
    /// Whether the pointer is on the weather band, where <see cref="DrawWeatherTooltip"/> draws: the one test the painter
    /// and a host asking what a pointer move changed both use.
    /// </summary>
    public static bool IsOnWeatherBand(
        PlannerState state, (float X, float Y) mouse, int areaX, int areaY, int areaW, int areaH, float dpiScale = 1f)
        => GetWeatherBandLayout(state, areaX, areaY, areaW, areaH, dpiScale) is var (bandX, bandY, bandW, bandH)
            && mouse.X >= bandX && mouse.X <= bandX + bandW && mouse.Y >= bandY && mouse.Y <= bandY + bandH;

    /// <summary>
    /// Returns the hover-able weather band rectangle (icon row + humidity row) in the same pixel
    /// space as the plot, or null when there is no forecast / no twilight data.
    /// <see cref="DrawWeatherTooltip"/> uses it to hit-test the hovered hour and place its box; X/Width match the plot
    /// column (see <see cref="GetChartPlotLayout"/>).
    /// </summary>
    public static (int BandX, int BandY, int BandW, int BandH)? GetWeatherBandLayout(
        PlannerState state, int areaX, int areaY, int areaW, int areaH, float dpiScale = 1f)
    {
        if (state.AstroDark == default || state.WeatherForecast is not { Count: > 0 })
        {
            return null;
        }

        var xMargin = Math.Max(Px(48, dpiScale), areaW / 14);
        var bandX = areaX + xMargin;
        var bandW = areaW - xMargin * 2;
        var bandY = areaY + TitleBandHeight(areaH, dpiScale);
        var bandH = WeatherBandHeight(areaH, dpiScale) + HumidityRowHeight(areaH, dpiScale)
            + SeeingRowHeight(state.WeatherForecast, areaH, dpiScale);
        return (bandX, bandY, bandW, bandH);
    }

    /// <summary>
    /// Converts a screen X pixel to a time using the chart's time layout.
    /// </summary>
    public static DateTimeOffset XToTime(float px, DateTimeOffset tStart, DateTimeOffset tEnd, float plotX, float plotW)
    {
        var fraction = (px - plotX) / plotW;
        fraction = Math.Clamp(fraction, 0, 1);
        return tStart + TimeSpan.FromSeconds(fraction * (tEnd - tStart).TotalSeconds);
    }

    // -----------------------------------------------------------------------
    // Weather band
    // -----------------------------------------------------------------------

    /// <summary>The part of an hour's slot on the band that lies on the axis, for an hour at <paramref name="x"/>: the axis' ends cut the first and the last.</summary>
    private static (int X, int Width) HourSlot(int x, int slotW, int plotX, int plotW)
    {
        var left = Math.Max(x - slotW / 2, plotX);
        return (left, Math.Min(x - slotW / 2 + slotW, plotX + plotW) - left);
    }

    /// <summary>Returns the weather icon band height, proportional to chart height.</summary>
    private static int WeatherBandHeight(int chartH, float dpiScale) => Math.Max(Px(18, dpiScale), chartH / 36);

    /// <summary>Returns the humidity readout row height (drawn just below the icon band), proportional to chart height.</summary>
    private static int HumidityRowHeight(int chartH, float dpiScale) => Math.Max(Px(11, dpiScale), chartH / 60);

    /// <summary>
    /// The seeing-estimate row under the humidity row, or zero when no hour carries an upper-air wind to
    /// estimate from: a provider with no pressure-level field (OpenWeatherMap) gets no empty row.
    /// </summary>
    private static int SeeingRowHeight(IReadOnlyList<HourlyWeatherForecast>? forecast, int chartH, float dpiScale)
        => HasSeeing(forecast) ? HumidityRowHeight(chartH, dpiScale) : 0;

    private static bool HasSeeing(IReadOnlyList<HourlyWeatherForecast>? forecast)
    {
        if (forecast is null)
        {
            return false;
        }
        for (var i = 0; i < forecast.Count; i++)
        {
            if (!double.IsNaN(forecast[i].WindSpeed250hPa))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Returns extra top margin pixels when weather data is available, proportional to chart height.</summary>
    private static int WeatherMargin(PlannerState state, int chartH, float dpiScale)
        => state.WeatherForecast is { Count: > 0 } forecast
            ? WeatherBandHeight(chartH, dpiScale) + HumidityRowHeight(chartH, dpiScale)
                + SeeingRowHeight(forecast, chartH, dpiScale) + Math.Max(Px(16, dpiScale), chartH / 50)
            : 0;

    /// <summary>Returns the title text height, proportional to chart height.</summary>
    private static int TitleTextHeight(int chartH, float dpiScale) => Math.Max(Px(16, dpiScale), chartH / 35);

    /// <summary>
    /// Returns the height reserved for the title row, gaps included. The weather band starts at
    /// exactly this offset, which is what keeps the two from overlapping.
    /// </summary>
    private static int TitleBandHeight(int chartH, float dpiScale)
        => TitleTopGap + TitleTextHeight(chartH, dpiScale) + TitleBottomGap;

    /// <summary>
    /// The chart's vertical layout, allocated top-down so no two rows can claim the same pixels:
    /// title band, optional weather band, twilight-zone label band, the plot, then the time-axis
    /// labels and the legend. <see cref="Render{TSurface}(Renderer{TSurface}, PlannerState, string, int, int, int, int, int?, DateTimeOffset?, ValueTuple{float, float}?, string)"/>
    /// and the public layout getters all come through here, so the drawn chart and the hit-test
    /// geometry cannot drift apart (they used to restate this arithmetic).
    /// </summary>
    /// <returns><c>TitleVisible</c> is false when the chart is too short to hold the title band
    /// without eating into the plot; the caller then does not draw the title at all.</returns>
    private static (int YMarginTop, int YMarginBot, int LegendH, int PlotH, bool TitleVisible)
        VerticalLayout(PlannerState state, int chartH, float dpiScale)
    {
        var legendH = Math.Max(Px(20, dpiScale), chartH / 33);
        var yMarginBot = Math.Max(Px(44, dpiScale), chartH / 14);
        var desiredTop = TitleBandHeight(chartH, dpiScale) + WeatherMargin(state, chartH, dpiScale)
            + Math.Max(Px(TwilightLabelBandH, dpiScale), chartH / 22);

        var yMarginTop = desiredTop;
        var plotH = chartH - yMarginTop - yMarginBot - legendH;
        var minPlotH = Px(MinPlotH, dpiScale);
        if (plotH < minPlotH)
        {
            yMarginTop = Math.Max(0, yMarginTop - (minPlotH - plotH));
            plotH = chartH - yMarginTop - yMarginBot - legendH;
        }

        return (yMarginTop, yMarginBot, legendH, plotH, yMarginTop >= desiredTop);
    }

    /// <summary>
    /// Maps relative humidity (%) to a dew-risk colour, dry through to near-saturation where the
    /// optics are likely to dew up. Thresholds reflect dew risk, not just RH.
    /// </summary>
    /// <remarks>
    /// Dew risk is a severity, not a category, so it reads off the semantic roles. The two middle
    /// steps separate by weight rather than by a fourth hue, which Night has no way to supply.
    /// </remarks>
    private static RGBAColor32 HumidityColor(double humidity) => humidity switch
    {
        < 60 => GuiTheme.Palette.Success,                                                      // dry, low dew risk
        < 75 => GuiTheme.Mix(GuiTheme.Palette.ContentBg, GuiTheme.Palette.Warn, 0.7f),         // moderate
        < 88 => GuiTheme.Palette.Warn,                                                          // high, watch for dew
        _    => GuiTheme.Palette.Error,                                                         // near saturation, dew likely
    };

    /// <summary>
    /// A seeing class as a severity, the humidity row's scale reused so the two rows read alike: good is the
    /// success role, bad the error role, and the middle separates by weight rather than a new hue.
    /// </summary>
    private static RGBAColor32 SeeingColor(SeeingClass seeing) => seeing switch
    {
        SeeingClass.Excellent or SeeingClass.Good => GuiTheme.Palette.Success,
        SeeingClass.Average => GuiTheme.Mix(GuiTheme.Palette.ContentBg, GuiTheme.Palette.Warn, 0.7f),
        SeeingClass.Poor => GuiTheme.Palette.Warn,
        _ => GuiTheme.Palette.Error,
    };

    /// <summary>
    /// Draws hourly weather condition icons in a band just above the plot area, plus a
    /// per-hour relative-humidity readout row immediately below the icons.
    /// Icons: rain > fog > overcast > partly cloudy > clear (moon at night, sun in twilight).
    /// </summary>
    private static void DrawWeatherBand<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        IReadOnlyList<HourlyWeatherForecast> forecast,
        DateTimeOffset tStart, DateTimeOffset tEnd,
        Func<DateTimeOffset, int> timeToX,
        int plotX, int bandY, int plotW,
        int bandH, int chartH,
        string fontFamily,
        string emojiFontPath,
        float dpiScale)
    {
        var iconSize = FontSize(chartH, 14, dpiScale);
        var tRange = (tEnd - tStart).TotalHours;
        // Width of one hour slot in pixels
        var slotW = (int)Math.Max(8, plotW / tRange);

        // Humidity readout row sits directly under the icon band (its height is reserved
        // by WeatherMargin so the twilight-zone labels below shift down with it).
        var humRowY = bandY + bandH;
        var humRowH = HumidityRowHeight(chartH, dpiScale);
        var humFontSize = FontSize(chartH, 9, dpiScale);

        // Gutter label so the bare percentages read as relative humidity (left of the plot,
        // mirrors the altitude "°" gutter; the gutter is free above the plot area).
        var rhLabelRect = MakeRect(plotX - Px(44, dpiScale), humRowY, Px(40, dpiScale), humRowH);
        renderer.DrawText("RH", fontFamily, humFontSize, GrayColor,
            rhLabelRect, TextAlign.Far, TextAlign.Center);

        // The seeing ESTIMATE row (SeeingForecast): a class 1..5 per hour, best 5, drawn only when some hour
        // carries a 250 hPa wind (SeeingRowHeight reserves the row on the same condition). The tooltip says
        // what it is estimated from; it is never a measurement.
        var seeingRowY = humRowY + humRowH;
        var showSeeing = HasSeeing(forecast);
        if (showSeeing)
        {
            renderer.DrawText("Seeing", fontFamily, humFontSize, GrayColor,
                MakeRect(plotX - Px(44, dpiScale), seeingRowY, Px(40, dpiScale), humRowH), TextAlign.Far, TextAlign.Center);
        }

        // A number an hour where an hour is as wide as one, else every second, third... hour, as the hours under the plot are named.
        var numberW = fontFamily.Length > 0 ? InkWidth(renderer, "100%", fontFamily, humFontSize) + Px(2, dpiScale) : 0;
        var numberEvery = NameEvery(slotW, numberW, HourSteps);

        for (var i = 0; i < forecast.Count; i++)
        {
            var entry = forecast[i];
            var x = timeToX(entry.Time);

            // Skip if outside visible range, or if the hour has no cloud cover at all: an hour past the model's
            // horizon comes back null (NaN here), and every threshold below is false for NaN, so it would be
            // drawn as a clear sky.
            if (x < plotX - slotW / 2 || x > plotX + plotW + slotW / 2 || double.IsNaN(entry.CloudCover))
            {
                continue;
            }

            // Determine condition (priority order: rain > fog > overcast > partly > clear)
            var (layers, dayColor) = ClassifyWeather(entry, state);
            var bgColor = GuiTheme.InHueAtNight(dayColor);

            // Draw background rectangle
            var (bgX, bgW) = HourSlot(x, slotW, plotX, plotW);
            FillRect(renderer, bgX, bandY, bgW, bandH, bgColor);

            // An hour the axis does not reach shows the end of its slot, which has no room to say more.
            if (entry.Time < tStart || entry.Time > tEnd)
            {
                continue;
            }

            // Draw icon layers back-to-front, each with its own offset and size. What an hour says stands in the middle of the part of its slot
            // that is shown: the first hour's numbers, centred on the axis' start, lay over their rows' names.
            var baseRect = MakeRect(bgX, bandY + 1, bgW, bandH - 2);
            foreach (var (layerIcon, xOffsetFrac, sizeScale) in layers)
            {
                var layerSize = iconSize * sizeScale;
                var xOff = (int)(iconSize * xOffsetFrac);
                var layerRect = MakeRect((int)baseRect.UpperLeft.X + xOff, (int)baseRect.UpperLeft.Y,
                    (int)baseRect.Width, (int)baseRect.Height);
                renderer.DrawText(layerIcon, emojiFontPath, layerSize, WhiteColor,
                    layerRect, TextAlign.Center, TextAlign.Center);
            }

            if (entry.Time.ToOffset(state.SiteTimeZone).Hour % numberEvery != 0)
            {
                continue;
            }

            // Per-hour relative humidity, dew-risk coloured (NaN = unsupported by the source)
            if (!double.IsNaN(entry.Humidity))
            {
                var humRect = MakeRect(bgX, humRowY, bgW, humRowH);
                renderer.DrawText($"{entry.Humidity:F0}%", fontFamily, humFontSize, WordInk(HumidityColor(entry.Humidity)),
                    humRect, TextAlign.Center, TextAlign.Center);
            }

            if (showSeeing && SeeingForecast.For(entry) is { Class: not SeeingClass.Unknown } seeing)
            {
                renderer.DrawText(((int)seeing.Class).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    fontFamily, humFontSize, WordInk(SeeingColor(seeing.Class)),
                    MakeRect(bgX, seeingRowY, bgW, humRowH), TextAlign.Center, TextAlign.Center);
            }
        }
    }

    private const string MoonGlyph = "\U0001F319";          // 🌙
    private const string CloudGlyph = "\u2601";             // ☁
    private const string ThunderGlyph = "\u26C8";           // ⛈
    private const string SnowGlyph = "\u2744";              // ❄
    private const string RainGlyph = "\U0001F327";          // 🌧
    private const string FogGlyph = "\U0001F32B";           // 🌫
    private const string MostlyCloudyGlyph = "\U0001F325";  // 🌥
    private const string PartlyCloudyGlyph = "\u26C5";      // ⛅
    private const string SunGlyph = "\u2600";               // ☀

    /// <summary>
    /// Every glyph the weather band draws, all of them from the EMOJI face (<see cref="ClassifyWeather"/>).
    /// </summary>
    /// <remarks>
    /// A host that bundles a SUBSET of the emoji face (the browser build) must carry every one of these, which
    /// <c>WebEmojiSubsetTests</c> holds it to: the web subset once carried only the atlas's camera, so every
    /// night hour's moon drew nothing, and once the Sky Atlas had set the shared emoji face the sun and the
    /// clouds went too (reported 2026-10-05). A new glyph in <see cref="ClassifyWeather"/> goes here.
    /// </remarks>
    internal static readonly ImmutableArray<string> WeatherGlyphs =
    [
        MoonGlyph, CloudGlyph, ThunderGlyph, SnowGlyph, RainGlyph, FogGlyph, MostlyCloudyGlyph, PartlyCloudyGlyph, SunGlyph,
    ];

    /// <summary>
    /// Classifies a weather entry into layered icons and background colour.
    /// Each layer is (icon, xOffsetFraction, fontSizeScale) drawn back-to-front.
    /// At night, moon peeks behind clouds; heavier cloud cover uses more cloud layers.
    /// </summary>
    private static ((string Icon, float XOffset, float Size)[] Layers, RGBAColor32 BgColor) ClassifyWeather(
        HourlyWeatherForecast entry, PlannerState state)
    {
        var night = !IsTwilight(entry.Time, state);
        const string moon = MoonGlyph;
        const string cloud = CloudGlyph;

        // Thunderstorm: WMO codes 95-99
        if (entry.WeatherCode is >= 95 and <= 99)
        {
            return (night
                ? [(moon, -0.5f, 1f), (ThunderGlyph, 0.3f, 1f)]
                : [(ThunderGlyph, 0f, 1f)], WeatherThunderBg);
        }

        // Snow: WMO codes 71-77 (snowfall), 85-86 (snow showers)
        if (entry.WeatherCode is (>= 71 and <= 77) or 85 or 86)
        {
            return (night
                ? [(moon, -0.5f, 1f), (SnowGlyph, 0.3f, 1f)]
                : [(SnowGlyph, 0f, 1f)], WeatherSnowBg);
        }

        // Rain/drizzle: precipitation > 0.1mm or WMO codes 51-67, 80-82
        if (entry.Precipitation > 0.1 || entry.WeatherCode is (>= 51 and <= 67) or (>= 80 and <= 82))
        {
            return (night
                ? [(moon, -0.5f, 1f), (RainGlyph, 0.3f, 1f)]
                : [(RainGlyph, 0f, 1f)], WeatherRainBg);
        }

        // Fog: visibility < 1000m or WMO codes 45/48
        if (entry.Visibility < 1000 || entry.WeatherCode is 45 or 48)
        {
            return ([(FogGlyph, 0f, 1f)], WeatherFogBg);
        }

        // Heavy overcast: cloud cover 80-100%, 3 clouds (night: moon barely visible)
        if (entry.CloudCover > 80)
        {
            return (night
                ? [(moon, -0.6f, 1f), (cloud, -0.3f, 1f), (cloud, 0.1f, 1f), (cloud, 0.5f, 1f)]
                : [(cloud, -0.3f, 1f), (cloud, 0.1f, 1f), (cloud, 0.5f, 1f)], WeatherOvercastBg);
        }

        // Mostly cloudy: cloud cover 50-80%, 2 clouds
        if (entry.CloudCover > 50)
        {
            return (night
                ? [(moon, -0.5f, 1f), (cloud, 0f, 1f), (cloud, 0.5f, 1f)]
                : [(MostlyCloudyGlyph, 0f, 1f)], WeatherOvercastBg);
        }

        // Partly cloudy: cloud cover 10-50%, 1 cloud
        if (entry.CloudCover > 10)
        {
            return (night
                ? [(moon, -0.5f, 1f), (cloud, 0.3f, 1f)]
                : [(PartlyCloudyGlyph, 0f, 1f)], WeatherPartlyBg);
        }

        // Clear: cloud cover <= 10%
        return night
            ? ([(moon, 0f, 1f)], WeatherClearBg)
            : ([(SunGlyph, 0f, 1f)], WeatherClearBg);
    }

    /// <summary>
    /// Returns true if the given time falls within civil or nautical twilight
    /// (before astronomical darkness or after astronomical dawn).
    /// </summary>
    private static bool IsTwilight(DateTimeOffset time, PlannerState state)
    {
        // Evening twilight: between civil set and astro dark
        if (time < state.AstroDark)
        {
            return true;
        }
        // Morning twilight: between astro twilight and civil rise
        if (time > state.AstroTwilight)
        {
            return true;
        }
        return false;
    }

    // -----------------------------------------------------------------------
    // Weather tooltip (hover detail): the lines, and the box every host draws them in
    // -----------------------------------------------------------------------

    /// <summary>
    /// The weather band's hover: when <paramref name="mouse"/> is on the band, highlights the nearest
    /// forecast hour's column and draws its detail box (condition, cloud, chance of rain, temperature and
    /// dew point, humidity, wind, visibility) under the band, or over it where the chart has no room below.
    /// Returns the hour it showed, or null with nothing drawn.
    /// </summary>
    /// <remarks>
    /// One drawing for every host (<see cref="Render"/> calls it when handed a pointer, which is the web's
    /// and any other uncached host's path; the desktop, which caches the chart as a texture, calls it as an
    /// overlay). It lived in the desktop's planner tab alone, so the web's RH and seeing row had no hover at
    /// all (reported 2026-09-28).
    /// </remarks>
    public static HourlyWeatherForecast? DrawWeatherTooltip<TSurface>(
        Renderer<TSurface> renderer, PlannerState state, string fontFamily,
        (float X, float Y) mouse, int areaX, int areaY, int areaW, int areaH, float dpiScale = 1f)
    {
        var (mx, my) = mouse;
        if (state.AstroDark == default || state.WeatherForecast is not { Count: > 0 } forecast
            || GetWeatherBandLayout(state, areaX, areaY, areaW, areaH, dpiScale) is not { } band)
        {
            return null;
        }
        var (bandX, bandY, bandW, bandH) = band;

        // Only while the pointer is on the band.
        if (!IsOnWeatherBand(state, mouse, areaX, areaY, areaW, areaH, dpiScale))
        {
            return null;
        }

        var (tStart, tEnd, plotX, _, plotW, _) = GetChartPlotLayout(state, areaX, areaY, areaW, areaH, dpiScale);
        var tRange = (tEnd - tStart).TotalHours;
        if (tRange <= 0)
        {
            return null;
        }

        // The forecast hour nearest the pointer, within a slot of it.
        var slotW = Math.Max(8.0, plotW / tRange);
        HourlyWeatherForecast? best = null;
        var bestDx = double.MaxValue;
        var bestX = 0.0;
        foreach (var entry in forecast)
        {
            var ex = plotX + ((entry.Time - tStart).TotalHours / tRange * plotW);
            var dx = Math.Abs(ex - mx);
            if (dx < bestDx)
            {
                bestDx = dx;
                best = entry;
                bestX = ex;
            }
        }
        if (best is not { } f || bestDx > slotW)
        {
            return null;
        }

        // The hovered hour's column, for feedback.
        var (columnX, columnW) = HourSlot((int)Math.Round(bestX), (int)slotW, plotX, plotW);
        FillRect(renderer, columnX, bandY, columnW, bandH, SkyInkAlpha(30));

        var lines = BuildWeatherTooltipLines(f, state.SiteTimeZone, state.WeatherForecastOrigin);
        if (lines.Count == 0)
        {
            return f;
        }

        // The lines, the first (the hour) brighter, in DIR.Lib's one tooltip box (Layout.Builder.Tooltip, #1489):
        // framed on the band's fill inside a 1 px outline, centred under the hovered hour's column, kept inside the
        // chart, and opened above the band where it would run off the bottom. The placement is the engine's; this
        // used to measure the box and work out each of those by hand.
        var fontSize = Math.Max(MinFontDesign * dpiScale, 11f * areaH / 800f);
        var rows = new Layout.Node[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            rows[i] = Layout.Builder.Text(lines[i], fontSize, i == 0 ? GuiTheme.SkyInk() : GuiTheme.SkyInk(205));
        }
        var style = new Layout.TooltipStyle(
            Background: GuiTheme.SkyBand(0.06f).WithAlpha(235),
            Text: GuiTheme.SkyInk(),
            Border: GuiTheme.Palette.Info.WithAlpha(200),
            FontSize: fontSize)
        {
            PadX = Px(8, dpiScale),
            PadY = Px(8, dpiScale),
            Margin = Px(6, dpiScale),
        };
        var column = new RectF32(columnX, bandY, columnW, bandH);

        var painter = ChartLayout<TSurface>.For(renderer);
        painter.FontPath = fontFamily;
        painter.Paint(Layout.Builder.Tooltip(column, Layout.Builder.VStack(rows).WithGap(fontSize * 0.35f), style),
            new RectF32(areaX, areaY, areaW, areaH));

        return f;
    }

    private static readonly string[] CompassPoints =
        ["N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW"];

    /// <summary>
    /// Builds the lines shown in the planner's hover tooltip for one hourly forecast entry.
    /// Time is rendered in the site timezone (never the machine TZ); fields the source did not
    /// provide (NaN) are skipped. Pure + backend-agnostic so the GUI can measure and draw it.
    /// </summary>
    /// <param name="origin">Where the band came from. Named on the last line only when the band mixes two
    /// providers (an OpenWeatherMap night running on into Open-Meteo), so a mixed forecast never passes for one
    /// provider's; a band from one provider says nothing, as before.</param>
    public static List<string> BuildWeatherTooltipLines(HourlyWeatherForecast f, TimeSpan siteTimeZone,
        ExtendedForecast? origin = null)
    {
        var lines = new List<string>(10);

        var time = f.Time.ToOffset(siteTimeZone).ToString("HH:mm");
        var condition = DescribeWeatherCode(f.WeatherCode);
        lines.Add(condition.Length > 0 ? $"{time}  {condition}" : time);

        if (!double.IsNaN(f.CloudCover))
        {
            lines.Add($"Cloud: {f.CloudCover:F0}%");
        }

        // Chance of rain (probability) and/or amount, whichever the source supplies.
        if (!double.IsNaN(f.PrecipitationProbability) || f.Precipitation > 0.01)
        {
            var parts = new List<string>(2);
            if (!double.IsNaN(f.PrecipitationProbability)) parts.Add($"{f.PrecipitationProbability:F0}%");
            if (f.Precipitation > 0.01) parts.Add($"{f.Precipitation:F1} mm");
            lines.Add($"Rain: {string.Join("  ", parts)}");
        }

        if (!double.IsNaN(f.Temperature))
        {
            var dew = double.IsNaN(f.DewPoint) ? "" : $"   Dew {f.DewPoint:F0}°C";
            lines.Add($"Temp: {f.Temperature:F0}°C{dew}");
        }

        if (!double.IsNaN(f.Humidity))
        {
            lines.Add($"Humidity: {f.Humidity:F0}%");
        }

        if (!double.IsNaN(f.WindSpeed))
        {
            var gust = double.IsNaN(f.WindGust) ? "" : $" (gust {f.WindGust:F0})";
            var dir = double.IsNaN(f.WindDirection) ? "" : $" {CompassPoint(f.WindDirection)}";
            lines.Add($"Wind: {f.WindSpeed:F0} m/s{gust}{dir}");
        }

        // Says what it is: an estimate from the wind aloft, never a measured seeing.
        if (SeeingForecast.For(f) is { Class: not SeeingClass.Unknown } seeing)
        {
            lines.Add($"Seeing: {seeing.Class} ({(int)seeing.Class}/5), estimated from wind; {f.WindSpeed250hPa:F0} m/s at 250 hPa");
        }

        // Shown, not scored: a candidate ground-layer term for the seeing estimate until P2 has weighed it.
        if (!double.IsNaN(f.BoundaryLayerHeight))
        {
            lines.Add($"Mixing height: {f.BoundaryLayerHeight:F0} m");
        }

        if (!double.IsNaN(f.Visibility) && f.Visibility > 0)
        {
            lines.Add(f.Visibility >= 1000
                ? $"Visibility: {f.Visibility / 1000.0:F0} km"
                : $"Visibility: {f.Visibility:F0} m");
        }

        if (origin is { SupplementedFrom: not null })
        {
            lines.Add($"Forecast: {origin.SourceFor(f.Time, f.Time.AddHours(1))}");
        }

        return lines;
    }

    /// <summary>Short human description for a WMO 4677 weather code (the subset the forecast sources emit).</summary>
    public static string DescribeWeatherCode(int code) => code switch
    {
        0 => "Clear",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        >= 51 and <= 57 => "Drizzle",
        >= 61 and <= 67 => "Rain",
        >= 71 and <= 77 => "Snow",
        >= 80 and <= 82 => "Rain showers",
        85 or 86 => "Snow showers",
        >= 95 => "Thunderstorm",
        _ => "",
    };

    /// <summary>16-point compass abbreviation for a wind direction in degrees (0 = N, clockwise).</summary>
    private static string CompassPoint(double deg)
    {
        var idx = (int)Math.Round((((deg % 360) + 360) % 360) / 22.5) % 16;
        return CompassPoints[idx];
    }

    // -----------------------------------------------------------------------
    // Moon curve
    // -----------------------------------------------------------------------

    private static RGBAColor32 MoonCurveColor => GuiTheme.Palette.Warn.WithAlpha(160);

    private static void DrawMoonCurve<TSurface>(
        Renderer<TSurface> renderer,
        List<(DateTimeOffset Time, double Alt)> moonProfile,
        PlannerState state,
        Func<DateTimeOffset, int> timeToX,
        Func<double, int> altToY,
        int chartH,
        string emojiFontPath,
        float dpiScale)
    {
        // Draw dashed moon altitude curve
        var visible = moonProfile
            .Where(p => p.Alt >= 0)
            .Select(p => (X: (double)timeToX(p.Time), Y: (double)altToY(p.Alt)))
            .ToArray();

        if (visible.Length >= 2)
        {
            var smoothed = CatmullRomSpline.Interpolate(visible, segmentsPerSpan: 16);
            DrawDashedCurve(renderer, smoothed, MoonCurveColor, dotSize: 1, dashLen: 4, gapLen: 4);
        }

        // The Moon's phase at the peak altitude.
        if (state.MoonPhaseEmoji is not { } emoji || MoonGlyphRect(state, timeToX, altToY, chartH, dpiScale) is not { } phaseRect)
        {
            return;
        }

        if (renderer.ColorGlyphTint is null)
        {
            renderer.DrawText(emoji, emojiFontPath, MoonPhaseSize(chartH, dpiScale), WhiteColor,
                phaseRect, TextAlign.Center, TextAlign.Center);
        }
        else
        {
            // Not the emoji where it is tinted: a new Moon is then as bright as a full one. The disc is as large as the emoji, with a line round it,
            // in the colour of its curve.
            var across = MoonDiscAcross(chartH, dpiScale);
            var disc = new RectF32(phaseRect.UpperLeft.X + MathF.Round((phaseRect.Width - across) / 2f), phaseRect.UpperLeft.Y + MathF.Round((phaseRect.Height - across) / 2f), across, across);
            var lit = GuiTheme.Palette.Warn;
            MoonPhaseDisc.Draw(renderer, disc, state.MoonIllumination, MeeusMoon.IsLitOnRight(state.MoonWaxing, state.SiteLatitude < 0),
                lit, dark: GuiTheme.Mix(BackgroundColor, lit, 0.18f), edge: GuiTheme.Palette.DimText, edgeWidth: MoonDiscLine(dpiScale));
        }
    }

    /// <summary>Where the Moon's phase stands, over the highest point of its curve; null where it has none to show.</summary>
    private static RectInt? MoonGlyphRect(PlannerState state, Func<DateTimeOffset, int> timeToX, Func<double, int> altToY, int chartH, float dpiScale)
    {
        if (state.MoonPhaseEmoji is null || state.MoonAltitudeProfile is not { Count: > 1 } profile || profile.MaxBy(static p => p.Alt) is not { Alt: > 0 } peak)
        {
            return null;
        }

        // The phase is larger on a taller chart, and its box with it: else the words that keep off the box run into it, and it lies on its own curve.
        var (width, height) = (Px(24, dpiScale), Px(18, dpiScale));
        var across = (int)MathF.Ceiling(MoonDiscAcross(chartH, dpiScale));
        var (wider, taller) = (Math.Max(0, across - width), Math.Max(0, across - height));
        return MakeRect(timeToX(peak.Time) - Px(12, dpiScale) - (wider / 2), altToY(peak.Alt) - Px(20, dpiScale) - taller, width + wider, height + taller);
    }

    private static float MoonPhaseSize(int chartH, float dpiScale) => FontSize(chartH, 16, dpiScale);

    private static float MoonDiscLine(float dpiScale) => MathF.Max(1f, MathF.Floor(dpiScale));

    /// <summary>How wide the disc is that is drawn at night, the line round it included.</summary>
    private static float MoonDiscAcross(int chartH, float dpiScale) => MathF.Round(MoonPhaseSize(chartH, dpiScale)) + (2f * MoonDiscLine(dpiScale));

    /// <summary>
    /// Draws a dashed curve (alternating dots and gaps) from an array of pixel coordinates.
    /// </summary>
    private static void DrawDashedCurve<TSurface>(
        Renderer<TSurface> renderer,
        (double X, double Y)[] points,
        RGBAColor32 color, int dotSize, int dashLen, int gapLen)
    {
        // Collect the "on" dots and emit them as one batched FillRectangles (single-color → one GPU draw)
        // instead of a FillRectangle per dot.
        var dots = new List<(RectInt Rect, RGBAColor32 Color)>();
        var accumulated = 0.0;
        for (var i = 0; i < points.Length; i++)
        {
            if (i > 0)
            {
                var dx = points[i].X - points[i - 1].X;
                var dy = points[i].Y - points[i - 1].Y;
                accumulated += Math.Sqrt(dx * dx + dy * dy);
            }
            var cycle = (int)accumulated % (dashLen + gapLen);
            if (cycle < dashLen && dotSize > 0)
            {
                dots.Add((MakeRect((int)points[i].X, (int)points[i].Y, dotSize, dotSize), color));
            }
        }
        if (dots.Count > 0)
        {
            renderer.FillRectangles(CollectionsMarshal.AsSpan(dots));
        }
    }

    // -----------------------------------------------------------------------
    // Scheduled observation windows
    // -----------------------------------------------------------------------

    // -----------------------------------------------------------------------
    // Altitude curves
    // -----------------------------------------------------------------------

    /// <summary>
    /// The colour of the <paramref name="index"/>th target's curve and of its name beside it. By day the selected one's is a step brighter. At night that step is the
    /// next curve's colour, so the selected one is told by its width alone (<see cref="CurveWidth"/>).
    /// </summary>
    private static RGBAColor32 CurveColor(int index, bool isHighlight)
    {
        var color = TargetColors[index % TargetColors.Length];
        return isHighlight && !IsNight
            ? new RGBAColor32(
                (byte)Math.Min(255, color.Red   + 40),
                (byte)Math.Min(255, color.Green + 40),
                (byte)Math.Min(255, color.Blue  + 40),
                255)
            : color;
    }

    /// <summary>How wide a curve is drawn: the selected one wider, and at night, where nothing else tells it, twice as wide as the others.</summary>
    private static int CurveWidth(bool isHighlight) => (isHighlight, IsNight) switch
    {
        (true, true) => 4,
        (true, false) => 3,
        _ => 2,
    };

    private static void DrawAltitudeCurves<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        Target[] allTargets,
        Func<DateTimeOffset, int> timeToX,
        Func<double, int> altToY,
        int highlightIndex)
    {
        for (var i = 0; i < allTargets.Length; i++)
        {
            if (!state.AltitudeProfiles.TryGetValue(allTargets[i], out var profile) || profile.Count < 2)
            {
                continue;
            }

            // Filter to non-negative altitude and map to pixel coords
            var visibleRaw = profile
                .Where(p => p.Alt >= 0)
                .Select(p => (X: (double)timeToX(p.Time), Y: (double)altToY(p.Alt)))
                .ToArray();

            if (visibleRaw.Length < 2)
            {
                continue;
            }

            // Smooth with Catmull-Rom
            var smoothed = CatmullRomSpline.Interpolate(visibleRaw, segmentsPerSpan: 16);

            // highlightIndex is in allTargets space (-1 = none); i is never negative.
            var isHighlight = highlightIndex == i;
            DrawSolidCurve(renderer, smoothed, CurveColor(i, isHighlight), CurveWidth(isHighlight));
        }
    }

    // -----------------------------------------------------------------------
    // The words in the plot
    // -----------------------------------------------------------------------

    /// <summary>
    /// The words that stand in the plot beside what they name: each target at the highest point of its curve, the hour of that point, and each handoff's
    /// hour on the altitude limit's line. Over the elapsed time's shade, so a host that lays the shade over a chart it keeps as a picture calls this after it.
    /// </summary>
    public static void DrawPlotWords<TSurface>(
        Renderer<TSurface> renderer,
        PlannerState state,
        string fontFamily,
        int? highlightTargetIndex,
        int areaX, int areaY, int areaW, int areaH,
        float dpiScale = 1f)
    {
        var (tStart, tEnd, plotX, plotY, plotW, plotH) = GetChartPlotLayout(state, areaX, areaY, areaW, areaH, dpiScale);
        var tRange = (tEnd - tStart).TotalHours;
        if (tRange <= 0 || plotW <= 0 || plotH <= 0)
        {
            return;
        }

        int TimeToX(DateTimeOffset t) => plotX + (int)Math.Round((t - tStart).TotalHours / tRange * plotW);
        int AltToY(double alt) => (plotY + plotH) - (int)Math.Round(alt / 90.0 * plotH);
        string HourOf(DateTimeOffset t) => t.ToOffset(state.SiteTimeZone).ToString("HH:mm");

        var words = new PlotWords<TSurface>(renderer, fontFamily, new RectF32(plotX, plotY, plotW, plotH), dpiScale);
        if (MoonGlyphRect(state, TimeToX, AltToY, areaH, dpiScale) is { } moon)
        {
            words.KeepOff(new RectF32(moon.UpperLeft.X, moon.UpperLeft.Y, moon.Width, moon.Height));
        }

        // What matters most is written first and has its place: the handoff in hand, which says where a drag stands, the selected target's name, the others'.
        void WriteHandoffs(bool inHand)
        {
            for (var i = 0; i < state.HandoffSliders.Length; i++)
            {
                var x = TimeToX(state.HandoffSliders[i]);
                if ((state.DraggingSliderIndex == i || state.SelectedSliderIndex == i) == inHand && x >= plotX && x <= plotX + plotW)
                {
                    words.Write(HourOf(state.HandoffSliders[i]), FontSize(areaH, 10, dpiScale), SliderLabelColor, Sky(0.06f),
                        x, AltToY(state.MinHeightAboveHorizon), Layout.DockSide.Top, rows: 3);
                }
            }
        }

        var (targets, selected) = BuildTargetList(state, highlightTargetIndex);
        var peaks = new List<(int Index, DateTimeOffset Time, double Alt)>(targets.Length);
        for (var i = 0; i < targets.Length; i++)
        {
            // A target with a curve: two points of it over the horizon, as the curve's own rule is.
            if (state.AltitudeProfiles.TryGetValue(targets[i], out var profile) && profile.Count(static p => p.Alt >= 0) > 1)
            {
                var (time, alt) = profile.MaxBy(static p => p.Alt);
                peaks.Insert(i == selected ? 0 : peaks.Count, (i, time, alt));
            }
        }

        WriteHandoffs(inHand: true);
        foreach (var (i, time, alt) in peaks)
        {
            words.Write(targets[i].Name, FontSize(areaH, 12, dpiScale), WordInk(CurveColor(i, i == selected)), BackgroundColor,
                TimeToX(time), AltToY(alt), Layout.DockSide.Top, rows: 3);
        }

        WriteHandoffs(inHand: false);
        foreach (var (_, time, alt) in peaks)
        {
            words.Write(HourOf(time), FontSize(areaH, 9, dpiScale), GrayColor, BackgroundColor, TimeToX(time), AltToY(alt), Layout.DockSide.Bottom, rows: 1);
        }
    }

    /// <summary>
    /// Words placed by the layout engine beside a point of the plot: inside the plot, on a ground of their own so that no curve runs through them, and never
    /// over each other. One whose place is taken stands a row further off, and is left out where there is no row for it: the legend names every target.
    /// </summary>
    private sealed class PlotWords<TSurface>(Renderer<TSurface> renderer, string fontFamily, RectF32 plot, float dpiScale)
    {
        private readonly List<RectF32> _taken = [];

        /// <summary>Keeps the words off a place something else has.</summary>
        public void KeepOff(RectF32 place) => _taken.Add(place);

        public void Write(string words, float fontSize, RGBAColor32 ink, RGBAColor32 ground, int x, int y, Layout.DockSide side, int rows)
        {
            var painter = ChartLayout<TSurface>.For(renderer);
            painter.FontPath = fontFamily;
            var word = Layout.Builder.Text(words, fontSize, ink).PadX(Px(2, dpiScale)).Bg(ground);
            var away = (float)Px(4, dpiScale);
            for (var row = 0; row < rows; row++)
            {
                var arranged = painter.Arrange(
                    new Layout.Node.Anchored(word, side, Margin: away, Anchor: new RectF32(x, y, 0f, 0f)) { CenterAlong = true, FlipWhenCramped = true }, plot);
                var at = arranged.First(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Bounds;
                var place = new RectF32(at.X, at.Y, at.Width, at.Height);
                if (!_taken.Exists(taken => Overlap(taken, place)))
                {
                    _taken.Add(place);
                    painter.Paint(arranged);
                    return;
                }

                away += place.Height;
            }
        }

        private static bool Overlap(RectF32 a, RectF32 b)
            => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
    }

    // -----------------------------------------------------------------------
    // Legend
    // -----------------------------------------------------------------------

    private const string LegendTargetsKey = "legend-targets";

    /// <summary>
    /// Lays out and paints the chart's layout-built parts (the legend row, the weather hover's box) through the
    /// engine, since this renderer is static and has no widget of its own. One per renderer, so a frame allocates
    /// none. Sizes are device px, hence <see cref="DesignScale.One"/>.
    /// </summary>
    private sealed class ChartLayout<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>(renderer)
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Renderer<TSurface>, ChartLayout<TSurface>> Painters = new();

        public static ChartLayout<TSurface> For(Renderer<TSurface> renderer)
            => Painters.GetValue(renderer, static r => new ChartLayout<TSurface>(r));

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Paint(Layout.Node tree, RectF32 rect)
        {
            // Each call is a frame of this widget: drop what the previous one recorded, or it accumulates.
            BeginFrame();
            return RenderLayout(tree, rect, scale: DesignScale.One);
        }

        /// <summary>Where the engine puts a tree, for a caller that paints it only where nothing else stands.</summary>
        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange(Layout.Node tree, RectF32 rect)
            => ArrangeLayout(tree, rect, scale: DesignScale.One);

        /// <summary>Paints what <see cref="Arrange"/> gave.</summary>
        public void Paint(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged)
        {
            BeginFrame();
            PaintLayout(arranged, scale: DesignScale.One);
        }
    }

    /// <summary>The most targets the legend names. Those past them are counted, as are those the row has no room for.</summary>
    private const int LegendMaxTargets = 6;

    /// <summary>The least room a target has in the legend, in design units: the line in its colour and the start of its name.</summary>
    private const int LegendTargetMinWidth = 100;

    private static void DrawLegend<TSurface>(
        Renderer<TSurface> renderer,
        Target[] allTargets,
        Dictionary<Target, int> targetColorMap,
        RectF32 rowRect,
        string fontFamily,
        int rendererH,
        string? credit,
        float dpiScale)
    {
        var row = ChartLayout<TSurface>.For(renderer);
        row.FontPath = fontFamily;

        // The weather source's credit, right-aligned under the plot's right edge. It is a node, so the engine
        // measures it, and the targets give way to the fill it leaves them.
        var targetsRect = rowRect;
        if (credit is not null)
        {
            var arranged = row.Paint(
                Layout.Builder.HStack(
                    Layout.Builder.Fill(key: LegendTargetsKey).Stretch(),
                    Layout.Builder.Spacer().WFixed(Px(8, dpiScale)),
                    Layout.Builder.Text(credit, FontSize(rendererH, 8, dpiScale), GrayColor, TextAlign.Far, TextAlign.Center).WStarUpToContent().HStar()),
                rowRect);
            targetsRect = ArrangedFills.RectOf(arranged, LegendTargetsKey);
        }

        // The top-scored targets that fit (max 6 for readability), and how many more there are. A gap stands between two of them.
        var fs  = FontSize(rendererH, 10, dpiScale);
        var gap = Px(12, dpiScale);
        int Fitting(float width) => Math.Min(Math.Min(allTargets.Length, LegendMaxTargets), (int)((width + gap) / (Px(LegendTargetMinWidth, dpiScale) + gap)));
        var named = Fitting(targetsRect.Width);
        if (named > 1 && named < allTargets.Length)
        {
            // The number of the others stands in the row too, and has its room first. The only name there is room for stays, and gives way to it.
            named = Fitting(targetsRect.Width - gap - InkWidth(renderer, $"+{allTargets.Length}", fontFamily, fs));
        }

        if (named < 1)
        {
            return;
        }

        // Each is as wide as its name at the most and they share a row that is short, so a name is cut only where the row is full.
        var cells = new List<Layout.Node>(named + 1);
        foreach (var target in allTargets.AsSpan(0, named))
        {
            var color = TargetColors[targetColorMap.GetValueOrDefault(target, 0) % TargetColors.Length];
            cells.Add(Layout.Builder.HStack(
                    // Short coloured sample line (3px tall rect)
                    Layout.Builder.Box(Px(20, dpiScale), 3, color),
                    Layout.Builder.Text(target.Name, fs, WordInk(color), TextAlign.Near, TextAlign.Center).WStarUpToContent())
                .WithGap(Px(4, dpiScale)).CrossCenter().WStarUpToContent());
        }

        if (named < allTargets.Length)
        {
            cells.Add(Layout.Builder.Text($"+{allTargets.Length - named}", fs, GrayColor, TextAlign.Near, TextAlign.Center));
        }

        row.Paint(Layout.Builder.HStack([.. cells]).WithGap(gap).CrossCenter(), targetsRect);
    }

    // -----------------------------------------------------------------------
    // Drawing helpers
    // -----------------------------------------------------------------------

    /// <summary>Draws a horizontal 1px line.</summary>
    private static void DrawHLine<TSurface>(
        Renderer<TSurface> renderer, int x1, int x2, int y, RGBAColor32 color)
        => renderer.DrawLine(x1, y, x2, y, color);

    /// <summary>Draws a vertical 1px line.</summary>
    private static void DrawVLine<TSurface>(
        Renderer<TSurface> renderer, int x, int y1, int y2, RGBAColor32 color)
        => renderer.DrawLine(x, y1, x, y2, color);

    /// <summary>Draws a dashed horizontal line by alternating filled and gap rectangles.</summary>
    private static void DrawDashedHLine<TSurface>(
        Renderer<TSurface> renderer, int x1, int x2, int y,
        RGBAColor32 color, int dashLen = 6, int gapLen = 4)
    {
        var x = x1;
        var draw = true;
        while (x < x2)
        {
            var segEnd = Math.Min(x + (draw ? dashLen : gapLen), x2);
            if (draw)
            {
                FillRect(renderer, x, y, segEnd - x, 1, color);
            }
            x    = segEnd;
            draw = !draw;
        }
    }

    /// <summary>Draws a dashed vertical line by alternating filled and gap rectangles.</summary>
    private static void DrawDashedVLine<TSurface>(
        Renderer<TSurface> renderer, int x, int y1, int y2,
        RGBAColor32 color, int dashLen = 5, int gapLen = 5)
    {
        var y = y1;
        var draw = true;
        while (y < y2)
        {
            var segEnd = Math.Min(y + (draw ? dashLen : gapLen), y2);
            if (draw)
            {
                FillRect(renderer, x, y, 1, segEnd - y, color);
            }
            y    = segEnd;
            draw = !draw;
        }
    }

    /// <summary>Renders smoothed spline points as connected line segments.</summary>
    private static void DrawSolidCurve<TSurface>(
        Renderer<TSurface> renderer,
        (double X, double Y)[] points,
        RGBAColor32 color,
        int lineWidth)
    {
        if (points.Length < 2)
        {
            return;
        }

        // One batched DrawPolyline instead of points.Length-1 separate DrawLine calls (each its own GPU
        // draw on the Vk/WebGL backends). The Catmull-Rom-smoothed curve is hundreds of segments; the web
        // planner chart re-renders every frame, so this collapses each altitude curve to a single draw.
        using var buffer = ArrayPoolHelper.Rent<(float X, float Y)>(points.Length);
        for (var i = 0; i < points.Length; i++)
        {
            buffer[i] = ((float)points[i].X, (float)points[i].Y);
        }
        renderer.DrawPolyline(buffer.AsSpan(0, points.Length), color, lineWidth);
    }



    /// <summary>Convenience wrapper that fills a rect given top-left + size.</summary>
    private static void FillRect<TSurface>(
        Renderer<TSurface> renderer, int x, int y, int w, int h, RGBAColor32 color)
    {
        if (w <= 0 || h <= 0)
        {
            return;
        }
        renderer.FillRectangle(MakeRect(x, y, w, h), color);
    }

    /// <summary>
    /// Builds a <see cref="RectInt"/> from top-left origin + width/height.
    /// <see cref="RectInt"/> is (LowerRight, UpperLeft) so: LowerRight = (x+w, y+h), UpperLeft = (x, y).
    /// </summary>
    private static RectInt MakeRect(int x, int y, int w, int h)
        => new RectInt((x + w, y + h), (x, y));

    // -----------------------------------------------------------------------
    // Data helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Builds the chart's target set (pinned proposals + the currently selected target) and
    /// returns it together with the selected target's index WITHIN that set (-1 if none). The
    /// returned index is in the same space the curve loop iterates -- callers must NOT reuse
    /// <paramref name="highlightTargetIndex"/> (a filtered-list index) for highlighting, since
    /// the chart omits non-pinned, non-selected targets and the two spaces diverge.
    /// </summary>
    private static (Target[] Targets, int HighlightIndex) BuildTargetList(PlannerState state, int? highlightTargetIndex)
    {
        // Show only: proposed targets + the currently selected target
        // This keeps the chart clean and focused on the user's plan
        var seen = new HashSet<Target>();
        var result = new List<Target>();

        // Pinned targets in peak-time sorted order (matches GetFilteredTargets and slider windows)
        var filtered = PlannerActions.GetFilteredTargets(state);
        for (var i = 0; i < state.PinnedCount && i < filtered.Count; i++)
        {
            if (seen.Add(filtered[i].Target))
            {
                result.Add(filtered[i].Target);
            }
        }

        // Currently selected target (so user can preview before proposing)
        if (highlightTargetIndex.HasValue && highlightTargetIndex.Value >= 0)
        {
            if (highlightTargetIndex.Value < filtered.Count)
            {
                var selectedTarget = filtered[highlightTargetIndex.Value].Target;
                if (seen.Add(selectedTarget))
                {
                    result.Add(selectedTarget);
                }
            }
        }

        // Locate the selected target in the assembled set (it may sit in the pinned prefix or
        // have been appended above) so the curve loop highlights the right one.
        var highlightIndex = highlightTargetIndex is { } hi && hi >= 0 && hi < filtered.Count
            ? result.IndexOf(filtered[hi].Target)
            : -1;

        return ([.. result], highlightIndex);
    }

    private static Dictionary<Target, int> BuildColorMap(Target[] targets)
    {
        var map = new Dictionary<Target, int>(targets.Length);
        for (var i = 0; i < targets.Length; i++)
        {
            map[targets[i]] = i;
        }
        return map;
    }

    /// <summary>
    /// The smallest text the chart draws, in DESIGN units. Scaled by the window's DPI it is a physical
    /// floor: the proportional size alone is 3.5 px on a phone-sized chart, and the old flat 6 device
    /// px floor was 3 design units at 2x, which is why the title, weather strip, legend and credit
    /// could not be read there (#1818).
    /// </summary>
    internal const float MinFontDesign = 8f;

    /// <summary>Scales a design-unit constant to device pixels.</summary>
    private static int Px(float design, float dpiScale) => (int)MathF.Round(design * dpiScale);

    /// <summary>
    /// How wide a label's ink is, for the places a label that would run into its neighbour is dropped: the chart's
    /// twilight zones' names and hours, and the hours of <see cref="SessionTimelineRenderer"/>. All are placed by the
    /// night, not by a layout, so the engine has no node for the budget. And for the number at the legend's end, which decides
    /// how many names the row is built with.
    /// </summary>
    internal static int InkWidth<TSurface>(Renderer<TSurface> renderer, string label, string fontFamily, float fontSize)
        => (int)MathF.Ceiling(renderer.MeasureText(label.AsSpan(), fontFamily, fontSize).Width);

    /// <summary>Scales a nominal font size proportionally to the renderer height, never under the physical floor.</summary>
    private static float FontSize(int rendererH, float nominalAt800, float dpiScale)
        => Math.Max(MinFontDesign * dpiScale, nominalAt800 * rendererH / 800f);
}
