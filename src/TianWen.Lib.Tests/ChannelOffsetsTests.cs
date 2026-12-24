using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="Image.ChannelOffsets"/> reads a colour's offset from green on the stars: a synthetic field with a KNOWN shift per colour,
/// sampled to a Bayer mosaic (every phase) and debayered, read back to 0.02 px.
/// </summary>
/// <remarks>
/// Synthetic because the truth has to be exact: each colour's field is rendered at the star's position plus that colour's own shift,
/// and the photosite then takes the colour its place in the 2 x 2 cell gives it. Red goes the M83 table's way (+0.28, +0.15 px) and
/// blue the opposite (-0.15, -0.08 px), which is the sign of atmospheric dispersion; the colours also differ in level and gain, as a
/// sensor's do, so a centroid that confused them would read a shift of its own.
/// </remarks>
public class ChannelOffsetsTests(ITestOutputHelper output)
{
    private const int Size = 260;
    private const int GridStep = 40;
    private const float Sigma = 1.9f;
    private const float Amplitude = 9000f;
    private const float Noise = 4f;
    private const double Tolerance = 0.02;
    private const double Middle = (Size - 1) / 2d;

    private static readonly (double Dx, double Dy) RedShift = (0.28, 0.15);
    private static readonly (double Dx, double Dy) BlueShift = (-0.15, -0.08);

    // (level, gain) per colour, R G B: the sky is brighter and the stars fainter in the colours the sensor is less sensitive to.
    private static readonly (float Level, float Gain)[] Colours = [(1100f, 1.00f), (1500f, 0.85f), (900f, 0.55f)];

