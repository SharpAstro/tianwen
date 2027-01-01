using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The line that puts each photosite of one raw frame on its stack's level, by its place in the 2 by 2 pattern: <c>(value - subtract) * multiply</c>. And what it counts there.
/// </summary>
/// <remarks>
/// The same float operations in the same order that <see cref="Normalizer.ApplyCfa"/> and <see cref="Normalizer.OffsetCfaToReference"/> write into a plane of their own, for a reader that takes
/// each photosite through it as it comes: bit for bit the value such a plane would hold, and no plane.
/// </remarks>
internal sealed class CfaLevel
{
    /// <summary>A photosite's place in the pattern is 2 times its row's parity and its column's.</summary>
    public const int Places = 4;

    private readonly float[] _subtract = new float[Places];
    private readonly float[] _multiply = [1f, 1f, 1f, 1f];
    private readonly float[] _counts = [1f, 1f, 1f, 1f];

    private CfaLevel()
    {
    }

    /// <summary>What is taken off a photosite, by its place in the pattern.</summary>
    public ReadOnlySpan<float> Subtract => _subtract;

    /// <summary>What it is multiplied by then, by its place.</summary>
    public ReadOnlySpan<float> Multiply => _multiply;

    /// <summary>What a drop of it counts beside one as large from another frame, by its place: 1 unless the frames are brought to one contrast (<see cref="AtContrast"/>).</summary>
    public ReadOnlySpan<float> Counts => _counts;

    /// <summary>Every value stays what it is.</summary>
    public static CfaLevel Unchanged { get; } = new();

    /// <summary>Each colour's median on <paramref name="targetMedian"/>, by its own scale (<see cref="Normalizer.ApplyCfa"/>).</summary>
    public static CfaLevel Normalised(Normalizer.CfaNormalizationStats stats, float targetMedian, int[,] pattern)
        => For(pattern, colour =>
        {
            var own = OfColour(stats, colour);
            var floor = own.PerChannelFloor[0];
            return (floor, Normalizer.ComputeScale(own.PerChannelMedian[0], floor, targetMedian));
        });

    /// <summary>
    /// Each colour's median on <paramref name="targetMedian"/> by an offset, and what stands over it at the <paramref name="contrast"/> that all frames of the stack are brought to, by a scale
    /// that has nothing to do with the sky (<see cref="SharedContrast"/>).
    /// </summary>
    public static CfaLevel AtContrast(Normalizer.CfaNormalizationStats stats, in FrameContrast contrast, float targetMedian, int[,] pattern)
    {
        var (scale, counts) = contrast;
        var level = For(pattern, colour =>
        {
            var multiply = scale[colour] * targetMedian;
            return (OfColour(stats, colour).PerChannelMedian[0] - (targetMedian / multiply), multiply);
        });
        for (var place = 0; place < Places; place++)
        {
            level._counts[place] = counts[pattern[place >> 1, place & 1]];
        }
        return level;
    }

    /// <summary>Each colour's sky on that of <paramref name="reference"/>, the scale left alone (<see cref="Normalizer.OffsetCfaToReference"/>).</summary>
    public static CfaLevel OnReference(Normalizer.CfaNormalizationStats stats, Normalizer.CfaNormalizationStats reference, int[,] pattern)
        => For(pattern, colour => (OfColour(stats, colour).PerChannelMedian[0] - OfColour(reference, colour).PerChannelMedian[0], 1f));

    /// <summary><paramref name="value"/>, of a photosite at <paramref name="place"/>, on the stack's level.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Of(float value, int place) => (value - _subtract[place]) * _multiply[place];

    /// <summary>The same for eight photosites of one place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector256<float> Of(Vector256<float> values, int place) => (values - Vector256.Create(_subtract[place])) * _multiply[place];

    /// <summary>The same for as many of them as the processor has lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector<float> Of(Vector<float> values, int place) => (values - new Vector<float>(_subtract[place])) * _multiply[place];

    /// <summary>The same less the frame's own <paramref name="sky"/> there, by the arithmetic that a graphics card can repeat (<see cref="DrizzleMath.levelled"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Of(float value, int place, float sky) => DrizzleMath.levelled(value, _subtract[place], _multiply[place], sky);

    /// <summary><paramref name="raw"/> on the stack's level, in its own plane: for whoever owns the frame, as with <see cref="Normalizer.ApplyCfaInPlace"/>.</summary>
    public Image AppliedInPlace(Image raw)
    {
        var plane = raw.GetChannelArray(0);
        Parallel.For(0, raw.Height, y =>
        {
            var row = MemoryMarshal.CreateSpan(ref plane[y, 0], raw.Width);
            for (var x = 0; x < row.Length; x++)
            {
                row[x] = Of(row[x], ((y & 1) << 1) | (x & 1));
            }
        });
        return new Image([plane], BitDepth.Float32, raw.MaxValue, 0f, 0f, raw.ImageMeta);
    }

    /// <summary><paramref name="raw"/> on the stack's level, in a plane of its own; itself where nothing changes.</summary>
    public Image Applied(Image raw)
    {
        if (ReferenceEquals(this, Unchanged))
        {
            return raw;
        }
        var from = raw.GetChannelArray(0);
        var plane = new float[raw.Height, raw.Width];
        for (var y = 0; y < raw.Height; y++)
        {
            for (var x = 0; x < raw.Width; x++)
            {
                plane[y, x] = Of(from[y, x], ((y & 1) << 1) | (x & 1));
            }
        }
        return new Image([plane], BitDepth.Float32, raw.MaxValue, raw.MinValue, raw.Pedestal, raw.ImageMeta);
    }

    private static CfaLevel For(int[,] pattern, Func<int, (float Subtract, float Multiply)> ofColour)
    {
        var level = new CfaLevel();
        for (var place = 0; place < Places; place++)
        {
            (level._subtract[place], level._multiply[place]) = ofColour(pattern[place >> 1, place & 1]);
        }
        return level;
    }

    private static NormalizationStats OfColour(Normalizer.CfaNormalizationStats stats, int colour) => colour switch
    {
        0 => stats.Red,
        1 => stats.Green,
        _ => stats.Blue,
    };
}
