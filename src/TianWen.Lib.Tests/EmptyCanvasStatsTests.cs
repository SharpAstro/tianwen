using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The empty canvas round a picture is no sky (<see cref="Image.CanvasToLeaveOut"/>). A mosaic's panels never fill the rectangle they are joined in, and a stack of moved photos has an empty border too. Those pixels are zeros, and
/// as long as the numbers that a stretch is solved from counted them, a mosaic with a quarter of it empty was drawn with two thirds of its sky's contrast, and one with more than half of it empty was not drawn at all.
/// </summary>
public class EmptyCanvasStatsTests
{
    private const int Side = 400;
    private const float Bin = 1f / 65535f;

    // The sky of three colours, and its grain: of many bins of the histogram, and of two, which is read again on a finer one.
    private static readonly float[] Levels = [0.010f, 0.012f, 0.008f];

    [Theory]
    [InlineData(6, 4e-4f)]      // 6 % of the whole is empty, as round a stack of moved photos
    [InlineData(31, 4e-4f)]     // a quarter
    [InlineData(31, 4e-5f)]
    [InlineData(83, 4e-4f)]     // half
    [InlineData(130, 4e-4f)]    // 63 %
    [InlineData(130, 4e-5f)]
    public async Task APictureHasTheSameNumbersOnACanvas(int margin, float grain)
    {
        var (bare, onCanvas) = (Picture(grain, margin: 0), Picture(grain, margin));

        var expected = StretchSolver.CollectPerChannelStats(bare, 3);
        ShouldBeTheSame(StretchSolver.CollectPerChannelStats(onCanvas, 3), expected);
        ShouldBeTheSame([.. Enumerable.Range(0, 3).Select(c => Numbers(onCanvas.GetPedestralMedianAndMADScaledToUnit(c)))], expected);
        ShouldBeTheSame([Numbers(await onCanvas.GetLumaStretchStatsAsync(TestContext.Current.CancellationToken))],
            [Numbers(await bare.GetLumaStretchStatsAsync(TestContext.Current.CancellationToken))]);

        // What an opened document takes, and the histogram that a display draws.
        var (stretch, histograms) = StretchSolver.CollectStats(onCanvas);
        ShouldBeTheSame(stretch, expected);
        StretchSolver.CollectChannelHistograms(onCanvas).Select(static colour => (int)colour.Total).ShouldBe([Side * Side, Side * Side, Side * Side]);
        for (var c = 0; c < 3; c++)
        {
            var (shown, alone) = (histograms[c], bare.Statistics(c));
            shown.Total.ShouldBe(Side * Side);
            shown.Histogram.AsSpan().SequenceEqual(alone.Histogram.AsSpan()).ShouldBeTrue("the bins are those of the picture");
            (shown.Median, shown.MAD).ShouldBe((alone.Median, alone.MAD));
            shown.Mean.ShouldBe(alone.Mean, tolerance: alone.Mean * 1e-5f);
            onCanvas.Statistics(c).Mean.ShouldBe(alone.Mean, tolerance: alone.Mean * 1e-5f);
            // And both at once for one plane, as a picture in black and white is opened.
            var (ofOne, numbersOfOne) = onCanvas.GetStats(c);
            (ofOne.Total, numbersOfOne).ShouldBe((shown.Total, stretch[c]));
            // The noise that a denoiser's strength goes by. On bins as coarse as two grains it depends by 1.5 % on where the bins begin.
            onCanvas.EstimateNoiseProfile()[c].ShouldBe(bare.EstimateNoiseProfile()[c], tolerance: bare.EstimateNoiseProfile()[c] * 0.03f);
            // The pedestal is the darkest pixel, which the canvas is.
            (onCanvas.Statistics(c, removePedestral: true).Mean - (bare.MinValue / Bin)).ShouldBe(bare.Statistics(c, removePedestral: true).Mean, tolerance: 0.05f);
        }
    }

    [Theory]
    [InlineData(4e-4f, -0.010f)]
    [InlineData(4e-5f, -0.010f)]
    [InlineData(4e-4f, -1.5f)]      // so far below nought that the canvas lies beyond the last bin over the pedestal, where nothing is counted and so nothing may be taken out
    [InlineData(4e-5f, -1.5f)]
    public void AndWhereTheSkyLiesAboutNoughtOrBelow(float grain, float lift)
    {
        // A levelled picture has pixels below nought. The canvas then lies in the midst of them, or over them, and not under them all, and the pedestal is the picture's own, so the numbers are the same to the last bit.
        var (bare, onCanvas) = (Picture(grain, margin: 0, lift: lift), Picture(grain, margin: 31, lift: lift));
        bare.MinValue.ShouldBeLessThan(0f);
        onCanvas.EstimateNoiseProfile().ToArray().ShouldBe(bare.EstimateNoiseProfile().ToArray());

        for (var c = 0; c < 3; c++)
        {
            // And once its stars are known.
            onCanvas.GetStarMaskedMedianAndMADScaledToUnit(c, new BitMatrix(onCanvas.Height, onCanvas.Width), pixelStride: 1)
                .ShouldBe(bare.GetStarMaskedMedianAndMADScaledToUnit(c, new BitMatrix(bare.Height, bare.Width), pixelStride: 1));
            onCanvas.GetPedestralMedianAndMADScaledToUnit(c).ShouldBe(bare.GetPedestralMedianAndMADScaledToUnit(c));
            var (shown, alone) = (onCanvas.Statistics(c, removePedestral: true), bare.Statistics(c, removePedestral: true));
            (shown.Total, shown.Median, shown.MAD).ShouldBe((alone.Total, alone.Median, alone.MAD));
            shown.Mean.ShouldBe(alone.Mean, tolerance: alone.Mean * 1e-5f);
        }
    }

