using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Stat;

/// <summary>
/// The rounds of a sigma clip over one set of values, done on the few of them that a round can ask for: those about the median, those about as far from it as the deviation, and the outermost.
/// </summary>
/// <remarks>
/// <para>A round takes some values off the two ends and asks for the median and the median deviation of what is left. Both move by little, so of all the others only their number matters: how many lie below the
/// middle ones, and how many nearer to the median than those beside it. One way through the values sorts out the few, and every round after it is done on these.</para>
/// <para>What a round comes to is what it comes to over all the values, to the bit. Where one that it asks for could lie among the others it says so, and the caller goes over all of them.</para>
/// </remarks>
internal readonly ref struct ClipRounds
{
    // In sigmas from a centre that lies a little under the first median, for the stars in a piece of sky raise it and a clip takes them out: the middle ones lie within the first, those beside from the second to the
    // third, and the outermost past the last.
    private const float Under = 0.14f, Middle = 0.18f, Inner = 0.36f, Outer = 0.86f, Outmost = 2.1f;

    private readonly Span<float> _middle;
    private readonly Span<float> _beside;
    private readonly Span<float> _outmost;
    private readonly Span<float> _work;
    private readonly float _centre;
    private readonly float _sigma;
    // By how much a limit can be missed by rounding: one lies so much farther out, or in, where that is the safe side.
    private readonly float _slack;
    private readonly int _all;
    private readonly int _belowMiddle;
    private readonly int _withinBeside;

    /// <summary>Whether the few were sorted out; false for the default.</summary>
    public bool AreThere { get; }

    /// <summary>How much longer than the values the scratch of <see cref="Of"/> has to be.</summary>
    public const int Scratch = 4;

    /// <summary>Sorts out the few.</summary>
    /// <param name="values">The values, all finite; left as they are.</param>
    /// <param name="median">Their median.</param>
    /// <param name="sigma">About their robust sigma. Nothing is there where that is no number, or not over 0.</param>
    /// <param name="scratch">At least <see cref="Scratch"/> times as long as <paramref name="values"/>: the few are kept in it.</param>
    public ClipRounds(ReadOnlySpan<float> values, float median, float sigma, Span<float> scratch)
    {
        if (!(sigma > 0f) || !float.IsFinite(sigma) || !Vector128.IsHardwareAccelerated)
        {
            return;
        }
        (_centre, _sigma, _all, AreThere) = (median - (Under * sigma), sigma, values.Length, true);
        _slack = 1e-6f * (MathF.Abs(_centre) + sigma);

        // All of the few together first, a half of the values or so.
        _work = scratch[..values.Length];
        ref var room = ref MemoryMarshal.GetReference(_work);
        ref var together = ref MemoryMarshal.GetReference(StatisticsHelper.Together);
        var centre = Vector128.Create(_centre);
        var (middle, inner, outer, outmost) = (Vector128.Create(Middle * sigma), Vector128.Create(Inner * sigma), Vector128.Create(Outer * sigma), Vector128.Create(Outmost * sigma));
        var (below, within) = (Vector128<int>.Zero, Vector128<int>.Zero);
        var (few, i) = (0, 0);
        for (; i + Vector128<float>.Count <= values.Length; i += Vector128<float>.Count)
        {
            var four = Vector128.Create(values[i..]);
            var off = four - centre;
            var far = Vector128.Abs(off);
            below -= Vector128.LessThan(off, -middle).AsInt32();
            within -= Vector128.LessThan(far, inner).AsInt32();
            var asked = Vector128.LessThanOrEqual(far, middle) | (Vector128.GreaterThanOrEqual(far, inner) & Vector128.LessThanOrEqual(far, outer)) | Vector128.GreaterThanOrEqual(far, outmost);
            few += Put(four, asked, ref room, few, ref together);
        }
        (_belowMiddle, _withinBeside) = (Vector128.Sum(below), Vector128.Sum(within));
        for (; i < values.Length; i++)
        {
            var off = values[i] - _centre;
            var far = MathF.Abs(off);
            _belowMiddle += off < -(Middle * sigma) ? 1 : 0;
            _withinBeside += far < Inner * sigma ? 1 : 0;
            if (far <= Middle * sigma || (far >= Inner * sigma && far <= Outer * sigma) || far >= Outmost * sigma)
            {
                _work[few++] = values[i];
            }
        }

        // Then each kind by itself.
        _middle = scratch.Slice(values.Length, few);
        _beside = scratch.Slice(values.Length + few, few);
        _outmost = scratch.Slice(values.Length + (2 * few), few);
        var (countMiddle, countBeside, countOutmost) = (0, 0, 0);
        for (i = 0; i + Vector128<float>.Count <= few; i += Vector128<float>.Count)
        {
            var four = Vector128.Create<float>(_work[i..]);
            var far = Vector128.Abs(four - centre);
            countMiddle += Put(four, Vector128.LessThanOrEqual(far, middle), ref MemoryMarshal.GetReference(_middle), countMiddle, ref together);
            countBeside += Put(four, Vector128.GreaterThanOrEqual(far, inner) & Vector128.LessThanOrEqual(far, outer), ref MemoryMarshal.GetReference(_beside), countBeside, ref together);
            countOutmost += Put(four, Vector128.GreaterThanOrEqual(far, outmost), ref MemoryMarshal.GetReference(_outmost), countOutmost, ref together);
        }
        for (; i < few; i++)
        {
            var far = MathF.Abs(_work[i] - _centre);
            if (far <= Middle * sigma)
            {
                _middle[countMiddle++] = _work[i];
            }
            else if (far <= Outer * sigma)
            {
                _beside[countBeside++] = _work[i];
            }
            else
            {
                _outmost[countOutmost++] = _work[i];
            }
        }
        _middle = _middle[..countMiddle];
        _beside = _beside[..countBeside];
        _outmost = _outmost[..countOutmost];

        // Those of four that are asked for, side by side from a place on; how many they are. All four are written, and the next ones over those that were not asked for.
        static int Put(Vector128<float> four, Vector128<float> asked, ref float to, int at, ref byte together)
        {
            var hits = asked.ExtractMostSignificantBits();
            Vector128.ShuffleNative(four.AsByte(), Vector128.LoadUnsafe(ref together, hits * 16)).AsSingle().StoreUnsafe(ref to, (nuint)at);
            return BitOperations.PopCount(hits);
        }
    }

    /// <summary>
    /// A round: how many values lie from <paramref name="lowest"/> to <paramref name="highest"/>, and unless that is as many as there were, or fewer than three, their median and median deviation.
    /// </summary>
    /// <param name="lowest">The lower limit, of this round and those before it.</param>
    /// <param name="highest">The upper one.</param>
    /// <param name="were">How many values the round before left.</param>
    /// <param name="kept">How many this one leaves.</param>
    /// <param name="median">Their median.</param>
    /// <param name="mad">And the median of how far from it they lie.</param>
    /// <returns>False where the few cannot tell.</returns>
    public bool TryRound(float lowest, float highest, int were, out int kept, out float median, out float mad)
    {
        (kept, median, mad) = (0, float.NaN, float.NaN);
        if (!AreThere || lowest > _centre - (Outmost * _sigma) - _slack || highest < _centre + (Outmost * _sigma) + _slack)
        {
            return false;
        }
        var (low, high) = (Vector128<int>.Zero, Vector128<int>.Zero);
        var i = 0;
        for (; i + Vector128<float>.Count <= _outmost.Length; i += Vector128<float>.Count)
        {
            var four = Vector128.Create<float>(_outmost[i..]);
            low -= Vector128.LessThan(four, Vector128.Create(lowest)).AsInt32();
            high -= Vector128.GreaterThan(four, Vector128.Create(highest)).AsInt32();
        }
        var (tooLow, tooHigh) = (Vector128.Sum(low), Vector128.Sum(high));
        for (; i < _outmost.Length; i++)
        {
            tooLow += _outmost[i] < lowest ? 1 : 0;
            tooHigh += _outmost[i] > highest ? 1 : 0;
        }
        kept = _all - tooLow - tooHigh;
        if (kept == were || kept < 3)
        {
            return true;
        }
        var rank = tooLow + (kept / 2) - _belowMiddle;
        if (rank < 1 || rank >= _middle.Length)
        {
            return false;
        }
        var (before, at) = StatisticsHelper.OfRank(_middle, rank, _centre - (Middle * _sigma) - _slack, _centre + (Middle * _sigma) + _slack);
        median = (kept & 1) == 0 ? (before + at) * 0.5f : at;
        return TryDeviation(kept, median, out mad);
    }

    /// <summary>
    /// The median of how far from <paramref name="median"/> the values lie that a round left. False where one of the others could be it: those within the ones beside lie nearer for certain only if it is not too far
    /// from the centre, and so do those outside of them lie farther.
    /// </summary>
    /// <param name="kept">How many they are; those that were taken off lie farther than any of the ones beside.</param>
    /// <param name="median">Their median.</param>
    /// <param name="mad">The median deviation.</param>
    public bool TryDeviation(int kept, float median, out float mad)
    {
        mad = float.NaN;
        var rank = (kept / 2) - _withinBeside;
        if (!AreThere || rank < 1 || rank >= _beside.Length)
        {
            return false;
        }
        var off = MathF.Abs(_centre - median);
        var deviations = _work[.._beside.Length];
        StatisticsHelper.Deviations(_beside, median, deviations);
        var (before, at) = StatisticsHelper.OfRank(deviations, rank, MathF.Max(0f, (Inner * _sigma) - off - _slack), (Outer * _sigma) + off + _slack);
        var isEven = (kept & 1) == 0;
        if ((isEven ? before : at) < (Inner * _sigma) + off + _slack || at > (Outer * _sigma) - off - _slack)
        {
            return false;
        }
        mad = isEven ? (before + at) * 0.5f : at;
        return true;
    }
}
