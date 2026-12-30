using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where some of a stack's photos end its sky goes on as it was (<see cref="SkyBends"/>): in a drizzled one (<see cref="LocalSky"/>), and in one of demosaiced photos (<see cref="FrameDrift"/>).
/// </summary>
/// <remarks>
/// Drawn after a mosaic of Vela (2026-12-31): the photos of a night were taken before the meridian and after it. The camera then sees the sky the other way round, and the mount pointed 420 px further on. The flat left some of the
/// lens's shading, which lies on the sensor and so the other way round on the sky, and at the right end of the first photos the sky stepped by 1 to 3 %.
/// </remarks>
public class StackEdgeTests(ITestOutputHelper output) : IDisposable
{
    private const int Width = 448, Height = 352, Margin = 8;

    /// <summary>How much further on the photos after the meridian lie.</summary>
    private const int Further = 96;
    private const int CanvasWidth = Width + Further + (2 * Margin), CanvasHeight = Height + (2 * Margin);

    private const float Sky = 1000f, Noise = 8f;

    /// <summary>What the flat leaves of the shading, from one side of the sensor to the other.</summary>
    private const float Left = 0.02f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory]
    [InlineData(8, 8)]
    [InlineData(12, 4)]
    public async Task ADrizzleOfPhotosOfBothSidesOfTheMeridianHasNone(int before, int after)
    {
        var frames = BuildFrames(before, after);
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: false)
        {
            DrizzleSkyReference = Normalizer.ComputeCfaStats(frames[0].RawCfa),
        };
        async Task<Image> StackAsync(bool levels)
        {
            var job = DrizzleOutlierRejectionTests.BuildJob(frames, options, CanvasWidth, CanvasHeight) with { DrizzleOptions = new DrizzleOptions { LevelsLocalSky = levels } };
            return (await new DrizzleStrategy().RunAsync(job, TestContext.Current.CancellationToken)).Master;
        }

        HasNoStep("drizzled", await StackAsync(levels: true), await StackAsync(levels: false), 65535f);
    }

    [Fact]
    public async Task AStackOfDemosaicedPhotosOfBothSidesOfTheMeridianHasNone()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = new List<Image>();
        foreach (var frame in BuildFrames(8, 8))
        {
            var colour = await frame.RawCfa.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: ct);
            frames.Add(await colour.WarpToReferenceGridAsync(frame.TransformToCanvas, CanvasWidth, CanvasHeight, WarpInterpolation.Lanczos3Clamped, ct));
        }
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: false);
        // Without a clip the photos are added up as they come.
        var asTheyCome = await StackAsync(new InRamAllFramesStrategy(), options with { Rejector = null });
        foreach (var strategy in new IIntegrationStrategy[] { new InRamAllFramesStrategy(), StagedStrategy.Footprint(null), new ChunkedTwoPassStrategy() })
        {
            HasNoStep(strategy.GetType().Name, await StackAsync(strategy, options), asTheyCome, 1f);
        }

        async Task<Image> StackAsync(IIntegrationStrategy strategy, IntegrationOptions with)
            => (await strategy.RunAsync(new IntegrationJob(token => Produce(frames, token), frames.Count, with, Path.Combine(_folders.Create("edge-").FullName, "staging"), PixelRect.Empty), ct)).Master;
    }

    private void HasNoStep(string name, Image stack, Image asTheyCome, float counts)
    {
        // Where the photos before the meridian end, and where the others do.
        foreach (var edge in new[] { Margin + Width, Margin + Further })
        {
            for (var c = 0; c < 3; c++)
            {
                var (drawn, left) = (counts * StepAt(asTheyCome, c, edge), counts * StepAt(stack, c, edge));
                output.WriteLine($"{name}, column {edge}, channel {c}: a step of {left:F2} counts, {drawn:F2} in the photos as they come");
                MathF.Abs(drawn).ShouldBeGreaterThan(3f, "the drawn photos make no step any more, so the reading below proves nothing");
                MathF.Abs(left).ShouldBeLessThan(0.1f * MathF.Abs(drawn), $"{name}, column {edge}, channel {c}");
            }
        }
    }

    // How far the lines through the columns on either side stand apart where they meet, clear of the few columns that the dither reaches in some of the photos.
    private static float StepAt(Image stack, int channel, int edge)
    {
        const int Beside = 6, Columns = 60;
        var plane = stack.GetChannelArray(channel);
        return LineAt([.. Enumerable.Range(edge + Beside, Columns)]) - LineAt([.. Enumerable.Range(edge - Beside - Columns, Columns)]);

        float LineAt(int[] columns)
        {
            var (n, sx, sy, sxx, sxy) = (0.0, 0.0, 0.0, 0.0, 0.0);
            foreach (var x in columns)
            {
                for (var y = 4 * Margin; y < CanvasHeight - (4 * Margin); y++)
                {
                    double at = x - edge;
                    (n, sx, sy, sxx, sxy) = (n + 1, sx + at, sy + plane[y, x], sxx + (at * at), sxy + (at * plane[y, x]));
                }
            }
            return (float)(((sy * sxx) - (sx * sxy)) / ((n * sxx) - (sx * sx)));
        }
    }

    private static List<RawBayerFrame> BuildFrames(int before, int after)
    {
        var rng = new Random(1231);
        var frames = new List<RawBayerFrame>(before + after);
        for (var f = 0; f < before + after; f++)
        {
            var plane = new float[Height, Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var (across, down) = ((x / (Width - 1f)) - 0.5f, (y / (Height - 1f)) - 0.5f);
                    var shading = across + (0.5f * down) + (across * across) + (down * down);
                    plane[y, x] = (Sky * (1f + (Left * shading))) + (Noise * Gaussian(rng));
                }
            }
            var dither = new Vector2(3f * rng.NextSingle(), 3f * rng.NextSingle());
            var toCanvas = f < before
                ? Matrix3x2.CreateTranslation(new Vector2(Margin) + dither)
                : new Matrix3x2(-1f, 0f, 0f, -1f, Margin + Further + Width - 1f + dither.X, Margin + Height - 1f + dither.Y);
            var meta = new ImageMeta { Instrument = "synth-stack-edge", SensorType = SensorType.RGGB };
            frames.Add(new RawBayerFrame(new Image([plane], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: meta), toCanvas));
        }
        return frames;
    }

    private static async IAsyncEnumerable<Image> Produce(List<Image> frames, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            yield return frame;
            await Task.CompletedTask;
        }
    }

    private static float Gaussian(Random rng)
        => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble()));
}
