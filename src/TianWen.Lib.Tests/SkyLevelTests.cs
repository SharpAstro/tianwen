using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The sky that a master made of levelled frames is given back (<see cref="BlockSurface.LevelOf"/>): one smooth sky whatever the night did, with no steps from block to block and
/// none of its clouds.
/// </summary>
public class SkyLevelTests(ITestOutputHelper output)
{
    // The blocks of a camera of 12 megapixels, and what one reading of one frame is uncertain by, in counts.
    private const int Columns = 130, Rows = 88;
    private const float Noise = 14f;
    private static readonly BlockGrid Grid = new(32 * Columns, 32 * Rows, Columns, Rows);

    // How many columns further on a photo lies that was taken after the meridian.
    private const int Aside = 14;

    /// <summary>The skies of frames that nobody scaled to one level lie thousands of counts apart. Of each block for itself, a robust mean gives them other weights here than beside it.</summary>
    [Fact]
    public void FramesWhoseSkiesLieFarApartLeaveNoSteps()
    {
        var random = new Random(28);
        // From the middle one, those of a night of the Orion Nebula (2021-11-28), every fourth frame; the lower it stands, the brighter the sky and the steeper.
        float[] night = [-1088, -1069, -1017, -921, -713, -552, -281, 54, 684, 1260, 2194, 3020, 4048, 5185];
        var frames = Enumerable.Range(0, 4 * night.Length).Select(i => Frame(random, night[i / 4] + (10f * (i % 4)), Slope(random, 0.04f * (night[i / 4] + 1500f)))).ToArray();

        var steps = StepsOf(BlockSurface.LevelOf(frames, Grid)[0]);

        var plain = StepsOf(PlainMeanOf(frames));
        var byTheBlock = StepsOf([.. Enumerable.Range(0, Grid.Blocks).Select(i => StatisticsHelper.BiweightMean([.. frames.Select(f => f[0][i])], new float[frames.Length]))]);
        output.WriteLine($"from a block to those beside it: {steps:F2} counts, the plain mean {plain:F2}, a robust mean of each block {byTheBlock:F2}");
        steps.ShouldBeLessThan(1.15f * plain);
        byTheBlock.ShouldBeGreaterThan(2f * plain);
    }

    /// <summary>Clouds through more than half of the frames, each somewhere else, are no part of it.</summary>
    [Fact]
    public void CloudsHaveNoPartInIt()
    {
        var random = new Random(125);
        var clear = Enumerable.Range(0, 40).Select(i => Frame(random, 3f * i, Slope(random, 30f))).ToArray();
        var cloudy = Enumerable.Range(0, 50).Select(i => Frame(random, 100f + (40f * i), Cloud(random, 300f + (30f * i)))).ToArray();

        var level = BlockSurface.LevelOf([.. clear, .. cloudy], Grid)[0];

        var (off, plain) = (ApartFrom(level, PlainMeanOf(clear)), ApartFrom(PlainMeanOf([.. clear, .. cloudy]), PlainMeanOf(clear)));
        output.WriteLine($"off what the clear frames say: {off:F1} counts, the plain mean {plain:F1}");
        off.ShouldBeLessThan(0.3f * Noise);
        off.ShouldBeLessThan(0.1f * plain);

        // Nor of its height, which ApartFrom leaves out.
        var higher = level.Average() - PlainMeanOf(clear).Average();
        output.WriteLine($"over the clear frames' mean: {higher:F1} counts");
        Math.Abs(higher).ShouldBeLessThan(Noise);
    }

    /// <summary>Frames that reach a part of the picture only leave no edge where they end, however bright their sky, while they share over half of their blocks with the others.</summary>
    [Fact]
    public void AFrameThatReachesAPartLeavesNoEdge()
    {
        var random = new Random(9);
        var frames = Enumerable.Range(0, 30).Select(i => Frame(random, i < 12 ? 800f : 0f, Slope(random, 20f), upToColumn: i < 12 ? Columns / 2 : Columns)).ToArray();

        var level = BlockSurface.LevelOf(frames, Grid)[0];

        var edge = Enumerable.Range(0, Rows).Average(row => level[(row * Columns) + (Columns / 2)] - level[(row * Columns) + (Columns / 2) - 1]);
        output.WriteLine($"where twelve frames of thirty end: {edge:F2} counts");
        Math.Abs(edge).ShouldBeLessThan(0.1f * Noise);
    }

