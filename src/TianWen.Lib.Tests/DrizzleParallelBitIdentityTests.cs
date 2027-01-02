using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The fast drizzle is the old drizzle, bit for bit. A deposit split across canvas strips in parallel,
/// the SIMD slope plane and final divide, and a fused run building several integrations from one stream
/// must each produce EXACTLY the floats the serial code did, because the dataset bake that switched to
/// them had already baked a third of its sessions with the serial code and resumes on top of them.
/// </summary>
/// <remarks>
/// Sizes are deliberately awkward (203 x 157: not a multiple of any vector width or of the 64-row
/// strip), frames carry NaN photosites and masked ones, and the transforms include a meridian flip and
/// scales of one half and two, where a strip's source halo is easiest to get wrong. Equality is on the
/// bit pattern, so a NaN compares equal to itself and nothing is tolerated.
/// </remarks>
public class DrizzleParallelBitIdentityTests
{
    private const int W = 203;
    private const int H = 157;
    private const float HalfP = 0.5f;

    public static TheoryData<string> Transforms => ["shift", "rotation", "turned", "quarter", "flip", "half", "double"];

    internal static Matrix3x2 TransformFor(string name, int frame)
    {
        var dither = Matrix3x2.CreateTranslation(0.37f * frame, 0.23f * frame);
        var centre = new Vector2(W / 2f, H / 2f);
        return name switch
        {
            "shift" => Matrix3x2.CreateTranslation(5.3f, 3.7f) * dither,
            "rotation" => Matrix3x2.CreateRotation(0.0071f, centre) * Matrix3x2.CreateTranslation(6f, 6f) * dither,
            "turned" => Matrix3x2.CreateRotation(0.3f, centre) * Matrix3x2.CreateTranslation(6f, 6f) * dither,
            "quarter" => Matrix3x2.CreateRotation((MathF.PI / 2f) - 0.02f, centre) * Matrix3x2.CreateTranslation(6f, 30f) * dither,
            "flip" => Matrix3x2.CreateRotation(MathF.PI + 0.003f, centre) * Matrix3x2.CreateTranslation(6f, 6f) * dither,
            "half" => Matrix3x2.CreateScale(0.5f) * Matrix3x2.CreateTranslation(4f, 4f) * dither,
            "double" => Matrix3x2.CreateScale(2f) * Matrix3x2.CreateTranslation(4f, 4f) * dither,
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
    }

    /// <summary>A canvas that holds every transformed frame, plus a margin the deposit must clip at.</summary>
    internal static (int CanvasW, int CanvasH) CanvasFor(string name, int frames)
    {
        var maxX = 0f;
        var maxY = 0f;
        for (var f = 0; f < frames; f++)
        {
            var t = TransformFor(name, f);
            foreach (var corner in new[] { new Vector2(0, 0), new Vector2(W, 0), new Vector2(0, H), new Vector2(W, H) })
            {
                var p = Vector2.Transform(corner, t);
                maxX = MathF.Max(maxX, p.X);
                maxY = MathF.Max(maxY, p.Y);
            }
        }
        // A few pixels short of the full extent on purpose, so drops fall off the canvas edge too.
        return ((int)maxX - 3, (int)maxY - 3);
    }

    internal static Image Frame(int seed, int bayerX = 0, int bayerY = 0)
    {
        var rng = new Random(seed);
        var plane = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                plane[y, x] = 800f + (float)(rng.NextDouble() * 400.0);
            }
        }
        // A bright outlier streak the clip has something to reject, and a few dead photosites.
        for (var x = 20; x < 180; x++)
        {
            plane[40 + (x / 9), x] += 5000f * (seed % 3 == 0 ? 1 : 0);
        }
        plane[10, 10] = float.NaN;
        plane[H - 1, W - 1] = float.NaN;
        plane[77, 3] = float.NaN;
        var meta = new ImageMeta { Instrument = "synth-drizzle-bits", SensorType = SensorType.RGGB, BayerOffsetX = bayerX, BayerOffsetY = bayerY };
        return new Image([plane], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: meta);
    }

    internal static BitMatrix Mask()
    {
        var mask = new BitMatrix(H, W);
        foreach (var (y, x) in new[] { (5, 5), (5, 64), (5, 127), (63, 0), (64, 202), (120, 100), (156, 150) })
        {
            mask[y, x] = true;
        }
        return mask;
    }

    private static int[,] Pattern => SensorType.RGGB.GetBayerPatternMatrix(0, 0);

    [Theory]
    [MemberData(nameof(Transforms))]
    public void TheParallelPlainDeposit_IsTheSerialOne(string transform)
    {
        var (cw, ch) = CanvasFor(transform, 3);
        var serial = (Planes(ch, cw), Planes(ch, cw));
        var parallel = (Planes(ch, cw), Planes(ch, cw));
        var (serialPlaces, parallelPlaces) = (new DrizzlePlaces(3, ch, cw), new DrizzlePlaces(3, ch, cw));
        var mask = Mask();
        for (var f = 0; f < 3; f++)
        {
            var raw = Frame(f);
            var t = TransformFor(transform, f);
            DrizzleKernel.IterateAndDeposit(raw, t, Pattern, HalfP, serial.Item1, serial.Item2,
                0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true, places: serialPlaces);
            DrizzleKernel.IterateAndDepositParallel(raw, t, Pattern, HalfP, parallel.Item1, parallel.Item2,
                cw, ch, mask, true, places: parallelPlaces);
        }

        ShouldBeBitIdentical(parallel.Item1, serial.Item1, "flux");
        ShouldBeBitIdentical(parallel.Item2, serial.Item2, "weight");
        ShouldBeBitIdentical(parallelPlaces.Across, serialPlaces.Across, "across");
        ShouldBeBitIdentical(parallelPlaces.Down, serialPlaces.Down, "down");
        serial.Item2.Sum(p => p.Cast<float>().Sum()).ShouldBeGreaterThan(0f, "the fixture deposits something");
    }

    /// <summary>
    /// A strip looks at the photosites that can reach it, however the frame lies on the canvas. It went through the whole rectangle around them, which is far taller than the strip where a frame lies
    /// turned: a frame 3008 px wide that lies turned by 3 degrees was gone through 3.5 times. And it leaves out none that count.
    /// </summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(0.4f)]
    [InlineData(3f)]
    [InlineData(45f)]
    [InlineData(90f)]
    [InlineData(183f)]
    public void AStripLooksAtThePhotositesThatCanReachIt(float degrees)
    {
        const int Size = 400;
        var plane = new float[Size, Size];
        plane.AsSpan2D().Fill(100f);
        var raw = new Image([plane], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: new ImageMeta { SensorType = SensorType.RGGB });
        var map = new AffineMap(Matrix3x2.CreateRotation(degrees * MathF.PI / 180f, new Vector2(Size / 2f, Size / 2f)));
        long looked = 0, all = 0;

        for (var y0 = 0; y0 < Size; y0 += DrizzleKernel.ParallelStripRows)
        {
            var y1 = Math.Min(Size, y0 + DrizzleKernel.ParallelStripRows);
            var (few, every) = ((Planes(y1 - y0, Size), Planes(y1 - y0, Size)), (Planes(y1 - y0, Size), Planes(y1 - y0, Size)));
            looked += Looked(map, everyColumn: false, few.Item1, few.Item2);
            all += Looked(map, everyColumn: true, every.Item1, every.Item2);
            ShouldBeBitIdentical(few.Item1, every.Item1, $"flux of the strip from row {y0}");
            ShouldBeBitIdentical(few.Item2, every.Item2, $"weight of the strip from row {y0}");

            long Looked(AffineMap way, bool everyColumn, float[][,] flux, float[][,] weight)
            {
                var count = new long[1];
                DrizzleKernel.IterateAndDeposit(raw, new Counted(way, everyColumn, count), Pattern, HalfP, flux, weight, 0, Size, y0, y1, new PixelRect(0, 0, Size, Size), default, false);
                return count[0];
            }
        }

        all.ShouldBe(7L * Size * Size, "seven strips, and each looks at the whole frame");
        looked.ShouldBeLessThan((long)(1.12 * Size * Size), "each photosite once, and those on the seams twice");
    }

    private readonly struct Counted(AffineMap map, bool everyColumn, long[] looked) : ISourceToCanvas
    {
        public Vector2 Map(int xSrc, int ySrc)
        {
            looked[0]++;
            return map.Map(xSrc, ySrc);
        }

        public (int From, int Before) Columns(int ySrc, int x0, int x1, float top, float bottom) => everyColumn ? (x0, x1) : map.Columns(ySrc, x0, x1, top, bottom);

        // One by one, for that is how they are counted.
        public Matrix3x2? Transform => null;
    }

    // A colour that the lens draws larger (#2916) lands up to 4 px from where the transform puts it here, so a strip's photosites lie further out.
    [Theory]
    [MemberData(nameof(Transforms))]
    public void TheParallelDepositOfAColourDrawnLarger_IsTheSerialOne(string transform)
    {
        var (cw, ch) = CanvasFor(transform, 1);
        var (serial, parallel) = ((Planes(ch, cw), Planes(ch, cw)), (Planes(ch, cw), Planes(ch, cw)));
        var shifts = new ChannelShifts(new Vector2(.4f, -.2f), Vector2.Zero, new Vector2(-.3f, .1f), new Vector3(.03f, 0f, -.01f), new Vector2((W - 1) / 2f, (H - 1) / 2f));
        shifts.MaxLength.ShouldBeGreaterThan(3.5f);
        var t = TransformFor(transform, 0);

        DrizzleKernel.IterateAndDeposit(Frame(0), t, Pattern, HalfP, serial.Item1, serial.Item2, 0, cw, 0, ch, new PixelRect(0, 0, W, H), Mask(), true, shifts);
        DrizzleKernel.IterateAndDepositParallel(Frame(0), t, Pattern, HalfP, parallel.Item1, parallel.Item2, cw, ch, Mask(), true, shifts);

        ShouldBeBitIdentical(parallel.Item1, serial.Item1, "flux");
        ShouldBeBitIdentical(parallel.Item2, serial.Item2, "weight");
    }

    [Theory]
    [MemberData(nameof(Transforms))]
    public void TheParallelMomentsSlopeAndClip_AreTheSerialOnes(string transform)
    {
        const int Frames = 12;
        var (cw, ch) = CanvasFor(transform, Frames);
        var mask = Mask();
        var serialMoments = new DrizzleMoments(3, ch, cw);
        var parallelMoments = new DrizzleMoments(3, ch, cw);
        var frames = Enumerable.Range(0, Frames).Select(static f => Frame(f)).ToArray();
        for (var f = 0; f < Frames; f++)
        {
            DrizzleKernel.IterateAndAccumulateMoments(frames[f], TransformFor(transform, f), Pattern, HalfP, serialMoments,
                0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true);
            DrizzleKernel.IterateAndAccumulateMomentsParallel(frames[f], TransformFor(transform, f), Pattern, HalfP, parallelMoments,
                cw, ch, mask, true);
        }

        ShouldBeBitIdentical(parallelMoments.Sum, serialMoments.Sum, "moment sums");
        ShouldBeBitIdentical(parallelMoments.Weight, serialMoments.Weight, "moment weights");
        ShouldBeBitIdentical(parallelMoments.Squares, serialMoments.Squares, "moment squares");

        // The SIMD, parallel slope against the scalar rule it replaced.
        parallelMoments.ComputeSlope();
        ReferenceSlope(serialMoments);
        ShouldBeBitIdentical(parallelMoments.Slope, serialMoments.Slope, "slope");

        var clip = new DrizzleClip(3f, 5f);
        var serial = (Planes(ch, cw), Planes(ch, cw));
        var parallel = (Planes(ch, cw), Planes(ch, cw));
        var (serialPlaces, parallelPlaces) = (new DrizzlePlaces(3, ch, cw), new DrizzlePlaces(3, ch, cw));
        long serialRejected = 0, serialTotal = 0, parallelRejected = 0, parallelTotal = 0;
        for (var f = 0; f < Frames; f++)
        {
            var (r, t) = DrizzleKernel.IterateAndDepositClipped(frames[f], TransformFor(transform, f), Pattern, HalfP,
                serialMoments, clip, serial.Item1, serial.Item2, 0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true, places: serialPlaces);
            serialRejected += r;
            serialTotal += t;
            var (pr, pt) = DrizzleKernel.IterateAndDepositClippedParallel(frames[f], TransformFor(transform, f), Pattern, HalfP,
                parallelMoments, clip, parallel.Item1, parallel.Item2, cw, ch, mask, true, places: parallelPlaces);
            parallelRejected += pr;
            parallelTotal += pt;
        }

        ShouldBeBitIdentical(parallel.Item1, serial.Item1, "clipped flux");
        ShouldBeBitIdentical(parallel.Item2, serial.Item2, "clipped weight");
        ShouldBeBitIdentical(parallelPlaces.Across, serialPlaces.Across, "across, of what stayed");
        ShouldBeBitIdentical(parallelPlaces.Down, serialPlaces.Down, "down, of what stayed");
        parallelTotal.ShouldBe(serialTotal);
        parallelRejected.ShouldBe(serialRejected);
        // At scale 2 a one-cell drop lands two canvas pixels from its neighbours, so few frames share a
        // cell and none reaches the weight the clip needs to judge it: nothing to reject, correctly.
        if (transform != "double")
        {
            serialRejected.ShouldBeGreaterThan(0, "the fixture's streak gives the clip something to reject");
        }
    }

    /// <summary>
    /// The same where a cell is judged by what the other frames gave it and its neighbours, as in a stack of few frames: the sums of nine cells against plain loops over them, the others' against those of a stack that never had the
    /// judged frame, and the deposit in parts against the one in one piece.
    /// </summary>
    [Theory]
    [MemberData(nameof(Transforms))]
    public void ACellAndItsNeighboursInParallel_AreTheSerialOnes(string transform)
    {
        const int Frames = 12;
        var (cw, ch) = CanvasFor(transform, Frames);
        var mask = Mask();
        var clip = DrizzleClip.From(StackingPipeline.BuildRejector(Frames), Frames) ?? throw new InvalidOperationException("twelve frames have a clip");
        clip.WithNeighbours.ShouldBeTrue();
        var frames = Enumerable.Range(0, Frames).Select(static f => Frame(f)).ToArray();
        var (one, many) = (new DrizzleMoments(3, ch, cw), new DrizzleMoments(3, ch, cw));
        for (var f = 0; f < Frames; f++)
        {
            DrizzleKernel.IterateAndAccumulateMoments(frames[f], TransformFor(transform, f), Pattern, HalfP, one, 0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true);
            DrizzleKernel.IterateAndAccumulateMomentsParallel(frames[f], TransformFor(transform, f), Pattern, HalfP, many, cw, ch, mask, true);
        }

        var (sum, weight, squares) = (Around(one.Sum), Around(one.Weight), Around(one.Squares));
        one.MakeReady(clip);
        many.MakeReady(clip);
        foreach (var moments in new[] { one, many })
        {
            ShouldBeBitIdentical(moments.Sum, sum, "sums of nine");
            ShouldBeBitIdentical(moments.Weight, weight, "weights of nine");
            ShouldBeBitIdentical(moments.Squares, squares, "squares of nine");
        }

        var (serial, parallel) = ((Planes(ch, cw), Planes(ch, cw)), (Planes(ch, cw), Planes(ch, cw)));
        var (othersOne, othersMany) = (one.Others(), many.Others());
        var (left, leftInParallel) = ((0L, 0L), (0L, 0L));
        for (var f = 0; f < Frames; f++)
        {
            othersOne.StartFrame();
            othersMany.StartFrame();
            DrizzleKernel.IterateAndAccumulateMoments(frames[f], TransformFor(transform, f), Pattern, HalfP, othersOne, 0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true);
            DrizzleKernel.IterateAndAccumulateMomentsParallel(frames[f], TransformFor(transform, f), Pattern, HalfP, othersMany, cw, ch, mask, true);
            othersOne.TakeFrom(one);
            othersMany.TakeFrom(many);
            foreach (var (had, had2, what) in new[] { (othersOne.Sum, othersMany.Sum, "sums"), (othersOne.Weight, othersMany.Weight, "weights"), (othersOne.Squares, othersMany.Squares, "squares"), (one.Slope, many.Slope, "slope") })
            {
                ShouldBeBitIdentical(had2, had, $"the {what} of all but frame {f}");
            }
            if (f == 3)
            {
                TheOthersAreAStackWithoutTheFrame(f);
            }
            var (r, t) = DrizzleKernel.IterateAndDepositClipped(frames[f], TransformFor(transform, f), Pattern, HalfP, one, clip, serial.Item1, serial.Item2, 0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true,
                others: othersOne);
            left = (left.Item1 + r, left.Item2 + t);
            (r, t) = DrizzleKernel.IterateAndDepositClippedParallel(frames[f], TransformFor(transform, f), Pattern, HalfP, many, clip, parallel.Item1, parallel.Item2, cw, ch, mask, true, others: othersMany);
            leftInParallel = (leftInParallel.Item1 + r, leftInParallel.Item2 + t);
        }

        ShouldBeBitIdentical(parallel.Item1, serial.Item1, "clipped flux");
        ShouldBeBitIdentical(parallel.Item2, serial.Item2, "clipped weight");
        leftInParallel.ShouldBe(left);
        left.Item1.ShouldBeGreaterThan(0, "the fixture's streak gives the clip something to reject");

        void TheOthersAreAStackWithoutTheFrame(int left)
        {
            var never = new DrizzleMoments(3, ch, cw);
            foreach (var f in Enumerable.Range(0, Frames).Where(f => f != left))
            {
                DrizzleKernel.IterateAndAccumulateMoments(frames[f], TransformFor(transform, f), Pattern, HalfP, never, 0, cw, 0, ch, new PixelRect(0, 0, W, H), mask, true);
            }
            var (itsSum, itsWeight, itsSquares) = (Around(never.Sum), Around(never.Weight), Around(never.Squares));
            for (var c = 0; c < 3; c++)
            {
                for (var y = 0; y < ch; y++)
                {
                    for (var x = 0; x < cw; x++)
                    {
                        if (itsWeight[c][y, x] < 0.2f)
                        {
                            continue;
                        }
                        othersOne.Weight[c][y, x].ShouldBe(itsWeight[c][y, x], 1e-4f, $"weight at ({x}, {y})");
                        (othersOne.Sum[c][y, x] / othersOne.Weight[c][y, x]).ShouldBe(itsSum[c][y, x] / itsWeight[c][y, x], 0.5f, $"mean at ({x}, {y})");
                        othersOne.Squares[c][y, x].ShouldBe(itsSquares[c][y, x], 4e-6f * (squares[c][y, x] + 1f), $"squares at ({x}, {y})");
                    }
                }
            }
        }

        // The sums of nine cells, row by row and then down, in the order in which the lanes add them.
        static float[][,] Around(float[][,] planes) => [.. planes.Select(static plane =>
        {
            var (h, w) = (plane.GetLength(0), plane.GetLength(1));
            var (across, around) = (new float[h, w], new float[h, w]);
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var three = x > 0 ? plane[y, x - 1] + plane[y, x] : plane[y, x];
                    across[y, x] = x < w - 1 ? three + plane[y, x + 1] : three;
                }
            }
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var three = y > 0 ? across[y - 1, x] + across[y, x] : across[y, x];
                    around[y, x] = y < h - 1 ? three + across[y + 1, x] : three;
                }
            }
            return around;
        })];
    }

    [Fact]
    public void TheSimdFinalDivide_IsTheScalarOne()
    {
        const int Rows = 67;
        const int Cols = 131;
        var rng = new Random(11);
        var flux = Planes(Rows, Cols);
        var weight = Planes(Rows, Cols);
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < Rows; y++)
            {
                for (var x = 0; x < Cols; x++)
                {
                    weight[c][y, x] = rng.Next(5) == 0 ? 0f : (float)rng.NextDouble() * 9f;
                    flux[c][y, x] = (float)rng.NextDouble() * 5000f;
                }
            }
        }

        var expected = flux.Select(p => p.Copy()).ToArray();
        long expectedCovered = 0;
        const float InvMax = 1f / 65535f;
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < Rows; y++)
            {
                for (var x = 0; x < Cols; x++)
                {
                    var wv = weight[c][y, x];
                    if (wv > 0f)
                    {
                        expected[c][y, x] = expected[c][y, x] / wv * InvMax;
                        expectedCovered++;
                    }
                    else
                    {
                        expected[c][y, x] = float.NaN;
                    }
                }
            }
        }

        DrizzleKernel.FinaliseDivide(flux, weight, InvMax, Rows, Cols).ShouldBe(expectedCovered);
        ShouldBeBitIdentical(flux, expected, "divided flux");
    }

    /// <summary>
    /// A frame that is put on the stack's level, and has its own sky taken off, WHILE it is deposited gives the sums of one that was levelled in a plane of its own before. The planes the
    /// strategy used to write first are gone, and nothing else may be: the tiled drizzle still writes them, and the two have to agree. Of a frame at a contrast of its own they have to agree about
    /// what it counts as well, which its plane does not hold.
    /// </summary>
    [Theory]
    [InlineData("shift", "normalised", 0, 0)]
    [InlineData("rotation", "normalised", 1, 0)]
    [InlineData("flip", "offset", 0, 1)]
    [InlineData("double", "offset", 1, 1)]
    [InlineData("shift", "contrast", 1, 1)]
    [InlineData("rotation", "contrast", 0, 0)]
    public void AFrameLevelledWhileItIsDeposited_GivesTheSumsOfOneLevelledBefore(string transform, string onto, int bayerX, int bayerY)
    {
        const float Target = 0.5f;
        var (cw, ch) = CanvasFor(transform, 3);
        var mask = Mask();
        // Each colour off from green by another way, so a level or a sky taken at the wrong place shows.
        var shifts = new ChannelShifts(new Vector2(0.31f, -0.22f), Vector2.Zero, new Vector2(-0.27f, 0.18f));
        var clip = new DrizzleClip(3f, 5f);
        var (before, now) = (new DrizzleMoments(3, ch, cw), new DrizzleMoments(3, ch, cw));
        var (steepBefore, steepNow) = (new LocalSky.SteepBlocks(), new LocalSky.SteepBlocks());
        var levelled = new List<Image>();
        var counted = new List<AlreadyLevel>();
        var levels = new List<OntoTheLevel>();
        Normalizer.CfaNormalizationStats? reference = null;
        for (var f = 0; f < 3; f++)
        {
            var raw = Frame(f, bayerX, bayerY);
            var t = TransformFor(transform, f);
            var pattern = SensorType.RGGB.GetBayerPatternMatrix(bayerX, bayerY);
            var stats = Normalizer.ComputeCfaStats(raw);
            reference ??= Normalizer.ComputeCfaStats(Frame(7, bayerX, bayerY));

            // No two frames alike, nor two colours.
            var contrast = new FrameContrast(new Vector3(0.0021f, 0.0017f, 0.0019f) * (1f + (0.1f * f)), new Vector3(1.31f, 0.83f, 0.67f) / (1f + f));
            var whole = onto switch
            {
                "normalised" => CfaLevel.Normalised(stats, Target, pattern),
                "offset" => CfaLevel.OnReference(stats, reference, pattern),
                _ => CfaLevel.AtContrast(stats, contrast, Target, pattern),
            };
            var plane = onto switch
            {
                "normalised" => Normalizer.ApplyCfa(raw, stats, Target),
                "offset" => Normalizer.OffsetCfaToReference(raw, stats, reference),
                _ => whole.AppliedInPlace(Frame(f, bayerX, bayerY)),
            };
            levelled.Add(LocalSky.Measure(plane, pattern, t, shifts, cw, ch, steepBefore).TakeOffInPlace(plane));
            counted.Add(new AlreadyLevel(onto is "contrast" ? whole : null));
            DrizzleKernel.IterateAndAccumulateMomentsParallel(levelled[f], counted[f], LightPatches.InOnePiece(W, H, t), pattern, HalfP, before, cw, ch, mask, true, shifts);

            levels.Add(new OntoTheLevel(whole, LocalSky.Of(LocalSky.Read(raw, whole, pattern, LightPatches.InOnePiece(W, H, t), shifts, cw, ch), steepNow)));
            DrizzleKernel.IterateAndAccumulateMomentsParallel(raw, levels[f], LightPatches.InOnePiece(W, H, t), pattern, HalfP, now, cw, ch, mask, true, shifts);
        }
        ShouldBeBitIdentical(now.Sum, before.Sum, "sum");
        ShouldBeBitIdentical(now.Weight, before.Weight, "weight");
        ShouldBeBitIdentical(now.Squares, before.Squares, "squares");

        before.ComputeSlope();
        now.ComputeSlope();
        var (flux, weight, fluxNow, weightNow) = (Planes(ch, cw), Planes(ch, cw), Planes(ch, cw), Planes(ch, cw));
        var (plain, plainWeight, plainNow, plainWeightNow) = (Planes(ch, cw), Planes(ch, cw), Planes(ch, cw), Planes(ch, cw));
        for (var f = 0; f < 3; f++)
        {
            var raw = Frame(f, bayerX, bayerY);
            var t = TransformFor(transform, f);
            var pattern = SensorType.RGGB.GetBayerPatternMatrix(bayerX, bayerY);
            var was = DrizzleKernel.IterateAndDepositClippedParallel(levelled[f], counted[f], LightPatches.InOnePiece(W, H, t), pattern, HalfP, before, clip, flux, weight, cw, ch, mask, true, null, shifts);
            DrizzleKernel.IterateAndDepositClippedParallel(raw, levels[f], LightPatches.InOnePiece(W, H, t), pattern, HalfP, now, clip, fluxNow, weightNow, cw, ch, mask, true, null, shifts).ShouldBe(was);
            DrizzleKernel.IterateAndDepositParallel(levelled[f], counted[f], LightPatches.InOnePiece(W, H, t), pattern, HalfP, plain, plainWeight, cw, ch, mask, true, shifts);
            DrizzleKernel.IterateAndDepositParallel(raw, levels[f], LightPatches.InOnePiece(W, H, t), pattern, HalfP, plainNow, plainWeightNow, cw, ch, mask, true, shifts);
        }
        ShouldBeBitIdentical(fluxNow, flux, "clipped flux");
        ShouldBeBitIdentical(weightNow, weight, "clipped weight");
        ShouldBeBitIdentical(plainNow, plain, "plain flux");
        ShouldBeBitIdentical(plainWeightNow, plainWeight, "plain weight");
    }

    /// <summary>
    /// Frames prepared four at a time, the last of each four ready first, make the master of frames prepared one after the other, bit for bit: they are deposited in the stack's order, and
    /// it is the stack's first frame that says which blocks are not read for a giant star, not the first one to be ready. Each frame is loaded once a pass.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task FramesThatComeInTheWrongWayRound_MakeTheMasterOfFramesOneAtATime()
    {
        const int Frames = 60;
        var ct = TestContext.Current.CancellationToken;
        var (cw, ch) = CanvasFor("rotation", Frames);
        // The last frame of each four, the first of them to be ready, has a steep patch where the others have none, so the two orders disagree about its block.
        var frames = Enumerable.Range(0, Frames).Select(f => new RawBayerFrame(f % 4 == 3 ? WithASteepPatch(Frame(f)) : Frame(f), TransformFor("rotation", f))).ToList();
        var alone = await new DrizzleStrategy().RunAsync(Job(frames, StackingPipeline.BuildRejector(Frames), cw, ch) with { FramesAtOnce = 1 }, ct);

        var loads = new int[Frames];
        TaskCompletionSource[][] ready = [.. Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, Frames).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray())];
        async Task<RawBayerFrame> LastOfFourFirst(int i, CancellationToken token)
        {
            var pass = Interlocked.Increment(ref loads[i]) - 1;
            pass.ShouldBeLessThan(2, $"frame {i} is loaded once a pass");
            if (i % 4 != 3)
            {
                await ready[pass][i + 1].Task.WaitAsync(token);
            }
            ready[pass][i].TrySetResult();
            return frames[i];
        }
        var together = await new DrizzleStrategy().RunAsync(
            Job(frames, StackingPipeline.BuildRejector(Frames), cw, ch) with { FramesAtOnce = 4, RawBayerFrameAt = LastOfFourFirst }, ct);

        loads.ShouldAllBe(static n => n == 2);
        together.DrizzleTotalDeposits.ShouldBe(alone.DrizzleTotalDeposits);
        together.DrizzleRejectedDeposits.ShouldBe(alone.DrizzleRejectedDeposits);
        for (var c = 0; c < 3; c++)
        {
            ShouldBeBitIdentical(together.Master.GetChannelArray(c), alone.Master.GetChannelArray(c), $"master channel {c}");
            ShouldBeBitIdentical(together.Coverage.ShouldNotBeNull().GetChannelArray(c), alone.Coverage.ShouldNotBeNull().GetChannelArray(c), $"coverage channel {c}");
        }
    }

    /// <summary>A frame whose photosites lie on no plane in one block's middle, as a giant star's do.</summary>
    private static Image WithASteepPatch(Image frame)
    {
        var plane = frame.GetChannelArray(0);
        for (var y = 80; y < 120; y++)
        {
            for (var x = 80; x < 120; x++)
            {
                plane[y, x] += 900_000f / (4f + Vector2.DistanceSquared(new Vector2(x, y), new Vector2(100f, 100f)));
            }
        }
        return frame;
    }

    [Theory]
    [InlineData(1, 32L, 2)] // a computer of one thread: LightsAtOnce says one
    [InlineData(16, 0L, 2)] // one short of memory: the same
    [InlineData(16, 32L, 16)]
    public void ADrizzleAlwaysPreparesAFrameBehindTheOneDepositing(int processors, long freeGigabytes, int expected)
        => DrizzleStrategy.FramesAtOnce(3008, 3008, processors, freeGigabytes << 30).ShouldBe(expected);

    [Fact]
    public async Task AFusedRun_IsEachSeparateRunBitForBit()
    {
        // The dataset bake's shape: the master over every frame, and an interleaved pair of halves,
        // each with the rejector its own frame count earns (the thresholds differ between 60 and 30).
        const int Frames = 60;
        var ct = TestContext.Current.CancellationToken;
        var (cw, ch) = CanvasFor("rotation", Frames);
        var frames = Enumerable.Range(0, Frames)
            .Select(f => new RawBayerFrame(Frame(f), TransformFor("rotation", f)))
            .ToList();
        var all = Enumerable.Range(0, Frames).ToImmutableArray();
        var even = all.Where(i => i % 2 == 0).ToImmutableArray();
        var odd = all.Where(i => i % 2 == 1).ToImmutableArray();
        var subsets = new[]
        {
            new DrizzleSubset(all, StackingPipeline.BuildRejector(all.Length)),
            new DrizzleSubset(even, StackingPipeline.BuildRejector(even.Length)),
            new DrizzleSubset(odd, StackingPipeline.BuildRejector(odd.Length)),
        };

        var fused = await new DrizzleStrategy().RunSubsetsAsync(Job(frames, null, cw, ch), subsets, ct);

        fused.Length.ShouldBe(3);
        for (var t = 0; t < subsets.Length; t++)
        {
            var pick = subsets[t].Frames;
            var alone = await new DrizzleStrategy().RunAsync(
                Job([.. pick.Select(i => frames[i])], subsets[t].Rejector, cw, ch), ct);
            fused[t].FrameCount.ShouldBe(alone.FrameCount);
            fused[t].DrizzleTotalDeposits.ShouldBe(alone.DrizzleTotalDeposits);
            fused[t].DrizzleRejectedDeposits.ShouldBe(alone.DrizzleRejectedDeposits);
            fused[t].Master.Pedestal.ShouldBe(alone.Master.Pedestal);
            for (var c = 0; c < 3; c++)
            {
                ShouldBeBitIdentical(fused[t].Master.GetChannelArray(c), alone.Master.GetChannelArray(c), $"target {t} master channel {c}");
                ShouldBeBitIdentical(fused[t].Coverage.ShouldNotBeNull().GetChannelArray(c),
                    alone.Coverage.ShouldNotBeNull().GetChannelArray(c), $"target {t} coverage channel {c}");
            }
        }

        fused[0].DrizzleRejectedDeposits.ShouldBeGreaterThan(0, "the master's clip had something to reject");
    }

    [Fact]
    public async Task ATargetNamingAFramePastTheStream_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Enumerable.Range(0, 4).Select(f => new RawBayerFrame(Frame(f), TransformFor("shift", f))).ToList();
        var (cw, ch) = CanvasFor("shift", 4);
        await Should.ThrowAsync<ArgumentException>(async () => await new DrizzleStrategy().RunSubsetsAsync(
            Job(frames, null, cw, ch), [new DrizzleSubset([0, 2, 9], null)], ct));
    }

    internal static IntegrationJob Job(List<RawBayerFrame> frames, IPixelRejector? rejector, int cw, int ch)
    {
        return new IntegrationJob(
            WarpedFrameAt: (_, _) => throw new InvalidOperationException("a drizzle asks for no warped frame"),
            ExpectedFrameCount: frames.Count,
            Options: new IntegrationOptions(Rejector: rejector, ApplyNormalization: false),
            StagingDir: Path.GetTempPath(),
            StatsRect: PixelRect.Empty,
            RawBayerFrameAt: (i, _) => Task.FromResult(frames[i]),
            DrizzleOptions: new DrizzleOptions(),
            CanvasWidth: cw,
            CanvasHeight: ch,
            BadPixelMask: [Mask()]);
    }

    internal static float[][,] Planes(int h, int w) => [new float[h, w], new float[h, w], new float[h, w]];

    /// <summary>The slope rule as the scalar code wrote it before the SIMD rewrite.</summary>
    private static void ReferenceSlope(DrizzleMoments moments)
    {
        for (var c = 0; c < moments.Sum.Length; c++)
        {
            var sum = moments.Sum[c];
            var weight = moments.Weight[c];
            var slope = moments.Slope[c];
            var h = sum.GetLength(0);
            var w = sum.GetLength(1);
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var wc = weight[y, x];
                    if (wc <= 0f)
                    {
                        continue;
                    }

                    var m = sum[y, x] / wc;
                    var s = 0f;
                    if (x > 0 && weight[y, x - 1] > 0f)
                    {
                        s = MathF.Max(s, MathF.Abs(sum[y, x - 1] / weight[y, x - 1] - m));
                    }

                    if (x < w - 1 && weight[y, x + 1] > 0f)
                    {
                        s = MathF.Max(s, MathF.Abs(sum[y, x + 1] / weight[y, x + 1] - m));
                    }

                    if (y > 0 && weight[y - 1, x] > 0f)
                    {
                        s = MathF.Max(s, MathF.Abs(sum[y - 1, x] / weight[y - 1, x] - m));
                    }

                    if (y < h - 1 && weight[y + 1, x] > 0f)
                    {
                        s = MathF.Max(s, MathF.Abs(sum[y + 1, x] / weight[y + 1, x] - m));
                    }

                    slope[y, x] = s;
                }
            }
        }
    }

    internal static void ShouldBeBitIdentical(float[][,] actual, float[][,] expected, string what)
    {
        actual.Length.ShouldBe(expected.Length);
        for (var c = 0; c < actual.Length; c++)
        {
            ShouldBeBitIdentical(actual[c], expected[c], $"{what} channel {c}");
        }
    }

    internal static void ShouldBeBitIdentical(float[,] actual, float[,] expected, string what)
    {
        actual.GetLength(0).ShouldBe(expected.GetLength(0));
        actual.GetLength(1).ShouldBe(expected.GetLength(1));
        for (var y = 0; y < actual.GetLength(0); y++)
        {
            for (var x = 0; x < actual.GetLength(1); x++)
            {
                if (BitConverter.SingleToInt32Bits(actual[y, x]) != BitConverter.SingleToInt32Bits(expected[y, x]))
                {
                    throw new ShouldAssertException(
                        $"{what} differs at ({x}, {y}): {actual[y, x]:R} against {expected[y, x]:R}");
                }
            }
        }
    }
}
