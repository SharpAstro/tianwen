using Shouldly;
using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// R14's synthetic galaxies (<see cref="SyntheticGalaxies"/>, <c>dataset degrade --synthetic-galaxies</c>): a galaxy with
/// structure added to a synthetic cell's level, so the truth keeps it whole, its knots only on its arms.
/// </summary>
[Collection("Imaging")]
public class SyntheticGalaxyTests
{
    private const int Size = 256;
    private const double Psf = 2.5;
    private static readonly ImmutableArray<double> Body = [1.0, 0.8, 0.5];
    private static readonly ImmutableArray<double> KnotColour = [0.5, 0.8, 1.0];

    private static float[][] Zero(int channels) => [.. Enumerable.Range(0, channels).Select(static _ => new float[Size * Size])];

    private static SyntheticGalaxies Galaxies(double share = 1.0, ImmutableArray<double> ceilings = default)
        => new(share, Psf, [Body], [KnotColour], ceilings);

    [Fact]
    public void AGalaxysCentreStandsAtItsDrawnSigmaAndEveryPixelIsItsProfileInItsColours()
    {
        double[] sigma = [2.0, 3.0, 4.0];
        for (var seed = 1; seed <= 30; seed++)
        {
            var level = Zero(3);
            var g = Galaxies().AddTo(level, Size, sigma, new Random(seed)).ShouldNotBeNull();

            g.DiameterPx.ShouldBeInRange(SyntheticGalaxies.MinDiameterPx, SyntheticGalaxies.MaxDiameterPx);
            g.DiscScalePx.ShouldBe(g.DiameterPx * SyntheticGalaxies.ScaleOfDiameter, 1e-9);
            g.AxisRatio.ShouldBeInRange(SyntheticGalaxies.MinAxisRatio, 1.0);
            g.NucleusFwhmPx.ShouldBeInRange(SyntheticGalaxies.MinNucleusWidths * Psf - 1e-9, SyntheticGalaxies.MaxNucleusWidths * Psf + 1e-9);
            g.Arms.ShouldBeGreaterThanOrEqualTo(2);
            g.X.ShouldBeInRange(SyntheticGalaxies.RimPx, Size - SyntheticGalaxies.RimPx);
            g.Y.ShouldBeInRange(SyntheticGalaxies.RimPx, Size - SyntheticGalaxies.RimPx);
            g.Capped.ShouldBeFalse("no ceiling was given");

            // The body is 1 at the centre in profile units, and the channel the body stands highest in against its noise
            // (red: 1.0 / 2 over 0.8 / 3 and 0.5 / 4) holds the drawn sigma there.
            SyntheticGalaxies.Parts(g, g.X, g.Y).Body.ShouldBe(1.0, 1e-9);
            g.Peak[0].ShouldBe(g.DrawnSigma * sigma[0], 1e-9 * g.DrawnSigma);
            for (var c = 0; c < 3; c++)
            {
                g.Peak[c].ShouldBe(g.Peak[0] * Body[c], 1e-9 * g.Peak[0]);
            }

            // Every pixel is the profile's parts in their colours: the body in the body's, the knots in theirs, the arms between.
            for (var i = seed; i < Size * Size; i += 211)
            {
                var (x, y) = (i % Size, i / Size);
                var (body, arms, knots) = SyntheticGalaxies.Parts(g, x, y);
                for (var c = 0; c < 3; c++)
                {
                    var expected = (g.Peak[0] / Body[0]) * ((Body[c] * body) + (0.5 * (Body[c] + KnotColour[c]) * arms) + (KnotColour[c] * knots));
                    ((double)level[c][i]).ShouldBe(expected, 1e-5 * g.Peak[0] + 1e-9);
                }
            }
        }
    }

