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
