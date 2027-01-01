using System;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Where the drizzle deposit loop puts the contributions of ONE colour. A struct so the JIT
/// specialises <see cref="DrizzleKernel"/>'s loop per sink with no virtual call per deposit.
/// </summary>
/// <remarks>
/// A colour's planes are all as wide as each other, so one number says a cell in every one of them. Each is held as one span: a two-dimensional array works its index out again and checks it twice
/// for every plane, and a clipped deposit reads or writes nine.
/// </remarks>
internal interface IDropSink
{
    /// <summary>How many cells a row of the planes has.</summary>
    int Width { get; }

    /// <summary>Adds <paramref name="value"/> over <paramref name="area"/> to <paramref name="cell"/>, counted row by row from the planes' first. The drop's middle lies
    /// <paramref name="across"/> and <paramref name="down"/> from the cell's.</summary>
    void Add(int cell, float value, float area, float across, float down);

    /// <summary>The same for as many cells side by side as there are lanes, from <paramref name="cell"/> on, to those that are <paramref name="touched"/>.</summary>
    void Add(int cell, Vector<float> value, Vector<float> area, Vector<float> across, Vector<float> down, Vector<float> touched);
}

/// <summary>The cells of a plane one after the other, row by row, and as many of them at once as there are lanes.</summary>
internal static class PlaneCells
{
    /// <summary>All of <paramref name="plane"/> from its row <paramref name="firstRow"/> on. Every plane of a sink goes through here, so that none is of another width.</summary>
    public static Span<float> Of(float[,] plane, int width, int firstRow = 0) => plane.GetLength(1) == width
        ? MemoryMarshal.CreateSpan(ref plane[0, 0], plane.Length)[(firstRow * width)..]
        : throw new ArgumentException($"A plane of a drizzle is {plane.GetLength(1)} cells wide, and the others of its colour {width}.", nameof(plane));

    /// <summary>As many cells as there are lanes, from <paramref name="cell"/> on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<float> From(ReadOnlySpan<float> cells, int cell) => Vector.LoadUnsafe(ref MemoryMarshal.GetReference(cells.Slice(cell, Vector<float>.Count)));

    /// <summary>Adds <paramref name="more"/> to them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Add(Span<float> cells, int cell, Vector<float> more)
    {
        ref var first = ref MemoryMarshal.GetReference(cells.Slice(cell, Vector<float>.Count));
        (Vector.LoadUnsafe(ref first) + more).StoreUnsafe(ref first);
    }
}

/// <summary>The plain drizzle deposit: flux += value x area, weight += area, and where it lies into <paramref name="places"/>, if anybody asks.</summary>
internal readonly ref struct FluxWeightSink(float[][,] flux, float[][,] weight, DrizzlePlaces? places, int channel) : IDropSink
{
    private readonly Span<float> _flux = PlaneCells.Of(flux[channel], flux[channel].GetLength(1));
    private readonly Span<float> _weight = PlaneCells.Of(weight[channel], flux[channel].GetLength(1));
    private readonly Span<float> _across = places is null ? default : PlaneCells.Of(places.Across[channel], flux[channel].GetLength(1));
    private readonly Span<float> _down = places is null ? default : PlaneCells.Of(places.Down[channel], flux[channel].GetLength(1));

    /// <inheritdoc/>
    public int Width { get; } = flux[channel].GetLength(1);

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int cell, float value, float area, float across, float down)
    {
        _flux[cell] += value * area;
        _weight[cell] += area;
        if (!_across.IsEmpty)
        {
            _across[cell] += area * across;
            _down[cell] += area * down;
        }
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int cell, Vector<float> value, Vector<float> area, Vector<float> across, Vector<float> down, Vector<float> touched)
    {
        PlaneCells.Add(_flux, cell, value * area & touched);
        PlaneCells.Add(_weight, cell, area & touched);
        if (!_across.IsEmpty)
        {
            PlaneCells.Add(_across, cell, area * across & touched);
            PlaneCells.Add(_down, cell, area * down & touched);
        }
    }
}

/// <summary>The statistics pass: the plain deposit plus the area-weighted sum of squares.</summary>
internal readonly ref struct MomentsSink(DrizzleMoments moments, int channel) : IDropSink
{
    private readonly Span<float> _sum = PlaneCells.Of(moments.Sum[channel], moments.Width);
    private readonly Span<float> _weight = PlaneCells.Of(moments.Weight[channel], moments.Width);
    private readonly Span<float> _squares = PlaneCells.Of(moments.Squares[channel], moments.Width);

    /// <inheritdoc/>
    public int Width { get; } = moments.Width;

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int cell, float value, float area, float across, float down)
    {
        var weighted = value * area;
        _sum[cell] += weighted;
        _weight[cell] += area;
        _squares[cell] += value * weighted;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int cell, Vector<float> value, Vector<float> area, Vector<float> across, Vector<float> down, Vector<float> touched)
    {
        var weighted = value * area;
        PlaneCells.Add(_sum, cell, weighted & touched);
        PlaneCells.Add(_weight, cell, area & touched);
        PlaneCells.Add(_squares, cell, value * weighted & touched);
    }
}

