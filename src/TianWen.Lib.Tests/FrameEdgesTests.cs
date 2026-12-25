using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;
using static TianWen.Lib.Tests.ClassicalStarRemoverTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where a part of a stack's frames ends: its last rows, brighter and several times as noisy as the photo beside them. Every peak of the noise there was a star to the
/// builder of the truth plates (<see cref="FrameEdges"/>, #2936). A step in the sky further in is <see cref="NebulaKnotsTests.AStepInAStacksFrameCountIsNoRowOfStars"/>'s.
/// </summary>
public class FrameEdgesTests(ITestOutputHelper output)
{
    // The drawn photo's data ends this far within it, and so many of its rows before that hold few frames.
    private const int End = Size - Ring, Rows = 4;

    [Theory(Timeout = 300_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ThePeaksOfTheNoiseInAPhotosLastRowsAreNoStars(bool isSide, bool hasCatalogue)
    {
        // Two stars in those rows, well over their noise: one that the catalogue has, and one that it lacks.
        (double Along, double Across) known = (300.3, End - 2.8), lacked = (640.6, End - 3.4);
        (double X, double Y) At((double Along, double Across) star) => isSide ? (star.Across, star.Along) : star;
        (double X, double Y)[] stars = [At(known), At(lacked)];
        var even = MakeField(1, extra: [.. stars.Select(static at => new Injected(at.X, at.Y, 90 * Sigma, false))], clear: stars);
        var light = even.Image.GetChannelSpan(0);
        var planes = new float[Size, Size];
        var rng = new Random(11);
        for (var i = 0; i < light.Length; i++)
        {
            var (y, x) = Math.DivRem(i, Size);
            var isLast = (isSide ? x : y) is var across && across >= End - Rows && across < End && light[i] > 0;
            var noise = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
            planes[y, x] = light[i] + (isLast ? (float)((3.0 + (5.0 * noise)) * Sigma) : 0f);
        }
        var field = even with { Image = new Image([planes], even.Image.BitDepth, even.Image.MaxValue, 0f, 0f, even.Image.ImageMeta) };
        var catalogue = hasCatalogue ? ClassicalStarRemoverCatalogueTests.CatalogueOf(field, lacks: [At(lacked)]) : null;
        var plate = await ClassicalStarRemover.BuildAsync(field.Image, catalogue, options: null, cancellationToken: TestContext.Current.CancellationToken);

        var last = plate.Stars.Where(s => (isSide ? s.X : s.Y) >= End - Rows - 1).ToArray();
        var drawn = last.Where(s => field.Stars.Any(d => Math.Abs(d.X - s.X) < 3 && Math.Abs(d.Y - s.Y) < 3)).ToArray();
        var taken = last.Except(drawn).Count(static s => s.Outcome == StarFitOutcome.Subtracted);
        output.WriteLine($"{last.Length} sources in the last rows, {drawn.Length} of them drawn stars; of the others {taken} were taken out");
        (last.Length - drawn.Length).ShouldBeGreaterThan(40, "with no peak of the noise found there this shows nothing");
        taken.ShouldBeLessThan((last.Length - drawn.Length) / 10);
        foreach (var (x, y) in stars)
        {
            output.WriteLine($"star at {x}, {y}: " + string.Join("; ", plate.Stars.Where(s => Math.Abs(s.X - x) < 4 && Math.Abs(s.Y - y) < 4).Select(static s => $"({s.X:F1}, {s.Y:F1}) {s.Outcome} z={s.Significance:F1} {s.Catalogue}")));
            plate.Stars.ShouldContain(s => Math.Abs(s.X - x) < 1 && Math.Abs(s.Y - y) < 1 && s.Outcome == StarFitOutcome.Subtracted, $"the star at {x}, {y}");
        }
    }

    /// <summary>
    /// The side of the rule that can lose stars: faint ones that it does ask. They lie beside a low step, on the side where it asks, where the rows are no
    /// noisier than the rest, and no catalogue speaks for them. Each stands out of its row and goes (#2936).
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AFaintStarThatStandsOutOfItsRowBesideAStepIsTakenOut()
    {
        const int Step = 960;
        const double High = 5.0, Faint = 12.0;
        (double X, double Y)[] stars = [(200.3, Step - 5.2), (420.6, Step - 4.4), (700.5, Step - 5.6), (860.4, Step - 4.8)];
        var even = MakeField(1, extra: [.. stars.Select(static at => new Injected(at.X, at.Y, Faint * Sigma, false))], clear: stars);
        var light = even.Image.GetChannelSpan(0).ToArray();
        var (planes, absent) = (new float[Size, Size], new BitMatrix(Size, Size));
        for (var i = 0; i < light.Length; i++)
        {
            var (y, x) = Math.DivRem(i, Size);
            absent[y, x] = !(light[i] > 0);
            light[i] -= y >= Step && light[i] > 0 ? (float)(High * Sigma) : 0f;
            planes[y, x] = light[i];
        }
        var image = new Image([planes], even.Image.BitDepth, even.Image.MaxValue, 0f, 0f, even.Image.ImageMeta);
        var plate = await ClassicalStarRemover.BuildAsync(image, cancellationToken: TestContext.Current.CancellationToken);

        foreach (var (x, y) in stars)
        {
            var found = plate.Stars.Where(s => Math.Abs(s.X - x) < 1.5 && Math.Abs(s.Y - y) < 1.5).ToArray();
            output.WriteLine($"star at {x}, {y}: " + string.Join("; ", found.Select(static s => $"({s.X:F1}, {s.Y:F1}) {s.Outcome} z={s.Significance:F1}")));
            var noises = FrameEdges.NoisesOverItsRow(light, Size, Size, absent, (int)Math.Round(x), (int)Math.Round(y), fwhm: 3.0);
            output.WriteLine($"{noises:F1} noises over its row");
            double.IsFinite(noises).ShouldBeTrue("a source that is not weighed against its row shows nothing");
            found.ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted && s.Significance <= 20f, $"the star at {x}, {y}");
        }
    }

    /// <summary>One bright pixel of a photo of plain noise, and how many noises of its row it stands over that row: only where a part of the frames ends near it.</summary>
    [Theory]
    [InlineData("in the open", 100, 60, false)]
    [InlineData("in the last row", 100, 119, true)]
    [InlineData("within reach of the end", 100, 111, true)]
    [InlineData("just out of reach", 100, 109, false)]
    [InlineData("in the first column", 0, 60, true)]
    [InlineData("beside a hole", 60, 40, false)]
    [InlineData("where the data ends", 100, 14, true)]
    [InlineData("on the upper side of a step", 160, 60, true)]
    [InlineData("on the lower side of a step", 176, 60, false)]
    [InlineData("on a ridge before a step", 163, 60, true)]
    [InlineData("between two steps", 160, 60, true)]
    [InlineData("on a slope", 160, 60, false)]
    [InlineData("on a steep slope", 160, 60, false)]
    public void ASourceIsWeighedAgainstItsRowOnlyWhereAPartOfTheFramesEnds(string where, int x, int y, bool isWeighed)
    {
        // 200 by 120 pixels; the first ten rows hold no data, and there is a hole of 5 by 5 pixels within ten of (60, 40). A step is four noises high and lies at
        // column 165; a slope falls by as much over 24 px, and a steep one, as in a bright nebula, by nearly three over every two.
        const int Width = 200, Height = 120;
        float GroundOf(int column) => where switch
        {
            "on the upper side of a step" or "on the lower side of a step" => column >= 165 ? -1.2f : 0f,
            "on a ridge before a step" => column >= 165 ? -1.2f : column >= 162 ? 0.8f : 0f,
            "between two steps" => column >= 165 ? -1.2f : column >= 156 ? 0f : 1.2f,
            "on a slope" => -1.2f * Math.Clamp((column - 153) / 24f, 0f, 1f),
            "on a steep slope" => -0.4f * column,
            _ => 0f,
        };
        var (light, absent, rng) = (new float[Width * Height], new BitMatrix(Height, Width), new Random(3));
        for (var i = 0; i < light.Length; i++)
        {
            var (row, column) = Math.DivRem(i, Width);
            light[i] = 200f + (float)rng.NextDouble() + GroundOf(column);
            absent[row, column] = row < 10 || (Math.Abs(row - 40) < 3 && Math.Abs(column - 66) < 3);
        }
        light[(y * Width) + x] += 30f;

        var noises = FrameEdges.NoisesOverItsRow(light, Width, Height, absent, x, y, fwhm: 2.4);
        output.WriteLine($"{where}: {noises:F1}");
        if (isWeighed)
        {
            noises.ShouldBeGreaterThan(20.0);
        }
        else
        {
            noises.ShouldBe(double.NaN);
        }
    }
}
