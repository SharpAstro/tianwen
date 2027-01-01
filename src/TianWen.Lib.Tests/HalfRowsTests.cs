using System;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Half precision for many samples at once: each comes out as the cast of that one sample has it, wherever in the row it stands.</summary>
public sealed class HalfRowsTests
{
    [Fact]
    public void EveryHalfReadsBackAsItsCast()
    {
        var halves = new Half[1 << 16];
        for (var i = 0; i < halves.Length; i++)
        {
            halves[i] = BitConverter.UInt16BitsToHalf((ushort)i);
        }
        var samples = new float[halves.Length];

        HalfRows.ToSingle(halves, samples);

        for (var i = 0; i < halves.Length; i++)
        {
            ShouldBeTheSame(samples[i], (float)halves[i], i);
        }
    }

    /// <summary>One in 65,521 of all the floats there are, of every size and sign, and those round which the answer turns. What lies past the largest half is held there: it would be infinite.</summary>
    [Fact]
    public void ASampleIsRoundedAsItsCastAndHeldWithinTheLargest()
    {
        ReadOnlySpan<float> turns = [0f, -0f, 65504f, 65519.996f, 65520f, 65536f, 1e30f, float.MaxValue, float.PositiveInfinity, float.NaN, 6.1035156e-5f, 6.0975552e-5f, 5.9604645e-8f, 2.9802322e-8f, 2.9802326e-8f,
            1.00048828125f, 1.0014648f, 2049f, 2051f, float.Epsilon];
        var samples = new float[(int)((1L << 32) / 65521) + (2 * turns.Length)];
        for (var i = 0; i < turns.Length; i++)
        {
            (samples[2 * i], samples[(2 * i) + 1]) = (turns[i], -turns[i]);
        }
        for (var i = 2 * turns.Length; i < samples.Length; i++)
        {
            samples[i] = BitConverter.UInt32BitsToSingle((uint)((i - (2L * turns.Length)) * 65521));
        }
        var halves = new Half[samples.Length];

        HalfRows.ToHalf(samples, halves);

        for (var i = 0; i < samples.Length; i++)
        {
            ShouldBeTheSame((float)halves[i], (float)(Half)Math.Clamp(samples[i], -65504f, 65504f), i);
        }
    }

    /// <summary>A row ends where it ends: what stands behind it is not touched, and each length has its last samples right.</summary>
    [Fact]
    public void EveryLengthIsWrittenToItsEndAndNoFurther()
    {
        for (var length = 0; length <= 40; length++)
        {
            var samples = new float[length];
            for (var i = 0; i < length; i++)
            {
                samples[i] = 1000.3f * (i - 7);
            }
            var halves = new Half[length + 1];
            var back = new float[length + 1];
            (halves[length], back[length]) = ((Half)5f, 5f);

            HalfRows.ToHalf(samples, halves);
            HalfRows.ToSingle(halves.AsSpan(0, length), back);

            for (var i = 0; i < length; i++)
            {
                ShouldBeTheSame(back[i], (float)(Half)samples[i], i);
            }
            ((float)halves[length], back[length]).ShouldBe((5f, 5f), $"behind {length}");
        }
    }

    private static void ShouldBeTheSame(float actual, float expected, int at)
    {
        if (float.IsNaN(expected) ? !float.IsNaN(actual) : BitConverter.SingleToInt32Bits(actual) != BitConverter.SingleToInt32Bits(expected))
        {
            throw new ShouldAssertException($"number {at} is {actual:R} and should be {expected:R}");
        }
    }
}
