using System;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2642's generator (<see cref="BurntCores"/>) on cells whose answers are known: an emission nebula raised past its first
/// channel's clip keeps every pixel's colour, reaches the drawn height at its centre, clips per channel at each channel's
/// own level, is never a star's width, and comes from a stream of its own.
/// </summary>
public sealed class BurntCoresTests
{
    private const int Size = 256;
    private const double Fwhm = 2.5;
    private static readonly double[] Noise = [1.0, 1.0, 1.0];
    private static readonly double[] Sky = [100.0, 80.0, 90.0];
    // An H-alpha-like nebula: red over green 2.3, as the Orion core of C/2025 R3's frame reads 2 to 4 px out.
    private static readonly double[] Nebula = [1000.0, 435.0, 380.0];
    private static readonly ImmutableArray<double> Clips = [5000.0, 3200.0, 3000.0];

    // Sky plus a round emission nebula centred on a pixel, and a ripple so the nebula has texture to raise, in phase with the
    // centre so the centre stays its brightest pixel.
    private static float[][] NebulaCell(int cx = 140, int cy = 110, double sigma = 30.0, double scale = 1.0)
    {
        var planes = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            var plane = new float[Size * Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var r2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                    var ripple = 1.0 + (0.05 * Math.Cos((x - cx) * 0.4) * Math.Cos((y - cy) * 0.3));
                    plane[(y * Size) + x] = (float)(Sky[c] + (scale * Nebula[c] * Math.Exp(-r2 / (2 * sigma * sigma)) * ripple));
                }
            }
            planes[c] = plane;
        }
        return planes;
    }

    private static float[][] Copy(float[][] planes) => [.. planes.Select(static p => p.ToArray())];

    [Fact]
    public void ACellWithNoNebulaToBurnGetsNoCore()
    {
        var cores = new BurntCores(Fwhm, Clips, share: 1.0);
        for (var seed = 0; seed < 50; seed++)
        {
            // A nebula 4.2 sigma high at most: under MinNebulaSigma, so there is nothing to burn.
            var planes = NebulaCell(scale: 0.004);
            var before = Copy(planes);
            cores.AddTo(planes, Size, Noise, new Random(seed)).ShouldBeNull();
            for (var c = 0; c < 3; c++)
            {
                planes[c].ShouldBe(before[c], "a cell without a core is the cell");
            }
        }
    }

    [Fact]
    public void ACoreRaisesTheCellsBrightestNebulaToItsDrawnHeightInTheNebulasOwnColour()
    {
        var cores = new BurntCores(Fwhm, Clips, share: 1.0);
        for (var seed = 0; seed < 40; seed++)
        {
            var planes = NebulaCell();
            var before = Copy(planes);
            var core = cores.AddTo(planes, Size, Noise, new Random(seed)).ShouldNotBeNull();
            // Red stands closest to its clip (1000 of 4900 against 435 of 3120 and 380 of 2910), so red clips first.
            core.FirstClipped.ShouldBe(0);
            core.X.ShouldBe(140, 1.0);
            core.Y.ShouldBe(110, 1.0);
            core.Over.ShouldBeInRange(BurntCores.MinOver, BurntCores.MaxOver);
            core.NebulaSigma.ShouldBeInRange(900.0, 1050.0, "the smoothed nebula's centre, red over its noise of 1");
            core.Gain.ShouldBeGreaterThan(0.0);
            core.Sky[0].ShouldBe(Sky[0], 1.0, "the cell's sky is its tenth percentile");

            // At the centre the first channel stands Over times its clip above the sky.
            var centre = (int)((core.Y * Size) + core.X);
            var height = (planes[0][centre] - core.Sky[0]) / (Clips[0] - core.Sky[0]);
            if (core.LaneDepth == 0)
            {
                height.ShouldBe(core.Over, 1e-4 * core.Over);
            }
            else
            {
                height.ShouldBeLessThanOrEqualTo(core.Over * (1 + 1e-4), "a lane only darkens");
                height.ShouldBeGreaterThanOrEqualTo(core.Over * (1 - BurntCores.MaxLaneDepth) * 0.999);
            }

            // The light added has the nebula's colour: this nebula's is the same everywhere, so smoothing keeps it.
            var compared = 0;
            for (var i = 0; i < planes[0].Length; i += 7)
            {
                var added = planes[0][i] - before[0][i];
                if (added < 100.0)
                {
                    continue;
                }
                compared++;
                for (var c = 1; c < 3; c++)
                {
                    ((double)(planes[c][i] - before[c][i]) / added).ShouldBe(Nebula[c] / Nebula[0], 1e-3, $"channel {c} at pixel {i}");
                }
            }
            compared.ShouldBeGreaterThan(20);
        }
    }

    [Fact]
    public void AStarSizedKnotInTheNebulaIsNotRaisedAsOne()
    {
        // A knot one PSF FWHM across, 50 sigma high, on the nebula's centre: after the core, the knot's own excess over its
        // ring is what it was within a tenth of the raise there, never the raise's factor of it, since the nebula is
        // smoothed at two PSF widths before it is added.
        var cores = new BurntCores(Fwhm, Clips, share: 1.0);
        var knotSigma = Fwhm / 2.3548;
        for (var seed = 0; seed < 20; seed++)
        {
            var planes = NebulaCell();
            for (var y = 100; y <= 120; y++)
            {
                for (var x = 130; x <= 150; x++)
                {
                    var r2 = ((x - 140) * (x - 140)) + ((y - 110) * (y - 110));
                    planes[0][(y * Size) + x] += (float)(50.0 * Math.Exp(-r2 / (2 * knotSigma * knotSigma)));
                }
            }
            var before = Copy(planes);
            var core = cores.AddTo(planes, Size, Noise, new Random(seed)).ShouldNotBeNull();
            var centre = (110 * Size) + 140;
            var ring = (110 * Size) + 146;
            var knotBefore = (before[0][centre] - before[0][ring]) - (before[1][centre] - before[1][ring]) * (Nebula[0] / Nebula[1]);
            var knotAfter = (planes[0][centre] - planes[0][ring]) - (planes[1][centre] - planes[1][ring]) * (Nebula[0] / Nebula[1]);
            var raise = (planes[0][centre] - core.Sky[0]) / (before[0][centre] - core.Sky[0]);
            knotBefore.ShouldBeInRange(45.0, 51.0);
            knotAfter.ShouldBeLessThan(knotBefore * Math.Max(2.0, 0.1 * raise), $"a raise of {raise:F1} must not scale the knot with it");
        }
    }

    [Fact]
    public void ACoresWindowIsNeverAStarsWidthAndReachesNoFurtherThanItsCut()
    {
        var cores = new BurntCores(Fwhm, Clips, share: 1.0);
        var (widest, narrowest) = (0.0, double.PositiveInfinity);
        for (var seed = 0; seed < 150; seed++)
        {
            var planes = NebulaCell();
            var before = Copy(planes);
            var core = cores.AddTo(planes, Size, Noise, new Random(seed)).ShouldNotBeNull();
            core.SigmaMajorPx.ShouldBeGreaterThanOrEqualTo(BurntCores.MinWindowWidths * Fwhm * 0.999);
            core.SigmaMajorPx.ShouldBeLessThanOrEqualTo(Math.Min(BurntCores.MaxWindowWidths * Fwhm, Size / 6.0) * 1.001);
            (core.SigmaMinorPx / core.SigmaMajorPx).ShouldBeInRange(BurntCores.MinAxisRatio * 0.999, 1.0);
            core.SigmaMinorPx.ShouldBeGreaterThan(BurntCores.MinAxisRatio * BurntCores.MinWindowWidths * Fwhm * 0.999, "a minor axis of a star's width would draw a star");
            (widest, narrowest) = (Math.Max(widest, core.SigmaMajorPx), Math.Min(narrowest, core.SigmaMajorPx));

            var reach = (BurntCores.WindowCutSigmas + BurntCores.MaxLumpOffset) * core.SigmaMajorPx;
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    if (Math.Abs(x - core.X) > reach + 1 || Math.Abs(y - core.Y) > reach + 1)
                    {
                        planes[0][(y * Size) + x].ShouldBe(before[0][(y * Size) + x], "beyond the window's cut the cell is its own");
                    }
                }
            }
        }
        narrowest.ShouldBeLessThan(1.3 * BurntCores.MinWindowWidths * Fwhm, "the draw reaches down to its floor");
        widest.ShouldBeGreaterThan(0.8 * BurntCores.MaxWindowWidths * Fwhm, "the draw reaches up to its ceiling");
    }

    [Fact]
    public void AboutTheShareOfCellsHoldACoreAndAboutThreeInFiveClipEachChannelAtItsOwnLevel()
    {
        const int cells = 800;
        var cores = new BurntCores(Fwhm, Clips, share: 0.3);
        var (held, clippedCores) = (0, 0);
        for (var seed = 0; seed < cells; seed++)
        {
            var planes = NebulaCell();
            if (cores.AddTo(planes, Size, Noise, new Random(seed)) is not { } core)
            {
                continue;
            }
            held++;
            var lowered = BurntCores.ClipInPlace(planes, Clips.AsSpan());
            for (var c = 0; c < 3; c++)
            {
                planes[c].Max().ShouldBeLessThanOrEqualTo((float)Clips[c], $"channel {c} never passes its own clip");
            }
            var plateau = planes[0].Count(v => v == (float)Clips[0]);
            var flattened = Enumerable.Range(0, Size * Size).Count(i => Enumerable.Range(0, 3).Any(c => planes[c][i] == (float)Clips[c]));
            core.ClippedPixels.ShouldBe(flattened, "the row counts each pixel a clip flattened, once");
            clippedCores += core.Over > 1.0 ? 1 : 0;
            if (core.Over * (1 - core.LaneDepth) > 1.0)
            {
                // Even with its lane across the centre the core stands past the clip there.
                plateau.ShouldBeGreaterThan(0, $"a core drawn {core.Over:F2} times the clip, lane {core.LaneDepth:F2}, has a plateau");
                lowered.ShouldBeGreaterThan(0);
            }
            else if (core.Over <= 1.0 && core.Lumps == 0)
            {
                // One ellipse over a nebula brightest at its centre peaks at the centre (a lane only darkens); lumps can stand
                // higher elsewhere.
                plateau.ShouldBe(0, $"a core drawn {core.Over:F2} times the clip stays under it");
            }
        }
        held.ShouldBeInRange((int)(0.25 * cells), (int)(0.35 * cells), "a 0.3 share of the cells");
        // Log-uniform from 0.5 to 3: ln 6 - ln 2 over ln 6 of the draws, 0.613, clip.
        ((double)clippedCores / held).ShouldBeInRange(0.53, 0.70);
    }

    [Fact]
    public void ACoreTakesTheSameNumbersFromItsStreamWhateverTheCellHolds()
    {
        var cores = new BurntCores(Fwhm, Clips, share: 0.5);
        for (var seed = 0; seed < 40; seed++)
        {
            foreach (var planes in new[] { NebulaCell(), NebulaCell(scale: 0.01) })
            {
                var random = new Random(seed);
                cores.AddTo(planes, Size, Noise, random);
                var reference = new Random(seed);
                for (var k = 0; k < BurntCores.NumbersDrawn; k++)
                {
                    reference.NextDouble();
                }
                random.NextDouble().ShouldBe(reference.NextDouble(), "the next draw after a core is the stream's next number");
            }
        }
    }

    [Fact]
    public void ClipInPlaceFlattensEachChannelAtItsOwnLevelAndLeavesANaN()
    {
        float[][] planes = [[1f, 6f, float.NaN], [1f, 4f, 2f]];
        BurntCores.ClipInPlace(planes, [5.0, 3.0]).ShouldBe(2);
        planes[0][0].ShouldBe(1f);
        planes[0][1].ShouldBe(5f);
        float.IsNaN(planes[0][2]).ShouldBeTrue();
        planes[1].ShouldBe([1f, 3f, 2f]);
        float[][,] twoD = [new float[,] { { 7f, 2f } }];
        BurntCores.ClipInPlace(twoD, [5.0]).ShouldBe(1);
        twoD[0][0, 0].ShouldBe(5f);
    }

    [Fact]
    public void ARefusedShareOrClipSaysSo()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new BurntCores(Fwhm, Clips, share: 0.0));
        Should.Throw<ArgumentOutOfRangeException>(() => new BurntCores(Fwhm, Clips, share: 1.5));
        Should.Throw<ArgumentOutOfRangeException>(() => new BurntCores(Fwhm, [1.0, 0.0, 1.0], share: 0.5));
        Should.Throw<ArgumentException>(() => new BurntCores(Fwhm, [], share: 0.5));
        Should.Throw<ArgumentOutOfRangeException>(() => new BurntCores(0.0, Clips, share: 0.5));
    }
}
