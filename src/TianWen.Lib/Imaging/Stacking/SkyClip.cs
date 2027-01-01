using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// One frame's sky as it was read on a <see cref="BlockGrid"/>, <c>[channel][block]</c>: its <paramref name="Level"/> in every block, held from the
/// neighbours of one that says nothing, and the <paramref name="Noise"/> of one pixel there, NaN in a block that was not read.
/// </summary>
internal sealed record SkyReading(float[][] Level, float[][] Noise)
{
    /// <summary>Whether the frame has pixels in a block, <c>[channel][block]</c>; null where it has them in all. One that it has none in holds a level from the blocks beside it, which says nothing of the sky there.</summary>
    public bool[][]? Reaches { get; init; }

    /// <summary><paramref name="level"/>, this one's or another that was made of it, with NaN in the blocks that the frame has no pixels in.</summary>
    public float[][] WhereItReaches(float[][] level)
        => Reaches is { } reaches ? [.. level.Select((channel, c) => (float[])[.. channel.Select((v, i) => reaches[c][i] ? v : float.NaN)])] : level;
}

/// <summary>
/// The frames a stack leaves out in one place of the picture, because their sky stands as far off the others' there as the clip lets nothing stand: a
/// roof, a tree or the slit of a dome in front of it, a thick cloud, a trail as wide as a block. The clip's own line, drawn once for all of a block
/// (<see cref="BlockGrid"/>) and not at every pixel by itself.
/// </summary>
/// <remarks>
/// <para><b>Why the levelling needs it</b> (#2815). What stands in front of the sky takes the stars with it. As such a frame comes, the clip drops it at
/// every pixel for being too dark; levelled (<see cref="FrameDrift"/>, <see cref="LocalSky"/>) it is a sky like the others' that has no stars, and
/// theirs lose its share of their light. With one side dark in 3 of 30 drawn frames weak stars there kept 89 percent of theirs, in 6 of 30 78 percent,
/// where the clip alone had left them all of it.</para>
/// <para><b>Why by the block.</b> Two words for two neighbouring pixels are what made the stripe: near the line the noise decides. One word for the block
/// makes none, and a frame that is level leaves no step where it ends.</para>
/// <para><b>The line is the one the clip draws</b> through a column of pixels in that block: the median and the median deviation of the frames' skies
/// WITH a pixel's noise about each. Of the skies alone they would not do. A night in two parts whose skies stand five times the noise apart has no
/// deviation at all in the larger part, and would lose the smaller one, which the clip keeps.</para>
/// </remarks>
internal sealed class SkyClip
{
    /// <summary>Fewer frames than this are not clipped, in a stack (<see cref="StackingPipeline.BuildRejector"/>) or in a block of it.</summary>
    internal const int LeastFrames = 5;

    /// <summary>How often the line is drawn again through the frames that are left, as the clip does.</summary>
    private const int Rounds = 5;

    /// <summary>What a pixel's noise comes to in each eighth of all pixels, in sigmas. Their median deviation is a normal distribution's to 2 percent.</summary>
    private static readonly float[] Eighths = [-1.534f, -0.887f, -0.489f, -0.157f, 0.157f, 0.489f, 0.887f, 1.534f];

    private readonly BitMatrix[] _leftOut; // [channel], a row for each block with a bit for each frame
    private readonly bool[] _frames;       // [frame], whether any block leaves it out
    private readonly BlockGrid _grid;

    private SkyClip(BitMatrix[] leftOut, bool[] frames, BlockGrid grid)
    {
        _leftOut = leftOut;
        _frames = frames;
        _grid = grid;
    }

    /// <summary>
    /// Where <paramref name="frames"/> are left out that stand more than <paramref name="low"/> sigmas under a block's middle or
    /// <paramref name="high"/> over it; null where none is anywhere, which is the usual night. A frame has no part in a block it did not read.
    /// </summary>
    public static SkyClip? Of(IReadOnlyList<SkyReading> frames, BlockGrid grid, float low, float high)
    {
        if (frames.Count < LeastFrames)
        {
            return null;
        }
        var leftOut = new BitMatrix[frames[0].Level.Length];
        var touched = new int[frames.Count];
        for (var c = 0; c < leftOut.Length; c++)
        {
            var channel = c;
            var blocks = leftOut[c] = new BitMatrix(grid.Blocks, frames.Count);
            Parallel.For(0, grid.Blocks, () => new Column(frames.Count), (block, _, column) =>
            {
                column.Gather(frames, channel, block);
                foreach (var frame in column.StandsOff(low, high))
                {
                    blocks[block, frame] = true;
                    Volatile.Write(ref touched[frame], 1);
                }
                return column;
            }, static _ => { });
        }
        var any = Array.ConvertAll(touched, static t => t != 0);
        return Array.IndexOf(any, true) < 0 ? null : new SkyClip(leftOut, any, grid);
    }

    /// <summary>Whether <paramref name="frame"/> is left out anywhere.</summary>
    public bool Touches(int frame) => _frames[frame];

