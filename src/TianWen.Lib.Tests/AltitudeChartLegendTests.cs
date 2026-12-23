using System;
using System.Globalization;
using System.Linq;
using DIR.Lib;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The row under the altitude chart. A name used to be cut after eleven letters and ended in a full stop, and a target there was no room for was left out
/// without a word: of four pinned targets the row named three.
/// </summary>
[Collection("UI")]
public class AltitudeChartLegendTests
{
    [Theory]
    [InlineData(1280, 4, false, 1f)]
    [InlineData(1280, 4, true, 1f)]
    [InlineData(1280, 9, true, 1f)]
    [InlineData(720, 9, false, 1f)]
    [InlineData(1280, 4, true, 1.5f)]
    [InlineData(420, 4, false, 1f)]
    [InlineData(420, 4, true, 1f)]
    public void EveryTargetIsNamedOrCountedAndACutNameSaysSo(int width, int targets, bool weather, float scale)
    {
        const int height = 800;
        using var renderer = new WireframeRenderer((uint)width, height, paint: true);
        renderer.Begin();
        AltitudeChartRenderer.Render(renderer, PlannerNight.Build(targets, weather), AppFace.Text, 0, 0, width, height, dpiScale: scale);

        var row = renderer.Frame.Texts.Where(t => t.Box.Y > height - 40 * scale).OrderBy(static t => t.Ink.X).ToArray();
        var said = string.Join(" | ", row.Select(static t => t.Text));

        var named = row.Count(static t => PlannerNight.Names.Any(name => name == t.Text || (t.Text.EndsWith('\u2026') && name.StartsWith(t.Text[..^1].TrimEnd(), StringComparison.Ordinal))));
        var counted = row.Select(static t => t.Text).Where(static t => t.StartsWith('+')).Sum(static t => int.Parse(t[1..], CultureInfo.InvariantCulture));
        named.ShouldBeGreaterThan(0, said);
        (named + counted).ShouldBe(targets, said);

        // Each name stands beside a line in its curve's colour, which is what the row is there to say.
        var pixels = renderer.Surface.Pixels;
        string At(float x, float y) => Convert.ToHexString(pixels.AsSpan(((int)y * width + (int)x) * 4, 3));
        var lines = row.Take(named).Select(t => At(t.Box.X - 14 * scale, t.Box.Y + t.Box.Height / 2f)).ToArray();
        lines.ShouldNotContain(At(2, height - 2), said);
        lines.Distinct().Count().ShouldBe(named, said);

        // A target has the least room it was counted with, or its whole name: the gaps and the number at the end came out of that room.
        foreach (var cut in row.Take(named).Where(static t => t.Text.EndsWith('\u2026')))
        {
            (cut.Box.Width + 24 * scale).ShouldBeGreaterThanOrEqualTo(99 * scale, said);
        }

        // Beside each other and inside the chart, the weather source's credit at the end included.
        row[0].Ink.X.ShouldBeGreaterThan(0f, said);
        (row[^1].Ink.X + row[^1].Ink.Width).ShouldBeLessThanOrEqualTo(width, said);
        foreach (var (one, next) in row.Zip(row.Skip(1)))
        {
            (one.Ink.X + one.Ink.Width).ShouldBeLessThan(next.Ink.X, said);
        }
    }

    /// <summary>Where the row has the room, no name is cut: it stood in a sixth of the row however short its neighbours were.</summary>
    [Fact]
    public void ANameThereIsRoomForIsWhole()
    {
        using var renderer = new WireframeRenderer(1280, 800);
        renderer.Begin();
        AltitudeChartRenderer.Render(renderer, PlannerNight.Build(4), AppFace.Text, 0, 0, 1280, 800);

        var row = renderer.Frame.Texts.Where(static t => t.Box.Y > 760).Select(static t => t.Text).ToArray();
        foreach (var name in PlannerNight.Names[..4])
        {
            row.ShouldContain(name);
        }
    }
}