    [Theory]
    [InlineData(StretchMode.Linked, 31)]
    [InlineData(StretchMode.Unlinked, 31)]
    [InlineData(StretchMode.Unlinked, 130)]
    public void APictureIsDrawnTheSameOnACanvas(StretchMode mode, int margin)
    {
        var (alone, mosaic) = (Drawn(Picture(4e-4f, margin: 0), mode), Drawn(Picture(4e-4f, margin), mode));

        var (most, sum) = (0, 0L);
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side * 4; x++)
            {
                var off = Math.Abs(alone[(y * Side * 4) + x] - mosaic[((y + margin) * (Side + (2 * margin)) * 4) + (margin * 4) + x]);
                (most, sum) = (Math.Max(most, off), sum + off);
            }
        }

        // A copy of the sums in Python: at most 1 level of 255, and 0.36 in the mean. With the canvas counted 27 and 5.8, for the sky's grain came out at 9 levels where it is 15; and with more
        // than half of it empty the whole picture came out white, the sky at level 252.
        most.ShouldBeLessThanOrEqualTo(2);
        (sum / (double)(Side * Side * 3)).ShouldBeLessThan(0.6);
    }

    [Fact]
    public void AFewDeadPixelsAtTheEdgeAreNoCanvas()
    {
        var picture = Picture(4e-4f, margin: 0);
        Blank(picture, 15);
        picture.CanvasToLeaveOut().ShouldBeNull();

        Blank(picture, 16);
        picture.CanvasToLeaveOut().ShouldNotBeNull().PopCount().ShouldBe(16);
    }

    [Theory]
    [InlineData(100, 0.05)]
    [InlineData(300, 0.14)]
    [InlineData(1000, 0.40)]    // a crowded field
    public void StarsOnBlackAreAPictureAsTheyAre(int count, double atLeastLit)
    {
        // What a star remover writes beside the starless picture: exact zeros round every star, and what is left out would be its sky.
        var (planes, random) = (Image.CreateChannelData(3, Side, Side), new Random(5));
        for (var star = 0; star < count; star++)
        {
            var (x, y) = (random.Next(5, Side - 5), random.Next(5, Side - 5));
            foreach (var plane in planes)
            {
                for (var i = 0; i < 81; i++)
                {
                    plane[y - 4 + (i / 9), x - 4 + (i % 9)] = 0.1f;
                }
            }
        }
        var stars = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, default);
        var lit = 0;
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                lit += planes[0][y, x] > 0f ? 1 : 0;
            }
        }
        lit.ShouldBeGreaterThan((int)(Side * Side * atLeastLit * 0.9), "premise: so much of it is lit");

        stars.CanvasToLeaveOut().ShouldBeNull();
        stars.Statistics(0).Total.ShouldBe(Side * Side);
    }

    [Fact]
    public void ASmallPictureOnALargeCanvasHasItsOwnNumbers()
    {
        // Under a tenth of the whole is picture, in pieces of a third of the width.
        var (bare, onCanvas) = (Picture(4e-4f, margin: 0), Picture(4e-4f, margin: 450));

        ShouldBeTheSame(StretchSolver.CollectPerChannelStats(onCanvas, 3), StretchSolver.CollectPerChannelStats(bare, 3));
        onCanvas.Statistics(0).Total.ShouldBe(Side * Side);
    }

    [Fact]
    public void ACamerasOwnFrameHasNoCanvas()
    {
        var mosaic = new Image([Picture(4e-4f, margin: 31).GetChannelArray(0)], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.RGGB });
        mosaic.CanvasToLeaveOut().ShouldBeNull();
        mosaic.Statistics(0).Total.ShouldBe(mosaic.Width * mosaic.Height);

        // Nor is one looked for where a live frame is read at every fourth pixel only.
        var frame = Picture(4e-4f, margin: 31);
        frame.CanvasToLeaveOut(pixelStride: 4).ShouldBeNull();

        // And a frame in colour, as a live view and the node's preview read it, counts what its sensor read as zero. As a picture on a canvas the same pixels are spread two thirds as far.
        StretchSolver.CollectFrameHistograms(frame).Select(static colour => (int)colour.Total).ShouldBe([462 * 462, 462 * 462, 462 * 462]);
        StretchSolver.CollectFrameStats(frame, 3)[0].Mad.ShouldBeGreaterThan(1.4f * StretchSolver.CollectPerChannelStats(frame, 3)[0].Mad);
    }

    [Fact]
    public void WhereACanvasHoldsNoNumberThereIsNothingToLeaveOut()
    {
        var (bare, drizzled) = (Picture(4e-4f, margin: 0), Picture(4e-4f, margin: 31, float.NaN));

        drizzled.CanvasToLeaveOut().ShouldBeNull();
        ShouldBeTheSame(StretchSolver.CollectPerChannelStats(drizzled, 3), StretchSolver.CollectPerChannelStats(bare, 3));
    }

    [Fact]
    public void ACanvasOfZerosAndOfNoNumberIsLeftOutOnce()
    {
        // What holds no number was never counted, so only the zeros are taken out. Taken out twice, a bin of the histogram would fall below nought.
        const int Margin = 31;
        var (bare, both) = (Picture(4e-4f, margin: 0), Picture(4e-4f, Margin));
        foreach (var plane in Enumerable.Range(0, 3).Select(both.GetChannelArray))
        {
            for (var y = both.Height - Margin; y < both.Height; y++)
            {
                for (var x = 0; x < both.Width; x++)
                {
                    plane[y, x] = float.NaN;
                }
            }
        }
        both.CanvasToLeaveOut().ShouldNotBeNull().PopCount().ShouldBe((both.Width * both.Height) - (Side * Side), "premise: both belong to the canvas");

        ShouldBeTheSame(StretchSolver.CollectPerChannelStats(both, 3), StretchSolver.CollectPerChannelStats(bare, 3));
        both.Statistics(0).Total.ShouldBe(Side * Side);
        both.Statistics(0).Histogram.AsSpan().SequenceEqual(bare.Statistics(0).Histogram.AsSpan()).ShouldBeTrue();
    }

    [Fact]
    public void AnEmptyPictureIsReadAsItWas()
    {
        var empty = new Image(Image.CreateChannelData(3, 64, 64), BitDepth.Float32, 1f, 0f, 0f, default);

        var (pedestal, median, mad) = empty.GetPedestralMedianAndMADScaledToUnit(0);

        (pedestal, median).ShouldBe((0f, 0f));
        mad.ShouldBe(0.5f * Bin, tolerance: Bin / 1000f);
    }

    // A pedestal and what lies over it are one level, whichever pixel is the darkest.
    private static void ShouldBeTheSame(ChannelStretchStats[] actual, ChannelStretchStats[] expected)
    {
        actual.Length.ShouldBe(expected.Length);
        for (var c = 0; c < actual.Length; c++)
        {
            (actual[c].Pedestal + actual[c].Median).ShouldBe(expected[c].Pedestal + expected[c].Median, tolerance: 1.5f * Bin, $"channel {c}'s median");
            actual[c].Mad.ShouldBe(expected[c].Mad, tolerance: expected[c].Mad * 0.03f, $"channel {c}'s spread");
        }
    }

    private static ChannelStretchStats Numbers((float Pedestal, float Median, float Mad) of) => new(of.Pedestal, of.Median, of.Mad);

    private static byte[] Drawn(Image picture, StretchMode mode)
    {
        var rgba = new byte[picture.Width * picture.Height * 4];
        picture.RenderStretchedRgba(StretchSolver.ComputeStretchUniforms(mode, StretchParameters.Default, StretchSolver.CollectPerChannelStats(picture, 3), lumaStats: null, picture.MaxValue), rgba);
        return rgba;
    }

    // The first pixels of the topmost row.
    private static void Blank(Image picture, int pixels)
    {
        for (var c = 0; c < picture.ChannelCount; c++)
        {
            Array.Clear(picture.GetChannelArray(c), 0, pixels);
        }
    }

    // The same sky each time, with so wide a canvas round it.
    private static Image Picture(float grain, int margin, float outside = 0f, float lift = 0f)
    {
        var (size, random, planes) = (Side + (2 * margin), new Random(11), Image.CreateChannelData(3, Side + (2 * margin), Side + (2 * margin)));
        var least = margin > 0 && outside == 0f ? 0f : float.MaxValue;
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    if (y < margin || x < margin || y >= size - margin || x >= size - margin)
                    {
                        planes[c][y, x] = outside;
                        continue;
                    }
                    var value = (float)(Levels[c] + lift + (grain * Math.Sqrt(-2 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble())));
                    planes[c][y, x] = value;
                    least = Math.Min(least, value);
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, least, 0f, default);
    }
}
