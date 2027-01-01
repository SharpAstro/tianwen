using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// One worker's columns of a stack, as many side by side as the processor has lanes: sorted, clipped, averaged and asked for their standard error together. Each comes out as if it were alone, to the bit:
/// clipped as its rejector clips it (<see cref="LinearFitClipRejector"/>, <see cref="SigmaClipRejector"/>), with the mean of what is kept and the error that <see cref="StandardErrorPlane.Of"/> says.
/// </summary>
/// <remarks>
/// <para>
/// <b>Everything is read off the sorted column</b>, and a fixed list of comparisons sorts many of them at once (<see cref="SortingNetwork"/>). Sorted, a middle value is looked up, what a clip by sigmas keeps is
/// one stretch, and the deviations from the middle are two sorted lists end to end. Which frame a value came from is not asked: the mean and the counts do not depend on it.
/// </para>
/// <para>
/// <b>The mean is summed in double</b>, in which a column's values add up without rounding: they would have to lie some million times apart. So it is the same whatever the number of lanes and the order
/// of the frames.
/// </para>
/// <para>
/// A sample that is not there counts as the highest, so those that are there come first. In <see cref="Fit"/> the places left out are filled with the highest and the lowest value in turn, and what
/// is left has its middle where a full column has it, for all lanes alike.
/// </para>
/// </remarks>
internal sealed class ColumnLanes : IDisposable
{
    /// <summary>What the workers of one integration share.</summary>
    internal sealed class Plan
    {
        // More frames than this ask for long lists of comparisons, and no stack of deep-sky photos has them.
        private const int MostFrames = 4096;

        private Plan(int frames, float low, float high, int rounds, bool fits)
        {
            (Frames, Low, High, Rounds, Fits) = (frames, low, high, rounds, fits);
            Sorts = Spread(SortingNetwork.Whole(frames));
            FindsTheMiddle = fits ? Spread(SortingNetwork.For(frames, (frames / 2) - 1, frames / 2)) : [];
            ErrorPerDeviation = new double[frames + 1];
            for (var n = 2; n <= frames; n++)
            {
                ErrorPerDeviation[n] = 1.4826 * StandardErrorPlane.MadBiasCorrection(n);
            }
            // The columns that are filled at once take some 64 KB: near the processor, and long enough for it to foresee what each frame is asked for next.
            Part = Math.Clamp(16384 / frames, 64, 512) / Vector<float>.Count * Vector<float>.Count;
        }

        public int Frames { get; }

        public float Low { get; }

        public float High { get; }

        public int Rounds { get; }

        /// <summary>Whether a line is fitted to the sorted column (<see cref="LinearFitClipRejector"/>), or its middle and the deviation from it are asked.</summary>
        public bool Fits { get; }

        /// <summary>How many columns are filled at once, a multiple of the lanes.</summary>
        public int Part { get; }

        /// <summary>The comparisons that sort a column, as places in a block of cells.</summary>
        public (int Low, int High)[] Sorts { get; }

        /// <summary>Those that put the two middle places right.</summary>
        public (int Low, int High)[] FindsTheMiddle { get; }

        /// <summary>For each number of samples, the standard deviation that a median absolute deviation of one stands for.</summary>
        public double[] ErrorPerDeviation { get; }

        /// <summary>Null where the columns have to go one by one: by a rejector or a combiner that is not known here.</summary>
        public static Plan? For(IPixelRejector? rejector, IPixelCombiner combiner, int frames) => combiner is MeanCombiner && frames is >= 2 and <= MostFrames
            ? rejector switch
            {
                LinearFitClipRejector r => new Plan(frames, r.LowSigma, r.HighSigma, r.MaxIterations, fits: true),
                SigmaClipRejector r => new Plan(frames, r.LowSigma, r.HighSigma, r.MaxIterations, fits: false),
                // Values that are pulled in at so many sigmas leave the middle and the deviation from it where they were, and those are all that is asked of them.
                WinsorizedSigmaClipRejector r when MathF.Min(r.LowSigma, r.HighSigma) >= WinsorizedSigmaClipRejector.LeastThatIsASigmaClip => new Plan(frames, r.LowSigma, r.HighSigma, r.MaxIterations, fits: false),
                _ => null,
            }
            : null;

