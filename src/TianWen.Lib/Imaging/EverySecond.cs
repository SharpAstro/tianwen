using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace TianWen.Lib.Imaging;

/// <summary>A mosaic's photosites of one place in its pattern stand in every second column: of values in a row, those at even places or those at odd ones, side by side.</summary>
internal static class EverySecond
{
    /// <summary>Of eight values in two halves, the first, the third, the fifth and the seventh.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Even(Vector128<float> first, Vector128<float> second)
        => AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipEven(first, second)
            : Sse.IsSupported ? Sse.Shuffle(first, second, 0b10_00_10_00)
            : Vector128.Create(first[0], first[2], second[0], second[2]);

    /// <summary>Of eight values in two halves, the second, the fourth, the sixth and the eighth.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Odd(Vector128<float> first, Vector128<float> second)
        => AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.UnzipOdd(first, second)
            : Sse.IsSupported ? Sse.Shuffle(first, second, 0b11_01_11_01)
            : Vector128.Create(first[1], first[3], second[1], second[3]);

    /// <summary>Eight values from <paramref name="first"/> on, each a second one further: nothing past the last of them is read, which may be a picture's last.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Eight(ref float first)
    {
        // The second half is loaded so that it ends with the last one: its values are at the odd places there.
        var (some, others) = (Vector256.LoadUnsafe(ref first), Vector256.LoadUnsafe(ref first, 7));
        return Vector256.Create(Even(some.GetLower(), some.GetUpper()), Odd(others.GetLower(), others.GetUpper()));
    }

    /// <summary>Four values from <paramref name="first"/> on, each a second one further, and nothing read past the last of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> Four(ref float first)
    {
        var (some, others) = (Vector128.LoadUnsafe(ref first), Vector128.LoadUnsafe(ref first, 3));
        return Sse.IsSupported ? Sse.Shuffle(some, others, 0b11_01_10_00) : Vector128.Create(Even(some, some).GetLower(), Odd(others, others).GetLower());
    }

    /// <summary>As many of them as the processor takes at once, which is four or eight.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<float> Lanes(ref float first)
        => Vector<float>.Count == Vector256<float>.Count ? Eight(ref first).AsVector() : Four(ref first).AsVector();

    /// <summary>The way back: the values of <paramref name="even"/> and of <paramref name="odd"/> in turn, the first half of them and the second.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (Vector<float> First, Vector<float> Second) InTurn(Vector<float> even, Vector<float> odd)
    {
        if (Vector<float>.Count == Vector256<float>.Count && Avx.IsSupported)
        {
            // Each half is put together by itself: 0 1 and 4 5 of both, then 2 3 and 6 7.
            var (outer, inner) = (Avx.UnpackLow(even.AsVector256(), odd.AsVector256()), Avx.UnpackHigh(even.AsVector256(), odd.AsVector256()));
            return (Avx.Permute2x128(outer, inner, 0x20).AsVector(), Avx.Permute2x128(outer, inner, 0x31).AsVector());
        }
        var (e, o) = (even.AsVector128(), odd.AsVector128());
        return AdvSimd.Arm64.IsSupported ? (AdvSimd.Arm64.ZipLow(e, o).AsVector(), AdvSimd.Arm64.ZipHigh(e, o).AsVector())
            : Sse.IsSupported ? (Sse.UnpackLow(e, o).AsVector(), Sse.UnpackHigh(e, o).AsVector())
            : (Vector128.Create(e[0], o[0], e[1], o[1]).AsVector(), Vector128.Create(e[2], o[2], e[3], o[3]).AsVector());
    }

    /// <summary>The values in the opposite order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<float> Backwards(Vector<float> values)
        => Vector<float>.Count == Vector256<float>.Count
            ? Vector256.Shuffle(values.AsVector256(), Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0)).AsVector()
            : Vector128.Shuffle(values.AsVector128(), Vector128.Create(3, 2, 1, 0)).AsVector();
}
