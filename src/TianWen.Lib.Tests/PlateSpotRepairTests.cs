using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;
using static TianWen.Lib.Tests.CoreStarsTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="PlateSpotRepair"/> and the repaired plate as a background (#2288): a training truth that keeps the plate's real
/// sky and removes only what its builder left behind. A faint star the builder missed is filled from the sky round it with
/// the plate's own grain; a pit at a star it took is filled; the same faint source inside a catalogued galaxy is left as the
/// plate has it; every other pixel is the plate's.
/// </summary>
public sealed class PlateSpotRepairTests
{
    private const int Size = 160;
    private const float Sky = 0.1f, Noise = 1e-3f, Fwhm = 2.5f;

    // A star the builder never listed, on plain sky; the same star inside a catalogued galaxy; a pit where the builder took one.
    private const int MissedX = 40, MissedY = 40, KnotX = 110, KnotY = 110, PitX = 40, PitY = 110;

    private static readonly GalaxyNuclei.Ellipse TheGalaxy = new("NGC 9999", KnotX, KnotY, 20, 12, 0.3, Shaped: true);

    private static float[,] Scene(int seed = 7)
    {
        var random = new Random(seed);
        var plate = new float[Size, Size];
        var psfSigma = Fwhm / 2.3548;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var light = Sky;
                foreach (var (sx, sy) in new[] { (MissedX, MissedY), (KnotX, KnotY) })
                {
                    var r2 = ((x - sx) * (x - sx)) + ((y - sy) * (y - sy));
                    light += (float)(12 * Noise * Math.Exp(-r2 / (2 * psfSigma * psfSigma)));
                }
                if (((x - PitX) * (x - PitX)) + ((y - PitY) * (y - PitY)) <= 9)
                {
                    light -= 8 * Noise;
                }
                plate[y, x] = light + (float)(Noise * Gaussian(random));
            }
        }
        return plate;
    }

    private static float[,] PlaneOf(Image image)
    {
        var span = image.GetChannelSpan(0);
        var plane = new float[image.Height, image.Width];
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                plane[y, x] = span[(y * image.Width) + x];
            }
        }
        return plane;
    }

    private static FittedStar TakenWithAPit => new(PitX, PitY, Significance: 60f, Amplitude: 0.05f, WidthScale: 1f, Sky: Sky,
        LocalSigma: Noise, StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 1f, CoreBias: -6f,
        SecondPass: false, HoleDepth: -8f);

    private static double MeanExcess(float[,] plane, int cx, int cy, double radius)
    {
        var (sum, n) = (0.0, 0);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) <= radius * radius)
                {
                    sum += plane[y, x] - Sky;
                    n++;
                }
            }
        }
        return sum / n / Noise;
    }

    [Fact]
    public void AMissedStarAndAPitAreFilledAndAGalaxysKnotIsKept()
    {
        var plate = Scene();

        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [TakenWithAPit], [TheGalaxy], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        MeanExcess(plate, MissedX, MissedY, 2).ShouldBeGreaterThan(5.0, "the scene's missed star is bright in the plate");
        MeanExcess(repaired, MissedX, MissedY, 2).ShouldBeInRange(-1.0, 1.0, "a star the builder missed is filled to its sky");
        MeanExcess(plate, PitX, PitY, 2).ShouldBeLessThan(-5.0, "the scene's pit is deep in the plate");
        MeanExcess(repaired, PitX, PitY, 2).ShouldBeInRange(-1.0, 1.0, "a pit at a star the builder took is filled to its sky");
        outcome.Flagged.ShouldBe(1);
        outcome.Leftovers.ShouldBeGreaterThanOrEqualTo(1);
        outcome.LeftoversProtected.ShouldBeGreaterThanOrEqualTo(1, "the knot inside the galaxy is found, and left alone");
        for (var y = KnotY - 8; y <= KnotY + 8; y++)
        {
            for (var x = KnotX - 8; x <= KnotX + 8; x++)
            {
                repaired[y, x].ShouldBe(plate[y, x], $"inside the catalogued galaxy at ({x}, {y}) the plate is kept as it is");
            }
        }
    }

    [Fact]
    public void TheFillCarriesThePlatesGrainAndNothingElseMoves()
    {
        var plate = Scene();

        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [TakenWithAPit], [TheGalaxy], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        // The filled star's disc is not smooth: its scatter about the sky is the plate's grain, not an inpaint's flat patch.
        var (sum, sum2, n) = (0.0, 0.0, 0);
        for (var y = MissedY - 4; y <= MissedY + 4; y++)
        {
            for (var x = MissedX - 4; x <= MissedX + 4; x++)
            {
                if (((x - MissedX) * (x - MissedX)) + ((y - MissedY) * (y - MissedY)) <= 16)
                {
                    var v = (repaired[y, x] - Sky) / Noise;
                    (sum, sum2, n) = (sum + v, sum2 + (v * v), n + 1);
                }
            }
        }
        var scatter = Math.Sqrt((sum2 / n) - ((sum / n) * (sum / n)));
        scatter.ShouldBeInRange(0.6, 1.5, "the fill's grain is the plate's own, about one noise sigma");

        // Every pixel the repair changed lies in a spot: the few the finder may take for a source in pure noise, the star, the pit.
        var changed = 0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (repaired[y, x] != plate[y, x])
                {
                    changed++;
                }
            }
        }
        ((double)changed / (Size * Size)).ShouldBeLessThan(0.02, "the repair touches the spots and nothing else");
        outcome.SpotPixels.ShouldBe(changed);
    }

    [Fact]
    public void ALargeSpotOnABrightCoreIsFilledFromItsOwnEdgeNotTheDarkerSkyRoundIt()
    {
        // A nebula's bright core (50 noise sigma, 20 px sigma) with a saturated star on its peak: the star's spot is 12.5 px
        // across, too wide for the fine estimate at its middle. A wide average there takes in the core's fainter outskirts and
        // fills the spot darker than its edge, a dark blob on the brightest nebula (the Lagoon's core, 2026-12-20).
        var random = new Random(11);
        var plate = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r2 = ((x - 80) * (x - 80)) + ((y - 80) * (y - 80));
                plate[y, x] = Sky + (float)(50 * Noise * Math.Exp(-r2 / (2.0 * 20 * 20))) + (float)(Noise * Gaussian(random));
            }
        }
        var star = new FittedStar(80, 80, Significance: 900f, Amplitude: 1f, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Subtracted, Saturated: true, Inpainted: true, CoreResidual: float.NaN, CoreBias: float.NaN,
            SecondPass: false, HoleDepth: 0f);

        var repaired = PlaneOf(PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [star], [], seed: 1).Plate);

        var edge = RingMean(repaired, 80, 80, 13, 15);
        var middle = RingMean(repaired, 80, 80, 0, 4);
        middle.ShouldBeGreaterThan(edge - 1.0, $"the spot's middle ({middle:F1} sigma over the sky) is filled from its edge ({edge:F1})");
    }

    [Theory]
    [InlineData(CatalogueWord.NoStar, true)]
    [InlineData(CatalogueWord.Star, false)]
    [InlineData(CatalogueWord.Silent, false)]
    public void WhatTheStarCatalogueHasNoStarForStaysAndAnyOtherKnotIsFilled(CatalogueWord word, bool stays)
    {
        // A point source that the builder left as structure. Where the star catalogue has no star it is a small galaxy or a knot of nebula
        // (#2933), and the truth keeps it though the finder sees it, down to the light a star beside it would have been filled over.
        var plate = Scene();
        var knot = new FittedStar(MissedX, MissedY, Significance: 12f, Amplitude: 12 * Noise, WidthScale: 1.2f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Knot, Saturated: false, Inpainted: false, CoreResidual: float.NaN, CoreBias: float.NaN, SecondPass: false, HoleDepth: float.NaN, Catalogue: word);
        var beside = (int)Math.Ceiling(1.5 * Fwhm);
        var neighbour = new FittedStar(MissedX + beside, MissedY, Significance: 40f, Amplitude: 40 * Noise, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 1f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f);

        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [knot, neighbour], [], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        MeanExcess(plate, MissedX, MissedY, 2).ShouldBeGreaterThan(5.0, "the source is bright in the plate");
        if (!stays)
        {
            MeanExcess(repaired, MissedX, MissedY, 2).ShouldBeInRange(-1.0, 1.0, "a star left as a knot is filled to its sky");
            outcome.NoStars.ShouldBe(0);
            return;
        }
        outcome.NoStars.ShouldBe(1);
        var kept = (int)Math.Floor(PlateSpotRepair.ReachPx(knot, Fwhm));
        var own = PlateSpotRepair.KnotRadiusPx(knot, Fwhm);
        kept.ShouldBeGreaterThan((int)Math.Ceiling(own), "its light reaches further than its own width");
        var core = PlateSpotRepair.CoreRadiusFwhm * Fwhm;
        var yielded = 0;
        for (var y = MissedY - kept; y <= MissedY + kept; y++)
        {
            for (var x = MissedX - kept; x <= MissedX + kept; x++)
            {
                var d2 = ((x - MissedX) * (x - MissedX)) + ((y - MissedY) * (y - MissedY));
                if (d2 > kept * kept)
                {
                    continue;
                }
                var inCore = ((x - MissedX - beside) * (x - MissedX - beside)) + ((y - MissedY) * (y - MissedY)) <= core * core;
                if (inCore && d2 > own * own)
                {
                    // The neighbour's own core wins past the source's width: a hole or leftover there is not kept.
                    outcome.Filled[(y * Size) + x].ShouldBeTrue($"({x}, {y}) is the subtracted star's core");
                    yielded++;
                }
                else
                {
                    repaired[y, x].ShouldBe(plate[y, x], $"the plate is kept as it is at ({x}, {y}), the star beside it or not");
                }
            }
        }
        yielded.ShouldBeGreaterThan(0, "the neighbour's core reaches into the kept disc, past the source's own width");
        outcome.Filled[(MissedY * Size) + MissedX + beside + (int)Math.Ceiling(1.5 * Fwhm)].ShouldBeTrue("the star beside it is filled beyond");
    }

    [Fact]
    public void AGalaxyTheFrameLiesInsideProtectsNothing()
    {
        // The frame inside a catalogued galaxy (the Large Magellanic Cloud on a 135 mm frame): its points are its stars, and
        // a star the builder subtracted there is filled as on plain sky. A small galaxy on the same frame still keeps its own.
        var plate = Scene();
        var frame = new GalaxyNuclei.Ellipse("ESO 56-115", Size / 2.0, Size / 2.0, 4 * Size, 3 * Size, 0.2, Shaped: true);
        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [new FittedStar(MissedX, MissedY, Significance: 12f, Amplitude: 12 * Noise, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f)], [frame], seed: 1);
        outcome.Filled[(MissedY * Size) + MissedX].ShouldBeTrue("a subtracted star inside a galaxy the frame lies inside is filled");
        PlateSpotRepair.Protecting([frame, TheGalaxy], Size, Size).ShouldBe([TheGalaxy]);
    }

    [Fact]
    public void FillsAmongCrowdedSpotsTakeTheSkysGrain()
    {
        // Plain sky whose grain is correlated between neighbours as a stack's is (lag 1 about 0.3), crowded with subtracted
        // stars, so the clean pixels between their spots are thin slivers. A fill borrows grain as the plate less the light
        // fitted near the pixel it borrows from, a plane through those slivers; every fill here is still in the sky's grain
        // (#2288), neither louder for the slivers' fits nor quieter for a neighbour departure that reads correlated grain low.
        var random = new Random(11);
        var white = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                white[y, x] = (float)Gaussian(random);
            }
        }
        const float Side = 0.15f;
        var plate = new float[Size, Size];
        for (var y = 1; y < Size - 1; y++)
        {
            for (var x = 1; x < Size - 1; x++)
            {
                var sum = 0f;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        sum += (dy == 0 ? 1f : Side) * (dx == 0 ? 1f : Side) * white[y + dy, x + dx];
                    }
                }
                plate[y, x] = sum;
            }
        }
        var scale = (float)(Noise / Math.Sqrt(Math.Pow(1 + (2 * Side * Side), 2)));
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plate[y, x] = Sky + (plate[y, x] * scale);
            }
        }
        var stars = new List<FittedStar>();
        for (var y = 16; y < Size - 12; y += 11)
        {
            for (var x = 16 + (y % 2 * 5); x < Size - 12; x += 11)
            {
                stars.Add(new FittedStar(x, y, Significance: 60f, Amplitude: 60 * Noise, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
                    StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false,
                    HoleDepth: 0f));
            }
        }
        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [.. stars], [], seed: 1);
        var repaired = PlaneOf(outcome.Plate);
        var (sum2, count, worst) = (0.0, 0, 0.0);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (outcome.Filled[(y * Size) + x])
                {
                    var z = (repaired[y, x] - Sky) / Noise;
                    sum2 += z * z;
                    count++;
                    worst = Math.Max(worst, Math.Abs(z));
                }
            }
        }
        var rms = Math.Sqrt(sum2 / Math.Max(count, 1));
        count.ShouldBeGreaterThan(1000);
        rms.ShouldBeInRange(0.75, 1.3, $"the fills' grain against the sky's, over {count} filled pixels (the worst at {worst:F1} of it)");
    }

    [Fact]
    public void AFillBesideANoisierEdgeKeepsItsOwnSkysGrain()
    {
        // A stack's edge, where fewer frames overlap, is noisier than its middle (M83 2023-05-15: 7 frames against 21, the grain
        // 1.6 times). Spots just inside it may take their grain from the edge; each fill is in the grain of the sky round it
        // (#2288, 2026-12-20).
        const int Edge = 112;
        const double EdgeNoise = 2.5;
        var random = new Random(5);
        var plate = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plate[y, x] = Sky + (float)((y >= Edge ? EdgeNoise : 1.0) * Noise * Gaussian(random));
            }
        }
        var stars = new List<FittedStar>();
        for (var x = 14; x < Size - 12; x += 13)
        {
            foreach (var y in new[] { 88, 100 })
            {
                stars.Add(new FittedStar(x + (y == 100 ? 6 : 0), y, Significance: 200f, Amplitude: 200 * Noise, WidthScale: 1f, Sky: Sky,
                    LocalSigma: Noise, StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f,
                    SecondPass: false, HoleDepth: 0f));
            }
        }
        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [.. stars], [], seed: 1);
        var repaired = PlaneOf(outcome.Plate);
        var (sum2, count) = (0.0, 0);
        for (var y = 0; y < Edge - 4; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (outcome.Filled[(y * Size) + x])
                {
                    var z = (repaired[y, x] - Sky) / Noise;
                    sum2 += z * z;
                    count++;
                }
            }
        }
        var rms = Math.Sqrt(sum2 / Math.Max(count, 1));
        count.ShouldBeGreaterThan(500);
        rms.ShouldBeInRange(0.75, 1.3, $"the fills inside the edge against their own sky's grain, over {count} filled pixels");
    }

    [Fact]
    public void AFillOnBrightNebulaTakesTheNebulasLevelAndItsOwnGrain()
    {
        // A bright nebula (400 sky sigma at its peak, 30 px sigma) whose grain grows with its light, as shot noise does (about 4
        // sky sigma at the top), with stars the builder subtracted on its slopes. Measured against the sky's noise alone, nearly
        // every pixel of the nebula passed for a source, so its fills took their level from far off and white grain at the sky's
        // sigma: flat beige discs round the Lagoon's core (#2288, 2026-12-20, 152,000 white-grain pixels in one master).
        const double Peak = 400, GlowSigmaPx = 30, ShotScale = 25;
        var random = new Random(13);
        var plate = new float[Size, Size];
        var light = new float[Size, Size];
        var grainAt = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r2 = ((x - 80) * (x - 80)) + ((y - 80) * (y - 80));
                var above = Peak * Math.Exp(-r2 / (2 * GlowSigmaPx * GlowSigmaPx));
                light[y, x] = Sky + (float)(above * Noise);
                grainAt[y, x] = (float)(Noise * Math.Sqrt(1 + (above / ShotScale)));
                plate[y, x] = light[y, x] + (float)(grainAt[y, x] * Gaussian(random));
            }
        }
        (int X, int Y)[] at = [(62, 80), (98, 80), (80, 60), (80, 101), (66, 66), (95, 95)];
        var stars = at.Select(static p => new FittedStar(p.X, p.Y, Significance: 60f, Amplitude: 60 * Noise, WidthScale: 1f, Sky: Sky,
            LocalSigma: Noise, StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f,
            SecondPass: false, HoleDepth: 0f)).ToArray();

        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, stars, [], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        // Each spot apart: its level (the mean, in the nebula's own grain there) and its grain (the spread inside it).
        var spots = at.Select(star =>
        {
            var z = new List<double>();
            for (var y = star.Y - 6; y <= star.Y + 6; y++)
            {
                for (var x = star.X - 6; x <= star.X + 6; x++)
                {
                    if (outcome.Filled[(y * Size) + x] && (((x - star.X) * (x - star.X)) + ((y - star.Y) * (y - star.Y))) <= 25)
                    {
                        z.Add((repaired[y, x] - light[y, x]) / grainAt[y, x]);
                    }
                }
            }
            var mean = z.Average();
            return (star, z.Count, Mean: mean, Spread: Math.Sqrt(z.Sum(v => (v - mean) * (v - mean)) / z.Count));
        }).ToArray();
        var said = string.Join("; ", spots.Select(static q => $"({q.star.X},{q.star.Y}) n {q.Count} level {q.Mean:F2} grain {q.Spread:F2}"));
        spots.ShouldAllBe(q => q.Count >= 60, said);
        spots.ShouldAllBe(q => Math.Abs(q.Mean) < 1.0, $"each fill is at the nebula's level, in its own grain's units: {said}");
        spots.ShouldAllBe(q => q.Spread > 0.6 && q.Spread < 1.5, $"each fill carries grain as strong as the nebula's own, never the sky's: {said}");
    }

    [Fact]
    public void ABrightStarsSpotReachesAsFarAsItsLightAndAFaintOnesStaysAtTwoWidths()
    {
        static FittedStar Star(float peakOverNoise, float widthScale = 1f, bool saturated = false)
            => new(80, 80, Significance: 50f, Amplitude: peakOverNoise * Noise, WidthScale: widthScale, Sky: Sky, LocalSigma: Noise,
                StarFitOutcome.Subtracted, Saturated: saturated, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f);
        // Where a tenth of a beta-3 Moffat of this peak falls to half the noise, worked here apart from the code.
        static double Expected(double peakOverNoise, double width)
        {
            var alpha = width / (2 * Math.Sqrt(Math.Pow(2, 1 / 3.0) - 1));
            return alpha * Math.Sqrt(Math.Pow(0.1 * peakOverNoise / 0.5, 1 / 3.0) - 1);
        }

        PlateSpotRepair.ReachPx(Star(20), Fwhm).ShouldBe(PlateSpotRepair.SpotRadiusFwhm * Fwhm, 1e-9, "a faint star keeps the least spot");
        PlateSpotRepair.ReachPx(Star(1e5f), Fwhm).ShouldBe(Expected(1e5, Fwhm), 1e-6);
        PlateSpotRepair.ReachPx(Star(1e5f, widthScale: 2f), Fwhm).ShouldBe(Expected(1e5, 2 * Fwhm), 1e-6, "a wider star reaches as much further");
        PlateSpotRepair.ReachPx(Star(1e12f), Fwhm).ShouldBe(PlateSpotRepair.MaxRadiusFwhm * Fwhm, 1e-9, "an extrapolated peak is capped");
        PlateSpotRepair.ReachPx(Star(20, saturated: true), Fwhm)
            .ShouldBe(PlateSpotRepair.SpotRadiusFwhm * PlateSpotRepair.SaturatedRadiusScale * Fwhm, 1e-9, "a saturated star's least spot is wider");
    }

    [Fact]
    public void EverySubtractedStarIsFilledAsFarAsItsLightReachesAndAKnotIsKept()
    {
        // A bright star the builder subtracted with no trouble flagged, whose subtraction left a faint ring 6 to 9 px out (too
        // faint and too wide for the finder), and a broad knot it left in the plate as structure.
        const int StarX = 40, StarY = 40, KnotAtX = 120, KnotAtY = 40;
        var plate = Scene(seed: 11);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r = Math.Sqrt(((x - StarX) * (x - StarX)) + ((y - StarY) * (y - StarY)));
                if (r is >= 6 and <= 9)
                {
                    plate[y, x] += 2 * Noise;
                }
                var k = ((x - KnotAtX) * (x - KnotAtX)) + ((y - KnotAtY) * (y - KnotAtY));
                plate[y, x] += (float)(4 * Noise * Math.Exp(-k / (2 * 8.0 * 8.0)));
            }
        }
        var subtracted = new FittedStar(StarX, StarY, Significance: 5000f, Amplitude: 1e5f * Noise, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f);
        var knot = new FittedStar(KnotAtX, KnotAtY, Significance: 40f, Amplitude: 4 * Noise, WidthScale: 7.5f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Knot, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f);
        PlateSpotRepair.IsTrouble(subtracted).ShouldBeFalse("the star carries no trouble flag: only its subtraction makes it a spot");

        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent: null, Fwhm, [subtracted, knot], [], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        RingMean(plate, StarX, StarY, 6, 9).ShouldBeGreaterThan(1.5, "the scene's ring is there");
        RingMean(repaired, StarX, StarY, 6, 9).ShouldBeInRange(-0.6, 0.6, "the ring a bright star's subtraction left is filled");
        outcome.Flagged.ShouldBe(1, "the subtracted star is a spot; the knot the builder left is the plate's structure");
        outcome.Filled[(StarY * Size) + StarX + 11].ShouldBeTrue("the spot reaches 11 px out");
        outcome.FilledShare(StarX - 8, StarY - 8, 16).ShouldBe(1.0, "a cell inside the spot is all fill");
        outcome.FilledShare(StarX + 20, StarY - 8, 16).ShouldBe(0.0, "a cell of plain sky beyond the spot has none");
        outcome.FilledShare(0, 0, Size).ShouldBe((double)outcome.Filled.Count(static f => f) / (Size * Size), 1e-12);
    }

    [Fact]
    public void AKeptSourceIsNeitherFilledNorCopiedIntoAFill()
    {
        // A bright subtracted star (its spot reaches about 11 px) with a broad knot the builder kept 8 px out, inside that
        // reach, under the plate finder's line (here a high one: the finder adds up a broad blob's light, so at its default
        // line it sees almost every knot), and the frame strewn with small catalogued galaxies, each a compact core, so that
        // every offset the fill could borrow grain from crosses one. The knot and the galaxies are the plate's structure and
        // stay as the plate has them.
        // The fill carries grain, never a high-passed copy of a kept source: a bright side and a dark side up to the grain cap,
        // which is what the repaired truths of Cen A 2023-04-02 showed (#2288).
        const int StarX = 80, StarY = 80, NearX = 88, NearY = 80;
        const double CoreSigmaPx = 1.2, KnotSigmaPx = 8.0;
        const float FinderLine = 60f;
        var random = new Random(5);
        var cores = new List<(int X, int Y)>();
        while (cores.Count < 80)
        {
            var (x, y) = (random.Next(5, Size - 5), random.Next(5, Size - 5));
            if (Math.Abs(x - StarX) > 16 || Math.Abs(y - StarY) > 16)
            {
                cores.Add((x, y));
            }
        }
        // The plate is the scene's light (sky, cores, knot) and its grain; a fill should be that light and grain.
        var plate = new float[Size, Size];
        var light = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var l = Sky;
                foreach (var (kx, ky) in cores)
                {
                    var r2 = ((x - kx) * (x - kx)) + ((y - ky) * (y - ky));
                    l += (float)(30 * Noise * Math.Exp(-r2 / (2 * CoreSigmaPx * CoreSigmaPx)));
                }
                var k2 = ((x - NearX) * (x - NearX)) + ((y - NearY) * (y - NearY));
                l += (float)(4 * Noise * Math.Exp(-k2 / (2 * KnotSigmaPx * KnotSigmaPx)));
                light[y, x] = l;
                plate[y, x] = l + (float)(Noise * Gaussian(random));
            }
        }
        var subtracted = new FittedStar(StarX, StarY, Significance: 5000f, Amplitude: 1e5f * Noise, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f);
        var knot = new FittedStar(NearX, NearY, Significance: 12f, Amplitude: 4 * Noise, WidthScale: (float)(KnotSigmaPx * 2.3548 / Fwhm),
            Sky: Sky, LocalSigma: Noise, StarFitOutcome.Knot, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f,
            SecondPass: false, HoleDepth: 0f);
        var galaxies = cores.Select((c, k) => new GalaxyNuclei.Ellipse($"PGC {k}", c.X, c.Y, 3.0, 2.5, 0.4, Shaped: true)).ToArray();

        var image = ImageOf(plate);
        PlateSources.Find(GalaxyNuclei.Luminance(image), Size, Size, null, Fwhm, FinderLine)
            .ShouldNotContain(f => Math.Abs(f.X - NearX) < 4 && Math.Abs(f.Y - NearY) < 4, "the knot is one the plate's finder does not see");

        var outcome = PlateSpotRepair.Repair(image, absent: null, Fwhm, [subtracted, knot], galaxies, seed: 1, sourceSigma: FinderLine);
        var repaired = PlaneOf(outcome.Plate);

        var (worst, count) = (0.0, 0);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                if (!outcome.Filled[(y * Size) + x] || cores.Any(c => Math.Abs(c.X - x) < 6 && Math.Abs(c.Y - y) < 6))
                {
                    continue;
                }
                worst = Math.Max(worst, Math.Abs(repaired[y, x] - light[y, x]) / Noise);
                count++;
            }
        }
        count.ShouldBeGreaterThan(150, "the star's spot is filled away from the cores");
        worst.ShouldBeLessThan(4.5, "a filled pixel is the scene's light and grain, never a kept source's copied light or its dark skirt");
        outcome.Filled[(NearY * Size) + NearX].ShouldBeFalse("the knot inside the star's reach is the plate's, not part of the star's spot");
        repaired[NearY, NearX].ShouldBe(plate[NearY, NearX], "and it stays as the plate has it");
        foreach (var (x, y) in cores)
        {
            repaired[y, x].ShouldBe(plate[y, x], $"the galaxy's core at ({x}, {y}) stays as the plate has it");
        }
    }

    [Fact]
    public void AKnotThePlatesFinderSeesIsFilledWhole()
    {
        // A compact knot the builder kept (wider than a star, so not subtracted) beside a star it subtracted. The plate's own
        // finder, the eval's, still sees it, so the eval counts it a star left: the truth fills all of it, not the part a
        // neighbour's spot happens to cover (which left a bright side beside a filled one on Cen A, #2288).
        const int StarX = 60, StarY = 80, KnotAtX = 67, KnotAtY = 80;
        const double KnotSigmaPx = 1.4;
        var random = new Random(9);
        var plate = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var k2 = ((x - KnotAtX) * (x - KnotAtX)) + ((y - KnotAtY) * (y - KnotAtY));
                plate[y, x] = Sky + (float)(Noise * Gaussian(random)) + (float)(25 * Noise * Math.Exp(-k2 / (2 * KnotSigmaPx * KnotSigmaPx)));
            }
        }
        var subtracted = new FittedStar(StarX, StarY, Significance: 300f, Amplitude: 300 * Noise, WidthScale: 1f, Sky: Sky, LocalSigma: Noise,
            StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f, SecondPass: false, HoleDepth: 0f);
        var knot = new FittedStar(KnotAtX, KnotAtY, Significance: 40f, Amplitude: 25 * Noise, WidthScale: (float)(KnotSigmaPx * 2.3548 / Fwhm),
            Sky: Sky, LocalSigma: Noise, StarFitOutcome.Knot, Saturated: false, Inpainted: false, CoreResidual: 0f, CoreBias: 0f,
            SecondPass: false, HoleDepth: 0f);
        var image = ImageOf(plate);
        PlateSources.Find(GalaxyNuclei.Luminance(image), Size, Size, null, Fwhm)
            .ShouldContain(f => Math.Abs(f.X - KnotAtX) < 2 && Math.Abs(f.Y - KnotAtY) < 2, "the plate's finder sees the knot");

        var outcome = PlateSpotRepair.Repair(image, absent: null, Fwhm, [subtracted, knot], [], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        for (var y = KnotAtY - 4; y <= KnotAtY + 4; y++)
        {
            for (var x = KnotAtX - 4; x <= KnotAtX + 4; x++)
            {
                outcome.Filled[(y * Size) + x].ShouldBeTrue($"({x}, {y}) is part of the knot's own spot");
                ((double)(repaired[y, x] - Sky) / Noise).ShouldBeLessThan(4.5, $"no part of the knot is left at ({x}, {y})");
            }
        }
    }

    private static double RingMean(float[,] plane, int cx, int cy, double inner, double outer)
    {
        var (sum, n) = (0.0, 0);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                if (r >= inner && r <= outer)
                {
                    sum += plane[y, x] - Sky;
                    n++;
                }
            }
        }
        return sum / n / Noise;
    }

    [Fact]
    public void AnAbsentRingIsNeitherFilledNorAGrainSource()
    {
        var plate = Scene();
        var absent = new BitMatrix(Size, Size);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < 12; x++)
            {
                absent[y, x] = true;
                plate[y, x] = 0f;
            }
        }

        var outcome = PlateSpotRepair.Repair(ImageOf(plate), absent, Fwhm, [TakenWithAPit], [TheGalaxy], seed: 1);
        var repaired = PlaneOf(outcome.Plate);

        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < 12; x++)
            {
                repaired[y, x].ShouldBe(0f);
            }
        }
        MeanExcess(repaired, MissedX, MissedY, 2).ShouldBeInRange(-1.0, 1.0, "no grain or light is borrowed from the ring's zeros");
    }

    [Fact]
    public void ARepairedPlateIsALevelThatCarriesItsGrainAndDrawsNothing()
    {
        var plate = Scene();
        var background = SyntheticBackground.FromPlate(ImageOf(plate), Fwhm);

        var cell = background.Cell(30, 50, 64, [Noise], new Random(3), out var knots);

        background.CarriesGrain.ShouldBeTrue();
        knots.ShouldBeEmpty();
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                cell[0][(y * 64) + x].ShouldBe(plate[50 + y, 30 + x]);
            }
        }
        var preview = background.Preview(62, 82, 64, [Noise], noisy: true, new Random(3));
        preview[0][0].ShouldBe(plate[50, 30], "a level with its own grain gets no preview noise on top");
    }

    [Fact]
    public void OverALevelWithItsGrainOnlyTheDrawnLightAddsNoise()
    {
        var calibration = new LinearDegradation.NoiseCalibration(0.0, 0.1, 0.01, 16);
        var bare = calibration.SigmaAt(0.3, 1.0);

        DatasetDegradationExporter.NoiseOver(calibration, 0.3, grainLevel: null, 1.0).ShouldBe(bare);
        DatasetDegradationExporter.NoiseOver(calibration, 0.3, grainLevel: 0.3f, 1.0).ShouldBe(0.0, 1e-12);
        var added = DatasetDegradationExporter.NoiseOver(calibration, 0.3, grainLevel: 0.1f, 1.0);
        // The level a repaired plate carries is a float pixel, as the cell holds it.
        var under = calibration.SigmaAt(0.1f, 1.0);
        added.ShouldBe(Math.Sqrt((bare * bare) - (under * under)), 1e-12);
        added.ShouldBeLessThan(bare);
    }

    private static double Gaussian(Random random)
    {
        var u1 = 1.0 - random.NextDouble();
        var u2 = random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
