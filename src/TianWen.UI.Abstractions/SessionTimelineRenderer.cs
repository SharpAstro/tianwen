using System;
using System.Collections.Generic;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The session timeline strip: a bar for each stretch of the night, the time now over them and the hours under them. A running session's bars are
/// the phases it has been through; before one they are the twilights and the dark, so the user knows when it gets dark. The strip is one tree
/// (<see cref="Strip"/>). What a tree cannot say, the needle and the hours, <see cref="PaintPart{TSurface}"/> draws in the tree's own leaves, so the
/// bars and the times share one place and one scale. It draws onto any <see cref="Renderer{TSurface}"/> (the same seam as
/// <see cref="AltitudeChartRenderer"/>).
/// </summary>
public static class SessionTimelineRenderer
{
    private static RGBAColor32 TimelineBg        => GuiTheme.Palette.ContentBg;
    private static RGBAColor32 TimelineTickColor => GuiTheme.Palette.SeparatorStrong;

    private const float BarHeight = 24f;

    // A bar shorter than this (design units) holds hardly a letter of its phase's name, and none is put on it.
    private const float LeastNamedBar = 40f;

    // The leaves PaintPart draws in: over the bars, and under them.
    private const string NowPart = "timelineNow";
    private const string AxisPart = "timelineAxis";

    /// <summary>
    /// What the strip covers, ten minutes at the least: a running session from its first phase to half an hour from now, a night from a quarter of an hour
    /// before the evening's civil twilight ends to a quarter of an hour after the morning's begins.
    /// </summary>
    private static (DateTimeOffset Start, DateTimeOffset End) SpanOf(LiveSessionState state, DateTimeOffset now)
    {
        var margin = TimeSpan.FromMinutes(15);
        var (start, end) = state.IsRunning
            ? (state.PhaseTimeline[0].StartTime, now + TimeSpan.FromMinutes(30))
            : ((state.CivilSet ?? state.AstroDark - TimeSpan.FromHours(1)) - margin, (state.CivilRise ?? state.AstroTwilight + TimeSpan.FromHours(1)) + margin);
        var least = start + TimeSpan.FromMinutes(10);
        return (start, end > least ? end : least);
    }

    /// <summary>The strip as a tree, on its own ground: its bars, each as long as it takes and saying on hover what it is and when, and the leaves for the rest.</summary>
    public static Layout.Node Strip(LiveSessionState state, DateTimeOffset now)
    {
        if (state.IsRunning ? state.PhaseTimeline.Length == 0 : state.AstroDark == default)
        {
            var why = state.IsRunning ? "No timeline data" : "No twilight yet: it needs the site (Equipment tab, Set Site)";
            return Layout.Builder.Text(why, GuiTheme.Metrics.BaseFontSize * 0.85f, GuiTheme.Palette.DimText, TextAlign.Center, TextAlign.Center)
                .Stretch().Bg(TimelineBg).WithTooltip(why);
        }

        var (start, end) = SpanOf(state, now);
        var bars = state.IsRunning ? PhaseBars(state, now) : TwilightBars(state, start, end);
        if (state.IsRunning && end > now)
        {
            bars.Add(Layout.Builder.Spacer().WStar((float)(end - now).TotalSeconds));
        }

        return Layout.Builder.VStack(
                Layout.Builder.Overlay(Layout.Builder.HStack([.. bars]), Layout.Builder.Fill(key: NowPart)).RowH(BarHeight),
                Layout.Builder.Fill(key: AxisPart).Stretch())
            .WithGap(2f).Pad(GuiTheme.Metrics.Padding).Bg(TimelineBg);
    }

    /// <summary>
    /// The phases a running session has been through. A bar carries its phase's name, which ends in an ellipsis where the bar is too short for it and is
    /// left out where hardly a letter would stand. (The name was cut by its count of letters, which ran over the bars beside it.)
    /// </summary>
    private static List<Layout.Node> PhaseBars(LiveSessionState state, DateTimeOffset now)
    {
        var timeline = state.PhaseTimeline;
        var bars = new List<Layout.Node>(timeline.Length + 1);
        for (var i = 0; i < timeline.Length; i++)
        {
            var from = timeline[i].StartTime;
            var isLast = i + 1 == timeline.Length;
            var to = isLast ? now : timeline[i + 1].StartTime;
            if (to <= from) continue;

            var name = LiveSessionActions.PhaseLabel(timeline[i].Phase);
            var color = LiveSessionActions.PhaseColor(timeline[i].Phase);
            bars.Add(Bar(
                Layout.Builder.HStack(
                        Layout.Builder.Text(name, GuiTheme.Metrics.BaseFontSize * 0.8f, GuiTheme.InkOn(color), TextAlign.Center, TextAlign.Center)
                            .Stretch().CollapseBelow(LeastNamedBar))
                    .PadX(2f),
                color, from, to, isLast ? $"{name}, since {TimeOf(state, from)}" : $"{name}, {TimeOf(state, from)} to {TimeOf(state, to)}"));
        }
        return bars;
    }

