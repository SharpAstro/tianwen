using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using static TianWen.Lib.Tests.DrizzleParallelBitIdentityTests;
using Lanes = System.Numerics.Vector<float>;

namespace TianWen.Lib.Tests;

/// <summary>
/// The processor deposits as many photosites at once as it has lanes, and the sums are those of one after the other, to the bit: each function of <see cref="DrizzleLanes"/> against its like in
/// <see cref="DrizzleMath"/>, and the whole deposit against one that is told nothing of a transform and so goes one by one.
/// </summary>
/// <remarks>The frames are those of <see cref="DrizzleParallelBitIdentityTests"/>: no size is a multiple of any number of lanes, and there are photosites without a value and masked ones. A processor
/// without lanes goes one by one in both, and then these say nothing.</remarks>
public class DrizzleLanesTests
{
    private const float Drop = 0.25f;

    /// <summary>The lanes are asked for a frame that is only shifted, turned a little, turned as far as they go, and upside down; and for drops as large as a cell, and larger, which no longer lie side
    /// by side. With neighbours a cell is judged by what the other frames gave nine, as in a stack of few frames.</summary>
    [Theory]
    [InlineData("shift", 0, 0, Drop, false)]
    [InlineData("rotation", 1, 0, Drop, false)]
    [InlineData("tilted", 0, 1, Drop, false)]
    [InlineData("flip", 1, 1, Drop, false)]
    [InlineData("rotation", 0, 0, 0.5f, false)]
    [InlineData("rotation", 0, 0, 0.8f, false)]
    [InlineData("tilted", 0, 0, 0.5f, true)]
    [InlineData("flip", 1, 0, Drop, true)]
    [InlineData("rotation", 0, 1, 0.8f, true)]
    public void ManyPhotositesAtOnce_MakeTheSumsOfOneAfterTheOther(string transform, int bayerX, int bayerY, float drop, bool neighbours)
    {
        const int Frames = 12;
        var (cw, ch) = transform == "tilted" ? CanvasFor("rotation", Frames) : CanvasFor(transform, Frames);
        var (mask, pattern) = (Mask(), SensorType.RGGB.GetBayerPatternMatrix(bayerX, bayerY));
        var shifts = new ChannelShifts(new Vector2(0.31f, -0.22f), Vector2.Zero, new Vector2(-0.27f, 0.18f));
        // Judged from the first sample on, so that the clip has much to say on few frames.
        var clip = new DrizzleClip(2f, 3f, MinOtherWeight: 0.5f, SlopeScale: 0.1f) { WithNeighbours = neighbours };
        var (one, many) = (new Sums(ch, cw), new Sums(ch, cw));
        var (placed, placedOneByOne) = (0L, 0L);
        for (var pass = 0; pass < 2; pass++)
        {
            for (var f = 0; f < Frames; f++)
            {
                var raw = Frame(f, bayerX, bayerY);
                var t = transform == "tilted" ? Matrix3x2.CreateRotation(0.18f, new Vector2(100f, 80f)) * Matrix3x2.CreateTranslation(0.37f * f, 0.23f * f) : TransformFor(transform, f);
                var whole = CfaLevel.Normalised(Normalizer.ComputeCfaStats(raw), 0.5f, pattern);
                var level = new OntoTheLevel(whole, LocalSky.Of(LocalSky.Read(raw, whole, pattern, LightPatches.InOnePiece(raw.Width, raw.Height, t), shifts, cw, ch), null));
                var count = new long[1];
                Add(one, new OneByOne(new AffineMap(t), count, null));
                count[0].ShouldBeGreaterThan(raw.Width * raw.Height, "one by one, each photosite is placed, for every worker that it is near to");
                placedOneByOne += count[0];
                Add(many, new OneByOne(new AffineMap(t), count = new long[1], t));
                placed += count[0];

                void Add(Sums sums, OneByOne map)
                {
                    var others = pass == 1 && neighbours ? sums.Moments.Others() : null;
                    if (others is not null)
                    {
                        DrizzleKernel.Deposit(Part(0, ch), others);
                        others.TakeFrom(sums.Moments);
                    }
                    // In parts of an awkward height, as a worker has them.
                    for (var y0 = 0; y0 < ch; y0 += 37)
                    {
                        var part = Part(y0, Math.Min(ch, y0 + 37));
                        if (pass == 0)
                        {
                            DrizzleKernel.Deposit(part, sums.Moments);
                            DrizzleKernel.Deposit(part, sums.Plain, sums.PlainWeight, sums.PlainPlaces);
                            continue;
                        }
                        var (left, judged) = DrizzleKernel.Deposit(part, sums.Moments, clip, sums.Flux, sums.Weight, sums.Scatter, others, sums.Places);
                        sums.Left += left;
                        sums.Judged += judged;
                        DrizzleKernel.Deposit(part, sums.Moments, clip, sums.FluxAlone, sums.WeightAlone, null, others);
                    }

                    DrizzleKernel.Part<OntoTheLevel, OneByOne> Part(int y0, int y1) => new(raw, level, map, ChannelDeltas.For(shifts, t), pattern, drop, new PixelRect(0, 0, raw.Width, raw.Height), mask, true,
                        0, cw, 0, y0, y1);
                }
            }
            if (pass == 0)
            {
                one.Moments.MakeReady(clip);
                many.Moments.MakeReady(clip);
            }
        }

        foreach (var ((plane, name), (expected, _)) in many.All().Zip(one.All()))
        {
            ShouldBeBitIdentical(plane, expected, name);
        }
        (many.Left, many.Judged).ShouldBe((one.Left, one.Judged));
        one.Left.ShouldBeGreaterThan(one.Judged / 500, "the clip has something to say, also with neighbours, where it leaves out fewer");
        if (DrizzleLanes.AreThere && drop <= 0.5f)
        {
            // Against what the same deposits place one by one, seams and edges included, on any number of lanes.
            placed.ShouldBeLessThan(placedOneByOne / 2, "most of them went together");
        }
    }

