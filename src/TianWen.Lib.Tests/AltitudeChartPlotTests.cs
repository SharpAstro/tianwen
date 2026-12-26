using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What the altitude chart draws where, on a night as the app computes one: its altitudes begin and end inside the chart's hours, and a forecast hour stands at their start.</summary>
[Collection("UI")]
public class AltitudeChartPlotTests
{
    /// <summary>
    /// The shaded window of a pinned target ends at that target's curve. Drawn as if the altitudes went from the chart's first minute to its last, which are a
    /// quarter of an hour before and after them, it stood beside the curve: over it on one side of the night and short of it on the other.
    /// </summary>
    [Fact]
    public void APinnedTargetsWindowEndsAtItsCurve()
    {
        const int Targets = 5;
        var state = PlannerNight.Build(Targets);
        using var renderer = new PlotRecorder(1280, 800);
        AltitudeChartRenderer.Render(renderer, state, AppFace.Text, 0, 0, 1280, 800);
        renderer.Curves.Count.ShouldBe(Targets);

        // A window goes from one handoff to the next, in the order of the curves.
        var (start, end, plotX, _, plotW, _) = AltitudeChartRenderer.GetChartPlotLayout(state, 0, 0, 1280, 800);
        int[] handoffs = [.. state.HandoffSliders.Select(h => plotX + (int)Math.Round((h - start) / (end - start) * plotW))];
        var windows = renderer.Columns.Select(static c => c.UpperLeft).ToLookup(top => handoffs.Count(x => x <= top.X));
        windows.Count.ShouldBe(Targets);
        foreach (var (target, curve) in renderer.Curves.Index())
        {
            foreach (var top in windows[target])
            {
                var (left, right) = curve.Zip(curve.Skip(1)).First(p => p.First.X <= top.X && top.X <= p.Second.X);
                var along = right.X > left.X ? (top.X - left.X) / (right.X - left.X) : 0f;
                ((float)top.Y).ShouldBe(left.Y + along * (right.Y - left.Y), 2f, $"{PlannerNight.Names[target]} at {top.X} px");
            }
        }
    }

    /// <summary>
    /// Every word of the plot has a place of its own: in the plot, off the Moon's phase, off every other word, and over the shade on the hours that have passed.
    /// Each stands on an opaque ground, so a word under another, and a number of the scale under a word, is gone with no overlap left for the sweep to find.
    /// </summary>
    [Theory]
    [InlineData(1280, 800, 1f)]
    [InlineData(760, 520, 1f)]
    [InlineData(420, 700, 1f)]
    [InlineData(1920, 1200, 1.5f)]
    [InlineData(1140, 780, 1.5f)]
    [InlineData(1920, 1900, 1f)]
    public void EveryWordOfThePlotHasAPlaceOfItsOwn(int width, int height, float scale)
    {
        var state = PlannerNight.Build();
        var selected = PlannerNight.Names[state.SelectedTargetIndex];
        // The Moon highest where M42 and the Tarantula Nebula are.
        state.MoonPhaseEmoji = "\U0001F315";
        state.MoonAltitudeProfile = state.AltitudeProfiles.Single(p => p.Key.Name == selected).Value;

        using var words = new PlotRecorder((uint)width, (uint)height);
        AltitudeChartRenderer.DrawPlotWords(words, state, AppFace.Text, state.SelectedTargetIndex, 0, 0, width, height, scale);
        using var chart = new PlotRecorder((uint)width, (uint)height);
        AltitudeChartRenderer.Render(chart, state, AppFace.Text, 0, 0, width, height, state.SelectedTargetIndex, PlannerNight.Now, emojiFontPath: AppFace.Text, dpiScale: scale);

        words.Texts.ShouldContain(t => t.Text == selected);
        words.Fills.Count.ShouldBe(words.Texts.Count, "a ground for each word");
        var (_, _, plotX, plotY, plotW, plotH) = AltitudeChartRenderer.GetChartPlotLayout(state, 0, 0, width, height, scale);
        // The Moon's phase is as large as its letters are, which on a tall chart is more than the box it is centred in used to be.
        var (_, box, letters) = chart.Texts.Single(t => t.Text == state.MoonPhaseEmoji);
        var (midX, midY, half) = ((box.UpperLeft.X + box.LowerRight.X) / 2, (box.UpperLeft.Y + box.LowerRight.Y) / 2, (int)MathF.Ceiling(letters / 2f));
        var moon = new RectInt(new PointInt(midX + half, midY + half), new PointInt(midX - half, midY - half));
        List<RectInt> taken = [moon];
        var shade = chart.Fills.FindIndex(static f => f.Color == new RGBAColor32(0, 0, 0, 100));
        shade.ShouldBeGreaterThan(-1);
        foreach (var ((place, _), (text, _, _)) in words.Fills.Zip(words.Texts))
        {
            place.UpperLeft.X.ShouldBeGreaterThanOrEqualTo(plotX, text);
            place.UpperLeft.Y.ShouldBeGreaterThanOrEqualTo(plotY, text);
            place.LowerRight.X.ShouldBeLessThanOrEqualTo(plotX + plotW, text);
            place.LowerRight.Y.ShouldBeLessThanOrEqualTo(plotY + plotH, text);
            taken.ShouldNotContain(other => CommonArea(other, place) > 0, text);
            taken.Add(place);
            chart.Fills.FindIndex(f => f.Rect == place).ShouldBeGreaterThan(shade, text);
        }
    }