/// <summary>The clipped deposit: deposits a contribution only if <see cref="DrizzleClip.Keeps(float, float, float, float, float, float)"/> it.
/// <paramref name="counts"/> is [rejected, total], a one-element-each array so the struct can count.
/// A cell is counted in the deposit's own rows; the moments may carry halo rows above them
/// (<see cref="DrizzleMoments.RowOffset"/>). <paramref name="others"/> is what the frames but the one that is deposited gave a cell
/// and its neighbours, where it is judged by those (<see cref="DrizzleClip.WithNeighbours"/>); null where it is judged by <paramref name="moments"/>.</summary>
internal readonly ref struct ClippedSink(
    DrizzleMoments moments, DrizzleClip clip, DrizzleMoments? others, float[][,] flux, float[][,] weight, Span<long> counts, DrizzleScatter? scatter, DrizzlePlaces? places, int channel) : IDropSink
{
    private readonly DrizzleClip _clip = clip;
    private readonly Span<long> _counts = counts;
    // What a contribution is judged by, and whether it is in there itself and has to be taken off first.
    private readonly bool _isInThem = others is null;
    private readonly ReadOnlySpan<float> _sum = PlaneCells.Of((others ?? moments).Sum[channel], moments.Width, moments.RowOffset);
    private readonly ReadOnlySpan<float> _cellWeight = PlaneCells.Of((others ?? moments).Weight[channel], moments.Width, moments.RowOffset);
    private readonly ReadOnlySpan<float> _squares = PlaneCells.Of((others ?? moments).Squares[channel], moments.Width, moments.RowOffset);
    private readonly ReadOnlySpan<float> _slope = PlaneCells.Of((others ?? moments).Slope[channel], moments.Width, moments.RowOffset);
    private readonly Span<float> _flux = PlaneCells.Of(flux[channel], moments.Width);
    private readonly Span<float> _weight = PlaneCells.Of(weight[channel], moments.Width);
    // The mean of all samples, which every deviation of a cell is taken from; empty, as the three planes after them, where no standard error is asked for.
    private readonly ReadOnlySpan<float> _allSum = scatter is null ? default : PlaneCells.Of(moments.Sum[channel], moments.Width, moments.RowOffset);
    private readonly ReadOnlySpan<float> _allWeight = scatter is null ? default : PlaneCells.Of(moments.Weight[channel], moments.Width, moments.RowOffset);
    private readonly Span<float> _areaSquares = scatter is null ? default : PlaneCells.Of(scatter.AreaSquares[channel], moments.Width);
    private readonly Span<float> _centredSums = scatter is null ? default : PlaneCells.Of(scatter.CentredSums[channel], moments.Width);
    private readonly Span<float> _centredSquares = scatter is null ? default : PlaneCells.Of(scatter.CentredSquares[channel], moments.Width);
    // Where what stays comes from; empty where nobody asks.
    private readonly Span<float> _across = places is null ? default : PlaneCells.Of(places.Across[channel], moments.Width);
    private readonly Span<float> _down = places is null ? default : PlaneCells.Of(places.Down[channel], moments.Width);

    /// <inheritdoc/>
    public int Width { get; } = moments.Width;

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int cell, float value, float area, float across, float down)
    {
        _counts[1]++;
        if (!_clip.Keeps(value, _isInThem ? area : 0f, _sum[cell], _cellWeight[cell], _squares[cell], _slope[cell]))
        {
            _counts[0]++;
            return;
        }

        _flux[cell] += value * area;
        _weight[cell] += area;
        if (!_across.IsEmpty)
        {
            _across[cell] += area * across;
            _down[cell] += area * down;
        }
        if (!_areaSquares.IsEmpty)
        {
            // Centred on the all-sample mean from the statistics pass, so the square stays small where the
            // values are ADU-sized and a float does not cancel (DrizzleScatter).
            var d = value - (_allSum[cell] / _allWeight[cell]);
            _areaSquares[cell] += area * area;
            _centredSums[cell] += area * d;
            _centredSquares[cell] += area * d * d;
        }
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int cell, Vector<float> value, Vector<float> area, Vector<float> across, Vector<float> down, Vector<float> touched)
    {
        var kept = touched & _clip.Keeps(value, _isInThem ? area : Vector<float>.Zero, PlaneCells.From(_sum, cell), PlaneCells.From(_cellWeight, cell), PlaneCells.From(_squares, cell),
            PlaneCells.From(_slope, cell));
        var judged = DrizzleLanes.Count(touched);
        _counts[1] += judged;
        _counts[0] += judged - DrizzleLanes.Count(kept);

        PlaneCells.Add(_flux, cell, value * area & kept);
        PlaneCells.Add(_weight, cell, area & kept);
        if (!_across.IsEmpty)
        {
            PlaneCells.Add(_across, cell, area * across & kept);
            PlaneCells.Add(_down, cell, area * down & kept);
        }
        if (!_areaSquares.IsEmpty)
        {
            // A cell that no photo reached divides by nothing here, and what comes of it is not kept.
            var d = value - (PlaneCells.From(_allSum, cell) / PlaneCells.From(_allWeight, cell));
            PlaneCells.Add(_areaSquares, cell, area * area & kept);
            PlaneCells.Add(_centredSums, cell, area * d & kept);
            PlaneCells.Add(_centredSquares, cell, area * d * d & kept);
        }
    }
}

