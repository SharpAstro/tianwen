using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>A value per channel in every block of a <see cref="BlockGrid"/> (<c>[channel][block]</c>, none of them NaN), read anywhere on the picture.</summary>
internal sealed class BlockSurface(float[][] values, BlockGrid grid)
{
    private readonly Vector2 _blocks = new(grid.Columns, grid.Rows);
    private readonly Vector2 _blocksPerPixel = new(grid.Columns / (float)grid.PictureWidth, grid.Rows / (float)grid.PictureHeight);

    /// <summary>The blocks, across and down.</summary>
    public Vector2 Blocks => _blocks;

    /// <summary>How many of them a pixel is, across and down.</summary>
    public Vector2 BlocksPerPixel => _blocksPerPixel;

    /// <summary>The values of <paramref name="channel"/>, block by block and row by row.</summary>
    public ReadOnlySpan<float> Of(int channel) => values[channel];

    /// <summary>The value at (<paramref name="x"/>, <paramref name="y"/>), a pixel's own middle being its index.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float At(int channel, float x, float y) => At(channel, new Vector2(x, y));

    /// <summary>The value at <paramref name="at"/>, by the arithmetic that a graphics card can repeat (<see cref="DrizzleMath"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float At(int channel, Vector2 at)
    {
        var (before, past) = Among(at);
        // One column, or one row, has none after it: the same block is read twice, and how far past it counts nothing.
        var first = ((int)before.Y * grid.Columns) + (int)before.X;
        var (right, below) = (grid.Columns == 1 ? 0 : 1, grid.Rows == 1 ? 0 : grid.Columns);
        var channelValues = values[channel];
        return DrizzleMath.between(channelValues[first], channelValues[first + right], channelValues[first + below], channelValues[first + below + right], past.X, past.Y);
    }

    /// <summary>
    /// The value at as many places as there are lanes, to the bit what <see cref="At(int, Vector2)"/> says at each. False where they have more than one row of blocks before them, or more than two
    /// columns: a photosite's neighbours in its row seldom do, for a block is wider than the lanes reach.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAt(int channel, Vector<float> x, Vector<float> y, out Vector<float> value)
    {
        var (amongX, amongY) = (DrizzleLanes.AmongBlocks(x, _blocksPerPixel.X, _blocks.X), DrizzleLanes.AmongBlocks(y, _blocksPerPixel.Y, _blocks.Y));
        var (beforeX, beforeY) = (DrizzleLanes.BlockBefore(amongX, _blocks.X), DrizzleLanes.BlockBefore(amongY, _blocks.Y));
        var (column, row) = (beforeX.ToScalar(), beforeY.ToScalar());
        var (inColumn, inNext) = (Vector.Equals(beforeX, new Vector<float>(column)), Vector.Equals(beforeX, new Vector<float>(column + 1f)));
        if (!Vector.EqualsAll(beforeY, new Vector<float>(row)) || !Vector.EqualsAll(inColumn | inNext, Vector<int>.AllBitsSet))
        {
            value = default;
            return false;
        }
        var first = ((int)row * grid.Columns) + (int)column;
        // As in At: one column, or one row, has none after it. And the next column is read only where one of them is in it.
        var (right, below) = (grid.Columns == 1 ? 0 : 1, grid.Rows == 1 ? 0 : grid.Columns);
        var next = Vector.EqualsAll(inColumn, Vector<int>.AllBitsSet) ? 0 : 1;
        var channelValues = values[channel];
        value = DrizzleLanes.Between(Read(first), Read(first + right), Read(first + below), Read(first + below + right), amongX - beforeX, amongY - beforeY);
        return true;

        Vector<float> Read(int block) => Vector.ConditionalSelect(inColumn, new Vector<float>(channelValues[block]), new Vector<float>(channelValues[block + next]));
    }

