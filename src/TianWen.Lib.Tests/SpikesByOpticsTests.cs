using Shouldly;
using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2739: a session's spikes follow its optics (<see cref="SpikesByOptics"/>): the kind from the master's TELESCOP or an override,
/// one angle a session, a share drawn once a session and decided a star from the spikes' own stream, iris rays for a lens, and the
/// k-fold reading that finds an iris's rays.
/// </summary>
[Collection("Imaging")]
public class SpikesByOpticsTests
{
    [Theory]
    [InlineData("SWQ8", SpikeOptics.Reflector)]
    [InlineData("swq8", SpikeOptics.Reflector)]
    [InlineData("", SpikeOptics.Lens)]
    [InlineData("Samyang 135 f/2 ED", SpikeOptics.Lens)]
    [InlineData("SAMYANG 135mm", SpikeOptics.Lens)]
    [InlineData("SH61 EDPH", SpikeOptics.None)]
    [InlineData("WO RC51", SpikeOptics.None)]
    [InlineData("Some Unlisted Scope", SpikeOptics.None)]
    public void TheKindComesFromTheMastersTelescope(string telescope, SpikeOptics expected)
        => SpikesByOptics.KindOf(OpticalSystems.Classify(telescope)).ShouldBe(expected);

    [Theory]
    [InlineData("TestCam=reflector", "TestCam", SpikeOptics.Reflector, null)]
    [InlineData("Omega Cen=lens@12.5", "Omega Cen", SpikeOptics.Lens, 12.5)]
    [InlineData("2026-02-20=NONE", "2026-02-20", SpikeOptics.None, null)]
    [InlineData("Run=reflector@-30", "Run", SpikeOptics.Reflector, -30.0)]
    public void AnOverrideNamesASessionByFilterAndTakesAKindAndAnAngle(string text, string filter, SpikeOptics kind, double? angle)
    {
        SpikeOpticsOverride.TryParse(text, out var parsed, out var error).ShouldBeTrue(error);
        parsed.ShouldBe(new SpikeOpticsOverride(filter, kind, angle));
        var named = parsed.ShouldNotBeNull();
        named.Matches("QHYCCD-QHY294C_x_" + filter.ToUpperInvariant() + "_y").ShouldBeTrue("a case-insensitive substring of the session id, as --session matches");
        named.Matches("QHYCCD-QHY294C_x_y").ShouldBeFalse();
    }

    /// <summary>#2761: the archive's own cards. The two ZS61 masters of 2024-10-02 name no telescope at 289 mm and draw none; the
    /// unnamed 130, 24 and 25 mm ones are lenses.</summary>
    [Theory]
    [InlineData("", 289, SpikeOptics.None, 9)]
    [InlineData("", 138, SpikeOptics.None, 9)]
    [InlineData("", 0, SpikeOptics.None, 9)]
    [InlineData("", -1, SpikeOptics.None, 9)]
    [InlineData("", 130, SpikeOptics.Lens, 9)]
    [InlineData("", 24, SpikeOptics.Lens, 8)]
    [InlineData("Samyang 135 f/2 ED", 130, SpikeOptics.Lens, 9)]
    [InlineData("SAMYANG 135mm", 130, SpikeOptics.Lens, 9)]
    [InlineData("SAMYANG 35mm", 36, SpikeOptics.Lens, 8)]
    [InlineData("SAMYANG 35mm", 0, SpikeOptics.Lens, 8)]
    [InlineData("SWQ8", 600, SpikeOptics.Reflector, 9)]
    [InlineData("WO ZS61", 369, SpikeOptics.None, 9)]
    [InlineData("SH61 EDPH", 270, SpikeOptics.None, 9)]
    public void TheMeasuredOpticsReadTheFocalLengthWhereNoTelescopeIsNamed(string telescope, int focalLengthMm, SpikeOptics kind, int blades)
        => SpikesByOptics.Measured(telescope, focalLengthMm).ShouldBe((kind, blades));

    [Theory]
    [InlineData("Orion-Wide=lens8", 8, null)]
    [InlineData("Orion-Wide=LENS9@3.5", 9, 3.5)]
    [InlineData("Orion-Wide=lens", null, null)]
    public void AnOverrideGivesALensItsBlades(string text, int? blades, double? angle)
    {
        SpikeOpticsOverride.TryParse(text, out var parsed, out var error).ShouldBeTrue(error);
        parsed.ShouldBe(new SpikeOpticsOverride("Orion-Wide", SpikeOptics.Lens, angle) { Blades = blades });
    }

