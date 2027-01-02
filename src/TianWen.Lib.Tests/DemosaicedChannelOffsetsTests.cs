using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="Image.DemosaicedChannelOffsetsAsync"/> demosaics only the ground of the stars it reads, and has to say what a reading of the whole
/// demosaiced frame says, to the bit: a stack places its colours by it, and its manifest keeps it.
/// </summary>
public class DemosaicedChannelOffsetsTests
{
    // Not a size another test's planes have, so that what the pool holds of it is this class's.
    private const int Width = 722, Height = 646;

    // (level, gain) per colour, R G B: the levels lie apart, so AHD's gains are none of them one.
    private static readonly (float Level, float Gain)[] Colours = [(1100f, 1.00f), (1500f, 0.85f), (900f, 0.55f)];

    // Some stand as near an edge as a star may to be read (17 px), where a demosaic does another thing than inside.
    private static readonly (int X, int Y)[] NearAnEdge =
        [(17, 120), (19, 300), (24, 470), (704, 147), (701, 251), (695, 355), (150, 17), (330, 21), (520, 28), (210, 628), (400, 624), (600, 619), (26, 28), (697, 618)];

    private static ImageMeta Meta(int offsetX, int offsetY, float? fullScale = null) => new(
        "synth", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(10),
        FrameType.Light, "", 3.76f, 3.76f, 500, FocuserPositions.None, Filter.Luminance, 1, 1,
        float.NaN, SensorType.RGGB, offsetX, offsetY, RowOrder.TopDown, float.NaN, float.NaN)
    {
        SensorFullScaleAdu = fullScale,
    };

