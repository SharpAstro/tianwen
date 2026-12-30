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
}