    /// <summary>#1241: the rays the archive's bright stars show. A spider's spikes keep one width; a lens's open with distance, the 135 mm
    /// lens's eighteen less than a wide lens's eight; each ray's light three top radii out is its range's.</summary>
    [Theory]
    [InlineData(4, 0.008, 0.021, false, 1.3, 3.0)]
    [InlineData(8, 0.002, 0.02, true, 1.9, 3.0)]
    [InlineData(18, 0.0005, 0.015, true, StarSpikeDraw.MinGamma, StarSpikeDraw.MaxGamma)]
    public void TheMeasuredRaysHaveTheirOpticsLightAndShape(int fold, double faintest, double brightest, bool opens, double gentlest, double steepest)
    {
        var draw = SpikesByOptics.AsMeasured(new StarSpikeDraw(0.1, 2.5) { LineCount = SpikesByOptics.LinesForFold(fold) });
        foreach (var (u, light) in new[] { (0.0, faintest), (1.0, brightest) })
        {
            var ray = draw.For(9.0, 0.01, u, 0.5, 0.5);
            ray.AlongAt(27.0).ShouldBe(light * 0.01, 1e-6 * light);
            (ray.FanRad > 0.0).ShouldBe(opens);
            (ray.FanRad * 180.0 / Math.PI).ShouldBeLessThan(360.0 / fold, "a fan is narrower than the gap between two");
        }
        // The fall: one power law u^-gamma, so with the top 9 px the light 3 top radii out over the light 7 out is 5^(gamma / 2) (the
        // profile is (1 + (u / 9)^2)^(-gamma / 2)). The photos' fade is 1.7 fold near the star and 17 fold far out, which one
        // exponent meets only approximately: the range brackets the four-vane ray's middle, and a regression of Fall moves these.
        foreach (var (u1, gamma) in new[] { (0.0, gentlest), (1.0, steepest) })
        {
            var ray = draw.For(9.0, 0.01, 0.5, u1, 0.5);
            ray.Gamma.ShouldBe(gamma, 1e-9);
            (ray.AlongAt(27.0) / ray.AlongAt(63.0)).ShouldBe(Math.Pow(5.0, 0.5 * gamma), 1e-6 * Math.Pow(5.0, 0.5 * gamma), "it fades outward");
        }
    }

    /// <summary>A fan's width across grows with the distance along it; with no fan the spikes are what they were, to the bit.</summary>
    [Fact]
    public void AFanOpensWithDistanceAndNoneIsTheSpikeAsBefore()
    {
        var spike = new DiffractionSpikes(0.0, 2, 0.01, 6.0, 1.2, 2.0);
        var fan = spike with { FanRad = 0.3 };
        // Half the ridge's light at half the width: sqrt(2^2 + (0.3 * 40)^2) / 2 = 6.08 px across, 40 px out.
        fan.At(40.0, 0.5 * Math.Sqrt(4.0 + 144.0)).ShouldBe(0.5 * fan.AlongAt(40.0), 1e-9);
        fan.At(10.0, 0.5 * Math.Sqrt(4.0 + 9.0)).ShouldBe(0.5 * fan.AlongAt(10.0), 1e-9);
        fan.AlongAt(40.0).ShouldBe(spike.AlongAt(40.0));
        fan.PixelMean(40.0, 8.0).ShouldBeGreaterThan(0.1 * fan.AlongAt(40.0));
        spike.PixelMean(40.0, 8.0).ShouldBe(0.0);
        (spike with { FanRad = 0.0 }).At(17.0, 1.3).ShouldBe(spike.At(17.0, 1.3));
    }

