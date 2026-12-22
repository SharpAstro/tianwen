using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Paint-owning session timeline strip. Two Gantt-style variants share the bar + axis-tick + now-needle
/// idiom: the running session's phases are declared bars (<see cref="PhaseBars"/>) with the needle and the axis
/// <see cref="RenderPhaseTimeline{TSurface}"/> draws over them, and
/// <see cref="RenderTwilightTimeline{TSurface}"/> draws the pre-session civil/nautical/astronomical
/// twilight bands. Draws onto any <see cref="Renderer{TSurface}"/> (the same seam as
/// <see cref="AltitudeChartRenderer"/>); both used to be inlined in <see cref="LiveSessionTab{TSurface}"/>.
/// Each variant fills its own background.
/// </summary>
public static class SessionTimelineRenderer
{
    private static RGBAColor32 TimelineBg       => GuiTheme.Palette.ContentBg;
    private static RGBAColor32 TimelineTickColor => GuiTheme.Palette.SeparatorStrong;
    private static RGBAColor32 NowNeedleColor   => GuiTheme.SkyInk(0xcc);

    private const float BarHeight = 24f;

    // A bar shorter than this (design units) holds hardly a letter of its phase's name, and none is put on it.
    private const float LeastNamedBar = 40f;

    /// <summary>What a running session's strip covers: from its first phase to half an hour from now, ten minutes at the least.</summary>
    private static (DateTimeOffset Start, DateTimeOffset End, double Seconds) SpanOf(ImmutableArray<PhaseTimestamp> timeline, DateTimeOffset now)
    {
        var start = timeline[0].StartTime;
        var end = now + TimeSpan.FromMinutes(30);
        return (start, end, Math.Max((end - start).TotalSeconds, 600));
    }

    /// <summary>
    /// The phases a running session has been through on the strip's own ground, a bar each as long as it took. A bar carries its phase's name, which ends
    /// in an ellipsis where the bar is too short for it and is left out where hardly a letter would stand; the whole name, and when the phase ran, is its
    /// hover text. (The name was cut by its count of letters, which ran over the bars beside it.)
    /// </summary>
    public static Layout.Node PhaseBars(LiveSessionState state, DateTimeOffset now)
    {
        var timeline = state.PhaseTimeline;
        var (start, _, seconds) = SpanOf(timeline, now);
        var bars = new List<Layout.Node>(timeline.Length + 1);
        for (var i = 0; i < timeline.Length; i++)
        {
            var from = timeline[i].StartTime;
            var isLast = i + 1 == timeline.Length;
            var to = isLast ? now : timeline[i + 1].StartTime;
            if (to <= from) continue;

            var name = LiveSessionActions.PhaseLabel(timeline[i].Phase);
            var color = LiveSessionActions.PhaseColor(timeline[i].Phase);
            bars.Add(Layout.Builder.HStack(
                    Layout.Builder.Text(name, GuiTheme.Metrics.BaseFontSize * 0.8f, GuiTheme.InkOn(color), TextAlign.Center, TextAlign.Center)
                        .Stretch().CollapseBelow(LeastNamedBar))
                .PadX(2f).Bg(color).WStar((float)(to - from).TotalSeconds).HStar()
                .WithTooltip(isLast ? $"{name}, since {TimeOf(from)}" : $"{name}, {TimeOf(from)} to {TimeOf(to)}"));
        }
        bars.Add(Layout.Builder.Spacer().WStar((float)Math.Max(1, seconds - (now - start).TotalSeconds)));

        return Layout.Builder.VStack(Layout.Builder.HStack([.. bars]).RowH(BarHeight)).Pad(GuiTheme.Metrics.Padding).Bg(TimelineBg);

        string TimeOf(DateTimeOffset t) => t.ToOffset(state.SiteTimeZone).ToString("HH:mm");
    }

