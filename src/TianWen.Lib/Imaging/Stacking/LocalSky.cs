using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// One raw frame's own sky on the canvas, place by place and for each photosite of the 2 by 2 pattern by itself: what a Bayer drizzle takes off
/// each photosite before it deposits it, and gives its master back as what the master's frames' skies come to (#2815).
/// </summary>
/// <remarks>
/// <para><b>Why a drizzle needs it.</b> A cell's red comes only from the frames whose red photosites land on it, so where the dither is
/// uneven one row of cells is fed by other frames than the next. Moving each frame's WHOLE sky onto one level
/// (<see cref="Normalizer.OffsetCfaToReference"/>, <see cref="Normalizer.ApplyCfa"/>) leaves what the sky did in one PLACE of the frame: a
/// gradient that turns through the night, haze, a cloud. The two rows are then means of different skies, and the master carries a stripe
/// from row to row, opposite in red and in blue, whose photosites sit on opposite rows.</para>
/// <para><b>The two greens each by themselves</b>, because a sensor can hold them at two levels (22 counts apart on the raw frames of the
/// night the stripe was found on, a frame's noise being 500), and they reach different cells as well. Green gets the mean of the two back.</para>
/// <para><b>What is read</b> is the robust mean of those photosites in each block OF THE CANVAS, of about <see cref="BlockPx"/> pixels a side.
/// Every frame's block is then the same piece of sky, and what the frames share (the nebula, the stars) is in every reading alike and goes back
/// with the level.</para>
/// <para><b>Alike to a small part of the noise only if every frame reads the same piece in the same way</b>, whatever its dither, because the rows
/// it feeds follow the dither too and what a reading owes to it is a stripe of its own. So a photosite at the block's edge counts by how much of
/// its own 2 by 2 cell lies inside, and the mean is taken about a plane fitted with it: on a nebula's flank the values of a block spread by its
/// slope, and a mean that reached as far as they do would take in the stars, each as the dither samples it. On drawn frames of a steep nebula full
/// of stars a mean about one level follows the dither three times as far.</para>
/// <para>Where a block is covered in part only, at the frame's edge, its reading belongs to the middle of that part and is carried to the block's
/// along the frame's own slope.</para>
/// <para><b>A block over a giant star's glow is not read</b> (<see cref="SteepBlocks"/>). That glow follows the seeing by hundreds of times a
/// frame's noise, and no surface with its nodes 32 px apart follows it there. On drawn giants whose seeing changes by 12 percent a photo levelled by
/// those blocks too stood 11 to 14 of its grain off the truth 42 to 50 px from the star, a plain drizzle 5, and one without them 4.</para>
/// <para><b>A frame deposits nothing in a block where something stands before its sky</b> (<see cref="ClipOf"/>, <see cref="LeftOut"/>). Which blocks
/// those are is known once every frame was read, so it holds for the clipped second pass, the one the master is made of.</para>
/// </remarks>
internal sealed class LocalSky
{
    /// <summary>About the block's side in canvas pixels (<see cref="BlockGrid.For"/>).</summary>
    internal const int BlockPx = 32;

    /// <summary>A photosite's place in the pattern is 2 times its row's parity and its column's.</summary>
    private const int Places = CfaLevel.Places;

    private readonly float[][] _read;   // [place][block], NaN where the frame has too little of the block
    private readonly float[][] _spread; // the same, how far the block's photosites spread about it
    private readonly BlockSurface _sky; // the same, with every block that was not read held from its neighbours
    private readonly BlockGrid _grid;
    private readonly int[] _colours; // [place]
    private readonly Matrix3x2 _toCanvas;
    private readonly ChannelDeltas _deltas;

    private LocalSky(float[][] read, float[][] spread, BlockSurface sky, BlockGrid grid, int[] colours, Matrix3x2 toCanvas, ChannelDeltas deltas)
    {
        _read = read;
        _spread = spread;
        _sky = sky;
        _grid = grid;
        _colours = colours;
        _toCanvas = toCanvas;
        _deltas = deltas;
    }

