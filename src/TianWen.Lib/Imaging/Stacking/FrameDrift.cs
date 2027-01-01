using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The smooth part of each frame's departure from the others: a sky that drifts through the night, a gradient that turns, a cloud, a
/// transparency that scales the nebula. It comes off every sample before a column of them is clipped, and what the frames' drifts come to goes
/// back into the master (<see cref="IntegrationColumnKernel"/>).
/// </summary>
/// <remarks>
/// <para><b>Why before the clip</b> (#2815). A clip judges a sample by how far it stands off its column, so a frame whose sky stands off is
/// dropped where its noise or the column's carries it over the line and kept a pixel away, and the two pixels are then means of different skies.
/// On a demosaiced stack that is a stripe from one pixel row to the next: a filled-in red is the mean of measured ones and quieter than they are,
/// so its column drops the frame and the measured one beside it keeps it. Without a clip the same frames have no stripe, and a stack nothing is
/// clipped from (<see cref="IntegrationColumnKernel.Settings.Rejector"/> null) is combined as it comes.</para>
/// <para><b>And the standard error is read about it</b> (<see cref="StandardErrorPlane"/>). A pixel's scatter over the frames holds all of the
/// drift, and none of it is the noise that error is for: interleaved halves average the same drift, so it cancels from the pairs it predicts
/// (E16c S4's pilot, 2026-10-05: an unnormalised integration over-read the pairs 12 to 25 percent, the sky alone drifting 0.7 to 2.1 times one
/// sub's noise).</para>
/// <para><b>What it measures</b> (<see cref="Reader"/>) is how far a frame stands off the first one, pixel by pixel, and of those the middle in
/// each block of about <see cref="BlockPx"/> pixels: the scene both show drops out before anything is measured. From that goes, per block, the
/// median over the frames, so that a drift is a frame's distance to the usual one, read between the blocks' middles (<see cref="BlockGrid"/>).
/// What it takes off a frame comes back with the level, its own noise with it.</para>
/// <para><b>A block whose pixels disagree is not read</b> and takes the drift beside it. A burnt-out star's disc stands still while the glow round
/// it follows the seeing by thousands of counts, and neither is the sky. The middle of a block's own values, which this once went by, rides up and
/// down that steep glow with the seeing, and so taken for the sky it cost the brightest stars of a stack of the Pleiades up to half of the light at
/// one side of their discs (T68, 2022-01-04, 20 frames). Drawn stars whose seeing changes by 20 percent lost up to 61 percent there to those
/// middles, 16 to the middle of the differences, and nothing with the blocks that disagree left out.</para>
/// <para><b>It takes it before the frames are compared</b>, so that every block goes by the same frames. Beside a giant some frames read a block and
/// others do not, and the usual sky of those that do is not the night's: under a drawn sky that falls through the night such a block stood 5 to 15 of
/// the stack's grain off the ones beside it, and 2 to 5 since. Under a steady one 4 to 8 are left, by the few frames whose reading beside the star
/// follows its glow: some 0.6 percent of its light there at the most, of which the clip alone moves 6 to 11.</para>
/// <para><b>A frame has no part in a block where it stands off as far as the clip lets nothing stand</b> (<see cref="SkyClip"/>), by a roof or a
/// thick cloud in front of it. Levelled it would be a sky like the others' without their stars.</para>
/// <para><b>A Bayer drizzle has none of this</b>: there the drift makes the stripe through which frames reach a cell, clip or no clip, so each
/// frame is levelled before it is deposited (<see cref="LocalSky"/>) and its scatter holds no drift.</para>
/// </remarks>
internal sealed class FrameDrift
{
    /// <summary>About the block's side, the shipped noise estimator's too (<c>StretchedNoise.EstimateBlockPx</c>).</summary>
    internal const int BlockPx = 32;

