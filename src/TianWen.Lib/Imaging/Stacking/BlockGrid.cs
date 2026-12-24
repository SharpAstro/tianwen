using System;
using System.Collections.Generic;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// A picture divided evenly into blocks, and how a value read in each is carried to the pixels between their middles. What a frame's sky is
/// read on, place by place (<see cref="LocalSky"/>, <see cref="FrameDrift"/>).
/// </summary>
/// <remarks>
/// <para><b>Evenly</b>, so that no thin strip is left over at the right and the bottom: that strip is where only some of the frames reach, and a
/// block a few pixels wide there would be read by other frames than the block beside it.</para>
/// <para><b>From the outermost middle to the picture's edge the line between the last two goes on.</b> Held there instead, a sky that slopes
/// would be followed to half a block from the edge and no further.</para>
/// </remarks>
internal readonly record struct BlockGrid(int PictureWidth, int PictureHeight, int Columns, int Rows)
{
    /// <summary>The blocks nearest to <paramref name="side"/> pixels on a side that divide the picture evenly.</summary>
    public static BlockGrid For(int pictureWidth, int pictureHeight, int side)
        => new(pictureWidth, pictureHeight, Math.Max(1, (pictureWidth + (side / 2)) / side), Math.Max(1, (pictureHeight + (side / 2)) / side));

    public int Blocks => Columns * Rows;

    /// <summary>A block's width in pixels, and a fraction of one where the picture's is no multiple of it.</summary>
    public float ColumnWidth => PictureWidth / (float)Columns;

    /// <inheritdoc cref="ColumnWidth"/>
    public float RowHeight => PictureHeight / (float)Rows;

    /// <summary>The block that the pixel at (<paramref name="x"/>, <paramref name="y"/>) lies in.</summary>
    public int BlockOf(int x, int y) => ((int)((long)y * Rows / PictureHeight) * Columns) + (int)((long)x * Columns / PictureWidth);

    /// <summary>The two columns to read for <paramref name="x"/> and how far it is from the first one's middle to the second's (under 0 or over 1
    /// between an outermost middle and the edge). In pixel EDGE coordinates: a pixel's middle is its index plus a half.</summary>
    public (int First, int Second, float Along) AcrossAt(float x) => Between(x * Columns / PictureWidth, Columns);

    /// <summary><see cref="AcrossAt"/>, for the rows.</summary>
    public (int First, int Second, float Along) DownAt(float y) => Between(y * Rows / PictureHeight, Rows);

    private static (int First, int Second, float Along) Between(float blocks, int count)
    {
        if (count == 1)
        {
            return (0, 0, 0f);
        }
        // Past the edge the edge's value holds: a photosite there lands on no pixel, and a line drawn that far says nothing.
        var at = Math.Clamp(blocks, 0f, count) - 0.5f;
        var first = Math.Clamp((int)MathF.Floor(at), 0, count - 2);
        return (first, first + 1, at - first);
    }

    /// <summary>Gives every block that was not read (NaN) the mean of its read neighbours, ring by ring outwards; false where none was.</summary>
    public bool Hold(float[] values)
    {
        var missing = new List<int>();
        for (var i = 0; i < values.Length; i++)
        {
            if (float.IsNaN(values[i]))
            {
                missing.Add(i);
            }
        }
        if (missing.Count == values.Length)
        {
            return false;
        }

        var ring = new List<(int At, float Value)>();
        while (missing.Count > 0)
        {
            ring.Clear();
            foreach (var i in missing)
            {
                var (column, row) = (i % Columns, i / Columns);
                var sum = 0f;
                var n = 0;
                Take(column > 0, i - 1);
                Take(column < Columns - 1, i + 1);
                Take(row > 0, i - Columns);
                Take(row < Rows - 1, i + Columns);
                if (n > 0)
                {
                    ring.Add((i, sum / n));
                }

                void Take(bool inside, int at)
                {
                    if (inside && !float.IsNaN(values[at]))
                    {
                        sum += values[at];
                        n++;
                    }
                }
            }
            foreach (var (at, value) in ring)
            {
                values[at] = value;
            }
            missing.RemoveAll(i => !float.IsNaN(values[i]));
        }
        return true;
    }
}