    /// <summary>
    /// Reads <paramref name="raw"/>'s sky on the canvas's blocks, each photosite where <paramref name="toCanvas"/> and the
    /// <paramref name="shifts"/> of its colour in <paramref name="pattern"/> (0 red, 1 green, 2 blue) put it. A block of which the frame covers
    /// under a quarter is not read and takes its neighbours' mean, and so does one that <paramref name="steep"/>, the same for every frame of the
    /// stack, leaves out (null leaves out none).
    /// </summary>
    public static LocalSky Measure(Image raw, int[,] pattern, Matrix3x2 toCanvas, ChannelShifts shifts, int canvasWidth, int canvasHeight, SteepBlocks? steep = null)
        => Of(Read(raw, CfaLevel.Unchanged, pattern, toCanvas, shifts, canvasWidth, canvasHeight), steep);

    /// <summary>What a frame's photosites say of its sky, block by block, before any block is left out (<see cref="Read"/>).</summary>
    internal sealed record Readings(
        Image Raw, CfaLevel Level, float[][] Values, float[][] Spread, float[][] AtX, float[][] AtY, BlockGrid Grid, int[] Colours, Matrix3x2 ToCanvas, ChannelDeltas Deltas);

    /// <summary>
    /// The part of <see cref="Measure"/> that looks at no other frame, which is nearly all of its work: several frames are read at once, and <see cref="Of"/> makes a sky of each, one after
    /// the other in the stack's order. Every photosite is taken through <paramref name="level"/> as it is read, so the frame itself need not be on the stack's level.
    /// </summary>
    public static Readings Read(Image raw, CfaLevel level, int[,] pattern, Matrix3x2 toCanvas, ChannelShifts shifts, int canvasWidth, int canvasHeight)
    {
        // How many canvas pixels a photosite's own side is.
        var scale = MathF.Sqrt(MathF.Abs(toCanvas.GetDeterminant()));
        if (!(scale > 0f))
        {
            throw new ArgumentException("the frame's transform to the canvas has no inverse", nameof(toCanvas));
        }
        var grid = BlockGrid.For(canvasWidth, canvasHeight, BlockPx);
        var deltas = ChannelDeltas.For(shifts, toCanvas);
        int[] colours = [pattern[0, 0], pattern[0, 1], pattern[1, 0], pattern[1, 1]];
        // A place has a quarter of a block's photosites, and a quarter of those is enough to read.
        var enough = grid.ColumnWidth * grid.RowHeight / (scale * scale) / 16f;

        var read = Grids(grid);
        var spread = Grids(grid);
        var atX = Grids(grid);
        var atY = Grids(grid);
        // A photosite's cell reaches a pixel out of the block, and its colour's shift moves it further.
        var halo = 3 + (int)MathF.Ceiling(shifts.MaxLength);
        Parallel.For(0, grid.Rows, static () => new BlockSamples(), (row, _, samples) =>
        {
            for (var column = 0; column < grid.Columns; column++)
            {
                var block = (row * grid.Columns) + column;
                samples.Gather(raw, level, colours, toCanvas, deltas, grid, column, row, scale, halo);
                for (var p = 0; p < Places; p++)
                {
                    (read[p][block], spread[p][block], atX[p][block], atY[p][block]) = samples.Read(p, enough);
                }
            }
            return samples;
        }, static _ => { });
        return new Readings(raw, level, read, spread, atX, atY, grid, colours, toCanvas, deltas);
    }

    /// <summary>
    /// The sky that <paramref name="readings"/> make, less the blocks that <paramref name="steep"/> leaves out of every frame. The first frame that reaches a block says for all whether it is
    /// one of those, so <b>the frames of a stack come here in the stack's order</b>, however many of them were read at once.
    /// </summary>
    public static LocalSky Of(Readings readings, SteepBlocks? steep)
    {
        var (raw, level, read, spread, atX, atY, grid, colours, toCanvas, deltas) = readings;
        steep?.LeaveOut(read, spread);

        var held = new float[Places][];
        Normalizer.CfaNormalizationStats? whole = null;
        for (var p = 0; p < Places; p++)
        {
            read[p] = AtBlockMiddles(read[p], atX[p], atY[p], grid);
            held[p] = [.. read[p]];
            if (!grid.Hold(held[p]))
            {
                // A frame of a few pixels, or one that is nearly all holes: no block to go by, so its colour's whole sky.
                whole ??= Normalizer.ComputeCfaStats(level.Applied(raw));
                Array.Fill(held[p], (colours[p] switch { 0 => whole.Red, 1 => whole.Green, _ => whole.Blue }).PerChannelMedian[0]);
            }
        }
        return new LocalSky(read, spread, new BlockSurface(held, grid), grid, colours, toCanvas, deltas);
    }

