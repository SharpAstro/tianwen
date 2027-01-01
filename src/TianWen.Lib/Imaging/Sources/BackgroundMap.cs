using System;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.Intrinsics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Sources;

/// <summary>
/// Options for <see cref="BackgroundMap.Estimate(ReadOnlySpan{float}, int, int, BackgroundMapOptions?)"/>.
/// </summary>
/// <param name="BlockSize">Side of the mesh cell in pixels. Larger cells follow the sky more slowly and
/// resist bright extended sources better; smaller cells follow a steep gradient. Photutils' default is
/// 50; 64 keeps a 3840 px frame at 60 cells across.</param>
/// <param name="ClipSigma">Sigma-clipping bound about the cell median, in MAD-derived sigmas. Pixels
/// further out are dropped and the cell's statistics re-taken, <paramref name="ClipIterations"/> times
/// or until nothing more is dropped.</param>
/// <param name="ClipIterations">Upper bound on the clipping loop.</param>
/// <param name="FilterSize">Side of the median filter run over the finished mesh (odd; 1 disables it).
/// It removes a cell that a source has captured whole, which the clip cannot.</param>
/// <param name="MinCellFraction">A cell keeps its own estimate only when at least this fraction of its
/// pixels survived as finite and clipped; below it the cell is filled from its neighbours, so a canvas
/// corner no frame reached does not pull the sky to zero.</param>
/// <param name="ExcludeExactZero">Treat exact zero as no data. A TianWen master's canvas ring is exact
/// zero where no frame covered it, and reading it as sky drags the edge cells down.</param>
public sealed record BackgroundMapOptions(
    int BlockSize = 64,
    float ClipSigma = 3f,
    int ClipIterations = 5,
    int FilterSize = 3,
    float MinCellFraction = 0.25f,
    bool ExcludeExactZero = true)
{
    public static BackgroundMapOptions Default { get; } = new BackgroundMapOptions();

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(BlockSize, 4);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ClipSigma, 0f);
        ArgumentOutOfRangeException.ThrowIfLessThan(ClipIterations, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(FilterSize, 1);
        if ((FilterSize & 1) == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(FilterSize), FilterSize, "the mesh median filter wants an odd side");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(MinCellFraction, 0f);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinCellFraction, 1f);
    }
}

/// <summary>
/// A two-dimensional background and noise estimate of one image plane: the sky level and its RMS per
/// pixel, from a mesh of sigma-clipped cells (the shape of photutils' <c>Background2D</c> with
/// <c>SExtractorBackground</c> and <c>MADStdBackgroundRMS</c>).
/// </summary>
/// <remarks>
/// <para>What it is for: every source detection needs a threshold that follows the sky, and every
/// mask and every measurement of a source needs the noise where the source is, not one number for
/// the frame. <see cref="ClassicalBackgroundExtractor"/> answers a different question (a smooth model
/// to SUBTRACT, robust to a nebula that fills the frame); this answers "what is the sky and its noise
/// here", and follows structure the extractor is built to ignore, so it is never a substitute for it.</para>
/// <para>Per cell: the finite pixels (exact zero excluded under
/// <see cref="BackgroundMapOptions.ExcludeExactZero"/>) are clipped about their median at
/// <see cref="BackgroundMapOptions.ClipSigma"/> MAD-sigmas until stable, the cell's level is the
/// clipped median and its RMS is <c>1.4826 x MAD</c> of the clipped set, the robust estimate that a
/// star inside the cell does not inflate. A cell with too few survivors is filled by the mean of its
/// valid neighbours, iterated; a median filter of <see cref="BackgroundMapOptions.FilterSize"/> cells
/// then runs over both meshes; the per-pixel values are bilinear between cell centres, clamped at the
/// frame's edge.</para>
/// <para>Noise units: the RMS is in the plane's own units. Callers comparing to
/// <see cref="Image"/> statistics scaled to unit range divide by <c>Image.UnitScaleDivisor</c> as they
/// would any other level.</para>
/// </remarks>
public sealed class BackgroundMap
{
    private readonly float[] _background;
    private readonly float[] _rms;

