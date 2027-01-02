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
    private readonly ImmutableArray<Asked> _asked;
    private readonly ImmutableArray<int> _ofClass;
    private readonly ImmutableArray<float> _middles;

    /// <summary>A photosite that every light is asked for.</summary>
    /// <param name="At">Where it lies, counted through the picture row by row.</param>
    /// <param name="Over">What it has over its neighbours in the dark.</param>
    /// <param name="Class">Its class.</param>
    /// <param name="IsWhole">Whether all eight photosites of its own colour beside it are there and do not stand out in the dark.</param>
    internal readonly record struct Asked(int At, float Over, byte Class, bool IsWhole);

    /// <summary>Those that are asked, in the order of the picture.</summary>
    internal ImmutableArray<Asked> AskedOnes => _asked;

    // Those that are asked lie in the order of the picture, whatever their class: a light is gone through once for all of them.
    private DarkWarmth(int step, float spread, float[,] over, BitMatrix standsOut, ImmutableArray<Asked> asked, ImmutableArray<int> ofClass, ImmutableArray<float> middles, int count, float middle)
        => (_step, _spread, _over, _standsOut, _asked, _ofClass, _middles, Count, Middle) = (step, spread, over, standsOut, asked, ofClass, middles, count, middle);

    /// <summary>What the middle one of the warm photosites has over its neighbours in the dark.</summary>
    internal float Middle { get; }

    /// <summary>How many photosites of the dark are warm.</summary>
    public int Count { get; }

    /// <summary>What <paramref name="dark"/> has over its level, photosite by photosite; null where too few are warm to ask a light by, and for a dark of several planes.</summary>
    /// <param name="dark">The master dark.</param>
    /// <param name="isMosaic">Whether the lights are mosaics of colours: a photosite is then held against its own colour's.</param>
    public static DarkWarmth? Of(Image dark, bool isMosaic) => Of(dark, isMosaic, Environment.ProcessorCount * 4);

    /// <summary>The same, gone through in so many bands of rows at once; whatever their number, the same photosites are asked for.</summary>
    internal static DarkWarmth? Of(Image dark, bool isMosaic, int atMostBands)
    {
        if (dark.ChannelCount != 1)
        {
            return null;
        }
        var (plane, width, height, step) = (dark.GetChannelArray(0), dark.Width, dark.Height, isMosaic ? 2 : 1);
        var bands = Math.Min(atMostBands, height);
        // Each colour's photosites against their own.
        var (excesses, spreads) = (new float[step * step][,], new float[step * step]);
        ParallelFor.Run(excesses.Length, k =>
        {
            var (top, left) = (k / step, k % step);
            excesses[k] = BadPixelDetection.ExcessOverNeighbours(plane, top, left, step, (height - top + step - 1) / step, (width - left + step - 1) / step);
            spreads[k] = SpreadOf(excesses[k]);
        });
        var spread = spreads.Where(static its => its > 0f).DefaultIfEmpty(float.PositiveInfinity).Min();
        if (!float.IsFinite(spread))
        {
            return null;
        }

        var (over, standsOut) = (new float[height, width], new BitMatrix(height, width));
        InBands((_, from, to) =>
        {
            for (var y = from; y < to; y++)
            {
                for (var left = 0; left < step; left++)
                {
                    var (its, row) = (excesses[(y % step * step) + left], y / step);
                    for (var (x, column) = (left, 0); x < width; x += step, column++)
                    {
                        over[y, x] = its[row, column];
                        if (MathF.Abs(its[row, column]) >= StandsOut * spread)
                        {
                            standsOut[y, x] = true;
                        }
                    }
                }
            }
        });
        // Where many are warm the middle one of a photosite's neighbours is too: it is held against those that are not, and against more than the eight, whose own noise every light would get.
        InBands((_, from, to) =>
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

        // How many of each class there are, and how many warm ones, before each band and in the end.
        var full = NearlyFull * FullOf(dark);
        var (before, warmBefore) = (new int[bands + 1, Classes], new int[bands + 1]);
        InBands((band, from, to) =>
        {
            var (ofEach, warmOnes) = (new int[Classes], 0);
            for (var y = from; y < to; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (ClassOf(over[y, x], spread) is >= 0 and var c && plane[y, x] < full)
                    {
                        ofEach[c]++;
                        warmOnes += over[y, x] >= Warm * spread ? 1 : 0;
                    }
                }
            }
            warmBefore[band + 1] = warmOnes;
            for (var c = 0; c < Classes; c++)
            {
                before[band + 1, c] = ofEach[c];
            }
        });
        for (var band = 0; band < bands; band++)
        {
            warmBefore[band + 1] += warmBefore[band];
            for (var c = 0; c < Classes; c++)
            {
                before[band + 1, c] += before[band, c];
            }
        }
        var warm = warmBefore[bands];
        if (warm < Fewest)
        {
            return null;
        }
        int[] counts = [.. Enumerable.Range(0, Classes).Select(c => before[bands, c])];
        ImmutableArray<int> ofClass = [.. counts.Select(static count => Math.Min(count, Most))];
        var (every, askedIn, warmIn) = (Math.Max(1, warm / Most), new List<Asked>[bands], new List<float>[bands]);
        InBands((band, from, to) =>
        {
            var (asked, ofTheWarm, warmSeen) = (askedIn[band] = [], warmIn[band] = [], warmBefore[band]);
            // By class: how many lie before this place, how many of those were asked, and the number of the next one that is.
            var (seen, askedSoFar, next) = (new int[Classes], new int[Classes], new long[Classes]);
            for (var c = 0; c < Classes; c++)
            {
                seen[c] = before[band, c];
                askedSoFar[c] = seen[c] == 0 ? 0 : (int)((long)(seen[c] - 1) * ofClass[c] / counts[c]) + 1;
                next[c] = NumberOf(askedSoFar[c], c);
            }
            for (var y = from; y < to; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (ClassOf(over[y, x], spread) is not (>= 0 and var c) || !(plane[y, x] < full))
                    {
                        continue;
                    }
                    if (seen[c]++ == next[c])
                    {
                        asked.Add(new Asked((y * width) + x, over[y, x], (byte)c, IsWhole(standsOut, step, y, x)));
                        next[c] = NumberOf(++askedSoFar[c], c);
                    }
                    if (over[y, x] >= Warm * spread && warmSeen++ % every == 0)
                    {
                        ofTheWarm.Add(over[y, x]);
                    }
                }
            }
        });
        ImmutableArray<Asked> all = [.. askedIn.SelectMany(static some => some)];
        // A class's part is a mean that weighs its photosites by what they have, the first class's by the square of it, so it is the part of one that has as much as they do by the same weights.
        var (sums, weights) = (new double[Classes], new double[Classes]);
        foreach (var one in all)
        {
            if (Math.Abs((double)one.Over) is > 0.0 and var its)
            {
                var weight = one.Class == 0 ? its * its : its;
                sums[one.Class] += weight * Math.Log(its);
                weights[one.Class] += weight;
            }
        }
        ImmutableArray<float> middles = [.. sums.Zip(weights, static (sum, weight) => weight > 0.0 ? (float)Math.Exp(sum / weight) : float.NaN)];
        float[] some = [.. warmIn.SelectMany(static ones => ones)];
        return new DarkWarmth(step, spread, over, standsOut, all, ofClass, middles, warm, StatisticsHelper.MedianFast(some));

        // Spread evenly over the sensor: of a class's n photosites a are asked, the k-th of them the one of number k * n / a, rounded up. Both count from 0.
        long NumberOf(int k, int c) => ofClass[c] == 0 ? long.MaxValue : (((long)k * counts[c]) + ofClass[c] - 1) / ofClass[c];

        void InBands(Action<int, int, int> body) => ParallelFor.Run(bands, band => body(band, (int)((long)band * height / bands), (int)((long)(band + 1) * height / bands)));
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
        var (parts, ground) = (ImmutableArray.CreateBuilder<float>(Classes), 0f);
        using var rented = ScratchMemory.Rent<float>((2 * _asked.Length) + (2 * Most));
        var hasAll = rented.AsSpan()[.._asked.Length];
        var inTheDarkOfAll = rented.AsSpan().Slice(_asked.Length, _asked.Length);
        var rest = rented.AsSpan().Slice(2 * _asked.Length, Most);
        var scratch = rented.AsSpan()[((2 * _asked.Length) + Most)..];
        Span<int> first = stackalloc int[Classes], counts = stackalloc int[Classes];
        for (var c = 1; c < Classes; c++)
        {
            first[c] = first[c - 1] + _ofClass[c - 1];
        }
        ReadOverNeighbours(light.GetChannelArray(0), NearlyFull * FullOf(light), scale, first, counts, hasAll, inTheDarkOfAll);
        for (var c = 0; c < Classes; c++)
        {
            var n = counts[c];
            if (n < FewestInAClass)
            {
                if (c == 0)
                {
                    return null;
                }
                parts.Add(float.NaN);
                continue;
            }
            ReadOnlySpan<float> its = hasAll.Slice(first[c], n);
            ReadOnlySpan<float> darks = inTheDarkOfAll.Slice(first[c], n);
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
            parts.Add(Math.Max(0f, about + (MeanOfMost(rest[..n], scratch) * n / sum)));
        }
        return new Reading(parts.MoveToImmutable(), _middles, _spread, Middle);
    }

    // What each photosite that is asked for has over its neighbours in the light, and beside it in the dark, class by class from its first place on. The light is gone through once, for those of one class
    // lie hundreds of photosites apart and would bring every row from memory again; and those whose neighbours all count, which most do, are taken eight at a time.
    internal void ReadOverNeighbours(float[,] plane, float full, float scale, ReadOnlySpan<int> first, Span<int> counts, Span<float> has, Span<float> inTheDark)
    {
        if (plane.GetLength(0) != _over.GetLength(0) || plane.GetLength(1) != _over.GetLength(1))
        {
            throw new ArgumentException($"A light of {plane.GetLength(1)} x {plane.GetLength(0)} photosites was asked by a dark of {_over.GetLength(1)} x {_over.GetLength(0)}", nameof(plane));
        }
        var width = plane.GetLength(1);
        ReadOnlySpan<float> values = MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length);
        using var rented = ScratchMemory.Rent<float>(_asked.Length);
        var over = rented.AsSpan();
        Span<int> together = stackalloc int[Vector256<float>.Count];
        var waiting = 0;
        for (var i = 0; i < _asked.Length; i++)
        {
            if (!_asked[i].IsWhole || !Vector128.IsHardwareAccelerated)
            {
                over[i] = OverNeighbours(plane, _asked[i].At);
                continue;
            }
            together[waiting++] = i;
            if (waiting < together.Length)
            {
                continue;
            }
            waiting = 0;
            var (above, below) = (-_step * width, _step * width);
            var n0 = Beside(values, together, above - _step);
            var n1 = Beside(values, together, above);
            var n2 = Beside(values, together, above + _step);
            var n3 = Beside(values, together, -_step);
            var n4 = Beside(values, together, _step);
            var n5 = Beside(values, together, below - _step);
            var n6 = Beside(values, together, below);
            var n7 = Beside(values, together, below + _step);
            var eight = Beside(values, together, 0) - NeighbourResiduals.MiddleOf(n0, n1, n2, n3, n4, n5, n6, n7);
            // The sum is a finite number unless one of them is not, and less itself it is 0 then.
            var sum = n0 + n1 + n2 + n3 + n4 + n5 + n6 + n7;
            var plain = (~Vector256.Equals(sum - sum, Vector256<float>.Zero)).ExtractMostSignificantBits();
            for (var k = 0; k < together.Length; k++)
            {
                over[together[k]] = ((plain >> k) & 1) == 0 ? eight[k] : OverNeighbours(plane, _asked[together[k]].At);
            }
        }
        foreach (var i in together[..waiting])
        {
            over[i] = OverNeighbours(plane, _asked[i].At);
        }

        counts.Clear();
        for (var i = 0; i < _asked.Length; i++)
        {
            var one = _asked[i];
            if (values[one.At] < full && float.IsFinite(over[i]))
            {
                var to = first[one.Class] + counts[one.Class]++;
                (has[to], inTheDark[to]) = (over[i], scale * one.Over);
            }
        }

        Vector256<float> Beside(ReadOnlySpan<float> values, ReadOnlySpan<int> eight, int off) => Vector256.Create(
            values[_asked[eight[0]].At + off], values[_asked[eight[1]].At + off], values[_asked[eight[2]].At + off], values[_asked[eight[3]].At + off],
            values[_asked[eight[4]].At + off], values[_asked[eight[5]].At + off], values[_asked[eight[6]].At + off], values[_asked[eight[7]].At + off]);
    }

    /// <summary>What one photosite of a light has over the middle one of those of its own colour beside it that do not stand out in the dark; NaN where fewer than three are left.</summary>
    internal float OverNeighbours(float[,] plane, int at) => plane[at / plane.GetLength(1), at % plane.GetLength(1)] - LevelBeside(plane, _standsOut, _step, at / plane.GetLength(1), at % plane.GetLength(1));

    /// <summary>A row of the light less that of the dark, with no more of the dark's unevenness than the light has: nothing under zero, as the plain subtraction has it.</summary>
    /// <param name="y">Which row.</param>
    /// <param name="own">The light's.</param>
    /// <param name="off">The dark's, whole.</param>
    /// <param name="pedestal">What is added.</param>
    /// <param name="has">What the light has.</param>
    /// <param name="scale">What the dark was multiplied by.</param>
    /// <param name="to">Where it goes, which may be the light's own row.</param>
    public void SubtractRow(int y, ReadOnlySpan<float> own, ReadOnlySpan<float> off, float pedestal, in Reading has, float scale, Span<float> to)
        => SubtractRow(own, off, MemoryMarshal.CreateReadOnlySpan(ref _over[y, 0], own.Length), pedestal, has, scale, to);

    /// <summary>The same by what each photosite of the dark has <paramref name="over"/> its neighbours, eight at a time: only the warm ones among them ask <see cref="Reading.At"/>, the others all have one of two
    /// parts. One that has no neighbours to be held against, and so no number there, is subtracted whole.</summary>
    internal static void SubtractRow(ReadOnlySpan<float> own, ReadOnlySpan<float> off, ReadOnlySpan<float> over, float pedestal, in Reading has, float scale, Span<float> to)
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
                var back = Vector256.ConditionalSelect(Vector256.Equals(its - its, Vector256<float>.Zero), (one - part) * scale * its, Vector256<float>.Zero);
                Vector256.Max(Vector256<float>.Zero, Vector256.Create(own[x..]) - Vector256.Create(off[x..]) + back + Vector256.Create(pedestal)).CopyTo(to[x..]);
            }
        }
        for (; x < to.Length; x++)
        {
            var back = over[x] is var its && float.IsFinite(its) ? (1f - has.At(its)) * scale * its : 0f;
            to[x] = MathF.Max(0f, own[x] - off[x] + back + pedestal);
        }
    }

    // Where a photosite cannot hold more: the container's end for a frame in counts. A frame in parts of one says so by its own peak, as a dark's defects are full by it.
    private static float FullOf(Image image) => image.MaxValue > 2f && image.BitDepth.UnsignedFullScale is { } scale ? scale : Math.Max(1f, image.MaxValue);

    // 0 for what does not stand out, either way; from 1 on by how warm; -1 for what lies under its neighbours by more, and for what has no value.
    private static int ClassOf(float over, float spread)
        => !(over >= -StandsOut * spread) ? -1 : over < StandsOut * spread ? 0 : Math.Min(Classes - 1, 1 + (int)(MathF.Log(over / (StandsOut * spread)) / MathF.Log(NextClass)));

    // Whether that is the middle one of all eight, for none of them lies past the picture's edge or stands out in the dark.
    private static bool IsWhole(BitMatrix standsOut, int step, int y, int x)
    {
        var isWhole = y >= step && x >= step && y + step < standsOut.GetLength(0) && x + step < standsOut.GetLength(1);
        for (var ny = y - step; isWhole && ny <= y + step; ny += step)
        {
            for (var nx = x - step; nx <= x + step; nx += step)
            {
                isWhole &= (ny == y && nx == x) || !standsOut[ny, nx];
            }
        }
        return isWhole;
    }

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

    // The mean of what lies within so many spreads of the middle.
    private static float MeanOfMost(ReadOnlySpan<float> values, Span<float> scratch)
    {
        values.CopyTo(scratch);
        var (middle, mad) = StatisticsHelper.MedianAndMad(scratch[..values.Length]);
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