    private readonly float[][][] _drift; // [frame][channel][block]
    private readonly float[][] _level;   // [channel][block], what the frames' drifts come to (BlockSurface.LevelOf)
    private readonly BlockGrid _grid;
    private readonly SkyClip? _clip;     // null where no frame stands off anywhere, or nothing is clipped
    private readonly float[] _along;     // [x], how far a pixel's middle is from its first block column's middle to the second's
    private readonly int[] _until;       // [block column], the first x whose first column comes after it

    private FrameDrift(float[][][] drift, float[][] level, BlockGrid grid, SkyClip? clip)
    {
        _drift = drift;
        _level = level;
        _grid = grid;
        _clip = clip;
        _along = new float[grid.PictureWidth];
        _until = new int[grid.Columns];
        for (var x = 0; x < _along.Length; x++)
        {
            (var first, _, _along[x]) = grid.AcrossAt(x + 0.5f);
            _until[first] = x + 1;
        }
    }

    /// <summary>How long a span <see cref="Row"/> fills: every frame's drift at the block columns, then the level's.</summary>
    internal int RowLength => (_drift.Length + 1) * _grid.Columns;

    /// <summary>
    /// Reads the frames of one stack as they come, <c>[channel][block]</c> of <see cref="BlockGrid.For"/>'s grid each: how far the frame stands
    /// off the first one there. A block that says nothing takes its neighbours' (<see cref="BlockGrid.Hold"/>), so every frame has them all.
    /// </summary>
    /// <remarks>
    /// Every second pixel of every second row is compared, which leaves a reading's noise at about a twelfth of a frame's and the copy of the first
    /// frame at a quarter of its size. Where the first frame has no pixel, the next one's that has takes its place, less how far that one stood off,
    /// so frames that share no ground with the first are still read against each other.
    /// </remarks>
    internal sealed class Reader : IDisposable
    {
        /// <summary>A block is read where the middle fifth of its pixels spans at most this many times what it spans in the frame's usual block.</summary>
        /// <remarks>Noise alone moves that span by an eighth. A drawn giant's edge lost 2 to 3 percent of its light at 10 and nothing at 5. A nebula's
        /// core is noisier than the sky by its own light and reaches 5 at 25 times the sky's; one drawn at 30 times lost a thousandth where it was
        /// not read.</remarks>
        private const float MostDisagreement = 5f;

        /// <summary>One frame's noise by the span of that middle fifth, 0.51 sigma of the difference of two frames.</summary>
        private const float NoisePerSpan = 1.4f;

        private (int Channels, int Width, int Height) _shape;
        private BlockGrid _grid;
        private int _across;
        private int _down;
        private ScratchMemory<float>[] _first = []; // [channel], the compared pixels of the first frame, NaN where no frame had one yet
        private bool[] _whole = [];                 // [channel], whether every one of them has a value

        /// <summary>The next frame, in the units its columns are combined in: with <paramref name="min"/> and <paramref name="scale"/> (one each
        /// per channel) where the strategy normalises, as it comes where they are empty.</summary>
        public SkyReading Read(Image frame, ReadOnlySpan<float> min = default, ReadOnlySpan<float> scale = default)
        {
            var starts = _first.Length == 0;
            if (starts)
            {
                _shape = frame.Shape;
                _grid = BlockGrid.For(_shape.Width, _shape.Height, BlockPx);
                (_across, _down) = ((_shape.Width + 1) / 2, (_shape.Height + 1) / 2);
                _whole = new bool[_shape.Channels];
                _first = new ScratchMemory<float>[_shape.Channels];
                for (var c = 0; c < _first.Length; c++)
                {
                    _first[c] = ScratchMemory.Rent<float>(_across * _down);
                    _first[c].AsSpan().Fill(float.NaN);
                }
            }
            else if (frame.Shape != _shape)
            {
                throw new ArgumentException($"a frame of {frame.Shape} in a stack of {_shape}", nameof(frame));
            }

            var blocks = new float[_shape.Channels][];
            var noise = new float[_shape.Channels][];
            var reaches = new bool[_shape.Channels][];
            for (var c = 0; c < blocks.Length; c++)
            {
                var (floor, factor) = min.IsEmpty ? (0f, 1f) : (min[c], scale[c]);
                var plane = frame.GetChannelArray(c);
                if (starts)
                {
                    _whole[c] = Complete(_first[c].AsMemory(), plane, floor, factor, stands: null);
                }
                (blocks[c], noise[c], reaches[c]) = Against(_first[c].AsMemory(), plane, floor, factor);
                if (!starts && !_whole[c])
                {
                    _whole[c] = Complete(_first[c].AsMemory(), plane, floor, factor, blocks[c]);
                }
            }
            return new SkyReading(blocks, noise) { Reaches = reaches };
        }