    /// <summary>
    /// The evening's twilights, the night and the morning's, in the altitude chart's own sky ramp, so the two depictions cannot drift. The night is what the
    /// run images in and is called what the chart calls it: far from the equator in summer it is no astronomical dark.
    /// </summary>
    private static List<Layout.Node> TwilightBars(LiveSessionState state, DateTimeOffset start, DateTimeOffset end)
    {
        var (civil, nautical, astronomical) = (Sky(0.26f, 0x88), Sky(0.19f, 0x88), Sky(0.13f, 0x88));
        var bars = new List<Layout.Node>(7);
        var from = start;

        Until(state.CivilSet, "Civil twilight", civil);
        Until(state.NauticalSet, "Nautical twilight", nautical);
        Until(state.AstroDark, "Astronomical twilight", astronomical);
        Until(state.AstroTwilight, "Night", Sky(0.05f, 0xcc));
        Until(state.NauticalRise ?? state.CivilRise ?? end, "Astronomical twilight", astronomical);
        Until(state.CivilRise ?? end, "Nautical twilight", nautical);
        Until(end, "Civil twilight", civil);
        return bars;

        static RGBAColor32 Sky(float t, byte alpha) => GuiTheme.SkyBand(t).WithAlpha(alpha);

        // A twilight the sky does not reach that night has no time, and the next one takes its place.
        void Until(DateTimeOffset? time, string name, RGBAColor32 color)
        {
            if (time is { } to && to > from)
            {
                bars.Add(Bar(Layout.Builder.Spacer(), color, from, to, $"{name}, {TimeOf(state, from)} to {TimeOf(state, to)}"));
                from = to;
            }
        }
    }

    private static Layout.Node Bar(Layout.Node content, RGBAColor32 color, DateTimeOffset from, DateTimeOffset to, string hover)
        => content.Bg(color).WStar((float)(to - from).TotalSeconds).HStar().WithTooltip(hover);

    private static string TimeOf(LiveSessionState state, DateTimeOffset time) => time.ToOffset(state.SiteTimeZone).ToString("HH:mm");

    /// <summary>What <see cref="Strip"/> leaves to draw, in the leaf it was arranged in: the time now over the bars, and the hours under them.</summary>
    public static void PaintPart<TSurface>(
        Renderer<TSurface> renderer,
        Layout.Content.Fill part,
        RectF32 rect,
        LiveSessionState state,
        DateTimeOffset now,
        float dpiScale,
        string fontPath,
        float fontSize)
    {
        var (start, end) = SpanOf(state, now);
        float TimeToX(DateTimeOffset t) => rect.X + (float)((t - start) / (end - start)) * rect.Width;

        if (part.Key is NowPart && now >= start && now <= end)
        {
            // Over the bars alone and a little above them: run on over the axis, it went through the time under it. A running session's stands where the last
            // bar ends, half over the page, so it has the page's ink: the sky's was white on white there in Light.
            FillRect(renderer, TimeToX(now), rect.Y - 2 * dpiScale, 2 * dpiScale, rect.Height + 2 * dpiScale,
                state.IsRunning ? GuiTheme.Palette.BodyText : GuiTheme.SkyInk(0xcc));
        }
        else if (part.Key is AxisPart && rect.Height > 4)
        {
            RenderTimeAxis(renderer, rect, start, end, TimeToX, state.SiteTimeZone, dpiScale, fontPath, fontSize * 0.8f);
        }
    }

    /// <summary>
    /// The axis under the bars: a tick at every step, and its time under it. A time is centred on its tick but stays on the axis, which a tick near
    /// either end would take it off (the window cut the first and the last hour), and one with no room left beside the one before it is dropped.
    /// </summary>
    private static void RenderTimeAxis<TSurface>(Renderer<TSurface> renderer, RectF32 axis, DateTimeOffset start, DateTimeOffset end,
        Func<DateTimeOffset, float> timeToX, TimeSpan siteTimeZone, float dpiScale, string fontPath, float fontSize)
    {
        // Adaptive tick interval: 5 min if the strip covers < 30 min, 10 min if < 2 h, 30 min otherwise
        var minutes = (end - start).TotalMinutes;
        var tickMinutes = minutes < 30 ? 5 : minutes < 120 ? 10 : 30;
        var tickStart = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, start.Minute / tickMinutes * tickMinutes, 0, start.Offset);
        var free = axis.X;
        for (var t = tickStart; t <= end; t = t.AddMinutes(tickMinutes))
        {
            if (t < start) continue;
            var tx = timeToX(t);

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
