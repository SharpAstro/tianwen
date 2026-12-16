using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A saturated star drawn as its master shows it (<see cref="InjectionPopulation.MeasureSaturated"/>, --saturated-measured): the
/// measured halo table an <see cref="OuterHalo"/> draws, the measurement, the clip rule, and how <see cref="InjectionPopulation.Plan"/>
/// draws a measured star.
/// </summary>
[Collection("Imaging")]
public class MeasuredSaturatedStarTests
{
    private static readonly ImmutableArray<float> Ramp = [0f, 0f, 0.02f, 0.01f, 0.004f, 0.001f];

    [Fact]
    public void ATableIsReadLinearlyBetweenItsEntriesAndIsNothingPastTheLast()
    {
        var halo = new OuterHalo(0, 0, 0, Ramp);
        halo.IsNone.ShouldBeFalse();
        halo.At(2, 0).ShouldBe(0.02, 1e-7);
        halo.At(0, 3).ShouldBe(0.01, 1e-7, "round");
        halo.AtRadius(2.5).ShouldBe(0.015, 1e-7);
        halo.AtRadius(5).ShouldBe(0.001, 1e-7);
        halo.AtRadius(5.5).ShouldBe(0.0);
        halo.AtRadius(40).ShouldBe(0.0);
        halo.PixelMean(30, 0).ShouldBe(0.0);
    }