    /// <summary>What stands over a running session's <see cref="PhaseBars"/>: the now needle and the time axis under them.</summary>
    public static void RenderPhaseTimeline<TSurface>(
        Renderer<TSurface> renderer,
        RectF32 rect,
        LiveSessionState state,
        DateTimeOffset now,
        float dpiScale,
        string fontPath,
        float fontSize)
    {
        var timeline = state.PhaseTimeline;
        if (timeline.Length == 0)
        {
            FillRect(renderer, rect.X, rect.Y, rect.Width, rect.Height, TimelineBg);
            DrawText(renderer, "No timeline data", fontPath,
                rect.X, rect.Y, rect.Width, rect.Height,
                fontSize * 0.85f, GuiTheme.Palette.DimText, TextAlign.Center, TextAlign.Center);
            return;
        }

        var pad = GuiTheme.Metrics.Padding * dpiScale;
        var barH = BarHeight * dpiScale;
        var barY = rect.Y + pad;
        var axisY = barY + barH + 2 * dpiScale;
        var axisH = rect.Height - barH - pad * 2 - 2 * dpiScale;

        var (timeStart, sessionEnd, totalSeconds) = SpanOf(timeline, now);

        float TimeToX(DateTimeOffset t)
        {
            var frac = (float)((t - timeStart).TotalSeconds / totalSeconds);
            return rect.X + pad + frac * (rect.Width - pad * 2);
        }

        // The page's own ink: the needle stands where the last bar ends, half over the page, on which the sky's was white on white in Light.
        if (now >= timeStart && now <= sessionEnd)
        {
            RenderNeedle(renderer, TimeToX(now), barY, barH, dpiScale, GuiTheme.Palette.BodyText);
        }

        // Time axis ticks (adaptive interval)
        if (axisH > 4)
        {
            // Adaptive tick interval: 5min if range < 30min, 10min if < 2h, 30min otherwise
            var rangeMins = totalSeconds / 60.0;
            var tickMins = rangeMins < 30 ? 5 : rangeMins < 120 ? 10 : 30;
            RenderTimeAxis(renderer, new RectF32(rect.X + pad, axisY, rect.Width - pad * 2, axisH), timeStart, sessionEnd, tickMins, TimeToX,
                state.SiteTimeZone, dpiScale, fontPath, fontSize * 0.8f);
        }
    }

    /// <summary>The time now, over the bars alone and a little above them: run on over the axis, it went through the time under it.</summary>
    private static void RenderNeedle<TSurface>(Renderer<TSurface> renderer, float x, float barY, float barH, float dpiScale, RGBAColor32 color)
        => FillRect(renderer, x, barY - 2 * dpiScale, 2 * dpiScale, barH + 2 * dpiScale, color);