        public void Dispose()
        {
            foreach (IDisposable first in _first)
            {
                first.Dispose();
            }
            _first = [];
        }

        /// <summary>How far the frame stands off in each block, a pixel's noise there, and whether it has pixels in it.</summary>
        private (float[] Stands, float[] Noise, bool[] Reaches) Against(Memory<float> first, float[,] plane, float floor, float factor)
        {
            var middle = new float[_grid.Blocks];
            var span = new float[_grid.Blocks];
            var reaches = new bool[_grid.Blocks];
            var most = ((int)(_grid.ColumnWidth / 2f) + 2) * ((int)(_grid.RowHeight / 2f) + 2);
            Parallel.For(0, _grid.Rows, () => new float[most], (row, _, buffer) =>
            {
                var reference = first.Span;
                var (y0, y1) = (Edge(row, _grid.Rows, _shape.Height), Edge(row + 1, _grid.Rows, _shape.Height));
                for (var column = 0; column < _grid.Columns; column++)
                {
                    var (x0, x1) = (Edge(column, _grid.Columns, _shape.Width), Edge(column + 1, _grid.Columns, _shape.Width));
                    var (n, all, own) = (0, 0, 0);
                    for (var y = y0 + (y0 & 1); y < y1; y += 2)
                    {
                        for (var x = x0 + (x0 & 1); x < x1; x += 2)
                        {
                            all++;
                            own += float.IsNaN(plane[y, x]) ? 0 : 1;
                            var off = ((plane[y, x] - floor) * factor) - reference[(y / 2 * _across) + (x / 2)];
                            if (!float.IsNaN(off))
                            {
                                buffer[n++] = off;
                            }
                        }
                    }
                    var values = buffer.AsSpan(0, n);
                    var enough = n > 0 && 4 * n >= all;
                    var i = (row * _grid.Columns) + column;
                    // Its own pixels, not the compared ones: where the first frame ends, the next one's take its place and that one has no other to be read against.
                    reaches[i] = own > 0 && 4 * own >= all;
                    middle[i] = enough ? StatisticsHelper.MedianFast(values) : float.NaN;
                    span[i] = enough ? StatisticsHelper.PercentileFast(values, 0.6) - StatisticsHelper.PercentileFast(values, 0.4) : float.NaN;
                }
                return buffer;
            }, static _ => { });

            var read = new float[_grid.Blocks];
            var usual = StatisticsHelper.MedianFast(read.AsSpan(0, StatisticsHelper.CompactFinite(span, read)));
            var noise = span;
            for (var i = 0; i < middle.Length; i++)
            {
                // Frames without noise all but agree, and a block then stands out by nothing at all.
                if (usual > 0f && span[i] > MostDisagreement * usual)
                {
                    middle[i] = float.NaN;
                }
                noise[i] = float.IsNaN(middle[i]) ? float.NaN : NoisePerSpan * span[i];
            }
            if (!_grid.Hold(middle))
            {
                // It shares no ground with the frames before it, or is empty, and stands off nothing.
                Array.Clear(middle);
            }
            return (middle, noise, reaches);
        }