        private static (int Low, int High)[] Spread((int Low, int High)[] pairs) => Array.ConvertAll(pairs, static pair => (pair.Low * Vector<float>.Count, pair.High * Vector<float>.Count));
    }

    private readonly Plan _plan;
    private readonly FrameDrift? _drift;
    private readonly float[] _cells;     // [block of columns][frame][lane]
    private readonly float[] _line;      // one frame's samples of the part
    private readonly float[] _levels;    // of each column of the part, what the frames' drifts come to there
    private readonly int[] _finite;      // how many samples each has
    private readonly int[] _leftOut;     // how many of them were left out before the clip
    private readonly float[] _off;       // [frame][lane], how far each value stands off the line, and
    private readonly float[] _distance;  // the same without its sign
    private readonly int[] _keep;        // [frame][lane], all bits where a value is kept

    public ColumnLanes(Plan plan, FrameDrift? drift)
    {
        (_plan, _drift) = (plan, drift);
        var block = plan.Frames * Vector<float>.Count;
        _cells = ArrayPool<float>.Shared.Rent(plan.Frames * plan.Part);
        _line = ArrayPool<float>.Shared.Rent(plan.Part);
        _levels = ArrayPool<float>.Shared.Rent(plan.Part);
        _finite = ArrayPool<int>.Shared.Rent(plan.Part);
        _leftOut = ArrayPool<int>.Shared.Rent(plan.Part);
        _off = ArrayPool<float>.Shared.Rent(block);
        _distance = ArrayPool<float>.Shared.Rent(block);
        _keep = ArrayPool<int>.Shared.Rent(block);
    }