    /// <summary>Whether <paramref name="frame"/> is left out at pixel (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public bool LeavesOut(int frame, int channel, int x, int y) => _leftOut[channel][_grid.BlockOf(x, y), frame];

    /// <summary>Whether any frame is left out at pixel (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public bool LeavesOut(int channel, int x, int y) => _leftOut[channel].RowWords(_grid.BlockOf(x, y)).ContainsAnyExcept(0UL);

    /// <summary>
    /// Whether any frame is left out at pixel (<paramref name="x"/>, <paramref name="y"/>) or at one of the eight round it. A photosite is left out by the pixel that its middle lies in, and the drop it
    /// would have made reaches those beside that one too, across the block's edge.
    /// </summary>
    public bool LeavesOutBeside(int channel, int x, int y)
    {
        // A block is far wider than three pixels, so whichever it is that one of the nine lies in, one of the corners does.
        var (left, right) = (Math.Max(0, x - 1), Math.Min(_grid.PictureWidth - 1, x + 1));
        var (up, down) = (Math.Max(0, y - 1), Math.Min(_grid.PictureHeight - 1, y + 1));
        return LeavesOut(channel, left, up) || LeavesOut(channel, right, up) || LeavesOut(channel, left, down) || LeavesOut(channel, right, down);
    }

    /// <summary>
    /// Makes the samples NaN of the frames that are left out at (<paramref name="x"/>, <paramref name="y"/>), in the column of a pixel there. Where they
    /// are all it has, at the picture's edge, it keeps them. Returns how many it took, which are rejections: an <see cref="IPixelRejector"/> counts a
    /// NaN as a sample that was never there.
    /// </summary>
    public int LeaveOut(Span<float> column, int channel, int x, int y)
    {
        var frames = _leftOut[channel].RowWords(_grid.BlockOf(x, y));
        if (!frames.ContainsAnyExcept(0UL))
        {
            return 0;
        }
        var others = false;
        for (var f = 0; f < column.Length && !others; f++)
        {
            others = !float.IsNaN(column[f]) && !IsIn(frames, f);
        }
        var taken = 0;
        for (var f = 0; others && f < column.Length; f++)
        {
            if (IsIn(frames, f) && !float.IsNaN(column[f]))
            {
                column[f] = float.NaN;
                taken++;
            }
        }
        return taken;

        static bool IsIn(ReadOnlySpan<ulong> frames, int f) => (frames[f >> 6] & (1UL << (f & 63))) != 0;
    }

    /// <summary>One worker's buffers: the skies the frames read in one block, whose they are, and a pixel's noise.</summary>
    private sealed class Column(int frames)
    {
        private readonly float[] _sky = new float[frames];
        private readonly int[] _frame = new int[frames];
        private readonly float[] _noise = new float[frames];
        private readonly float[] _pixels = new float[frames * Eighths.Length];
        private readonly List<int> _off = [];
        private int _count;

        public void Gather(IReadOnlyList<SkyReading> readings, int channel, int block)
        {
            _count = 0;
            for (var f = 0; f < readings.Count; f++)
            {
                var noise = readings[f].Noise[channel][block];
                if (!float.IsNaN(noise))
                {
                    (_sky[_count], _frame[_count], _noise[_count]) = (readings[f].Level[channel][block], f, noise);
                    _count++;
                }
            }
        }

        /// <summary>The frames that stand off the others.</summary>
        public List<int> StandsOff(float low, float high)
        {
            _off.Clear();
            if (_count < LeastFrames)
            {
                return _off;
            }
            var noise = StatisticsHelper.MedianFast(_noise.AsSpan(0, _count));
            for (var round = 0; round < Rounds; round++)
            {
                var sky = _sky.AsSpan(0, _count);
                var (least, most) = (sky[0], sky[0]);
                foreach (var v in sky)
                {
                    (least, most) = (MathF.Min(least, v), MathF.Max(most, v));
                }
                // No pixels' spread is under one frame's, so these are all inside the line, wherever its middle is.
                if (most - least <= MathF.Min(low, high) * noise)
                {
                    break;
                }

                var n = 0;
                foreach (var v in sky)
                {
                    foreach (var eighth in Eighths)
                    {
                        _pixels[n++] = v + (noise * eighth);
                    }
                }
                // 0 where most frames agree to the last bit, which only drawn ones do, and one that does not is off by any measure.
                var (middle, deviation) = StatisticsHelper.MedianAndMad(_pixels.AsSpan(0, n));
                var sigma = 1.4826f * deviation;
                var kept = 0;
                for (var i = 0; i < _count; i++)
                {
                    if (_sky[i] < middle - (low * sigma) || _sky[i] > middle + (high * sigma))
                    {
                        _off.Add(_frame[i]);
                    }
                    else
                    {
                        (_sky[kept], _frame[kept]) = (_sky[i], _frame[i]);
                        kept++;
                    }
                }
                if (kept == _count)
                {
                    break;
                }
                _count = kept;
            }
            return _off;
        }
    }
}
