using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>A value per channel in every block of a <see cref="BlockGrid"/> (<c>[channel][block]</c>, none of them NaN), read anywhere on the picture.</summary>
internal sealed class BlockSurface(float[][] values, BlockGrid grid)
{
    /// <summary>The value at (<paramref name="x"/>, <paramref name="y"/>), a pixel's own middle being its index.</summary>
    public float At(int channel, float x, float y)
    {
        var (column, nextColumn, across) = grid.AcrossAt(x + 0.5f);
        var (row, nextRow, down) = grid.DownAt(y + 0.5f);
        var channelValues = values[channel];
        var (above, below) = (row * grid.Columns, nextRow * grid.Columns);
        var top = channelValues[above + column] + (across * (channelValues[above + nextColumn] - channelValues[above + column]));
        var bottom = channelValues[below + column] + (across * (channelValues[below + nextColumn] - channelValues[below + column]));
        return top + (down * (bottom - top));
    }

    /// <summary>Adds this, times <paramref name="scale"/>, to a picture's planes in place; a pixel that is NaN stays so.</summary>
    public void AddTo(float[][,] planes, float scale)
    {
        for (var c = 0; c < planes.Length; c++)
        {
            var plane = planes[c];
            var channel = c;
            Parallel.For(0, plane.GetLength(0), y =>
            {
                var row = MemoryMarshal.CreateSpan(ref plane[y, 0], plane.GetLength(1));
                for (var x = 0; x < row.Length; x++)
                {
                    row[x] += scale * At(channel, x, y);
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
    /// have together: whole as far as the better quarter of the frames keep to it, none from <see cref="NoPart"/> times that on. A cloud that passed in a
    /// part of the night has no part in the level then, which the plain mean leaves in the master as a patch.</para>
    /// <para><b>One weight for a frame, not one in every block</b> (#3012). It was the <see cref="StatisticsHelper.BiweightMean"/> of each block for itself. Where
    /// the frames are not scaled to one level, as in the training build, their skies lie hundreds of counts apart and in groups, and from one block to the
    /// next another group tipped that balance: the master got borders and mottles, of 6 noises of a pixel on a night of the Orion Nebula. On 125 frames of eta
    /// Carinae, more than half of them through cloud, it stood 5.7 noises off what the clear ones say, the plain mean 2.8, and this one 0.3.</para>
    /// </remarks>
    public static float[][] LevelOf(IReadOnlyList<float[][]> readings, BlockGrid grid)
    {
        var level = new float[readings[0].Length][];
        for (var c = 0; c < level.Length; c++)
        {
            var channel = c;
            level[c] = LevelOf([.. readings.Select(frame => frame[channel])], grid.Blocks);
            grid.Hold(level[c]);
        }
        return level;
    }

    /// <summary>The part of the frames that says how near a sky's shape lies to the common one, and from how many times that on a frame has no part.</summary>
    private const double BetterPart = 0.25, NoPart = 6.0;

    /// <summary>How often the weights are taken from the shape and the shape from them. On a night through cloud the last time moves it by half a hundredth of a pixel's noise.</summary>
    private const int Rounds = 6;

    private static float[] LevelOf(float[][] frames, int blocks)
    {
        var shape = new float[blocks];
        var height = new float[frames.Length];
        var distance = new float[frames.Length];
        Place(frames, shape, height, distance);

        // The middle one of the shapes to begin with, so that no cloud has a part in the first one.
        var column = new float[frames.Length];
        for (var i = 0; i < blocks; i++)
        {
            for (var f = 0; f < frames.Length; f++)
            {
                column[f] = frames[f][i] - height[f];
            }
            shape[i] = StatisticsHelper.MedianFast(column.AsSpan(0, StatisticsHelper.CompactFinite(column, column)));
        }

        var weight = new double[frames.Length];
        for (var round = 0; round < Rounds; round++)
        {
            Place(frames, shape, height, distance);
            var usual = StatisticsHelper.PercentileFast(column.AsSpan(0, StatisticsHelper.CompactFinite(distance, column)), BetterPart);
            for (var f = 0; f < frames.Length; f++)
            {
                weight[f] = WeightOf(distance[f], usual);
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

        var at = StatisticsHelper.BiweightMean(column.AsSpan(0, StatisticsHelper.CompactFinite(height, column)), new float[frames.Length]);
        for (var i = 0; i < blocks; i++)
        {
            shape[i] += at;
        }
        return shape;
    }

    // Each frame's height over the shape, and how far its own shape lies off that; NaN for one that read no block.
    private static void Place(float[][] frames, float[] shape, float[] height, float[] distance)
        => Parallel.For(0, frames.Length, () => new float[shape.Length], (f, _, buffer) =>
        {
            var n = 0;
            for (var i = 0; i < shape.Length; i++)
            {
                if (frames[f][i] - shape[i] is var off && !float.IsNaN(off))
                {
                    buffer[n++] = off;
                }
            }
            var middle = StatisticsHelper.MedianFast(buffer.AsSpan(0, n));
            var sum = 0.0;
            foreach (var off in buffer.AsSpan(0, n))
            {
                sum += (double)(off - middle) * (off - middle);
            }
            (height[f], distance[f]) = (middle, n > 0 ? (float)Math.Sqrt(sum / n) : float.NaN);
            return buffer;
        }, static _ => { });

    private static double WeightOf(double distance, double usual)
    {
        // Never quite none, or a block that only such frames reached would have no level.
        const double Least = 1e-6;
        if (double.IsNaN(distance))
        {
            return 0.0;
        }
        if (distance <= usual)
        {
            return 1.0;
        }
        var far = usual > 0.0 ? ((distance / usual) - 1.0) / (NoPart - 1.0) : 1.0;
        return far < 1.0 ? Math.Max(Least, (1.0 - (far * far)) * (1.0 - (far * far))) : Least;
    }
}