    // The block before a place, column and row, and how far past its middle the place lies. Neither axis asks the other, so a row and a column can be told by themselves.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (Vector2 Before, Vector2 Past) Among(Vector2 at)
    {
        var among = DrizzleMath.amongBlocks(at, _blocksPerPixel, _blocks);
        var before = DrizzleMath.blockBefore(among, _blocks);
        return (before, among - before);
    }

    // What is the same in every row of the picture: how far each pixel lies from the one column's middle to the next one's, and the stretches of pixels that have those two in common.
    private sealed record Columns(float[] Along, ImmutableArray<(int From, int To, int First, int Second)> Stretches)
    {
        public static Columns Of(BlockSurface surface, BlockGrid grid)
        {
            var along = new float[grid.PictureWidth];
            var stretches = ImmutableArray.CreateBuilder<(int From, int To, int First, int Second)>(grid.Columns);
            for (var x = 0; x < along.Length; x++)
            {
                var (before, past) = surface.Among(new Vector2(x, 0f));
                var first = (int)before.X;
                along[x] = past.X;
                if (stretches.Count > 0 && stretches[^1].First == first)
                {
                    stretches[^1] = stretches[^1] with { To = x + 1 };
                }
                else
                {
                    stretches.Add((x, x + 1, first, grid.Columns == 1 ? first : first + 1));
                }
            }
            return new(along, stretches.ToImmutable());
        }
    }

    // Two threads that ask first may both work it out, to the same end.
    private Columns? _columns;

    /// <summary>The values along a row of the picture, its whole width: <see cref="At"/>'s to the bit, many of them side by side.</summary>
    public void FillRow(int channel, int y, Span<float> destination)
    {
        var columns = _columns ??= Columns.Of(this, grid);
        var (before, past) = Among(new Vector2(0f, y));
        var (row, down) = ((int)before.Y, past.Y);
        var nextRow = grid.Rows == 1 ? row : row + 1;
        var above = values[channel].AsSpan(row * grid.Columns, grid.Columns);
        var below = values[channel].AsSpan(nextRow * grid.Columns, grid.Columns);
        foreach (var (from, to, first, second) in columns.Stretches)
        {
            var (a, c) = (above[first], below[first]);
            var (b, d) = (above[second] - a, below[second] - c);
            var x = from;
            if (Vector.IsHardwareAccelerated)
            {
                for (; x + Vector<float>.Count <= to; x += Vector<float>.Count)
                {
                    var across = new Vector<float>(columns.Along, x);
                    var top = new Vector<float>(a) + (across * b);
                    var bottom = new Vector<float>(c) + (across * d);
                    (top + (down * (bottom - top))).CopyTo(destination[x..]);
                }
            }
            for (; x < to; x++)
            {
                var top = a + (columns.Along[x] * b);
                var bottom = c + (columns.Along[x] * d);
                destination[x] = top + (down * (bottom - top));
            }
        }
    }