    [Fact]
    public void AGalaxyEndsAtItsReachAndItsProfileFallsFromTheNucleusOutward()
    {
        for (var seed = 1; seed <= 30; seed++)
        {
            var g = Galaxies().AddTo(Zero(1), Size, [1.0], new Random(seed)).ShouldNotBeNull();
            var reach = SyntheticGalaxies.ReachPx(g);
            reach.ShouldBe(SyntheticGalaxies.TaperToScales * g.DiscScalePx, 1e-9);
            // Past the reach in the cell, the galaxy's own plane is past it too: no body and no arms (its knots stand inside).
            foreach (var (dx, dy) in new[] { (1.0, 0.0), (0.0, 1.0), (0.6, 0.8), (-0.8, 0.6) })
            {
                var (body, arms, knots) = SyntheticGalaxies.Parts(g, g.X + (dx * (reach + 1)), g.Y + (dy * (reach + 1)));
                body.ShouldBe(0.0);
                arms.ShouldBe(0.0);
                knots.ShouldBeLessThan(1e-6);
            }
            // The nucleus is the brightest of the body: half its width out along the major axis the body has fallen.
            var (sin, cos) = Math.SinCos(g.AngleRad);
            var half = 0.5 * g.NucleusFwhmPx;
            SyntheticGalaxies.Parts(g, g.X + (half * cos), g.Y + (half * sin)).Body.ShouldBeLessThan(1.0);
        }
    }

    [Fact]
    public void EveryKnotStandsOnAnArmsRidgeInsideTheDiscAndIsAKnotsWidth()
    {
        var knots = 0;
        for (var seed = 1; seed <= 40; seed++)
        {
            var g = Galaxies().AddTo(Zero(3), Size, [1.0, 1.0, 1.0], new Random(seed)).ShouldNotBeNull();
            foreach (var k in g.Knots)
            {
                knots++;
                SyntheticGalaxies.ArmStrength(g, k.X, k.Y).ShouldBeGreaterThanOrEqualTo(SyntheticGalaxies.KnotOnRidge, $"seed {seed}: a knot stands on its arm's ridge");
                SyntheticGalaxies.Parts(g, k.X, k.Y).Arms.ShouldBeGreaterThan(0.0, $"seed {seed}: the arm is there under the knot");
                k.FwhmPx.ShouldBeGreaterThanOrEqualTo(SyntheticGalaxies.MinKnotWidths * Psf - 1e-9);
                k.FwhmPx.ShouldBeLessThanOrEqualTo(Math.Min(SyntheticGalaxies.MaxKnotWidths * Psf, SyntheticGalaxies.MaxKnotOfScale * g.DiscScalePx) + 1e-9);
                k.Level.ShouldBeGreaterThan(0.0);
                // A knot stays well under the nucleus.
                k.Level.ShouldBeLessThan(1.0);
            }
            if (SyntheticGalaxies.MaxKnotOfScale * g.DiscScalePx < SyntheticGalaxies.MinKnotWidths * Psf)
            {
                g.Knots.ShouldBeEmpty($"seed {seed}: a galaxy too small for a knot draws none");
            }
        }
        knots.ShouldBeGreaterThan(100);
    }

    [Fact]
    public void ADustLaneStandsOnTheInnerEdgeOfItsArm()
    {
        var checkedArms = 0;
        for (var seed = 1; seed <= 20; seed++)
        {
            var g = Galaxies().AddTo(Zero(3), Size, [1.0, 1.0, 1.0], new Random(seed)).ShouldNotBeNull();
            var (sin, cos) = Math.SinCos(g.AngleRad);
            double Arm(double r) => SyntheticGalaxies.ArmStrength(g, g.X + (r * cos), g.Y + (r * sin));
            double Lane(double r) => SyntheticGalaxies.LaneStrengthAt(g, g.X + (r * cos), g.Y + (r * sin));
            var from = g.ArmStartPx * 1.2;
            var to = 0.5 * SyntheticGalaxies.ReachPx(g);
            for (var r = from; r < to; r += 0.01)
            {
                if (Arm(r) > 0.5 && Arm(r - 0.01) < Arm(r) && Arm(r + 0.01) <= Arm(r))
                {
                    var best = double.NaN;
                    var bestDist = double.MaxValue;
                    for (var q = r * 0.6; q < r * 1.6; q += 0.01)
                    {
                        if (Lane(q) > 0.5 && Lane(q - 0.01) < Lane(q) && Lane(q + 0.01) <= Lane(q) && Math.Abs(q - r) < bestDist)
                        {
                            best = q;
                            bestDist = Math.Abs(q - r);
                        }
                    }
                    if (!double.IsNaN(best))
                    {
                        best.ShouldBeLessThan(r, $"seed {seed}: the lane is inward of the arm ridge at {r:0.0}");
                        checkedArms++;
                    }
                }
            }
        }
        checkedArms.ShouldBeGreaterThan(10);
    }