/// <summary>
/// E16c step 2: per cell and channel, what the clipped deposit needs beyond flux and weight to give the master's
/// STANDARD ERROR (<see cref="StandardErrorPlane"/>): the kept deposits' summed area squared, and their area-weighted
/// squared deviation from the cell's all-sample mean (<see cref="DrizzleMoments"/>). With the kept flux and weight that
/// is the kept deposits' area-weighted variance and effective count, and so the error of their weighted mean.
/// </summary>
/// <remarks>
/// <para><b>Centred, so a float holds it.</b> A bake deposits ADU-sized values, whose squares are the difference of two
/// numbers near 1e7 where the variance is near 1e2, which a float holds to a part in ten thousand: enough to judge a sample by, too little for an error.
/// Deviations from a mean already in hand are small, so their squares accumulate in float without cancelling, and so do
/// the deviations themselves (<see cref="CentredSums"/>), the cross term the formula also needs.</para>
/// <para><b>What the sky did during the night is not in it</b>, though interleaved halves cancel it and a scatter read about nothing
/// would hold it (E16c S4's pilot over-read the half pairs 5 to 12 percent): every frame is levelled place by place before it is
/// deposited (<see cref="LocalSky"/>). Before #2815 the frames kept that drift, it was taken out of this scatter alone, and what a
/// cell's own mix of frames made of it was in the master, where it is a stripe, and in this error as noise.</para>
/// <para><b>The kept deposits' own scatter is safe here, where it was not for a pixel column</b>: the drizzle clip
/// decides each deposit once, leave-one-out against the statistics pass, so it cannot tighten on a cell until its
/// survivors cluster, which is what failed the survivors' scatter under an iterated clip.</para>
/// </remarks>
internal sealed class DrizzleScatter
{
    public float[][,] AreaSquares { get; }

    public float[][,] CentredSums { get; }

    public float[][,] CentredSquares { get; }

    /// <summary>Canvas planes per channel a scatter adds to a clipped drizzle: area squared, deviation, and its square.</summary>
    internal const int PlanesPerChannel = 3;

    public DrizzleScatter(int channels, int height, int width)
    {
        AreaSquares = new float[channels][,];
        CentredSums = new float[channels][,];
        CentredSquares = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            AreaSquares[c] = new float[height, width];
            CentredSums[c] = new float[height, width];
            CentredSquares[c] = new float[height, width];
        }
    }

    /// <summary>
    /// The standard error of each cell's weighted mean, times <paramref name="scale"/> (the master's own unit factor),
    /// from the KEPT <paramref name="weight"/> (before it is divided into the master) and this scatter's own sums. NaN where
    /// a cell kept nothing or under two effective deposits.
    /// </summary>
    public float[][,] StandardError(float[][,] weight, float scale)
    {
        var channels = weight.Length;
        var result = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var h = weight[c].GetLength(0);
            var w = weight[c].GetLength(1);
            var plane = new float[h, w];
            var (wt, aa, ds, dd) = (weight[c], AreaSquares[c], CentredSums[c], CentredSquares[c]);
            Parallel.For(0, h, y =>
            {
                for (var x = 0; x < w; x++)
                {
                    double sw = wt[y, x];
                    double saa = aa[y, x];
                    if (sw <= 0 || saa <= 0)
                    {
                        plane[y, x] = float.NaN;
                        continue;
                    }
                    var effective = sw * sw / saa;
                    var denominator = sw - (saa / sw);
                    if (effective < 2.0 - 1e-9 || denominator <= 0)
                    {
                        plane[y, x] = float.NaN;
                        continue;
                    }
                    double sd = ds[y, x];
                    var variance = Math.Max(0.0, (dd[y, x] - (sd * sd / sw)) / denominator) / effective;
                    plane[y, x] = (float)(Math.Sqrt(variance) * scale);
                }
            });
            result[c] = plane;
        }
        return result;
    }
}

