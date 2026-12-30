using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// How much of a master dark's unevenness a light has, read off the light itself, and the dark subtracted with so much of it.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> A photosite that is warm in a dark stands over its neighbours by its dark current, and that doubles with every 6 degrees. A camera without a cooler has an eighth of its photosites so, and its darks are of
/// another night's temperature: the Large Magellanic Cloud of 2021-12-11 was taken at 15 to 17 °C, its only dark at 26 °C, and its warm photosites had a tenth to a third of what was subtracted. The rest was dug out of
/// the sky, in every light at the same photosites: pits all over the red and blue of the stack, up to 28 noises deep. Of 168 sessions with a dark that has a thousand such photosites, 21 had under 0.8 of its warmth and 5
/// over 1.25 (2026-12-28): other temperatures, a dark of 120 s for lights of 60 s without a bias to scale it by, hot pixels that the capture program had taken out already, photosites that went bad between the two.</para>
/// <para><b>How.</b> What a photosite has over those of its own colour beside it needs no bias to be told from the offset, in the dark or in the light. So the light is asked what part of the dark's it has, by classes of how
/// much that is in the dark, each 2.5 times the last, for the warmest photosites grow slowest with the temperature; the clipped mean of thousands of them does not care for stars. The part is the best guess of the light's
/// unevenness by the dark's: where the dark holds little but its own noise it is near nothing, and that noise stays out of the light, and where it holds the camera's fixed pattern it is near one. The dark's level and
/// its glow are subtracted as ever, and a photosite that lies under its neighbours by more than noise is the sensor's own at any temperature.</para>
/// </remarks>
internal sealed class DarkWarmth
{
    // From so many of the dark's spreads over its neighbours on a photosite stands out, and it is warm by so many, as the map of bad pixels has it. Of those there have to be enough for a dark to be asked at all: a cooled camera's
    // hundred are known defects, which the stack masks.
    private const float StandsOut = 2.5f, Warm = 8f;
    private const int Fewest = 500;

    // The first class is what does not stand out; each other one begins at so many times the last. A class says how much a light has by the clipped mean of no fewer photosites than this, and asks no more than that.
    private const float NextClass = 2.5f, Clip = 4f;
    private const int Classes = 11, FewestInAClass = 50, Most = 20_000;

    // A photosite that is full holds no more, whatever it would have.
    private const float NearlyFull = 0.95f;

    private readonly int _step;
    private readonly float _spread;
    private readonly float[,] _over;
    private readonly BitMatrix _standsOut;
    private readonly int[][] _asked;
    private readonly ImmutableArray<float> _middles;

    private DarkWarmth(int step, float spread, float[,] over, BitMatrix standsOut, int[][] asked, ImmutableArray<float> middles, int count, float middle)
        => (_step, _spread, _over, _standsOut, _asked, _middles, Count, _middle) = (step, spread, over, standsOut, asked, middles, count, middle);

    // What the middle one of the warm photosites has over its neighbours in the dark.
    private readonly float _middle;

    /// <summary>How many photosites of the dark are warm.</summary>
    public int Count { get; }