    /// <summary>The sky at <paramref name="at"/> on the canvas, for the photosites at <paramref name="place"/> of the pattern: what one that lands there is deposited less of.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float At(int place, Vector2 at) => _sky.At(place, at.X, at.Y);

    /// <summary><paramref name="raw"/> less this sky, written into its own plane. <b>Consumes</b> it, as
    /// <see cref="Normalizer.OffsetCfaToReferenceInPlace"/> does: for a caller that owns the frame, keeps only the result and reads it more than once. One that deposits it
    /// once takes the sky off as it goes (<see cref="OntoTheLevel"/>).</summary>
    public Image TakeOffInPlace(Image raw)
    {
        var plane = raw.GetChannelArray(0);
        var width = plane.GetLength(1);
        Parallel.For(0, plane.GetLength(0), y =>
        {
            var row = MemoryMarshal.CreateSpan(ref plane[y, 0], width);
            for (var x = 0; x < width; x++)
            {
                var place = PlaceOf(x, y);
                row[x] -= At(place, _deltas.Place(_colours[place], Vector2.Transform(new Vector2(x, y), _toCanvas)));
            }
        });
        return new Image([plane], BitDepth.Float32, raw.MaxValue, raw.MinValue, raw.Pedestal, raw.ImageMeta);
    }

    /// <summary>What the skies of <paramref name="frames"/> come to per colour (<see cref="BlockSurface.LevelOf"/>): what a master made of those
    /// frames, each less its own, is given back.</summary>
    public static BlockSurface LevelOf(IReadOnlyList<LocalSky> skies, IReadOnlyList<int> frames)
    {
        if (frames.Count == 0)
        {
            throw new ArgumentException("no frames to take the sky of", nameof(frames));
        }
        var (grid, colours) = (skies[frames[0]]._grid, skies[frames[0]]._colours);
        var ofPlaces = BlockSurface.LevelOf([.. frames.Select(f => skies[f]._read)], grid);
        var level = new float[colours.Max() + 1][];
        for (var c = 0; c < level.Length; c++)
        {
            level[c] = new float[grid.Blocks];
            var share = 1f / colours.Count(colour => colour == c);
            for (var p = 0; p < Places; p++)
            {
                if (colours[p] != c)
                {
                    continue;
                }
                if (float.IsNaN(ofPlaces[p][0]))
                {
                    // No frame read a block of it, so each was levelled by its whole sky: what those come to.
                    float[] whole = [.. frames.Select(f => skies[f]._sky.At(p, 0f, 0f))];
                    Array.Fill(ofPlaces[p], StatisticsHelper.BiweightMean(whole, new float[whole.Length]));
                }
                for (var i = 0; i < grid.Blocks; i++)
                {
                    level[c][i] += share * ofPlaces[p][i];
                }
            }
        }
        return new BlockSurface(level, grid);
    }

    /// <summary>
    /// Where frames of a stack stand too far off the others to have a part, <paramref name="low"/> sigmas under them or <paramref name="high"/> over:
    /// <paramref name="frames"/> of <paramref name="skies"/>, each going by its place in that list. The two greens are judged as one, or a star's light
    /// would differ between their cells. Null where no frame is left out.
    /// </summary>
    public static SkyClip? ClipOf(IReadOnlyList<LocalSky> skies, IReadOnlyList<int> frames, float low, float high)
        => frames.Count == 0 ? null : SkyClip.Of([.. frames.Select(f => skies[f].OfColours())], skies[frames[0]]._grid, low, high);

