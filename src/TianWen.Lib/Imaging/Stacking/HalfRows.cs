using System;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>Many samples at once to half precision and back, each as the casts have it (<c>HalfRowsTests</c>, every half and floats of every size).</summary>
internal static class HalfRows
{
    /// <summary>The largest finite <see cref="Half"/>. What lies above it is held at it, or it would be infinite: <see cref="StreamingFrameStaging.WriteHalf"/> says what came of that.</summary>
    private const float Most = 65504f;

    /// <summary>What takes a half's exponent, shifted to a float's place, to the float's own: 2 to the 112.</summary>
    private const float Raise = 5.192296858534828e33f;

    /// <summary>To half precision, no further from zero than <see cref="Most"/>. A NaN stays one.</summary>
    public static void ToHalf(ReadOnlySpan<float> samples, Span<Half> halves)
    {
        Span<float> held = stackalloc float[512];
        var (most, least) = (new Vector<float>(Most), new Vector<float>(-Most));
        for (var first = 0; first < samples.Length; first += held.Length)
        {
            var part = samples.Slice(first, Math.Min(held.Length, samples.Length - first));
            var x = 0;
            for (; x <= part.Length - Vector<float>.Count; x += Vector<float>.Count)
            {
                var v = new Vector<float>(part[x..]);
                // By comparing, which no NaN answers.
                v = Vector.ConditionalSelect(Vector.GreaterThan(v, most), most, v);
                Vector.ConditionalSelect(Vector.LessThan(v, least), least, v).CopyTo(held[x..]);
            }
            for (; x < part.Length; x++)
            {
                held[x] = part[x] > Most ? Most : part[x] < -Most ? -Most : part[x];
            }
            TensorPrimitives.ConvertToHalf(held[..part.Length], halves.Slice(first, part.Length));
        }
    }

    /// <summary>
    /// To single precision, which has every half exactly. The bits under the sign are put where a float has them and multiplied into its exponents; that comes out right for the small ones without a leading
    /// one too, and an exponent of all ones, which is no number, is given back its meaning.
    /// </summary>
    public static void ToSingle(ReadOnlySpan<Half> halves, Span<float> samples)
    {
        ref var from = ref Unsafe.As<Half, ushort>(ref MemoryMarshal.GetReference(halves));
        ref var to = ref MemoryMarshal.GetReference(samples[..halves.Length]);
        var x = 0;
        for (; x <= halves.Length - Vector<ushort>.Count; x += Vector<ushort>.Count)
        {
            Vector.Widen(Vector.LoadUnsafe(ref from, (nuint)x), out var lower, out var upper);
            Raised(lower).StoreUnsafe(ref to, (nuint)x);
            Raised(upper).StoreUnsafe(ref to, (nuint)(x + Vector<float>.Count));
        }
        for (; x < halves.Length; x++)
        {
            samples[x] = (float)halves[x];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Raised(Vector<uint> bits)
    {
        var size = bits & new Vector<uint>(0x7FFF);
        var v = Vector.AsVectorSingle(Vector.ShiftLeft(size, 13)) * new Vector<float>(Raise);
        var noNumber = Vector.AsVectorUInt32(Vector.GreaterThanOrEqual(v, new Vector<float>(65536f))) & new Vector<uint>(0x7F800000);
        return Vector.AsVectorSingle(Vector.AsVectorUInt32(v) | noNumber | Vector.ShiftLeft(bits ^ size, 16));
    }
}