        /// <summary>Gives every compared pixel that is still without a value this frame's, less how far it <paramref name="stands"/> off (null for
        /// the first frame itself). Returns whether none is without one now.</summary>
        private bool Complete(Memory<float> first, float[,] plane, float floor, float factor, float[]? stands)
        {
            var off = stands is null ? null : new BlockSurface([stands], _grid);
            var missing = 0;
            Parallel.For(0, _down, j =>
            {
                var reference = first.Span.Slice(j * _across, _across);
                var without = 0;
                for (var i = 0; i < reference.Length; i++)
                {
                    if (float.IsNaN(reference[i]))
                    {
                        reference[i] = ((plane[2 * j, 2 * i] - floor) * factor) - (off?.At(0, 2 * i, 2 * j) ?? 0f);
                        without += float.IsNaN(reference[i]) ? 1 : 0;
                    }
                }
                Interlocked.Add(ref missing, without);
            });
            return missing == 0;
        }

        private static int Edge(int block, int count, int length) => (int)((long)block * length / count);
    }

    /// <summary>
    /// Every frame's drift from what a <see cref="Reader"/> read of it, in the units the integrator combines in, and where
    /// <paramref name="rejector"/> lets a frame's sky stand too far off for it to have a part (<see cref="SkyClip"/>). Null when a frame has no blocks,
    /// so a strategy that measured none clips and reads the scatter as before.
    /// </summary>
    internal static FrameDrift? From(IReadOnlyList<SkyReading?> skies, int width, int height, IPixelRejector? rejector)
    {
        if (skies.Count == 0)
        {
            return null;
        }
        var grid = BlockGrid.For(width, height, BlockPx);
        var frames = skies.Count;
        var read = new SkyReading[frames];
        var drift = new float[frames][][];
        for (var f = 0; f < frames; f++)
        {
            if (skies[f] is not { } sky)
            {
                return null;
            }
            if (Array.Find(sky.Level, channel => channel.Length != grid.Blocks) is { } other)
            {
                throw new ArgumentException($"frame {f} has {other.Length} blocks in a channel, the grid {grid.Blocks}", nameof(skies));
            }
            read[f] = sky;
            drift[f] = [.. sky.Level.Select(static channel => (float[])[.. channel])];
        }

        var column = new float[frames];
        for (var c = 0; c < drift[0].Length; c++)
        {
            for (var i = 0; i < grid.Blocks; i++)
            {
                for (var f = 0; f < frames; f++)
                {
                    column[f] = drift[f][c][i];
                }
                var usual = StatisticsHelper.MedianFast(column);
                for (var f = 0; f < frames; f++)
                {
                    drift[f][c][i] -= usual;
                }
            }
        }
        return new FrameDrift(drift, BlockSurface.LevelOf([.. drift.Select((own, f) => read[f].WhereItReaches(own))], grid), grid, rejector is null ? null : ClipOf(read, width, height, PixelRejection.SigmasOf(rejector)));
    }

    /// <summary>Where such frames stand too far off the others to have a part, at the clip's own <paramref name="sigmas"/>; null where none does.</summary>
    internal static SkyClip? ClipOf(IReadOnlyList<SkyReading> skies, int width, int height, (float Low, float High) sigmas)
        => SkyClip.Of(skies, BlockGrid.For(width, height, BlockPx), sigmas.Low, sigmas.High);

    /// <summary>
    /// One frame's blocks as a surface of its own, for a strategy that sees its frames one at a time and so knows no usual one: how far it stands off
    /// the first, of which <see cref="LevelOf"/> gives back what the frames come to.
    /// </summary>
    internal static BlockSurface SkyOf(SkyReading sky, int width, int height) => new(sky.Level, BlockGrid.For(width, height, BlockPx));

    /// <summary>What such frames' blocks come to, for the master made of them.</summary>
    internal static BlockSurface LevelOf(IReadOnlyList<SkyReading> skies, int width, int height)
    {
        var grid = BlockGrid.For(width, height, BlockPx);
        return new BlockSurface(BlockSurface.LevelOf([.. skies.Select(static sky => sky.WhereItReaches(sky.Level))], grid), grid);
    }