    /// <summary>
    /// A mount that turned over at the meridian points a little beside where it did, and what the flat leaves of the lens's shading lies the other way round on the sky. Where only the photos of the one side reach, the
    /// level is nevertheless the sky that all of them have together: near to the one made of the same photos before their ends were cut off, and without an edge where the others end. Where every photo reaches it is their mean,
    /// as ever.
    /// </summary>
    [Theory]
    [InlineData(8, 8)]
    [InlineData(14, 2)]
    [InlineData(2, 14)]
    [InlineData(2, 2)]
    public void PhotosOfBothSidesOfTheMeridianLeaveNoEdge(int before, int after)
    {
        static float Nebula(float x, float y) => 200f * MathF.Exp(-(((x - 0.3f) * (x - 0.3f)) + (y * y)) / 0.05f);
        static bool AllReach(int block) => block % Columns is >= Aside and < Columns - Aside;

        var (jumps, past) = (new List<double>(), new List<double>());
        foreach (var random in Enumerable.Range(28, 8).Select(static night => new Random(night)))
        {
            var whole = Enumerable.Range(0, before + after).Select(i =>
            {
                var (turned, own) = (i >= before, Slope(random, 6f));
                return Frame(random, 10f * i, (x, y) => Nebula(x, y) + (40f * Shading(x, y, turned, steeper: 1f)) + own(x, y));
            }).ToArray();
            float[][][] frames = [.. whole.Select((frame, i) => new[] { frame[0].Select((v, block) => i < before ? block % Columns < Columns - Aside ? v : float.NaN : block % Columns >= Aside ? v : float.NaN).ToArray() })];

            var (level, truth) = (BlockSurface.LevelOf(frames, Grid)[0], BlockSurface.LevelOf(whole, Grid)[0]);

            // Less what lies in the sky the level is smooth: what the photos' own skies come to where all of them reach, going on past where some of them end.
            float[] smooth = [.. level.Select((v, i) => v - Nebula(((i % Columns) / (float)Columns) - 0.5f, ((i / Columns) / (float)Rows) - 0.5f))];
            jumps.AddRange([JumpAt(smooth, Columns - Aside), JumpAt(smooth, Aside)]);

            // Half a strip across and a sixth of it down at a time.
            float[] apart = [.. level.Zip(truth, static (a, b) => a - b)];
            var height = StatisticsHelper.MedianFast([.. apart.Where(static (_, i) => AllReach(i))]);
            past.AddRange(apart.Index().Where(static b => !AllReach(b.Index))
                .GroupBy(static b => (b.Index % Columns / (Aside / 2), b.Index / Columns * 6 / Rows)).Select(tile => (double)(tile.Average(static b => b.Item) - height)));

            var mean = PlainMeanOf(frames);
            float[] off = [.. Enumerable.Range(0, Grid.Blocks).Where(AllReach).Select(i => level[i] - mean[i])];
            (off.Max() - off.Min()).ShouldBeLessThan(0.01f, "where every photo reaches it is their mean, but for its height");
        }

        var (jump, away) = (RootMeanSquareOf(jumps), RootMeanSquareOf(past));
        output.WriteLine($"{before} photos before the meridian and {after} after it: the level jumps by {jump:F2} counts where some end, and past there it lies {away:F2} off the one of the whole photos");
        jump.ShouldBeLessThan(1.1);
        away.ShouldBeLessThan(2.9);
    }