/// <summary>
/// Per-cell, per-channel running sums over EVERY sample a rejecting drizzle deposits: area-weighted
/// value, area, and area-weighted value squared. From them the clipped pass reads a cell's mean and
/// spread, and, by subtracting one sample's own terms, the mean and spread of every OTHER sample.
/// </summary>
/// <remarks>
/// Indexed like the flux and weight planes the statistics pass fills (<c>[channel][y - yStart,
/// x - xStart]</c>), so a strip-local drizzle keeps strip-local moments. A strip's moments also cover
/// one HALO row above and below it wherever the canvas has one (<see cref="RowOffset"/> of them
/// above), so the slope at the strip's edge rows reads the same neighbours it would on the full
/// canvas. Two more planes per channel than a plain drizzle, since <see cref="Sum"/> and
/// <see cref="Weight"/> are the flux and weight the plain deposit would have accumulated anyway.
/// <para>That is what the statistics pass leaves, and <see cref="MakeReady"/> makes of it what the clipped pass judges by. For few frames that is each cell's sums with its eight neighbours'
/// (<see cref="DrizzleClip.WithNeighbours"/>), less those of the frame that is judged: a second set (<see cref="Others"/>), made anew for each frame of what the frame gave
/// (<see cref="StartFrame"/>, the statistics pass's deposit of it, <see cref="TakeFrom"/>).</para>
/// </remarks>
internal sealed class DrizzleMoments
{
    public float[][,] Sum { get; }

    public float[][,] Weight { get; }

    public float[][,] Squares { get; }

    /// <summary>Per cell, the largest step in cell mean to any of its four neighbours, filled by
    /// <see cref="ComputeSlope"/> once the statistics pass is complete. Where a cell is judged by <see cref="Others"/> it is theirs, frame by frame, in the same planes.</summary>
    public float[][,] Slope { get; }

    /// <summary>What each cell got by itself: <see cref="Weight"/>, but where that holds the neighbours' too (<see cref="MakeReady"/>).</summary>
    private readonly float[][,] _weightAlone;

    /// <summary>Halo rows above the rows the clipped deposit covers.</summary>
    public int RowOffset { get; }

    /// <summary>The cells in a row of each plane.</summary>
    public int Width { get; }

    public DrizzleMoments(int channels, int height, int width, int rowOffset = 0) : this(channels, height, width, rowOffset, new float[channels][,])
    {
        for (var c = 0; c < channels; c++)
        {
            Slope[c] = new float[height, width];
        }
    }