    [Fact]
    public void ATableReachesAsFarAsItsLastEntryAtTheFraction()
    {
        var halo = new OuterHalo(0, 0, 0, Ramp);
        halo.RadiusAtFraction(0.005).ShouldBe(4.0);
        halo.RadiusAtFraction(0.0005).ShouldBe(5.0);
        halo.RadiusAtFraction(0.5).ShouldBe(0.0, "never reached");
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 2.0, 4.0);
        (profile with { Outer = halo }).RadiusAtFraction(0.0005).ShouldBeGreaterThanOrEqualTo(5.0);
    }

    [Fact]
    public void ANegativeTableNeverDrawsNegativeLightNorShortensTheReach()
    {
        // A measured saturated star's table is negative where the drawn profile is brighter than the star.
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 2.0, 4.0);
        var under = profile with { Outer = new OuterHalo(0, 0, 0, [0f, 0f, -0.5f, -0.5f, -0.5f, -0.5f, -0.5f]) };
        profile.PixelMean(4, 0, 0, 0).ShouldBeGreaterThan(0.0);
        under.PixelMean(4, 0, 0, 0).ShouldBe(0.0, "the table takes more than the profile holds there");
        under.PixelMean(0, 0, 0, 0).ShouldBe(profile.PixelMean(0, 0, 0, 0), 1e-12, "the table is nothing at the centre");
        under.At(4, 0).ShouldBe(profile.At(4, 0), "the point value is the profile's alone; the halo is drawn in the pixel mean");
        under.RadiusAtFraction(1e-4).ShouldBe(profile.RadiusAtFraction(1e-4), "the stamp is the profile's, never smaller");
    }

    [Fact]
    public void AMoffatAndATableAreAddedTogether()
    {
        var moffat = new OuterHalo(4e-3, 6.0, 1.2);
        var both = moffat with { Table = Ramp };
        both.AtRadius(3).ShouldBe(moffat.AtRadius(3) + 0.01f, 1e-9, "the table holds floats");
    }

    [Fact]
    public void ASaturatedStarIsMeasuredAtTheAmplitudeItsOwnLightMatchesWithTheRestAsItsHalo()
    {
        const int size = 101;
        const double cx = 50.3, cy = 49.8, amplitude = 5.0, sky = 0.01, clip = 1.0;
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 2.5, 3.0);
        static double Halo(double r) => r >= 2 ? 2e-3 * Math.Exp(-r / 8.0) : 0.0;
        var plane = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                // Only the match ring (3 to 5 px) and the halo past it need to be exact; the core is clipped as a real one is.
                plane[(y * size) + x] = (float)Math.Min(clip + sky, sky + (amplitude * (profile.UngainedAt(r) + Halo(r))));
            }
        }
        var measured = InjectionPopulation.MeasureSaturated([plane], null, size, size, cx, cy, 1.0, [profile], [clip + sky]);
        measured.ShouldNotBeNull();
        var (amplitudes, clips, halo) = measured.Value;
        clips[0].ShouldBe(clip + sky, "the wings say the star was brighter than its top, so its core is its clip level");
        // The match ring holds the halo too, so the amplitude comes out a little high, by the halo's share there, never by more.
        amplitudes[0].ShouldBe(amplitude, amplitude * 0.15);
        foreach (var r in new[] { 8, 12, 20 })
        {
            var expected = ((amplitude * (profile.UngainedAt(r) + Halo(r))) - (amplitudes[0] * profile.UngainedAt(r))) / amplitudes[0];
            halo[0].AtRadius(r).ShouldBe(expected, Math.Abs(expected) * 0.2 + 2e-5, $"the halo at {r} px is the light the drawn profile misses");
        }
        halo[0].AtRadius(1).ShouldBe(0.0, "the core is the drawn profile's");
        halo[0].Source.ShouldBe("measured saturated star");
        // A stamp off the frame is not measured.
        InjectionPopulation.MeasureSaturated([plane], null, size, size, 10, 50, 1.0, [profile], [clip + sky]).ShouldBeNull();
    }

    /// <summary>
    /// #1241: a star wide enough to burn out to 4 px, drawn on a narrower profile (the Rim Nebula's, whose white disc came out with
    /// red dots round its middle). Its inner rings are the clip, not its light, and a halo table read from them takes out more than
    /// the steep profile holds between two rings. With <c>wholeDisc</c> no pixel well inside the disc falls under it, at any
    /// sub-pixel place; without it some do, so the scene is one that shows the fault.
    /// </summary>
    [Fact]
    public void AMeasuredHaloPunchesNoHoleInTheStarsOwnBurntOutDisc()
    {
        const int size = 101;
        const double sky = 0.01, clip = 0.95, disc = 4.0;
        var drawn = StarProfile.Round(StarProfileFamily.Moffat, 1.9, 2.9);
        var wide = StarProfile.Round(StarProfileFamily.Moffat, 5.0, 2.5);
        // Its light passes the clip at the disc's edge.
        var amplitude = clip / wide.UngainedAt(disc);
        var floor = new[] { 1e-6 };
        var (worstWhole, worstAsWas) = (double.PositiveInfinity, double.PositiveInfinity);
        foreach (var (dx, dy) in new[] { (0.0, 0.0), (0.3, -0.2), (-0.45, 0.1), (0.5, 0.5), (0.15, 0.4) })
        {
            var (cx, cy) = (50 + dx, 50 + dy);
            var plane = new float[size * size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    plane[(y * size) + x] = (float)Math.Min(clip + sky, sky + (amplitude * wide.PixelMean(x, y, cx, cy)));
                }
            }
            double Lowest(bool wholeDisc)
            {
                var (amplitudes, clips, halo) = InjectionPopulation.MeasureSaturated([plane], null, size, size, cx, cy, 1.0, [drawn], [clip + sky], wholeDisc).ShouldNotBeNull();
                clips[0].ShouldBe(clip + sky);
                var plate = new float[size * size];
                Array.Fill(plate, (float)sky);
                var star = new InjectedStar(cx, cy, amplitudes, [drawn with { Outer = halo[0] }], Saturated: true, clips, Measured: true);
                var render = StarInjection.Render([plate], size, size, null, [star], floor, new Random(3)).Planes[0];
                return Enumerable.Range(0, size * size)
                    .Where(i => Math.Sqrt((((i % size) - cx) * ((i % size) - cx)) + (((i / size) - cy) * ((i / size) - cy))) < disc - 1.0)
                    .Min(i => (render[i] - sky) / clip);
            }
            worstWhole = Math.Min(worstWhole, Lowest(wholeDisc: true));
            worstAsWas = Math.Min(worstAsWas, Lowest(wholeDisc: false));
        }
        worstAsWas.ShouldBeLessThan(0.8, "the scene shows the fault");
        worstWhole.ShouldBeGreaterThan(0.95);
    }

    /// <summary>
    /// #1241: the seven holed stars the whole-disc rule left. Just past the disc a profile many times over the clip sags under the
    /// straight line a 1 px table is read on, and the sum fell to the sky in a ring. With <c>wholeDisc</c> no pixel within 9 px holds
    /// less than most of the star's own light there, for a small disc on a steep profile (the model's worst) and a wide one.
    /// </summary>
    [Theory]
    [InlineData(2.0, 2.2, 6.6, false)]
    [InlineData(4.5, 1.9, 2.9, false)]
    [InlineData(1.5, 1.879, 5.688, true)]
    [InlineData(2.0, 1.879, 5.688, true)]
    [InlineData(3.0, 1.879, 5.688, true)]
    public void ADrawnBurntOutStarNeverDipsUnderTheStarItWasReadFrom(double disc, double fwhm, double beta, bool onLobstersGreen)
    {
        const int size = 101;
        const double sky = 0.01, clip = 0.95;
        var drawn = onLobstersGreen ? LobstersGreen : StarProfile.Round(StarProfileFamily.Moffat, fwhm, beta);
        double Lowest(bool wholeDisc) => new[] { (50.3, 49.8), (50.0, 50.0), (49.55, 50.5), (50.1, 50.3), (50.5, 50.5) }.Min(at =>
        {
            var (cx, cy) = at;
            var (plane, _) = WideStar(size, disc, sky, clip, cx, cy);
            var render = Redrawn(plane, size, sky, clip, drawn, wholeDisc, cx, cy);
            return Enumerable.Range(0, size * size)
                .Where(i => Math.Sqrt((((i % size) - cx) * ((i % size) - cx)) + (((i / size) - cy) * ((i / size) - cy))) < 9.0)
                .Min(i => (render[i] - sky) / (plane[i] - sky));
        });
        Lowest(wholeDisc: true).ShouldBeGreaterThan(0.7);
        Lowest(wholeDisc: true).ShouldBeGreaterThan(Lowest(wholeDisc: false));
    }

    /// <summary>#1241: a neighbour 28 px out lifts the star's outer rings, and a halo that stopped at 30 px with that light in it
    /// was a hard-edged ring. With <c>wholeDisc</c> the light only falls outward past the match, and is gone at the last ring.</summary>
    [Fact]
    public void AMeasuredHaloOnlyFallsOutwardAndEndsAtNothing()
    {
        const int size = 101;
        const double sky = 0.01, clip = 0.95;
        var drawn = StarProfile.Round(StarProfileFamily.Moffat, 1.9, 2.9);
        var (plane, _) = WideStar(size, 3.0, sky, clip, 50, 50);
        for (var i = 0; i < plane.Length; i++)
        {
            var r = Math.Sqrt((((i % size) - 50) * ((i % size) - 50)) + (((i / size) - 50) * ((i / size) - 50)));
            plane[i] += (float)(0.05 * Math.Exp(-0.5 * (r - 29) * (r - 29) / 2.0));
        }
        (double[] Light, double Rise) Read(bool wholeDisc)
        {
            var (amplitudes, _, halo) = InjectionPopulation.MeasureSaturated([plane], null, size, size, 50, 50, 1.0, [drawn], [clip + sky], wholeDisc).ShouldNotBeNull();
            // From 8 px to the table's last ring, in half pixels.
            double[] light = [.. Enumerable.Range(16, 45).Select(q => amplitudes[0] * (drawn.UngainedAt(q / 2.0) + halo[0].AtRadius(q / 2.0)))];
            return (light, light.Zip(light.Skip(1), static (a, b) => b - a).Max());
        }
        Read(wholeDisc: false).Rise.ShouldBeGreaterThan(5e-3, "the scene shows the ring");
        var (falling, rise) = Read(wholeDisc: true);
        rise.ShouldBeLessThan(5e-4);
        falling[^1].ShouldBeLessThan(0.02 * clip);
    }

    /// <summary>#1241: where the star's light stops between two rings the halo falls on a plain line. In logarithms it was gone at once,
    /// and the plate's share past it left a thin dark ring.</summary>
    [Fact]
    public void AHaloThatStopsFallsOnAStraightLineToItsLastLight()
    {
        const int size = 101, stop = 12;
        const double sky = 0.01, clip = 0.95;
        var drawn = StarProfile.Round(StarProfileFamily.Moffat, 1.9, 2.9);
        var (plane, _) = WideStar(size, 3.0, sky, clip, 50, 50);
        for (var i = 0; i < plane.Length; i++)
        {
            var r = Math.Sqrt((((i % size) - 50) * ((i % size) - 50)) + (((i / size) - 50) * ((i / size) - 50)));
            plane[i] = r < stop - 0.5 ? plane[i] : (float)(sky + (r < 31 ? 1e-6 : 0.0));
        }
        var (amplitudes, _, halo) = InjectionPopulation.MeasureSaturated([plane], null, size, size, 50, 50, 1.0, [drawn], [clip + sky], wholeDisc: true).ShouldNotBeNull();
        double At(double r) => amplitudes[0] * (drawn.UngainedAt(r) + halo[0].AtRadius(r));
        At(stop - 1).ShouldBeGreaterThan(0.01);
        At(stop - 0.5).ShouldBe(0.5 * At(stop - 1), 0.1 * At(stop - 1));
    }

    /// <summary>#1241: a field profile whose residual table ends at 22 px, as Running Chicken's green does: past it the profile is next
    /// to nothing, and a halo corrected by a ratio to it fell to the sky in a hairline ring; on coarser
    /// steps than its table's it did at the table's bends. Between any two rings the drawn star
    /// holds most of the light of the fainter one.</summary>
    [Fact]
    public void AHaloKeepsItsLightWhereTheProfilesOwnTableEnds()
    {
        const int size = 101;
        const double sky = 0.01, clip = 0.62;
        var alpha = 2.2 / (2.0 * Math.Sqrt(Math.Pow(2.0, 1.0 / 4.94) - 1.0));
        ImmutableArray<float> residual = [.. Enumerable.Range(0, 88).Select(static b => (float)(b < 24 ? 0.0 : 2.4e-3 * Math.Exp(-(b - 24) / 12.0)))];
        var drawn = new StarProfile(StarProfileFamily.Field, 2.2, 4.94, 1.0, 0.0, residual, alpha);
        var (plane, _) = WideStar(size, 3.0, sky, clip, 50, 50);
        var (amplitudes, _, halo) = InjectionPopulation.MeasureSaturated([plane], null, size, size, 50, 50, 1.0, [drawn], [clip + sky], wholeDisc: true).ShouldNotBeNull();
        double At(double r) => drawn.UngainedAt(r) + halo[0].AtRadius(r);
        for (var q = 16 * 6; q < 16 * 25; q++)
        {
            var r = q / 16.0;
            At(r).ShouldBeGreaterThan(0.6 * Math.Min(At(Math.Floor(r)), At(Math.Floor(r) + 1)), $"at {r} px, amplitude {amplitudes[0]:F1}");
        }
    }

    /// <summary>#1241: the nearest row that never rises keeps its light: a bump is levelled over the rings it rose above.</summary>
    [Fact]
    public void ARiseIsLevelledIntoTheRingsBeforeIt()
        => InjectionPopulation.FallingFrom([1, 9, 5, 4, 1, 3, 2, 0], 2).ShouldBe([1, 9, 5, 4, 2, 2, 2, 0]);

    // A star whose light passes the clip at the disc's edge.
    private static (float[] Plane, double Amplitude) WideStar(int size, double disc, double sky, double clip, double cx, double cy)
    {
        var wide = StarProfile.Round(StarProfileFamily.Moffat, 5.0, 2.5);
        var amplitude = clip / wide.UngainedAt(disc);
        var plane = new float[size * size];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = (float)Math.Min(clip + sky, sky + (amplitude * wide.PixelMean(i % size, i / size, cx, cy)));
        }
        return (plane, amplitude);
    }

    // The Lobster's green field profile (QHY294C, 2026-08-01), its residual table to 6 px as measured and fading past it: five of the
    // fifteen stars an export still dotted were drawn on it.
    private static readonly StarProfile LobstersGreen = new StarProfile(StarProfileFamily.Field, 1.879, 5.688, 1.0, 0.0,
        [0f, 0f, 0f, 0f, 0f, 0f, -0.0021f, -0.0037f, -0.0037f, -0.0025f, -0.0014f, -0.0004f, 0.0004f, 0.0008f, 0.0009f, 0.001f, 0.001f, 0.0009f,
            0.0008f, 0.0008f, 0.0007f, 0.0006f, 0.0005f, 0.0005f, .. Enumerable.Range(0, 40).Select(static b => (float)(0.0005 * Math.Exp(-b / 12.0)))],
        1.879 / (2.0 * Math.Sqrt(Math.Pow(2.0, 1.0 / 5.688) - 1.0)));

    private static float[] Redrawn(float[] plane, int size, double sky, double clip, StarProfile drawn, bool wholeDisc, double cx, double cy)
    {
        var (amplitudes, clips, halo) = InjectionPopulation.MeasureSaturated([plane], null, size, size, cx, cy, 1.0, [drawn], [clip + sky], wholeDisc).ShouldNotBeNull();
        var plate = new float[size * size];
        Array.Fill(plate, (float)sky);
        var star = new InjectedStar(cx, cy, amplitudes, [drawn with { Outer = halo[0] }], Saturated: true, clips, Measured: true);
        return StarInjection.Render([plate], size, size, null, [star], [1e-6], new Random(3)).Planes[0];
    }

    private const double Sky = 0.1, Ceiling = 0.9, StarX = 128.3, StarY = 127.8;

    private static readonly StarProfile Truth = StarProfile.Round(StarProfileFamily.Moffat, 2.5, 3.0);

    private static double TruthHalo(double r) => r >= 2 ? 2e-3 * Math.Exp(-r / 8.0) : 0.0;

    // A star as a master holds it: the sky plus its amplitude times the profile's pixel mean and a halo, cut at the ceiling.
    private static float[,] StarPlane(int size, double amplitude)
    {
        var plane = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var r = Math.Sqrt(((x - StarX) * (x - StarX)) + ((y - StarY) * (y - StarY)));
                plane[y, x] = (float)Math.Min(Ceiling, Sky + (amplitude * (Truth.PixelMean(x, y, StarX, StarY) + TruthHalo(r))));
            }
        }
        return plane;
    }

    private static float[] Flat(float[,] plane)
    {
        var flat = new float[plane.Length];
        Buffer.BlockCopy(plane, 0, flat, 0, plane.Length * sizeof(float));
        return flat;
    }

    // The median of the pixels whose distance from (cx, cy) rounds to ring, or to any ring of [ring, toRing].
    private static double RingMedian(float[] plane, int size, double cx, double cy, int ring, int toRing = -1)
    {
        toRing = toRing < 0 ? ring : toRing;
        var values = new List<float>();
        for (var y = (int)cy - toRing - 1; y <= (int)cy + toRing + 1; y++)
        {
            for (var x = (int)cx - toRing - 1; x <= (int)cx + toRing + 1; x++)
            {
                var k = (int)Math.Round(Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy))));
                if (k >= ring && k <= toRing)
                {
                    values.Add(plane[(y * size) + x]);
                }
            }
        }
        values.Sort();
        return values[values.Count / 2];
    }

    private static FittedStar Row(float x, float y, bool saturated, params float[] amplitudes)
        => Row(StarFitModel.Moffat, x, y, saturated, amplitudes);

    private static FittedStar Row(StarFitModel model, float x, float y, bool saturated, params float[] amplitudes)
        => new FittedStar(x, y, 100, amplitudes[0], 1f, 0.1f, 0.01f, StarFitOutcome.Subtracted, saturated, false, float.NaN, float.NaN, false, float.NaN,
            model, [.. amplitudes]);

    // A two-channel master: one saturated star, clipped in its first channel (amplitude 5 under a ceiling of 0.9) and whole in
    // its second (amplitude 0.3), among unsaturated catalogue rows on a flat sky.
    private static (InjectionPopulation Population, float[][] MasterPlanes) MeasuredPopulation(StarFitModel saturatedModel = StarFitModel.Moffat, bool measured = true,
        bool withLobe = false, bool lobes = false)
    {
        const int size = 256;
        var catalogue = ImmutableArray.CreateBuilder<FittedStar>();
        var rng = new Random(11);
        while (catalogue.Count < 20)
        {
            var (x, y) = ((float)(10 + (rng.NextDouble() * (size - 20))), (float)(10 + (rng.NextDouble() * (size - 20))));
            if (Math.Abs(x - StarX) > 50 || Math.Abs(y - StarY) > 50)
            {
                var amplitude = (float)(0.01 + (rng.NextDouble() * 0.2));
                catalogue.Add(Row(x, y, saturated: false, amplitude, amplitude));
            }
        }
        catalogue.Add(Row(saturatedModel, (float)StarX, (float)StarY, saturated: true, 5f, 0.3f));
        if (withLobe)
        {
            // A second-pass row beside the star, inside LobeReachFwhm of it and fainter: a lobe that travels with its star.
            catalogue.Add(Row((float)StarX + 3f, (float)StarY, saturated: false, 0.2f, 0.2f) with { SecondPass = true, Significance = 10 });
        }
        float[][,] planes = [StarPlane(size, 5.0), StarPlane(size, 0.3)];
        static float[,] SkyPlane()
        {
            var plate = new float[size, size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    plate[y, x] = (float)Sky;
                }
            }
            return plate;
        }
        var master = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var starless = new Image([SkyPlane(), SkyPlane()], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var population = InjectionPopulation.Build(catalogue.ToImmutable(), master, starless, 1.0, [(2.5, 3.0), (2.5, 3.0)], null, lobes: lobes, measuredSaturated: measured);
        return (population, [Flat(planes[0]), Flat(planes[1])]);
    }

    [Fact]
    public void AChannelTheStarNeverClippedTakesNoClipLevelAndKeepsItsOwnAmplitude()
    {
        const int size = 256;
        float[][] planes = [Flat(StarPlane(size, 5.0)), Flat(StarPlane(size, 0.3))];
        ImmutableArray<double> cores = [planes[0].Max(), planes[1].Max()];
        cores[0].ShouldBe(Ceiling, 1e-6, "the first channel's top is the ceiling");
        cores[1].ShouldBeLessThan(0.5, "the second channel's top is the star's own peak");

        var measured = InjectionPopulation.MeasureSaturated(planes, null, size, size, StarX, StarY, 1.0, [Truth, Truth], cores);
        measured.ShouldNotBeNull();
        var (amplitudes, clips, _) = measured.Value;
        clips[0].ShouldBe(Ceiling, 1e-6, "clipped: its wings extrapolate well past its top");
        double.IsPositiveInfinity(clips[1]).ShouldBeTrue("a core that is the star's own peak is no clip level: as one it flat-tops the channel");
        amplitudes[0].ShouldBe(5.0, 5.0 * 0.15);
        amplitudes[1].ShouldBe(0.3, 0.3 * 0.15, "not held up to a multiple of a clip it never had");
    }

    [Fact]
    public void AMeasuredStarIsDrawnOnTheProfileItWasMeasuredAgainstWhateverTheCellAsksOfItsStars()
    {
        const int size = 256;
        var (population, masterPlanes) = MeasuredPopulation();
        population.SaturatedPool.ShouldBe(1);
        // A held beta of 1.5 (R3i's lever) on every star of the cell.
        var plan = population.Plan(0, 0, size, 0, InjectionPlacement.Random, StarProfileFamily.Moffat, 1.0, new Random(8), starBeta: new StarBeta(1.5));
        plan.SaturatedFallback.ShouldBeFalse();
        var saturated = plan.Stars.Single(static s => s.Saturated);
        plan.Stars.Where(static s => !s.Saturated).ShouldAllBe(static s => s.Profiles.All(static p => p.Beta == 1.5), "the cell's other stars take the held beta");
        saturated.Profiles.ShouldAllBe(static p => p.Beta == 3.0 && p.AxisRatio == 1.0 && !p.Outer.IsNone,
            "the measured star keeps the round profile its halo is the residual against");
        saturated.ClipLevels[0].ShouldBe(Ceiling, 1e-6);
        double.IsPositiveInfinity(saturated.ClipLevels[1]).ShouldBeTrue();

        // Rendered on a flat plate where its source stood, it carries its source's light ring by ring, in both channels. Each is
        // read as the measurement reads it: the ring's median less the median 32 to 36 px out.
        float[][] plate = [new float[size * size], new float[size * size]];
        Array.Fill(plate[0], (float)Sky);
        Array.Fill(plate[1], (float)Sky);
        var render = StarInjection.Render(plate, size, size, null, [saturated with { X = StarX, Y = StarY }], [1e-7, 1e-7], new Random(3));
        for (var c = 0; c < 2; c++)
        {
            var sourceSky = RingMedian(masterPlanes[c], size, StarX, StarY, InjectionPopulation.MeasuredSkyFromPx, InjectionPopulation.MeasuredSkyToPx);
            foreach (var ring in new[] { 4, 8, 12, 20 })
            {
                var source = RingMedian(masterPlanes[c], size, StarX, StarY, ring) - sourceSky;
                var drawn = RingMedian(render.Planes[c], size, StarX, StarY, ring) - Sky;
                drawn.ShouldBe(source, source * 0.2, $"channel {c} at {ring} px");
            }
        }
    }

    /// <summary>
    /// The measured pool holds every subtracted saturated star, whatever the builder fitted it with: one fitted with its own
    /// profile or as a pair is measured off its pixels and drawn, where the catalogued pool, which needs the field's Moffat,
    /// never held it.
    /// </summary>
    [Theory]
    [InlineData(StarFitModel.Profile)]
    [InlineData(StarFitModel.Pair)]
    public void ASaturatedStarFittedWithoutTheFieldsMoffatIsMeasuredAndDrawn(StarFitModel model)
    {
        const int size = 256;
        MeasuredPopulation(model, measured: false).Population.SaturatedPool.ShouldBe(0, "the catalogued pool holds Moffat rows only");
        var (population, _) = MeasuredPopulation(model);
        population.SaturatedPool.ShouldBe(1);
        var plan = population.Plan(0, 0, size, 0, InjectionPlacement.Random, StarProfileFamily.Moffat, 1.0, new Random(8));
        plan.SaturatedFallback.ShouldBeFalse();
        var saturated = plan.Stars.Single(static s => s.Saturated);
        saturated.Amplitudes[0].ShouldBe(5.0, 5.0 * 0.15, "measured off its own light, not its catalogued amplitude");
        saturated.Profiles.ShouldAllBe(static p => !p.Outer.IsNone);
    }

    /// <summary>
    /// Such a star whose measurement fails (its stamp leaves the frame) has no catalogued entry to fall back on, and is left
    /// out of the pool.
    /// </summary>
    [Fact]
    public void ASaturatedStarFittedWithItsOwnProfileThatCannotBeMeasuredIsLeftOut()
    {
        const int size = 256;
        var catalogue = ImmutableArray.CreateBuilder<FittedStar>();
        for (var i = 0; i < 10; i++)
        {
            catalogue.Add(Row(40 + (i * 20), 200, saturated: false, 0.1f));
        }
        catalogue.Add(Row(StarFitModel.Profile, 128, 20, saturated: true, 3f));
        var masterPlane = new float[size, size];
        var platePlane = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                masterPlane[y, x] = (float)Sky;
                platePlane[y, x] = (float)Sky;
            }
        }
        masterPlane[20, 128] = (float)Ceiling;
        var master = new Image([masterPlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var plate = new Image([platePlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        InjectionPopulation.Build(catalogue.ToImmutable(), master, plate, 1.0, [(2.5, 3.0)], null, measuredSaturated: true)
            .SaturatedPool.ShouldBe(0);
    }

    /// <summary>
    /// A measured saturated star is drawn alone: its second-pass rows inside the lobe reach are neither carried nor drawn
    /// (the measurement reads its light, lobes included, ring by ring).
    /// </summary>
    [Fact]
    public void AMeasuredSaturatedStarCarriesNoLobesWhereTheyAreCarried()
    {
        const int size = 256;
        var (withRow, _) = MeasuredPopulation(withLobe: true, lobes: true);
        var (alone, _) = MeasuredPopulation(lobes: true);
        withRow.SaturatedPool.ShouldBe(1);
        withRow.CarriedLobes.ShouldBe(0, "the lobe row is claimed by its star, which is measured and carries none");
        var plan = withRow.Plan(0, 0, size, 0, InjectionPlacement.Random, StarProfileFamily.Moffat, 1.0, new Random(8));
        var reference = alone.Plan(0, 0, size, 0, InjectionPlacement.Random, StarProfileFamily.Moffat, 1.0, new Random(8));
        plan.Stars.Length.ShouldBe(reference.Stars.Length, "the star is drawn alone");
        plan.Stars.Single(static s => s.Saturated).Amplitudes[0].ShouldBe(5.0, 5.0 * 0.15);
    }

    /// <summary>
    /// The catalogued fallback (a star the measurement cannot reach) keeps its lobes: it has no measured light to hold them.
    /// </summary>
    [Fact]
    public void AStarDrawnFromItsCataloguedEntryKeepsItsLobes()
    {
        const int size = 256;
        var catalogue = ImmutableArray.CreateBuilder<FittedStar>();
        for (var i = 0; i < 10; i++)
        {
            catalogue.Add(Row(40 + (i * 20), 200, saturated: false, 0.1f));
        }
        catalogue.Add(Row(128, 20, saturated: true, 3f));
        catalogue.Add(Row(131, 20, saturated: false, 0.2f) with { SecondPass = true, Significance = 10 });
        var masterPlane = new float[size, size];
        var platePlane = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                masterPlane[y, x] = (float)Sky;
                platePlane[y, x] = (float)Sky;
            }
        }
        masterPlane[20, 128] = (float)Ceiling;
        var master = new Image([masterPlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var plate = new Image([platePlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var population = InjectionPopulation.Build(catalogue.ToImmutable(), master, plate, 1.0, [(2.5, 3.0)], null, lobes: true, measuredSaturated: true);
        population.SaturatedPool.ShouldBe(1);
        population.CarriedLobes.ShouldBe(1);
    }

    [Fact]
    public void AStarTheMeasurementCannotReachIsDrawnFromItsCataloguedEntryWithTheCellsProfiles()
    {
        const int size = 256;
        // Saturated, 20 px from the frame's edge: its stamp leaves the frame, so it is not measured.
        var catalogue = ImmutableArray.CreateBuilder<FittedStar>();
        for (var i = 0; i < 10; i++)
        {
            catalogue.Add(Row(40 + (i * 20), 200, saturated: false, 0.1f));
        }
        catalogue.Add(Row(128, 20, saturated: true, 3f));
        var masterPlane = new float[size, size];
        var platePlane = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                masterPlane[y, x] = (float)Sky;
                platePlane[y, x] = (float)Sky;
            }
        }
        masterPlane[20, 128] = (float)Ceiling;
        var master = new Image([masterPlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var plate = new Image([platePlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var population = InjectionPopulation.Build(catalogue.ToImmutable(), master, plate, 1.0, [(2.5, 3.0)], null, measuredSaturated: true);
        population.SaturatedPool.ShouldBe(1);
        var plan = population.Plan(0, 0, size, 0, InjectionPlacement.Random, StarProfileFamily.Moffat, 1.0, new Random(8), starBeta: new StarBeta(1.5));
        var saturated = plan.Stars.Single(static s => s.Saturated);
        saturated.Amplitudes[0].ShouldBe(3.0, 1e-6, "the catalogued amplitude");
        saturated.ClipLevels[0].ShouldBe(Ceiling, 1e-6);
        saturated.Profiles[0].Beta.ShouldBe(1.5, "with no measurement of its own it is a star of the cell");
        saturated.Profiles[0].Outer.IsNone.ShouldBeTrue();
    }

    [Fact]
    public void AtItsOwnShareASiteIsDrawnSaturatedAsOftenAsTheMastersSitesAre()
    {
        const int size = 256;
        // 20 unsaturated sites and 5 saturated ones, each on a core of 0.9: a share of 0.2.
        var catalogue = ImmutableArray.CreateBuilder<FittedStar>();
        var masterPlane = new float[size, size];
        var platePlane = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                masterPlane[y, x] = (float)Sky;
                platePlane[y, x] = (float)Sky;
            }
        }
        for (var i = 0; i < 25; i++)
        {
            var (x, y) = (30 + ((i % 5) * 45), 30 + ((i / 5) * 45));
            var saturated = i % 5 == 0;
            catalogue.Add(Row(x, y, saturated, saturated ? 3f : 0.1f));
            if (saturated)
            {
                masterPlane[y, x] = (float)Ceiling;
            }
        }
        var master = new Image([masterPlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var plate = new Image([platePlane], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
        var population = InjectionPopulation.Build(catalogue.ToImmutable(), master, plate, 1.0, [(2.5, 3.0)], null);
        population.SaturatedShare.ShouldBe(0.2, 1e-12);
        population.SaturatedPool.ShouldBe(5);

        var (drawn, clipped, without) = (0, 0, 0);
        for (var seed = 0; seed < 40; seed++)
        {
            var plan = population.Plan(0, 0, size, 0, InjectionPlacement.AtSite, StarProfileFamily.Moffat, 0.0, new Random(seed), saturatedAtOwnShare: true);
            plan.SaturatedFallback.ShouldBeFalse();
            drawn += plan.Stars.Length;
            clipped += plan.Stars.Count(static s => s.Saturated);
            plan.Stars.Where(static s => s.Saturated).ShouldAllBe(static s => s.Amplitudes[0] == 3.0 && s.ClipLevels[0] > 0.89 && s.ClipLevels[0] < 0.91);
            without += population.Plan(0, 0, size, 0, InjectionPlacement.AtSite, StarProfileFamily.Moffat, 0.0, new Random(seed)).Stars.Count(static s => s.Saturated);
        }
        drawn.ShouldBe(40 * 25);
        without.ShouldBe(0, "without the option no site is drawn saturated");
        // 1000 draws at 0.2: 200, with a standard deviation of 12.6.
        clipped.ShouldBeInRange(150, 250);
    }

    [Fact]
    public void AStarIsMeasuredOffItsPlateSoTheNebulaUnderItIsNotItsHalo()
    {
        const int size = 101;
        const double cx = 50.3, cy = 49.8, amplitude = 5.0, clip = 1.0;
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 2.5, 3.0);
        var (star, plate) = (new float[size * size], new float[size * size]);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                // A nebula brightest at the star, falling over 15 px: a ring median of the master alone reads it as the star's halo.
                var nebula = 0.05 + (0.02 * Math.Exp(-r / 15.0));
                plate[(y * size) + x] = (float)nebula;
                star[(y * size) + x] = (float)Math.Min(clip + nebula, nebula + (amplitude * profile.UngainedAt(r)));
            }
        }
        var core = clip + plate[(50 * size) + 50];
        var offPlate = InjectionPopulation.MeasureSaturated([star], [plate], size, size, cx, cy, 1.0, [profile], [core]);
        var alone = InjectionPopulation.MeasureSaturated([star], null, size, size, cx, cy, 1.0, [profile], [core]);
        offPlate.ShouldNotBeNull();
        alone.ShouldNotBeNull();
        foreach (var r in new[] { 8, 12, 20 })
        {
            Math.Abs(offPlate.Value.Halo[0].AtRadius(r)).ShouldBeLessThan(2e-4, $"no halo of its own at {r} px");
        }
        alone.Value.Halo[0].AtRadius(8).ShouldBeGreaterThan(5e-4, "read off the master alone, the nebula is taken for halo");
        offPlate.Value.Clips[0].ShouldBe(core, 1e-6, "the core stands on the plate under it, and is clipped");
    }
}
