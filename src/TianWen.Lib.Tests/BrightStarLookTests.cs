using Shouldly;
using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// R14's bright stars as they look (docs/plans/star-remover-training.md, "R14: bright stars as they look"): diffraction spikes
/// on a star's profile and the session angle they are drawn at (<see cref="DiffractionSpikes"/>, <see cref="StarSpikeDraw"/>), a
/// giant's chromatic aureole and pedestal (<see cref="GiantStarDraw.Chromatic"/>, <see cref="GiantStarDraw.Pedestal"/>), a giant on
/// the faintest ground, and a reflection nebula lit from off its star (<see cref="ReflectionNebulae.OffsetScales"/>).
/// </summary>
[Collection("Imaging")]
public class BrightStarLookTests
{
    private const int Size = 256;

    [Fact]
    public void ASpikeRunsAlongItsLinesAndFallsAsItsPowerFarOut()
    {
        var spikes = new DiffractionSpikes(AngleRad: 0.35, Lines: 2, Fraction: 0.01, AlphaPx: 5.0, Gamma: 1.5, WidthPx: 2.0);
        var (sin, cos) = Math.SinCos(0.35);
        // On each of the four arms at 40 px the light is the line's along-value; half a turn's eighth off, nothing.
        foreach (var arm in new[] { 0.0, Math.PI / 2, Math.PI, 3 * Math.PI / 2 })
        {
            var (s, c) = Math.SinCos(0.35 + arm);
            spikes.At(40 * c, 40 * s).ShouldBe(spikes.AlongAt(40), 1e-12);
        }
        var (s45, c45) = Math.SinCos(0.35 + (Math.PI / 4));
        spikes.At(40 * c45, 40 * s45).ShouldBeLessThan(1e-12);
        spikes.PixelMean(40 * c45, 40 * s45).ShouldBe(0.0);
        // Far out it falls as u^-gamma.
        (spikes.AlongAt(800) / spikes.AlongAt(1600)).ShouldBe(Math.Pow(2.0, 1.5), 0.01);
        // Its reach is where its line falls to the fraction.
        spikes.AlongAt(spikes.RadiusAtFraction(1e-5)).ShouldBe(1e-5, 1e-9);
        default(DiffractionSpikes).IsNone.ShouldBeTrue();
        // Unused (cos, sin) of the first line keep the test honest that the angle is the first line's.
        (cos * cos + sin * sin).ShouldBe(1.0, 1e-12);
    }

    [Fact]
    public void AProfileWithoutSpikesDrawsEveryPixelAsBeforeAndOneWithSpikesAddsThem()
    {
        var plain = new StarProfile(StarProfileFamily.Moffat, 3.0, 2.5, 0.9, 0.4, Outer: new OuterHalo(0.01, 6.0, 1.2));
        var spikes = new DiffractionSpikes(0.2, 2, 0.003, 4.0, 1.2, 2.0);
        var spiked = plain with { Spikes = spikes };
        for (var y = -30; y <= 30; y += 7)
        {
            for (var x = -30; x <= 30; x += 5)
            {
                var before = plain.PixelMean(x, y, 0.3, -0.2);
                (plain with { Spikes = default }).PixelMean(x, y, 0.3, -0.2).ShouldBe(before);
                spiked.PixelMean(x, y, 0.3, -0.2).ShouldBe(before + spikes.PixelMean(x - 0.3, y + 0.2), 1e-15);
            }
        }
        spiked.RadiusAtFraction(1e-6).ShouldBeGreaterThan(plain.RadiusAtFraction(1e-6));
    }