    private DrizzleMoments(int channels, int height, int width, int rowOffset, float[][,] slope)
    {
        RowOffset = rowOffset;
        Width = width;
        Sum = new float[channels][,];
        Weight = new float[channels][,];
        Squares = new float[channels][,];
        Slope = slope;
        _weightAlone = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            Sum[c] = new float[height, width];
            _weightAlone[c] = Weight[c] = new float[height, width];
            Squares[c] = new float[height, width];
        }
    }

    /// <summary>Room for what all frames but one gave each cell and its eight neighbours.</summary>
    public DrizzleMoments Others() => new(Sum.Length, Sum[0].GetLength(0), Width, RowOffset, Slope);

    /// <summary>Empties the sums, for the next frame's.</summary>
    public void StartFrame()
    {
        float[][][,] planes = [Sum, Weight, Squares];
        Parallel.For(0, planes.Length * Sum.Length, i => Array.Clear(planes[i / Sum.Length][i % Sum.Length]));
    }

    /// <summary>
    /// Makes of what one frame gave each cell what the others gave the cell and its eight neighbours, <paramref name="all"/> being what all of them did (<see cref="MakeReady"/>), and the
    /// <see cref="Slope"/> of that. Where the others gave hardly anything it says nothing.
    /// </summary>
    public void TakeFrom(DrizzleMoments all)
    {
        AddNeighbours();
        for (var c = 0; c < Sum.Length; c++)
        {
            var channel = c;
            Parallel.For(0, Sum[c].GetLength(0), y => TakeRowFrom(all, channel, y));
        }
        ComputeSlope();
    }

    private void TakeRowFrom(DrizzleMoments all, int channel, int y)
    {
        // Of so little of a photosite's light a float keeps no mean, the frame's own taken off it.
        const float LeastToSayAnything = 0.1f;
        var sum = MemoryMarshal.CreateSpan(ref Sum[channel][y, 0], Width);
        var weight = MemoryMarshal.CreateSpan(ref Weight[channel][y, 0], Width);
        var squares = MemoryMarshal.CreateSpan(ref Squares[channel][y, 0], Width);
        ReadOnlySpan<float> allSum = MemoryMarshal.CreateReadOnlySpan(ref all.Sum[channel][y, 0], Width);
        ReadOnlySpan<float> allWeight = MemoryMarshal.CreateReadOnlySpan(ref all.Weight[channel][y, 0], Width);
        ReadOnlySpan<float> allSquares = MemoryMarshal.CreateReadOnlySpan(ref all.Squares[channel][y, 0], Width);
        var x = 0;
        for (; x <= Width - Vector<float>.Count; x += Vector<float>.Count)
        {
            var others = PlaneCells.From(allWeight, x) - PlaneCells.From(weight, x);
            var says = Vector.AsVectorSingle(Vector.GreaterThanOrEqual(others, new Vector<float>(LeastToSayAnything)));
            (others & says).CopyTo(weight[x..]);
            (PlaneCells.From(allSum, x) - PlaneCells.From(sum, x) & says).CopyTo(sum[x..]);
            (DrizzleClip.OthersSquares(PlaneCells.From(allSquares, x), PlaneCells.From(squares, x)) & says).CopyTo(squares[x..]);
        }
        for (; x < Width; x++)
        {
            var others = allWeight[x] - weight[x];
            var says = others >= LeastToSayAnything;
            weight[x] = says ? others : 0f;
            sum[x] = says ? allSum[x] - sum[x] : 0f;
            squares[x] = says ? DrizzleClip.OthersSquares(allSquares[x], squares[x]) : 0f;
        }
    }

    /// <summary>
    /// Once the statistics pass is complete: makes of the sums what <paramref name="clip"/> judges by, a cell's own with their <see cref="Slope"/>, or its and its eight neighbours', which
    /// <see cref="Others"/> are then taken from (<see cref="DrizzleClip.WithNeighbours"/>). A strip's outermost halo row lacks the row beyond it, so it carries two there
    /// (<see cref="DrizzleClip.HaloRows"/>): its own rows are then as on the full canvas, to the bit.
    /// </summary>
    public void MakeReady(in DrizzleClip clip)
    {
        if (!clip.WithNeighbours)
        {
            ComputeSlope();
            return;
        }
        for (var c = 0; c < Weight.Length; c++)
        {
            Weight[c] = _weightAlone[c].Copy();
        }
        AddNeighbours();
    }

    /// <summary>Adds to every cell's sums those of its eight neighbours, of as many as there are.</summary>
    private void AddNeighbours()
    {
        using var scratch = ScratchMemory.Rent<float>(Sum[0].Length);
        for (var c = 0; c < Sum.Length; c++)
        {
            AddNeighbours(Sum[c], scratch.AsMemory());
            AddNeighbours(Weight[c], scratch.AsMemory());
            AddNeighbours(Squares[c], scratch.AsMemory());
        }
    }

    private static void AddNeighbours(float[,] plane, Memory<float> scratch)
    {
        var (h, w) = (plane.GetLength(0), plane.GetLength(1));
        Parallel.For(0, h, y =>
        {
            var row = MemoryMarshal.CreateReadOnlySpan(ref plane[y, 0], w);
            var across = scratch.Span.Slice(y * w, w);
            row.CopyTo(across);
            TensorPrimitives.Add(row[..^1], across[1..], across[1..]);
            TensorPrimitives.Add(across[..^1], row[1..], across[..^1]);
        });
        Parallel.For(0, h, y =>
        {
            var across = scratch.Span;
            var row = MemoryMarshal.CreateSpan(ref plane[y, 0], w);
            across.Slice(y * w, w).CopyTo(row);
            if (y > 0)
            {
                TensorPrimitives.Add(across.Slice((y - 1) * w, w), row, row);
            }
            if (y < h - 1)
            {
                TensorPrimitives.Add(row, across.Slice((y + 1) * w, w), row);
            }
        });
    }

    /// <summary>
    /// Gives the cells that the clipped deposit left empty what this pass summed there, in the <paramref name="flux"/> and <paramref name="weight"/> of the rows it covers, the first of which is the
    /// canvas's row <paramref name="firstRow"/>: those cells where <paramref name="blocked"/> leaves a frame out for what stands before its sky. At the canvas's edge such frames may be the only ones
    /// that reach a cell, and without them it would be a hole.
    /// </summary>
    /// <remarks>
    /// Not the others. A cell of few frames may have nothing but an outlier (<see cref="DrizzleClip.WithNeighbours"/>), and is a hole rather than that. Where the sums hold the neighbours' too the cell
    /// gets their mean, at the weight of its own.
    /// </remarks>
    public void FillEmpty(float[][,] flux, float[][,] weight, SkyClip blocked, int firstRow)
    {
        for (var c = 0; c < flux.Length; c++)
        {
            var channel = c;
            var (kept, area, sum, all, alone) = (flux[c], weight[c], Sum[c], Weight[c], _weightAlone[c]);
            Parallel.For(0, kept.GetLength(0), y =>
            {
                for (var x = 0; x < kept.GetLength(1); x++)
                {
                    if (!(area[y, x] > 0f) && alone[y + RowOffset, x] is > 0f and var got && blocked.LeavesOutBeside(channel, x, y + firstRow))
                    {
                        (kept[y, x], area[y, x]) = (sum[y + RowOffset, x] * (got / all[y + RowOffset, x]), got);
                    }
                }
            });
        }
    }

    /// <summary>
    /// Fill <see cref="Slope"/> from the finished sums: for each covered cell, the largest absolute
    /// difference between its mean and a covered neighbour's (left, right, up, down). A cell with no
    /// covered neighbour gets zero, which is no allowance at all.
    /// </summary>
    /// <remarks>
    /// Rows in parallel (each reads its neighbours' sums and writes only its own slope row) and columns
    /// in SIMD lanes. Every lane does what the scalar edge loop does, with the same float divisions,
    /// absolute differences and maxima, and an uncovered cell keeps whatever it held, so the plane is
    /// bit-identical to the scalar one. A maximum is exact, so the order the neighbours are taken in
    /// cannot change it.
    /// </remarks>
    public void ComputeSlope()
    {
        for (var c = 0; c < Sum.Length; c++)
        {
            var sum = Sum[c];
            var weight = Weight[c];
            var slope = Slope[c];
            var h = sum.GetLength(0);
            Parallel.For(0, h, y => SlopeRow(sum, weight, slope, y));
        }
    }

    private static void SlopeRow(float[,] sum, float[,] weight, float[,] slope, int y)
    {
        var h = sum.GetLength(0);
        var w = sum.GetLength(1);
        var x = 0;

        // Interior columns in lanes: every lane there has both a left and a right neighbour.
        if (Vector.IsHardwareAccelerated && w >= Vector<float>.Count + 2)
        {
            var lanes = Vector<float>.Count;
            ref var s0 = ref sum[y, 0];
            ref var w0 = ref weight[y, 0];
            ref var out0 = ref slope[y, 0];
            var hasUp = y > 0;
            var hasDown = y < h - 1;
            ref var sUp = ref hasUp ? ref sum[y - 1, 0] : ref s0;
            ref var wUp = ref hasUp ? ref weight[y - 1, 0] : ref w0;
            ref var sDown = ref hasDown ? ref sum[y + 1, 0] : ref s0;
            ref var wDown = ref hasDown ? ref weight[y + 1, 0] : ref w0;
            var zero = Vector<float>.Zero;
            x = 1;
            for (; x <= w - 1 - lanes; x += lanes)
            {
                var i = (nuint)x;
                var wc = Vector.LoadUnsafe(ref w0, i);
                var m = Vector.LoadUnsafe(ref s0, i) / wc;
                var acc = zero;
                acc = Neighbour(acc, m, Vector.LoadUnsafe(ref s0, i - 1), Vector.LoadUnsafe(ref w0, i - 1));
                acc = Neighbour(acc, m, Vector.LoadUnsafe(ref s0, i + 1), Vector.LoadUnsafe(ref w0, i + 1));
                if (hasUp)
                {
                    acc = Neighbour(acc, m, Vector.LoadUnsafe(ref sUp, i), Vector.LoadUnsafe(ref wUp, i));
                }

                if (hasDown)
                {
                    acc = Neighbour(acc, m, Vector.LoadUnsafe(ref sDown, i), Vector.LoadUnsafe(ref wDown, i));
                }

                var covered = Vector.GreaterThan(wc, zero);
                Vector.ConditionalSelect(covered, acc, Vector.LoadUnsafe(ref out0, i)).StoreUnsafe(ref out0, i);
            }

            // The first column, left of the lanes.
            ScalarSlope(sum, weight, slope, 0, y, w, h);
        }

        for (; x < w; x++)
        {
            ScalarSlope(sum, weight, slope, x, y, w, h);
        }

        static Vector<float> Neighbour(Vector<float> acc, Vector<float> m, Vector<float> neighbourSum, Vector<float> neighbourWeight)
        {
            var step = Vector.Abs((neighbourSum / neighbourWeight) - m);
            var take = Vector.GreaterThan(neighbourWeight, Vector<float>.Zero);
            return Vector.ConditionalSelect(take, Vector.Max(acc, step), acc);
        }
    }

    private static void ScalarSlope(float[,] sum, float[,] weight, float[,] slope, int x, int y, int w, int h)
    {
        var wc = weight[y, x];
        if (wc <= 0f)
        {
            return;
        }

        var m = sum[y, x] / wc;
        var s = 0f;
        if (x > 0 && weight[y, x - 1] > 0f)
        {
            s = MathF.Max(s, MathF.Abs(sum[y, x - 1] / weight[y, x - 1] - m));
        }

        if (x < w - 1 && weight[y, x + 1] > 0f)
        {
            s = MathF.Max(s, MathF.Abs(sum[y, x + 1] / weight[y, x + 1] - m));
        }

        if (y > 0 && weight[y - 1, x] > 0f)
        {
            s = MathF.Max(s, MathF.Abs(sum[y - 1, x] / weight[y - 1, x] - m));
        }

        if (y < h - 1 && weight[y + 1, x] > 0f)
        {
            s = MathF.Max(s, MathF.Abs(sum[y + 1, x] / weight[y + 1, x] - m));
        }

        slope[y, x] = s;
    }
}

