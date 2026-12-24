using System;
using System.Collections.Generic;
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
    /// What the frames' skies come to, for a master made of frames that were each levelled by their own: block by block the
    /// <see cref="StatisticsHelper.BiweightMean"/> of the frames that read it (<paramref name="readings"/> is <c>[frame][channel][block]</c>, NaN
    /// where a frame did not). A channel no frame read a block of comes back as NaN throughout, and every other one whole.
    /// </summary>
    /// <remarks>
    /// Not their plain mean, which leaves a cloud that passed in a few frames in the master as a patch, where the stack's clip took it out before
    /// the frames were levelled. And no clip of these readings either: a frame dropped in one block and kept in the next is a step between the two.
    /// On the 125 frames of eta Carinae 2025-01-14, the last third of them through cloud, the plain mean stood 1.1 to 2.7 of the stack's grain off
    /// what the 58 clear frames say (rms over the photo), a clip at 3 and 5 sigma 0.9 to 2.5, and this 0.5 to 1.2, with the smallest steps of the three.
    /// </remarks>
    public static float[][] LevelOf(IReadOnlyList<float[][]> readings, BlockGrid grid)
    {
        var level = new float[readings[0].Length][];
        var column = new float[readings.Count];
        var scratch = new float[readings.Count];
        for (var c = 0; c < level.Length; c++)
        {
            level[c] = new float[grid.Blocks];
            for (var i = 0; i < grid.Blocks; i++)
            {
                var n = 0;
                foreach (var frame in readings)
                {
                    var v = frame[c][i];
                    if (!float.IsNaN(v))
                    {
                        column[n++] = v;
                    }
                }
                level[c][i] = StatisticsHelper.BiweightMean(column.AsSpan(0, n), [], scratch);
            }
            grid.Hold(level[c]);
        }
        return level;
    }
}