    public void Dispose()
    {
        foreach (var rented in new[] { _cells, _line, _levels, _off, _distance })
        {
            ArrayPool<float>.Shared.Return(rented);
        }
        foreach (var rented in new[] { _finite, _leftOut, _keep })
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Every column of one row. <paramref name="rejected"/> and <paramref name="coverage"/> are added to, <paramref name="master"/> and <paramref name="standardError"/> written. Returns how many samples were
    /// rejected.
    /// </summary>
    public long Row<TSource>(in TSource source, int channel, int row, ReadOnlySpan<float> min, ReadOnlySpan<float> scale, ReadOnlySpan<float> driftRow,
        Span<float> master, Span<float> rejected, Span<float> coverage, Span<float> standardError)
        where TSource : struct, IColumnSamples, allows ref struct
    {
        var rejections = 0L;
        for (var first = 0; first < master.Length; first += _plan.Part)
        {
            var count = Math.Min(_plan.Part, master.Length - first);
            Fill(source, channel, row, first, count, min, scale, driftRow);
            for (var x = 0; x < count; x += Vector<float>.Count)
            {
                var lanes = Math.Min(Vector<float>.Count, count - x);
                rejections += Combine(x, master.Slice(first + x, lanes), rejected.Slice(first + x, lanes), coverage.Slice(first + x, lanes), standardError.Slice(first + x, lanes));
            }
        }
        return rejections;
    }

    /// <summary>The samples of <paramref name="count"/> columns, normalised and levelled, those not there and those left out NaN.</summary>
    private void Fill<TSource>(in TSource source, int channel, int row, int first, int count, ReadOnlySpan<float> min, ReadOnlySpan<float> scale, ReadOnlySpan<float> driftRow)
        where TSource : struct, IColumnSamples, allows ref struct
    {
        var lanes = Vector<float>.Count;
        var blocks = (count + lanes - 1) / lanes;
        var finite = _finite.AsSpan(0, blocks * lanes);
        var leftOut = _leftOut.AsSpan(0, blocks * lanes);
        var levels = _levels.AsSpan(0, blocks * lanes);
        finite.Clear();
        leftOut.Clear();
        levels.Clear();
        var line = _line.AsSpan(0, blocks * lanes);
        // Beyond the picture's last column there is nothing.
        line[count..].Fill(float.NaN);
        for (var f = 0; f < _plan.Frames; f++)
        {
            Take(source.Row(f, row).Slice(first, count), line, finite, min.IsEmpty ? 0f : min[f], min.IsEmpty ? 1f : scale[f], normalise: !min.IsEmpty);
            _drift?.TakeOff(line[..count], driftRow, f, first);
            for (var block = 0; block < blocks; block++)
            {
                line.Slice(block * lanes, lanes).CopyTo(_cells.AsSpan(((block * _plan.Frames) + f) * lanes, lanes));
            }
        }
        if (_drift is null)
        {
            return;
        }
        _drift.Levels(driftRow, first, levels[..count]);
        if (_drift.LeavesSomeOut)
        {
            LeaveOut(_drift, channel, row, first, leftOut[..count]);
        }
    }

    private static void Take(ReadOnlySpan<float> samples, Span<float> line, Span<int> finite, float floor, float factor, bool normalise)
    {
        ref var from = ref MemoryMarshal.GetReference(samples);
        ref var to = ref MemoryMarshal.GetReference(line);
        ref var counts = ref MemoryMarshal.GetReference(finite);
        var (floors, factors) = (new Vector<float>(floor), new Vector<float>(factor));
        var x = 0;
        for (; x <= samples.Length - Vector<float>.Count; x += Vector<float>.Count)
        {
            var v = Vector.LoadUnsafe(ref from, (nuint)x);
            (Vector.LoadUnsafe(ref counts, (nuint)x) - Vector.Equals(v, v)).StoreUnsafe(ref counts, (nuint)x);
            (normalise ? (v - floors) * factors : v).StoreUnsafe(ref to, (nuint)x);
        }
        for (; x < samples.Length; x++)
        {
            finite[x] += float.IsNaN(samples[x]) ? 0 : 1;
            line[x] = normalise ? (samples[x] - floor) * factor : samples[x];
        }
    }

    // Where a frame has something in front of its sky, which is seldom: a column at a time.
    private void LeaveOut(FrameDrift drift, int channel, int row, int first, Span<int> leftOut)
    {
        var lanes = Vector<float>.Count;
        var column = _off.AsSpan(0, _plan.Frames);
        for (var x = 0; x < leftOut.Length; x++)
        {
            if (!drift.LeavesOut(channel, first + x, row))
            {
                continue;
            }
            var cells = _cells.AsSpan((x / lanes * _plan.Frames * lanes) + (x % lanes));
            for (var f = 0; f < column.Length; f++)
            {
                column[f] = cells[f * lanes];
            }
            leftOut[x] = drift.LeaveOut(column, channel, first + x, row);
            for (var f = 0; f < column.Length; f++)
            {
                cells[f * lanes] = column[f];
            }
        }
    }

    /// <summary>One block of columns, from <paramref name="x"/> of the part on.</summary>
    private int Combine(int x, Span<float> master, Span<float> rejected, Span<float> coverage, Span<float> standardError)
    {
        var lanes = Vector<float>.Count;
        var cells = _cells.AsSpan(x * _plan.Frames, _plan.Frames * lanes);
        var there = Gather(cells);
        Exchange(cells, _plan.Sorts);

        Span<float> errors = stackalloc float[lanes];
        Vector<int> kept;
        if (_plan.Fits)
        {
            kept = Fit(cells, there);
            for (var lane = 0; lane < errors.Length; lane++)
            {
                var n = there[lane];
                errors[lane] = n < 2 ? float.NaN : ErrorOf(Deviation(cells[lane..], 0, n, Middle(cells[lane..], 0, n)), n, kept[lane]);
            }
        }
        else
        {
            Span<int> from = stackalloc int[lanes];
            Span<int> to = stackalloc int[lanes];
            for (var lane = 0; lane < errors.Length; lane++)
            {
                var column = cells[lane..];
                var n = there[lane];
                var (middle, deviation) = n == 0 ? (0f, 0f) : MiddleAndDeviation(column, 0, n);
                (from[lane], to[lane]) = Clip(column, n, middle, deviation);
                errors[lane] = n < 2 ? float.NaN : ErrorOf(deviation, n, to[lane] - from[lane]);
            }
            var (first, end) = (new Vector<int>(from), new Vector<int>(to));
            kept = end - first;
            for (var p = 0; p < _plan.Frames; p++)
            {
                var place = new Vector<int>(p);
                (Vector.GreaterThanOrEqual(place, first) & Vector.LessThan(place, end)).CopyTo(_keep, p * lanes);
            }
        }

        // No level where no frame has a sample: that column combines to 0, by which a master says that it has no data there.
        var finite = new Vector<int>(_finite, x);
        var means = Vector.ConditionalSelect(Vector.GreaterThan(kept, Vector<int>.Zero), Mean(cells, kept), Vector<float>.Zero)
            + Vector.ConditionalSelect(Vector.GreaterThan(finite, Vector<int>.Zero), new Vector<float>(_levels, x), Vector<float>.Zero);
        var gone = there - kept + new Vector<int>(_leftOut, x);
        var rejections = 0;
        for (var lane = 0; lane < master.Length; lane++)
        {
            master[lane] = means[lane];
            standardError[lane] = errors[lane];
            coverage[lane] += finite[lane];
            rejected[lane] += gone[lane] / (float)_plan.Frames;
            rejections += gone[lane];
        }
        return rejections;
    }

    /// <summary>Puts what is not there above all else, and counts what is.</summary>
    private static Vector<int> Gather(Span<float> cells)
    {
        ref var first = ref MemoryMarshal.GetReference(cells);
        var (there, nothing) = (Vector<int>.Zero, new Vector<float>(float.PositiveInfinity));
        for (var at = 0; at < cells.Length; at += Vector<float>.Count)
        {
            var v = Vector.LoadUnsafe(ref first, (nuint)at);
            var isThere = Vector.Equals(v, v);
            there -= isThere;
            Vector.ConditionalSelect(isThere, v, nothing).StoreUnsafe(ref first, (nuint)at);
        }
        return there;
    }

    private static void Exchange(Span<float> cells, (int Low, int High)[] pairs)
    {
        ref var first = ref MemoryMarshal.GetReference(cells);
        foreach (var (low, high) in pairs)
        {
            var one = Vector.LoadUnsafe(ref first, (nuint)low);
            var other = Vector.LoadUnsafe(ref first, (nuint)high);
            Vector.MinNative(one, other).StoreUnsafe(ref first, (nuint)low);
            Vector.MaxNative(one, other).StoreUnsafe(ref first, (nuint)high);
        }
    }

    /// <summary>
    /// What <see cref="LinearFitClipRejector.Reject"/> keeps of each column, marked in <see cref="_keep"/>; returns how many. A line through the sorted values against their ranks, and nothing further off it than so
    /// many times the usual distance, until that leaves out no more.
    /// </summary>
    private Vector<int> Fit(ReadOnlySpan<float> cells, Vector<int> there)
    {
        var lanes = Vector<float>.Count;
        ref var values = ref MemoryMarshal.GetReference(cells);
        ref var keep = ref MemoryMarshal.GetArrayDataReference(_keep);
        ref var off = ref MemoryMarshal.GetArrayDataReference(_off);
        ref var distance = ref MemoryMarshal.GetArrayDataReference(_distance);
        for (var p = 0; p < _plan.Frames; p++)
        {
            Vector.LessThan(new Vector<int>(p), there).StoreUnsafe(ref keep, (nuint)(p * lanes));
        }

        var least = new Vector<int>(LinearFitClipRejector.MinSamples);
        var (kept, goesOn) = (there, Vector.GreaterThanOrEqual(there, least));
        for (var round = 0; round < _plan.Rounds && Vector.LessThanAny(goesOn, Vector<int>.Zero); round++)
        {
            var rank = Vector<float>.Zero;
            var (sum0, sum1, byRank0, byRank1) = (Vector<double>.Zero, Vector<double>.Zero, Vector<double>.Zero, Vector<double>.Zero);
            for (var at = 0; at < cells.Length; at += lanes)
            {
                var isKept = Vector.AsVectorSingle(Vector.LoadUnsafe(ref keep, (nuint)at));
                Vector.Widen(Vector.LoadUnsafe(ref values, (nuint)at) & isKept, out var v0, out var v1);
                Vector.Widen(rank, out var r0, out var r1);
                sum0 += v0;
                sum1 += v1;
                byRank0 += r0 * v0;
                byRank1 += r1 * v1;
                rank += Vector<float>.One & isKept;
            }
            Vector.Widen(rank, out var n0, out var n1);
            var (slope0, start0) = Line(n0, sum0, byRank0);
            var (slope1, start1) = Line(n1, sum1, byRank1);

            rank = Vector<float>.Zero;
            var fill = new Vector<float>(float.PositiveInfinity);
            for (var at = 0; at < cells.Length; at += lanes)
            {
                var isKept = Vector.LoadUnsafe(ref keep, (nuint)at);
                Vector.Widen(rank, out var r0, out var r1);
                var stands = Vector.LoadUnsafe(ref values, (nuint)at) - Vector.Narrow((slope0 * r0) + start0, (slope1 * r1) + start1);
                stands.StoreUnsafe(ref off, (nuint)at);
                Vector.ConditionalSelect(isKept, Vector.Abs(stands), fill).StoreUnsafe(ref distance, (nuint)at);
                fill = Vector.ConditionalSelect(isKept, fill, -fill);
                rank += Vector<float>.One & Vector.AsVectorSingle(isKept);
            }
            Exchange(_distance.AsSpan(0, cells.Length), _plan.FindsTheMiddle);
            var lower = Vector.LoadUnsafe(ref distance, (nuint)(((_plan.Frames / 2) - 1) * lanes));
            var upper = Vector.LoadUnsafe(ref distance, (nuint)(_plan.Frames / 2 * lanes));
            // Of an odd number the one middle value stands at the upper place where the frames are odd too, and else at the lower.
            var isEven = Vector.Equals(kept & Vector<int>.One, Vector<int>.Zero);
            var usual = Vector.ConditionalSelect(isEven, (lower + upper) * 0.5f, (_plan.Frames & 1) == 1 ? upper : lower);
            goesOn &= Vector.GreaterThan(usual, Vector<float>.Zero);

            var sigma = StatisticsHelper.MAD_TO_SD * usual;
            var (lowest, highest) = (-_plan.Low * sigma, _plan.High * sigma);
            var gone = Vector<int>.Zero;
            for (var at = 0; at < cells.Length; at += lanes)
            {
                var isKept = Vector.LoadUnsafe(ref keep, (nuint)at);
                var stands = Vector.LoadUnsafe(ref off, (nuint)at);
                var goes = (Vector.LessThan(stands, lowest) | Vector.GreaterThan(stands, highest)) & isKept & goesOn;
                gone += goes;
                Vector.AndNot(isKept, goes).StoreUnsafe(ref keep, (nuint)at);
            }
            kept += gone;
            goesOn &= Vector.LessThan(gone, Vector<int>.Zero) & Vector.GreaterThanOrEqual(kept, least);
        }
        return kept;

        // The sums of the ranks 0 to n - 1 and of their squares need no loop.
        static (Vector<double> Slope, Vector<double> Start) Line(Vector<double> n, Vector<double> sum, Vector<double> byRank)
        {
            var ranks = n * (n - Vector<double>.One) / new Vector<double>(2.0);
            var squares = n * (n - Vector<double>.One) * ((n * 2.0) - Vector<double>.One) / new Vector<double>(6.0);
            var slope = ((n * byRank) - (ranks * sum)) / ((n * squares) - (ranks * ranks));
            return (slope, (sum - (slope * ranks)) / n);
        }
    }

    /// <summary>The stretch of a sorted column of <paramref name="n"/> values that <see cref="SigmaClipRejector.Reject"/> keeps, from its <paramref name="middle"/> and the <paramref name="deviation"/> from it.</summary>
    private (int From, int To) Clip(ReadOnlySpan<float> column, int n, float middle, float deviation)
    {
        var (from, to) = (0, n);
        for (var round = 0; round < _plan.Rounds && to - from >= 3 && deviation > 0f; round++)
        {
            var sigma = 1.4826f * deviation;
            var (lowest, highest) = (middle - (_plan.Low * sigma), middle + (_plan.High * sigma));
            var (first, end) = (from, to);
            while (first < end && column[first * Vector<float>.Count] < lowest)
            {
                first++;
            }
            while (end > first && column[(end - 1) * Vector<float>.Count] > highest)
            {
                end--;
            }
            if (first == from && end == to)
            {
                break;
            }
            (from, to) = (first, end);
            (middle, deviation) = MiddleAndDeviation(column, from, to - from);
        }
        return (from, to);
    }

    /// <summary><see cref="StandardErrorPlane.Of"/>, from the median absolute deviation of all <paramref name="n"/> samples and how many of them were kept.</summary>
    private float ErrorOf(float deviation, int n, int kept) => kept < 2 ? float.NaN : (float)(_plan.ErrorPerDeviation[n] * deviation / Math.Sqrt(kept));

    private static (float Middle, float Deviation) MiddleAndDeviation(ReadOnlySpan<float> column, int from, int n)
    {
        var middle = Middle(column, from, n);
        return (middle, Deviation(column, from, n, middle));
    }

    /// <summary>The middle of <paramref name="n"/> sorted values from place <paramref name="from"/> on, or halfway between the two middle ones.</summary>
    private static float Middle(ReadOnlySpan<float> column, int from, int n)
    {
        var upper = column[(from + (n / 2)) * Vector<float>.Count];
        return (n & 1) == 1 ? upper : (column[(from + (n / 2) - 1) * Vector<float>.Count] + upper) * 0.5f;
    }

    /// <summary>The middle of their distances to the <paramref name="middle"/>. The nearest so many of a sorted list stand side by side, so only where they begin is looked for.</summary>
    private static float Deviation(ReadOnlySpan<float> column, int from, int n, float middle)
    {
        var lanes = Vector<float>.Count;
        var others = n / 2;
        var (first, last) = (from, from + n - 1 - others);
        while (first < last)
        {
            var at = (first + last) >>> 1;
            if (middle - column[at * lanes] > column[(at + others + 1) * lanes] - middle)
            {
                first = at + 1;
            }
            else
            {
                last = at;
            }
        }
        var (below, above) = (middle - column[first * lanes], column[(first + others) * lanes] - middle);
        var furthest = MathF.Max(below, above);
        if ((n & 1) == 1)
        {
            return furthest;
        }
        var next = below > above ? MathF.Max(middle - column[(first + 1) * lanes], above) : MathF.Max(below, column[(first + others - 1) * lanes] - middle);
        return (next + furthest) * 0.5f;
    }

    /// <summary>The mean of the values marked in <see cref="_keep"/>, of which each column has so many; not a number where it has none.</summary>
    private Vector<float> Mean(ReadOnlySpan<float> cells, Vector<int> kept)
    {
        ref var values = ref MemoryMarshal.GetReference(cells);
        ref var keep = ref MemoryMarshal.GetArrayDataReference(_keep);
        var (sum0, sum1) = (Vector<double>.Zero, Vector<double>.Zero);
        for (var at = 0; at < cells.Length; at += Vector<float>.Count)
        {
            Vector.Widen(Vector.LoadUnsafe(ref values, (nuint)at) & Vector.AsVectorSingle(Vector.LoadUnsafe(ref keep, (nuint)at)), out var v0, out var v1);
            sum0 += v0;
            sum1 += v1;
        }
        Vector.Widen(Vector.ConvertToSingle(kept), out var n0, out var n1);
        return Vector.Narrow(sum0 / n0, sum1 / n1);
    }
}
