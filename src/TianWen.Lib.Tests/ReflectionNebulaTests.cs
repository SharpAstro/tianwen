using Shouldly;
using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// M45's synthetic (<see cref="ReflectionNebulae"/>, <c>dataset degrade --reflection-nebulae</c>): a nebula lit by a star added
/// to a synthetic cell's level, so the truth keeps it, with the cell's giant standing at its centre in every draw
/// (<see cref="GiantStarDraw.Draw"/>'s <c>standAt</c>).
/// </summary>
[Collection("Imaging")]
public class ReflectionNebulaTests
{
    private const int Size = 256;

    private static float[][] Zero(int channels) => [.. Enumerable.Range(0, channels).Select(static _ => new float[Size * Size])];

    private static double RingMean(float[] plane, double cx, double cy, double r0, double r1)
    {
        var (sum, n) = (0.0, 0);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                if (r >= r0 && r < r1)
                {
                    (sum, n) = (sum + plane[(y * Size) + x], n + 1);
                }
            }
        }
        return n > 0 ? sum / n : double.NaN;
    }

    [Fact]
    public void ANebulaIsInEveryChannelInItsColourAndAtItsLevelFortyPixelsOut()
    {
        var level = Zero(3);
        double[] sigma = [2.0, 3.0, 4.0];
        var nebula = new ReflectionNebulae(1.0, []).AddTo(level, Size, sigma, null, null, new Random(11)).ShouldNotBeNull();

        nebula.X.ShouldBeInRange(GiantStarDraw.EdgeMarginPx, Size - GiantStarDraw.EdgeMarginPx);
        nebula.Y.ShouldBeInRange(GiantStarDraw.EdgeMarginPx, Size - GiantStarDraw.EdgeMarginPx);
        nebula.Colour[2].ShouldBe(1.0);
        nebula.Colour[0].ShouldBeInRange(ReflectionNebulae.MinRedOverBlue, ReflectionNebulae.MaxRedOverBlue);
        nebula.Colour[1].ShouldBeInRange(ReflectionNebulae.MinGreenOverBlue, ReflectionNebulae.MaxGreenOverBlue);
        // One texture under every channel: each pixel's red over blue, in noise sigma, is the colour drawn.
        for (var i = 0; i < Size * Size; i += 97)
        {
            (level[0][i] / sigma[0] / (level[2][i] / sigma[2])).ShouldBe(nebula.Colour[0], 1e-4);
            level[2][i].ShouldBeGreaterThan(0f);
        }
        // The texture's mean over the ring 40 px out is 1, so the blue ring stands at the level drawn, in blue's noise sigma
        // (within the illumination's own slope across the ring's 8 px).
        var ring = RingMean(level[2], nebula.X, nebula.Y, 36, 44) / sigma[2];
        ring.ShouldBe(nebula.LevelSigma, 0.1 * nebula.LevelSigma);
    }

    /// <summary>The mean of a pixel's step from the mean of its four neighbours <paramref name="reach"/> away, over the nebula there:
    /// how rough the nebula is at that size.</summary>
    private static double Roughness(float[] plane, int reach)
    {
        var (sum, n) = (0.0, 0);
        for (var y = reach; y < Size - reach; y++)
        {
            for (var x = reach; x < Size - reach; x++)
            {
                var i = (y * Size) + x;
                var around = (plane[i - reach] + plane[i + reach] + plane[i - (reach * Size)] + plane[i + (reach * Size)]) / 4.0;
                (sum, n) = (sum + (Math.Abs(plane[i] - around) / around), n + 1);
            }
        }
        return sum / n;
    }

    /// <summary>#2794: a nebula seen through the telescope loses its detail at a star's own size and keeps its shapes, its place,
    /// its colour and its level; every number of the stream is the one it was.</summary>
    [Fact]
    public void ANebulaSeenThroughThePsfLosesItsStarSizedDetailAndNothingElse()
    {
        double[] sigma = [2.0, 3.0, 4.0];
        (float[][] Level, ReflectionNebula Nebula, double Next) Draw(double? psf)
        {
            var level = Zero(3);
            var rng = new Random(11);
            var nebula = new ReflectionNebulae(1.0, []) { PsfFwhmPx = psf }.AddTo(level, Size, sigma, null, null, rng).ShouldNotBeNull();
            return (level, nebula, rng.NextDouble());
        }

        var sharp = Draw(null);
        var seen = Draw(3.0);

        (seen.Nebula with { Colour = sharp.Nebula.Colour }).ShouldBe(sharp.Nebula);
        seen.Nebula.Colour.ShouldBe(sharp.Nebula.Colour);
        seen.Next.ShouldBe(sharp.Next);
        RingMean(seen.Level[2], seen.Nebula.X, seen.Nebula.Y, 36, 44)
            .ShouldBe(RingMean(sharp.Level[2], sharp.Nebula.X, sharp.Nebula.Y, 36, 44), 0.02 * sharp.Nebula.LevelSigma * sigma[2]);
        // A 3 px star's blur takes most of what steps from pixel to pixel and next to nothing of what changes over 24 px.
        Roughness(seen.Level[2], 1).ShouldBeLessThan(0.5 * Roughness(sharp.Level[2], 1));
        Roughness(seen.Level[2], 24).ShouldBeGreaterThan(0.9 * Roughness(sharp.Level[2], 24));
    }

    /// <summary>The blur does not know the cell's edge: the texture goes on past it, so a row at the edge is as smooth as one in the
    /// middle, and a constant texture stays one.</summary>
    [Fact]
    public void TheBlurReachesTheCellsEdgeAsItDoesItsMiddle()
    {
        var small = ReflectionNebulae.Texture(96, (48, 48), 0.6, 0.4, 2.0, new Random(5), psfFwhmPx: 3.0);
        // The same field read over a wider square round the same centre: its inner part is the small one, up to the ring's scale.
        var wide = ReflectionNebulae.Texture(128, (64, 64), 0.6, 0.4, 2.0, new Random(5), psfFwhmPx: 3.0);
        for (var i = 0; i < 96; i++)
        {
            small[i].ShouldBe(wide[(16 * 128) + i + 16], 2e-3f * wide[(16 * 128) + i + 16]);
            small[(i * 96) + 95].ShouldBe(wide[((i + 16) * 128) + 111], 2e-3f * wide[((i + 16) * 128) + 111]);
        }
    }

    /// <summary>A width that is zero, negative or not a number is an unmeasured star: the light is the unblurred one, never NaN.</summary>
    [Theory]
    [InlineData(0.0)]
    [InlineData(-2.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void AWidthThatIsNotPositiveLeavesTheLightUnblurred(double fwhm)
    {
        var plain = ReflectionNebulae.Texture(64, (32, 32), 0.6, 0.4, 2.0, new Random(5));
        var given = ReflectionNebulae.Texture(64, (32, 32), 0.6, 0.4, 2.0, new Random(5), psfFwhmPx: fwhm);
        given.ShouldAllBe(static v => float.IsFinite(v));
        given.ShouldBe(plain);
    }

    /// <summary>In R15's context the square is wider than the tile and the blur is read there as in a cell drawn alone: the tile's
    /// own pixels agree with the whole-cell draw round the same centre.</summary>
    [Fact]
    public void ABlurredTextureInAContextHoldsTheTileAsACellDrawnAloneDoes()
    {
        const int tile = 96, draw = 128, offset = 16;
        var alone = ReflectionNebulae.Texture(tile, (48, 48), 0.6, 0.4, 2.0, new Random(5), psfFwhmPx: 3.0);
        var inContext = ReflectionNebulae.Texture(draw, (48, 48), 0.6, 0.4, 2.0, new Random(5), new TileInDraw(tile, offset, offset), psfFwhmPx: 3.0);
        inContext.ShouldAllBe(static v => float.IsFinite(v));
        for (var i = 0; i < tile; i += 5)
        {
            for (var j = 0; j < tile; j += 5)
            {
                var c = inContext[((j + offset) * draw) + i + offset];
                alone[(j * tile) + i].ShouldBe(c, 2e-3f * c);
            }
        }
    }

    [Fact]
    public void ANebulaNeverRaisesAPixelPastHalfItsClipAndItsRowSaysTheLevelDrawn()
    {
        // The same draw with no clip and with a clip it would pass: the second is the first scaled as a whole, under half the
        // clip everywhere, and its row's level is scaled with it.
        var free = Zero(3);
        double[] sigma = [1.0, 1.0, 1.0];
        var open = new ReflectionNebulae(1.0, []).AddTo(free, Size, sigma, null, null, new Random(11)).ShouldNotBeNull();
        var peak = free.Max(static p => p.Max());
        var level = Zero(3);
        ImmutableArray<double> clips = [peak, peak, peak];
        var held = new ReflectionNebulae(1.0, clips).AddTo(level, Size, sigma, null, null, new Random(11)).ShouldNotBeNull();
        level.ShouldAllBe(p => p.All(v => v <= ReflectionNebulae.MaxShareOfClip * peak * 1.0001));
        var fit = held.LevelSigma / open.LevelSigma;
        fit.ShouldBeLessThan(ReflectionNebulae.MaxShareOfClip + 1e-6);
        for (var i = 0; i < Size * Size; i += 101)
        {
            level[2][i].ShouldBe((float)(fit * free[2][i]), 1e-3f * peak);
        }
    }

    [Fact]
    public void TheIlluminationIsOneFortyPixelsOutAndFallsAsTheInverseSquarePastItsScale()
    {
        ReflectionNebulae.Illumination(ReflectionNebulae.ReferenceRadiusPx, 100).ShouldBe(1.0, 1e-12);
        (ReflectionNebulae.Illumination(4000, 100) / ReflectionNebulae.Illumination(8000, 100)).ShouldBe(4.0, 0.01);
        // Inside a wide scale the nebula is nearly flat (M45's: StarXTerminator leaves 20 to 17.5 sigma round Merope from 40 to 140 px).
        ReflectionNebulae.Illumination(140, 400).ShouldBeGreaterThan(0.89);
    }

    [Fact]
    public void ACellThatDrawsNoneIsTheCellAndACentreKeepsOffTheRingAndTheDiscs()
    {
        var level = Zero(1);
        new ReflectionNebulae(1e-12, []).AddTo(level, Size, [1.0], null, null, new Random(3)).ShouldBeNull();
        level[0].ShouldAllBe(v => v == 0f);

        var absent = new BitMatrix(Size, Size);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                absent[y, x] = true;
            }
        }
        new ReflectionNebulae(1.0, []).AddTo(level, Size, [1.0], absent, null, new Random(3)).ShouldBeNull();
        new ReflectionNebulae(1.0, []).AddTo(level, Size, [1.0], null, [(Size / 2.0, Size / 2.0, 2.0 * Size)], new Random(3)).ShouldBeNull();
        level[0].ShouldAllBe(v => v == 0f);

        // A disc that leaves room: the centre stands outside it.
        var nebula = new ReflectionNebulae(1.0, []).AddTo(level, Size, [1.0], null, [(0.0, 0.0, 150.0)], new Random(3)).ShouldNotBeNull();
        Math.Sqrt((nebula.X * nebula.X) + (nebula.Y * nebula.Y)).ShouldBeGreaterThanOrEqualTo(150.0);
    }

    [Fact]
    public void TheGiantStandsAtTheNebulasCentreInEveryDrawAndReadsTheStreamAsWithout()
    {
        float[][] below = [Enumerable.Repeat(0.05f, Size * Size).ToArray()];
        var rarely = new GiantStarDraw(1e-12);
        var a = new Random(5);
        var b = new Random(5);
        var star = rarely.Draw(a, Size, below, null, [1.0], [0.9], standAt: (100.0, 120.0)).ShouldNotBeNull("the nebula's star is held whatever the share");
        (star.X, star.Y).ShouldBe((100.0, 120.0));
        rarely.Draw(b, Size, below, null, [1.0], [0.9]).ShouldBeNull();
        a.NextDouble().ShouldBe(b.NextDouble(), "standing at the centre reads the stream as the plain draw does");

        // Ground over half the clip at the centre (a nebula too bright there) is still no place for a giant.
        float[][] bright = [Enumerable.Repeat(0.5f, Size * Size).ToArray()];
        new GiantStarDraw(1.0).Draw(new Random(5), Size, bright, null, [1.0], [0.9], standAt: (100.0, 120.0)).ShouldBeNull();
    }
}