    /// <summary>
    /// Every frame's drift along row <paramref name="y"/> at the block columns, and after them the level's, read between the blocks' middles in y:
    /// <paramref name="row"/> is <c>[frame * columns + column]</c>, <see cref="RowLength"/> long. <see cref="TakeOff"/> then reads between them in x.
    /// </summary>
    internal void Row(int channel, int y, Span<float> row)
    {
        var (first, second, down) = _grid.DownAt(y + 0.5f);
        var columns = _grid.Columns;
        for (var f = 0; f <= _drift.Length; f++)
        {
            var values = f < _drift.Length ? _drift[f][channel] : _level[channel];
            var above = values.AsSpan(first * columns, columns);
            var below = values.AsSpan(second * columns, columns);
            var target = row.Slice(f * columns, columns);
            for (var i = 0; i < columns; i++)
            {
                target[i] = above[i] + (down * (below[i] - above[i]));
            }
        }
    }

    /// <summary>Takes each frame's drift at (<paramref name="x"/>, the row's y) off its sample of the column, in place, NaN kept. Returns the level
    /// there, which goes back on what the column comes to.</summary>
    internal float TakeOff(Span<float> column, ReadOnlySpan<float> row, int x)
    {
        var (first, second, across) = _grid.AcrossAt(x + 0.5f);
        var columns = _grid.Columns;
        for (var f = 0; f < column.Length; f++)
        {
            column[f] -= At(row.Slice(f * columns, columns), first, second, across);
        }
        return At(row.Slice(_drift.Length * columns, columns), first, second, across);

        static float At(ReadOnlySpan<float> values, int first, int second, float across)
            => values[first] + (across * (values[second] - values[first]));
    }

    /// <summary>The same for the <paramref name="samples"/> of one <paramref name="frame"/>, from column <paramref name="x"/> of the row on.</summary>
    internal void TakeOff(Span<float> samples, ReadOnlySpan<float> row, int frame, int x)
    {
        var values = row.Slice(frame * _grid.Columns, _grid.Columns);
        for (int i = 0, end; i < samples.Length; i = end)
        {
            var (first, second, _) = _grid.AcrossAt(x + i + 0.5f);
            end = Math.Min(samples.Length, _until[first] - x);
            var part = samples[i..end];
            var along = _along.AsSpan(x + i, part.Length);
            var (start, step) = (values[first], values[second] - values[first]);
            var at = 0;
            for (; at <= part.Length - Vector<float>.Count; at += Vector<float>.Count)
            {
                (new Vector<float>(part[at..]) - (new Vector<float>(start) + (new Vector<float>(along[at..]) * step))).CopyTo(part[at..]);
            }
            for (; at < part.Length; at++)
            {
                part[at] -= start + (along[at] * step);
            }
        }
    }

    /// <summary>The level that <see cref="TakeOff(Span{float}, ReadOnlySpan{float}, int)"/> returns, for the columns from <paramref name="x"/> on.</summary>
    internal void Levels(ReadOnlySpan<float> row, int x, Span<float> levels)
    {
        var values = row.Slice(_drift.Length * _grid.Columns, _grid.Columns);
        for (var i = 0; i < levels.Length; i++)
        {
            var (first, second, along) = _grid.AcrossAt(x + i + 0.5f);
            levels[i] = values[first] + (along * (values[second] - values[first]));
        }
    }

    /// <summary>Whether any frame is left out anywhere.</summary>
    internal bool LeavesSomeOut => _clip is not null;

    /// <summary>Whether any frame is left out at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    internal bool LeavesOut(int channel, int x, int y) => _clip?.LeavesOut(channel, x, y) ?? false;

    /// <inheritdoc cref="SkyClip.LeaveOut"/>
    internal int LeaveOut(Span<float> column, int channel, int x, int y) => _clip?.LeaveOut(column, channel, x, y) ?? 0;
}