    [Theory]
    [InlineData("no-equals")]
    [InlineData("TestCam=")]
    [InlineData("=lens")]
    [InlineData("TestCam=prism")]
    [InlineData("TestCam=lens@abc")]
    [InlineData("TestCam=none@30")]
    [InlineData("ab=lens")]
    [InlineData("TestCam=lens4")]
    [InlineData("TestCam=lens13")]
    [InlineData("TestCam=lens8x")]
    [InlineData("TestCam=reflector4")]
    [InlineData("TestCam=2")]
    public void ABadOverrideIsRefusedWithTheReason(string text)
    {
        SpikeOpticsOverride.TryParse(text, out var parsed, out var error).ShouldBeFalse();
        parsed.ShouldBeNull();
        error.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public void ASessionsAngleIsDrawnOnceFromItsOwnStreamAndDiffersBetweenSessions()
    {
        double Angle(int sessionSeed, int fold = 4) => SpikesByOptics.DrawAngleRad(SpikesByOptics.SessionStream(sessionSeed), fold);
        // The same session is the same angle however often asked, so every draw of every cell shares it.
        Angle(1234).ShouldBe(Angle(1234));
        var angles = Enumerable.Range(1, 200).Select(s => Angle(s * 7919)).ToArray();
        angles.ShouldAllBe(static a => a >= 0.0 && a < Math.PI / 2.0, "four spikes: [0, 90) degrees");
        angles.Distinct().Count().ShouldBeGreaterThan(190, "two sessions draw different angles");
        Math.Abs(angles.Average() - (Math.PI / 4.0)).ShouldBeLessThan(0.1, "uniform over the quarter turn");
        // An 18-ray iris repeats every 20 degrees.
        Enumerable.Range(1, 50).Select(s => Angle(s, 18)).ShouldAllBe(static a => a >= 0.0 && a < Math.PI / 9.0);
    }

    [Fact]
    public void ASessionsShareIsDrawnOnceInTenToTwentyPercentByDefaultAndInTheGivenRange()
    {
        var shares = Enumerable.Range(1, 300).Select(s => SpikesByOptics.DrawShare(SpikesByOptics.SessionStream(s), SpikesByOptics.DefaultShare)).ToArray();
        shares.ShouldAllBe(static s => s >= 0.10 && s <= 0.20);
        (shares.Max() - shares.Min()).ShouldBeGreaterThan(0.08, "drawn across the range, not one value");
        SpikesByOptics.DrawShare(SpikesByOptics.SessionStream(5), (0.3, 0.3)).ShouldBe(0.3);
        SpikesByOptics.IsShareRange((0.1, 0.2)).ShouldBeTrue();
        SpikesByOptics.IsShareRange((0.2, 0.1)).ShouldBeFalse();
        SpikesByOptics.IsShareRange((0.0, 0.2)).ShouldBeFalse();
        SpikesByOptics.IsShareRange((0.1, 1.5)).ShouldBeFalse();
    }

    /// <summary>A drawn star that clips with a profile wide enough for its top to be <see cref="StarSpikeDraw.MinTopPx"/> or more.</summary>
    private static InjectedStar Clipped(double topScale)
    {
        var profile = StarProfile.Round(StarProfileFamily.Moffat, topScale, 2.5);
        return new InjectedStar(10.0, 10.0, [1000.0, 800.0, 600.0], [profile, profile, profile], Saturated: true, ClipLevels: [100.0, 100.0, 100.0]);
    }

    [Fact]
    public void AStarCarriesSpikesAtTheSessionsShareAndEveryStarTakesTheSameNumbersWhetherOrNot()
    {
        var draw = new StarSpikeDraw(0.4, 2.5) { Share = 0.15 };
        var wide = Clipped(6.0);
        var rng = new Random(7);
        var reference = new Random(7);
        var carried = 0;
        const int Stars = 4000;
        for (var i = 0; i < Stars; i++)
        {
            var star = DatasetDegradationExporter.WithSpikes(wide, draw, rng);
            if (star.Profiles[0].Spikes.IsNone is false)
            {
                carried++;
            }
            for (var k = 0; k < StarSpikeDraw.NumbersWithShare; k++)
            {
                reference.NextDouble();
            }
            // Spiked or not, the stream stands where four numbers a star leave it.
            rng.NextDouble().ShouldBe(reference.NextDouble(), $"star {i}");
        }
        ((double)carried / Stars).ShouldBe(0.15, 0.025);
        // Without a share, R14's three numbers a star and every star spiked.
        var every = new StarSpikeDraw(0.4, 2.5);
        var rngEvery = new Random(7);
        DatasetDegradationExporter.WithSpikes(wide, every, rngEvery).Profiles[0].Spikes.IsNone.ShouldBeFalse();
        var three = new Random(7);
        for (var k = 0; k < StarSpikeDraw.Numbers; k++)
        {
            three.NextDouble();
        }
        rngEvery.NextDouble().ShouldBe(three.NextDouble());
    }

    [Fact]
    public void AStarWhoseTopIsUnderTheMinimumCarriesNoneWhateverTheShare()
    {
        var narrow = Clipped(1.0);
        StarSpikeDraw.MinTopPx.ShouldBe(4);
        var draw = new StarSpikeDraw(0.4, 2.5) { Share = 1.0 };
        var rng = new Random(3);
        for (var i = 0; i < 50; i++)
        {
            DatasetDegradationExporter.WithSpikes(narrow, draw, rng).Profiles[0].Spikes.IsNone.ShouldBeTrue();
        }
        DatasetDegradationExporter.WithSpikes(Clipped(6.0), draw, rng).Profiles[0].Spikes.IsNone.ShouldBeFalse();
    }

    [Theory]
    [InlineData(9, 9, 18)]
    [InlineData(7, 7, 14)]
    [InlineData(5, 5, 10)]
    [InlineData(8, 4, 8)]
    [InlineData(6, 3, 6)]
    [InlineData(12, 6, 12)]
    public void AnOddBladeCountGivesTwiceAsManyRaysAndAnEvenOneAsMany(int blades, int lines, int rays)
    {
        SpikesByOptics.LinesForBlades(blades).ShouldBe(lines);
        SpikesByOptics.RaysForBlades(blades).ShouldBe(rays);
        SpikesByOptics.IrisFolds.ShouldContain(rays, "every iris of 5 to 12 blades is one of the folds read");
        // The star draws exactly that many lines.
        new StarSpikeDraw(0.1, 2.5) { LineCount = lines }.For(9.0, 0.01, 0.5, 0.5, 0.5).Lines.ShouldBe(lines);
    }

    [Fact]
    public void ALensDrawsIrisLinesAndAReflectorTheFourVaneTwo()
    {
        var iris = new StarSpikeDraw(0.1, 2.5) { LineCount = SpikesByOptics.LinesForBlades(SpikesByOptics.DefaultBlades) };
        iris.For(9.0, 0.01, 0.5, 0.5, 0.5).Lines.ShouldBe(9);
        new StarSpikeDraw(0.1, 2.5).For(9.0, 0.01, 0.5, 0.5, 0.5).Lines.ShouldBe(StarSpikeDraw.Lines);
        SpikesByOptics.LinesForFold(18).ShouldBe(9);
        SpikesByOptics.LinesForFold(4).ShouldBe(StarSpikeDraw.Lines);
        Should.Throw<ArgumentOutOfRangeException>(() => SpikesByOptics.LinesForBlades(2));
    }

    private static readonly (double X, double Y)[] Stars =
        [(150.0, 150.0), (350.0, 160.0), (550.0, 150.0), (150.0, 450.0), (350.0, 470.0), (550.0, 450.0)];

    /// <summary>Six wide round stars in noise, each with <paramref name="lines"/> spike lines at <paramref name="angle"/> (none when null).</summary>
    private static float[] Field(double? angle, int lines, int seed)
    {
        const int W = 700;
        var plane = new float[W * W];
        var rng = new Random(seed);
        for (var i = 0; i < plane.Length; i++)
        {
            var u1 = 1.0 - rng.NextDouble();
            plane[i] = (float)(0.05 * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * rng.NextDouble()));
        }
        var round = StarProfile.Round(StarProfileFamily.Moffat, 6.0, 2.5);
        var profile = angle is { } a ? round with { Spikes = new DiffractionSpikes(a, lines, 0.002, 4.0, 1.2, 2.0) } : round;
        var prepared = profile.Prepare();
        foreach (var (cx, cy) in Stars)
        {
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

    [Fact]
    public void TheKFoldReadFindsADrawn18RayStarsFoldAndAngleAndFour_FoldReadsAsBefore()
    {
        var angle = 7.0 * Math.PI / 180.0;
        var iris = Field(angle, lines: 9, seed: 3);
        var reading = StarSpikeDraw.MeasureBestFold([iris], 700, 700, null, Stars, SpikesByOptics.IrisFolds).ShouldNotBeNull("six 18-ray stars show their rays");
        reading.Fold.ShouldBe(18);
        reading.AngleRad.ShouldBe(angle, 1.0 * Math.PI / 180.0);
        reading.Coherence.ShouldBeGreaterThan(0.9);
        // Read at its own fold alone the angle is the same; the fold's period is 20 degrees.
        var at18 = StarSpikeDraw.Measure([iris], 700, 700, null, Stars, fold: 18).ShouldNotBeNull();
        at18.AngleRad.ShouldBe(reading.AngleRad);
        StarSpikeDraw.Measure([Field(angle + (Math.PI / 9.0), 9, 3)], 700, 700, null, Stars, 18).ShouldNotBeNull().AngleRad.ShouldBe(angle, 1.0 * Math.PI / 180.0);
        // Round stars show no fold.
        StarSpikeDraw.MeasureBestFold([Field(null, 0, 3)], 700, 700, null, Stars, SpikesByOptics.IrisFolds).ShouldBeNull();

        // Fold 4 is the default and reads as before, to the bit, on a four-vane field.
        var vanes = Field(20.0 * Math.PI / 180.0, lines: 2, seed: 3);
        var asBefore = StarSpikeDraw.Read([vanes], 700, 700, null, Stars);
        var atFour = StarSpikeDraw.Read([vanes], 700, 700, null, Stars, fold: 4);
        atFour.ShouldBe(asBefore);
        atFour.ShouldNotBeNull().Fold.ShouldBe(4);
        atFour.AngleRad.ShouldBe(20.0 * Math.PI / 180.0, 1.0 * Math.PI / 180.0);
        // And a four-vane field is not an iris's: the 18-fold read finds nothing in it that shows spikes.
        StarSpikeDraw.Measure([vanes], 700, 700, null, Stars, fold: 18).ShouldBeNull();
        Should.Throw<ArgumentOutOfRangeException>(() => StarSpikeDraw.Read([vanes], 700, 700, null, Stars, fold: 1));
    }
}