    /// <summary>
    /// A drop whose upper edge lies a rounding above the first row's lower one, or whose lower edge lies a rounding below the first row's upper one, is not put into that row when it goes alone, for
    /// the row is not among those that it is found to reach. Together with others that do reach it, it is not either.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARoundingAtTheFirstRowIsTheSameTogether(bool upperEdge)
    {
        const float Half = 0.35f;
        var offset = upperEdge ? 0.86f : -0.86f;
        while (upperEdge ? !(MathF.Floor(offset - Half + 0.5f) == 1f && offset - Half < 0.5f) : !(MathF.Ceiling(offset + Half - 0.5f) == -1f && offset + Half > -0.5f))
        {
            offset = upperEdge ? MathF.BitDecrement(offset) : MathF.BitIncrement(offset);
            MathF.Abs(offset).ShouldBeGreaterThan(0.84f, "such a place is there");
        }
        // The first photosite lands just there, and the next ones in its row reach into the canvas's first.
        var t = new Matrix3x2(1f, upperEdge ? -0.01f : 0.01f, 0f, 1f, 3f, offset);
        var raw = Frame(1);
        var (one, many) = (Planes(170, 210), Planes(170, 210));
        var (oneWeight, manyWeight) = (Planes(170, 210), Planes(170, 210));

        Deposit(null, one, oneWeight);
        Deposit(t, many, manyWeight);

        ShouldBeBitIdentical(manyWeight, oneWeight, "weight");
        ShouldBeBitIdentical(many, one, "flux");

        void Deposit(Matrix3x2? told, float[][,] flux, float[][,] weight) => DrizzleKernel.Deposit(
            new DrizzleKernel.Part<AlreadyLevel, OneByOne>(raw, default, new OneByOne(new AffineMap(t), new long[1], told), default, SensorType.RGGB.GetBayerPatternMatrix(0, 0), Half,
                new PixelRect(0, 0, raw.Width, raw.Height), default, false, 0, 210, 0, 0, 170), flux, weight);
    }

