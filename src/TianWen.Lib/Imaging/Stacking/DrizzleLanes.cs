using System.Numerics;
using System.Runtime.CompilerServices;
using static System.Numerics.Vector;
using Lanes = System.Numerics.Vector<float>;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The arithmetic of <see cref="DrizzleMath"/> for as many photosites at once as the processor takes, a lane each. A yes or no is a lane of all ones or of zeros.
/// </summary>
/// <remarks>
/// <b>A second writing of the same functions, and the sums are the same to the bit only while each does the same operations in the same order</b> (<c>DrizzleLanesTests</c> hold them together).
/// What is one there is one here; the names differ only in their first letter.
/// </remarks>
internal static class DrizzleLanes
{
    /// <summary>Whether this processor has lanes that a deposit can use: four or eight, which is what <see cref="EverySecond"/> can lay out.</summary>
    public static bool AreThere => IsHardwareAccelerated && Lanes.Count is 4 or 8;

    /// <summary>The columns of a frame that they take at once, for photosites of one colour stand in every second one.</summary>
    public static int Columns => 2 * Lanes.Count;

    /// <summary>0, 2, 4 and so on: how far each of them stands from the first.</summary>
    public static Lanes EverySecondOne => Lanes.Indices * 2f;

    /// <inheritdoc cref="DrizzleMath.placed"/>
    /// <remarks>On one axis. <paramref name="down"/> is <c>product(perY, y)</c>, the same for a whole row.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes Placed(Lanes x, float perX, float down, float offset) => (x * perX) + new Lanes(down) + new Lanes(offset);

    /// <inheritdoc cref="DrizzleMath.shifted"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes Shifted(Lanes p, float delta, float less) => p + (new Lanes(delta) - (p * less));

    /// <inheritdoc cref="DrizzleMath.covered"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes Covered(Lanes lo, Lanes hi, Lanes cell) => MinNative(hi, cell + new Lanes(0.5f)) - MaxNative(lo, cell - new Lanes(0.5f));

    /// <inheritdoc cref="DrizzleMath.firstCell"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes FirstCell(Lanes lo) => Floor(lo + new Lanes(0.5f));

    /// <inheritdoc cref="DrizzleMath.lastCell"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes LastCell(Lanes hi) => Ceiling(hi - new Lanes(0.5f));

    /// <inheritdoc cref="DrizzleMath.amongBlocks"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes AmongBlocks(Lanes p, float blocksPerPixel, float blocks)
        => MinNative(MaxNative((p + new Lanes(0.5f)) * blocksPerPixel, Lanes.Zero), new Lanes(blocks)) - new Lanes(0.5f);

    /// <inheritdoc cref="DrizzleMath.blockBefore"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes BlockBefore(Lanes among, float blocks) => MinNative(MaxNative(Floor(among), Lanes.Zero), new Lanes(float.MaxNative(blocks - 2f, 0f)));

    /// <inheritdoc cref="DrizzleMath.between"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes Between(Lanes first, Lanes right, Lanes below, Lanes belowRight, Lanes across, Lanes down)
    {
        var top = first + (across * (right - first));
        var bottom = below + (across * (belowRight - below));
        return top + (down * (bottom - top));
    }

    /// <inheritdoc cref="DrizzleMath.keeps"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes Keeps(Lanes value, Lanes area, Lanes sum, Lanes weight, Lanes squares, Lanes slope, float lowSigma, float highSigma, float minOthers, float slopeScale)
    {
        var others = weight - area;
        var weighted = value * area;
        var otherSum = sum - weighted;
        var otherSquares = squares - (value * weighted);
        var spread = (otherSquares * others) - (otherSum * otherSum);
        var off = (value * others) - otherSum;
        var allowed = slopeScale * slope * others;
        var over = off - allowed;
        var under = -off - allowed;
        var notTooHigh = NotOver(over, Lanes.Zero) | NotOver(over * over, highSigma * highSigma * spread);
        var notTooLow = NotOver(under, Lanes.Zero) | NotOver(under * under, lowSigma * lowSigma * spread);
        return AsVectorSingle(LessThan(others, new Lanes(minOthers))) | NotOver(spread, Lanes.Zero) | (notTooHigh & notTooLow);
    }

    /// <summary>Where <paramref name="a"/> is at most <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes NotOver(Lanes a, Lanes b) => AsVectorSingle(LessThanOrEqual(a, b));

    /// <summary>Where <paramref name="a"/> is more than <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Lanes Over(Lanes a, Lanes b) => AsVectorSingle(GreaterThan(a, b));

    /// <summary>Whether it is so in no lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Nowhere(Lanes so) => EqualsAll(AsVectorInt32(so), Vector<int>.Zero);

    /// <summary>In how many lanes it is so.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Count(Lanes so) => -Sum(AsVectorInt32(so));
}
