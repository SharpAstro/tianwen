using System;
using System.Numerics.Tensors;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// A colour picture in small square blocks, with a level for each colour in each that a star hardly changes: a nebula is larger than a block, and a star is not. What
/// the light of its emission lines is read off (<see cref="LineLeak.NoMoreThanIn"/>, <see cref="Image.WithLinesEquallyBright"/>).
/// </summary>
/// <remarks>The outer tenth is left out, where fewer frames lie and their edges show. A block with half of its pixels missing in one colour has no level in it.</remarks>
internal sealed class PictureBlocks
{
    /// <summary>The colours that are read, the first three.</summary>
    public const int Colours = 3;

    // The side of a block. A picture of less than 480 pixels has smaller ones, so that there are enough, and one of more than some 50 megapixels larger ones, so that
    // there are not more than a megabyte holds.
    private const int Side = 12, LargestSide = 64;
    private const int Most = 250_000;

    // The part of the blocks that lie below the sky, so a nebula that fills most of a picture is not taken for it.
    private const double Dark = 0.1;

    // How many times its own grain a block has to stand above the sky to be light, and how many such blocks it takes.
    private const double Significant = 5;
    private const int Enough = 20;

    // The lower edge of the blocks when one colour is drawn over another (LeastBeside): slices by how bright the one is, from its 30th percentile up; the point of the
    // other that stands for the edge in each; how much of the whole span two slices have to lie apart; how many blocks a slice needs; and how often the slope is asked
    // for at most, or until it moves by less than Settled.
    private const int Slices = 25;
    private const double From = 0.3, To = 0.9995, Edge = 0.04, Apart = 0.15, Settled = 1e-5;
    private const int InASlice = 25, Rounds = 12;

    private readonly float[][] _middles = new float[Colours][];
    private readonly float[][] _lows = new float[Colours][];
    private readonly float[][] _spreads = new float[Colours][];
    private readonly double[] _skies = new double[Colours];
    private readonly double[] _noises = new double[Colours];

    /// <summary>Blocks that hold nothing until each colour is read into them (<see cref="Read"/>).</summary>
    public PictureBlocks()
    {
    }

    public PictureBlocks(Image picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (picture.ChannelCount < Colours)
        {
            throw new ArgumentException($"The blocks are a colour picture's; this one has {picture.ChannelCount} channel(s).", nameof(picture));
        }

        for (var c = 0; c < Colours; c++)
        {
            Read(c, picture, c);
        }
    }

    /// <summary>Reads the blocks of one colour off <paramref name="channel"/> of <paramref name="picture"/>. All three are read off pictures of one size.</summary>
    public void Read(int colour, Image picture, int channel)
    {
        var (left, top, width) = (picture.Width / 10, picture.Height / 10, picture.Width);
        var side = Math.Clamp(Math.Min(picture.Width, picture.Height) / 40, 1, Side);
        while (side is >= Side and < LargestSide && (long)(picture.Width - (2 * left)) / side * ((picture.Height - (2 * top)) / side) > Most)
        {
            side++;
        }

        var (across, down) = ((picture.Width - (2 * left)) / side, (picture.Height - (2 * top)) / side);
        var (middles, lows, spreads) = (new float[across * down], new float[across * down], new float[across * down]);
        Parallel.For(0, down, row =>
        {
            Span<float> block = stackalloc float[side * side];
            var plane = picture.GetChannelSpan(channel);
            for (var column = 0; column < across; column++)
            {
                var n = 0;
                for (var y = 0; y < side; y++)
                {
                    foreach (var value in plane.Slice(((top + (row * side) + y) * width) + left + (column * side), side))
                    {
                        // An exact zero is a place no frame reached.
                        if (float.IsFinite(value) && value != 0f)
                        {
                            block[n++] = value;
                        }
                    }
                }

                var at = (row * across) + column;
                if (n <= side * side / 2)
                {
                    (middles[at], lows[at], spreads[at]) = (float.NaN, float.NaN, float.NaN);
                    continue;
                }

                lows[at] = StatisticsHelper.PercentileFast(block[..n], 0.25);
                (middles[at], spreads[at]) = StatisticsHelper.MedianAndMad(block[..n]);
            }
        });
        Take(colour, middles, lows, spreads);
    }

    private void Take(int colour, float[] middles, float[] lows, float[] spreads)
    {
        (_middles[colour], _lows[colour], _spreads[colour]) = (middles, lows, spreads);
        (_skies[colour], _noises[colour]) = (At(middles, Dark), 1.4826 * At(spreads, 0.5));
    }

    /// <summary>
    /// The blocks of this picture once <paramref name="stretch"/> has taken each of its colours by itself, without the picture: a stretch keeps the order of the levels,
    /// so what a block's level becomes is the level it has then. How far its pixels lie apart is read off the curve on both sides of it.
    /// </summary>
    public PictureBlocks Stretched(StretchUniforms stretch)
    {
        var drawn = new PictureBlocks();
        for (var c = 0; c < Colours; c++)
        {
            var (middles, lows, spreads) = (new float[_middles[c].Length], new float[_lows[c].Length], new float[_spreads[c].Length]);
            for (var i = 0; i < middles.Length; i++)
            {
                // A block without a level has none afterwards: the curve would make a number of it.
                var (middle, spread) = (_middles[c][i], _spreads[c][i]);
                (middles[i], lows[i], spreads[i]) = float.IsFinite(middle)
                    ? (At(middle, c), At(_lows[c][i], c), (At(middle + spread, c) - At(middle - spread, c)) / 2)
                    : (float.NaN, float.NaN, float.NaN);
            }

            drawn.Take(c, middles, lows, spreads);
        }

        return drawn;

        float At(float level, int colour) => Image.StretchChannelCpu(level, colour, stretch);
    }

