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

        var lit = renderer.Fills[0];
        ((int)lit.Height).ShouldBe(height);
        lit.UpperLeft.X.ShouldBeGreaterThanOrEqualTo(x);
        lit.LowerRight.X.ShouldBeInRange(lit.UpperLeft.X + 1, x + width);
    }

    private sealed class PlotRecorder(uint width, uint height) : RgbaImageRenderer(width, height)
    {
        public List<RectInt> Columns { get; } = [];

        public List<(float X, float Y)[]> Curves { get; } = [];

        public List<RectInt> Fills { get; } = [];

        public override void FillRectangle(in RectInt rect, RGBAColor32 fillColor) => Fills.Add(rect);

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
