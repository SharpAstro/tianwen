using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;
using static TianWen.Lib.Tests.ClassicalStarRemoverTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// Burnt-out stars on a rough bright nebula (#2934). The noise that a source is weighed in is that nebula's own structure there, so a star as high as the photo
/// burns out may stand at a few tens of it, too few to be asked for a flat top. Theta2 Orionis A and B and Herschel 36 stood in the truth plates for it.
/// The star catalogue has them a good deal brighter than the photo shows them.
/// </summary>
public class ClassicalStarRemoverBrightNebulaTests(ITestOutputHelper output)
{
    [Fact(Timeout = 300_000)]
    public async Task AStarThatBurnsOutOnARoughBrightNebulaGoesAndAKnotByItStays()
    {
        // By the first stands a knot of the nebula, as the Hourglass by Herschel 36. The second's burnt top is 6 px in radius and lies on a steep bank, whose dark
        // side stands out the most: what is found of it is 4 px from its middle, as of Theta2 Orionis A, and it is taken where the catalogue has it.
        (double X, double Y) narrow = (250, 300), knot = (261, 302), wide = (700, 650), bank = (742, 650);
        const double KnotHigh = 0.35 * (Clip - Sky);
        var clouds = Clouds(narrow, 45, 70, seed: 5).Concat(Clouds(wide, 60, 120, seed: 6)).Where(c => Math.Pow(c.X - knot.X, 2) + Math.Pow(c.Y - knot.Y, 2) > 100).ToArray();
        var field = MakeField(1, blobs: clouds, flats: [(knot.X, knot.Y, KnotHigh, 6), (bank.X, bank.Y, 0.65 * (Clip - Sky), 45)],
            extra: [new Injected(narrow.X, narrow.Y, 12.0, true), new Injected(wide.X, wide.Y, 110.0, true)], clear: [narrow, knot, wide, bank]);
        var plate = await ClassicalStarRemover.BuildAsync(field.Image, ClassicalStarRemoverCatalogueTests.CatalogueOf(field), options: null, cancellationToken: TestContext.Current.CancellationToken);

        // The first in its middle and beside it, for further out the clouds are higher than its light. The second beside its top, which on a nebula so bright is
        // hardly higher than what it covers. A star's middle is where the light round its top is most alike on opposite sides, up to 2 px from the top's own: on
        // three photos of the store that leaves less than the top's own middle does, and in clouds as high as the star it is anywhere in those 2 px.
        const double Near = 2.5;
        foreach (var (name, at, rings) in new[] { ("narrow", narrow, new[] { (0.0, 3.0), (3.0, 6.0) }), ("wide", wide, [(6.0, 9.0)]) })
        {
            var near = plate.Stars.Where(s => Math.Abs(s.X - at.X) < 6 && Math.Abs(s.Y - at.Y) < 6).ToArray();
            output.WriteLine($"{name}: " + string.Join("; ", near.Select(static s => $"({s.X:F1}, {s.Y:F1}) {s.Outcome} {s.Model} burnt={s.Saturated} z={s.Significance:F1} height {s.Amplitude / Sigma:F0}")));
            near.ShouldContain(s => s.Outcome == StarFitOutcome.Subtracted && s.Saturated && Math.Abs(s.X - at.X) < Near && Math.Abs(s.Y - at.Y) < Near, $"the {name} star is known for a burnt-out one");
            foreach (var (from, to) in rings)
            {
                var (left, was) = (Off(plate.Plate, field, at, from, to), Off(field.Image, field, at, from, to));
                output.WriteLine($"  {from:F0} to {to:F0} px: {left:+0.0;-0.0} noises off the nebula, of the star's {was:F1}");
                Math.Abs(left).ShouldBeLessThan(0.4 * was, $"the {name} star's light, {from:F0} to {to:F0} px from it");
            }
        }
        plate.Stars.Where(s => Math.Abs(s.X - narrow.X) < Near && Math.Abs(s.Y - narrow.Y) < Near).Max(static s => s.Significance).ShouldBeLessThan(50f, "or it shows nothing that a flat top's own rule does not see");
        plate.Stars.Where(s => Math.Abs(s.X - wide.X) < 6 && Math.Abs(s.Y - wide.Y) < 6).ShouldContain(static s => s.Significance < 50f && s.Outcome == StarFitOutcome.Merged, "what was found of it beside its middle is a part of it");
        var kept = Off(plate.Plate, field, knot, 0.0, 5.0);
        output.WriteLine($"the knot: {kept:+0.0;-0.0} noises off, of its {KnotHigh / Sigma:F0}");
        Math.Abs(kept).ShouldBeLessThan(0.1 * KnotHigh / Sigma, "the knot stays");
    }

