using System;
using System.IO;
using Shouldly;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The plate builder's hole sweep reads one noise for all its rounds, before the first (#2203). Read again each round, the
/// noise counted the round before's refills, which are smoother than the grain they replace: it fell round every refill, so
/// the next round's test there was stricter and its refill wider. On eta Carinae 2022-12-24 a bright star's refill grew 12,
/// 18 and 40 px over three rounds as the noise read at its centre fell from 0.0029 to 0.0009, filling a disc of the nebula.
/// The runaway needs a real plate (a refill smoother than a bright nebula's grain), so these tests hold its two halves: the
/// first is a premise check (the measure the sweep reads falls over a smooth fill; it passes with or without the fix), the
/// second is the guard (the sweep reads the noise once, and the report reads that same noise).
/// </summary>
public class HoleSweepNoiseTests
{
    [Fact]
    public void ASmoothFillLowersTheNoiseTheSweepsMeasureReadsOverIt()
    {
        const int w = 256;
        const float sigma = 0.01f;
        var rng = new Random(7);
        var plane = new float[w * w];
        for (var y = 0; y < w; y++)
        {
            for (var x = 0; x < w; x++)
            {
                // A refill 18 px in radius drawn with a third of the grain, as the eta Carinae refills were.
                var inFill = (x - 128) * (x - 128) + (y - 128) * (y - 128) <= 18 * 18;
                plane[y * w + x] = 0.1f + (inFill ? sigma / 3f : sigma) * (float)Gaussian(rng);
            }
        }
        // The measure ClassicalStarRemover's ChannelRms takes: the background map's spread, capped by the pixel-to-pixel
        // differences.
        var block = PointSourceFinder.SkyBlockFor(2.5);
        var rms = new float[w * w];
        BackgroundMap.Estimate(plane, w, w, null, new BackgroundMapOptions(BlockSize: block)).FillRms(rms);
        PointSourceFinder.CapByDifferenceNoise(rms, plane, w, w, null, block);

        TestContext.Current.TestOutputHelper?.WriteLine($"noise read at the fill's centre {rms[128 * w + 128]:G4}, beside it {rms[128 * w + 20]:G4}; true {sigma}");
        rms[128 * w + 128].ShouldBeLessThan(0.75f * sigma);
        rms[128 * w + 20].ShouldBeInRange(0.9f * sigma, 1.1f * sigma);
    }

    [Fact]
    public void TheHoleSweepReadsItsNoiseOnceBeforeItsRounds()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } root)
        {
            return;
        }
        var text = File.ReadAllText(Path.Combine(root, "TianWen.Lib", "Imaging", "StarRemoval", "ClassicalStarRemover.cs"));
        var start = text.IndexOf("private int SweepHoles(", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(0, "the sweep was renamed: point this guard at it");
        var end = text.IndexOf("\n        private ", start + 1, StringComparison.Ordinal);
        var body = text[start..end];

        var read = body.IndexOf("ChannelRms(", StringComparison.Ordinal);
        var rounds = body.IndexOf("round < HoleSweepRounds", StringComparison.Ordinal);
        read.ShouldBeGreaterThan(0, "the sweep reads its noise through ChannelRms");
        rounds.ShouldBeGreaterThan(0, "the sweep runs HoleSweepRounds rounds");
        read.ShouldBeLessThan(rounds, "the noise is read once, before the rounds");
        body.IndexOf("ChannelRms(", read + 1, StringComparison.Ordinal).ShouldBe(-1, "and not again inside them");
        body.ShouldContain("_channelRms = ChannelRms()", customMessage: "the report reads the noise the sweep read");
        text.Split("_channelRms = ChannelRms()").Length.ShouldBe(2, "and nothing re-reads it after the sweep");
    }

    private static double Gaussian(Random rng) => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
}