    /// <summary>In a frame that lies nearly straight, or upside down, all but a few photosites go together: those at the seams and the edges, and where a rounding falls the other way.</summary>
    [Theory]
    [InlineData(0f, 0.05)]
    [InlineData(0.1f, 0.07)]
    [InlineData(180.2f, 0.07)]
    public void NearlyAllGoTogether(float degrees, double alone)
    {
        Assert.SkipUnless(DrizzleLanes.AreThere, "this processor has no lanes for it");
        const int Size = 800;
        var raw = new Image([new float[Size, Size]], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: new ImageMeta { SensorType = SensorType.RGGB });
        var t = Matrix3x2.CreateRotation(degrees * MathF.PI / 180f, new Vector2(Size / 2f, Size / 2f)) * Matrix3x2.CreateTranslation(0.4f, 0.3f);
        var count = new long[1];
        var part = new DrizzleKernel.Part<AlreadyLevel, OneByOne>(raw, default, new OneByOne(new AffineMap(t), count, t), default, SensorType.RGGB.GetBayerPatternMatrix(0, 0), Drop,
            new PixelRect(0, 0, Size, Size), default, false, 0, Size, 0, 0, Size);

        DrizzleKernel.Deposit(part, Planes(Size, Size), Planes(Size, Size));

        (count[0] / (double)(Size * Size)).ShouldBeLessThan(alone, "of the photosites go one by one");
    }

    [Fact]
    public void EachFunctionSaysWhatItsLikeSays()
    {
        Assert.SkipUnless(DrizzleLanes.AreThere, "this processor has no lanes for it");
        var rng = new Random(5);
        for (var i = 0; i < 20_000; i++)
        {
            // Every other time on a half or a whole number, where a rounding decides.
            var (p, lo, half) = (Some(-3f, 4000f), Some(-2f, 50f), 0.5f * rng.NextSingle());
            var hi = Each(k => lo[k] + (2f * half));
            var (a, b, c, d) = (rng.NextSingle() * 2f - 1f, rng.NextSingle() * 900f, rng.NextSingle() * 90f, rng.NextSingle() * 0.01f);
            var blocks = rng.Next(1, 9);

            Same(DrizzleLanes.Placed(p, a, ShaderWords.product(b, 3f), c), k => DrizzleMath.placed(p[k], 3f, new Vector2(a), new Vector2(b), new Vector2(c)).X, nameof(DrizzleLanes.Placed));
            Same(DrizzleLanes.Shifted(p, a, d), k => DrizzleMath.shifted(new Vector2(p[k]), new Vector2(a), d).X, nameof(DrizzleLanes.Shifted));
            var first = DrizzleLanes.FirstCell(lo);
            Same(first, k => DrizzleMath.firstCell(lo[k]), nameof(DrizzleLanes.FirstCell));
            Same(DrizzleLanes.LastCell(hi), k => DrizzleMath.lastCell(hi[k]), nameof(DrizzleLanes.LastCell));
            Same(DrizzleLanes.Covered(lo, hi, first), k => DrizzleMath.covered(lo[k], hi[k], (int)first[k]), nameof(DrizzleLanes.Covered));
            var among = DrizzleLanes.AmongBlocks(p, blocks / 640f, blocks);
            Same(among, k => DrizzleMath.amongBlocks(new Vector2(p[k]), new Vector2(blocks / 640f), new Vector2(blocks)).X, nameof(DrizzleLanes.AmongBlocks));
            Same(DrizzleLanes.BlockBefore(among, blocks), k => DrizzleMath.blockBefore(new Vector2(among[k]), new Vector2(blocks)).X, nameof(DrizzleLanes.BlockBefore));
            var (v, w, x, y, z, u) = (Some(-5f, 5f), Some(-5f, 5f), Some(-5f, 5f), Some(-5f, 5f), Some(-0.5f, 1.5f), Some(-0.5f, 1.5f));
            Same(DrizzleLanes.Between(v, w, x, y, z, u), k => DrizzleMath.between(v[k], w[k], x[k], y[k], z[k], u[k]), nameof(DrizzleLanes.Between));

            // A cell of some samples round 1, the judged one among them, now and then far off; and cells of one sample, or of samples that are all alike.
            var (value, area, n, noise) = (Some(0.6f, 1.4f), Each(_ => rng.NextSingle()), Each(_ => rng.Next(0, 12)), Each(_ => rng.Next(4) == 0 ? 0f : 0.02f * rng.NextSingle()));
            var weight = Each(k => area[k] + n[k]);
            var sum = Each(k => (value[k] * area[k]) + n[k]);
            var squares = Each(k => (value[k] * (value[k] * area[k])) + (n[k] * (1f + noise[k])));
            var slope = Each(_ => rng.Next(3) == 0 ? 0.1f * rng.NextSingle() : 0f);
            var keeps = DrizzleLanes.Keeps(value, area, sum, weight, squares, slope, 2f, 3f, 4f, 2f);
            Same(Vector.ConditionalSelect(Vector.AsVectorInt32(keeps), Lanes.One, Lanes.Zero), k => DrizzleMath.keeps(value[k], area[k], sum[k], weight[k], squares[k], slope[k], 2f, 3f, 4f, 2f) ? 1f : 0f,
                nameof(DrizzleLanes.Keeps));
            DrizzleLanes.Count(keeps).ShouldBe(Enumerable.Range(0, Lanes.Count).Count(k => DrizzleMath.keeps(value[k], area[k], sum[k], weight[k], squares[k], slope[k], 2f, 3f, 4f, 2f)));
        }

        Lanes Some(float from, float to) => Each(_ => rng.Next(2) == 0 ? from + ((to - from) * rng.NextSingle()) : MathF.Round(2f * (from + ((to - from) * rng.NextSingle()))) / 2f);

        static Lanes Each(Func<int, float> value) => new([.. Enumerable.Range(0, Lanes.Count).Select(value)]);

        static void Same(Lanes actual, Func<int, float> expected, string what)
        {
            for (var k = 0; k < Lanes.Count; k++)
            {
                // A zero is a zero: which sign it has, a minimum may choose, and no sum shows it.
                BitConverter.SingleToInt32Bits(actual[k] + 0f).ShouldBe(BitConverter.SingleToInt32Bits(expected(k) + 0f), $"{what}: {actual[k]:R} and {expected(k):R} in lane {k}");
            }
        }
    }