    /// <summary>The level of <paramref name="colour"/>'s sky, as its pixels have it; not a number where the picture holds none of it.</summary>
    public double Sky(int colour) => _skies[colour];

    /// <summary>How much one pixel of <paramref name="colour"/> differs from the next within a block.</summary>
    public double Noise(int colour) => _noises[colour];

    /// <summary>
    /// How bright two lines stand above their skies on average, over every block in which one of them stands out: each told by the picture's colours, weighed. Null
    /// where hardly anything stands out.
    /// </summary>
    public (double First, double Second)? Lights((double R, double G, double B) first, (double R, double G, double B) second)
    {
        var (one, other) = (new float[_lows[0].Length], new float[_lows[0].Length]);
        var n = 0;
        for (var i = 0; i < one.Length; i++)
        {
            var (r, g, b) = (_lows[0][i], _lows[1][i], _lows[2][i]);
            if (float.IsFinite(r + g + b))
            {
                one[n] = (float)((first.R * r) + (first.G * g) + (first.B * b));
                other[n] = (float)((second.R * r) + (second.G * g) + (second.B * b));
                n++;
            }
        }

        if (n < Enough)
        {
            return null;
        }

        var (ones, others) = (one.AsMemory(0, n), other.AsMemory(0, n));
        var (skyOfOne, skyOfOther) = (At(ones.Span, Dark), At(others.Span, Dark));
        var (least, leastOfOther) = (Significant * Grain(ones.Span), Significant * Grain(others.Span));
        var (sum, sumOfOther, found) = (0.0, 0.0, 0);
        for (var i = 0; i < n; i++)
        {
            var (above, otherAbove) = (one[i] - skyOfOne, other[i] - skyOfOther);
            if (above > least || otherAbove > leastOfOther)
            {
                (sum, sumOfOther, found) = (sum + above, sumOfOther + otherAbove, found + 1);
            }
        }

        return found >= Enough ? (sum / found, sumOfOther / found) : null;
    }

    /// <summary>
    /// The least light of colour <paramref name="other"/> beside light of colour <paramref name="line"/> that the picture shows anywhere: the slope of the lower edge of
    /// the blocks when one is drawn over the other. Null where too little of the picture stands out of its grain to say.
    /// </summary>
    /// <remarks>
    /// <b>The slope found is taken off and what is left is asked again, until the edge lies level.</b> The slice with a nebula's bright core is wide, and the lowest of its
    /// blocks lie at its dark end; held against its middle they make the edge too flat, by a fifth for a small bright core. On what is left without the slope it makes
    /// no difference where in the slice they lie.
    /// </remarks>
    public double? LeastBeside(int line, int other)
    {
        var (x, y) = (new float[_middles[line].Length], new float[_middles[line].Length]);
        var n = 0;
        for (var i = 0; i < x.Length; i++)
        {
            if (float.IsFinite(_middles[line][i] + _middles[other][i]))
            {
                (x[n], y[n]) = (_middles[line][i], _middles[other][i]);
                n++;
            }
        }

        if (n < Slices * InASlice)
        {
            return null;
        }

        var grain = Grain(x.AsSpan(0, n));
        Array.Sort(x, y, 0, n);
        Span<double> atX = stackalloc double[Slices], atY = stackalloc double[Slices];
        for (var s = 0; s < Slices; s++)
        {
            atX[s] = x[(Rank(s) + Rank(s + 1)) / 2];
        }

        var span = atX[^1] - atX[0];
        if (!(span > 2 * Significant * grain))
        {
            return null;
        }

        Span<double> slopes = stackalloc double[Slices * (Slices - 1) / 2];
        var left = new float[n];
        var (slope, step) = (0.0, 0.0);
        for (var round = 0; round < Rounds && (round == 0 || Math.Abs(step) > Settled); round++)
        {
            TensorPrimitives.MultiplyAdd(x.AsSpan(0, n), (float)-slope, y.AsSpan(0, n), left);
            for (var s = 0; s < Slices; s++)
            {
                atY[s] = At(left.AsSpan(Rank(s), Rank(s + 1) - Rank(s)), Edge);
            }

            var found = 0;
            for (var i = 0; i < Slices; i++)
            {
                for (var j = i + 1; j < Slices; j++)
                {
                    if (atX[j] - atX[i] > Apart * span)
                    {
                        slopes[found++] = (atY[j] - atY[i]) / (atX[j] - atX[i]);
                    }
                }
            }

            // The two ends of the span always make one.
            step = StatisticsHelper.MedianFast(slopes[..found]);
            slope += step;
        }

        return slope;

        int Rank(int slice) => (int)((From + ((To - From) * slice / Slices)) * n);
    }

    // The grain of the blocks, from how far one lies from the next: a nebula hardly changes from one to its neighbour.
    private static double Grain(ReadOnlySpan<float> levels)
    {
        var steps = new float[Math.Max(1, levels.Length - 1)];
        for (var i = 1; i < levels.Length; i++)
        {
            steps[i - 1] = MathF.Abs(levels[i] - levels[i - 1]);
        }

        return StatisticsHelper.MedianFast(steps) / (0.6745 * Math.Sqrt(2));
    }

    // The value that the part `part` of the finite ones lie below; the order of `values` stays.
    private static double At(ReadOnlySpan<float> values, double part)
    {
        var copy = new float[values.Length];
        var n = StatisticsHelper.CompactFinite(values, copy);
        return n > 0 ? StatisticsHelper.PercentileFast(copy.AsSpan(0, n), part) : double.NaN;
    }
}