    private static ImageMeta Meta(int offsetX, int offsetY) => new(
        "synth", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10),
        FrameType.Light, "", 3.76f, 3.76f, 500, FocuserPositions.None, Filter.Luminance, 1, 1,
        float.NaN, SensorType.RGGB, offsetX, offsetY, RowOrder.TopDown, float.NaN, float.NaN);

    /// <summary>Stars on a grid, each at a sub-pixel position of its own so no phase of the cell is favoured.</summary>
    private static List<(double X, double Y)> StarPositions(int count)
    {
        var positions = new List<(double, double)>();
        var rnd = new Random(1993);
        for (var gy = 0; gy < 6 && positions.Count < count; gy++)
        {
            for (var gx = 0; gx < 6 && positions.Count < count; gx++)
            {
                positions.Add((GridStep * (gx + 1) + rnd.NextDouble(), GridStep * (gy + 1) + rnd.NextDouble()));
            }
        }

        return positions;
    }

    private static float Field(int x, int y, int colour, (double Dx, double Dy) shift, List<(double X, double Y)> stars)
    {
        var (level, gain) = Colours[colour];
        var value = (double)level;
        foreach (var (sx, sy) in stars)
        {
            var dx = x - (sx + shift.Dx);
            var dy = y - (sy + shift.Dy);
            value += Amplitude * gain * Math.Exp(-((dx * dx) + (dy * dy)) / (2d * Sigma * Sigma));
        }

        return (float)value;
    }

    private static (double Dx, double Dy) ShiftOf(int colour, double scale) => colour switch
    {
        0 => (RedShift.Dx * scale, RedShift.Dy * scale),
        2 => (BlueShift.Dx * scale, BlueShift.Dy * scale),
        _ => (0d, 0d),
    };

    private static Image Mosaic(int offsetX, int offsetY, List<(double X, double Y)> stars, double shiftScale = 1d, double redLarger = 0d)
    {
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(offsetX, offsetY);
        var rnd = new Random(7);
        var data = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var colour = pattern[y & 1, x & 1];
                var drawn = colour == 0 && redLarger != 0d ? stars.ConvertAll(s => (s.X + (redLarger * (s.X - Middle)), s.Y + (redLarger * (s.Y - Middle)))) : stars;
                data[y, x] = Field(x, y, colour, ShiftOf(colour, shiftScale), drawn) + (float)(Noise * Gaussian(rnd));
            }
        }

        return new Image([data], BitDepth.Float32, Amplitude + 1500f, 0f, 0f, Meta(offsetX, offsetY));
    }

    private static double Gaussian(Random rnd)
        => Math.Sqrt(-2d * Math.Log(1d - rnd.NextDouble())) * Math.Cos(2d * Math.PI * rnd.NextDouble());

    private static void ShouldRead(ChannelOffsetsResult result, double scale = 1d)
    {
        result.IsMeasured.ShouldBeTrue();
        result.Green.Dx.ShouldBe(0d);
        result.Green.Dy.ShouldBe(0d);
        result.StarsUsed.ShouldBeGreaterThanOrEqualTo(20);

        var red = ShiftOf(0, scale);
        var blue = ShiftOf(2, scale);
        result.Red.Dx.ShouldBe(red.Dx, Tolerance);
        result.Red.Dy.ShouldBe(red.Dy, Tolerance);
        result.Blue.Dx.ShouldBe(blue.Dx, Tolerance);
        result.Blue.Dy.ShouldBe(blue.Dy, Tolerance);
    }

    [Theory]
    [InlineData(0, 0)] // RGGB
    [InlineData(1, 0)] // GRBG
    [InlineData(0, 1)] // GBRG
    [InlineData(1, 1)] // BGGR
    public async Task AMosaicReadsRedAndBlueBackToTheirKnownShifts(int offsetX, int offsetY)
    {
        var mosaic = Mosaic(offsetX, offsetY, StarPositions(36));
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);
        stars.Count.ShouldBeGreaterThanOrEqualTo(20);

        ShouldRead(mosaic.ChannelOffsets(stars));
    }

    // #2916: a lens draws red larger than green, here by 1 %, 1.8 px in the corners. A star over 1 px off was once taken for a wrong one and left out.
    [Theory]
    [InlineData(0.01)]
    [InlineData(-0.01)]
    [InlineData(0.002)]
    public async Task AColourTheLensDrawsLargerIsReadOutToTheCorners(double larger)
    {
        var mosaic = Mosaic(0, 0, StarPositions(36), redLarger: larger);
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);

        var read = mosaic.ChannelOffsets(stars);

        output.WriteLine($"{read.StarsUsed} of {stars.Count} stars; red {read.Red.Larger * 100:0.0000} % (error {read.Red.LargerError * 100:0.0000}), blue {read.Blue.Larger * 100:0.0000} %");
        read.StarsUsed.ShouldBeGreaterThanOrEqualTo(stars.Count - 3);
        read.Red.Larger.ShouldBe(larger, 1e-4);
        read.Blue.Larger.ShouldBe(0d, 1e-4);
        read.Red.LargerError.ShouldBeLessThan(1e-4);
        // The offset is the one at the middle of the stars; at the frame's middle it is the colour's own.
        var shifts = ChannelShifts.From(read, new Vector3((float)read.Red.Larger, 0f, 0f));
        ((double)shifts.Red.X).ShouldBe(RedShift.Dx, Tolerance);
        ((double)shifts.Red.Y).ShouldBe(RedShift.Dy, Tolerance);
    }

    /// <summary>
    /// Stars as a short lens draws them: green and blue 1.5 px wide, red blurred by <paramref name="redSigma"/>, at places drawn at random, so that they stand
    /// anywhere in the 2 x 2 cell. Blue lies exactly on green. With a <paramref name="tail"/> every star has a third of its light in one, alike in every
    /// colour, that points away from the frame's middle and is so many px long in a corner.
    /// </summary>
    private static Image NarrowStars(int count, (double Dx, double Dy) red, double redLarger, double redSigma, double blueGain = 0.7, double tail = 0)
    {
        const int width = 1500, height = 1100, reach = 12;
        const double narrow = 0.64, apart = 30;
        var rnd = new Random(2916);
        var data = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                data[y, x] = 1000f + (float)(Noise * Gaussian(rnd));
            }
        }
        var stars = new List<(double X, double Y)>();
        while (stars.Count < count)
        {
            var (x, y) = (reach + (rnd.NextDouble() * (width - (2 * reach))), reach + (rnd.NextDouble() * (height - (2 * reach))));
            if (stars.Exists(s => Math.Sqrt(((s.X - x) * (s.X - x)) + ((s.Y - y) * (s.Y - y))) < apart))
            {
                continue;
            }
            stars.Add((x, y));
            var peak = 1500 * Math.Pow(10, rnd.NextDouble());
            for (var py = Math.Max(0, (int)y - reach); py <= Math.Min(height - 1, (int)y + reach); py++)
            {
                for (var px = Math.Max(0, (int)x - reach); px <= Math.Min(width - 1, (int)x + reach); px++)
                {
                    var colour = (py & 1) + (px & 1); // RGGB
                    var sigma = colour == 0 ? redSigma : narrow;
                    var (cx, cy) = colour == 0
                        ? (x + red.Dx + (redLarger * (x - ((width - 1) / 2d))), y + red.Dy + (redLarger * (y - ((height - 1) / 2d))))
                        : (x, y);
                    var top = peak * (colour == 0 ? 0.6 : colour == 1 ? 1 : blueGain) * narrow * narrow / (sigma * sigma);
                    data[py, px] += (float)(top * Math.Exp(-(((px - cx) * (px - cx)) + ((py - cy) * (py - cy))) / (2 * sigma * sigma)));
                    if (tail != 0)
                    {
                        const double wide = 1.3;
                        var corner = Math.Sqrt((width * width) + (height * height)) / 2;
                        var (tx, ty) = (cx + (tail * (x - ((width - 1) / 2d)) / corner), cy + (tail * (y - ((height - 1) / 2d)) / corner));
                        data[py, px] += (float)(top * sigma * sigma / (2 * wide * wide) * Math.Exp(-(((px - tx) * (px - tx)) + ((py - ty) * (py - ty))) / (2 * wide * wide)));
                    }
                }
            }
        }
        return new Image([data], BitDepth.Float32, 16000f, 0f, 0f, Meta(0, 0));
    }

    // Stars 1.5 px wide light one or two photosites of a colour. Read star by star, and counted when red and blue both lay within a pixel of green, a red to
    // one side took blue off its place by 0.3 px and lost most of its own shift (#2916): the 24 mm frames of a lens with red 0.12 % larger.
    [Theory]
    [InlineData(0.33, 0.09, 0.0012, 2.0)]
    [InlineData(0.33, 0.09, 0, 2.0)]
    [InlineData(-0.2, 0.4, 0, 0.64)]
    [InlineData(0, 0, 0, 2.0)]
    // About 4 and 7 px off in a corner: the first step towards a law overshoots it, and the limit of a colour's shift is not one on its corners.
    [InlineData(0, 0, 0.0045, 0.64)]
    [InlineData(0.33, 0.09, 0.0075, 0.64)]
    public async Task NarrowStarsReadWhereTheirLightLies(double dx, double dy, double larger, double redSigma)
    {
        var mosaic = NarrowStars(600, (dx, dy), larger, redSigma);
        // As the stacker finds them.
        var defaults = new StackingOptions(string.Empty, string.Empty);
        var (stars, _) = await FrameRegistration.DetectAsync(mosaic, defaults.CentroidDebayerAlg, defaults.SnrMin, defaults.MinStars,
            cancellationToken: TestContext.Current.CancellationToken);

        var read = mosaic.ChannelOffsets(stars);

        output.WriteLine($"{read.StarsUsed} of {stars.Count} stars; red ({read.Red.Dx:0.000}, {read.Red.Dy:0.000}) error {read.Red.ErrorX:0.000}, "
            + $"{read.Red.Larger * 100:0.0000} % (error {read.Red.LargerError * 100:0.0000}); blue ({read.Blue.Dx:0.000}, {read.Blue.Dy:0.000}) error {read.Blue.ErrorX:0.000}");
        read.StarsUsed.ShouldBeGreaterThan(400);
        var shifts = ChannelShifts.From(read, new Vector3((float)larger, 0f, 0f));
        ((double)shifts.Red.X).ShouldBe(dx, 0.06);
        ((double)shifts.Red.Y).ShouldBe(dy, 0.06);
        ((double)shifts.Blue.X).ShouldBe(0d, 0.06);
        ((double)shifts.Blue.Y).ShouldBe(0d, 0.06);
        read.Red.Larger.ShouldBe(larger, 1.5e-4);
        read.Red.ErrorX.ShouldBeLessThan(0.03);
    }

    // The shift at the frame's middle and the share have a bound each: a colour 3 px off in the corners by its share alone has no shift to speak of.
    [Theory]
    [InlineData(1f, 0.02f, true)]
    [InlineData(5f, 0.001f, false)]
    public async Task TheShiftAndTheShareAreBoundedEachOnItsOwn(float maxOffsetPx, float maxLarger, bool reads)
    {
        var mosaic = NarrowStars(600, (0, 0), 0.0045, 0.64);
        var defaults = new StackingOptions(string.Empty, string.Empty);
        var (stars, _) = await FrameRegistration.DetectAsync(mosaic, defaults.CentroidDebayerAlg, defaults.SnrMin, defaults.MinStars,
            cancellationToken: TestContext.Current.CancellationToken);

        var read = mosaic.ChannelOffsets(stars, options: new ChannelOffsetOptions { MaxOffsetPx = maxOffsetPx, MaxLarger = maxLarger });

        read.IsMeasured.ShouldBe(reads);
    }

    // Every colour is read through a window of its own width, and green had its own, narrower one: on real nights with stars that point away from the
    // middle red and blue both read smaller than they are, and the stack had them 0.15 px too far out in its corners.
    [Fact]
    public async Task StarsThatAreLopsidedAlikeInEveryColourAreLargerInNone()
    {
        var mosaic = NarrowStars(600, (0, 0), 0, 0.64, tail: 3);
        var defaults = new StackingOptions(string.Empty, string.Empty);
        var (stars, _) = await FrameRegistration.DetectAsync(mosaic, defaults.CentroidDebayerAlg, defaults.SnrMin, defaults.MinStars,
            cancellationToken: TestContext.Current.CancellationToken);

        var read = mosaic.ChannelOffsets(stars);

        var corner = read.Middle.Length();
        output.WriteLine($"{read.StarsUsed} stars; in the corners red {read.Red.Larger * corner:0.000} px further out, blue {read.Blue.Larger * corner:0.000}");
        read.StarsUsed.ShouldBeGreaterThan(400);
        (read.Red.Larger * corner).ShouldBe(0d, 0.1);
        (read.Blue.Larger * corner).ShouldBe(0d, 0.1);
    }

    [Fact]
    public async Task AColourWithoutLightReadsNothing()
    {
        var mosaic = NarrowStars(300, (0, 0), 0, 0.64, blueGain: 0);
        var (stars, _) = await FrameRegistration.DetectAsync(mosaic, new StackingOptions(string.Empty, string.Empty).CentroidDebayerAlg, 5f, 20,
            cancellationToken: TestContext.Current.CancellationToken);

        stars.Count.ShouldBeGreaterThan(200);
        mosaic.ChannelOffsets(stars).IsMeasured.ShouldBeFalse();
    }

    /// <summary>
    /// A debayer that keeps the colours apart: each colour at each pixel is the mean of that colour's own photosites in the 3 x 3
    /// about it (the classic bilinear demosaic), so no colour borrows another's structure and the shift the mosaic holds is the
    /// shift the planes hold.
    /// </summary>
    private static Image BilinearPerColour(Image mosaic, int offsetX, int offsetY)
    {
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(offsetX, offsetY);
        var raw = mosaic.GetChannelArray(0);
        var planes = new[] { new float[Size, Size], new float[Size, Size], new float[Size, Size] };
        Span<double> sum = stackalloc double[3];
        Span<int> count = stackalloc int[3];
        for (var y = 1; y < Size - 1; y++)
        {
            for (var x = 1; x < Size - 1; x++)
            {
                sum.Clear();
                count.Clear();
                var own = pattern[y & 1, x & 1];
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var c = pattern[(y + dy) & 1, (x + dx) & 1];
                        // Green at a green photosite is that photosite alone; elsewhere the colour's photosites in the 3 x 3.
                        if (c == own && (dx != 0 || dy != 0))
                        {
                            continue;
                        }

                        sum[c] += raw[y + dy, x + dx];
                        count[c]++;
                    }
                }

                for (var c = 0; c < 3; c++)
                {
                    planes[c][y, x] = (float)(sum[c] / count[c]);
                }
            }
        }

        return new Image(planes, BitDepth.Float32, mosaic.MaxValue, 0f, 0f, mosaic.ImageMeta with { SensorType = SensorType.Color, BayerOffsetX = 0, BayerOffsetY = 0 });
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public async Task ADebayeredFrameReadsTheSameShiftsWhenItsDemosaicKeepsTheColoursApart(int offsetX, int offsetY)
    {
        var mosaic = Mosaic(offsetX, offsetY, StarPositions(36));
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);
        var rgb = BilinearPerColour(mosaic, offsetX, offsetY);
        rgb.ChannelCount.ShouldBe(3);

        ShouldRead(rgb.ChannelOffsets(stars));
    }

    /// <summary>
    /// The stacker's default demosaic, AHD, rebuilds red and blue as green plus a median of the colour difference, so red takes
    /// green's structure and the debayered frame HOLDS a smaller shift than the sky put there. Two demosaics of ONE mosaic, read by
    /// the same primitive on the same stars, show it is the demosaic and not the read: the per-colour bilinear frame reads the
    /// truth, the AHD frame reads short of it, in the same direction. How far short is AHD's own business (its CFA gain
    /// equalisation, #1991, took red from about 0.18 to 0.22 px of 0.28) and is deliberately not pinned here. That is why a
    /// frame's colours are measured on its mosaic, before the demosaic, never on an AHD frame.
    /// </summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public async Task TheStackersDefaultDemosaicPullsRedAndBlueTowardGreenAndTheReadSaysSo(int offsetX, int offsetY)
    {
        var mosaic = Mosaic(offsetX, offsetY, StarPositions(36));
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);
        var ahd = await mosaic.DebayerAsync(DebayerAlgorithm.AHD, cancellationToken: TestContext.Current.CancellationToken);

        var read = ahd.ChannelOffsets(stars);
        read.IsMeasured.ShouldBeTrue();
        var apart = BilinearPerColour(mosaic, offsetX, offsetY).ChannelOffsets(stars);

        // The frame that keeps the colours apart holds the truth, as the mosaic does.
        apart.Red.Dx.ShouldBe(RedShift.Dx, Tolerance);
        mosaic.ChannelOffsets(stars).Red.Dx.ShouldBe(RedShift.Dx, Tolerance);

        // AHD's red, the largest shift, is short of it by more than the bound, and never past the truth or the wrong way.
        read.Red.Dx.ShouldBeGreaterThan(0d);
        read.Red.Dx.ShouldBeLessThan(apart.Red.Dx - Tolerance);
        read.Red.Dy.ShouldBeInRange(0d, RedShift.Dy + Tolerance);
        read.Blue.Dx.ShouldBeInRange(BlueShift.Dx - Tolerance, 0d);
        read.Blue.Dy.ShouldBeInRange(BlueShift.Dy - Tolerance, 0d);
    }

    [Fact]
    public async Task ARedReferenceReadsGreenAndBlueAgainstRed()
    {
        var mosaic = Mosaic(0, 0, StarPositions(36));
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);

        var result = mosaic.ChannelOffsets(stars, CfaChannel.Red);

        result.Reference.ShouldBe(CfaChannel.Red);
        result.Red.Dx.ShouldBe(0d);
        result.Green.Dx.ShouldBe(-RedShift.Dx, Tolerance);
        result.Green.Dy.ShouldBe(-RedShift.Dy, Tolerance);
        result.Blue.Dx.ShouldBe(BlueShift.Dx - RedShift.Dx, Tolerance);
        result.Blue.Dy.ShouldBe(BlueShift.Dy - RedShift.Dy, Tolerance);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    public async Task AFrameWithNoShiftReadsZero(int offsetX, int offsetY)
    {
        var mosaic = Mosaic(offsetX, offsetY, StarPositions(36), shiftScale: 0d);
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);

        var result = mosaic.ChannelOffsets(stars);

        result.IsMeasured.ShouldBeTrue();
        result.Red.Length.ShouldBeLessThan(Tolerance);
        result.Blue.Length.ShouldBeLessThan(Tolerance);
    }

    [Fact]
    public async Task TheSpreadIsTheScatterOfOneStarAndTheStarsAreCounted()
    {
        var mosaic = Mosaic(0, 0, StarPositions(36));
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);

        var result = mosaic.ChannelOffsets(stars);

        result.Red.StarCount.ShouldBe(result.StarsUsed);
        result.Blue.StarCount.ShouldBe(result.StarsUsed);
        result.StarsOffered.ShouldBe(stars.Count);
        // Noise 4 on a 9000 star centroids to well under a hundredth of a pixel, and the error is smaller than the scatter of one star.
        result.Red.SpreadX.ShouldBeLessThan(0.05d);
        result.Red.SpreadX.ShouldBeGreaterThanOrEqualTo(0d);
        result.Red.ErrorX.ShouldBeLessThan(result.Red.SpreadX + 1e-9);
    }

    [Fact]
    public async Task TooFewStarsReadNothingRatherThanGuess()
    {
        var mosaic = Mosaic(0, 0, StarPositions(3));
        var stars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 3, cancellationToken: TestContext.Current.CancellationToken);

        var result = mosaic.ChannelOffsets(stars);

        result.IsMeasured.ShouldBeFalse();
        double.IsNaN(result.Red.Dx).ShouldBeTrue();
        double.IsNaN(result.Blue.Dy).ShouldBeTrue();
        result.StarsUsed.ShouldBe(0);
        result.StarsOffered.ShouldBe(stars.Count);
    }

    [Fact]
    public void AnEmptyStarListAndAMonoFrameReadNothing()
    {
        var mosaic = Mosaic(0, 0, StarPositions(1));
        mosaic.ChannelOffsets(StarList.Empty).IsMeasured.ShouldBeFalse();

        var mono = Image.FromChannel(new float[32, 32], 1f, 0f);
        mono.ChannelOffsets(StarList.Empty).IsMeasured.ShouldBeFalse();
    }

    [Fact]
    public async Task ACrowdedStarIsSkippedNotRead()
    {
        // The grid, plus a bright companion 7 px from every star of its first row: those stars are crowded and give no reading.
        var field = StarPositions(36);
        var crowded = new List<(double X, double Y)>(field);
        for (var i = 0; i < 6; i++)
        {
            crowded.Add((field[i].X + 7d, field[i].Y));
        }

        var mosaic = Mosaic(0, 0, crowded);
        var alone = Mosaic(0, 0, field);
        var crowdedStars = await mosaic.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);
        var aloneStars = await alone.FindStarsAsync(0, snrMin: 20f, minStars: 20, cancellationToken: TestContext.Current.CancellationToken);

        var withCompanions = mosaic.ChannelOffsets(crowdedStars);
        var without = alone.ChannelOffsets(aloneStars);

        withCompanions.StarsUsed.ShouldBeLessThan(without.StarsUsed);
        ShouldRead(withCompanions);
    }
}
