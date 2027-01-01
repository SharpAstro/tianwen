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
/// <see cref="SharedContrast"/> through the whole <see cref="StackingPipeline"/>: a drawn night whose sky falls by a fifth while its stars stay as bright, drizzled from its files, and once more by
/// the manifest that the first run left.
/// </summary>
public class SharedContrastStackingTests(ITestOutputHelper output)
{
    private const int Size = 256, FrameCount = 20;
    private const float CoreWidth = 9f;
    private static readonly Vector2 Core = new(Size / 2f, Size / 2f);

    [Fact]
    public async Task TheNebulaOfANightWhoseSkyFellHasNoDotsAndTheManifestSaysWhatItsStarsShowed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        WriteNight(workspace.LightsDir);

        var (first, manifestPath) = await StackAsync(workspace, IntegrationStrategyKind.BayerDrizzle, "full", manifest: null);
        output.Output.ShouldContain($"[contrast] {FrameCount} lights go by their stars");
        for (var c = 0; c < 3; c++)
        {
            DotsIn(first, c).ShouldBeLessThan(0.012, $"colour {c}");
        }

        // Strip by strip it is the same picture, to the last digit.
        var (strips, _) = await StackAsync(workspace, IntegrationStrategyKind.TilePipelinedDrizzle, "strips", manifest: null);
        ApartIn(first, strips).ShouldBe(0);

        // A run that takes its lights from the manifest takes what their stars showed from there too: it may be a run over plates without stars.
        var recorded = (await StackManifest.TryReadAsync(manifestPath, ct)).ShouldNotBeNull();
        var shares = recorded.Frames.Select(static frame => frame.Starlight.ShouldNotBeNull()).ToArray();
        shares.Length.ShouldBe(FrameCount);
        foreach (var share in shares)
        {
            share.Length.ShouldBe(3);
            share.ShouldAllBe(value => MathF.Abs((value / shares[0][1]) - 1f) < 0.02f, "every light shows its stars alike");
        }
        var (again, _) = await StackAsync(workspace, IntegrationStrategyKind.BayerDrizzle, "again", manifestPath);
        ApartIn(first, again).ShouldBe(0);