    /// <summary>A sky read at many places at once is the sky read at each, on grids of many blocks and of one, inside them and past their edges; or it says that it does not know.</summary>
    [Theory]
    [InlineData(203, 157)]
    [InlineData(40, 300)]
    [InlineData(300, 20)]
    [InlineData(30, 30)]
    public void ASurfaceReadAtManyPlacesIsTheSurfaceReadAtEach(int width, int height)
    {
        Assert.SkipUnless(DrizzleLanes.AreThere, "this processor has no lanes for it");
        var rng = new Random(9);
        var grid = BlockGrid.For(width, height, LocalSky.BlockPx);
        var surface = new BlockSurface([[.. Enumerable.Range(0, grid.Blocks).Select(_ => 10f * rng.NextSingle())]], grid);
        var (known, asked) = (0, 0);
        for (var i = 0; i < 20_000; i++)
        {
            var (x0, y0, down) = ((rng.NextSingle() * (width + 40)) - 20f, (rng.NextSingle() * (height + 40)) - 20f, 0.1f * (rng.NextSingle() - 0.5f));
            var (x, y) = (new Lanes(x0) + DrizzleLanes.EverySecondOne, new Lanes(y0) + (DrizzleLanes.EverySecondOne * down));
            asked++;
            if (!surface.TryAt(0, x, y, out var values))
            {
                continue;
            }
            known++;
            for (var k = 0; k < Lanes.Count; k++)
            {
                values[k].ShouldBe(surface.At(0, x[k], y[k]), $"at {x[k]}, {y[k]}");
            }
        }
        known.ShouldBeGreaterThan(asked * 9 / 10, "seldom has a row of photosites more than two blocks before it");
    }

