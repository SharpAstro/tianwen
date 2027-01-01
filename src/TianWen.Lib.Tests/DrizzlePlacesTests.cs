using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A drizzle's cell shows how bright it is at its middle, though the photosites that reached it lie beside that (<see cref="DrizzlePlaces"/>, <see cref="CellMiddles"/>).
/// </summary>
public sealed class DrizzlePlacesTests(ITestOutputHelper output) : IDisposable
{
    private const int Margin = 12;

    /// <summary>What a stack's 1 stands for, in counts.</summary>
    private const float Full = 65535f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>
    /// A plane of light comes out as it is, to the last digits, wherever in its cell the light came from: also beside a hole and at the edge, where a cell has fewer beside it. Only one that would have
    /// to be guessed from cells that hardly say it stays as it was, and a hole stays one. No size is a multiple of any number of lanes.
    /// </summary>
    [Fact]
    public void APlaneOfLightIsReadAtTheMiddleOfEachCell()
    {
        const int Width = 61, Height = 47;
        var rng = new Random(3);
        var places = new DrizzlePlaces(1, Height, Width);
        var (master, weight) = (new float[Height, Width], new float[Height, Width]);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (rng.Next(40) == 0)
                {
                    master[y, x] = float.NaN;
                    continue;
                }
                var (across, down, area) = (0.8f * (rng.NextSingle() - 0.5f), 0.8f * (rng.NextSingle() - 0.5f), 0.1f + (3f * rng.NextSingle()));
                (master[y, x], weight[y, x], places.Across[0][y, x], places.Down[0][y, x]) = (Light(x + across, y + down), area, across * area, down * area);
            }
        }
        var before = master.Copy();

        places.PutBack([master], [weight]);

        var (holes, whole, parted, left) = (0, 0, 0, 0);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (float.IsNaN(before[y, x]))
                {
                    float.IsNaN(master[y, x]).ShouldBeTrue($"({x}, {y}) is a hole");
                    holes++;
                    continue;
                }
                var all = x > 0 && y > 0 && x < Width - 1 && y < Height - 1
                    && !float.IsNaN(before[y - 1, x] + before[y, x - 1] + before[y, x + 1] + before[y + 1, x]);
                var isRight = IsRight(x, y);
                (isRight || (!all && master[y, x] == before[y, x])).ShouldBeTrue($"({x}, {y}) is {master[y, x]}, not {Light(x, y)}, and was {before[y, x]}");
                (whole, parted, left) = (whole + (all ? 1 : 0), parted + (!all && isRight ? 1 : 0), left + (isRight ? 0 : 1));
            }
        }
        output.WriteLine($"{whole} cells with all four beside them, {parted} put back with fewer, {left} left as they were, {holes} holes");
        holes.ShouldBeGreaterThan(20);
        left.ShouldBeGreaterThan(0, "at an edge some light would have to go outwards");
        parted.ShouldBeGreaterThan(3 * left);
        // The light of an edge's cells comes from within as often as from without, so most of them are put back, in the first row and in the last, which has none beneath it to wait for.
        (string Name, (int X, int Y)[] Cells)[] edges =
        [
            ("first row", [.. Enumerable.Range(0, Width).Select(static x => (x, 0))]),
            ("last row", [.. Enumerable.Range(0, Width).Select(static x => (x, Height - 1))]),
            ("first column", [.. Enumerable.Range(0, Height).Select(static y => (0, y))]),
            ("last column", [.. Enumerable.Range(0, Height).Select(static y => (Width - 1, y))]),
        ];
        foreach (var (name, cells) in edges)
        {
            cells.Count(at => IsRight(at.X, at.Y)).ShouldBeGreaterThan(cells.Length / 2, name);
        }

        bool IsRight(int x, int y) => MathF.Abs(master[y, x] - Light(x, y)) < 2e-6f;

        static float Light(float x, float y) => 0.31f + (0.004f * x) - (0.003f * y);
    }

    /// <summary>At a corner of the canvas only two cells beside it say how steep the light is. One whose light comes from without is put back towards them. One whose light comes from between them stays as it was: to go away from all
    /// that is known would add 0.63 to its variance.</summary>
    [Theory]
    [InlineData(-0.2f, true)]
    [InlineData(0.2f, false)]
    public void AtACornerLightIsPutBackInwardsOnly(float across, bool isPutBack)
    {
        var places = new DrizzlePlaces(1, 2, 2);
        places.Across[0][0, 0] = across;
        var was = 0.3f + (0.01f * across);
        float[,] master = { { was, 0.31f }, { 0.28f, 0.29f } };

        places.PutBack([master], [new float[,] { { 1f, 1f }, { 1f, 1f } }]);

        output.WriteLine($"{was} became {master[0, 0]}");
        if (isPutBack)
        {
            master[0, 0].ShouldBe(0.3f, 1e-6f);
        }
        else
        {
            master[0, 0].ShouldBe(was);
        }
        new[] { master[0, 1], master[1, 0], master[1, 1] }.ShouldBe([0.31f, 0.28f, 0.29f], "their light comes from their middles");
    }

    /// <summary>No plane goes through two cells, for they lie in one line. By the rounding of these two it seems to, and to be known well.</summary>
    [Fact]
    public void TwoCellsInOneLineStayAsTheyWere()
    {
        var places = new DrizzlePlaces(1, 2, 1);
        (places.Across[0][0, 0], places.Down[0][0, 0]) = (0.17873122f, -0.3878583f);
        (places.Across[0][1, 0], places.Down[0][1, 0]) = (-0.2821314f, -0.3878583f);
        float[,] master = { { 0.31f }, { 0.33f } };

        places.PutBack([master], [new float[,] { { 1f }, { 1f } }]);

        new[] { master[0, 0], master[1, 0] }.ShouldBe([0.31f, 0.33f]);
    }

    /// <summary>What is noise stays noise: for light that comes from a quarter of a cell beside, its variance changes by about a fiftieth, and its level not at all.</summary>
    [Fact]
    public void NoiseStaysAsItIs()
    {
        const int Side = 300;
        var rng = new Random(8);
        var places = new DrizzlePlaces(1, Side, Side);
        var (master, weight) = (new float[Side, Side], new float[Side, Side]);
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                (master[y, x], weight[y, x], places.Across[0][y, x], places.Down[0][y, x]) = (0.2f + (0.001f * Gaussian(rng)), 1f, 0.18f * Gaussian(rng), 0.18f * Gaussian(rng));
            }
        }
        var (level, noise) = Read(master);

        places.PutBack([master], [weight]);

        var (levelNow, noiseNow) = Read(master);
        output.WriteLine($"noise {noise:E3}, then {noiseNow:E3}; level {level:F7}, then {levelNow:F7}");
        (noiseNow / noise).ShouldBe(0.99, 0.01);
        levelNow.ShouldBe(level, 2e-6);

        static (double Level, double Noise) Read(float[,] plane)
        {
            var values = plane.Cast<float>().Select(static v => (double)v).ToArray();
            var mean = values.Average();
            return (mean, Math.Sqrt(values.Average(v => (v - mean) * (v - mean))));
        }
    }

    /// <summary>
    /// The drizzle itself, of a glow as steep as the one round the core of the Orion Nebula and frames without noise: where its cells were off by over a hundredth of their light, one this way and the
    /// next that way, a tenth of that is left. Of forty frames the cells were hardly off, and what is left is the width of a drop, which smooths a steep light. With a test for outliers and without one.
    /// </summary>
    [Theory]
    [InlineData(6, false)]
    [InlineData(8, true)]
    [InlineData(12, true)]
    [InlineData(40, true)]
    public async Task ASteepGlowHasNoDots(int count, bool isClipped)
    {
        const int Side = 110, Canvas = Side + (2 * Margin);
        var frames = Frames(count, Side, Side, static (x, y) => 500f + (20_000f * MathF.Exp(-Far(x, y) / 9f)));
        var options = new IntegrationOptions(Rejector: isClipped ? StackingPipeline.BuildRejector(count) : null, ApplyNormalization: false);

        var master = (await new DrizzleStrategy().RunAsync(DrizzleOutlierRejectionTests.BuildJob(frames, options, Canvas, Canvas), TestContext.Current.CancellationToken)).Master;

        // As it was: the mean of what reached each cell.
        float[][,] flux = Planes(Canvas), weight = Planes(Canvas);
        foreach (var frame in frames)
        {
            DrizzleKernel.IterateAndDepositParallel(frame.RawCfa, frame.TransformToCanvas, SensorType.RGGB.GetBayerPatternMatrix(0, 0), 0.5f, flux, weight, Canvas, Canvas, default, false);
        }
        DrizzleKernel.FinaliseDivide(flux, weight, 1f / Full, Canvas, Canvas);
        for (var c = 0; c < 3; c++)
        {
            var (was, now) = (Off(flux[c]), Off(master.GetChannelArray(c)));
            output.WriteLine($"{count} frames, channel {c}: off by {100 * was:F2} % of the light there, now by {100 * now:F3} %");
            now.ShouldBeLessThan(0.0025);
            if (count < 30)
            {
                was.ShouldBeGreaterThan(c == 1 ? 0.002 : 0.005);
                now.ShouldBeLessThan(was / 4);
            }
            else if (c != 1)
            {
                was.ShouldBeGreaterThan(0.002);
                now.ShouldBeLessThan(was / 2);
            }
        }

        // Root mean square, on the flank of the glow.
        static double Off(float[,] plane) => Math.Sqrt((from y in Enumerable.Range(0, Canvas) from x in Enumerable.Range(0, Canvas) where Far(x, y) is > 4 and < 30
            let light = (500f + (20_000f * MathF.Exp(-Far(x, y) / 9f))) / Full select Math.Pow((plane[y, x] - light) / light, 2)).Average());

        static float Far(float x, float y) => Vector2.Distance(new Vector2(x, y), new Vector2((Canvas / 2f) + 0.3f, (Canvas / 2f) - 0.2f));
    }

    /// <summary>A canvas that comes in strips is the whole one, to the bit, also where one ends and the next begins, and in its last row, which the frames reach beyond. Of so few frames that nothing is left out; the other kind is
    /// <see cref="DrizzleOutlierRejectionTests.TheTiledDrizzleClipsExactlyAsTheFullCanvasOneDoes_AcrossAStripBoundary"/>.</summary>
    [Fact]
    public async Task InStripsItIsTheSame()
    {
        const int Width = 70, Height = TilePipelinedDrizzleStrategy.StripHeight + 30;
        var ct = TestContext.Current.CancellationToken;
        var frames = Frames(4, Width, Height, static (x, y) => 800f + (300f * MathF.Sin(x / 3f) * MathF.Cos(y / 4f)));
        var folder = _folders.Create("drizzle-places").FullName;
        var sources = new List<RawLightSource>();
        foreach (var frame in frames)
        {
            var path = Path.Combine(folder, $"frame{sources.Count}.fits");
            frame.RawCfa.WriteToFitsFile(path);
            sources.Add(new RawLightSource(path, frame.TransformToCanvas));
        }
        var job = DrizzleOutlierRejectionTests.BuildJob(frames, new IntegrationOptions(ApplyNormalization: false), Width + (2 * Margin), Height);

        var whole = (await new DrizzleStrategy(minFrameCount: 1).RunAsync(job, ct)).Master;
        float.IsFinite(whole.GetChannelArray(1)[Height - 1, Width / 2]).ShouldBeTrue("premise: there is light in the last row");
        var inStrips = (await new TilePipelinedDrizzleStrategy(minFrameCount: 1).RunAsync(job with { RawBayerFrameAt = null, RawLightSources = sources, Calibrator = new Calibrator() }, ct)).Master;

        for (var c = 0; c < 3; c++)
        {
            var (a, b) = (whole.GetChannelArray(c), inStrips.GetChannelArray(c));
            var apart = (from y in Enumerable.Range(0, a.GetLength(0)) from x in Enumerable.Range(0, a.GetLength(1))
                where BitConverter.SingleToInt32Bits(a[y, x]) != BitConverter.SingleToInt32Bits(b[y, x]) && !(float.IsNaN(a[y, x]) && float.IsNaN(b[y, x])) select (x, y)).ToArray();
            apart.Length.ShouldBe(0, $"channel {c}, the first at {apart.FirstOrDefault()}");
        }
    }

    private static float[][,] Planes(int side) => [new float[side, side], new float[side, side], new float[side, side]];

    /// <summary>Frames that show <paramref name="light"/>, in counts, where it is on the canvas, each moved by about 3 px and turned a little.</summary>
    private static List<RawBayerFrame> Frames(int count, int width, int height, Func<float, float, float> light)
    {
        var rng = new Random(count);
        return [.. Enumerable.Range(0, count).Select(_ =>
        {
            var moved = new Vector2(Margin + Math.Clamp(3f * Gaussian(rng), -9f, 9f), Margin + Math.Clamp(3f * Gaussian(rng), -9f, 9f));
            var toCanvas = Matrix3x2.CreateRotation(0.001f * Gaussian(rng), new Vector2(width / 2f, height / 2f)) * Matrix3x2.CreateTranslation(moved);
            var plane = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var at = Vector2.Transform(new Vector2(x, y), toCanvas);
                    plane[y, x] = light(at.X, at.Y);
                }
            }
            return new RawBayerFrame(new Image([plane], BitDepth.Float32, maxValue: Full, minValue: 0f, pedestal: 0f, imageMeta: new ImageMeta { Instrument = "drizzle-places", SensorType = SensorType.RGGB }), toCanvas);
        })];
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}