    [Fact]
    public void APixelTheLevelAlreadyHoldsAtTheShareGetsNoGalaxyLight()
    {
        double[] sigma = [1.0, 1.0, 1.0];
        var free = Zero(3);
        Galaxies().AddTo(free, Size, sigma, new Random(7)).ShouldNotBeNull();
        var peak = free.Max(static p => p.Max());
        ImmutableArray<double> ceilings = [.. Enumerable.Repeat(10.0 * peak, 3)];
        var level = Zero(3);
        var over = (float)(1.5 * SyntheticGalaxies.CeilingShare * 10.0 * peak);
        var lit = 0;
        for (var i = 0; i < Size * Size; i++)
        {
            if (free[0][i] > 0 && i % 7 == 0)
            {
                for (var c = 0; c < 3; c++)
                {
                    level[c][i] = over;
                }
                lit++;
            }
        }
        lit.ShouldBeGreaterThan(0);
        Galaxies(ceilings: ceilings).AddTo(level, Size, sigma, new Random(7)).ShouldNotBeNull();
        for (var i = 0; i < Size * Size; i++)
        {
            if (free[0][i] > 0 && i % 7 == 0)
            {
                for (var c = 0; c < 3; c++)
                {
                    level[c][i].ShouldBe(over, "a pixel at or over the share is left to the level");
                }
            }
        }
    }

    [Fact]
    public void AGalaxyNeverRaisesAPixelPastItsCeilingShareAndIsTheFreeGalaxyScaledAsAWhole()
    {
        double[] sigma = [1.0, 1.0, 1.0];
        var free = Zero(3);
        var open = Galaxies().AddTo(free, Size, sigma, new Random(7)).ShouldNotBeNull();
        var peak = free.Max(static p => p.Max());
        // A ceiling the galaxy would pass: its share is half the free galaxy's top.
        ImmutableArray<double> ceilings = [.. Enumerable.Repeat(0.5 * peak / SyntheticGalaxies.CeilingShare, 3)];
        var level = Zero(3);
        var held = Galaxies(ceilings: ceilings).AddTo(level, Size, sigma, new Random(7)).ShouldNotBeNull();
        held.Capped.ShouldBeTrue();
        level.ShouldAllBe(p => p.All(v => v <= 0.5 * peak * 1.0001));
        var fit = held.Peak[0] / open.Peak[0];
        fit.ShouldBeLessThan(1.0);
        held.DrawnSigma.ShouldBe(open.DrawnSigma, "the row keeps the sigma drawn; the peak says what stands");
        for (var c = 0; c < 3; c++)
        {
            for (var i = 0; i < Size * Size; i += 97)
            {
                level[c][i].ShouldBe((float)(fit * free[c][i]), 1e-5f * peak);
            }
        }
    }

    [Fact]
    public void ACellThatDrawsNoneIsLeftAsItWasAndTheShareIsInZeroToOne()
    {
        var level = Zero(1);
        new SyntheticGalaxies(1e-12, Psf, [], [], []).AddTo(level, Size, [1.0], new Random(3)).ShouldBeNull();
        level[0].ShouldAllBe(static v => v == 0f);
        SyntheticGalaxies.IsShare(0.0).ShouldBeFalse();
        SyntheticGalaxies.IsShare(1.5).ShouldBeFalse();
        SyntheticGalaxies.IsShare(1.0).ShouldBeTrue();
        Should.Throw<ArgumentOutOfRangeException>(() => new SyntheticGalaxies(0.0, Psf, [], [], []));
        Should.Throw<ArgumentOutOfRangeException>(() => new SyntheticGalaxies(0.5, 0.0, [], [], []));
        // A galaxy drawn into a mono cell is in its one channel.
        var mono = Zero(1);
        var g = new SyntheticGalaxies(1.0, Psf, SyntheticGalaxies.BluerColours([], 1), SyntheticGalaxies.BluerColours([], 1), [])
            .AddTo(mono, Size, [2.0], new Random(3)).ShouldNotBeNull();
        g.Peak.Length.ShouldBe(1);
        mono[0].Max().ShouldBeGreaterThan(0f);
    }

