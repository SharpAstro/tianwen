using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The star catalogue's stars are put where the photo shows them (<see cref="CataloguePlaces"/>).</summary>
public class CataloguePlacesTests(ITestOutputHelper output)
{
    private const int Width = 4200, Height = 3100;
    private const double MatchPx = 3.0;

    // A photo's sources and the catalogue's stars, those that belong together at the same index of Shown and Stars. One source in five has no
    // star, one star in five shows nothing, and a source lies a tenth of a pixel or so off its star's place.
    private static (PointSource[] Found, List<FrameStar> Stars, List<(double X, double Y)> Shown) Sky(Func<double, double, (double X, double Y)> lens)
    {
        var rng = new Random(5);
        var (found, stars, shown) = (new List<PointSource>(), new List<FrameStar>(), new List<(double X, double Y)>());
        for (var k = 0; k < 2500; k++)
        {
            var (x, y, light) = (20 + rng.NextDouble() * (Width - 40), 20 + rng.NextDouble() * (Height - 40), 30.0 * Math.Pow(100.0, rng.NextDouble()));
            var (dx, dy) = lens(x, y);
            var (atX, atY, kind) = (x + dx + 0.3 * (rng.NextDouble() - 0.5), y + dy + 0.3 * (rng.NextDouble() - 0.5), k % 5);
            if (kind != 0)
            {
                stars.Add(new FrameStar((float)x, (float)y, (float)(20.0 - 2.5 * Math.Log10(light) + 0.6 * (rng.NextDouble() - 0.5))));
                shown.Add((atX, atY));
            }
            if (kind != 1)
            {
                found.Add(new PointSource((float)atX, (float)atY, (int)atX, (int)atY, (float)light, (float)light));
            }
        }
        return ([.. found], stars, shown);
    }

    // What a lens does that the plate solution knows nothing of: nothing at three fifths of the way to a corner, 7 px outward in the corner.
    private static (double X, double Y) Lens(double x, double y)
    {
        var (u, v, corner) = (x - Width / 2.0, y - Height / 2.0, Math.Sqrt(Width * Width + Height * Height) / 2.0);
        var part = (u * u + v * v) / (corner * corner);
        var stretch = 7.0 / corner * (part - 0.36) / 0.64;
        return (u * stretch, v * stretch);
    }

    private static double[] Off(IReadOnlyList<FrameStar> stars, List<(double X, double Y)> shown) =>
        [.. stars.Select((s, k) => Math.Sqrt((s.X - shown[k].X) * (s.X - shown[k].X) + (s.Y - shown[k].Y) * (s.Y - shown[k].Y)))];

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the Milky Way through a wide lens: some faint star is close to any place
    public void StarsTheLensPutElsewhereAreMovedToWhereThePhotoHasThem(bool crowded)
    {
        var (found, stars, shown) = Sky(Lens);
        FrameStar[] all = [.. stars, .. found.Where(_ => crowded).Select(static s => new FrameStar(s.X + 1f, s.Y - 0.5f, 21f))];

        var before = Off(stars, shown);
        var after = Off([.. CataloguePlaces.OnThePhoto(all, found, MatchPx).Take(stars.Count)], shown);

        output.WriteLine($"off by up to {before.Max():F1} px, {before.Count(static d => d > MatchPx)} of {before.Length} by more than a star is looked for within; moved, by up to {after.Max():F2} px");
        before.Count(static d => d > MatchPx).ShouldBeGreaterThan(before.Length / 20, "or it shows nothing");
        after.Max().ShouldBeLessThan(0.6);
    }

    [Fact]
    public void ASolutionThatIsRightMovesNothing()
    {
        var (found, stars, _) = Sky(static (_, _) => (0.0, 0.0));

        CataloguePlaces.OnThePhoto(stars, found, MatchPx).ShouldBeSameAs(stars);
    }

    [Fact]
    public void AnotherSkysStarsAreLeftWhereTheyAre()
    {
        var (found, stars, _) = Sky(Lens);
        List<FrameStar> mirrored = [.. stars.Select(static s => s with { X = Width - s.X })];

        CataloguePlaces.OnThePhoto(mirrored, found, MatchPx).ShouldBeSameAs(mirrored);
    }
}
