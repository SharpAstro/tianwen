using System;
using System.IO;
using System.Threading.Tasks;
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
/// The runaway needs a real plate (a refill smoother than a bright nebula's grain): a 384 px crop of that master round the
/// star (its header cut to the cards that describe the pixels) shows it, and fails on the code before the fix. Beside it, a
/// premise check (the measure the sweep reads falls over a smooth fill; it passes with or without the fix) and the guard (the
/// sweep reads the noise once, and the report reads that same noise).
/// </summary>
public class HoleSweepNoiseTests
{
    private const string EtaCarinaeCrop = "eta-Carinae-2022-12-24-hole-sweep-crop";

    [Fact(Timeout = 180_000)]
    public async Task ABrightStarsRefillOnEtaCarinaeDoesNotGrowRoundByRound()
    {
        var ct = TestContext.Current.CancellationToken;
        var image = await SharedTestData.ExtractGZippedFitsImageAsync(EtaCarinaeCrop, cancellationToken: ct);

        var plate = await ClassicalStarRemover.BuildAsync(image, cancellationToken: ct);

        // The star sits at the crop's centre. Its refill grew round by round with the noise read again each round: of the
        // 5,652 pixels 15 to 45 px from it, 4,631 were inpainted with the noise read again (the builder at #2834's merge),
        // 2,466 with it read once (2026-12-19). The bound sits between them.
        const int c = 192;
        var (ring, filled) = (0, 0);
        for (var y = c - 45; y <= c + 45; y++)
        {
            for (var x = c - 45; x <= c + 45; x++)
            {
                var r2 = (x - c) * (x - c) + (y - c) * (y - c);
                if (r2 >= 15 * 15 && r2 < 45 * 45)
                {
                    ring++;
                    filled += plate.Inpainted[y, x] ? 1 : 0;
                }
            }
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"inpainted 15 to 45 px from the star: {filled} of {ring}");
        filled.ShouldBeLessThan(3_500, "the bright star's refill stays near its own reach rather than growing over the nebula");
    }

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
    public void TheCapsNoiseMapIsWorkingMemoryWrittenWhole()
    {
        const int w = 1024;
        const float sigma = 0.01f;
        var rng = new Random(7);
        // Noise correlated as a master's is, each pixel the mean of a 2 x 2 patch: white noise does not fit the model the
        // map is read under, and no map is made.
        var white = new float[(w + 1) * (w + 1)];
        for (var i = 0; i < white.Length; i++)
        {
            white[i] = sigma * (float)Gaussian(rng);
        }
        var plane = new float[w * w];
        for (var y = 0; y < w; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = y * (w + 1) + x;
                plane[y * w + x] = 0.1f + (white[i] + white[i + 1] + white[i + w + 1] + white[i + w + 2]) / 4f;
            }
        }
        var block = PointSourceFinder.SkyBlockFor(2.5);
        var rms = new float[w * w];

        // What the cap writes, from a map that starts as NaN: a pixel the map left unwritten would keep its spread of 1.
        using (ScratchMemory.HoldStartsAsNaN())
        {
            Array.Fill(rms, 1f);
            PointSourceFinder.CapByDifferenceNoise(rms, plane, w, w, null, block);
        }
        rms.ShouldAllBe(v => v < 2f * sigma);

        // The differences' own lists cost the same in both readings, so what the cap allocates over them is the map's.
        var differences = AllocationReadings.Least(
            () => PointSourceFinder.DifferenceNoise(plane, w, w, null).PixelSigma > 0 ? 1 : 0, out _, out _);
        var cap = AllocationReadings.Least(
            () =>
            {
                PointSourceFinder.CapByDifferenceNoise(rms, plane, w, w, null, block);
                return 0;
            },
            out _, out var readings);

        TestContext.Current.TestOutputHelper?.WriteLine($"cap {string.Join(", ", readings)} B, the differences alone {differences} B");
        (cap - differences).ShouldBeLessThan(w * w * sizeof(float) / 4);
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