/// <summary>
/// The per-sample outlier test a rejecting drizzle applies: a sample is dropped from a cell when it
/// lies more than <see cref="LowSigma"/> below or <see cref="HighSigma"/> above the mean of the
/// OTHER samples in that cell, in units of their spread.
/// </summary>
/// <remarks>
/// <para><b>Why the sample is left out of its own test.</b> A trail sample inflates the very spread
/// it is judged against. With n samples in a cell and one outlier, the classical z-score of that
/// outlier can never exceed (n - 1) / sqrt(n), whatever its brightness: about 4.6 for a red or blue
/// cell of a 91-frame session (a quarter of the photosites each, ~23 samples), which never clears
/// the stack's own high sigma of 5. So the airplane (frame 00027) and the satellite (00049) that
/// reached the Omega Cen master (2024-02-16, ASI533MC) would have survived even a naive per-cell
/// clip, had the drizzle clipped at all. Removing the sample's own terms from the sums is exact,
/// costs three subtractions, and gives the leave-one-out mean and spread of the rest.</para>
/// <para><b>A sample may also deviate by the cell's local SLOPE</b>, scaled by
/// <see cref="SlopeScale"/>, beyond the sigma band. A drizzle deposits a photosite's value as it is,
/// not interpolated, so near a star what a cell receives depends on where inside the photosite the
/// star fell in each frame. That spread is skewed (the few frames whose photosite caught the centre
/// are its tail), and a sigma test calls the tail an outlier: without the allowance the clip took a
/// median 0.75% of every faint star's flux on the Omega Cen master and none of a bright one's, whose
/// own spread covers it. A deviation that comes from WHERE a sample was taken scales with the local
/// gradient, which is the term astrodrizzle's cosmic-ray test adds for the same reason
/// (<c>driz_cr_scale</c>). A trail has no slope in the mean it is judged against (it is one frame in
/// ~90), so it is still clipped, except where it crosses something steep, like a star core.</para>
/// <para><b>The scale is measured, on that master</b> (91 subs, 22,271 stars off the trails, against
/// the same subs drizzled with no clip): median faint-star flux lost 0.75% at 0, 0.19% at 1 and 0.05%
/// at 2, while the light removed along the airplane and the satellite held at 5.93, 5.88 and 5.86 sky
/// sigma, and the clean-sky rejection rate fell from 0.109% (at 1) to 0.057%. Past 2 the stars have
/// nothing left to give back and every step shelters a little more trail over a star.</para>
/// <para><b>The thresholds are the stack's own</b>, from the rejector the pipeline already built for
/// the session (<see cref="From"/>), so a drizzled master and a debayered one reject at the same
/// sigma. A cell whose other samples weigh less than <see cref="MinOtherWeight"/> is not judged at
/// all: two or three samples have no spread worth testing against.</para>
/// <para><b>Under <see cref="LeastForACellAlone"/> frames a cell is judged together with its eight neighbours</b> (<see cref="WithNeighbours"/>), by the sums of all nine. Red and blue have a quarter of the
/// photosites, so of 8 frames a cell gets 2: under the four others it takes to be judged alone, and every cosmic ray stayed. The nine share a sky, and what a star makes of them is what
/// the slope allows for. Measured on drawn frames of the noise, the stars and the cosmic rays of an ASI533MC, dithered by 3 px, in red: of 10,000 cells of the picture a cosmic ray stayed, by
/// more than 5 times the master's noise, in 24 (5 frames), 33 (8), 41 (12), 28 (18) and 10 (24) where a cell is judged alone, and in 0.2, 0.3, 0.3, 0.6 and 0.5 with the neighbours; no star lost
/// more than 0.1 % of its light. At 33 frames it is 0.9 against 1.7, so from 30 on a cell is judged alone, as it always was.</para>
/// <para><b>There a sample is judged by the other FRAMES</b>, not only by the other samples. Of a trail one frame gives nine cells two or three samples, and each of them hid behind the
/// others: of a satellite 2.5 px wide and 100 times as high as a frame's noise 7.7 times the master's noise was left with 5 frames, 5.3 with 6 and 2.8 with 8, and by the others' sums 0.0. Their slope is
/// theirs too. With the trail in it, it allowed for the trail's own flanks, and of those a line was left on either side, 1.7 times the master's noise with 5 frames and 0.9 with 8, where now it is
/// 0.2 at the most. A trail 9 px wide goes as well, and one that burnt the sensor out.</para>
/// <para><b>The test itself is <see cref="DrizzleMath.keeps"/></b>, in float and without a division or a root, so that a graphics card can repeat it to the bit. It was in double, with both,
/// until December 2026, which made it slower and no better: the sums that either reads are floats, and held against sums in double both are wrong equally often
/// (<c>DrizzleMathTests</c>).</para>
/// </remarks>
internal readonly record struct DrizzleClip(
    float LowSigma,
    float HighSigma,
    float MinOtherWeight = DrizzleClip.DefaultMinOtherWeight,
    float SlopeScale = DrizzleClip.DefaultSlopeScale)
{
    /// <summary>Other samples' total weight below which a cell is deposited unjudged.</summary>
    public const float DefaultMinOtherWeight = 4f;

    /// <summary>Multiples of the local slope a sample may deviate by beyond the sigma band; measured,
    /// see the remarks.</summary>
    public const float DefaultSlopeScale = 2f;

    /// <summary>From how many frames on every cell is judged by what it got itself; see the remarks.</summary>
    public const int LeastForACellAlone = 30;

    /// <summary><see cref="MinOtherWeight"/> where a cell is judged with its neighbours: one other frame gives nine cells of red or blue four photosites at the most and those of green five, so it takes two.</summary>
    private const float LeastOthersAround = 6f;

    /// <summary>What a float cannot tell of the sum of squares that another is taken off, of that sum: four of its last digits, for it was rounded once for every sample.</summary>
    private const float LostInASum = 4f / (1 << 23);

    /// <summary>Whether a cell is judged by its own sums and its eight neighbours' together (<see cref="DrizzleMoments.MakeReady"/>).</summary>
    public bool WithNeighbours { get; init; }

    /// <summary>
    /// The other frames' sum of squares: <paramref name="all"/> less <paramref name="itsFrames"/>, and as much more as may have been lost in the first. Of a burnt-out trail over a quiet sky hardly a digit of the
    /// others' is left in it, the others then seem to have no spread, and by those nothing is judged: without this a quarter of such a trail's samples stayed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float OthersSquares(float all, float itsFrames) => MathF.Max(all - itsFrames, 0f) + (all * LostInASum);

    /// <summary>The same in every lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<float> OthersSquares(Vector<float> all, Vector<float> itsFrames) => Vector.Max(all - itsFrames, Vector<float>.Zero) + (all * new Vector<float>(LostInASum));

    /// <summary>How many rows beyond its own a strip's moments need, for its cells to be judged as on the full canvas.</summary>
    public int HaloRows => WithNeighbours ? 2 : 1;

    /// <summary>
    /// The clip that matches <paramref name="rejector"/>'s thresholds (<see cref="PixelRejection.SigmasOf"/>) for <paramref name="frames"/> frames, or null for none
    /// (no rejector, which the pipeline hands over below five frames).
    /// </summary>
    public static DrizzleClip? From(IPixelRejector? rejector, int frames)
    {
        if (rejector is null)
        {
            return null;
        }
        var (low, high) = PixelRejection.SigmasOf(rejector);
        return frames < LeastForACellAlone ? new DrizzleClip(low, high, LeastOthersAround) { WithNeighbours = true } : new DrizzleClip(low, high);
    }

    /// <summary>
    /// Whether a contribution of <paramref name="value"/> at <paramref name="area"/> survives against
    /// a cell whose running sums, INCLUDING this contribution, are <paramref name="sum"/>,
    /// <paramref name="weight"/> and <paramref name="squares"/>, and whose local slope is
    /// <paramref name="slope"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Keeps(float value, float area, float sum, float weight, float squares, float slope)
        => DrizzleMath.keeps(value, area, sum, weight, squares, slope, LowSigma, HighSigma, MinOtherWeight, SlopeScale);

    /// <summary>The same for as many contributions, each to a cell of its own, as there are lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector<float> Keeps(Vector<float> value, Vector<float> area, Vector<float> sum, Vector<float> weight, Vector<float> squares, Vector<float> slope)
        => DrizzleLanes.Keeps(value, area, sum, weight, squares, slope, LowSigma, HighSigma, MinOtherWeight, SlopeScale);
}