    /// <summary>What was read, per colour: a colour's level and noise are the mean of its places', and it was read where they all were.</summary>
    private SkyReading OfColours()
    {
        var (level, noise) = (new float[_colours.Max() + 1][], new float[_colours.Max() + 1][]);
        for (var c = 0; c < level.Length; c++)
        {
            (level[c], noise[c]) = (new float[_grid.Blocks], new float[_grid.Blocks]);
            var share = 1f / _colours.Count(colour => colour == c);
            for (var p = 0; p < Places; p++)
            {
                for (var i = 0; _colours[p] == c && i < _grid.Blocks; i++)
                {
                    level[c][i] += share * _read[p][i];
                    noise[c][i] += share * (float.IsNaN(_read[p][i]) ? float.NaN : _spread[p][i]);
                }
            }
        }
        return new SkyReading(level, noise);
    }

    /// <summary>
    /// The photosites of <paramref name="raw"/> that its stack does without: those that <paramref name="bad"/> marks in every frame, and those that
    /// land where <paramref name="clip"/> leaves out this one, its <paramref name="index"/>th.
    /// </summary>
    public BitMatrix LeftOut(Image raw, SkyClip clip, int index, BitMatrix? bad)
    {
        var (width, height) = (raw.Width, raw.Height);
        var leftOut = new BitMatrix(height, width);
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var colour = _colours[PlaceOf(x, y)];
                var p = _deltas.Place(colour, Vector2.Transform(new Vector2(x, y), _toCanvas));
                var atX = Math.Clamp((int)MathF.Round(p.X), 0, _grid.PictureWidth - 1);
                var atY = Math.Clamp((int)MathF.Round(p.Y), 0, _grid.PictureHeight - 1);
                if ((bad is { } mask && mask[y, x]) || clip.LeavesOut(index, colour, atX, atY))
                {
                    leftOut[y, x] = true;
                }
            }
        });
        return leftOut;
    }

    /// <summary>
    /// Each reading carried from the middle of its photosites (<paramref name="atX"/>, <paramref name="atY"/>) to its block's, along the
    /// gentler of the slopes to its two neighbours. A block the frame covers whole is read at its middle, and stays.
    /// </summary>
    private static float[] AtBlockMiddles(float[] read, float[] atX, float[] atY, BlockGrid grid)
    {
        var result = new float[read.Length];
        for (var row = 0; row < grid.Rows; row++)
        {
            for (var column = 0; column < grid.Columns; column++)
            {
                var i = (row * grid.Columns) + column;
                if (float.IsNaN(read[i]))
                {
                    result[i] = float.NaN;
                    continue;
                }
                var slopeX = Slope(read, atX, column > 0 ? i - 1 : i, i, column < grid.Columns - 1 ? i + 1 : i);
                var slopeY = Slope(read, atY, row > 0 ? i - grid.Columns : i, i, row < grid.Rows - 1 ? i + grid.Columns : i);
                // In pixels whose own middle is their index.
                var middleX = ((column + 0.5f) * grid.ColumnWidth) - 0.5f;
                var middleY = ((row + 0.5f) * grid.RowHeight) - 0.5f;
                result[i] = read[i] + (slopeX * (middleX - atX[i])) + (slopeY * (middleY - atY[i]));
            }
        }
        return result;

        // The gentler side's, so that a giant star next door does not tilt this block, and none on a crest, where the sides
        // disagree. A side that was not read says nothing.
        static float Slope(float[] read, float[] at, int before, int i, int after)
        {
            var left = before == i ? float.NaN : (read[i] - read[before]) / (at[i] - at[before]);
            var right = after == i ? float.NaN : (read[after] - read[i]) / (at[after] - at[i]);
            if (float.IsNaN(left) || float.IsNaN(right))
            {
                return float.IsNaN(left) ? float.IsNaN(right) ? 0f : right : left;
            }
            return left * right <= 0f ? 0f : MathF.Abs(left) < MathF.Abs(right) ? left : right;
        }
    }

    private static int PlaceOf(int x, int y) => ((y & 1) << 1) | (x & 1);

    private static float[][] Grids(BlockGrid grid) => [new float[grid.Blocks], new float[grid.Blocks], new float[grid.Blocks], new float[grid.Blocks]];

    /// <summary>
    /// The blocks of one stack that say nothing of the sky, because in them the photosites lie on no plane: a giant star's edge and the glow round it.
    /// </summary>
    /// <remarks><b>The same blocks in every frame</b>, so the first frame that reaches one says for all. A block that some frames read and others did not
    /// would leave the star's light in those that did not and take it off the rest, and no one level gives that back.</remarks>
    internal sealed class SteepBlocks
    {
        /// <summary>A block is left out where its photosites spread over this many times as far about their plane as in the frame's usual block.</summary>
        /// <remarks>Of 5, 10 and 20 the smoothest beside a drawn giant, by little. On a raw light of each of six nights it leaves out 33 of the 6000 to
        /// 11000 blocks at most: burnt-out stars, the Trapezium, the middle of Omega Centauri.</remarks>
        private const float MostSpread = 5f;

        private readonly bool?[][] _leftOut = [[], [], [], []]; // [place][block], null until a frame has reached it

        /// <summary>Makes every reading (<c>[place][block]</c>, NaN where the frame has none) of a block that is left out NaN.</summary>
        public void LeaveOut(float[][] read, float[][] spread)
        {
            for (var p = 0; p < read.Length; p++)
            {
                var blocks = read[p];
                if (_leftOut[p].Length == 0)
                {
                    _leftOut[p] = new bool?[blocks.Length];
                }
                var finite = new float[blocks.Length];
                var usual = StatisticsHelper.MedianFast(finite.AsSpan(0, StatisticsHelper.CompactFinite(spread[p], finite)));
                for (var i = 0; i < blocks.Length; i++)
                {
                    if (!float.IsNaN(blocks[i]))
                    {
                        // Frames without noise have no usual spread, and a block then stands out by nothing at all.
                        var leftOut = _leftOut[p][i] ??= usual > 0f && spread[p][i] > MostSpread * usual;
                        blocks[i] = leftOut ? float.NaN : blocks[i];
                    }
                }
            }
        }
    }

    /// <summary>One worker's buffers: a block's photosites per place of the pattern, how much of each lies in it, and the middle of where they
    /// land.</summary>
    private sealed class BlockSamples
    {
        private readonly float[][] _values = [[], [], [], []];
        private readonly float[][] _weights = [[], [], [], []];
        private readonly Vector2[][] _at = [[], [], [], []];
        private readonly int[] _count = new int[Places];
        private readonly double[] _weight = new double[Places];
        private readonly double[] _sumX = new double[Places];
        private readonly double[] _sumY = new double[Places];
        private float[] _scratch = [];

        public void Gather(Image raw, CfaLevel level, int[] colours, Matrix3x2 toCanvas, ChannelDeltas deltas, BlockGrid grid, int column, int row, float scale, int halo)
        {
            Array.Clear(_count);
            Array.Clear(_weight);
            Array.Clear(_sumX);
            Array.Clear(_sumY);

            // A pixel reaches half a pixel to either side of its index.
            var (left, right) = ((column * grid.ColumnWidth) - 0.5f, ((column + 1) * grid.ColumnWidth) - 0.5f);
            var (top, bottom) = ((row * grid.RowHeight) - 0.5f, ((row + 1) * grid.RowHeight) - 0.5f);
            var (x0, y0) = ((int)MathF.Floor(left), (int)MathF.Floor(top));
            var source = CanvasGeometry.ProjectCanvasRectToSourceRect(
                new PixelRect(x0, y0, (int)MathF.Ceiling(right) - x0, (int)MathF.Ceiling(bottom) - y0), toCanvas, raw.Width, raw.Height, halo);
            var most = ((source.Width / 2) + 1) * ((source.Height / 2) + 1);
            if (_scratch.Length < most)
            {
                _scratch = new float[most];
                for (var p = 0; p < Places; p++)
                {
                    _values[p] = new float[most];
                    _weights[p] = new float[most];
                    _at[p] = new Vector2[most];
                }
            }

            // Half the side of the 2 by 2 cell a photosite has to itself among those of its place, on the canvas.
            var reach = scale;
            var perCell = 1f / (4f * reach * reach);
            var plane = raw.GetChannelSpan(0);
            for (var y = source.Y; y < source.Bottom; y++)
            {
                var line = plane.Slice(y * raw.Width, raw.Width);
                for (var x = source.X; x < source.Right; x++)
                {
                    var v = line[x];
                    var place = PlaceOf(x, y);
                    var p = deltas.Place(colours[place], Vector2.Transform(new Vector2(x, y), toCanvas));
                    var across = MathF.Min(p.X + reach, right) - MathF.Max(p.X - reach, left);
                    var down = MathF.Min(p.Y + reach, bottom) - MathF.Max(p.Y - reach, top);
                    if (float.IsNaN(v) || across <= 0f || down <= 0f)
                    {
                        continue;
                    }
                    var weight = across * down * perCell;
                    var at = _count[place]++;
                    _values[place][at] = level.Of(v, place);
                    _weights[place][at] = weight;
                    _at[place][at] = p;
                    _weight[place] += weight;
                    _sumX[place] += (double)weight * p.X;
                    _sumY[place] += (double)weight * p.Y;
                }
            }
        }

        /// <summary>A place's sky, how far its photosites spread about it, and their middle; NaN where they come to fewer than <paramref name="enough"/>
        /// whole ones.</summary>
        public (float Sky, float Spread, float AtX, float AtY) Read(int place, float enough)
        {
            var (n, weight) = (_count[place], _weight[place]);
            if (n == 0 || weight < enough)
            {
                return (float.NaN, float.NaN, float.NaN, float.NaN);
            }
            var middle = new Vector2((float)(_sumX[place] / weight), (float)(_sumY[place] / weight));
            var (sky, spread) = RobustPlaneAt(middle, _values[place].AsSpan(0, n), _weights[place].AsSpan(0, n), _at[place].AsSpan(0, n), _scratch.AsSpan(0, n));
            return (sky, spread, middle.X, middle.Y);
        }

        /// <summary>
        /// The height at <paramref name="middle"/> of the plane through the values, each weighted by its share times Tukey's biweight of how far it
        /// stands off the plane, in five steps from a level at the median, and how far the values spread about it (a robust sigma). After the first step
        /// the plane has the slope and the spread is no longer the slope's.
        /// </summary>
        private static (float Height, float Spread) RobustPlaneAt(Vector2 middle, ReadOnlySpan<float> values, ReadOnlySpan<float> weights, ReadOnlySpan<Vector2> at, Span<float> off)
        {
            values.CopyTo(off);
            var (median, sigma) = StatisticsHelper.RobustSigma(off);
            var (height, slopeX, slopeY) = ((double)median, 0d, 0d);
            for (var step = 0; step < 5 && sigma > 0; step++)
            {
                var perReach = 1.0 / (StatisticsHelper.BiweightReach * sigma);
                double w = 0, x = 0, y = 0, xx = 0, xy = 0, yy = 0, v = 0, xv = 0, yv = 0;
                for (var i = 0; i < values.Length; i++)
                {
                    double dx = at[i].X - middle.X, dy = at[i].Y - middle.Y;
                    var residual = values[i] - height - (slopeX * dx) - (slopeY * dy);
                    var u = residual * perReach;
                    var inside = 1.0 - (u * u);
                    if (inside <= 0)
                    {
                        continue;
                    }
                    var share = inside * inside * weights[i];
                    w += share;
                    x += share * dx;
                    y += share * dy;
                    xx += share * dx * dx;
                    xy += share * dx * dy;
                    yy += share * dy * dy;
                    v += share * residual;
                    xv += share * dx * residual;
                    yv += share * dy * residual;
                }
                if (!(w > 0))
                {
                    break;
                }
                // What is left of the values, fitted: 3 by 3 and symmetric, solved about their own middle.
                var (cxx, cxy, cyy) = (xx - (x * x / w), xy - (x * y / w), yy - (y * y / w));
                var (cxv, cyv) = (xv - (x * v / w), yv - (y * v / w));
                var determinant = (cxx * cyy) - (cxy * cxy);
                // Photosites on one line say nothing across it.
                var (bx, by) = determinant > 1e-6 * w * w ? (((cxv * cyy) - (cyv * cxy)) / determinant, ((cyv * cxx) - (cxv * cxy)) / determinant) : (0d, 0d);
                height += (v - (bx * x) - (by * y)) / w;
                slopeX += bx;
                slopeY += by;

                for (var i = 0; i < values.Length; i++)
                {
                    off[i] = (float)(values[i] - height - (slopeX * (at[i].X - middle.X)) - (slopeY * (at[i].Y - middle.Y)));
                }
                sigma = StatisticsHelper.RobustSigma(off).Sigma;
            }
            return ((float)height, (float)sigma);
        }
    }
}
