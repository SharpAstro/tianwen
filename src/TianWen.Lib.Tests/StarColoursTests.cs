using System;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The colours drawn stars have (#1241, <see cref="StarColours"/>).</summary>
public class StarColoursTests
{
    private static FittedStar Star(float significance, float r, float g, float b, bool saturated = false)
        => new FittedStar(10f, 10f, significance, r + g + b, 1f, 0.1f, 0.001f, StarFitOutcome.Subtracted, saturated, false, float.NaN, float.NaN, false, float.NaN,
            StarFitModel.Moffat, [r, g, b]);

    /// <summary>A field of one colour, red to green to blue 2 : 4 : 1, whose faint stars were fitted to noise: each takes the colour
    /// of a well measured star and keeps its own light; the well measured and the saturated stars stay as they are.</summary>
    [Fact]
    public void AFaintStarTakesAWellMeasuredStarsColourAndKeepsItsLight()
    {
        var rng = new Random(4);
        ImmutableArray<FittedStar> catalogue =
        [
            .. Enumerable.Range(0, 400).Select(i => Star(30f + i, 0.2f, 0.4f, 0.1f)),
            .. Enumerable.Range(0, 1000).Select(_ => Star(7f, 0.02f + (0.03f * rng.NextSingle()), (0.08f * rng.NextSingle()) - 0.005f, 0.03f * rng.NextSingle())),
            Star(9f, 0.05f, 0f, 0.05f, saturated: true),
        ];
        var reading = StarColours.FromWellMeasured(catalogue, 3, new Random(1));
        reading.Donors.ShouldBe(100, "the faintest quarter of the well measured");
        reading.Recoloured.ShouldBe(1000);
        for (var i = 0; i < catalogue.Length; i++)
        {
            var (before, after) = (catalogue[i].ChannelAmplitudes, reading.Catalogue[i].ChannelAmplitudes);
            if (i is < 400 or 1400)
            {
                after.SequenceEqual(before).ShouldBeTrue();
                continue;
            }
            after.Sum().ShouldBe(before.Sum(), 1e-6f);
            (after[0] / after[1]).ShouldBe(0.5f, 1e-4f);
            (after[2] / after[1]).ShouldBe(0.25f, 1e-4f);
        }
    }

    /// <summary>A bright star found on the second pass, its green gone into a neighbour's subtraction, gives its colour to none and
    /// takes a well measured one.</summary>
    [Fact]
    public void ASecondPassStarNeitherGivesNorKeepsItsColour()
    {
        ImmutableArray<FittedStar> catalogue =
        [
            .. Enumerable.Repeat(Star(40f, 0.2f, 0.4f, 0.1f), 60),
            .. Enumerable.Repeat(Star(31f, 0.3f, 0.001f, 0.3f) with { SecondPass = true }, 60),
            .. Enumerable.Repeat(Star(7f, 0.02f, 0.01f, 0.03f), 200),
        ];
        var reading = StarColours.FromWellMeasured(catalogue, 3, new Random(1));
        reading.Donors.ShouldBe(StarColours.MinDonors);
        reading.Recoloured.ShouldBe(260);
        reading.Catalogue.ShouldAllBe(static s => Math.Abs((s.ChannelAmplitudes[0] / s.ChannelAmplitudes[1]) - 0.5f) < 1e-4f);
    }

    [Fact]
    public void TooFewWellMeasuredStarsOrOneChannelChangeNothing()
    {
        ImmutableArray<FittedStar> few = [.. Enumerable.Repeat(Star(40f, 0.2f, 0.4f, 0.1f), StarColours.MinDonors - 1), Star(7f, 0.1f, 0f, 0.1f)];
        StarColours.FromWellMeasured(few, 3, new Random(1)).ShouldBe(new StarColourReading(few, 0, 0));
        ImmutableArray<FittedStar> mono = [.. Enumerable.Repeat(Star(40f, 0.2f, 0.4f, 0.1f) with { ChannelAmplitudes = [0.3f] }, 80), Star(7f, 0f, 0f, 0f) with { ChannelAmplitudes = [0.1f] }];
        StarColours.FromWellMeasured(mono, 1, new Random(1)).ShouldBe(new StarColourReading(mono, 0, 0));
    }
}
