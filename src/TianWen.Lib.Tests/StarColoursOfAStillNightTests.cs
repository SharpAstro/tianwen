using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A colour stack that cannot be drizzled keeps the colours of its stars (#2787): the photos of a night that never moved, drawn with blue stars and red ones, through the whole <see cref="StackingPipeline"/>.
/// AHD, which such a stack was made by before, levels red and blue against green by the sky and washes out what a small star differs in.
/// </summary>
public class StarColoursOfAStillNightTests(ITestOutputHelper output)
{
    private const int Size = 256, FrameCount = 6;
    private static readonly Vector3 BlueStar = new(0.6f, 1f, 1.3f), RedStar = new(1.7f, 1f, 0.6f);

    [Fact]
    public async Task AStackThatIsNotDrizzledKeepsTheDifferencesBetweenItsStars()
    {
        using var workspace = new TempStackingWorkspace();
        var stars = WriteNight(workspace.LightsDir);

        // Nobody says which demosaic, and gets the one a stack takes.
        var (red, blue) = await DifferencesLeftAsync(workspace, stars, "as it comes", debayer: null);
        output.Output.ShouldContain("[drizzle] not used: BayerDrizzle needs frames that were moved from one to the next");
        output.Output.ShouldContain("Every light is demosaiced by itself (MHC held)");
        var (redByAhd, blueByAhd) = await DifferencesLeftAsync(workspace, stars, "ahd", DebayerAlgorithm.AHD);

        // 1.08 and 1.11 here, 0.91 to 1.22 on three nights of the archive; AHD left 0.20 to 0.76 there, and here half.
        red.ShouldBeInRange(0.9, 1.15);
        blue.ShouldBeInRange(0.9, 1.15);
        redByAhd.ShouldBeLessThan(0.7, "or these are no stars that a demosaic can spoil, and this test says nothing");
        blueByAhd.ShouldBeLessThan(0.7);
    }

    /// <summary>Stars two and a half pixels wide, every other one blue, over a sky of one level in all colours.</summary>
    private static (Vector2 At, bool IsRed)[] WriteNight(string folder)
    {
        const float Width = 2.5f / 2.3548f;
        (Vector2 At, bool IsRed)[] stars = [.. from row in Enumerable.Range(0, 7)
                                               from column in Enumerable.Range(0, 7)
                                               let i = (7 * row) + column
                                               select (new Vector2(20 + (35 * column) + (3.7f * (i % 5)), 20 + (35 * row) + (2.9f * (i % 7))), i % 2 == 0)];
        for (var f = 0; f < FrameCount; f++)
        {
            var rng = new Random(300 + f);
            var plane = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var (at, colour, value) = (new Vector2(x, y), (x & 1) + (y & 1), 500f);
                    for (var i = 0; i < stars.Length; i++)
                    {
                        var away = Vector2.DistanceSquared(at, stars[i].At);
                        value += away < 64f ? 4000f * MathF.Pow(1.04f, i * 17 % 49) * (stars[i].IsRed ? RedStar : BlueStar)[colour] * MathF.Exp(-away / (2f * Width * Width)) : 0f;
                    }
                    plane[y, x] = MathF.Round(value + (4f * Gaussian(rng)));
                }
            }

            var meta = new ImageMeta
            {
                Instrument = "SynthStillNight",
                ExposureStartTime = new DateTimeOffset(2026, 5, 18, 0, 0, 0, TimeSpan.Zero).AddSeconds(f),
                ExposureDuration = TimeSpan.FromSeconds(1),
                FrameType = FrameType.Light,
                PixelSizeX = 3.76f,
                PixelSizeY = 3.76f,
                FocalLength = 1000,
                BinX = 1,
                BinY = 1,
                CCDTemperature = -5f,
                SensorType = SensorType.RGGB,
                ObjectName = "SynthStillNight",
                TargetRA = double.NaN,
                TargetDec = double.NaN,
                Gain = 100,
                Offset = 25,
            };
            new Image([plane], BitDepth.Int16, 65535f, 0f, 0f, meta).WriteToFitsFile(Path.Combine(folder, $"light_{f:D2}.fits"));
        }
        return stars;
    }

    /// <summary>How much of what the red stars differ in from the blue ones the stack still shows, in red and in blue, on a scale of magnitudes: 1 is all of it.</summary>
    private async Task<(double Red, double Blue)> DifferencesLeftAsync(TempStackingWorkspace workspace, (Vector2 At, bool IsRed)[] stars, string into, DebayerAlgorithm? debayer)
    {
        var options = new StackingOptions(DataRoot: workspace.RootDir, OutputDir: Path.Combine(workspace.OutputDir, into), RejectCloud: false, QualityRejectSigma: null);
        var results = new List<GroupResult>();
        await foreach (var result in new StackingPipeline(debayer is { } stated ? options with { StackDebayerAlg = stated } : options, new XunitLogger(output), catalogDb: null)
            .RunAsync(TestContext.Current.CancellationToken))
        {
            results.Add(result);
        }

        var made = results.ShouldHaveSingleItem();
        made.SkipReason.ShouldBeEmpty();
        made.FramesMatched.ShouldBe(FrameCount);
        made.Strategy.ShouldNotBeOneOf(IntegrationStrategyKind.BayerDrizzle, IntegrationStrategyKind.TilePipelinedDrizzle);
        Image.TryReadFitsFile(made.MasterFitsPath.ShouldNotBeNull(), out var read).ShouldBeTrue();
        var master = read.ShouldNotBeNull();
        master.ChannelCount.ShouldBe(3);
        // The canvas of a night that never moved begins with the sensor or a pixel before it, which takes nothing of a star out of seven.
        master.Width.ShouldBeInRange(Size, Size + 2);
        master.Height.ShouldBeInRange(Size, Size + 2);

        var light = Enumerable.Range(0, 3).Select(c => LightOf(master.GetChannelArray(c), stars)).ToArray();
        var left = (Red: Left(0), Blue: Left(2));
        output.WriteLine($"{into}: of the differences between the stars {100 * left.Red:0} % are left in red, {100 * left.Blue:0} % in blue");
        return left;

        double Left(int colour)
        {
            var kinds = stars.Select((star, i) => (star.IsRed, Ratio: light[colour][i] / light[1][i])).ToLookup(static star => star.IsRed, static star => star.Ratio);
            return Math.Log(Middle(kinds[true]) / Middle(kinds[false])) / Math.Log(RedStar[colour] / BlueStar[colour]);
        }
    }

    /// <summary>The light of each star over the sky, within seven pixels.</summary>
    private static double[] LightOf(float[,] plane, (Vector2 At, bool IsRed)[] stars)
    {
        var sky = Middle(from y in Enumerable.Range(0, Size) from x in Enumerable.Range(0, Size) where !float.IsNaN(plane[y, x]) select (double)plane[y, x]);
        return [.. stars.Select(star =>
        {
            var sum = 0.0;
            for (var y = (int)star.At.Y - 7; y <= (int)star.At.Y + 8; y++)
            {
                for (var x = (int)star.At.X - 7; x <= (int)star.At.X + 8; x++)
                {
                    sum += Vector2.DistanceSquared(new Vector2(x, y), star.At) < 49f ? plane[y, x] - sky : 0.0;
                }
            }
            return sum;
        })];
    }

    private static double Middle(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}