    [Fact]
    public void ValuesAreTakenApartAndPutTogether()
    {
        Assert.SkipUnless(DrizzleLanes.AreThere, "this processor has no lanes for it");
        float[] values = [.. Enumerable.Range(0, DrizzleLanes.Columns).Select(static i => (float)i)];

        var even = EverySecond.Lanes(ref values[0]);
        var odd = even + Lanes.One;

        even.ShouldBe(DrizzleLanes.EverySecondOne);
        var (first, second) = EverySecond.InTurn(even, odd);
        first.ShouldBe(new Lanes(values));
        second.ShouldBe(new Lanes(values, Lanes.Count));
        EverySecond.Backwards(even).ShouldBe(new Lanes(DrizzleLanes.Columns - 2f) - even);
    }

    /// <summary>A canvas wider than its planes would spill from one row into the next, for a cell is one number.</summary>
    [Fact]
    public void ACanvasWiderThanItsPlanesIsRefused()
    {
        var t = Matrix3x2.Identity;
        Should.Throw<ArgumentException>(() => DrizzleKernel.IterateAndDeposit(Frame(0), t, SensorType.RGGB.GetBayerPatternMatrix(0, 0), Drop, Planes(157, 200), Planes(157, 200), 0, 203, 0, 157,
            new PixelRect(0, 0, 203, 157), default, false));
        Should.Throw<ArgumentException>(() => DrizzleKernel.IterateAndDeposit(Frame(0), t, SensorType.RGGB.GetBayerPatternMatrix(0, 0), Drop, Planes(157, 203), Planes(157, 204), 0, 203, 0, 157,
            new PixelRect(0, 0, 203, 157), default, false));
    }

    /// <summary>An affine map that counts how often it is asked for one photosite, and says the transform or keeps it to itself.</summary>
    private readonly struct OneByOne(AffineMap map, long[] placed, Matrix3x2? told) : ISourceToCanvas
    {
        public Vector2 Map(int xSrc, int ySrc)
        {
            placed[0]++;
            return map.Map(xSrc, ySrc);
        }

        public (int From, int Before) Columns(int ySrc, int x0, int x1, float top, float bottom) => map.Columns(ySrc, x0, x1, top, bottom);

        public Matrix3x2? Transform => told;
    }

    private sealed class Sums(int rows, int columns)
    {
        public DrizzleMoments Moments { get; } = new(3, rows, columns);

        public DrizzleScatter Scatter { get; } = new(3, rows, columns);

        public DrizzlePlaces Places { get; } = new(3, rows, columns);

        public DrizzlePlaces PlainPlaces { get; } = new(3, rows, columns);

        public float[][,] Plain { get; } = Planes(rows, columns);

        public float[][,] PlainWeight { get; } = Planes(rows, columns);

        public float[][,] Flux { get; } = Planes(rows, columns);

        public float[][,] Weight { get; } = Planes(rows, columns);

        public float[][,] FluxAlone { get; } = Planes(rows, columns);

        public float[][,] WeightAlone { get; } = Planes(rows, columns);

        public long Left { get; set; }

        public long Judged { get; set; }

        public IEnumerable<(float[][,] Planes, string Name)> All() =>
        [
            (Moments.Sum, "sum"), (Moments.Weight, "weight"), (Moments.Squares, "squares"), (Plain, "plain flux"), (PlainWeight, "plain weight"), (Flux, "clipped flux"), (Weight, "clipped weight"),
            (Places.Across, "across"), (Places.Down, "down"), (PlainPlaces.Across, "plain across"), (PlainPlaces.Down, "plain down"),
            (Scatter.AreaSquares, "area squared"), (Scatter.CentredSums, "deviation"), (Scatter.CentredSquares, "its square"), (FluxAlone, "flux without a scatter"), (WeightAlone, "weight without one"),
        ];
    }
}