    /// <summary>
    /// Under a bright sky the shading stands far over the noise, and the few photos of the one side lie too far off the many of the other to have a part in the level. Where they alone reach, their sky says how it goes on all the
    /// same, less the slope that it has over the others' where all of them look. A cloud through two of them says nothing beside those.
    /// </summary>
    [Fact]
    public void AFewPhotosWithoutAPartSayHowTheSkyGoesOn()
    {
        var random = new Random(31);
        const int Many = 12, Few = 4;
        var frames = Enumerable.Range(0, Many + Few + 2).Select(i =>
        {
            var (turned, cloud) = (i >= Many, i < Many + Few ? (_, _) => 0f : Cloud(random, 3000f));
            return Frame(random, 10f * i, (x, y) => (400f * Shading(x, y, turned)) + cloud(x, y), fromColumn: turned ? Aside : 0, upToColumn: turned ? Columns : Columns - Aside);
        }).ToArray();

        var level = BlockSurface.LevelOf(frames, Grid)[0];

        // Column by column off the sky of the many, which goes on where they end.
        float[] off = [.. Enumerable.Range(0, Columns).Select(column => Enumerable.Range(0, Rows).Average(row => level[(row * Columns) + column] - (400f * Shading((column / (float)Columns) - 0.5f, (row / (float)Rows) - 0.5f, turned: false))))];
        var all = off[Aside..^Aside].Average();
        var (inside, past) = (off[..^Aside].Max(o => Math.Abs(o - all)), off[^Aside..].Max(o => Math.Abs(o - all)));
        output.WriteLine($"off the sky of the {Many} photos: {inside:F2} counts at the most where they are, {past:F2} where only the {Few} others and two in cloud reach");
        inside.ShouldBeLessThan(0.2f * Noise);
        past.ShouldBeLessThan(0.3f * Noise);
    }

    /// <summary>
    /// A photo without a part that read nothing of what all photos read, as one in cloud that is framed off it, says nothing beside one that is known to lie far off, and yet gives a sky to what it alone reaches.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(0.001f)]
    [InlineData(0f)]
    public void APhotoThatReadNothingOfWhatAllReadSaysNothingBesideAnother(float apart)
    {
        // Four with a part read the left two thirds, so much over and under the sky in turn: the less, the farther off the others lie beside them. Past there only the two without one reach: the first lies far off where all look, the second read none of it.
        const int Shared = 2 * Columns / 3, Alone = Columns - 1;
        static float[] FrameOf(Func<int, int, float> value) => [.. Enumerable.Range(0, Grid.Blocks).Select(i => value(i % Columns, i / Columns))];
        static float InTurn(int column, int row) => (column + row) % 2 == 0 ? 1f : -1f;

        float[][] frames =
        [
            .. Enumerable.Range(0, 4).Select(f => FrameOf((column, row) => column < Shared ? (f % 2 == 0 ? apart : -apart) * InTurn(column, row) : float.NaN)),
            FrameOf((column, row) => column < Shared ? 30f * InTurn(column, row) : column < Alone ? 7f : float.NaN),
            FrameOf((column, _) => column >= Shared ? 500f : float.NaN),
        ];
        var sky = new float[Grid.Blocks];
        double[] weight = [1.0, 1.0, 1.0, 1.0, BlockSurface.Least, BlockSurface.Least];

        SharedSky.GoOnWhereFramesEnd(sky, frames, new float[frames.Length], weight, [.. Enumerable.Repeat(1f, Grid.Blocks)], Grid);

        var (both, alone) = (sky.Where(static (_, i) => i % Columns is >= Shared and < Alone).ToArray(), sky.Where(static (_, i) => i % Columns >= Alone).ToArray());
        output.WriteLine($"where both reach: {both.Min():F2} to {both.Max():F2}, where the second alone does: {alone.Min():F2} to {alone.Max():F2}");
        both.ShouldAllBe(v => Math.Abs(v - 7f) < 1f);
        alone.ShouldAllBe(v => Math.Abs(v - 500f) < 1f);
    }