    [Fact]
    public void AStarsSpikesStandAtTheirShareOfTheClipThreeTopRadiiOut()
    {
        var draw = new StarSpikeDraw(0.5, PsfFwhmPx: 2.5);
        foreach (var (u0, u1, u2) in new[] { (0.0, 0.0, 0.0), (1.0, 1.0, 1.0), (0.3, 0.7, 0.5) })
        {
            var spikes = draw.For(topPx: 9.0, clipOverPeak: 0.01, u0, u1, u2);
            var at3 = Math.Exp(Math.Log(StarSpikeDraw.MinAt3Top) + ((Math.Log(StarSpikeDraw.MaxAt3Top) - Math.Log(StarSpikeDraw.MinAt3Top)) * u0));
            spikes.AlongAt(27.0).ShouldBe(at3 * 0.01, 1e-12);
            spikes.AngleRad.ShouldBe(0.5);
            spikes.Lines.ShouldBe(StarSpikeDraw.Lines);
            spikes.WidthPx.ShouldBeGreaterThanOrEqualTo(1.0);
        }
    }

    /// <summary>The field's six stars, each with its own spike angle (<paramref name="anglesPerStar"/>, in Stars' order) when given,
    /// else all at <paramref name="spikeAngle"/>, none with spikes when that is null too.</summary>
    private static float[] Field(double? spikeAngle, int seed, double[]? anglesPerStar = null)
    {
        const int W = 700;
        var plane = new float[W * W];
        var rng = new Random(seed);
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = (float)(0.05 * StarInjectionGaussian(rng));
        }
        // Wide enough that its top (where its rings fall under a quarter of its core) is StarSpikeDraw.MinTopPx or more.
        var round = StarProfile.Round(StarProfileFamily.Moffat, 6.0, 2.5);
        for (var s = 0; s < Stars.Length; s++)
        {
            var (cx, cy) = Stars[s];
            var angle = anglesPerStar is { } per ? per[s] : spikeAngle;
            var profile = angle is { } a ? round with { Spikes = new DiffractionSpikes(a, 2, 0.002, 4.0, 1.2, 2.0) } : round;
            var prepared = profile.Prepare();
            for (var y = (int)cy - 60; y <= cy + 60; y++)
            {
                for (var x = (int)cx - 60; x <= cx + 60; x++)
                {
                    plane[(y * W) + x] += (float)(1000.0 * prepared.PixelMean(x, y, cx, cy));
                }
            }
        }
        return plane;
    }

    private static double StarInjectionGaussian(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    private static readonly (double X, double Y)[] Stars =
        [(150.0, 150.0), (350.0, 160.0), (550.0, 150.0), (150.0, 450.0), (350.0, 470.0), (550.0, 450.0)];

    [Fact]
    public void TheSessionsSpikeAngleIsReadOffItsOwnBrightStarsAndNoneWhereTheyShowNone()
    {
        const double angle = 20.0 * Math.PI / 180.0;
        var reading = StarSpikeDraw.Measure([Field(angle, 3)], 700, 700, null, Stars).ShouldNotBeNull("six spiked stars show their spikes");
        reading.AngleRad.ShouldBe(angle, 1.0 * Math.PI / 180.0);
        reading.Stars.ShouldBe(6);
        reading.Coherence.ShouldBeGreaterThan(0.95);
        // The same angle a quarter turn on is the same four spikes.
        StarSpikeDraw.Measure([Field(angle + (Math.PI / 2), 3)], 700, 700, null, Stars).ShouldNotBeNull().AngleRad.ShouldBe(angle, 1.0 * Math.PI / 180.0);
        StarSpikeDraw.Measure([Field(null, 3)], 700, 700, null, Stars).ShouldBeNull("round stars in noise show no spikes");
    }

    /// <summary>
    /// R14's export of HD 70414 2026-02-20 threw in <c>RingPixels</c>: a bright star whose rings reach the frame's edge passed
    /// the reach check, and the rounded centre with the ring one pixel past the outer radius stepped a pixel off the frame.
    /// One spiked star is swept toward each edge (half pixels at d = 40 to 60 px from it, whole pixels from 61 to 140) and
    /// read at every place.
    /// </summary>
    [Fact]
    public void AStarWhoseRingsReachTheFramesEdgeIsReadWithoutSteppingOffIt()
    {
        const int W = 300;
        var profile = StarProfile.Round(StarProfileFamily.Moffat, 6.0, 2.5) with { Spikes = new DiffractionSpikes(0.35, 2, 0.002, 4.0, 1.2, 2.0) };
        var prepared = profile.Prepare();
        // An absent mask the size of the frame: its indexer checks the column, so a pixel stepped off the left or right edge
        // throws as the top and bottom do, instead of reading the next row's pixel.
        var absent = new BitMatrix(W, W);
        var plane = new float[W * W];
        // Half pixel places over d = 40 to 60, whole pixels from 61 to 140. The ring centre is (int)Math.Round(c), which rounds
        // half to even, so only some half pixel places round up; the one that stepped off the frame in the export is d = 50.5
        // (cx = 249.5 rounds up to 250), and it is met here. Of this star, the old unclamped loop steps off only the right and
        // bottom edges (at d = 50.5); the left and top legs guard the same clamp but do not pin it.
        var places = Enumerable.Range(0, 41).Select(static k => 40.0 + (0.5 * k)).Concat(Enumerable.Range(61, 80).Select(static k => (double)k));
        foreach (var d in places)
        {
            foreach (var (cx, cy) in new[] { (W - d, 150.0), (150.0, W - d), (d - 1.0, 150.0), (150.0, d - 1.0) })
            {
                Array.Clear(plane);
                for (var y = Math.Max(0, (int)cy - 60); y <= Math.Min(W - 1, (int)cy + 60); y++)
                {
                    for (var x = Math.Max(0, (int)cx - 60); x <= Math.Min(W - 1, (int)cx + 60); x++)
                    {
                        plane[(y * W) + x] += (float)(1000.0 * prepared.PixelMean(x, y, cx, cy));
                    }
                }
                Should.NotThrow(() => StarSpikeDraw.Read([plane], W, W, absent, [(cx, cy)]), $"a star at ({cx}, {cy})");
            }
        }
    }

    [Fact]
    public void AStarListedAgainIsReadOnceAndARefusedReadingSaysHowNearItCame()
    {
        // A catalogue's extra rows of a star (lambda Cen has seven on Running Chicken 2026-02-20), a few pixels off its centre and
        // listed right after it, are passed over, so the reading is the one of each star once.
        var field = Field(20.0 * Math.PI / 180.0, 3);
        var listedAgain = Stars.SelectMany(static s => new[] { s, (s.X + 3.0, s.Y - 2.0), (s.X - 20.0, s.Y + 10.0) }).ToArray();
        StarSpikeDraw.Read([field], 700, 700, null, listedAgain).ShouldBe(StarSpikeDraw.Read([field], 700, 700, null, Stars));
        // Six stars spiked at scattered angles: each votes, they disagree, so a reading is given with its numbers and Measure refuses it.
        var scattered = Field(null, 3, [10.0, 25.0, 40.0, 55.0, 70.0, 85.0]);
        var refused = StarSpikeDraw.Read([scattered], 700, 700, null, Stars).ShouldNotBeNull("stars with spikes vote, at whatever angle");
        refused.ShowsSpikes.ShouldBeFalse();
        refused.Coherence.ShouldBeLessThan(StarSpikeDraw.MinCoherence);
        StarSpikeDraw.Measure([scattered], 700, 700, null, Stars).ShouldBeNull();
        // Round stars in noise: nothing stands out, so Measure refuses them too.
        StarSpikeDraw.Measure([Field(null, 3)], 700, 700, null, Stars).ShouldBeNull();
    }

    [Fact]
    public void ASpikeDrawnUnderATaperStandsAtItsShareThreeTopRadiiOutWhereTheTaperLeavesEnough()
    {
        var draw = new StarSpikeDraw(0.5, PsfFwhmPx: 2.5);
        const double clip = 0.01, taperPx = 128.0;
        double At3(double top, out DiffractionSpikes spikes)
        {
            spikes = draw.For(top, clip, 0.5, 0.5, 0.5, taperPx);
            return spikes.AlongAt(3.0 * top);
        }
        var share = draw.For(9.0, clip, 0.5, 0.5, 0.5).AlongAt(27.0);
        // Where the taper at three top radii is still at least a quarter, the share is met.
        foreach (var top in new[] { 20.0, 35.0, 38.0 })
        {
            At3(top, out _).ShouldBe(share, 1e-12);
        }
        // Past 39 px the divisor stays at the quarter: the share times the taper over it, a ramp and no step.
        At3(40.0, out var forty).ShouldBe(share * forty.Taper(120.0) / StarSpikeDraw.MinTaperToSolve, 1e-12);
        At3(40.0, out _).ShouldBeLessThan(share);
        // Either side of the bound the light is continuous.
        At3(39.0, out _).ShouldBe(share, 1e-12);
        At3(39.2, out _).ShouldBe(share, share * 0.05);
        // A top whose three radii lie past the taper has no light there.
        At3(43.0, out _).ShouldBe(0.0);
    }

    [Fact]
    public void AChromaticGiantsHaloGrowsBluerOutwardAndItsTopChannelKeepsItsTop()
    {
        var giants = new GiantStarDraw(1.0) { Chromatic = true, AureoleBetaRange = (1.0, 1.8), AureoleAt3TopRange = (0.001, 0.02) };
        var shape = new GiantShape(TopPx: 10.0, CoreScale: 0.3, CoreBeta: 3.0, AureoleBeta: 1.4, AureoleAt3Top: 0.01);
        var u = new double[GiantStarDraw.LookNumbers];
        u[0] = 1.0;
        var profiles = giants.LookedProfiles(shape, 3, top: 0, shape.LightAt(shape.TopPx), spikes: null, u);
        profiles[0].ShouldBe(shape.Profile, "the red channel sets the top, so its aureole is the shape's");
        profiles[1].Outer.Beta.ShouldBe(shape.AureoleBeta - GiantStarDraw.MaxGreenBetaShift, 1e-12);
        profiles[2].Outer.Beta.ShouldBe(shape.AureoleBeta - GiantStarDraw.MaxBlueBetaShift, 1e-12);
        // Every channel's aureole stands at the drawn share of its own light at the top three top radii out, so the colour there
        // is about the star's (within the aureole's own share of the top light, a percent or two), and blue over red grows
        // outward from it.
        for (var c = 0; c < 3; c++)
        {
            var channelShape = shape with { AureoleBeta = profiles[c].Outer.Beta };
            (channelShape.AureoleAt(30.0) / channelShape.LightAt(10.0)).ShouldBe(shape.AureoleAt3Top, 1e-9);
            profiles[c].Outer.AtRadius(30.0).ShouldBe(profiles[0].Outer.AtRadius(30.0), 0.03 * profiles[0].Outer.AtRadius(30.0));
        }
        var near = profiles[2].Outer.AtRadius(40.0) / profiles[0].Outer.AtRadius(40.0);
        var far = profiles[2].Outer.AtRadius(150.0) / profiles[0].Outer.AtRadius(150.0);
        far.ShouldBeGreaterThan(near);
        near.ShouldBeGreaterThan(1.0);
    }

    [Fact]
    public void AChannelNotShiftedKeepsTheShapesAureoleWhateverItsExponentAndTheFloorNeverSteepensABluerOne()
    {
        // An aureole shallower than the floor: with a pedestal and spikes but no Chromatic, no channel is shifted, so each keeps
        // the shape's exponent and the top still meets the clip where lightAtTop put it (review of #2699: the floor once raised
        // every channel, the top among them, to MinChannelAureoleBeta).
        var low = new GiantShape(TopPx: 10.0, CoreScale: 0.3, CoreBeta: 3.0, AureoleBeta: 0.2, AureoleAt3Top: 0.01);
        var u = new double[GiantStarDraw.LookNumbers];
        Array.Fill(u, 0.5);
        var spikes = new StarSpikeDraw(0.3, 2.5);
        var lightAtTop = low.LightAt(low.TopPx);
        var plain = new GiantStarDraw(1.0) { Pedestal = true }.LookedProfiles(low, 3, top: 1, lightAtTop, spikes, u);
        foreach (var p in plain)
        {
            p.Outer.Beta.ShouldBe(low.AureoleBeta);
            (p with { Spikes = default, Outer = p.Outer with { Table = default } }).ShouldBe(low.Profile);
        }
        // With Chromatic, the top keeps the shape's exponent, and the channels bluer than it are floored no higher than it.
        var chromatic = new GiantStarDraw(1.0) { Chromatic = true }.LookedProfiles(low, 3, top: 0, lightAtTop, spikes: null, u);
        chromatic[0].ShouldBe(low.Profile);
        chromatic[1].Outer.Beta.ShouldBe(low.AureoleBeta);
        chromatic[2].Outer.Beta.ShouldBe(low.AureoleBeta);
        // Just over the floor, a bluer channel is floored at it, and so at or under the top's exponent.
        var near = low with { AureoleBeta = 0.35 };
        u[0] = 1.0;
        var floored = new GiantStarDraw(1.0) { Chromatic = true }.LookedProfiles(near, 3, top: 0, near.LightAt(near.TopPx), spikes: null, u);
        floored[0].Outer.Beta.ShouldBe(0.35);
        floored[1].Outer.Beta.ShouldBe(GiantStarDraw.MinChannelAureoleBeta);
        floored[2].Outer.Beta.ShouldBe(GiantStarDraw.MinChannelAureoleBeta);
    }

    [Fact]
    public void ATaperedSpikeEndsSoftlyAtItsTaperAndIsUntouchedInsideIt()
    {
        var open = new DiffractionSpikes(AngleRad: 0.0, Lines: 2, Fraction: 0.05, AlphaPx: 6.0, Gamma: 0.9, WidthPx: 2.0);
        var tapered = open with { TaperPx = StarInjection.MaxRadiusPx };
        var from = DiffractionSpikes.TaperStart * StarInjection.MaxRadiusPx;
        foreach (var u in new[] { 0.0, 10.0, 50.0, from - 1.0 })
        {
            tapered.AlongAt(u).ShouldBe(open.AlongAt(u));
            tapered.PixelMean(u, 0.3).ShouldBe(open.PixelMean(u, 0.3));
        }
        tapered.AlongAt(from).ShouldBe(open.AlongAt(from));
        var last = double.PositiveInfinity;
        for (var u = from; u <= StarInjection.MaxRadiusPx; u += 2.0)
        {
            var value = tapered.AlongAt(u);
            value.ShouldBeLessThanOrEqualTo(last);
            last = value;
        }
        tapered.AlongAt(StarInjection.MaxRadiusPx - 1.0).ShouldBeLessThan(0.005 * open.AlongAt(StarInjection.MaxRadiusPx - 1.0));
        tapered.AlongAt(StarInjection.MaxRadiusPx).ShouldBe(0.0);
        tapered.At(0.0, StarInjection.MaxRadiusPx + 20.0).ShouldBe(0.0);
        tapered.RadiusAtFraction(1e-9).ShouldBe(StarInjection.MaxRadiusPx);
        open.RadiusAtFraction(1e-9).ShouldBeGreaterThan(StarInjection.MaxRadiusPx);
        // The same pixels drawn through a profile's prepared form and through the spikes alone, to the bit.
        var profile = new StarProfile(StarProfileFamily.Moffat, 3.0, 2.5, 0.9, 0.4) with { Spikes = tapered };
        var bare = profile with { Spikes = default };
        for (var x = -130; x <= 130; x += 13)
        {
            profile.PixelMean(x, 0, 0.0, 0.0).ShouldBe(bare.PixelMean(x, 0, 0.0, 0.0) + tapered.PixelMean(x, 0.0), 1e-15);
        }
    }

    [Fact]
    public void WithSpikesReadsItsThreeNumbersWhateverItDrawsAndSpikesEveryChannelAlike()
    {
        var draw = new StarSpikeDraw(0.4, 2.5);
        var profile = new StarProfile(StarProfileFamily.Moffat, 3.0, 2.5, 0.9, 0.4);
        var clipped = new InjectedStar(50, 60, [4.0, 6.0, 2.0], [profile, profile, profile], Saturated: true, [0.9, 0.9, double.PositiveInfinity]);
        var (rng, reference) = (new Random(3), new Random(3));
        var spiked = DatasetDegradationExporter.WithSpikes(clipped, draw, rng);
        var set = spiked.Profiles[0].Spikes;
        set.IsNone.ShouldBeFalse();
        spiked.Profiles.ShouldAllBe(p => p.Spikes == set, "every channel carries the same spikes");
        set.AngleRad.ShouldBe(0.4);
        set.TaperPx.ShouldBe(StarInjection.MaxRadiusPx);
        // Scaled to the brightest clipped channel, the green: its clip over its peak, where its profile falls to that.
        var (u0, u1, u2) = (reference.NextDouble(), reference.NextDouble(), reference.NextDouble());
        set.ShouldBe(draw.For(profile.RadiusAtFraction(0.9 / 6.0), 0.9 / 6.0, u0, u1, u2, StarInjection.MaxRadiusPx));
        rng.NextDouble().ShouldBe(reference.NextDouble());
        (spiked with { Profiles = clipped.Profiles }).ShouldBe(clipped, "nothing but the spikes changes");
        // A star with a reach of its own is tapered there.
        DatasetDegradationExporter.WithSpikes(clipped with { ReachPx = 300 }, draw, new Random(3)).Profiles[0].Spikes.TaperPx.ShouldBe(300.0);

        // A star with no clipped channel comes back as it went, and the stream still moves by three numbers.
        var unclipped = clipped with { ClipLevels = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity] };
        (rng, reference) = (new Random(5), new Random(5));
        DatasetDegradationExporter.WithSpikes(unclipped, draw, rng).ShouldBeSameAs(unclipped);
        reference.NextDouble();
        reference.NextDouble();
        reference.NextDouble();
        rng.NextDouble().ShouldBe(reference.NextDouble());
    }

    [Fact]
    public void AGiantsPedestalIsFlatToItsRadiusThenGoneAndItsLooksLeaveTheGiantsOwnStreamAlone()
    {
        var table = GiantStarDraw.PedestalTable(0.003, 20.0);
        table[0].ShouldBe(0.003f, 1e-9f);
        table[10].ShouldBeGreaterThan(0.0029f);
        table[20].ShouldBe(0.0015f, 1e-6f);
        table[^1].ShouldBeLessThan(0.003f * 1e-3f);

        float[][] below = [.. Enumerable.Range(0, 3).Select(static _ => Enumerable.Repeat(0.01f, Size * Size).ToArray())];
        var plain = new GiantStarDraw(1.0);
        var looked = plain with { Chromatic = true, Pedestal = true };
        var (a, b) = (new Random(7), new Random(7));
        var spikes = new StarSpikeDraw(0.3, 2.5);
        var star = looked.Draw(a, Size, below, null, [1.0, 0.8, 0.6], [0.9, 0.9, 0.9], spikes: spikes, looks: new Random(1)).ShouldNotBeNull();
        var bare = plain.Draw(b, Size, below, null, [1.0, 0.8, 0.6], [0.9, 0.9, 0.9]).ShouldNotBeNull();
        a.NextDouble().ShouldBe(b.NextDouble(), "the looks come from a stream of their own");
        (star.X, star.Y).ShouldBe((bare.X, bare.Y));
        star.Amplitudes.ShouldBe(bare.Amplitudes);
        star.Profiles.ShouldAllBe(p => !p.Spikes.IsNone && !p.Outer.Table.IsDefaultOrEmpty);
        Should.Throw<ArgumentNullException>(() => looked.Draw(new Random(7), Size, below, null, [1.0, 0.8, 0.6], [0.9, 0.9, 0.9]));
    }

    [Fact]
    public void AGiantOnPlainGroundStandsAtItsFaintestTry()
    {
        // A ramp: brighter to the right, so the faintest try is the leftmost one.
        float[][] ramp = [.. Enumerable.Range(0, 1).Select(static _ => Enumerable.Range(0, Size * Size).Select(static i => (float)(0.001 * (i % Size))).ToArray())];
        var draw = new GiantStarDraw(1.0) { OnFaintestBackground = true };
        var rng = new Random(11);
        var star = draw.Draw(rng, Size, ramp, null, [1.0], [0.9]).ShouldNotBeNull();
        // The same tries, read again from the same stream.
        var tries = new Random(11);
        tries.NextDouble();
        draw.DrawShape(tries);
        var span = Size - (2 * GiantStarDraw.EdgeMarginPx) - 1;
        var xs = Enumerable.Range(0, GiantStarDraw.PlaceTries).Select(_ =>
        {
            var x = GiantStarDraw.EdgeMarginPx + (span * tries.NextDouble());
            tries.NextDouble();
            return x;
        }).ToArray();
        star.X.ShouldBe(xs.Min());
        Should.Throw<InvalidOperationException>(() => (draw with { OnBrightestBackground = true }).Draw(new Random(1), Size, ramp, null, [1.0], [0.9]));
    }

    private static float[][] Zero(int channels) => [.. Enumerable.Range(0, channels).Select(static _ => new float[Size * Size])];

    private static double RingMean(float[] plane, double cx, double cy)
    {
        var (sum, n) = (0.0, 0);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                if (r >= 36 && r < 44)
                {
                    (sum, n) = (sum + plane[(y * Size) + x], n + 1);
                }
            }
        }
        return sum / n;
    }

    [Fact]
    public void ANebulaLitFromOffItsStarKeepsItsLevelOnTheStarsRingAndOneLitFromItIsAsBefore()
    {
        double[] sigma = [2.0, 3.0, 4.0];
        var before = Zero(3);
        var asBefore = new ReflectionNebulae(1.0, []).AddTo(before, Size, sigma, null, null, new Random(11)).ShouldNotBeNull();
        var zeroOffset = Zero(3);
        var still = new ReflectionNebulae(1.0, []) { OffsetScales = (0.0, 0.0) }.AddTo(zeroOffset, Size, sigma, null, null, new Random(11)).ShouldNotBeNull();
        for (var c = 0; c < 3; c++)
        {
            zeroOffset[c].ShouldBe(before[c], "no offset is R12's nebula, to the bit");
        }
        still.LightX.ShouldBeNull();
        asBefore.LightX.ShouldBeNull();

        var offLevel = Zero(3);
        var lit = new ReflectionNebulae(1.0, []) { OffsetScales = (1.0, 1.0) }.AddTo(offLevel, Size, sigma, null, null, new Random(11)).ShouldNotBeNull();
        var (lx, ly) = (lit.LightX.ShouldNotBeNull(), lit.LightY.ShouldNotBeNull());
        Math.Sqrt(((lx - lit.X) * (lx - lit.X)) + ((ly - lit.Y) * (ly - lit.Y))).ShouldBe(lit.ScalePx, 1e-9);
        // The ring 40 px from the STAR still holds the level drawn, within the texture's own spread over the ring.
        (RingMean(offLevel[2], lit.X, lit.Y) / sigma[2]).ShouldBe(lit.LevelSigma, 0.15 * lit.LevelSigma);
    }

    [Fact]
    public void AWideColouredNebulaReachesPastTheBlueAndTheDefaultStaysThePleiades()
    {
        var reds = Enumerable.Range(0, 40).Select(seed =>
            new ReflectionNebulae(1.0, []) { WideColour = true }.AddTo(Zero(3), Size, [1.0, 1.0, 1.0], null, null, new Random(seed))?.Colour[0]).OfType<double>().ToArray();
        reds.Max().ShouldBeGreaterThan(1.0, "some nebulae drawn redder than blue");
        reds.ShouldAllBe(r => r >= ReflectionNebulae.WideRedOverBlue.Min && r <= ReflectionNebulae.WideRedOverBlue.Max);
        var plain = Enumerable.Range(0, 40).Select(seed =>
            new ReflectionNebulae(1.0, []).AddTo(Zero(3), Size, [1.0, 1.0, 1.0], null, null, new Random(seed))?.Colour[0]).OfType<double>().ToArray();
        plain.ShouldAllBe(r => r <= ReflectionNebulae.MaxRedOverBlue);
    }
}