    /// <summary>
    /// A star whose own top would end 5 px from its middle, and a nebula burnt out from a column on. Alone it shows its edge, and on three sides at the nebula's
    /// edge, as Theta2 Orionis A does. Inside it, as the Trapezium's stars stand, it shows none, and what is burnt out there stays.
    /// </summary>
    [Theory]
    [InlineData(60, true)]
    [InlineData(28, true)]
    [InlineData(24, false)]
    [InlineData(0, false)]
    public void AStarInWhatItsNebulaBurntOutShowsNoEdgeOfItsOwn(int burntOutFrom, bool shows)
    {
        const int Side = 60, At = 30;
        var light = new float[Side * Side];
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                light[(y * Side) + x] = x >= burntOutFrom || Math.Pow(x - At, 2) + Math.Pow(y - At, 2) <= 25 ? 1f : 0.3f;
            }
        }
        ClassicalStarRemover.ShowsItsEdge(light, Side, PixelRect.FromLTRB(0, 0, Side, Side), At, At, ownTop: 5.0, level: 0.9).ShouldBe(shows);
    }

    /// <summary>
    /// A catalogued star in the middle of what a rough nebula burnt out itself, 9 px in radius, as the Trapezium's stars stand. The photo and the catalogue say
    /// that its top was cut off, but it shows no edge of its own, so the builder leaves the place as it is. Without that rule 105 of these 197 px were gone.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AStarInTheMiddleOfWhatItsNebulaBurntOutStaysWithIt()
    {
        (double X, double Y) at = (500, 300);
        var field = MakeField(1, blobs: Clouds(at, 60, 120, seed: 6), flats: [(at.X, at.Y, 2.0 * (Clip - Sky), 9)], extra: [new Injected(at.X, at.Y, 14.0, true)], clear: [at]);
        var plate = await ClassicalStarRemover.BuildAsync(field.Image, ClassicalStarRemoverCatalogueTests.CatalogueOf(field), options: null, cancellationToken: TestContext.Current.CancellationToken);

        var image = field.Image.GetChannelSpan(0);
        var starless = plate.Plate.GetChannelSpan(0);
        var (gone, of) = (0, 0);
        for (var y = (int)at.Y - 8; y <= at.Y + 8; y++)
        {
            for (var x = (int)at.X - 8; x <= at.X + 8; x++)
            {
                if (((x - at.X) * (x - at.X)) + ((y - at.Y) * (y - at.Y)) <= 64)
                {
                    of++;
                    gone += image[(y * Size) + x] - starless[(y * Size) + x] > 100 * Sigma ? 1 : 0;
                }
            }
        }
        output.WriteLine($"{gone} of {of} px are down by over 100 noises");
        gone.ShouldBeLessThan(of / 20, "what the nebula burnt out stays");
    }

    /// <summary>
    /// A burnt-out star on the steep side of a nebula's bright bank. A find on its flank, on the bank's dark side, is left for the star's own turn, so the star is
    /// taken once and at its middle. Taken where it was found, the flank stood in for the star: the star's own find came out as no fit.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task WhatIsFoundOnABurntOutStarsFlankIsLeftForTheStar()
    {
        (double X, double Y) at = (700, 650);
        var field = MakeField(1, blobs: Clouds(at, 60, 120, seed: 6), flats: [(at.X + 21, at.Y, 0.65 * (Clip - Sky), 30)], extra: [new Injected(at.X, at.Y, 40.0, true)], clear: [at]);
        var plate = await ClassicalStarRemover.BuildAsync(field.Image, ClassicalStarRemoverCatalogueTests.CatalogueOf(field), options: null, cancellationToken: TestContext.Current.CancellationToken);

        var burnt = plate.Stars.Where(s => s.Saturated && s.Outcome == StarFitOutcome.Subtracted && Math.Abs(s.X - at.X) < 14 && Math.Abs(s.Y - at.Y) < 14).ToArray();
        output.WriteLine("taken as burnt out: " + string.Join("; ", burnt.Select(s => $"({s.X - at.X:F1}, {s.Y - at.Y:F1}) z={s.Significance:F0} height {s.Amplitude / Sigma:F0}")));
        var star = burnt.ShouldHaveSingleItem("the star is taken once");
        Math.Abs(star.X - at.X).ShouldBeLessThan(1.0, "and at its middle");
        Math.Abs(star.Y - at.Y).ShouldBeLessThan(1.0, "and at its middle");
    }

    // What makes a nebula rough: small clouds, 100 to 300 noises high and two to three stars wide.
    private static (double X, double Y, double Peak, double Widths)[] Clouds((double X, double Y) about, double radius, int count, int seed)
    {
        var rng = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ =>
        {
            var (angle, far) = (2.0 * Math.PI * rng.NextDouble(), radius * Math.Sqrt(rng.NextDouble()));
            return (about.X + (far * Math.Cos(angle)), about.Y + (far * Math.Sin(angle)), (100.0 + (200.0 * rng.NextDouble())) * Sigma, 1.8 + (1.2 * rng.NextDouble()));
        })];
    }

    // How far an image is off the field without its stars, in a ring about a place, in noises.
    private static double Off(Image image, Field field, (double X, double Y) at, double from, double to)
    {
        var (sum, n) = (0.0, 0);
        var plane = image.GetChannelSpan(0);
        for (var y = (int)(at.Y - to); y <= at.Y + to; y++)
        {
            for (var x = (int)(at.X - to); x <= at.X + to; x++)
            {
                var d2 = ((x - at.X) * (x - at.X)) + ((y - at.Y) * (y - at.Y));
                if (d2 >= from * from && d2 < to * to)
                {
                    sum += plane[(y * Size) + x] - field.Truth[0][(y * Size) + x];
                    n++;
                }
            }
        }
        return sum / n / Sigma;
    }
}