    // What of a row is the same for every row: how far each pixel lies between the two columns of cell centres beside it, and the stretches of pixels that have those two in common.
    private readonly float[] _between;
    private readonly ImmutableArray<Stretch> _stretches;

    private readonly record struct Stretch(int From, int To, int Left, int Right);

    private BackgroundMap(int width, int height, int blockSize, int cellsX, int cellsY, float[] background, float[] rms)
    {
        Width = width;
        Height = height;
        BlockSize = blockSize;
        CellsX = cellsX;
        CellsY = cellsY;
        _background = background;
        _rms = rms;
        _between = new float[width];
        var stretches = ImmutableArray.CreateBuilder<Stretch>(cellsX);
        for (var x = 0; x < width; x++)
        {
            (var left, var right, _between[x]) = Along(x, cellsX);
            if (stretches.Count > 0 && stretches[^1].Left == left)
            {
                stretches[^1] = stretches[^1] with { To = x + 1 };
            }
            else
            {
                stretches.Add(new Stretch(x, x + 1, left, right));
            }
        }
        _stretches = stretches.ToImmutable();
    }

    public int Width { get; }

    public int Height { get; }

    public int BlockSize { get; }

    /// <summary>Mesh cells across.</summary>
    public int CellsX { get; }

    /// <summary>Mesh cells down.</summary>
    public int CellsY { get; }

    /// <summary>The cell mesh of sky levels, row-major <see cref="CellsY"/> by <see cref="CellsX"/>.</summary>
    public ReadOnlySpan<float> CellBackground => _background;

    /// <summary>The cell mesh of RMS values, row-major <see cref="CellsY"/> by <see cref="CellsX"/>.</summary>
    public ReadOnlySpan<float> CellRms => _rms;

    /// <summary>Median of the cell sky levels: the frame's one-number background.</summary>
    public float GlobalBackground { get; private set; }

    /// <summary>Median of the cell RMS values: the frame's one-number noise.</summary>
    public float GlobalRms { get; private set; }

    /// <summary>Sky level at a pixel, bilinear between cell centres.</summary>
    public float BackgroundAt(int x, int y) => Sample(_background, x, y);

    /// <summary>Noise RMS at a pixel, bilinear between cell centres.</summary>
    public float RmsAt(int x, int y) => Sample(_rms, x, y);

    /// <summary>Fill a full-resolution plane (<see cref="Width"/> x <see cref="Height"/>, row-major) with the sky level.</summary>
    public void FillBackground(Span<float> destination) => Fill(_background, destination);

    /// <summary>Fill a full-resolution plane (<see cref="Width"/> x <see cref="Height"/>, row-major) with the noise RMS.</summary>
    public void FillRms(Span<float> destination) => Fill(_rms, destination);

    /// <summary>
    /// Estimate the map of one channel of an image.
    /// </summary>
    public static BackgroundMap Estimate(Image image, int channel, BackgroundMapOptions? options = null)
        => Estimate(image.GetChannelSpan(channel), image.Width, image.Height, options);

    /// <summary>
    /// Estimate the map of a row-major plane.
    /// </summary>
    public static BackgroundMap Estimate(ReadOnlySpan<float> plane, int width, int height, BackgroundMapOptions? options = null)
        => Estimate(plane, width, height, null, options);