    /// <summary>A mosaic of a night with its stars: noise, and stars of many widths and brightnesses, red and blue off green, red drawn a little larger.</summary>
    /// <param name="offsetX">The Bayer phase along x.</param>
    /// <param name="offsetY">The Bayer phase along y.</param>
    /// <param name="redOff">How far red lies to the right of green, px.</param>
    /// <param name="tooBright">So many of the stars stand over the full scale of 60,000 and are cut off there.</param>
    private static (Image Mosaic, StarList Stars) Night(int offsetX = 0, int offsetY = 0, double redOff = 0.31, int tooBright = 0)
    {
        var random = new Random(8);
        var places = new List<(double X, double Y)>();
        var stars = new ConcurrentBag<ImagedStar>();
        foreach (var (x, y) in NearAnEdge)
        {
            places.Add((x + random.NextDouble(), y + random.NextDouble()));
        }
        for (var y = 80; y < Height - 60; y += 104)
        {
            for (var x = 75; x < Width - 60; x += 97)
            {
                places.Add((x + (30 * random.NextDouble()), y + (30 * random.NextDouble())));
            }
        }

        var pattern = SensorType.RGGB.GetBayerPatternMatrix(offsetX, offsetY);
        var data = new float[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var noise = Math.Sqrt(-2d * Math.Log(1d - random.NextDouble())) * Math.Cos(2d * Math.PI * random.NextDouble());
                data[y, x] = Colours[pattern[y & 1, x & 1]].Level + (float)(12d * noise);
            }
        }
        for (var star = 0; star < places.Count; star++)
        {
            var (atX, atY) = places[star];
            var sigma = 1.2 + (1.3 * random.NextDouble());
            var peak = star < tooBright ? 90_000d : 4_000d + (26_000d * random.NextDouble());
            stars.Add(new ImagedStar(HFD: (float)(2.355 * sigma), StarFWHM: (float)(2.355 * sigma), SNR: 100f, Flux: (float)(peak * 2 * Math.PI * sigma * sigma),
                XCentroid: (float)atX, YCentroid: (float)atY, Ellipticity: 0f));
            for (var y = Math.Max(0, (int)atY - 14); y < Math.Min(Height, (int)atY + 15); y++)
            {
                for (var x = Math.Max(0, (int)atX - 24); x < Math.Min(Width, (int)atX + 25); x++)
                {
                    var colour = pattern[y & 1, x & 1];
                    var (offX, offY) = colour switch
                    {
                        0 => (redOff + (0.0015 * (atX - (Width / 2d))), 0.17 + (0.0015 * (atY - (Height / 2d)))),
                        2 => (-0.14, -0.09),
                        _ => (0d, 0d),
                    };
                    var (dx, dy) = (x - atX - offX, y - atY - offY);
                    data[y, x] = Math.Min(60_000f, data[y, x] + (float)(peak * Colours[colour].Gain * Math.Exp(-((dx * dx) + (dy * dy)) / (2d * sigma * sigma))));
                }
            }
        }
        return (new Image([data], BitDepth.Float32, 60_000f, 0f, 0f, Meta(offsetX, offsetY, fullScale: tooBright > 0 ? 60_000f : null)), new StarList(stars));
    }

    /// <summary>Both readings of <paramref name="night"/>, each on a frame of its own, so that neither finds what the other kept; what was never made reads as NaN.</summary>
    private static async Task<(ChannelOffsetsResult Whole, ChannelOffsetsResult Read, int Parts)> BothAsync(
        Func<(Image Mosaic, StarList Stars)> night, DebayerAlgorithm algorithm, ChannelOffsetOptions? options = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var (frame, stars) = night();
        var whole = (await frame.DebayerAsync(algorithm, cancellationToken: ct)).ChannelOffsets(stars, options: options);

        // Every plane the pool can hand out of this size, and more than it keeps.
        var planes = Enumerable.Range(0, 24).Select(_ => Array2DPool<float>.Rent(frame.Height, frame.Width)).ToArray();
        foreach (var plane in planes)
        {
            System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref plane[0, 0], plane.Length).Fill(float.NaN);
            Array2DPool<float>.Return(plane);
        }

        var (read, parts) = await night().Mosaic.ReadDemosaicedAsync(algorithm, stars, options, ct);
        return (whole, read, parts);
    }

    [Theory]
    [InlineData(DebayerAlgorithm.AHD, 0, 0)]
    [InlineData(DebayerAlgorithm.AHD, 1, 0)]
    [InlineData(DebayerAlgorithm.AHD, 0, 1)]
    [InlineData(DebayerAlgorithm.AHD, 1, 1)]
    [InlineData(DebayerAlgorithm.VNG, 0, 0)]
    [InlineData(DebayerAlgorithm.VNG, 1, 1)]
    [InlineData(DebayerAlgorithm.MHC, 0, 0)]
    [InlineData(DebayerAlgorithm.MHC, 1, 0)]
    [InlineData(DebayerAlgorithm.MHCHeld, 0, 0)]
    public async Task TheGroundOfTheStarsSaysWhatTheWholeFrameSaysToTheBit(DebayerAlgorithm algorithm, int offsetX, int offsetY)
    {
        var (whole, read, parts) = await BothAsync(() => Night(offsetX, offsetY), algorithm);

        whole.IsMeasured.ShouldBeTrue();
        whole.StarsUsed.ShouldBeGreaterThan(40, "of 49 stars, those nearest an edge among them");
        read.ShouldBe(whole);
        parts.ShouldBeGreaterThanOrEqualTo(whole.StarsUsed);
    }

    [Fact]
    public async Task APhotositeWithoutDataLeavesTheSameStarsOut()
    {
        (Image, StarList) WithHoles()
        {
            var night = Night();
            var data = night.Mosaic.GetChannelArray(0);
            foreach (var (x, y) in NearAnEdge.Take(6))
            {
                data[y + 3, x + 2] = float.NaN;
            }
            return night;
        }

        var (whole, read, parts) = await BothAsync(WithHoles, DebayerAlgorithm.AHD);

        whole.IsMeasured.ShouldBeTrue();
        read.ShouldBe(whole);
        parts.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task WhereTheBrightestStarsAreNoUseTheGroundOfMoreIsMade()
    {
        var options = new ChannelOffsetOptions { MaxStars = 12 };

        var (whole, read, parts) = await BothAsync(() => Night(tooBright: 10), DebayerAlgorithm.AHD, options);

        whole.StarsUsed.ShouldBe(12);
        read.ShouldBe(whole);
        parts.ShouldBeGreaterThan(12, "the ten that are cut off have their ground, and are no use");
    }

    // A part reaches 7 px off its star, for every law on the way to the settled one. Red here lies 3.5 and the lens's share.
    [Theory]
    [InlineData(DebayerAlgorithm.AHD)]
    [InlineData(DebayerAlgorithm.MHC)]
    public async Task AColourPixelsOffItsStarsIsStillReadFromTheParts(DebayerAlgorithm algorithm)
    {
        var options = new ChannelOffsetOptions { MaxOffsetPx = 12f };

        var (whole, read, parts) = await BothAsync(() => Night(redOff: 3.5), algorithm, options);

        whole.Red.Dx.ShouldBeGreaterThan(3d);
        read.ShouldBe(whole);
        parts.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task AColourFurtherOffThanAPartReachesIsReadOnTheWholeFrame()
    {
        var options = new ChannelOffsetOptions { MaxOffsetPx = 12f };

        var (whole, read, parts) = await BothAsync(() => Night(redOff: 8.6), DebayerAlgorithm.MHC, options);

        whole.Red.Dx.ShouldBeGreaterThan(7d);
        read.ShouldBe(whole);
        parts.ShouldBe(0);
    }

    [Fact]
    public async Task WhereThePartsWouldBeNoLessWorkTheWholeFrameIsDemosaiced()
    {
        // As many stars as on the whole night, on a quarter of it: their list is the whole night's, and those beyond the edge read nothing.
        Image Quarter()
        {
            var night = Night().Mosaic.GetChannelArray(0);
            var data = new float[Height / 2, Width / 2];
            for (var y = 0; y < Height / 2; y++)
            {
                for (var x = 0; x < Width / 2; x++)
                {
                    data[y, x] = night[y, x];
                }
            }
            return new Image([data], BitDepth.Float32, 60_000f, 0f, 0f, Meta(0, 0));
        }
        var ct = TestContext.Current.CancellationToken;
        var stars = Night().Stars;

        var whole = (await Quarter().DebayerAsync(DebayerAlgorithm.AHD, cancellationToken: ct)).ChannelOffsets(stars);
        var (read, parts) = await Quarter().ReadDemosaicedAsync(DebayerAlgorithm.AHD, stars, options: null, ct);

        whole.IsMeasured.ShouldBeTrue();
        read.ShouldBe(whole);
        parts.ShouldBe(0);
    }

    /// <summary>In the work on one of as many frames as there are threads, the ground of the stars is demosaiced on that frame's own thread, and says the same.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TheGroundOfTheStarsIsDemosaicedOnTheFramesOwnThread()
    {
        var ct = TestContext.Current.CancellationToken;
        var (mosaic, stars) = Night();
        var alone = await Night().Mosaic.ReadDemosaicedAsync(DebayerAlgorithm.AHD, stars, options: null, ct);
        alone.Parts.ShouldBeGreaterThan(40, "premise: the ground of the stars is read, one by one");
        var threads = new ThreadsAtWork();
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The other frames are only under way, and none of them ends before: this one would have its thread.
        var read = await SideBySide.SelectAsync([.. Enumerable.Range(0, Environment.ProcessorCount)], Environment.ProcessorCount, async (frame, stop) =>
        {
            if (frame > 0)
            {
                await done.Task.WaitAsync(stop);
                return alone;
            }
            try
            {
                return await threads.CountAsync(() => mosaic.ReadDemosaicedAsync(DebayerAlgorithm.AHD, stars, options: null, stop));
            }
            finally
            {
                done.SetResult();
            }
        }, ct).ToListAsync(ct);

        read[0].ShouldBe(alone);
        threads.Most.ShouldBe(1);
    }

    [Fact]
    public async Task AFrameOfThreePlanesIsReadAsItIsAndAMonoFrameReadsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (night, stars) = Night();
        var colour = await night.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: ct);
        var mono = new Image([night.GetChannelArray(0)], BitDepth.Float32, 60_000f, 0f, 0f, Meta(0, 0) with { SensorType = SensorType.Monochrome });

        (await colour.DemosaicedChannelOffsetsAsync(DebayerAlgorithm.AHD, stars, cancellationToken: ct)).ShouldBe(colour.ChannelOffsets(stars));
        (await mono.DemosaicedChannelOffsetsAsync(DebayerAlgorithm.AHD, stars, cancellationToken: ct)).IsMeasured.ShouldBeFalse();
    }

    // The star finding once had a demosaic before it, and that order was kept because a demosaic could change the frame it was given.
    [Theory]
    [InlineData(1f)]
    [InlineData(60_000f)]
    public async Task TheStarsAreTheSameWhetherTheFrameWasDemosaicedBeforeOrNot(float per)
    {
        Image OnScale()
        {
            var data = Night().Mosaic.GetChannelArray(0);
            foreach (ref var value in System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref data[0, 0], data.Length))
            {
                value /= per;
            }
            return new Image([data], BitDepth.Float32, 60_000f / per, 0f, 0f, Meta(0, 0));
        }
        var ct = TestContext.Current.CancellationToken;
        var after = OnScale();
        _ = await after.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: ct);
        _ = await after.DebayerAsync(DebayerAlgorithm.AHD, cancellationToken: ct);

        var fresh = await FoundAsync(OnScale());
        var demosaicedBefore = await FoundAsync(after);

        fresh.Length.ShouldBeGreaterThanOrEqualTo(20);
        demosaicedBefore.SequenceEqual(fresh).ShouldBeTrue();

        async Task<ImagedStar[]> FoundAsync(Image mosaic)
        {
            var (stars, _) = await FrameRegistration.FindStarsAsync(mosaic, 5f, 20, cancellationToken: ct);
            return [.. stars.OrderBy(s => s.YCentroid).ThenBy(s => s.XCentroid)];
        }
    }
}
