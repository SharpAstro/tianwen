using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Some photosites of a picture: the value of each, what it counts, and where it lies from a middle that they share. They are taken eight at a time, so the last eight are filled up with some that
/// count nothing.
/// </summary>
internal sealed class PlaneSamples
{
    /// <summary>What is added to at once, and may be written past the last one before it is said how many there are.</summary>
    public const int AtOnce = 8;

    /// <summary>How many there are.</summary>
    public int Count { get; set; }

    /// <summary>The value of each.</summary>
    public float[] Values { get; private set; } = [];

    /// <summary>What each counts.</summary>
    public float[] Weights { get; private set; } = [];

    /// <summary>Where each lies from the middle, across.</summary>
    public float[] X { get; private set; } = [];

    /// <summary>And down.</summary>
    public float[] Y { get; private set; } = [];

    /// <summary>None of them any more, and room for so many.</summary>
    public void Clear(int most)
    {
        Count = 0;
        if (Values.Length < most + (2 * AtOnce))
        {
            var room = most + (2 * AtOnce);
            Values = new float[room];
            Weights = new float[room];
            X = new float[room];
            Y = new float[room];
        }
    }

    // Fills up the last eight: what stands there counts nothing.
    private void Close()
    {
        var rest = (AtOnce - (Count % AtOnce)) % AtOnce;
        foreach (var numbers in (ReadOnlySpan<float[]>)[Values, Weights, X, Y])
        {
            numbers.AsSpan(Count, rest).Clear();
        }
    }

    /// <summary>One of the four rows of numbers in whole eights.</summary>
    public Span<Vector256<float>> Eights(float[] numbers) => MemoryMarshal.Cast<float, Vector256<float>>(numbers.AsSpan(0, (Count + AtOnce - 1) / AtOnce * AtOnce));

    /// <summary>
    /// Takes the middle of where they lie, by what each counts, for the one that they share, and says where it was and what they count together. About their own middle the sums of a fit have
    /// nothing to cancel, which single precision needs.
    /// </summary>
    public (float Weight, Vector2 Middle) Centre()
    {
        Close();
        var weights = Eights(Weights);
        var xs = Eights(X);
        var ys = Eights(Y);
        var (total, x, y) = (Vector256<float>.Zero, Vector256<float>.Zero, Vector256<float>.Zero);
        for (var i = 0; i < weights.Length; i++)
        {
            total += weights[i];
            x += weights[i] * xs[i];
            y += weights[i] * ys[i];
        }
        var weight = Sum(total);
        if (!(weight > 0f))
        {
            return (0f, default);
        }
        var middle = new Vector2(Sum(x) / weight, Sum(y) / weight);
        for (var i = 0; i < weights.Length; i++)
        {
            xs[i] -= Vector256.Create(middle.X);
            ys[i] -= Vector256.Create(middle.Y);
        }
        return (weight, middle);
    }

    /// <summary>Eight partial sums added up, always in this order: a sum comes out the same whatever number of them a processor's vectors hold.</summary>
    public static float Sum(Vector256<float> parts)
    {
        var four = parts.GetLower() + parts.GetUpper();
        return four[0] + four[1] + (four[2] + four[3]);
    }
}