        // One written before it was recorded has the contrast go by the sky, as it did when it was written, and the dots are there.
        var older = Path.Combine(workspace.OutputDir, "older.manifest.json");
        await (recorded with { Frames = [.. recorded.Frames.Select(static frame => frame with { Starlight = null })] }).WriteAsync(older, ct);
        var (bySky, _) = await StackAsync(workspace, IntegrationStrategyKind.BayerDrizzle, "older", older);
        output.Output.ShouldContain("the manifest records no starlight for these lights: each one's contrast goes by its sky");
        output.Output.ShouldNotContain("too few stars in common to be compared");
        DotsIn(bySky, 0).ShouldBeGreaterThan(0.08);
        DotsIn(bySky, 1).ShouldBeGreaterThan(0.05);
        DotsIn(bySky, 2).ShouldBeGreaterThan(0.08);
    }

    private static void WriteNight(string folder)
    {
        var stars = (from row in Enumerable.Range(0, 7)
                     from column in Enumerable.Range(0, 7)
                     where Math.Abs(row - 3) > 1 || Math.Abs(column - 3) > 1
                     let i = (7 * row) + column
                     select (At: new Vector2(18 + (36 * column) + (3.7f * (i % 5)), 18 + (36 * row) + (2.9f * (i % 7))), Peak: 2500f * MathF.Pow(1.045f, (i * 17) % 49))).ToArray();
        Vector3 nebula = new(1f, 0.8f, 0.5f), sky = new(3000f, 4000f, 3400f), light = new(0.8f, 1f, 0.7f);
        for (var f = 0; f < FrameCount; f++)
        {
            // Four places a pixel apart, one after the other through the night, so that each cell of a colour is fed by the lights of one or two of them.
            var place = f * 4 / FrameCount;
            var moved = new Vector2(place is 1 or 2 ? 1 : 0, place is 1 or 3 ? 1 : 0);
            var now = sky * (1f - (0.2f * f / (FrameCount - 1)));
            var rng = new Random(100 + f);
            var plane = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var (at, colour) = (new Vector2(x, y) + moved, (x & 1) + (y & 1));
                    var value = now[colour] + (14_000f * nebula[colour] * MathF.Exp(-Vector2.DistanceSquared(at, Core) / (2f * CoreWidth * CoreWidth)));
                    foreach (var star in stars)
                    {
                        var away = Vector2.DistanceSquared(at, star.At);
                        value += away < 200f ? star.Peak * light[colour] * MathF.Exp(-away / (2f * 1.3f * 1.3f)) : 0f;
                    }
                    plane[y, x] = MathF.Round(value + (0.3f * MathF.Sqrt(now[colour]) * Gaussian(rng)));
                }
            }

            var meta = new ImageMeta
            {
                Instrument = "SynthContrast",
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
                ObjectName = "SynthContrast",
                Gain = 100,
                Offset = 25,
            };
            new Image([plane], BitDepth.Int16, 65535f, 0f, 0f, meta).WriteToFitsFile(Path.Combine(folder, $"light_{f:D2}.fits"));
        }
    }

    private async Task<(Image Master, string Manifest)> StackAsync(TempStackingWorkspace workspace, IntegrationStrategyKind strategy, string into, string? manifest)
    {
        var options = new StackingOptions(
            DataRoot: workspace.RootDir,
            OutputDir: Path.Combine(workspace.OutputDir, into),
            ForcedStrategy: strategy,
            DrizzleOptions: new DrizzleOptions(MinFrameCount: 6),
            ManifestPath: manifest,
            RejectCloud: false,
            QualityRejectSigma: null);
        var results = new List<GroupResult>();
        await foreach (var result in new StackingPipeline(options, new XunitLogger(output), catalogDb: null).RunAsync(TestContext.Current.CancellationToken))
        {
            results.Add(result);
        }

        var made = results.ShouldHaveSingleItem();
        made.SkipReason.ShouldBeEmpty();
        made.FramesMatched.ShouldBe(FrameCount);
        made.Strategy.ShouldBe(strategy);
        var path = made.MasterFitsPath.ShouldNotBeNull();
        Image.TryReadFitsFile(path, out var master).ShouldBeTrue();
        return (master.ShouldNotBeNull(), StackManifest.PathFor(path));
    }

    /// <summary>How far apart the four cells of the pattern show the nebula's core, as a share of its contrast (as in <see cref="SharedContrastTests"/>), wherever the core lies on the canvas.</summary>
    private double DotsIn(Image master, int channel)
    {
        var plane = master.GetChannelArray(channel);
        // The canvas begins where the first light to the left and above does: a pixel or two from the reference's.
        var middle = (from down in Enumerable.Range(-3, 7) from right in Enumerable.Range(-3, 7) select Core + new Vector2(right, down)).MaxBy(at => Fit(plane, at, phase: null).Correlation);
        var slopes = Enumerable.Range(0, 4).Select(phase => Fit(plane, middle, phase).Slope).ToArray();
        var apart = (slopes.Max() - slopes.Min()) / slopes.Average();
        output.WriteLine($"colour {channel}: the four cells of the pattern show the nebula {100 * apart:0.00} % apart");
        return apart;
    }

    private static (double Slope, double Correlation) Fit(float[,] plane, Vector2 middle, int? phase)
    {
        var (n, sumX, sumY, xx, xy, yy) = (0, 0.0, 0.0, 0.0, 0.0, 0.0);
        for (var y = (int)middle.Y - 12; y < (int)middle.Y + 12; y++)
        {
            for (var x = (int)middle.X - 12; x < (int)middle.X + 12; x++)
            {
                if ((phase is not { } only || (((y & 1) << 1) | (x & 1)) == only) && !float.IsNaN(plane[y, x]))
                {
                    var (light, value) = ((double)MathF.Exp(-Vector2.DistanceSquared(new Vector2(x, y), middle) / (2f * CoreWidth * CoreWidth)), (double)plane[y, x]);
                    (n, sumX, sumY, xx, xy, yy) = (n + 1, sumX + light, sumY + value, xx + (light * light), xy + (light * value), yy + (value * value));
                }
            }
        }
        var (across, along, up) = ((n * xx) - (sumX * sumX), (n * xy) - (sumX * sumY), (n * yy) - (sumY * sumY));
        return (along / across, along / Math.Sqrt(across * up));
    }

    private static int ApartIn(Image one, Image other)
    {
        (other.Width, other.Height, other.ChannelCount).ShouldBe((one.Width, one.Height, one.ChannelCount));
        var apart = 0;
        for (var c = 0; c < one.ChannelCount; c++)
        {
            var a = one.GetChannelSpan(c);
            var b = other.GetChannelSpan(c);
            for (var i = 0; i < a.Length; i++)
            {
                apart += BitConverter.SingleToInt32Bits(a[i]) == BitConverter.SingleToInt32Bits(b[i]) || (float.IsNaN(a[i]) && float.IsNaN(b[i])) ? 0 : 1;
            }
        }
        return apart;
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}