    /// <summary>Adds this, times <paramref name="scale"/>, to a picture's planes in place; a pixel that is NaN stays so.</summary>
    public void AddTo(float[][,] planes, float scale)
    {
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = planes[c];
            var channel = c;
            ParallelFor.RunBands(plane.GetLength(0), (from, to) =>
            {
                using var some = ArrayPoolHelper.Rent<float>(plane.GetLength(1));
                var level = some.AsSpan();
                for (var y = from; y < to; y++)
                {
                    FillRow(channel, y, level);
                    var row = MemoryMarshal.CreateSpan(ref plane[y, 0], plane.GetLength(1));
                    for (var x = 0; x < row.Length; x++)
                    {
                        row[x] += scale * level[x];
                    }
                }
            });
        }
    }

    /// <summary>
    /// What the frames' skies come to, for a master made of frames that were each levelled by their own: in every block the mean of the frames that
    /// read it (<paramref name="readings"/> is <c>[frame][channel][block]</c>, NaN where a frame did not), each with the one weight it has for all of
    /// the channel. A channel no frame read a block of comes back as NaN throughout, and every other one whole.
    /// </summary>
    /// <remarks>
    /// <para>A frame's sky is a height, one for the whole picture, and a shape about it. Its weight says how near that shape lies to the one all of them
    /// have together, and nearly every frame of a clear night has all of it. The height given back is the <see cref="StatisticsHelper.BiweightMean"/> of those of
    /// the frames that have a part. A cloud that passed in a part of the night has no part in the level then, which the plain mean leaves in the master as a
    /// patch.</para>
    /// <para><b>One weight for a frame, not one in every block</b> (#3012). It was the <see cref="StatisticsHelper.BiweightMean"/> of each block for itself. Where
    /// the frames are not scaled to one level, as in the training build, their skies lie hundreds of counts apart and in groups, and from one block to the
    /// next another group tipped that balance: the master got borders and mottles. On a night of the Orion Nebula it stood up to 10 noises of a pixel off what
    /// the night's clear frames say (99th percentile), the plain mean 1.8 and this one 1.1; on 125 frames of eta Carinae, 69 of them through cloud, 17, 6.9
    /// and 0.7.</para>
    /// <para><b>Where some of the frames end the sky goes on as it was</b> (<see cref="SkyBends"/>, 2026-12-31). Past that place the mean is one of fewer frames, and what they have of their own shows as a
    /// step: after the meridian flip the camera sees the sky the other way round, so what a flat leaves of the lens's shading lies the other way round on it, and the mount seldom points where it did.</para>
    /// <para><b>Sets of frames of which all have less than a quarter in common can leave an edge</b> where either ends: what so few blocks say of a frame's bend is not followed. It can happen on a union canvas with a
    /// night framed far off the others.</para>
    /// </remarks>
    public static float[][] LevelOf(IReadOnlyList<float[][]> readings, BlockGrid grid)
    {
        var level = new float[readings[0].Length][];
        for (var c = 0; c < level.Length; c++)
        {
            var channel = c;
            level[c] = LevelOfChannel([.. readings.Select(frame => frame[channel])], grid);
            grid.Hold(level[c]);
        }
        return level;
    }

    /// <summary>
    /// How many times as far as in the better quarter of the frames a sky's shape may lie off the common one before the frame has less of a part, and from where on it has none. Nearly every frame of a clear
    /// night has the same one that way: what the frames were levelled by holds a giant star's light too, which changes with the seeing, and a mean that left the frames of poor seeing out would take some of it.
    /// </summary>
    internal const double BetterPart = 0.25;
    private const double AllOfIt = 3.0, NoneOfIt = 6.0;

    /// <summary>How often the weights are taken from the shape and the shape from them. On a night through cloud the last time moves it by a thousandth of a pixel's noise.</summary>
    private const int Rounds = 6;

    private static float[] LevelOfChannel(float[][] frames, BlockGrid grid)
    {
        var blocks = grid.Blocks;
        var shape = new float[blocks];
        var height = HeightsOver(shape, frames);
        // The middle one of the shapes to begin with, so that no cloud has a part in the first one.
        MiddleOf(frames, height, shape, isDistance: false);

        var usual = new float[blocks];
        var weight = new double[frames.Length];
        for (var round = 0; round < Rounds; round++)
        {
            height = HeightsOver(shape, frames);
            shape.CopyTo(usual, 0);
            MiddleOf(frames, height, usual, isDistance: true);
            var distance = DistancesFrom(shape, frames, height, usual);
            var ordinary = StatisticsHelper.PercentileFast(FiniteOf(distance), BetterPart);
            for (var f = 0; f < frames.Length; f++)
            {
                weight[f] = WeightOf(distance[f], ordinary);
            }
            for (var i = 0; i < blocks; i++)
            {
                double sum = 0, total = 0;
                for (var f = 0; f < frames.Length; f++)
                {
                    var v = frames[f][i] - height[f];
                    if (!float.IsNaN(v))
                    {
                        sum += weight[f] * v;
                        total += weight[f];
                    }
                }
                shape[i] = (float)(sum / total);
            }
        }

        SkyBends.GoOnWhereFramesEnd(shape, frames, height, weight, usual, grid);

        // Of the frames that have a part: the others are there for the shape of a block nothing else reached.
        float[] taken = [.. height.Where((_, f) => weight[f] > Least)];
        var at = StatisticsHelper.BiweightMean(FiniteOf(taken), new float[taken.Length]);
        for (var i = 0; i < blocks; i++)
        {
            shape[i] += at;
        }
        return shape;
    }

    internal static Span<float> FiniteOf(float[] values)
    {
        var finite = new float[values.Length];
        return finite.AsSpan(0, StatisticsHelper.CompactFinite(values, finite));
    }

    // Each frame's height over the shape: the middle one of the blocks it read. NaN for one that read none.
    private static float[] HeightsOver(float[] shape, float[][] frames)
    {
        var height = new float[frames.Length];
        Parallel.For(0, frames.Length, () => new float[shape.Length], (f, _, buffer) =>
        {
            var n = 0;
            for (var i = 0; i < shape.Length; i++)
            {
                if (frames[f][i] - shape[i] is var off && !float.IsNaN(off))
                {
                    buffer[n++] = off;
                }
            }
            height[f] = StatisticsHelper.MedianFast(buffer.AsSpan(0, n));
            return buffer;
        }, static _ => { });
        return height;
    }

    // In every block the middle one of the frames' values less their heights, or of how far these lie off the value that `into` has there.
    private static void MiddleOf(float[][] frames, float[] height, float[] into, bool isDistance)
        => Parallel.For(0, into.Length, () => new float[frames.Length], (i, _, buffer) =>
        {
            var n = 0;
            for (var f = 0; f < frames.Length; f++)
            {
                if (frames[f][i] - height[f] is var v && !float.IsNaN(v))
                {
                    buffer[n++] = isDistance ? MathF.Abs(v - into[i]) : v;
                }
            }
            into[i] = StatisticsHelper.MedianFast(buffer.AsSpan(0, n));
            return buffer;
        }, static _ => { });

    // How far each frame's own shape lies off the common one, each block counted in what is usual there: beside a giant star that is much in every frame. NaN for one that read no block.
    private static float[] DistancesFrom(float[] shape, float[][] frames, float[] height, float[] usual)
    {
        // The usual distance of few frames may come out as next to nothing.
        var least = Math.Max(0.25f * StatisticsHelper.MedianFast(FiniteOf(usual)), float.Epsilon);
        var distance = new float[frames.Length];
        Parallel.For(0, frames.Length, f =>
        {
            var (sum, n) = (0.0, 0);
            for (var i = 0; i < shape.Length; i++)
            {
                if (frames[f][i] - height[f] - shape[i] is var off && !float.IsNaN(off))
                {
                    var times = (double)off / Math.Max(usual[i], least);
                    sum += times * times;
                    n++;
                }
            }
            distance[f] = n > 0 ? (float)Math.Sqrt(sum / n) : float.NaN;
        });
        return distance;
    }

    // The weight of a frame that has no part. Never quite none, or a block that only such frames reached would have no level.
    internal const double Least = 1e-6;

    /// <summary>What a frame counts whose shape lies <paramref name="distance"/> off the common one, <paramref name="ordinary"/> being what the better quarter of them does.</summary>
    internal static double WeightOf(double distance, double ordinary)
    {
        if (double.IsNaN(distance))
        {
            return 0.0;
        }
        if (distance <= AllOfIt * ordinary)
        {
            return 1.0;
        }
        var far = ordinary > 0.0 ? ((distance / ordinary) - AllOfIt) / (NoneOfIt - AllOfIt) : 1.0;
        return far < 1.0 ? Math.Max(Least, (1.0 - (far * far)) * (1.0 - (far * far))) : Least;
    }
}