    /// <summary>What <paramref name="dark"/> has over its level, photosite by photosite; null where too few are warm to ask a light by, and for a dark of several planes.</summary>
    /// <param name="dark">The master dark.</param>
    /// <param name="isMosaic">Whether the lights are mosaics of colours: a photosite is then held against its own colour's.</param>
    public static DarkWarmth? Of(Image dark, bool isMosaic)
    {
        if (dark.ChannelCount != 1)
        {
            return null;
        }
        var (plane, width, height, step) = (dark.GetChannelArray(0), dark.Width, dark.Height, isMosaic ? 2 : 1);
        var (over, spread) = (new float[height, width], float.PositiveInfinity);
        for (var k = 0; k < step * step; k++)
        {
            var (top, left) = (k / step, k % step);
            var excess = BadPixelDetection.ExcessOverNeighbours(plane, top, left, step, (height - top + step - 1) / step, (width - left + step - 1) / step);
            for (var y = 0; y < excess.GetLength(0); y++)
            {
                for (var x = 0; x < excess.GetLength(1); x++)
                {
                    over[top + (y * step), left + (x * step)] = excess[y, x];
                }
            }
            spread = SpreadOf(excess) is > 0f and var its ? Math.Min(spread, its) : spread;
        }
        if (!float.IsFinite(spread))
        {
            return null;
        }

        var standsOut = new BitMatrix(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (MathF.Abs(over[y, x]) >= StandsOut * spread)
                {
                    standsOut[y, x] = true;
                }
            }
        }
        // Where many are warm the middle one of a photosite's neighbours is too: it is held against those that are not, and against more than the eight, whose own noise every light would get.
        ParallelFor.RunBands(height, (from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (LevelRound(plane, standsOut, step, y, x) is var level && float.IsFinite(level))
                    {
                        over[y, x] = plane[y, x] - level;
                    }
                }
            }
        });

        var full = NearlyFull * FullOf(dark);
        var (counts, warm) = (new int[Classes], 0);
        for (var i = 0; i < over.Length; i++)
        {
            var (y, x) = (i / width, i % width);
            if (ClassOf(over[y, x], spread) is >= 0 and var c && plane[y, x] < full)
            {
                counts[c]++;
                warm += over[y, x] >= Warm * spread ? 1 : 0;
            }
        }
        if (warm < Fewest)
        {
            return null;
        }
        var (asked, seen, middles) = (new int[Classes][], new int[Classes], ImmutableArray.CreateBuilder<float>(Classes));
        for (var c = 0; c < Classes; c++)
        {
            asked[c] = new int[Math.Min(counts[c], Most)];
        }
        var (every, ofTheWarm) = (Math.Max(1, warm / Most), new List<float>(Most + 1));
        var warmSeen = 0;
        for (var i = 0; i < over.Length; i++)
        {
            var (y, x) = (i / width, i % width);
            if (ClassOf(over[y, x], spread) is not (>= 0 and var c) || !(plane[y, x] < full))
            {
                continue;
            }
            // Spread evenly over the sensor: the k-th of a class is asked where k times the number asked passes a multiple of the class's count.
            var next = (int)((long)seen[c] * asked[c].Length / counts[c]);
            if (seen[c] == 0 || next != (int)((long)(seen[c] - 1) * asked[c].Length / counts[c]))
            {
                asked[c][next] = i;
            }
            seen[c]++;
            if (over[y, x] >= Warm * spread && warmSeen++ % every == 0)
            {
                ofTheWarm.Add(over[y, x]);
            }
        }
        // A class's part is a mean that weighs its photosites by what they have, the first class's by the square of it, so it is the part of one that has as much as they do by the same weights.
        for (var c = 0; c < Classes; c++)
        {
            var (sum, weights) = (0.0, 0.0);
            foreach (var i in asked[c])
            {
                if (Math.Abs((double)over[i / width, i % width]) is > 0.0 and var its)
                {
                    var weight = c == 0 ? its * its : its;
                    (sum, weights) = (sum + (weight * Math.Log(its)), weights + weight);
                }
            }
            middles.Add(weights > 0.0 ? (float)Math.Exp(sum / weights) : float.NaN);
        }
        return new DarkWarmth(step, spread, over, standsOut, asked, middles.MoveToImmutable(), warm, StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(ofTheWarm)));
    }

    /// <summary>One line on what a run's lights had of their dark's warmth; nothing where none said so.</summary>
    /// <param name="logger">Where it is said.</param>
    /// <param name="parts">What each light has (<see cref="Reading.OfTheWarm"/>), NaN where it did not say.</param>
    /// <param name="warmth">What asked them.</param>
    /// <param name="context">The run's name in that line.</param>
    public static void Say(ILogger? logger, IReadOnlyList<float> parts, DarkWarmth? warmth, string? context = null)
    {
        float[] said = [.. parts.Where(float.IsFinite)];
        if (warmth is null || said.Length == 0)
        {
            return;
        }
        logger?.LogInformation("  {Context}the dark has {Count} warm photosites; of their warmth the lights have {Least:0.00} to {Most:0.00} ({Said} of {Total} say so), and no more is subtracted",
            context is null ? "" : $"[{context}] ", warmth.Count, said.Min(), said.Max(), said.Length, parts.Count);
    }

    /// <summary>What <paramref name="light"/> has of the dark's unevenness; null where it does not say so. The dark is not subtracted yet.</summary>
    /// <param name="light">The light, with its dark current.</param>
    /// <param name="scale">What the dark was multiplied by for another exposure.</param>
    public Reading? ReadOn(Image light, float scale = 1f)
    {
        var (plane, width, full) = (light.GetChannelArray(0), light.Width, NearlyFull * FullOf(light));
        var (parts, ground) = (ImmutableArray.CreateBuilder<float>(Classes), 0f);
        Span<float> has = new float[Most], inTheDark = new float[Most], rest = new float[Most];
        for (var c = 0; c < Classes; c++)
        {
            var n = 0;
            foreach (var i in _asked[c])
            {
                var (y, x) = (i / width, i % width);
                if (plane[y, x] < full && plane[y, x] - LevelBeside(plane, _standsOut, _step, y, x) is var over && float.IsFinite(over))
                {
                    (has[n], inTheDark[n++]) = (over, scale * _over[y, x]);
                }
            }
            if (n < FewestInAClass)
            {
                if (c == 0)
                {
                    return null;
                }
                parts.Add(float.NaN);
                continue;
            }
            var its = has[..n];
            var darks = inTheDark[..n];
            if (c == 0)
            {
                // Stars lift a light's photosites over their neighbours a little everywhere. Both signs of the dark's say how much that is, and what part of it a light has.
                (ground, var slope) = LineThrough(darks, its, rest);
                parts.Add(Math.Max(0f, slope));
                continue;
            }
            for (var i = 0; i < n; i++)
            {
                rest[i] = (its[i] - ground) / darks[i];
            }
            var about = StatisticsHelper.MedianFast(rest[..n]);
            var sum = 0f;
            for (var i = 0; i < n; i++)
            {
                rest[i] = its[i] - ground - (about * darks[i]);
                sum += darks[i];
            }
            parts.Add(Math.Max(0f, about + (MeanOfMost(rest[..n]) * n / sum)));
        }
        return new Reading(parts.MoveToImmutable(), _middles, _spread, _middle);
    }

    /// <summary>Gives back to <paramref name="calibrated"/> what the dark took too much of, or takes what it took too little.</summary>
    /// <param name="calibrated">The light with the whole dark subtracted, in planes of its own: changed in place.</param>
    /// <param name="light">The light before.</param>
    /// <param name="dark">The dark that was subtracted.</param>
    /// <param name="pedestal">What was added then.</param>
    /// <param name="has">What the light has.</param>
    /// <param name="scale">What the dark was multiplied by.</param>
    public void Correct(Image calibrated, Image light, Image dark, float pedestal, Reading has, float scale = 1f)
    {
        var (to, own, off, width) = (calibrated.GetChannelArray(0), light.GetChannelArray(0), dark.GetChannelArray(0), light.Width);
        ParallelFor.RunBands(light.Height, (from, until) =>
        {
            for (var y = from; y < until; y++)
            {
                CorrectRow(MemoryMarshal.CreateSpan(ref to[y, 0], width), MemoryMarshal.CreateReadOnlySpan(ref own[y, 0], width), MemoryMarshal.CreateReadOnlySpan(ref off[y, 0], width),
                    MemoryMarshal.CreateReadOnlySpan(ref _over[y, 0], width), pedestal, has, scale);
            }
        });
    }

    /// <summary><see cref="Correct"/> for a row, eight photosites at a time: only the warm ones among them ask <see cref="Reading.At"/>, the others all have one of two parts.</summary>
    internal static void CorrectRow(Span<float> to, ReadOnlySpan<float> own, ReadOnlySpan<float> off, ReadOnlySpan<float> over, float pedestal, in Reading has, float scale)
    {
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var one = Vector256<float>.One;
            var (warm, quiet, below) = (Vector256.Create(has.Middles[0]), Vector256.Create(has.Parts[0]), Vector256.Create(-StandsOut * has.Spread));
            for (; x + Vector256<float>.Count <= to.Length; x += Vector256<float>.Count)
            {
                var its = Vector256.Create(over[x..]);
                var part = Vector256.ConditionalSelect(Vector256.LessThan(its, below), one, quiet);
                for (var ask = Vector256.GreaterThan(its, warm).ExtractMostSignificantBits(); ask != 0; ask &= ask - 1)
                {
                    var i = BitOperations.TrailingZeroCount(ask);
                    part = part.WithElement(i, has.At(its[i]));
                }
                var corrected = Vector256.Max(Vector256<float>.Zero, Vector256.Create(own[x..]) - Vector256.Create(off[x..]) + ((one - part) * scale * its) + Vector256.Create(pedestal));
                Vector256.ConditionalSelect(Vector256.Equals(its - its, Vector256<float>.Zero), corrected, Vector256.Create<float>(to[x..])).CopyTo(to[x..]);
            }
        }
        for (; x < to.Length; x++)
        {
            if (over[x] is var its && float.IsFinite(its))
            {
                // As the subtraction itself has it: nothing under zero.
                to[x] = Math.Max(0f, own[x] - off[x] + ((1f - has.At(its)) * scale * its) + pedestal);
            }
        }
    }

    // Where a photosite cannot hold more: the container's end for a frame in counts. A frame in parts of one says so by its own peak, as a dark's defects are full by it.
    private static float FullOf(Image image) => image.MaxValue > 2f && image.BitDepth.UnsignedFullScale is { } scale ? scale : Math.Max(1f, image.MaxValue);

    // 0 for what does not stand out, either way; from 1 on by how warm; -1 for what lies under its neighbours by more, and for what has no value.
    private static int ClassOf(float over, float spread)
        => !(over >= -StandsOut * spread) ? -1 : over < StandsOut * spread ? 0 : Math.Min(Classes - 1, 1 + (int)(MathF.Log(over / (StandsOut * spread)) / MathF.Log(NextClass)));

    // The middle one of the up to eight photosites of its own colour beside it that do not stand out in the dark; NaN where fewer than three are left.
    private static float LevelBeside(float[,] plane, BitMatrix standsOut, int step, int y, int x)
    {
        Span<float> beside = stackalloc float[8];
        var count = 0;
        for (var ny = y - step; ny <= y + step; ny += step)
        {
            for (var nx = x - step; nx <= x + step; nx += step)
            {
                if ((ny != y || nx != x) && ny >= 0 && nx >= 0 && ny < plane.GetLength(0) && nx < plane.GetLength(1) && !standsOut[ny, nx] && plane[ny, nx] is var v && float.IsFinite(v))
                {
                    beside[count++] = v;
                }
            }
        }
        return count < 3 ? float.NaN : StatisticsHelper.MedianFast(beside[..count]);
    }

    // The mean of those of its own colour within two of them to every side that do not stand out in the dark; NaN where fewer than three are left.
    private static float LevelRound(float[,] plane, BitMatrix standsOut, int step, int y, int x)
    {
        var (sum, count) = (0f, 0);
        for (var ny = y - (2 * step); ny <= y + (2 * step); ny += step)
        {
            for (var nx = x - (2 * step); nx <= x + (2 * step); nx += step)
            {
                if ((ny != y || nx != x) && ny >= 0 && nx >= 0 && ny < plane.GetLength(0) && nx < plane.GetLength(1) && !standsOut[ny, nx] && plane[ny, nx] is var v && float.IsFinite(v))
                {
                    (sum, count) = (sum + v, count + 1);
                }
            }
        }
        return count < 3 ? float.NaN : sum / count;
    }

    // The spread of what lies about nothing. A master of few whole steps can have more than half of its photosites at one level: then by how far a larger share of them reaches.
    private static float SpreadOf(float[,] excess)
    {
        using var rented = ScratchMemory.Rent<float>(excess.Length);
        var some = rented.GetSpan()[..StatisticsHelper.CompactFinite(MemoryMarshal.CreateReadOnlySpan(ref excess[0, 0], excess.Length), rented.GetSpan())];
        foreach (ref var value in some)
        {
            value = MathF.Abs(value);
        }
        if (some.IsEmpty)
        {
            return 0f;
        }
        foreach (var (share, spreads) in new[] { (0.5f, 0.6745f), (0.68f, 0.9945f), (0.9f, 1.6449f), (0.99f, 2.5758f) })
        {
            if (StatisticsHelper.NthSmallest(some, (int)(share * (some.Length - 1))) is > 0f and var reach)
            {
                return reach / spreads;
            }
        }
        return 0f;
    }

    // The straight line through what lies within so many spreads of the middle.
    private static (float At, float Slope) LineThrough(ReadOnlySpan<float> x, ReadOnlySpan<float> y, Span<float> scratch)
    {
        y.CopyTo(scratch);
        var (middle, mad) = StatisticsHelper.MedianAndMad(scratch[..y.Length]);
        var within = Clip * 1.4826f * mad;
        var (n, sumX, sumY, sumXx, sumXy) = (0, 0.0, 0.0, 0.0, 0.0);
        for (var i = 0; i < y.Length; i++)
        {
            if (Math.Abs(y[i] - middle) <= within)
            {
                (n, sumX, sumY, sumXx, sumXy) = (n + 1, sumX + x[i], sumY + y[i], sumXx + ((double)x[i] * x[i]), sumXy + ((double)x[i] * y[i]));
            }
        }
        var across = (n * sumXx) - (sumX * sumX);
        var slope = across > 0.0 ? ((n * sumXy) - (sumX * sumY)) / across : 0.0;
        return n == 0 ? (middle, 0f) : ((float)((sumY - (slope * sumX)) / n), (float)slope);
    }

    // The mean of what lies within so many spreads of the middle. Changes the order of its span.
    private static float MeanOfMost(Span<float> values)
    {
        Span<float> copy = values.ToArray();
        var (middle, mad) = StatisticsHelper.MedianAndMad(copy);
        var (within, sum, n) = (Clip * 1.4826f * mad, 0.0, 0);
        foreach (var value in values)
        {
            if (Math.Abs(value - middle) <= within)
            {
                (sum, n) = (sum + value, n + 1);
            }
        }
        return n == 0 ? middle : (float)(sum / n);
    }

    /// <summary>What part of the dark's unevenness a light has, by how far a photosite stands over its neighbours in the dark.</summary>
    /// <param name="Parts">By class, NaN where too few said so; the first one always says it.</param>
    /// <param name="Middles">What a photosite has over its neighbours in the dark whose part is that of its class.</param>
    /// <param name="Spread">The dark's spread.</param>
    /// <param name="Middle">What the middle one of its warm photosites has over its neighbours.</param>
    public readonly record struct Reading(ImmutableArray<float> Parts, ImmutableArray<float> Middles, float Spread, float Middle)
    {
        /// <summary>The part for a photosite that stands <paramref name="over"/> its neighbours in the dark: between the classes' own, by the logarithm, and beyond the last the last one's. One for what lies under them by more than noise.</summary>
        public float At(float over)
        {
            if (over <= Middles[0])
            {
                return over < -StandsOut * Spread ? 1f : Parts[0];
            }
            var below = 0;
            for (var c = 1; c < Classes; c++)
            {
                if (!float.IsFinite(Parts[c]))
                {
                    continue;
                }
                if (Middles[c] > over)
                {
                    return Parts[below] + ((Parts[c] - Parts[below]) * MathF.Log(over / Middles[below]) / MathF.Log(Middles[c] / Middles[below]));
                }
                below = c;
            }
            return Parts[below];
        }

        /// <summary>The part for the middle one of the warm photosites, for the log.</summary>
        public float OfTheWarm => At(Middle);
    }
}
