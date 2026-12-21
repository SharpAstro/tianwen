using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2739: the V a real star of a clipped top size has on a session (<see cref="ClippedTopMagnitude"/>): one top measure that reads a
/// real star's and a drawn giant's, the match of the plate catalogue's saturated stars to the scene, the per-session line, and the
/// fallback that is never the virtual flux.
/// </summary>
[Collection("Imaging")]
public class ClippedTopMagnitudeTests
{
    private const float Clip = 1f;
    private const float Sky = 0.05f;

    /// <summary>A plane of sky with clipped Moffat stars at (<c>x</c>, 150) whose flat tops have the given radii: a Moffat of
    /// alpha 3 and beta 2.5 scaled so it reaches the clip exactly at the radius, and held there.</summary>
    private static float[][] ClippedRow(int width, int height, IReadOnlyList<(double X, double Y, double Top)> stars)
    {
        var plane = Enumerable.Repeat(Sky, width * height).ToArray();
        foreach (var (sx, sy, top) in stars)
        {
            const double alpha = 3.0, beta = 2.5;
            var amplitude = (Clip - Sky) * Math.Pow(1.0 + (top * top / (alpha * alpha)), beta);
            for (var y = Math.Max(0, (int)sy - 70); y < Math.Min(height, (int)sy + 70); y++)
            {
                for (var x = Math.Max(0, (int)sx - 70); x < Math.Min(width, (int)sx + 70); x++)
                {
                    var r2 = ((x - sx) * (x - sx)) + ((y - sy) * (y - sy));
                    plane[(y * width) + x] = Math.Min(Clip, plane[(y * width) + x] + (float)(amplitude * Math.Pow(1.0 + (r2 / (alpha * alpha)), -beta)));
                }
            }
        }
        return [plane];
    }

    private static FittedStar Plate(double x, double y, bool saturated = true, StarFitOutcome outcome = StarFitOutcome.Subtracted)
        => new((float)x, (float)y, 50f, 1f, 1f, Sky, 0.01f, outcome, saturated, false, 1f, 0f, false, 0f);

    private static readonly double[] Tops = [3, 4, 5, 6, 7, 8, 10, 12, 14, 16, 18, 20];

    private const double TrueA = 10.0, TrueB = -8.0;
    private const int Width = 1400, Height = 300;

    private static (float[][] Planes, ImmutableArray<FittedStar> Plate, ImmutableArray<FrameStar> Scene) Field(bool lonely = false)
    {
        var placed = Tops.Select((top, i) => (X: 100.0 + (i * 100.0), Y: 150.0, Top: top)).ToArray();
        var drawn = lonely ? placed.Append((X: 1300.0, Y: 150.0, Top: 9.0)).ToArray() : placed;
        var planes = ClippedRow(Width, Height, drawn);
        var plate = drawn.Select(p => Plate(p.X, p.Y)).ToList();
        var scene = placed.Select(p => new FrameStar((float)p.X + 0.5f, (float)p.Y - 0.5f, (float)(TrueA + (TrueB * Math.Log10(p.Top))))).ToList();
        return (planes, [.. plate], [.. scene]);
    }

    /// <summary>A session's largest top is its biggest saturated first-pass star's, read as one top is read: an unsaturated row, a
    /// second pass or a Knot row (a burnt nebula core) on the biggest star counts for nothing, and a session with no saturated star
    /// has none.</summary>
    [Fact]
    public void ASessionsLargestTopIsItsBiggestSaturatedStars()
    {
        var (planes, plate, _) = Field();
        ClippedTopMagnitude.LargestTopPx(planes, Width, Height, plate).ShouldNotBeNull().ShouldBe(20.0, 1.0);
        var biggest = plate.Single(static s => s.X > 1150);
        ClippedTopMagnitude.LargestTopPx(planes, Width, Height, [.. plate.Select(s => s == biggest ? s with { Saturated = false } : s)])
            .ShouldNotBeNull().ShouldBe(18.0, 1.0, "the 20 px star unsaturated in the catalogue");
        ClippedTopMagnitude.LargestTopPx(planes, Width, Height, [.. plate.Select(s => s == biggest ? s with { SecondPass = true } : s)])
            .ShouldNotBeNull().ShouldBe(18.0, 1.0, "a second-pass row is no star of its own");
        ClippedTopMagnitude.LargestTopPx(planes, Width, Height, [.. plate.Select(s => s == biggest ? s with { Outcome = StarFitOutcome.Knot } : s)])
            .ShouldNotBeNull().ShouldBe(18.0, 1.0, "a Knot row's plateau is a nebula's, not a star's top");
        ClippedTopMagnitude.LargestTopPx(planes, Width, Height, [.. plate.Select(static s => s with { Saturated = false })]).ShouldBeNull();
    }

    [Theory]
    [InlineData(6.0)]
    [InlineData(8.0)]
    [InlineData(12.0)]
    [InlineData(17.0)]
    [InlineData(24.0)]
    public void TheMeasureReadsAClippedTopWithinAPixel(double top)
    {
        var planes = ClippedRow(500, 400, [(250.0, 200.0, top)]);
        ClippedTopMagnitude.TopRadiusPx(planes, 500, 400, 250.0, 200.0).ShouldNotBeNull().ShouldBe(top, 1.0);
    }

