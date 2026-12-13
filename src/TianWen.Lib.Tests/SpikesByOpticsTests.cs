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

    [Theory]
    [InlineData("no-equals")]
    [InlineData("TestCam=")]
    [InlineData("=lens")]
    [InlineData("TestCam=prism")]
    [InlineData("TestCam=lens@abc")]
    [InlineData("TestCam=none@30")]
    [InlineData("ab=lens")]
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