    /// <summary>
    /// A strip that all photos share tells little of how one lies far off it, and what is wrong there grows with the distance. So a slope is followed a little way and held: the level never lies further off what the photos
    /// say that reach a place than the two lots lie apart within the strip. Where hardly anything is shared none is followed at all, and the level is what those photos say.
    /// </summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(8, false)]
    public void ASlopeIsNotFollowedFarPastWhatAllPhotosShare(int shared, bool isFollowed)
    {
        var random = new Random(77);
        var reach = (Columns + shared) / 2;
        var frames = Enumerable.Range(0, 16).Select(i =>
        {
            var tilt = i < 8 ? 40f : -40f;
            return Frame(random, 10f * i, (x, y) => tilt * (x + (2f * x * MathF.Abs(x)) + (0.5f * y)), fromColumn: i < 8 ? 0 : Columns - reach, upToColumn: i < 8 ? reach : Columns);
        }).ToArray();

        var level = BlockSurface.LevelOf(frames, Grid)[0];

        // Column by column, each lot less its height over the strip.
        float[][] lots = [ColumnsOf(frames[..8]), ColumnsOf(frames[8..])];
        var strip = (Columns - reach)..reach;
        lots = [.. lots.Select(lot => (float[])[.. lot.Select(v => v - lot[strip].Average())])];
        var off = Enumerable.Range(0, Columns).Select(column => Enumerable.Range(0, Rows).Average(row => level[(row * Columns) + column])).ToArray();
        off = [.. off.Select(v => v - off[strip].Average())];
        var apart = Enumerable.Range(strip.Start.Value, shared).Max(column => Math.Abs(lots[0][column] - lots[1][column]));
        var past = Enumerable.Range(0, Columns).Where(column => column < strip.Start.Value || column >= strip.End.Value).Max(column => Math.Abs(off[column] - (column < reach ? lots[0] : lots[1])[column]));
        output.WriteLine($"{shared} columns shared: the lots lie up to {apart:F1} counts apart in them, the level past them up to {past:F1} off what the photos say there");
        past.ShouldBeLessThan(isFollowed ? apart : 0.1f);
    }

    private static double RootMeanSquareOf(IEnumerable<double> values) => Math.Sqrt(values.Average(static v => v * v));

    // The mean of the frames that reach it, column by column; NaN where none does.
    private static float[] ColumnsOf(float[][][] frames)
        => [.. Enumerable.Range(0, Columns).Select(column => Enumerable.Range(0, Rows).Average(row => frames.Average(f => f[0][(row * Columns) + column])))];

    // How much higher the level lies past a column than before it, by a line through the ten columns on either side.
    private static double JumpAt(float[] level, int column)
    {
        return Reaching(column, 1) - Reaching(column - 1, -1);

        double Reaching(int from, int step)
        {
            var means = Enumerable.Range(0, 10).Select(i => Enumerable.Range(0, Rows).Average(row => (double)level[(row * Columns) + from + (step * i)])).ToArray();
            var slope = Enumerable.Range(0, 10).Sum(i => (i - 4.5) * means[i]) / 82.5;
            // Half a column before the first of them.
            return means.Average() - (5.0 * slope);
        }
    }

