using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A colour camera's stack carries no stripe from one pixel row to the next where the frames' skies differed in one place of the photo and not
/// over the whole of it (#2815): a drizzled one (<see cref="LocalSky"/>), and one of demosaiced frames (<see cref="FrameDrift"/>).
/// </summary>
/// <remarks>
/// Drawn after the night the stripe was seen on (eta Carinae 2025-01-14, 24 mm, 116 frames): the dither drifts one way through the night, so
/// one row's red comes from the early frames and the next one's from the late, and the light of the sky moves from the left of the frame to
/// its right while its middle, which is what levelling a whole frame goes by, stays where it was. The end of that night was through cloud.
/// </remarks>
[Collection("Imaging")]
public class StackStripeTests(ITestOutputHelper output) : IDisposable
{
    private const int FrameSize = 256;
    private const int Margin = 8;
    private const int CanvasSize = FrameSize + (2 * Margin);
    private const float Sky = 1000f;
    private const float NoiseSigma = 8f;

    /// <summary>A block small enough that the stripe, which turns over in the middle of the photo, does not cancel in it.</summary>
    private const int Block = 64;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact]
    public async Task ADrizzleOfASkyThatMovesAcrossTheFrameHasNone()
    {
        var frames = BuildFrames(40, static (x, _, t) => 150f * t * ((2f * x / FrameSize) - 1f), NoiseSigma);

        var striped = PixelStripes.Measure(await DrizzleAsync(frames, levels: false), Block);
        var levelled = PixelStripes.Measure(await DrizzleAsync(frames, levels: true), Block);

        output.WriteLine($"each frame's whole sky levelled: {striped}; and place by place: {levelled}");
        striped.Size.ShouldBeGreaterThan(1.0, "the drawn night makes no stripe any more, so the reading below proves nothing");
        levelled.Size.ShouldBeLessThan(striped.Size / 3);
        levelled.IsStriped.ShouldBeFalse();
    }

    /// <summary>A sensor whose two greens stand at two levels puts both on every frame, and the dither feeds one green row from one of them.</summary>
    [Fact]
    public async Task ADrizzleOfASensorWithTwoGreensHasNone()
    {
        var frames = BuildFrames(40, static (x, y, _) => (x & 1) == 0 && (y & 1) == 1 ? 6f : 0f, NoiseSigma);

        var striped = PixelStripes.Measure(await DrizzleAsync(frames, levels: false), Block);
        var levelled = PixelStripes.Measure(await DrizzleAsync(frames, levels: true), Block);

        output.WriteLine($"greens at two levels: {striped}; each levelled by itself: {levelled}");
        striped.Channel.ShouldBe(1);
        striped.IsStriped.ShouldBeTrue("the drawn sensor makes no stripe any more, so the reading below proves nothing");
        levelled.Size.ShouldBeLessThan(striped.Size / 3);
        levelled.IsStriped.ShouldBeFalse();
    }

    /// <summary>
    /// Every frame of a steady sky reads the same, whatever its dither: what a reading owed to it the rows would carry, since they follow the
    /// dither too. A nebula's steep flank with stars on it is where a reading could; frames without noise show it to the last count.
    /// </summary>
    [Fact]
    public void EveryFrameOfASteadySkyReadsTheSame()
    {
        var frames = BuildFrames(40, static (_, _, _) => 0f, noise: 0f, static (p, _) => SteepNebulaWithStars(p));
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(0, 0);
        List<LocalSky> skies = [.. frames.Select(f => LocalSky.Measure(f.RawCfa, pattern, f.TransformToCanvas, ChannelShifts.None, CanvasSize, CanvasSize))];
        var night = LocalSky.LevelOf(skies, [.. Enumerable.Range(0, skies.Count)]);

        for (var c = 0; c < 3; c++)
        {
            var (squares, n, worst) = (0d, 0, 0f);
            for (var f = 0; f < skies.Count; f++)
            {
                var own = LocalSky.LevelOf(skies, [f]);
                for (var y = 0; y < CanvasSize; y += 4)
                {
                    for (var x = 0; x < CanvasSize; x += 4)
                    {
                        var off = MathF.Abs(own.At(c, x, y) - night.At(c, x, y)) / GrainOf(frames.Count);
                        squares += (double)off * off;
                        worst = MathF.Max(worst, off);
                        n++;
                    }
                }
            }
            var rms = Math.Sqrt(squares / n);
            output.WriteLine($"channel {c}: a frame reads the night's sky to {rms:F3} of the grain, at worst {worst:F3}");
            rms.ShouldBeLessThan(0.02, $"channel {c}");
            worst.ShouldBeLessThan(0.25f, $"channel {c}");
        }
    }

    /// <summary>
    /// A steady night has nothing to level, and levelling must not take its photo off the sky it shows. It brings it nearer: where the dither is
    /// uneven a cell's samples come from one side of its middle, which on a nebula's flank puts it off by the slope, and a sky that is taken off
    /// each sample where IT lies takes that with it.
    /// </summary>
    [Fact]
    public async Task ADrizzleOfASteadyNightStaysOnItsSky()
    {
        var frames = BuildFrames(40, static (_, _, _) => 0f, noise: 0f, static (p, _) => SteepNebulaWithStars(p));
        var plain = await DrizzleAsync(frames, levels: false);
        // Every block read: frames without noise have no usual spread to hold the flank's against.
        var levelled = await DrizzleAsync(frames, levels: true, leavesSteepBlocksOut: false);

        for (var c = 0; c < 3; c++)
        {
            var (a, b) = (plain.GetChannelArray(c), levelled.GetChannelArray(c));
            var (n, plainSquares, levelledSquares, plainWorst, levelledWorst, atTheStar) = (0, 0d, 0d, 0f, 0f, 0f);
            for (var y = 0; y < CanvasSize; y++)
            {
                for (var x = 0; x < CanvasSize; x++)
                {
                    float.IsNaN(b[y, x]).ShouldBe(float.IsNaN(a[y, x]), $"channel {c} at ({x}, {y}): the same cells are covered");
                    if (float.IsNaN(a[y, x]))
                    {
                        continue;
                    }
                    var p = new Vector2(x, y);
                    if (Vector2.Distance(p, LoneStar) <= 8f)
                    {
                        atTheStar = MathF.Max(atTheStar, MathF.Abs(b[y, x] - a[y, x]) * 65535f / GrainOf(frames.Count));
                    }
                    else if (Vector2.Distance(p, StarOnTheFlank) > 8f)
                    {
                        // Clear of the stars, whose cores a drizzle smooths with or without levelling.
                        var sky = Sky + SteepNebulaWithStars(p);
                        var (offPlain, offLevelled) = (((a[y, x] * 65535f) - sky) / GrainOf(frames.Count), ((b[y, x] * 65535f) - sky) / GrainOf(frames.Count));
                        plainSquares += (double)offPlain * offPlain;
                        levelledSquares += (double)offLevelled * offLevelled;
                        plainWorst = MathF.Max(plainWorst, MathF.Abs(offPlain));
                        levelledWorst = MathF.Max(levelledWorst, MathF.Abs(offLevelled));
                        n++;
                    }
                }
            }
            var (rmsPlain, rmsLevelled) = (Math.Sqrt(plainSquares / n), Math.Sqrt(levelledSquares / n));
            output.WriteLine($"channel {c}, off the drawn sky in the grain: {rmsPlain:F3}, at worst {plainWorst:F3}; levelled {rmsLevelled:F3}, at worst {levelledWorst:F3}; the lone star moved by {atTheStar:F3} at most");
            rmsLevelled.ShouldBeLessThan(0.6 * rmsPlain, $"channel {c}: levelling brings the photo nearer to the sky it shows");
            // The farthest cell is one of 74,000 and not the same one: in the plain photo where the flank is steepest, in the levelled one at the middle
            // of a block, where the surface read between the middles has its kink. That kink must not come to more than the plain drizzle's own worst;
            // the two are within a tenth of each other here (1.23 and 1.31 of the grain in red, 0.69 and 0.68 in green), so a tenth is the margin.
            levelledWorst.ShouldBeLessThan(1.1f * plainWorst, $"channel {c}");
            atTheStar.ShouldBeLessThan(0.25f, $"channel {c}: a star of 350 times the grain stays as it is");
        }
    }

    /// <summary>
    /// Demosaiced frames, some through a cloud that lies over the left of the photo and off its right. A clip drops such a frame at one pixel and
    /// keeps it at the next, and a filled-in red is quieter than a measured one, so which it is goes by the row.
    /// </summary>
    /// <remarks>Each clip has a cloud that beguiles it most: the line fit of a short night takes one that comes at the end for its line, and one
    /// that stands half the night not.</remarks>
    [Theory]
    [InlineData(20)]
    [InlineData(60)]
    public async Task AStackOfDemosaicedFramesThroughACloudHasNone(int count)
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = await DemosaicAsync(BuildFrames(count, count < 30 ? CloudForHalfTheNight : CloudAtTheEnd, NoiseSigma), ct);
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(count), ApplyNormalization: false);

        var striped = PixelStripes.Measure(Stream(frames, options, levels: false), Block);
        var unclipped = PixelStripes.Measure(Stream(frames, options with { Rejector = null }, levels: false), Block);
        output.WriteLine($"{count} frames clipped as they come: {striped}; not clipped: {unclipped}");
        striped.IsStriped.ShouldBeTrue("the drawn cloud makes no stripe any more, so the readings below prove nothing");
        unclipped.Size.ShouldBeLessThan(striped.Size / 3, "it is the clip that makes the stripe");

        foreach (var strategy in new IIntegrationStrategy[] { new InRamAllFramesStrategy(), StagedStrategy.Footprint(null), StagedStrategy.Float16(null), new ChunkedTwoPassStrategy() })
        {
            var job = new IntegrationJob(token => Produce(frames, token), count, options, System.IO.Path.Combine(_folders.Create("stripe-").FullName, "staging"), PixelRect.Empty);
            var reading = PixelStripes.Measure((await strategy.RunAsync(job, ct)).Master, Block);
            output.WriteLine($"  {strategy.GetType().Name}: {reading}");
            reading.Size.ShouldBeLessThan(striped.Size / 3, strategy.GetType().Name);
        }
    }

    /// <summary>
    /// A pixel no frame reached holds nothing, and a stack says so by 0 (by NaN, the two-pass one). The level that goes back into every other pixel
    /// would make it look like sky, and what reads the ring round a stack as no data (the stretch's black point, a background fit) would take it for some.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhereNoFrameReachesTheStackHoldsNothing(bool normalise)
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = await DemosaicAsync(BuildFrames(8, CloudAtTheEnd, NoiseSigma), ct);
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: normalise);

        foreach (var strategy in new IIntegrationStrategy[] { new InRamAllFramesStrategy(), StagedStrategy.Footprint(null), StagedStrategy.Float16(null), new ChunkedTwoPassStrategy() })
        {
            var job = new IntegrationJob(token => Produce(frames, token), frames.Count, options, System.IO.Path.Combine(_folders.Create("stripe-").FullName, "staging"), PixelRect.Empty);
            var master = (await strategy.RunAsync(job, ct)).Master;
            var (without, filled, lost) = (0, 0, 0);
            for (var c = 0; c < 3; c++)
            {
                var plane = master.GetChannelArray(c);
                for (var y = 0; y < CanvasSize; y++)
                {
                    for (var x = 0; x < CanvasSize; x++)
                    {
                        var nothing = plane[y, x] == 0f || float.IsNaN(plane[y, x]);
                        if (frames.TrueForAll(f => float.IsNaN(f.GetChannelArray(c)[y, x])))
                        {
                            without++;
                            filled += nothing ? 0 : 1;
                        }
                        else
                        {
                            lost += nothing ? 1 : 0;
                        }
                    }
                }
            }
            output.WriteLine($"{strategy.GetType().Name}: {without} samples no frame reached, {filled} of them with light in the stack; {lost} reached and without");
            without.ShouldBeGreaterThan(3 * CanvasSize * Margin, "the drawn frames cover the whole canvas, so the readings below prove nothing");
            filled.ShouldBe(0, strategy.GetType().Name);
            lost.ShouldBe(0, strategy.GetType().Name);
        }
    }

    /// <summary>
    /// <see cref="TilePipelinedStrategy"/> integrates strip by strip, so each strip reads the frames' skies for itself, and its last one can be a
    /// few rows thin. Where two strips meet the master has no step.
    /// </summary>
    [Theory]
    [InlineData(CanvasSize / 2)]
    [InlineData(CanvasSize - 3)]
    public async Task AStackMadeInStripsHasNoStepBetweenThem(int seam)
    {
        var frames = await DemosaicAsync(BuildFrames(60, CloudAtTheEnd, NoiseSigma), TestContext.Current.CancellationToken);
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: false);
        var whole = Integrator.Integrate(frames, options).Master;
        var above = Integrator.Integrate([.. frames.Select(f => Rows(f, 0, seam))], options).Master;
        var below = Integrator.Integrate([.. frames.Select(f => Rows(f, seam, CanvasSize))], options).Master;

        for (var c = 0; c < 3; c++)
        {
            var (one, upper, lower) = (whole.GetChannelArray(c), above.GetChannelArray(c), below.GetChannelArray(c));
            var worst = 0f;
            for (var x0 = 2 * Margin; x0 + 32 <= CanvasSize - (2 * Margin); x0 += 32)
            {
                // Against the stack made in one piece, whose pixels hold the same noise: what the cut added over 32 px of the seam.
                var step = 0f;
                for (var x = x0; x < x0 + 32; x++)
                {
                    step += (upper[seam - 1, x] - one[seam - 1, x] - (lower[0, x] - one[seam, x])) / 32f;
                }
                worst = MathF.Max(worst, MathF.Abs(step));
            }
            output.WriteLine($"cut at row {seam}, channel {c}: a step of {worst:F3} counts at most, a frame's noise being {NoiseSigma}");
            worst.ShouldBeLessThan(NoiseSigma / 16f, $"channel {c}");
        }
    }

    private static Image Rows(Image frame, int from, int to)
    {
        var planes = new float[frame.ChannelCount][,];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = new float[to - from, frame.Width];
            Array.Copy(frame.GetChannelArray(c), from * frame.Width, planes[c], 0, planes[c].Length);
        }
        return new Image(planes, frame.BitDepth, frame.MaxValue, frame.MinValue, frame.Pedestal, frame.ImageMeta);
    }

    /// <summary>Levelling a frame and giving the level back leaves the photo's own light where it was: a cloud that passed in a few frames goes, a
    /// nebula stays.</summary>
    [Fact]
    public async Task TheCloudGoesAndTheNebulaStays()
    {
        var ct = TestContext.Current.CancellationToken;
        static float Nebula(Vector2 p) => 300f * MathF.Exp(-Vector2.DistanceSquared(p, new Vector2(120, 140)) / (2f * 30f * 30f));
        var frames = BuildFrames(60, CloudAtTheEnd, NoiseSigma, static (p, _) => Nebula(p));

        var drizzled = await DrizzleAsync(frames, levels: true);
        var demosaiced = await new InRamAllFramesStrategy().RunAsync(new IntegrationJob(token => Produce(Demosaiced(frames, token), token), frames.Count,
            new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: false),
            _folders.Create("stripe-").FullName, PixelRect.Empty), ct);

        // In 16 px blocks, whose own noise is a sixteenth of the grain, clear of the ring that not every frame reaches.
        foreach (var (name, master, counts) in new[] { ("drizzled", drizzled, 65535f), ("demosaiced", demosaiced.Master, 1f) })
        {
            for (var c = 0; c < 3; c++)
            {
                var plane = master.GetChannelArray(c);
                var worst = 0f;
                for (var y0 = 2 * Margin; y0 + 16 <= CanvasSize - (2 * Margin); y0 += 16)
                {
                    for (var x0 = 2 * Margin; x0 + 16 <= CanvasSize - (2 * Margin); x0 += 16)
                    {
                        var off = 0f;
                        for (var y = y0; y < y0 + 16; y++)
                        {
                            for (var x = x0; x < x0 + 16; x++)
                            {
                                off += ((plane[y, x] * counts) - Sky - Nebula(new Vector2(x, y))) / 256f;
                            }
                        }
                        worst = MathF.Max(worst, MathF.Abs(off));
                    }
                }
                output.WriteLine($"{name}, channel {c}: at most {worst:F2} counts off the drawn sky and nebula, a frame's noise being {NoiseSigma}");
                worst.ShouldBeLessThan(NoiseSigma / 4f, $"{name}, channel {c}");
            }
        }
    }

    /// <summary>
    /// The steep glow round a giant star's burnt-out disc changes with the seeing by far more than a sky does, and a stack that levels the sky must not
    /// take it for one: every part of the star keeps the light it has in a stack of the frames as they come. The stars stand where the middle of a
    /// block's own values falls on that glow, and so rides up and down with the seeing.
    /// </summary>
    /// <remarks>Two percent of a tile's light may move. The clip by itself moves 7 percent of it off the frames' plain mean, the seeing being another in
    /// each of them.</remarks>
    [Theory]
    [InlineData(140f, 139f)]
    [InlineData(137f, 133f)]
    [InlineData(143f, 129f)]
    public void AGiantStarKeepsItsLight(float starX, float starY)
    {
        var frames = GiantFrames(new Vector2(starX, starY), skyFalls: 0f);
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: false);
        var asTheyCome = Stream(frames, options, levels: false);
        var levelled = MostLightMoved(Integrator.Integrate(frames, options).Master, asTheyCome);
        var byOwnMiddles = MostLightMoved(Stream(frames, options, MiddleOfEachBlock), asTheyCome);
        output.WriteLine($"star at ({starX}, {starY}): {levelled:P2} of its light moved at most; read by the middle of each block's own values {byOwnMiddles:P2}");
        byOwnMiddles.ShouldBeGreaterThan(0.06f, "the drawn star no longer misleads the simplest reading, so the one above proves nothing");
        levelled.ShouldBeLessThan(0.02f);

        static SkyReading MiddleOfEachBlock(Image frame)
        {
            var grid = BlockGrid.For(frame.Width, frame.Height, FrameDrift.BlockPx);
            var plane = frame.GetChannelArray(0);
            var blocks = new float[grid.Blocks];
            for (var i = 0; i < blocks.Length; i++)
            {
                var values = new List<float>();
                for (var y = 0; y < FrameDrift.BlockPx; y++)
                {
                    for (var x = 0; x < FrameDrift.BlockPx; x++)
                    {
                        values.Add(plane[(i / grid.Columns * FrameDrift.BlockPx) + y, (i % grid.Columns * FrameDrift.BlockPx) + x]);
                    }
                }
                blocks[i] = StatisticsHelper.MedianFast([.. values]);
            }
            return new SkyReading([blocks], [[.. blocks.Select(static _ => NoiseSigma)]]);
        }
    }

    /// <summary>
    /// A sky that falls through the night leaves no patch beside a giant star, where a block is read in some of the frames and not in others: the usual
    /// sky of those that read it is not the night's, which the blocks beside it go by. Levelled by that, this star's blocks stood 13 counts off in the one
    /// strategy and 79 in the other.
    /// </summary>
    /// <remarks>The clip here drops nothing, so a master holds the very samples the frames' plain mean does and differs from it by the levelling alone. A
    /// patch may be twice the master's own grain, which does not show.</remarks>
    [Fact]
    public async Task AFallingSkyLeavesNoPatchBesideAGiantStar()
    {
        var frames = GiantFrames(new Vector2(150f, 121f), skyFalls: 20f * NoiseSigma);
        var options = new IntegrationOptions(Rejector: new SigmaClipRejector(LowSigma: 1e9f, HighSigma: 1e9f), ApplyNormalization: false);
        var plainMean = Stream(frames, options with { Rejector = null }, levels: false);
        var limit = 2f * NoiseSigma / MathF.Sqrt(frames.Count);
        foreach (var strategy in new IIntegrationStrategy[] { new InRamAllFramesStrategy(), new ChunkedTwoPassStrategy() })
        {
            var job = new IntegrationJob(token => Produce(frames, token), frames.Count, options, System.IO.Path.Combine(_folders.Create("stripe-").FullName, "staging"), PixelRect.Empty);
            var patch = LargestPatch((await strategy.RunAsync(job, TestContext.Current.CancellationToken)).Master, plainMean);
            output.WriteLine($"{strategy.GetType().Name}: {patch:F2} counts at most, twice the master's grain being {limit:F2}");
            patch.ShouldBeLessThan(limit, strategy.GetType().Name);
        }
    }

    /// <summary>How far the difference of two pictures, taken in means over tiles of 8 px, strays from its middle at most.</summary>
    private static float LargestPatch(Image one, Image other)
    {
        const int side = 8;
        var (plane, from) = (one.GetChannelArray(0), other.GetChannelArray(0));
        var means = new List<float>();
        for (var y0 = 0; y0 + side <= one.Height; y0 += side)
        {
            for (var x0 = 0; x0 + side <= one.Width; x0 += side)
            {
                var sum = 0f;
                for (var y = y0; y < y0 + side; y++)
                {
                    for (var x = x0; x < x0 + side; x++)
                    {
                        sum += plane[y, x] - from[y, x];
                    }
                }
                means.Add(sum / (side * side));
            }
        }
        var middle = StatisticsHelper.MedianFast([.. means]);
        return means.Max(m => MathF.Abs(m - middle));
    }

    /// <summary>
    /// The same star in a drizzle, whose levelling takes a frame's whole surface off, the glow and all, and gives one level back for all of them: no
    /// surface follows that glow, and what the frames' come to is not what they took off. It may move as much of the light as above.
    /// </summary>
    [Theory]
    [InlineData(171f, 141f)]
    [InlineData(176f, 144f)]
    public async Task AGiantStarKeepsItsLightInADrizzle(float starX, float starY)
    {
        const int count = 40;
        var rng = new Random(2815);
        float[] widths = [.. Enumerable.Range(0, count).Select(_ => GiantWidth(rng))];
        var frames = BuildFrames(count, static (_, _, _) => 0f, NoiseSigma, (p, f) => Giant(p, new Vector2(starX, starY), widths[f]));

        var plain = await DrizzleAsync(frames, levels: false);
        var levelled = MostLightMoved(await DrizzleAsync(frames, levels: true), plain, 65535f);
        var everyBlock = MostLightMoved(await DrizzleAsync(frames, levels: true, leavesSteepBlocksOut: false), plain, 65535f);
        output.WriteLine($"star at ({starX}, {starY}): {levelled:P2} of its light moved at most; with its own blocks read {everyBlock:P2}");
        everyBlock.ShouldBeGreaterThan(0.1f, "the drawn star no longer misleads a reading of its blocks, so the one without them proves nothing");
        levelled.ShouldBeLessThan(0.02f);
    }

    [Fact]
    public void TheFirstFrameThatReachesABlockSaysForAllWhetherItIsRead()
    {
        const float none = float.NaN;
        var steep = new LocalSky.SteepBlocks();
        // The third block spreads nine times as far as the usual one; the fifth the frame does not reach.
        Read([1f, 2f, 3f, 4f, none, 6f], [1f, 1f, 9f, 1f, none, 1f]).ShouldBe([1f, 2f, none, 4f, none, 6f]);
        // In the next one the first block does, which is read all the same, and so does the fifth, which this frame is the first to reach.
        Read([1f, 2f, 3f, 4f, 5f, 6f], [9f, 1f, 1f, 1f, 9f, 1f]).ShouldBe([1f, 2f, none, 4f, none, 6f]);
        Read([1f, 2f, 3f, 4f, 5f, 6f], [1f, 1f, 1f, 1f, 1f, 1f]).ShouldBe([1f, 2f, none, 4f, none, 6f]);

        float[] Read(float[] blocks, float[] spread)
        {
            steep.LeaveOut([blocks], [spread]);
            return blocks;
        }
    }

    /// <summary>Where the first frame has no pixels, the ones after it are read against the next frame that has, which was read against the first.</summary>
    [Fact]
    public void AFrameIsReadWhereTheFirstOneDoesNotReach()
    {
        // Four blocks in a row, the same steep scene in each frame, over a sky of its own.
        static Image Frame(float sky, int from, int to)
        {
            var plane = new float[32, 128];
            for (var y = 0; y < 32; y++)
            {
                for (var x = 0; x < 128; x++)
                {
                    plane[y, x] = x >= from && x < to ? sky + (10f * x) + y : float.NaN;
                }
            }
            return new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta());
        }

        // The memory it works in holds what was there before.
        using var asNaN = ScratchMemory.HoldStartsAsNaN();
        using var drift = new FrameDrift.Reader();
        Read(Frame(100f, 0, 80)).ShouldBe([0f, 0f, 0f, 0f]);
        Read(Frame(130f, 48, 128)).ShouldBe([30f, 30f, 30f, 30f]);
        Read(Frame(90f, 0, 128)).ShouldBe([-10f, -10f, -10f, -10f]);
        // One that covers the last block alone, which the first does not, and whose sky stands off there.
        Read(Frame(75f, 96, 128)).ShouldBe([-25f, -25f, -25f, -25f]);

        float[] Read(Image frame) => [.. drift.Read(frame).Level[0].Select(static v => MathF.Round(v, 2))];
    }

    /// <summary>
    /// A roof that stands before one side of the photo in some of the frames takes the stars there with the sky. Levelled such a frame is a sky like the
    /// others' without stars, and theirs would lose its share of their light, where the clip had dropped it for being too dark: the frame has no
    /// part there (<see cref="SkyClip"/>), and every star keeps the light it has without the roof.
    /// </summary>
    /// <remarks>Read without a pixel's noise no frame is judged, which shows what the levelling by itself would do.</remarks>
    [Theory]
    [InlineData(20, 2)]
    [InlineData(30, 5)]
    public async Task BehindARoofTheStarsKeepTheirLight(int count, int blocked)
    {
        var ct = TestContext.Current.CancellationToken;
        // They drift just far enough for the photo's last column to be reached by roofed frames alone.
        var clear = BuildFrames(count, static (_, _, _) => 0f, NoiseSigma, static (p, _) => StarsOnAGrid(p), drift: 2.2f);
        var roofed = BuildFrames(count, static (_, _, _) => 0f, NoiseSigma, static (p, _) => StarsOnAGrid(p), (x, f) => f < count - blocked ? 1f : Math.Clamp((150f - x) / 40f, 0.02f, 1f), 2.2f);
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(count), ApplyNormalization: false);

        var (demosaiced, under) = (await DemosaicAsync(clear, ct), await DemosaicAsync(roofed, ct));
        using (var drift = new FrameDrift.Reader())
        {
            var levelledOnly = Stream(under, options, frame => drift.Read(frame) with { Noise = [.. Enumerable.Range(0, 3).Select(_ => Enumerable.Repeat(float.NaN, 81).ToArray())] });
            Kept("levelled only", Stream(demosaiced, options, levels: false), levelledOnly, 0f, 5f, 1f).ShouldBeLessThan(0.94f, "the drawn roof takes no light, so the readings below prove nothing");
        }

        Enumerable.Range(0, CanvasSize * CanvasSize).Count(i => demosaiced.TakeLast(blocked).Any(f => Reaches(f, i)) && !demosaiced.SkipLast(blocked).Any(f => Reaches(f, i)))
            .ShouldBeGreaterThan(CanvasSize / 2, "no pixel is reached by the roofed frames alone, so it proves nothing that none is lost");
        KeepsItsLight("BayerDrizzle", await DrizzleAsync(clear, levels: true), await DrizzleAsync(roofed, levels: true), 65535f);
        foreach (var strategy in new IIntegrationStrategy[] { new InRamAllFramesStrategy(), StagedStrategy.Footprint(null), StagedStrategy.Float16(null), new ChunkedTwoPassStrategy() })
        {
            KeepsItsLight(strategy.GetType().Name, await StackAsync(strategy, demosaiced), await StackAsync(strategy, under), 1f);
        }

        async Task<Image> StackAsync(IIntegrationStrategy strategy, List<Image> frames)
            => (await strategy.RunAsync(new IntegrationJob(token => Produce(frames, token), count, options, System.IO.Path.Combine(_folders.Create("stripe-").FullName, "staging"), PixelRect.Empty), ct)).Master;

        void KeepsItsLight(string name, Image without, Image with, float counts)
        {
            Kept(name, without, with, 0f, 5f, counts).ShouldBeInRange(0.97f, 1.03f, name);
            Kept(name, without, with, 5f, 100f, counts).ShouldBeInRange(0.97f, 1.03f, name);
            for (var c = 0; c < 3; c++)
            {
                var (a, b) = (without.GetChannelArray(c), with.GetChannelArray(c));
                Enumerable.Range(0, a.Length).Count(i => HasNothing(a[i / CanvasSize, i % CanvasSize]) != HasNothing(b[i / CanvasSize, i % CanvasSize]))
                    .ShouldBe(0, $"{name}, channel {c}: at the photo's edge, where only the roofed frames reach, it keeps what they have");
            }
        }

        static bool HasNothing(float v) => v == 0f || float.IsNaN(v);

        static bool Reaches(Image frame, int i) => !float.IsNaN(frame.GetChannelArray(0)[i / CanvasSize, i % CanvasSize]);

        float Kept(string name, Image without, Image with, float least, float most, float counts)
        {
            // Clear of the roof's edge by a block and more, and of the photo's.
            var (light, kept, stars) = (0f, 0f, 0);
            for (var j = 1; ((j + 1) * StarSpacing) < CanvasSize - (2 * Margin); j++)
            {
                for (var i = 1; ((i + 1) * StarSpacing) < CanvasSize - (2 * Margin); i++)
                {
                    var (star, peak) = StarAt(i, j);
                    if (star.X >= 210f && peak >= least * NoiseSigma && peak < most * NoiseSigma)
                    {
                        light += LightAt(without, star) * counts;
                        kept += LightAt(with, star) * counts;
                        stars++;
                    }
                }
            }
            output.WriteLine($"{blocked} of {count} frames, {name}: {stars} stars of {least} to {most} times a frame's noise keep {kept / light:P1} of their light");
            return kept / light;
        }

        static float LightAt(Image master, Vector2 star)
        {
            var (x0, y0) = ((int)MathF.Round(star.X), (int)MathF.Round(star.Y));
            var light = 0f;
            for (var c = 0; c < 3; c++)
            {
                var plane = master.GetChannelArray(c);
                var (disc, inside, ring, outside) = (0f, 0, 0f, 0);
                for (var dy = -6; dy <= 6; dy++)
                {
                    for (var dx = -6; dx <= 6; dx++)
                    {
                        var v = plane[y0 + dy, x0 + dx];
                        var far = (dx * dx) + (dy * dy);
                        if (float.IsNaN(v) || far > 36)
                        {
                            continue;
                        }
                        (disc, inside) = far <= 9 ? (disc + v, inside + 1) : (disc, inside);
                        (ring, outside) = far >= 25 ? (ring + v, outside + 1) : (ring, outside);
                    }
                }
                light += disc - (ring / outside * inside);
            }
            return light;
        }
    }

    private const int StarSpacing = 14;

    /// <summary>Where a star of a field of them stands, and how high over the sky: 2, 4, 15 or 60 times a frame's noise.</summary>
    private static (Vector2 At, float Peak) StarAt(int i, int j)
        => (new Vector2((i * StarSpacing) + (0.3f * (j % 3)), (j * StarSpacing) + (0.3f * (i % 3))), NoiseSigma * (((i + (2 * j)) & 3) switch { 0 => 2f, 1 => 4f, 2 => 15f, _ => 60f }));

    private static float StarsOnAGrid(Vector2 p)
    {
        var (star, peak) = StarAt((int)MathF.Round(p.X / StarSpacing), (int)MathF.Round(p.Y / StarSpacing));
        return peak * MathF.Exp(-Vector2.DistanceSquared(p, star) / (2f * 1.2f * 1.2f));
    }

    /// <summary>What a giant star's burnt-out disc stands at, over the sky.</summary>
    private const float GiantCeiling = 59000f;

    /// <summary>A giant star's light over the sky: a disc at the ceiling, 20 px wide, and a glow that falls to a frame's noise 83 px out.</summary>
    private static float Giant(Vector2 p, Vector2 star, float width)
        => MathF.Min(4e6f * MathF.Pow(1f + (Vector2.DistanceSquared(p, star) / (width * width)), -2.2f), GiantCeiling);

    /// <summary>Its width in one frame, which the seeing changes by 12 percent.</summary>
    private static float GiantWidth(Random rng) => 4.2f * (1f + (0.12f * Gaussian(rng)));

    /// <summary>Twenty frames of one colour with such a star in them, over a sky that falls by <paramref name="skyFalls"/> counts from the first to the
    /// last.</summary>
    private static List<Image> GiantFrames(Vector2 star, float skyFalls)
    {
        const int count = 20;
        var rng = new Random(2815);
        var frames = new List<Image>(count);
        for (var f = 0; f < count; f++)
        {
            var width = GiantWidth(rng);
            var fallen = skyFalls * f / (count - 1f);
            var plane = new float[FrameSize, FrameSize];
            for (var y = 0; y < FrameSize; y++)
            {
                for (var x = 0; x < FrameSize; x++)
                {
                    var v = Sky + Giant(new Vector2(x, y), star, width);
                    plane[y, x] = MathF.Min(v + (NoiseSigma * MathF.Sqrt(v / Sky) * Gaussian(rng)), Sky + GiantCeiling) - fallen;
                }
            }
            frames.Add(new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta()));
        }
        return frames;
    }

    /// <summary>
    /// How far a stack stands off the one of the frames as they come, as the largest share of a star's light there: in tiles of 6 px where that is 60
    /// times a frame's noise or more. <paramref name="counts"/> is what one unit of both comes to.
    /// </summary>
    private static float MostLightMoved(Image stack, Image asTheyCome, float counts = 1f)
    {
        var worst = 0f;
        for (var c = 0; c < stack.ChannelCount; c++)
        {
            var (plane, from) = (stack.GetChannelArray(c), asTheyCome.GetChannelArray(c));
            for (var y0 = 0; y0 + 6 <= stack.Height; y0 += 6)
            {
                for (var x0 = 0; x0 + 6 <= stack.Width; x0 += 6)
                {
                    var (light, off, n) = (0f, 0f, 0);
                    for (var y = y0; y < y0 + 6; y++)
                    {
                        for (var x = x0; x < x0 + 6; x++)
                        {
                            if (!float.IsNaN(from[y, x]))
                            {
                                light += (from[y, x] * counts) - Sky;
                                off += (plane[y, x] - from[y, x]) * counts;
                                n++;
                            }
                        }
                    }
                    worst = light > 60f * NoiseSigma * n ? MathF.Max(worst, MathF.Abs(off) / light) : worst;
                }
            }
        }
        return worst;
    }

    /// <summary>300 counts, 38 times a frame's noise, falling at up to 7 counts a pixel, with a star on its flank and one clear of it.</summary>
    private static float SteepNebulaWithStars(Vector2 p)
        => (300f * MathF.Exp(-Vector2.DistanceSquared(p, new Vector2(120, 140)) / (2f * 26f * 26f)))
            + (3000f * MathF.Exp(-Vector2.DistanceSquared(p, StarOnTheFlank) / (2f * 1.1f * 1.1f)))
            + (900f * MathF.Exp(-Vector2.DistanceSquared(p, LoneStar) / (2f * 1.1f * 1.1f)));

    private static readonly Vector2 StarOnTheFlank = new(150.3f, 120.6f);
    private static readonly Vector2 LoneStar = new(60.7f, 200.2f);

    /// <summary>What the frames' noise leaves in the red of their drizzle, counts: a quarter of the photosites are red.</summary>
    private static float GrainOf(int frames) => NoiseSigma / MathF.Sqrt(frames / 4f);

    /// <summary>Twice a frame's noise at the left edge and minus that at the right, over the second half of the night.</summary>
    private static float CloudForHalfTheNight(int x, int y, float t) => t > 0f ? 2f * NoiseSigma * (1f - (2f * x / FrameSize)) : 0f;

    /// <summary>Six times a frame's noise at the left edge and minus that at the right, over the last fifth of the night.</summary>
    private static float CloudAtTheEnd(int x, int y, float t) => 6f * NoiseSigma * Math.Clamp((t - 0.6f) / 0.4f, 0f, 1f) * (1f - (2f * x / FrameSize));

    /// <summary>
    /// The frames of the night: the dither drifts by <paramref name="drift"/> px along and 1.4 px down over it, <paramref name="light"/> (the photosite's x and y,
    /// and the night from -1 to 1) is what the sky adds in one place, and <paramref name="scene"/> what stands in the sky itself (a place of the
    /// canvas, and the frame). Of all that <paramref name="through"/> (the photosite's x, and the frame) is the share that reaches the camera.
    /// </summary>
    private static List<RawBayerFrame> BuildFrames(int count, Func<int, int, float, float> light, float noise, Func<Vector2, int, float>? scene = null,
        Func<int, int, float>? through = null, float drift = 2f)
    {
        var frames = new List<RawBayerFrame>(count);
        var rng = new Random(2815);
        for (var f = 0; f < count; f++)
        {
            var night = f / (count - 1f);
            var shift = new Vector2(Margin + (drift * night), Margin + (1.4f * night));
            var plane = new float[FrameSize, FrameSize];
            for (var y = 0; y < FrameSize; y++)
            {
                for (var x = 0; x < FrameSize; x++)
                {
                    var v = (Sky + light(x, y, (2f * night) - 1f) + (scene?.Invoke(new Vector2(x, y) + shift, f) ?? 0f)) * (through?.Invoke(x, f) ?? 1f);
                    plane[y, x] = noise > 0f ? v + (noise * Gaussian(rng)) : v;
                }
            }
            var meta = new ImageMeta { Instrument = "synth-stack-stripe", SensorType = SensorType.RGGB };
            frames.Add(new RawBayerFrame(
                new Image([plane], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: meta), Matrix3x2.CreateTranslation(shift)));
        }
        return frames;
    }

    /// <summary>The bake's stack of <paramref name="frames"/>: no normalisation, each frame's whole sky on one level, the stack's own clip.</summary>
    private static async Task<Image> DrizzleAsync(List<RawBayerFrame> frames, bool levels, bool leavesSteepBlocksOut = true)
    {
        var options = new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count), ApplyNormalization: false)
        {
            DrizzleSkyReference = Normalizer.ComputeCfaStats(frames[frames.Count / 2].RawCfa),
        };
        var job = DrizzleOutlierRejectionTests.BuildJob(frames, options, CanvasSize, CanvasSize) with
        {
            DrizzleOptions = new DrizzleOptions { LevelsLocalSky = levels, LeavesSteepBlocksOut = leavesSteepBlocksOut },
        };
        return (await new DrizzleStrategy().RunAsync(job, TestContext.Current.CancellationToken)).Master;
    }

    private static async Task<List<Image>> DemosaicAsync(List<RawBayerFrame> frames, CancellationToken ct)
    {
        var result = new List<Image>(frames.Count);
        await foreach (var frame in Demosaiced(frames, ct))
        {
            result.Add(frame);
        }
        return result;
    }

    /// <summary>Each frame as the bake prepares it where it does not drizzle: demosaiced with its own default and moved onto the canvas.</summary>
    private static async IAsyncEnumerable<Image> Demosaiced(List<RawBayerFrame> frames, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var frame in frames)
        {
            var colour = await frame.RawCfa.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: ct);
            yield return await colour.WarpToReferenceGridAsync(frame.TransformToCanvas, CanvasSize, CanvasSize, WarpInterpolation.Lanczos3Clamped, ct);
        }
    }

    private static Image Stream(List<Image> frames, IntegrationOptions options, bool levels)
    {
        using var drift = new FrameDrift.Reader();
        return Stream(frames, options, levels ? frame => drift.Read(frame) : static _ => null);
    }

    private static Image Stream(List<Image> frames, IntegrationOptions options, Func<Image, SkyReading?> read)
    {
        var staged = new List<StagedAlignedFrame>(frames.Count);
        foreach (var frame in frames)
        {
            staged.Add(new StagedAlignedFrame(StreamingFrameReader.InMemoryOnly(frame), frame.ImageMeta, frame.MaxValue, frame.Pedestal)
            {
                Sky = read(frame),
            });
        }
        return StreamingIntegrator.Integrate(staged, options).Master;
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

    private static IAsyncEnumerable<Image> Produce(IAsyncEnumerable<Image> frames, CancellationToken _) => frames;

    private static float Gaussian(Random rng)
        => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble()));
}
