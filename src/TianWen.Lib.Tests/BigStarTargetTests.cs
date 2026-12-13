using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A right target for big clipped stars (<see cref="BigStarTarget"/>, #2738 point 2) on synthetic frames: which plate takes a
/// star's core, where the disc stops, which pixels are kept spikes, the classical plate's splice and the option's refusals.
/// </summary>
public class BigStarTargetTests
{
    private const int W = 1000, H = 1000;
    private const double Cx = 500.0, Cy = 500.0, Sky = 0.1;
    private static readonly BigStarRule Rule = BigStarRule.Default;

    // The master's star light at distance d: a clipped plateau of 10 px, then a falling halo.
    private static double Light(double d) => d < 10 ? 0.9 : 0.9 * Math.Pow(10.0 / d, 2.0);

    private static float[] Plane(Func<int, int, double, double> value)
    {
        var plane = new float[W * H];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                plane[(y * W) + x] = (float)value(x, y, Math.Sqrt(((x - Cx) * (x - Cx)) + ((y - Cy) * (y - Cy))));
            }
        }
        return plane;
    }

    private static float[] Master() => Plane((_, _, d) => Sky + Light(d));

    // A plate that leaves share(d) of the master's light.
    private static float[] Leaving(Func<double, double> share) => Plane((_, _, d) => Sky + (Light(d) * share(d)));

    private static BigTop Top() => new(Cx, Cy, 10.0, 20.0 + (6.0 * 10.0));

    private static BigStarFinding Evaluate(float[] teacher, float[]? classical)
        => BigStarTarget.Evaluate(Top(), Master(), teacher, classical ?? [], classical is not null, W, H, Rule);

    private static Image ImageOf(float[] plane)
    {
        var p = new float[H, W];
        for (var i = 0; i < plane.Length; i++)
        {
            p[i / W, i % W] = plane[i];
        }
        return new Image([p], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
    }

    [Fact]
    public void TheTopsAreTheTeacherMasksOwnRuleOnTheWholeFrame()
    {
        var big = Plane((_, _, d) => d < 10 ? 1.0 : 0.1);
        var small = Plane((x, y, d) => d < 10 ? 1.0 : Math.Sqrt(((x - 100.0) * (x - 100.0)) + ((y - 100.0) * (y - 100.0))) < 5 ? 1.0 : 0.1);
        var tops = BigStarTarget.FindTops(ImageOf(small), Rule);
        tops.Count.ShouldBe(1, "the star of radius 5 is under the cut");
        tops[0].X.ShouldBe(Cx, 0.01);
        tops[0].Y.ShouldBe(Cy, 0.01);
        tops[0].Radius.ShouldBe(10.0, 0.5);
        tops[0].Reach.ShouldBe(20.0 + (6.0 * tops[0].Radius), 1e-9);
        BigStarTarget.FindTops(ImageOf(big), Rule).Count.ShouldBe(1);
    }

    [Fact]
    public void ATeacherThatTakesTheCoreIsChosenAndNothingIsSpliced()
    {
        // The teacher leaves 0.5 % to 24 px, then 30 %: the first ring that keeps halo is the one starting at 24.
        var teacher = Leaving(d => d < 24 ? 0.005 : 0.3);
        var classical = Leaving(d => d < 24 ? 0.003 : 0.2);
        var f = Evaluate(teacher, classical);
        f.Choice.ShouldBe(BigStarChoice.Teacher);
        f.TeacherCoreShare.ShouldBeLessThan(0.05);
        f.InnerRadiusPx.ShouldBe(24.0);
        f.SpikePixels.ShouldBeEmpty();
        BigStarDiscs(f).Count.ShouldBeGreaterThan(1500, "the plane covers the inner disc");
        BigStarDiscs(f)[(int)Cy, (int)Cx].ShouldBeTrue();
        BigStarDiscs(f)[(int)Cy, (int)Cx + 30].ShouldBeFalse("past the inner radius");

        var truth = ImageOf(teacher);
        var kept = DatasetDegradationExporter.WithClassicalInDiscs(truth, ImageOf(classical), [f], null);
        for (var i = 0; i < teacher.Length; i++)
        {
            kept.GetChannelSpan(0)[i].ShouldBe(teacher[i], "a teacher choice splices no pixel");
        }
    }

    [Fact]
    public void WhereOnlyTheClassicalPlateTakesTheCoreItsPixelsGoInsideTheInnerDiscOnly()
    {
        // Antares: the teacher keeps a third of the core, the classical plate takes it.
        var teacher = Leaving(d => d < 24 ? 0.33 : 0.3);
        var classical = Leaving(d => d < 24 ? 0.002 : 0.2);
        var f = Evaluate(teacher, classical);
        f.Choice.ShouldBe(BigStarChoice.Classical);
        f.TeacherCoreShare.ShouldBeGreaterThan(0.05);
        f.ClassicalCoreShare.ShouldBeLessThan(0.05);
        f.InnerRadiusPx.ShouldBe(24.0);

        var absent = new BitMatrix(H, W);
        absent[(int)Cy, (int)Cx + 3] = true;
        var kept = DatasetDegradationExporter.WithClassicalInDiscs(ImageOf(teacher), ImageOf(classical), [f], absent);
        var span = kept.GetChannelSpan(0);
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var d = Math.Sqrt(((x - Cx) * (x - Cx)) + ((y - Cy) * (y - Cy)));
                var i = (y * W) + x;
                if (x == (int)Cx + 3 && y == (int)Cy)
                {
                    span[i].ShouldBe(teacher[i], "an absent pixel is excepted");
                }
                else if (d < 24)
                {
                    span[i].ShouldBe(classical[i], $"inside the disc at {x},{y}");
                }
                else
                {
                    span[i].ShouldBe(teacher[i], $"outside the disc at {x},{y}");
                }
            }
        }
    }

    [Fact]
    public void WhereNeitherPlateTakesTheCoreThereIsNoDiscAndTheRowSaysNone()
    {
        var f = Evaluate(Leaving(_ => 0.4), Leaving(_ => 0.3));
        f.Choice.ShouldBe(BigStarChoice.None);
        f.InnerRadiusPx.ShouldBe(0.0);
        BigStarDiscs(f).Count.ShouldBe(0, "that star's zone stays out of the loss");
        // And with no second plate at all, a teacher that keeps the core has nothing to fall back on.
        Evaluate(Leaving(_ => 0.4), null).Choice.ShouldBe(BigStarChoice.None);
    }

    [Fact]
    public void TheInnerRadiusStopsWhereTheChosenPlateKeepsHaloAndNeverPastTheReach()
    {
        Evaluate(Leaving(d => d < 40 ? 0.01 : 0.4), null).InnerRadiusPx.ShouldBe(40.0);
        Evaluate(Leaving(d => d < 12 ? 0.01 : 0.4), null).InnerRadiusPx.ShouldBe(12.0);
        // A plate that never keeps halo within the reach: the disc ends at the last ring, which is at the reach or just past it, cut to it.
        Evaluate(Leaving(_ => 0.01), null).InnerRadiusPx.ShouldBe(Top().Reach);
        // The thresholds are the caller's.
        var strict = BigStarTarget.Evaluate(Top(), Master(), Leaving(d => d < 40 ? 0.01 : 0.4), [], false, W, H, Rule with { HaloShare = 0.005 });
        strict.InnerRadiusPx.ShouldBe(8.0, "a plate leaving 1 % at the first ring past the core already keeps halo at 0.5 %");
    }

    [Fact]
    public void ASpikeTheChosenPlateKeepsIsNotCounted()
    {
        // The classical plate takes the core but keeps a horizontal spike across the disc; the teacher keeps the core.
        var teacher = Leaving(_ => 0.4);
        var classical = Plane((x, y, d) => Sky + (Light(d) * (d < 24 ? 0.002 : 0.2)) + (y == (int)Cy && Math.Abs(x - Cx) is > 4 and < 22 ? 0.2 : 0.0));
        var f = Evaluate(teacher, classical);
        f.Choice.ShouldBe(BigStarChoice.Classical);
        f.SpikePixels.Count.ShouldBeGreaterThan(20);
        f.SpikePixels.ShouldAllBe(p => p.Y == (int)Cy && Math.Abs(p.X - Cx) < 24);
        var discs = BigStarDiscs(f);
        foreach (var (x, y) in f.SpikePixels)
        {
            discs[y, x].ShouldBeFalse("a kept spike is no target");
        }
        discs[(int)Cy + 10, (int)Cx].ShouldBeTrue();
    }

    [Fact]
    public void TheOptionIsARealPairsOptionAndItsThresholdsNeedTheStore()
    {
        var bake = new DatasetDegradationExporter.Options("bake", "out", DatasetDegradationExporter.DegradationMode.Stars, Draws: 1,
            PlatesRoot: "plates", RealPairs: true);
        DatasetDegradationExporter.BigStarRefusal(bake).ShouldBeNull("off by default");
        DatasetDegradationExporter.BigStarRefusal(bake with { BigStarPlates = "classical" }).ShouldBeNull();
        DatasetDegradationExporter.BigStarRefusal(bake with { RealPairs = false, BigStarPlates = "classical" }).ShouldNotBeNull().ShouldContain("real-pairs");
        DatasetDegradationExporter.BigStarRefusal(bake with { BigStarCoreShare = 0.1 }).ShouldNotBeNull().ShouldContain("--big-star-plates");
        DatasetDegradationExporter.BigStarRefusal(bake with { BigStarPlates = "c", BigStarHaloShare = 1.5 }).ShouldNotBeNull().ShouldContain("--big-star-halo-share");
        DatasetDegradationExporter.BigStarRefusal(bake with { BigStarPlates = "c", BigStarCoreShare = 0.0 }).ShouldNotBeNull().ShouldContain("--big-star-core-share");
        DatasetDegradationExporter.BigStarRefusal(bake with { BigStarPlates = "c", BigStarCoreShare = 0.2, BigStarHaloShare = 0.3 }).ShouldBeNull();
    }

    private static BitMatrixView BigStarDiscs(BigStarFinding f) => new(DatasetDegradationExporter.BigStarDiscs([f], W, H, null));

    private readonly struct BitMatrixView(BitMatrix m)
    {
        public bool this[int y, int x] => m[y, x];

        public int Count
        {
            get
            {
                var n = 0;
                for (var y = 0; y < H; y++)
                {
                    for (var x = 0; x < W; x++)
                    {
                        if (m[y, x])
                        {
                            n++;
                        }
                    }
                }
                return n;
            }
        }
    }
}