    /// <summary>
    /// A block that nothing but cloudy frames reach has a sky that they say, set onto the clear frames' where these end, so the clouds make no step there; and one that no frame reaches has its neighbours'.
    /// </summary>
    [Fact]
    public void ABlockIsNeverWithoutASky()
    {
        var random = new Random(3);
        var frames = Enumerable.Range(0, 20).Select(i => Frame(random, 0f, i < 8 ? Cloud(random, 2000f) : (_, _) => 0f, upToColumn: i < 8 ? Columns - 1 : Columns - 10)).ToArray();

        var level = BlockSurface.LevelOf(frames, Grid)[0];

        level.ShouldAllBe(v => float.IsFinite(v));

        // Each cloudy frame less its own middle one, the clear frames' heights being none.
        float[][] cloudy = [.. frames[..8].Select(f => (float[])[.. f[0].Select(v => v - StatisticsHelper.MedianFast([.. f[0].Where(float.IsFinite)]))])];
        const int End = Columns - 10;
        var bySelf = Enumerable.Range(0, Rows).Average(row => Math.Abs(cloudy.Average(f => f[(row * Columns) + End])));
        var steps = Enumerable.Range(0, Rows).Average(row => Math.Abs(level[(row * Columns) + End] - level[(row * Columns) + End - 1]));
        var past = Enumerable.Range(0, Grid.Blocks).Where(static i => i % Columns is >= End and < Columns - 1).Max(i => Math.Abs(level[i]));
        output.WriteLine($"where the clear frames end the cloudy ones by themselves say {bySelf:F0} counts, the level steps by {steps:F1} and lies up to {past:F1} off the clear sky past it");
        bySelf.ShouldBeGreaterThan(5f * Noise);
        steps.ShouldBeLessThan(0.25f * bySelf);
        past.ShouldBeLessThan(bySelf);

        float[][] none = [[.. Enumerable.Repeat(float.NaN, Grid.Blocks)]];
        BlockSurface.LevelOf([none, none], Grid)[0].ShouldAllBe(v => float.IsNaN(v));
        BlockSurface.LevelOf([none, frames[0]], Grid)[0].ShouldAllBe(v => float.IsFinite(v));
    }

    // What a flat that does not fit leaves of the lens's shading. It lies on the sensor, and after the meridian the camera is turned half round.
    private static float Shading(float x, float y, bool turned, float steeper = 0f)
    {
        const float Shift = Aside / (float)Columns;
        var (across, down) = (((x + 0.5f - (turned ? Shift : 0f)) / (1f - Shift)) - 0.5f, y);
        (across, down) = turned ? (-across, -down) : (across, down);
        return across + (0.5f * down) + (across * across) + (down * down) + (steeper * across * across * across);
    }

    private static float[][] Frame(Random random, float height, Func<float, float, float> shape, int upToColumn = Columns, int fromColumn = 0)
    {
        var blocks = new float[Grid.Blocks];
        for (var i = 0; i < blocks.Length; i++)
        {
            var (x, y) = (((i % Columns) / (float)Columns) - 0.5f, ((i / Columns) / (float)Rows) - 0.5f);
            blocks[i] = i % Columns >= fromColumn && i % Columns < upToColumn ? height + shape(x, y) + (Noise * Gauss(random)) : float.NaN;
        }
        return [blocks];
    }

    private static Func<float, float, float> Slope(Random random, float most)
    {
        var (across, down) = (most * ((2f * random.NextSingle()) - 1f), most * ((2f * random.NextSingle()) - 1f));
        return (x, y) => (across * x) + (down * y);
    }

    private static Func<float, float, float> Cloud(Random random, float height)
    {
        var (atX, atY, reach) = (random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, 0.15f + (0.25f * random.NextSingle()));
        return (x, y) => height * MathF.Exp(-(((x - atX) * (x - atX)) + ((y - atY) * (y - atY))) / (2f * reach * reach));
    }

    private static float Gauss(Random random) => MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(2f * MathF.PI * random.NextSingle());

    private static float[] PlainMeanOf(IReadOnlyList<float[][]> frames) => [.. Enumerable.Range(0, Grid.Blocks).Select(i => frames.Average(f => f[0][i]))];

    // How far the middle block lies off the mean of the four beside it.
    private static float StepsOf(float[] level)
    {
        var off = new List<float>();
        for (var i = Columns + 1; i < Grid.Blocks - Columns - 1; i++)
        {
            if (i % Columns is not 0 and not Columns - 1)
            {
                off.Add(MathF.Abs(level[i] - (0.25f * (level[i - 1] + level[i + 1] + level[i - Columns] + level[i + Columns]))));
            }
        }
        return StatisticsHelper.MedianFast([.. off]);
    }

    // Root mean square, each about its own middle.
    private static float ApartFrom(float[] level, float[] truth)
    {
        float[] off = [.. level.Zip(truth, static (a, b) => a - b)];
        var middle = off.Average();
        return MathF.Sqrt(off.Average(v => (v - middle) * (v - middle)));
    }
}