    /// <summary>
    /// The axis under a timeline's bars: a tick at every step, and its time under it. A time is centred on its tick but stays on the axis, which a tick
    /// near either end would take it off (the window cut the first and the last hour), and one with no room left beside the one before it is dropped.
    /// </summary>
    private static void RenderTimeAxis<TSurface>(Renderer<TSurface> renderer, RectF32 axis, DateTimeOffset start, DateTimeOffset end, int tickMinutes,
        Func<DateTimeOffset, float> timeToX, TimeSpan siteTimeZone, float dpiScale, string fontPath, float fontSize)
    {
        var tickStart = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, start.Minute / tickMinutes * tickMinutes, 0, start.Offset);
        var free = axis.X;
        for (var t = tickStart; t <= end; t = t.AddMinutes(tickMinutes))
        {
            if (t < start) continue;
            var tx = timeToX(t);
            if (tx < axis.X || tx > axis.X + axis.Width) continue;

            // A quarter of the axis: a time moved off its tick stands beside it, and a longer one read as a mark of the time's own.
            FillRect(renderer, tx, axis.Y, 1, axis.Height * 0.25f, TimelineTickColor);
            if (string.IsNullOrEmpty(fontPath)) continue;

            var time = t.ToOffset(siteTimeZone).ToString("HH:mm");
            var width = AltitudeChartRenderer.InkWidth(renderer, time, fontPath, fontSize);
            var x = Math.Clamp(tx - width / 2f, axis.X, Math.Max(axis.X, axis.X + axis.Width - width));
            if (x < free) continue;

            DrawText(renderer, time, fontPath, x, axis.Y + axis.Height * 0.4f, width, axis.Height * 0.6f,
                fontSize, GuiTheme.Palette.DimText, TextAlign.Center, TextAlign.Center);
            free = x + width + 6 * dpiScale;
        }
    }

    /// <summary>
    /// Preview-mode timeline: civil/nautical/astronomical twilight bands + now needle, so the user knows
    /// when astronomical dark arrives.
    /// </summary>
    public static void RenderTwilightTimeline<TSurface>(
        Renderer<TSurface> renderer,
        RectF32 rect,
        LiveSessionState state,
        DateTimeOffset now,
        float dpiScale,
        string fontPath,
        float fontSize)
    {
        FillRect(renderer, rect.X, rect.Y, rect.Width, rect.Height, TimelineBg);

        if (state.AstroDark == default)
        {
            // In a narrow tab the hint ends in an ellipsis rather than run past both edges.
            var hint = TextFit.TrimToWidth(renderer, "No twilight yet: it needs the site (Equipment tab, Set Site)", fontPath, null,
                fontSize * 0.85f, rect.Width, TextTrim.End);
            DrawText(renderer, hint, fontPath,
                rect.X, rect.Y, rect.Width, rect.Height,
                fontSize * 0.85f, GuiTheme.Palette.DimText, TextAlign.Center, TextAlign.Center);
            return;
        }

        var pad = GuiTheme.Metrics.Padding * dpiScale;
        var barH = BarHeight * dpiScale;

        // Time range: 15 min before civil set -> 15 min after civil rise
        var tStart = (state.CivilSet ?? state.AstroDark - TimeSpan.FromHours(1)) - TimeSpan.FromMinutes(15);
        var tEnd = (state.CivilRise ?? state.AstroTwilight + TimeSpan.FromHours(1)) + TimeSpan.FromMinutes(15);
        var totalSeconds = Math.Max((tEnd - tStart).TotalSeconds, 600);
        var barY = rect.Y + pad;

        float TimeToX(DateTimeOffset t) =>
            rect.X + pad + (float)((t - tStart).TotalSeconds / totalSeconds) * (rect.Width - pad * 2);

        // Twilight zone colors
        // The same sky ramp the altitude chart uses, so the two twilight depictions cannot drift.
        var civilColor = GuiTheme.SkyBand(0.26f).WithAlpha(0x88);
        var nautColor = GuiTheme.SkyBand(0.19f).WithAlpha(0x88);
        var astroColor = GuiTheme.SkyBand(0.13f).WithAlpha(0x88);
        var nightColor = GuiTheme.SkyBand(0.05f).WithAlpha(0xcc);

        // Fill the twilight bands
        if (state.CivilSet is { } cs)
        {
            FillRect(renderer, TimeToX(tStart), barY, TimeToX(cs) - TimeToX(tStart), barH, civilColor);
        }
        if (state.NauticalSet is { } ns)
        {
            var nsX = TimeToX(ns);
            var fromX = state.CivilSet is { } cs2 ? TimeToX(cs2) : TimeToX(tStart);
            FillRect(renderer, fromX, barY, nsX - fromX, barH, nautColor);
        }
        {
            var astroStartX = state.NauticalSet is { } ns2 ? TimeToX(ns2) : (state.CivilSet is { } cs3 ? TimeToX(cs3) : TimeToX(tStart));
            var darkX = TimeToX(state.AstroDark);
            FillRect(renderer, astroStartX, barY, darkX - astroStartX, barH, astroColor);
        }
        // Night (dark)
        {
            var darkX = TimeToX(state.AstroDark);
            var dawnX = TimeToX(state.AstroTwilight);
            FillRect(renderer, darkX, barY, dawnX - darkX, barH, nightColor);
        }
        // Dawn side: astro -> nautical -> civil (mirror)
        {
            var dawnX = TimeToX(state.AstroTwilight);
            var astroEndX = state.NauticalRise is { } nr ? TimeToX(nr) : (state.CivilRise is { } cr ? TimeToX(cr) : TimeToX(tEnd));
            FillRect(renderer, dawnX, barY, astroEndX - dawnX, barH, astroColor);
        }
        if (state.NauticalRise is { } nRise)
        {
            var nrX = TimeToX(nRise);
            var toX = state.CivilRise is { } cr2 ? TimeToX(cr2) : TimeToX(tEnd);
            FillRect(renderer, nrX, barY, toX - nrX, barH, nautColor);
        }
        if (state.CivilRise is { } cRise)
        {
            FillRect(renderer, TimeToX(cRise), barY, TimeToX(tEnd) - TimeToX(cRise), barH, civilColor);
        }

        // Now needle
        if (now >= tStart && now <= tEnd)
        {
            RenderNeedle(renderer, TimeToX(now), barY, barH, dpiScale, NowNeedleColor);
        }

        // Time axis ticks
        var axisY = barY + barH + 2;
        var axisH = rect.Height - barH - pad * 2 - 2;
        if (axisH > 4)
        {
            var rangeMins = totalSeconds / 60.0;
            RenderTimeAxis(renderer, new RectF32(rect.X + pad, axisY, rect.Width - pad * 2, axisH), tStart, tEnd, rangeMins < 120 ? 10 : 30, TimeToX,
                state.SiteTimeZone, dpiScale, fontPath, fontSize * 0.8f);
        }
    }

    // --- Drawing helpers (float -> RectInt wrappers, byte-identical to PixelWidgetBase's) ---

    private static void FillRect<TSurface>(Renderer<TSurface> renderer, float x, float y, float w, float h, RGBAColor32 color)
    {
        if (w <= 0 || h <= 0) return;
        renderer.FillRectangle(
            new RectInt(new PointInt((int)(x + w), (int)(y + h)), new PointInt((int)x, (int)y)),
            color);
    }

    private static void DrawText<TSurface>(Renderer<TSurface> renderer, ReadOnlySpan<char> text, string fontPath,
        float x, float y, float w, float h, float fontSize, RGBAColor32 color, TextAlign horizAlign, TextAlign vertAlign)
    {
        if (string.IsNullOrEmpty(fontPath)) return;
        renderer.DrawText(text, fontPath, fontSize, color,
            new RectInt(new PointInt((int)(x + w), (int)(y + h)), new PointInt((int)x, (int)y)),
            horizAlign, vertAlign);
    }
}