    /// <summary>
    /// Estimate the map of a row-major plane with the pixels set in <paramref name="exclude"/> left out of
    /// every cell's statistics: a source mask from a first detection pass, so a nebula wider than a cell
    /// is not read as sky (photutils' <c>Background2D(mask=...)</c>). A cell with too few unmasked pixels
    /// is filled from its neighbours.
    /// </summary>
    public static BackgroundMap Estimate(ReadOnlySpan<float> plane, int width, int height, BitMatrix? exclude, BackgroundMapOptions? options = null)
    {
        options ??= BackgroundMapOptions.Default;
        options.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (plane.Length != width * height)
        {
            throw new ArgumentException($"plane has {plane.Length} samples for {width}x{height}", nameof(plane));
        }

        if (exclude is { } ex && (ex.GetLength(0) != height || ex.GetLength(1) != width))
        {
            throw new ArgumentException($"exclusion mask is {ex.GetLength(1)}x{ex.GetLength(0)} for a {width}x{height} plane", nameof(exclude));
        }

        var block = Math.Min(options.BlockSize, Math.Min(width, height));
        var cellsX = (width + block - 1) / block;
        var cellsY = (height + block - 1) / block;
        var background = new float[cellsX * cellsY];
        var rms = new float[cellsX * cellsY];
        var valid = new bool[cellsX * cellsY];

        // In bands of cell rows, every core at once. Each cell reads only its own pixels and writes only its own mesh
        // entry, so the mesh is the one a single walk makes, bit for bit. The star detector estimates a map per frame
        // and the bake measures its frames one after another, so one walk was the bake's whole serial cost: 555 to
        // 1,018 ms a frame on an 11.7 Mpx ASI294MM frame against 60 to 130 ms for the detection passes themselves
        // (2026-10-12, 16 cores). The span is pinned for the walk because a lambda cannot capture one.
        unsafe
        {
            fixed (float* pinned = plane)
            {
                var origin = (nint)pinned;
                var length = plane.Length;
                ParallelFor.RunBands(cellsY, (cyStart, cyEnd) =>
                {
                    var pixels = new ReadOnlySpan<float>((void*)origin, length);
                    using var buffer = ArrayPoolHelper.Rent<float>((1 + ClipRounds.Scratch) * block * block);
                    var cellBuffer = buffer.AsSpan(0, block * block);
                    var scratch = buffer.AsSpan(block * block);
                    // What the cell before began with: where the next one's numbers are looked for first.
                    var near = (Median: float.NaN, Mad: float.NaN);
                    for (var cy = cyStart; cy < cyEnd; cy++)
                    {
                        for (var cx = 0; cx < cellsX; cx++)
                        {
                            var idx = cy * cellsX + cx;
                            valid[idx] = MeasureCell(pixels, width, height, exclude, options, block, cx, cy, cellBuffer, scratch, ref near, out background[idx], out rms[idx]);
                        }
                    }
                });
            }
        }

        FillInvalidCells(background, valid, cellsX, cellsY);
        FillInvalidCells(rms, valid, cellsX, cellsY);
        if (options.FilterSize > 1)
        {
            MedianFilterMesh(background, cellsX, cellsY, options.FilterSize);
            MedianFilterMesh(rms, cellsX, cellsY, options.FilterSize);
        }

        var map = new BackgroundMap(width, height, block, cellsX, cellsY, background, rms);
        map.GlobalBackground = MedianOf(background);
        map.GlobalRms = MedianOf(rms);
        return map;
    }

    /// <summary>
    /// One mesh cell: its finite pixels (exact zero and excluded pixels left out), sigma-clipped. False when too
    /// few survive, before or after the clip, for the cell to keep its own estimate.
    /// </summary>
    private static bool MeasureCell(
        ReadOnlySpan<float> plane, int width, int height, BitMatrix? exclude, BackgroundMapOptions options, int block,
        int cx, int cy, Span<float> cellBuffer, Span<float> scratch, ref (float Median, float Mad) near, out float median, out float sigma)
    {
        var x0 = cx * block;
        var y0 = cy * block;
        var x1 = Math.Min(width, x0 + block);
        var y1 = Math.Min(height, y0 + block);
        var n = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = plane.Slice(y * width + x0, x1 - x0);
            var i = 0;
            if (exclude is null && Vector128.IsHardwareAccelerated)
            {
                // Hardly a pixel is left out, so they are taken over eight at a time, up to the first eight with one that is.
                var least = Vector256.Create(options.ExcludeExactZero ? 0f : -1f);
                for (; i + Vector256<float>.Count <= row.Length; i += Vector256<float>.Count)
                {
                    var eight = Vector256.Create(row[i..]);
                    var size = Vector256.Abs(eight);
                    if ((Vector256.GreaterThan(size, least) & Vector256.LessThan(size, Vector256.Create(float.PositiveInfinity))).ExtractMostSignificantBits() != byte.MaxValue)
                    {
                        break;
                    }
                    eight.CopyTo(cellBuffer[n..]);
                    n += Vector256<float>.Count;
                }
            }
            for (; i < row.Length; i++)
            {
                if (exclude is { } mask && mask[y, x0 + i])
                {
                    continue;
                }

                var v = row[i];
                if (float.IsFinite(v) && !(options.ExcludeExactZero && v == 0f))
                {
                    cellBuffer[n++] = v;
                }
            }
        }