    /// <summary>
    /// #2207: the brightest centre is an option. Unset, a galaxy is the one drawn before it existed, to the pixel; raised to a kept
    /// core's 6,000 sigma, the same stream draws the same galaxy (place, size, arms, colours) with only its centre brighter, on
    /// the same place of the wider log-uniform range, so over many draws some centres pass the old 2,000 and none passes 6,000.
    /// </summary>
    [Fact]
    public void TheBrightestCentreIsAnOptionThatChangesOnlyHowBrightTheCentreIs()
    {
        double[] sigma = [2.0, 3.0, 4.0];
        var passed = 0;
        for (var seed = 1; seed <= 60; seed++)
        {
            var before = Zero(3);
            var asBefore = Zero(3);
            var raised = Zero(3);
            var b = Galaxies().AddTo(before, Size, sigma, new Random(seed)).ShouldNotBeNull();
            var same = new SyntheticGalaxies(1.0, Psf, [Body], [KnotColour], default, SyntheticGalaxies.MaxPeakSigma)
                .AddTo(asBefore, Size, sigma, new Random(seed)).ShouldNotBeNull();
            var r = new SyntheticGalaxies(1.0, Psf, [Body], [KnotColour], default, KeptCores.MaxPeakSigma)
                .AddTo(raised, Size, sigma, new Random(seed)).ShouldNotBeNull();

            same.DrawnSigma.ShouldBe(b.DrawnSigma);
            for (var c = 0; c < 3; c++)
            {
                asBefore[c].AsSpan().SequenceEqual(before[c]).ShouldBeTrue($"seed {seed}: the default top is the old one, to the pixel");
            }

            (r.X, r.Y, r.DiameterPx, r.AxisRatio, r.AngleRad, r.Arms, r.Knots.Length).ShouldBe(
                (b.X, b.Y, b.DiameterPx, b.AxisRatio, b.AngleRad, b.Arms, b.Knots.Length), $"seed {seed}: the same galaxy");
            r.BodyColour.ShouldBe(b.BodyColour);
            var u = Math.Log(b.DrawnSigma / SyntheticGalaxies.MinPeakSigma) / Math.Log(SyntheticGalaxies.MaxPeakSigma / SyntheticGalaxies.MinPeakSigma);
            r.DrawnSigma.ShouldBe(SyntheticGalaxies.MinPeakSigma * Math.Pow(KeptCores.MaxPeakSigma / SyntheticGalaxies.MinPeakSigma, u),
                1e-9 * r.DrawnSigma, $"seed {seed}: the same place on the wider range");
            r.DrawnSigma.ShouldBeInRange(SyntheticGalaxies.MinPeakSigma, KeptCores.MaxPeakSigma);
            r.Peak[0].ShouldBe(r.DrawnSigma * sigma[0], 1e-9 * r.DrawnSigma);
            passed += r.DrawnSigma > SyntheticGalaxies.MaxPeakSigma ? 1 : 0;
        }
        passed.ShouldBeGreaterThan(0, "a raised top draws centres past the old one");
    }

    [Fact]
    public void TheBrightestCentreIsFiniteAndOverTheFaintest()
    {
        SyntheticGalaxies.IsPeakSigmaTop(SyntheticGalaxies.MinPeakSigma).ShouldBeFalse();
        SyntheticGalaxies.IsPeakSigmaTop(double.NaN).ShouldBeFalse();
        SyntheticGalaxies.IsPeakSigmaTop(double.PositiveInfinity).ShouldBeFalse();
        SyntheticGalaxies.IsPeakSigmaTop(KeptCores.MaxPeakSigma).ShouldBeTrue();
        Should.Throw<ArgumentOutOfRangeException>(() => new SyntheticGalaxies(0.5, Psf, [], [], [], SyntheticGalaxies.MinPeakSigma));
        new SyntheticGalaxies(0.5, Psf, [], [], []).PeakSigmaTop.ShouldBe(SyntheticGalaxies.MaxPeakSigma);
    }

    [Fact]
    public void TheKnotsColoursAreTheBluerHalfOfThePool()
    {
        ImmutableArray<ImmutableArray<double>> pool = [[1.0, 0.5, 0.25], [0.5, 0.5, 0.5], [0.25, 0.5, 1.0], [0.4, 0.6, 0.8], [2.0, 1.0, 0.0]];
        var bluer = SyntheticGalaxies.BluerColours(pool, 3);
        // R/B of the usable four: 4, 1, 0.25, 0.5; the median of the sorted (0.25, 0.5, 1, 4) taken at index 2 is 1.
        bluer.Length.ShouldBe(3);
        bluer.ShouldAllBe(static c => c[0] / c[2] <= 1.0 + 1e-12);
        bluer.ShouldAllBe(static c => Math.Abs(c.Max() - 1.0) < 1e-12);
        SyntheticGalaxies.BluerColours(pool, 1).ShouldHaveSingleItem().ShouldBe([1.0]);
    }
}