    private static long CommonArea(RectInt a, RectInt b)
        => Math.Max(0L, Math.Min(a.LowerRight.X, b.LowerRight.X) - Math.Max(a.UpperLeft.X, b.UpperLeft.X))
            * Math.Max(0L, Math.Min(a.LowerRight.Y, b.LowerRight.Y) - Math.Max(a.UpperLeft.Y, b.UpperLeft.Y));

    /// <summary>The hour under the pointer is lit on the forecast's band and no further: the first hour's light lay over the rows' names, left of the band.</summary>
    [Theory]
    [InlineData(0.002f)]
    [InlineData(0.998f)]
    public void TheHourUnderThePointerIsLitOnTheBandAlone(float along)
    {
        var state = PlannerNight.Build();
        using var renderer = new PlotRecorder(1280, 800);
        var (x, y, width, height) = AltitudeChartRenderer.GetWeatherBandLayout(state, 0, 0, 1280, 800).ShouldNotBeNull();

        AltitudeChartRenderer.DrawWeatherTooltip(renderer, state, AppFace.Text, (x + along * width, y + 2f), 0, 0, 1280, 800).ShouldNotBeNull();

        var lit = renderer.Fills[0].Rect;
        ((int)lit.Height).ShouldBe(height);
        lit.UpperLeft.X.ShouldBeGreaterThanOrEqualTo(x);
        lit.LowerRight.X.ShouldBeInRange(lit.UpperLeft.X + 1, x + width);
    }

    private sealed class PlotRecorder(uint width, uint height) : RgbaImageRenderer(width, height)
    {
        public List<RectInt> Columns { get; } = [];

        public List<(float X, float Y)[]> Curves { get; } = [];

        public List<(RectInt Rect, RGBAColor32 Color)> Fills { get; } = [];

        public List<(string Text, RectInt Box, float Size)> Texts { get; } = [];

        public override void FillRectangle(in RectInt rect, RGBAColor32 fillColor) => Fills.Add((rect, fillColor));

        public override void DrawText(ReadOnlySpan<char> text, string fontFamily, float fontSize, RGBAColor32 fontColor, in RectInt layout,
            TextAlign horizAlignment = TextAlign.Center, TextAlign vertAlignment = TextAlign.Near) => Texts.Add((text.ToString(), layout, fontSize));

        public override void FillRectangles(ReadOnlySpan<(RectInt Rect, RGBAColor32 Color)> rectangles)
        {
            foreach (var (rect, _) in rectangles)
            {
                Columns.Add(rect);
            }
        }

        public override void DrawPolyline(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color, int thickness = 1) => Curves.Add(points.ToArray());
    }
}
