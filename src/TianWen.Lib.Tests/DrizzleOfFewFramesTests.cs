using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The drizzle of a few frames of a colour camera (#2787). Of 5 to 29 frames a cell of red or blue gets the light of one to seven photosites, too few to find an outlier among, so it is judged together with its
/// eight neighbours, by what the other frames gave the nine (<see cref="DrizzleClip.WithNeighbours"/>).
/// </summary>
/// <remarks>Drawn frames: a flat sky with its noise, stars, and about 3 px from one frame to the next. A stack is held against that of the same frames without what passed, so what is read is what is left of it.</remarks>
public class DrizzleOfFewFramesTests(ITestOutputHelper output)
{
    private const int Size = 160, Margin = 12, Canvas = Size + (2 * Margin);

    /// <summary>One photosite's noise in one frame, and what a stack's 1 stands for; both in counts.</summary>
    private const float Noise = 8f, Full = 65535f;

    private const float Sky = 400f;

    public enum Passing
    {
        CosmicRays,
        Satellite,
        WidePlane,
        BurntOutOverADarkSky,
    }

    public static TheoryData<int, Passing> WhatPassed
    {
        get
        {
            var cases = new TheoryData<int, Passing>();
            foreach (var count in (int[])[5, 6, 8, 12, 29])
            {
                foreach (var what in Enum.GetValues<Passing>())
                {
                    cases.Add(count, what);
                }
            }
            return cases;
        }
    }

    /// <summary>
    /// A satellite's trail in one of 5 frames gave nine cells two or three samples, and where only the judged one was left out of the sums each hid behind the others: 7.7 times the stack's noise was left of it. With the trail in
    /// the slope its flanks were allowed for, and two lines stayed. And over a dark sky a burnt-out trail leaves hardly a digit of the other frames' squares in a float, and by a spread of nothing nothing is judged
    /// (<see cref="DrizzleClip.OthersSquares(float, float)"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(WhatPassed))]
    public async Task WhatPassedThroughAFrameIsNotInTheStack(int count, Passing what)
    {
        var sky = what is Passing.BurntOutOverADarkSky ? 0f : Sky;
        var rejector = StackingPipeline.BuildRejector(count);
        var (clean, stack) = (await StackAsync(Frames(count, sky), rejector), await StackAsync(Frames(count, sky, what), rejector));
        var (plain, asItComes) = (await StackAsync(Frames(count, sky), null), await StackAsync(Frames(count, sky, what), null));

        for (var c = 0; c < 3; c++)
        {
            var (without, with, before, after) = (clean.GetChannelArray(c), stack.GetChannelArray(c), plain.GetChannelArray(c), asItComes.GetChannelArray(c));
            var cells = Cells().Where(static cell => !IsNearAStar(cell.X, cell.Y)).ToArray();
            var noise = Spread([.. cells.Select(cell => without[cell.Y, cell.X])]);
            // Where it can be seen in a stack of the frames as they come.
            var hit = cells.Where(cell => after[cell.Y, cell.X] - before[cell.Y, cell.X] > 5f * noise).ToArray();
            hit.Length.ShouldBeGreaterThan(20, "nothing passed, so the readings below prove nothing");

            var left = hit.Select(cell => (with[cell.Y, cell.X] - without[cell.Y, cell.X]) / noise).ToArray();
            var visible = left.Count(static v => v > 5f);
            output.WriteLine($"{count} frames, {what}, channel {c}: {hit.Length} cells, {hit.Average(cell => (after[cell.Y, cell.X] - before[cell.Y, cell.X]) / noise):F1} times the stack's noise as the frames come, {left.Average():F2} left, over 5 in {visible}");
            Cells().Count(cell => float.IsNaN(with[cell.Y, cell.X])).ShouldBe(0, "a cell gets something from every frame, so none is empty without one");
            if (what is Passing.CosmicRays)
            {
                // One that lands on another frame's hides behind it, seldom.
                visible.ShouldBeLessThanOrEqualTo(1 + (hit.Length / 40));
            }
            else
            {
                // No line is left. A sample on its flank that it raised by hardly less than the clip allows stays, and where that is half of what a cell got, the cell stands out by itself: of 6 frames two of 346, by 5.5 and 5.1
                // where the frames as they come have 6.
                MathF.Abs(left.Average()).ShouldBeLessThan(0.3f);
                visible.ShouldBeLessThanOrEqualTo(hit.Length / 100);
                left.Max().ShouldBeLessThan(7f);
            }
        }
    }

    /// <summary>Nothing is an outlier in frames without noise, and what a star makes of nine cells is not taken for one. Of the noise itself the clip takes less than one in a hundred.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(29)]
    public async Task AStarKeepsItsLight(int count)
    {
        var (rejector, frames) = (StackingPipeline.BuildRejector(count), Frames(count, Sky, noise: 0f));

        var (plain, clipped) = (await StackAsync(frames, null), await RunAsync(frames, rejector));

        clipped.DrizzleTotalDeposits.ShouldBeGreaterThan(0);
        for (var c = 0; c < 3; c++)
        {
            var channel = c;
            var lost = Stars.Select(star => 1f - (LightAt(clipped.Master, channel, star) / LightAt(plain, channel, star))).ToArray();
            output.WriteLine($"{count} frames, channel {c}: the stars lose {100 * lost.Min():F3} to {100 * lost.Max():F3} %, {clipped.DrizzleRejectedDeposits} of {clipped.DrizzleTotalDeposits} contributions left out");
            lost.ShouldAllBe(static part => MathF.Abs(part) < 0.0005f);
        }

        var noisy = await RunAsync(Frames(count, Sky), rejector);
        ((double)noisy.DrizzleRejectedDeposits / noisy.DrizzleTotalDeposits).ShouldBeLessThan(0.01);
    }

    /// <summary>
    /// Frames moved by whole pixels give each cell one photosite, and red comes from one frame alone but where the first and the last meet. Where that one is an outlier the cell is a hole, for there is nothing else in it. It was
    /// filled with the outlier again as soon as anything stood before any frame's sky anywhere. That filling is for the cells there, where such a frame may be the only one that reaches the picture's edge.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACellThatGotNothingButAnOutlierIsEmpty(bool roof)
    {
        const int At = 60, RoofFrom = 110;
        (int X, int Y)[] moves = [(0, 0), (1, 0), (0, 1), (1, 1), (2, 2)];
        var frames = moves.Select(static move => Frame(Matrix3x2.CreateTranslation(move.X + Margin, move.Y + Margin), new Random(1), Sky, noise: 0f, stars: false)).ToList();
        frames[1].RawCfa.GetChannelArray(0)[At, At] += 500 * Noise;
        if (roof)
        {
            var plane = frames[^1].RawCfa.GetChannelArray(0);
            for (var y = 0; y < Size; y++)
            {
                for (var x = RoofFrom; x < Size; x++)
                {
                    plane[y, x] *= 0.05f;
                }
            }
        }

        var red = (await StackAsync(frames, StackingPipeline.BuildRejector(frames.Count))).GetChannelArray(0);

        Cells().Where(cell => float.IsNaN(red[cell.Y, cell.X])).ShouldBe([(At + 1 + Margin, At + Margin)]);
        // Red's last column, which the frame moved furthest reaches alone, roof or none.
        red[At + 2 + Margin, Size + Margin].ShouldBe(Sky / Full, 0.01f * Sky / Full);
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(5, true)]
    [InlineData(29, true)]
    [InlineData(30, false)]
    [InlineData(243, false)]
    public void ACellOfThirtyFramesIsJudgedAlone(int count, bool? withNeighbours)
    {
        var clip = DrizzleClip.From(StackingPipeline.BuildRejector(count), count);

        (clip?.WithNeighbours).ShouldBe(withNeighbours);
        (clip?.HaloRows).ShouldBe(withNeighbours switch { true => 2, false => 1, null => null });
    }

    /// <summary>One other frame gives nine cells of red four photosites at the most, and by those alone nobody is judged.</summary>
    [Theory]
    [InlineData(4f, true)]
    [InlineData(5.9f, true)]
    [InlineData(6.1f, false)]
    public void ASampleIsJudgedByTwoOtherFramesAtTheLeast(float photosites, bool stays)
    {
        var clip = DrizzleClip.From(StackingPipeline.BuildRejector(8), 8) ?? throw new InvalidOperationException("8 frames are enough to find an outlier among");

        // The others at 100 with a spread of 1, and a sample at 150.
        clip.Keeps(150f, 0f, 100f * photosites, photosites, 10_001f * photosites, 0f).ShouldBe(stays);
    }

    /// <summary>
    /// What a photosite reads that is known to be bad has no say. It is not in the sums of all frames, so it must not come off those as its frame's own: the others then seemed to have no spread, nothing was judged by them,
    /// and what passed there stayed.
    /// </summary>
    [Theory]
    [InlineData(6)]
    [InlineData(33)]
    public async Task AKnownDefectHasNoSayWhereSomethingPassed(int count)
    {
        var rng = new Random(5);
        var defects = new BitMatrix(Size, Size);
        var (good, bad) = (Frames(count, Sky, Passing.Satellite), Frames(count, Sky, Passing.Satellite));
        for (var i = 0; i < 600; i++)
        {
            var (x, y) = (rng.Next(Size), rng.Next(Size));
            defects[y, x] = true;
            bad.ForEach(frame => frame.RawCfa.GetChannelArray(0)[y, x] = 60_000f);
        }
        var rejector = StackingPipeline.BuildRejector(count);

        var (expected, stack) = ((await RunAsync(good, rejector, defects)).Master, (await RunAsync(bad, rejector, defects)).Master);

        for (var c = 0; c < 3; c++)
        {
            var (without, with) = (expected.GetChannelArray(c), stack.GetChannelArray(c));
            var cells = Cells().Where(cell => float.IsFinite(without[cell.Y, cell.X])).ToArray();
            var noise = Spread([.. cells.Where(static cell => !IsNearAStar(cell.X, cell.Y)).Select(cell => without[cell.Y, cell.X])]);
            // Not to the bit, for a frame's sky is read off its photosites, bad ones among them, and that decides over a sample at the limit.
            var apart = cells.Count(cell => !(MathF.Abs(with[cell.Y, cell.X] - without[cell.Y, cell.X]) < 5f * noise));
            output.WriteLine($"{count} frames, channel {c}: {apart} of {cells.Length} cells over 5 times the stack's noise apart");
            apart.ShouldBe(0);
        }
    }

    /// <summary>A cell that is judged with its neighbours needs what the other frames gave them, and one that is judged alone has no use for it: whoever mixes them up hears of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatTheOthersGaveIsAskedForWhereItIsJudgedBy(bool withNeighbours)
    {
        var frame = Frames(1, Sky)[0];
        var (moments, clip) = (new DrizzleMoments(3, Canvas, Canvas), new DrizzleClip(3f, 3f) { WithNeighbours = withNeighbours });
        float[][,] Planes() => [new float[Canvas, Canvas], new float[Canvas, Canvas], new float[Canvas, Canvas]];

        Should.Throw<ArgumentException>(() => DrizzleKernel.IterateAndDepositClipped(frame.RawCfa, frame.TransformToCanvas, SensorType.RGGB.GetBayerPatternMatrix(0, 0), 0.5f, moments, clip, Planes(), Planes(),
            0, Canvas, 0, Canvas, new PixelRect(0, 0, Size, Size), default, false, others: withNeighbours ? null : moments.Others()));
    }

    /// <summary>Where they stand on the canvas, and how high over the sky, in one frame's noise. Each has a colour of its own.</summary>
    private static readonly (Vector2 At, float Peak)[] Stars = [.. Enumerable.Range(0, 36).Select(static i => (new Vector2(Margin + 24 + (22 * (i % 6)) + (0.3f * (i % 5)), Margin + 24 + (22 * (i / 6)) + (0.3f * (i % 4))), MathF.Pow(10f, 0.6f + (1.7f * ((i * 7) % 36) / 36f))))];

    private static bool IsNearAStar(int x, int y) => Array.Exists(Stars, star => Vector2.Distance(star.At, new Vector2(x, y)) < 6f);

    /// <summary>The cells that every frame reaches, however it was moved.</summary>
    private static IEnumerable<(int X, int Y)> Cells() => from y in Enumerable.Range(2 * Margin, Canvas - (4 * Margin)) from x in Enumerable.Range(2 * Margin, Canvas - (4 * Margin)) select (x, y);

    private static List<RawBayerFrame> Frames(int count, float sky, Passing? what = null, float noise = Noise)
    {
        var frames = new List<RawBayerFrame>(count);
        for (var f = 0; f < count; f++)
        {
            var rng = new Random((100 * count) + f);
            var moved = new Vector2(Margin + Math.Clamp(3f * Gaussian(rng), -9f, 9f), Margin + Math.Clamp(3f * Gaussian(rng), -9f, 9f));
            frames.Add(Frame(Matrix3x2.CreateTranslation(moved), rng, sky, noise, stars: true, what is Passing.CosmicRays || f == count / 2 ? what : null));
        }
        return frames;
    }

    private static RawBayerFrame Frame(Matrix3x2 toCanvas, Random rng, float sky, float noise, bool stars, Passing? what = null)
    {
        var plane = new float[Size, Size];
        // The same noise with and without what passes, which draws from a generator of its own.
        var its = new Random(rng.Next());
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var at = Vector2.Transform(new Vector2(x, y), toCanvas);
                var light = 0f;
                for (var s = 0; stars && s < Stars.Length; s++)
                {
                    var away = Vector2.DistanceSquared(at, Stars[s].At);
                    if (away < 64f)
                    {
                        // Red, green or blue twice as bright as the others.
                        var colour = (x & 1) + (y & 1) == s % 3 ? 2f : 1f;
                        light += colour * Stars[s].Peak * Noise * MathF.Exp(-away / (2f * 1.1f * 1.1f));
                    }
                }
                // A line through the middle of the sky, as wide in every frame's photosites as on the canvas.
                var off = MathF.Abs(((at.X - (Canvas / 2f)) * 0.454f) - ((at.Y - (Canvas / 2f)) * 0.891f));
                light += what switch
                {
                    Passing.CosmicRays when its.NextDouble() < 8e-4 => Noise * MathF.Pow(10f, 1f + (1.7f * its.NextSingle())),
                    Passing.Satellite => 100f * Noise * Across(off, 2.5f),
                    Passing.WidePlane => 30f * Noise * Across(off, 9f),
                    Passing.BurntOutOverADarkSky => MathF.Min(64000f, 100_000f * Across(off, 2.5f)),
                    _ => 0f,
                };
                plane[y, x] = sky + light + (noise * Gaussian(rng));
            }
        }
        var meta = new ImageMeta { Instrument = "synth-few-frames", SensorType = SensorType.RGGB };
        return new RawBayerFrame(new Image([plane], BitDepth.Float32, maxValue: Full, minValue: 0f, pedestal: 0f, imageMeta: meta), toCanvas);

        static float Across(float off, float width) => MathF.Exp(-off * off / (2f * (width / 2.3548f) * (width / 2.3548f)));
    }

    private static async Task<IntegrationResult> RunAsync(List<RawBayerFrame> frames, IPixelRejector? rejector, BitMatrix? defects = null)
    {
        var job = DrizzleOutlierRejectionTests.BuildJob(frames, new IntegrationOptions(Rejector: rejector, ApplyNormalization: false), Canvas, Canvas);
        return await new DrizzleStrategy().RunAsync(defects is { } bad ? job with { BadPixelMask = [bad] } : job, TestContext.Current.CancellationToken);
    }

    private static async Task<Image> StackAsync(List<RawBayerFrame> frames, IPixelRejector? rejector) => (await RunAsync(frames, rejector)).Master;

    /// <summary>A star's light within 4 px, over the sky between 7 and 9 px from it.</summary>
    private static float LightAt(Image master, int channel, (Vector2 At, float Peak) star)
    {
        var plane = master.GetChannelArray(channel);
        var (x0, y0) = ((int)MathF.Round(star.At.X), (int)MathF.Round(star.At.Y));
        var (disc, inside, ring, outside) = (0f, 0, 0f, 0);
        for (var dy = -9; dy <= 9; dy++)
        {
            for (var dx = -9; dx <= 9; dx++)
            {
                var far = (dx * dx) + (dy * dy);
                (disc, inside) = far <= 16 ? (disc + plane[y0 + dy, x0 + dx], inside + 1) : (disc, inside);
                (ring, outside) = far is >= 49 and <= 81 ? (ring + plane[y0 + dy, x0 + dx], outside + 1) : (ring, outside);
            }
        }
        return disc - (ring / outside * inside);
    }

    /// <summary>The standard deviation of <paramref name="values"/>, read off their quartiles.</summary>
    private static float Spread(float[] values)
    {
        Array.Sort(values);
        return (values[values.Length * 3 / 4] - values[values.Length / 4]) / 1.349f;
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}