    [Theory]
    [InlineData(1, 6.0)]
    [InlineData(2, 12.0)]
    [InlineData(3, 24.0)]
    public void TheMeasureReadsADrawnGiantsTopOnARenderedTileWithinAPixel(int seed, double top)
    {
        const int Size = 512;
        var below = Enumerable.Range(0, 3).Select(static _ => Enumerable.Repeat(Sky, Size * Size).ToArray()).ToArray();
        ImmutableArray<double> clips = [0.9, 0.85, 0.95];
        var giant = new GiantStarDraw(1.0, top, top).Draw(new Random(seed), Size, below, null, [0.4, 1.0, 0.7], clips, standAt: (256.0, 256.0)).ShouldNotBeNull();
        giant.TopPx.ShouldNotBeNull().ShouldBe(top, 1e-9, "a giant carries its designed top");
        var render = StarInjection.Render(below, Size, Size, null, [giant], [1e-9, 1e-9, 1e-9], new Random(5));
        ClippedTopMagnitude.TopRadiusPx(render.Planes, Size, Size, giant.X, giant.Y).ShouldNotBeNull().ShouldBe(top, 1.0);
    }

    [Fact]
    public void TheMeasureLeavesOutAStarNearTheEdgeOrWithNoCoreOverItsSky()
    {
        var planes = ClippedRow(500, 400, [(250.0, 200.0, 8.0)]);
        ClippedTopMagnitude.TopRadiusPx(planes, 500, 400, 20.0, 200.0).ShouldBeNull("inside the window of the edge");
        ClippedTopMagnitude.TopRadiusPx(planes, 500, 400, 100.0, 100.0).ShouldBeNull("flat sky, no core");
    }

    [Fact]
    public void AKnownRelationIsRecoveredFromDrawnStarsMatchedToTheirScene()
    {
        var (planes, plate, scene) = Field();
        var pairs = ClippedTopMagnitude.Match(planes, Width, Height, plate, scene);
        pairs.Length.ShouldBe(Tops.Length);
        var relation = ClippedTopMagnitude.Fit(pairs);
        relation.FromFallback.ShouldBeFalse(relation.Why);
        relation.Stars.ShouldBe(Tops.Length);
        relation.B.ShouldBe(TrueB, 0.6);
        relation.A.ShouldBe(TrueA, 0.5);
        foreach (var top in new[] { 8.0, 12.0, 17.0, 24.0 })
        {
            relation.VAt(top).ShouldBe(TrueA + (TrueB * Math.Log10(top)), 0.3);
        }
        relation.Scatter.ShouldBeLessThan(0.3);
        relation.Describe().ShouldContain("12 stars");
    }

    [Fact]
    public void ASaturatedStarWithNoSceneEntryNearItIsLeftOutAndTheBrighterOfTwoIsTaken()
    {
        var (planes, plate, scene) = Field(lonely: true);
        plate.Length.ShouldBe(Tops.Length + 1);
        // A fainter entry beside the first star: the brighter V is taken.
        var withNeighbour = scene.Add(new FrameStar(scene[0].X + 2f, scene[0].Y, scene[0].Magnitude + 3f));
        var pairs = ClippedTopMagnitude.Match(planes, Width, Height, plate, withNeighbour);
        pairs.Length.ShouldBe(Tops.Length, "the star the catalogue lists nothing near is left out");
        pairs[0].V.ShouldBe(scene[0].Magnitude, 1e-4, "the brighter V where two lie near");
        // Unsaturated and unsubtracted stars never enter.
        var other = plate.Add(Plate(pairs[0].X, pairs[0].Y, saturated: false)).Add(Plate(pairs[0].X, pairs[0].Y, outcome: StarFitOutcome.Knot));
        ClippedTopMagnitude.Match(planes, Width, Height, other, scene).Length.ShouldBe(Tops.Length);
    }

    [Fact]
    public void WithTooFewStarsTheFallbackTakesThePooledSlopeAndTheFewStarsIntercept()
    {
        var (planes, plate, scene) = Field();
        var few = ClippedTopMagnitude.Match(planes, Width, Height, plate[..3], scene);
        few.Length.ShouldBe(3);
        var relation = ClippedTopMagnitude.Fit(few);
        relation.FromFallback.ShouldBeTrue();
        relation.Why.ShouldNotBeNullOrEmpty();
        relation.B.ShouldBe(ClippedTopMagnitude.PooledSlope, 1e-9);
        relation.Stars.ShouldBe(3);
        foreach (var pair in few)
        {
            relation.VAt(pair.TopPx).ShouldBe(pair.V, 0.6);
        }
        relation.Describe().ShouldContain("fallback");
    }

    [Fact]
    public void WithNoStarAtAllTheFallbackIsTheTabulatedLineAndNeverNaNNorTheVirtualFlux()
    {
        var relation = ClippedTopMagnitude.Fit([]);
        relation.FromFallback.ShouldBeTrue();
        relation.Stars.ShouldBe(0);
        relation.B.ShouldBe(ClippedTopMagnitude.PooledSlope, 1e-9);
        relation.VAt(12.0).ShouldBe(ClippedTopMagnitude.DefaultVAt12Px, 1e-9);
        // A real star of these tops is V -1 to 5; a giant's unclipped light would put it far brighter.
        foreach (var top in new[] { 8.0, 12.0, 17.0, 24.0 })
        {
            relation.VAt(top).ShouldBeInRange(-2.0, 6.0);
        }
        relation.VAt(24.0).ShouldBeLessThan(relation.VAt(8.0), "a bigger top is a brighter star");
    }

    [Fact]
    public void ASlopeThatIsNotNegativeOrTopsThatDoNotSpreadTakeTheFallback()
    {
        var rising = Tops.Select((t, i) => new ClippedTopMagnitude.Pair(i, 0, t, 2.0 + (3.0 * Math.Log10(t)))).ToImmutableArray();
        ClippedTopMagnitude.Fit(rising).FromFallback.ShouldBeTrue();
        var narrow = Enumerable.Range(0, 20).Select(i => new ClippedTopMagnitude.Pair(i, 0, 8.0 + (0.05 * i), 3.0)).ToImmutableArray();
        ClippedTopMagnitude.Fit(narrow).Why.ShouldContain("span");
    }
}
