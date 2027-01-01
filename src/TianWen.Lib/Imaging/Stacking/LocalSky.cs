using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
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
/// those blocks too stood 11 to 14 of its grain off the truth 42 to 50 px from the star, a plain drizzle 5, and one without them 4. Nor is the burnt-out top of it, which is flat again.</para>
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
    private readonly LightPatches _patches;
    private readonly ChannelShifts _shifts;

    private LocalSky(float[][] read, float[][] spread, BlockSurface sky, BlockGrid grid, int[] colours, LightPatches patches, ChannelShifts shifts)
    {
        _read = read;
        _spread = spread;
        _sky = sky;
        _grid = grid;
        _colours = colours;
        _patches = patches;
        _shifts = shifts;
    }

    /// <summary>
    /// Reads <paramref name="raw"/>'s sky on the canvas's blocks, each photosite where <paramref name="toCanvas"/> and the
    /// <paramref name="shifts"/> of its colour in <paramref name="pattern"/> (0 red, 1 green, 2 blue) put it. A block of which the frame covers
    /// under a quarter is not read and takes its neighbours' mean, and so does one that <paramref name="steep"/>, the same for every frame of the
    /// stack, leaves out (null leaves out none).
    /// </summary>
    public static LocalSky Measure(Image raw, int[,] pattern, Matrix3x2 toCanvas, ChannelShifts shifts, int canvasWidth, int canvasHeight, SteepBlocks? steep = null)
        => Of(Read(raw, CfaLevel.Unchanged, pattern, LightPatches.InOnePiece(raw.Width, raw.Height, toCanvas), shifts, canvasWidth, canvasHeight), steep);

    /// <summary>What a frame's photosites say of its sky, block by block, before any block is left out (<see cref="Read"/>).</summary>
    internal sealed record Readings(
        Image Raw, CfaLevel Level, float[][] Values, float[][] Spread, float[][] AtX, float[][] AtY, BlockGrid Grid, int[] Colours, LightPatches Patches, ChannelShifts Shifts);

    /// <summary>
    /// The part of <see cref="Measure"/> that looks at no other frame, which is nearly all of its work: several frames are read at once, and <see cref="Of"/> makes a sky of each, one after
    /// the other in the stack's order. Every photosite is taken through <paramref name="level"/> as it is read, so the frame itself need not be on the stack's level.
    /// </summary>
    /// <remarks>A block of the canvas is a quarter as long as a patch of a bent light, so all of it is read where the one patch at its middle puts the photosites.</remarks>
    public static Readings Read(Image raw, CfaLevel level, int[,] pattern, LightPatches patches, ChannelShifts shifts, int canvasWidth, int canvasHeight)
    {
        // How many canvas pixels a photosite's own side is.
        var scale = MathF.Sqrt(MathF.Abs(patches.Whole.GetDeterminant()));
        var grid = BlockGrid.For(canvasWidth, canvasHeight, BlockPx);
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
                var toCanvas = patches.Near(new Vector2((column + 0.5f) * grid.ColumnWidth, (row + 0.5f) * grid.RowHeight)).ToCanvas;
                samples.Gather(raw, level, colours, toCanvas, ChannelDeltas.For(shifts, toCanvas), grid, column, row, scale, halo);
                for (var p = 0; p < Places; p++)
                {
                    (read[p][block], spread[p][block], atX[p][block], atY[p][block]) = samples.Read(p, enough);
                }
            }
            return samples;
        }, static _ => { });
        return new Readings(raw, level, read, spread, atX, atY, grid, colours, patches, shifts);
    }

    /// <summary>
    /// The sky that <paramref name="readings"/> make, less the blocks that <paramref name="steep"/> leaves out of every frame. The first frame that reaches a block says for all whether it is
    /// one of those, so <b>the frames of a stack come here in the stack's order</b>, however many of them were read at once.
    /// </summary>
    public static LocalSky Of(Readings readings, SteepBlocks? steep)
    {
        var (raw, level, read, spread, atX, atY, grid, colours, patches, shifts) = readings;
        steep?.LeaveOut(read, spread, colours, grid);
        WhereAllOfItsPlacesAre(read, colours);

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
        return new LocalSky(read, spread, new BlockSurface(held, grid), grid, colours, patches, shifts);
    }

    /// <summary>
    /// Leaves a block of <paramref name="read"/> out for a colour where one of its places in the pattern is: both greens are read there, or neither.
    /// </summary>
    /// <remarks>A master is given one level back for each colour (<see cref="LevelOf"/>). Where one green was read and the other held from the blocks beside it, the cells that it feeds stood that much too high and those of
    /// the other too low. In the dark bay before the core of the Orion Nebula, where the photosites of a block spread by five times the usual and its greens fell to either side of that line
    /// (<see cref="SteepBlocks"/>), the master had a grid of green dots, up to 15 times its noise (#2787, 2027-01-01).</remarks>
    private static void WhereAllOfItsPlacesAre(float[][] read, int[] colours)
    {
        for (var place = 0; place < Places; place++)
        {
            for (var other = 0; other < Places; other++)
            {
                for (var i = 0; other != place && colours[other] == colours[place] && i < read[place].Length; i++)
                {
                    read[place][i] = float.IsNaN(read[other][i]) ? float.NaN : read[place][i];
                }
            }
        }
    }

    /// <summary>The sky by place of the pattern, every block of it.</summary>
    public BlockSurface Surface => _sky;

    /// <summary>The sky at <paramref name="at"/> on the canvas, for the photosites at <paramref name="place"/> of the pattern: what one that lands there is deposited less of.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float At(int place, Vector2 at) => _sky.At(place, at);

    /// <summary>The same at as many places as there are lanes (<see cref="BlockSurface.TryAt"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAt(int place, Vector<float> x, Vector<float> y, out Vector<float> sky) => _sky.TryAt(place, x, y, out sky);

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
            for (var x = 0; x < width;)
            {
                var (part, toCanvas) = _patches.Of(x, y);
                // Where the deposit will put them, to the bit: the sky is read there.
                var (map, deltas) = (new AffineMap(toCanvas), ChannelDeltas.For(_shifts, toCanvas));
                for (; x < part.Right; x++)
                {
                    var place = PlaceOf(x, y);
                    row[x] -= At(place, deltas.Place(_colours[place], map.Map(x, y)));
                }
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
            for (var x = 0; x < width;)
            {
                var (part, toCanvas) = _patches.Of(x, y);
                var deltas = ChannelDeltas.For(_shifts, toCanvas);
                for (; x < part.Right; x++)
                {
                    var colour = _colours[PlaceOf(x, y)];
                    var p = deltas.Place(colour, Vector2.Transform(new Vector2(x, y), toCanvas));
                    var atX = Math.Clamp((int)MathF.Round(p.X), 0, _grid.PictureWidth - 1);
                    var atY = Math.Clamp((int)MathF.Round(p.Y), 0, _grid.PictureHeight - 1);
                    if ((bad is { } mask && mask[y, x]) || clip.LeavesOut(index, colour, atX, atY))
                    {
                        leftOut[y, x] = true;
                    }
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
    /// The blocks of one stack that say nothing of the sky: those in which the photosites lie on no plane, a giant star's edge and the glow round it, and the top of what makes them so steep.
    /// </summary>
    /// <remarks>
    /// <para><b>The same blocks in every frame</b>, so the first frame that reaches one says for all. A block that some frames read and others did not
    /// would leave the star's light in those that did not and take it off the rest, and no one level gives that back.</para>
    /// <para><b>A top looks like the calmest sky there is</b>, for burnt-out photosites are all alike. In the core of the Orion Nebula one block had more than half of them burnt out and was read as a sky of 0.96 of white. The
    /// steep blocks round it, which were left out, took that over from it (<see cref="BlockGrid.Hold"/>), so the sky that was taken off the dark hole beside the core rose by 0.8 of white from one block to the next. A cell's light
    /// comes from beside its middle (<see cref="DrizzlePlaces"/>), and such a slope made a grid of red dots of it, up to 63 times the noise (#2787, 2027-01-01).</para>
    /// </remarks>
    internal sealed class SteepBlocks
    {
        /// <summary>A block is left out where its photosites spread over this many times as far about their plane as in the frame's usual block.</summary>
        /// <remarks>Of 5, 10 and 20 the smoothest beside a drawn giant, by little. On a raw light of each of six nights it leaves out 33 of the 6000 to
        /// 11000 blocks at most: burnt-out stars, the Trapezium, the middle of Omega Centauri.</remarks>
        private const float MostSpread = 5f;

        private readonly bool?[][] _leftOut = [[], [], [], []]; // [place][block], null until a frame has reached it

        /// <summary>Makes every reading (<c>[place][block]</c>, NaN where the frame has none) of a block that is left out NaN.</summary>
        /// <param name="read">The readings of one frame.</param>
        /// <param name="spread">How far each block's photosites spread about theirs.</param>
        /// <param name="colours">The colour of each place.</param>
        /// <param name="grid">How the blocks lie.</param>
        public void LeaveOut(float[][] read, float[][] spread, int[] colours, BlockGrid grid)
        {
            var isNew = new bool[read.Length][];
            for (var p = 0; p < read.Length; p++)
            {
                var blocks = read[p];
                if (_leftOut[p].Length == 0)
                {
                    _leftOut[p] = new bool?[blocks.Length];
                }
                var finite = new float[blocks.Length];
                var usual = StatisticsHelper.MedianFast(finite.AsSpan(0, StatisticsHelper.CompactFinite(spread[p], finite)));
                isNew[p] = new bool[blocks.Length];
                for (var i = 0; i < blocks.Length; i++)
                {
                    if (!float.IsNaN(blocks[i]) && _leftOut[p][i] is null)
                    {
                        // Frames without noise have no usual spread, and a block then stands out by nothing at all.
                        _leftOut[p][i] = usual > 0f && spread[p][i] > MostSpread * usual;
                        isNew[p][i] = true;
                    }
                }
            }
            // All places' tops by what is steep alone, before any of them is left out as well.
            List<int>[] tops = [.. read.Select((blocks, p) => TopsOf(blocks, spread[p], isNew[p], p, colours, grid))];
            for (var p = 0; p < read.Length; p++)
            {
                foreach (var i in tops[p])
                {
                    _leftOut[p][i] = true;
                }
                for (var i = 0; i < read[p].Length; i++)
                {
                    read[p][i] = _leftOut[p][i] == true ? float.NaN : read[p][i];
                }
            }
        }

        // A top is a few blocks that hang together with no other that is read, for only blocks that are left out lie round them (and the canvas's edge), and that stand over those by more than those spread: by five times as much
        // in the Orion Nebula. The calm inside of a bright ring does not. Never more of them than are steep, for what lies beyond an edge that crosses the picture is a sky of its own, however bright. And all of them are this
        // frame's to say, for what an earlier one read as sky it has taken off.
        private List<int> TopsOf(float[] blocks, float[] spread, bool[] isNew, int place, int[] colours, BlockGrid grid)
        {
            var tops = new List<int>();
            // Both greens are left out where one is (WhereAllOfItsPlacesAre).
            var isSteep = new bool[blocks.Length];
            for (var p = 0; p < colours.Length; p++)
            {
                for (var i = 0; colours[p] == colours[place] && i < blocks.Length; i++)
                {
                    isSteep[i] |= _leftOut[p][i] == true;
                }
            }
            var steep = isSteep.AsSpan().Count(true);
            var seen = new bool[blocks.Length];
            var (together, isInside, round, n) = (new List<int>(), true, 0f, 0); // round: how high the steep ones beside it reach, their spread added
            for (var start = 0; steep > 0 && start < blocks.Length; start++)
            {
                if (!isNew[start] || isSteep[start] || seen[start])
                {
                    continue;
                }
                together.Clear();
                (isInside, round, n) = (true, 0f, 0);
                Look(start);
                var own = 0f;
                for (var k = 0; k < together.Count; k++)
                {
                    var (column, row) = (together[k] % grid.Columns, together[k] / grid.Columns);
                    own += blocks[together[k]];
                    Look(column > 0 ? together[k] - 1 : -1);
                    Look(column < grid.Columns - 1 ? together[k] + 1 : -1);
                    Look(row > 0 ? together[k] - grid.Columns : -1);
                    Look(row < grid.Rows - 1 ? together[k] + grid.Columns : -1);
                }
                if (isInside && n > 0 && together.Count <= steep && own / together.Count > round / n)
                {
                    tops.AddRange(together);
                }
            }
            return tops;

            void Look(int at)
            {
                if (at < 0 || seen[at])
                {
                    return;
                }
                if (isSteep[at])
                {
                    (round, n) = float.IsNaN(blocks[at]) ? (round, n) : (round + blocks[at] + spread[at], n + 1);
                }
                else if (isNew[at])
                {
                    seen[at] = true;
                    together.Add(at);
                }
                else if (_leftOut[place][at] is not null)
                {
                    isInside = false;
                }
            }
        }
    }

    /// <summary>One worker's buffers: a block's photosites per place of the pattern.</summary>
    /// <remarks>Every second photosite of a frame's row is of one place, and those lie evenly on a straight line on the canvas. So which of them the block has is worked out for the row, from
    /// the first to the last, and all between are taken without asking each: eight at a time.</remarks>
    private sealed class BlockSamples
    {
        private static readonly Vector256<float> UpToSeven = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);

        private readonly PlaneSamples[] _places = [new(), new(), new(), new()];
        private readonly RobustPlane _plane = new(Places);
        private Vector2 _middle; // of the block, on the canvas

        public void Gather(Image raw, CfaLevel level, int[] colours, Matrix3x2 toCanvas, ChannelDeltas deltas, BlockGrid grid, int column, int row, float scale, int halo)
        {
            // A pixel reaches half a pixel to either side of its index.
            var half = 0.5f * new Vector2(grid.ColumnWidth, grid.RowHeight);
            var (left, top) = ((column * (double)grid.ColumnWidth) - 0.5, (row * (double)grid.RowHeight) - 0.5);
            var (middleX, middleY) = (left + half.X, top + half.Y);
            _middle = new Vector2((float)middleX, (float)middleY);
            var (x0, y0) = ((int)Math.Floor(left), (int)Math.Floor(top));
            var source = CanvasGeometry.ProjectCanvasRectToSourceRect(
                new PixelRect(x0, y0, (int)Math.Ceiling(middleX + half.X) - x0, (int)Math.Ceiling(middleY + half.Y) - y0), toCanvas, raw.Width, raw.Height, halo);
            foreach (var samples in _places)
            {
                samples.Clear(((source.Width / 2) + 1) * ((source.Height / 2) + 1));
            }

            // Half the side of the 2 by 2 cell a photosite has to itself among those of its place, on the canvas.
            var reach = scale;
            var plane = raw.GetChannelSpan(0);
            for (var y = source.Y; y < source.Bottom; y++)
            {
                for (var parity = 0; parity < 2; parity++)
                {
                    var place = PlaceOf(parity, y);
                    var (delta, less) = deltas[colours[place]];
                    var drawn = 1.0 - less;
                    var first = source.X + ((source.X ^ parity) & 1);
                    // The first one lies here from the block's middle, and each further one a step from the one before it.
                    var fromX = (drawn * ((first * (double)toCanvas.M11) + (y * (double)toCanvas.M21) + toCanvas.M31)) + delta.X - middleX;
                    var fromY = (drawn * ((first * (double)toCanvas.M12) + (y * (double)toCanvas.M22) + toCanvas.M32)) + delta.Y - middleY;
                    var (stepX, stepY) = (drawn * 2.0 * toCanvas.M11, drawn * 2.0 * toCanvas.M12);
                    var (low, high) = (0.0, Math.Floor((source.Right - 1 - first) / 2.0));
                    (low, high) = Within(fromX, stepX, half.X + reach, low, high);
                    (low, high) = Within(fromY, stepY, half.Y + reach, low, high);
                    if (low <= high)
                    {
                        Take(plane[((y * raw.Width) + first + (2 * (int)low))..], (int)(high - low) + 1, _places[place], level, place,
                            new Vector2((float)(fromX + (low * stepX)), (float)(fromY + (low * stepY))), new Vector2((float)stepX, (float)stepY), half, reach);
                    }
                }
            }

            // Of the whole numbers from low to high those that put from + number * step nearer to 0 than most.
            static (double Low, double High) Within(double from, double step, double most, double low, double high)
            {
                if (step == 0.0)
                {
                    return Math.Abs(from) < most ? (low, high) : (0.0, -1.0);
                }
                var (one, other) = ((-most - from) / step, (most - from) / step);
                return (Math.Max(low, Math.Floor(Math.Min(one, other)) + 1.0), Math.Min(high, Math.Ceiling(Math.Max(one, other)) - 1.0));
            }
        }

        // Adds so many photosites, every second one of those given, the first of which lies at from and each further one a step on.
        private static void Take(
            ReadOnlySpan<float> photosites, int count, PlaneSamples samples, CfaLevel level, int place, Vector2 from, Vector2 step, Vector2 half, float reach)
        {
            var (values, weights, xs, ys, at) = (samples.Values, samples.Weights, samples.X, samples.Y, samples.Count);
            var perCell = 1f / (4f * reach * reach);
            var hasAll = true;
            for (var i = 0; i < count; i += Vector256<float>.Count)
            {
                var value = EightOf(photosites[(2 * i)..]);
                hasAll &= Vector256.EqualsAll(value - value, Vector256<float>.Zero);
                var number = Vector256.Create((float)i) + UpToSeven;
                var x = Vector256.Create(from.X) + (number * step.X);
                var y = Vector256.Create(from.Y) + (number * step.Y);
                level.Of(value, place).CopyTo(values, at + i);
                (Inside(x, reach, half.X) * Inside(y, reach, half.Y) * perCell).CopyTo(weights, at + i);
                x.CopyTo(xs, at + i);
                y.CopyTo(ys, at + i);
            }
            if (hasAll)
            {
                samples.Count = at + count;
                return;
            }
            // One without a value, or with an infinite one, says nothing.
            var kept = at;
            for (var i = at; i < at + count; i++)
            {
                if (float.IsFinite(values[i]))
                {
                    (values[kept], weights[kept], xs[kept], ys[kept]) = (values[i], weights[i], xs[i], ys[i]);
                    kept++;
                }
            }
            samples.Count = kept;
        }

        // How much of what reaches so far to either side of a place lies in the block, along one axis.
        private static Vector256<float> Inside(Vector256<float> at, float reach, float half)
        {
            var (its, edge) = (Vector256.Create(reach), Vector256.Create(half));
            return Vector256.MaxNative(Vector256.MinNative(at + its, edge) - Vector256.MaxNative(at - its, -edge), Vector256<float>.Zero);
        }

        // The first of these, the third, and so on to the fifteenth; what the picture has no more of is 0.
        private static Vector256<float> EightOf(ReadOnlySpan<float> photosites)
        {
            if (photosites.Length < 2 * Vector256<float>.Count)
            {
                Span<float> last = stackalloc float[2 * Vector256<float>.Count];
                last.Clear();
                photosites.CopyTo(last);
                return EightOf(last);
            }
            var (one, other) = (Vector256.Create(photosites), Vector256.Create(photosites[Vector256<float>.Count..]));
            return Vector256.Create(EverySecond.Even(one.GetLower(), one.GetUpper()), EverySecond.Even(other.GetLower(), other.GetUpper()));
        }

        /// <summary>A place's sky, how far its photosites spread about it, and their middle; NaN where they come to fewer than <paramref name="enough"/>
        /// whole ones.</summary>
        public (float Sky, float Spread, float AtX, float AtY) Read(int place, float enough)
        {
            var samples = _places[place];
            var (weight, middle) = samples.Centre();
            if (samples.Count == 0 || weight < enough)
            {
                return (float.NaN, float.NaN, float.NaN, float.NaN);
            }
            var (sky, spread) = _plane.At(samples, place);
            return (sky, spread, _middle.X + middle.X, _middle.Y + middle.Y);
        }
    }
}