        median = 0f;
        sigma = 0f;
        var minimum = Math.Max(8, options.MinCellFraction * (x1 - x0) * (y1 - y0));
        if (n < minimum)
        {
            return false;
        }

        (median, sigma, var kept) = ClippedMedianAndSigma(cellBuffer[..n], options.ClipSigma, options.ClipIterations, scratch, ref near);
        if (kept < minimum)
        {
            median = 0f;
            sigma = 0f;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Iterated sigma clip about the median: the clipped median, <c>1.4826 x MAD</c> of the clipped set,
    /// and how many samples survived. Permutes <paramref name="values"/>.
    /// </summary>
    /// <remarks>
    /// Every light of a stack has 2,200 such cells of 4,096 pixels, each clipped two to five times. The first median is looked for where the last cell's lay
    /// (<see cref="StatisticsHelper.MedianNear"/>), which says how soon it is found and never what it is, and the rounds are done on the few pixels they can ask for (<see cref="ClipRounds"/>).
    /// </remarks>
    /// <param name="values">The samples, all finite.</param>
    /// <param name="clipSigma">The clip's bound, in sigmas.</param>
    /// <param name="iterations">The most rounds of it.</param>
    /// <param name="scratch">At least <see cref="ClipRounds.Scratch"/> times as long as <paramref name="values"/>.</param>
    /// <param name="near">About what the median and the deviation are before a clip, NaN where nobody knows; what they were, for the next cell.</param>
    internal static (float Median, float Sigma, int Kept) ClippedMedianAndSigma(
        Span<float> values, float clipSigma, int iterations, Span<float> scratch, ref (float Median, float Mad) near)
    {
        var n = values.Length;
        var median = StatisticsHelper.MedianNear(values, near.Median, FromCellToCell * StatisticsHelper.MAD_TO_SD * near.Mad, scratch);
        // The few are sorted out by the last cell's deviation, and this one's is among them unless the two skies differ.
        var few = new ClipRounds(values, median, StatisticsHelper.MAD_TO_SD * near.Mad, scratch);
        if (!few.TryDeviation(n, median, out var mad))
        {
            mad = StatisticsHelper.MadNear(values, median, near.Mad, FromCellToCell, scratch);
            few = default;
        }
        near = (median, mad);
        var sigma = StatisticsHelper.MAD_TO_SD * mad;
        var (lowest, highest, all) = (float.NegativeInfinity, float.PositiveInfinity, n);
        for (var it = 0; it < iterations && sigma > 0f; it++)
        {
            // What a round has taken off stays off.
            (lowest, highest) = (MathF.Max(lowest, median - clipSigma * sigma), MathF.Min(highest, median + clipSigma * sigma));
            if (!few.AreThere)
            {
                few = new ClipRounds(values[..all], median, sigma, scratch);
            }
            var isKnown = few.TryRound(lowest, highest, n, out var m, out var itsMedian, out var itsMad);
            if (!isKnown)
            {
                m = all = KeepWithin(values[..all], lowest, highest);
                few = default;
            }
            if (m == n || m < 3)
            {
                break;
            }

            n = m;
            (median, mad) = isKnown ? (itsMedian, itsMad) : StatisticsHelper.MedianAndMadNear(values[..n], median, mad, FromRoundToRound, scratch);
            sigma = StatisticsHelper.MAD_TO_SD * mad;
        }

        return (median, sigma, n);
    }

    // How far off the last numbers the next ones are looked for, in robust sigmas: the medians of two cells of 4,096 pixels of one sky differ by some 0.03, those of two rounds of a clip by less.
    private const float FromCellToCell = 0.12f;
    private const float FromRoundToRound = 0.05f;

    /// <summary>Moves the values within the bounds to the front, in their order, and says how many they are.</summary>
    private static int KeepWithin(Span<float> values, float lo, float hi)
    {
        var (kept, i) = (0, 0);
        if (Vector128.IsHardwareAccelerated)
        {
            // Nearly all of them stay, so eight are written at a time where all eight do.
            var (least, most) = (Vector256.Create(lo), Vector256.Create(hi));
            for (; i + Vector256<float>.Count <= values.Length; i += Vector256<float>.Count)
            {
                var eight = Vector256.Create<float>(values[i..]);
                var stays = (Vector256.GreaterThanOrEqual(eight, least) & Vector256.LessThanOrEqual(eight, most)).ExtractMostSignificantBits();
                if (stays == byte.MaxValue)
                {
                    eight.CopyTo(values[kept..]);
                    kept += Vector256<float>.Count;
                    continue;
                }
                for (; stays != 0; stays &= stays - 1)
                {
                    values[kept++] = eight[BitOperations.TrailingZeroCount(stays)];
                }
            }
        }
        for (; i < values.Length; i++)
        {
            var v = values[i];
            if (v >= lo && v <= hi)
            {
                values[kept++] = v;
            }
        }
        return kept;
    }

    /// <summary>Cells without an estimate take the mean of their valid 8-neighbours, repeated until every cell has one.</summary>
    private static void FillInvalidCells(float[] mesh, bool[] valid, int cellsX, int cellsY)
    {
        // The mask is the caller's, for the next mesh too, so the fill marks its own copy.
        bool[] state = [.. valid];
        var remaining = 0;
        foreach (var v in state)
        {
            if (!v)
            {
                remaining++;
            }
        }

        if (remaining == state.Length)
        {
            // Nothing measured anywhere: a blank plane. Leave zeros.
            return;
        }

        var next = new bool[state.Length];
        while (remaining > 0)
        {
            Array.Copy(state, next, state.Length);
            var filled = 0;
            for (var cy = 0; cy < cellsY; cy++)
            {
                for (var cx = 0; cx < cellsX; cx++)
                {
                    var idx = cy * cellsX + cx;
                    if (state[idx])
                    {
                        continue;
                    }

                    var sum = 0.0;
                    var count = 0;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var nx = cx + dx;
                            var ny = cy + dy;
                            if (nx < 0 || ny < 0 || nx >= cellsX || ny >= cellsY)
                            {
                                continue;
                            }

                            var nidx = ny * cellsX + nx;
                            if (state[nidx])
                            {
                                sum += mesh[nidx];
                                count++;
                            }
                        }
                    }

                    if (count > 0)
                    {
                        mesh[idx] = (float)(sum / count);
                        next[idx] = true;
                        filled++;
                    }
                }
            }

            if (filled == 0)
            {
                break;
            }

            Array.Copy(next, state, state.Length);
            remaining -= filled;
        }
    }

    /// <summary>An odd-sided median filter over the mesh, edges clamped.</summary>
    private static void MedianFilterMesh(float[] mesh, int cellsX, int cellsY, int size)
    {
        var half = size / 2;
        // The filter writes the mesh it reads, so it reads the cells as they were from a pooled scratch.
        using var scratch = ArrayPoolHelper.Rent<float>(mesh.Length);
        var source = scratch.AsSpan();
        mesh.CopyTo(source);
        Span<float> window = stackalloc float[size * size];
        for (var cy = 0; cy < cellsY; cy++)
        {
            for (var cx = 0; cx < cellsX; cx++)
            {
                var n = 0;
                for (var dy = -half; dy <= half; dy++)
                {
                    var ny = Math.Clamp(cy + dy, 0, cellsY - 1);
                    for (var dx = -half; dx <= half; dx++)
                    {
                        var nx = Math.Clamp(cx + dx, 0, cellsX - 1);
                        window[n++] = source[ny * cellsX + nx];
                    }
                }

                mesh[cy * cellsX + cx] = StatisticsHelper.MedianFast(window[..n]);
            }
        }
    }

    // The median reorders what it reads, and the mesh is the map, so it reads a pooled scratch.
    private static float MedianOf(float[] mesh)
    {
        using var scratch = ArrayPoolHelper.Rent<float>(mesh.Length);
        var copy = scratch.AsSpan();
        mesh.CopyTo(copy);
        return StatisticsHelper.MedianFast(copy);
    }

    // Cell centres sit at (cell + 0.5) * block; between them bilinear, beyond the outermost centres clamped.
    private (int Before, int After, float Between) Along(int at, int cells)
    {
        var f = (at + 0.5f) / BlockSize - 0.5f;
        var before = Math.Clamp((int)MathF.Floor(f), 0, cells - 1);
        return (before, Math.Min(before + 1, cells - 1), Math.Clamp(f - before, 0f, 1f));
    }

    private float Sample(float[] mesh, int x, int y)
    {
        var (cx0, cx1, tx) = Along(x, CellsX);
        var (cy0, cy1, ty) = Along(y, CellsY);
        var top = mesh[cy0 * CellsX + cx0] * (1f - tx) + mesh[cy0 * CellsX + cx1] * tx;
        var bottom = mesh[cy1 * CellsX + cx0] * (1f - tx) + mesh[cy1 * CellsX + cx1] * tx;
        return top * (1f - ty) + bottom * ty;
    }

    /// <summary>
    /// The sky level and RMS along one row, as <see cref="BackgroundAt"/> and <see cref="RmsAt"/> give them
    /// pixel by pixel: what a per-pixel threshold reads, a row at a time, without a full-frame plane of each.
    /// </summary>
    public void FillRow(int y, Span<float> background, Span<float> rms)
    {
        if (background.Length < Width || rms.Length < Width)
        {
            throw new ArgumentException($"row buffers hold {background.Length} and {rms.Length} samples for a {Width} px row");
        }
        FillRow(_background, y, background);
        FillRow(_rms, y, rms);
    }

    /// <summary>
    /// One mesh along one row, the pixels of a stretch side by side: <see cref="Sample"/>'s arithmetic, and its values to the bit. The star search asks for every row of every light, and pixel by pixel, each
    /// finding its four cells again, that took a tenth of the time a stack's lights are measured in (2026-12-30).
    /// </summary>
    private void FillRow(float[] mesh, int y, Span<float> destination)
    {
        var (cy0, cy1, ty) = Along(y, CellsY);
        var above = mesh.AsSpan(cy0 * CellsX, CellsX);
        var below = mesh.AsSpan(cy1 * CellsX, CellsX);
        foreach (var (from, to, left, right) in _stretches)
        {
            var (a, b, c, d) = (above[left], above[right], below[left], below[right]);
            var x = from;
            if (Vector.IsHardwareAccelerated)
            {
                for (; x + Vector<float>.Count <= to; x += Vector<float>.Count)
                {
                    var tx = new Vector<float>(_between, x);
                    var rest = Vector<float>.One - tx;
                    var top = (a * rest) + (b * tx);
                    var bottom = (c * rest) + (d * tx);
                    ((top * (1f - ty)) + (bottom * ty)).CopyTo(destination[x..]);
                }
            }
            for (; x < to; x++)
            {
                var tx = _between[x];
                var top = a * (1f - tx) + b * tx;
                var bottom = c * (1f - tx) + d * tx;
                destination[x] = top * (1f - ty) + bottom * ty;
            }
        }
    }

    private void Fill(float[] mesh, Span<float> destination)
    {
        if (destination.Length != Width * Height)
        {
            throw new ArgumentException($"destination has {destination.Length} samples for {Width}x{Height}", nameof(destination));
        }

        for (var y = 0; y < Height; y++)
        {
            FillRow(mesh, y, destination.Slice(y * Width, Width));
        }
    }
}
