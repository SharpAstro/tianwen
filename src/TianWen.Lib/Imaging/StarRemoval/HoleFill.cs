using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// The one fill the starless plate uses, and the one <see cref="StarlessFillProbe"/> measures: a push-pull pyramid per
/// channel (<see cref="PushPullFill"/>), then noise at the channel's local rms with its measured lag-1 correlation, so
/// a filled hole has the plate's grain. Deterministic: the noise is a counter-based hash of the seed, the channel and
/// the pixel.
/// </summary>
/// <remarks>
/// With a <c>ceiling</c> (the image the plate was made from) a fill more than <see cref="CeilingSigma"/> of the local
/// noise above the data at a pixel takes the data's value instead, without added grain (the data has its own): a star
/// only adds light, so a starless pixel above what was observed is no estimate of anything. A fill pulled up by a bright
/// rim (the saturated nebula round the Trapezium in the Orion master) lay a hundred and more sigma above the dark gaps
/// between the stars it replaced.
/// </remarks>
internal static class HoleFill
{
    /// <summary>How far above the data, in the local noise, a fill may sit before the data is taken instead.</summary>
    public const float CeilingSigma = 3f;

    // The grain round a hole is read cell by cell, from the pixels within the reach of it: twice and four times as far where fewer than so many
    // differences are left there, and not at all where there are still too few.
    private const int GrainCell = 8;
    private const int GrainReach = 6;
    private const int MostGrainReach = 4 * GrainReach;
    private const int MinGrainDifferences = 60;

    // A pixel this near a hole has no say in its fill where it is one of an island: so few together at most (under half of those round them), each of
    // them so many noises off the middle of the pixels within so many of it, and one at least as many times their scatter.
    internal const int EdgeReach = 4;
    private const int MostInAnIsland = 24;
    private const double IslandSigma = 4.0;
    private const int IslandSurroundings = 4;
    private const double SigmaOfAMad = 1.4826;

    // What the islands gave a pixel of a hole counts from so many noises on, all colours together.
    private const double LeastGiven = 0.1;

    /// <summary>
    /// Takes out of the filled <paramref name="holes"/> what small islands of pixels at their edges, far off what is round them, gave them. The
    /// pyramid gives a block with one known pixel that pixel's value at its full weight: three dead pixels, 14 to 17 noises too dark in red, left the
    /// middle of a hole 7 noises too dark, a turquoise disc (the Large Magellanic Cloud of 2021-12-11, #2907; others are trails of 15 pixels). An
    /// island in one plane is left out of all, since the rest of a faint star that is one in two of three gives the hole the colour of the third.
    /// For the end only: what a star leaves at its hole's edge is such an island as well, and it is by the wrong level of the fill that
    /// <see cref="ClassicalStarRemover"/> finds it and widens the hole.
    /// </summary>
    /// <remarks>
    /// The holes are not filled anew. A giant's is filled in rounds until its middle is at its sky: filled from its edge at once, where the giant's
    /// subtraction leaves a dark ring, it was 4 noises too dark. What the islands give is the difference between two such fills, with them and
    /// without, and it goes where the hole holds it: some were last filled when the pixels between them and an island were known, and hold nothing.
    /// </remarks>
    public static void TakeIslandsOut(
        float[][] planes, int width, int height, BitMatrix holes, BitMatrix? absent, double fwhm, float[][]? ceiling, CancellationToken ct)
    {
        if (!holes.Any())
        {
            return;
        }
        var (excluded, nearAHole) = (Either(holes, absent, width, height), Either(holes, null, width, height));
        nearAHole.DilateSquare(EdgeReach);
        var islands = new BitMatrix(height, width);
        var cells = width * height;
        using var noise = ScratchMemory.Rent<float>(planes.Length * cells);
        for (var c = 0; c < planes.Length; c++)
        {
            ct.ThrowIfCancellationRequested();
            Noise(planes[c], width, height, excluded, fwhm, NoiseOf(c));
            islands = Either(islands, Islands(planes[c], noise.AsMemory().Slice(c * cells, cells), width, height, excluded, nearAHole, ct), width, height);
        }
        var beside = HolesBeside(islands, holes, width, height);
        if (!beside.Any())
        {
            return;
        }
        var (silent, filled) = (Either(islands, absent, width, height), new List<int>());
        for (var at = 0; at < width * height; at++)
        {
            if (beside[at / width, at % width] && absent?[at / width, at % width] != true)
            {
                filled.Add(at);
            }
        }
        // Of each filled pixel: what the islands gave it in every colour, how much that is, and how far what it holds over the fill without goes along.
        using var givenIn = ScratchMemory.Rent<float>(planes.Length * filled.Count);
        using var all = ScratchMemory.Rent<double>(filled.Count);
        using var held = ScratchMemory.Rent<double>(filled.Count);
        all.AsSpan().Clear();
        held.AsSpan().Clear();
        using var withIslands = ScratchMemory.Rent<float>(width * height);
        using var withoutIslands = ScratchMemory.Rent<float>(width * height);
        for (var c = 0; c < planes.Length; c++)
        {
            ct.ThrowIfCancellationRequested();
            var with = withIslands.AsSpan();
            var without = withoutIslands.AsSpan();
            planes[c].CopyTo(with);
            planes[c].CopyTo(without);
            PushPullFill.Fill(with, width, height, beside, absent);
            PushPullFill.Fill(without, width, height, beside, silent);
            var given = Given(c);
            var inAll = all.AsSpan();
            var inHeld = held.AsSpan();
            for (var i = 0; i < filled.Count; i++)
            {
                var at = filled[i];
                var (level, sigma) = (Held(without[at], c, at), Math.Max(NoiseOf(c)[at], 1e-12));
                given[i] = Held(with[at], c, at) - level;
                inAll[i] += given[i] / sigma * (given[i] / sigma);
                inHeld[i] += (planes[c][at] - level) / sigma * (given[i] / sigma);
            }
        }

        // Region by region of what was given it goes from every colour where the holes there hold more than half of it: all colours were filled at once.
        using var places = ScratchMemory.Rent<int>(width * height);
        var place = places.AsSpan();
        place.Fill(-1);
        for (var i = 0; i < filled.Count; i++)
        {
            place[filled[i]] = i;
        }
        var (region, regionsAll, regionsHeld) = (new List<int>(), 0.0, 0.0);
        for (var start = 0; start < filled.Count; start++)
        {
            region.Clear();
            (regionsAll, regionsHeld) = (0.0, 0.0);
            Meet(start);
            for (var i = 0; i < region.Count; i++)
            {
                var (x, y) = (filled[region[i]] % width, filled[region[i]] / width);
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                {
                    for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                    {
                        Meet(place[ny * width + nx]);
                    }
                }
            }
            for (var c = 0; regionsHeld > regionsAll / 2 && c < planes.Length; c++)
            {
                var given = Given(c);
                foreach (var i in region)
                {
                    planes[c][filled[i]] -= given[i];
                }
            }
        }

        Span<float> Given(int c) => givenIn.AsSpan().Slice(c * filled.Count, filled.Count);

        Span<float> NoiseOf(int c) => noise.AsSpan().Slice(c * cells, cells);

        float Held(float level, int c, int at) => ceiling is { } top && IsOver(level, top[c][at], NoiseOf(c)[at]) ? top[c][at] : level;

        void Meet(int i)
        {
            if (i >= 0 && all.AsSpan()[i] is var gave && gave > LeastGiven * LeastGiven)
            {
                region.Add(i);
                regionsAll += gave;
                regionsHeld += held.AsSpan()[i];
                all.AsSpan()[i] = 0.0;
            }
        }
    }

    // Whether a fill's level lies further over the photo's than the noise explains.
    private static bool IsOver(float level, float top, float rms) => float.IsFinite(top) && level > top + CeilingSigma * rms;

    // The grain's level and the ceiling's margin are the rms map's, capped pixel by pixel by the noise the local
    // differences give: the map counts a crowded field's faint stars and a bright nebula's structure as noise
    // (in M42's core a fill sat 0.26 above data whose noise is a hundredth of that, inside a margin of three of
    // the map's sigmas).
    private static void Noise(ReadOnlySpan<float> plane, int width, int height, BitMatrix excluded, double fwhm, Span<float> rms)
    {
        var skyMap = BackgroundMap.Estimate(plane, width, height, excluded, new BackgroundMapOptions(BlockSize: PointSourceFinder.SkyBlockFor(fwhm)));
        skyMap.FillRms(rms);
        PointSourceFinder.CapByDifferenceNoise(rms, plane, width, height, excluded, PointSourceFinder.SkyBlockFor(fwhm));
    }

    /// <summary>Fills <paramref name="holes"/> in every plane in place; returns each channel's measured noise correlation.</summary>
    public static ImmutableArray<float> Fill(
        float[][] planes, int width, int height, BitMatrix holes, BitMatrix? absent, double fwhm, int seed, float[][]? ceiling, CancellationToken ct)
    {
        var correlation = new float[planes.Length];
        if (!holes.Any())
        {
            return correlation.ToImmutableArray();
        }
        var excluded = Either(holes, absent, width, height);
        using var noise = ScratchMemory.Rent<float>(width * height);
        for (var c = 0; c < planes.Length; c++)
        {
            ct.ThrowIfCancellationRequested();
            var plane = planes[c];
            var rms = noise.AsSpan();
            var (rho, k) = GrainRound(plane, width, height, holes, excluded, fwhm, rms, ct);
            correlation[c] = rho;
            PushPullFill.Fill(plane, width, height, holes, absent);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (!holes[y, x] || (absent is { } a && a[y, x]))
                    {
                        continue;
                    }
                    var at = y * width + x;
                    if (ceiling is { } top && IsOver(plane[at], top[c][at], rms[at]))
                    {
                        plane[at] = top[c][at];
                        continue;
                    }
                    plane[at] += GrainAt(rms[at], k, seed, c, x, y);
                }
            }
        }
        return correlation.ToImmutableArray();
    }

    /// <summary>
    /// Gives the levels that stand in <paramref name="holes"/> the grain of the plane round them, drawn as <see cref="Fill"/> draws its own: for a
    /// filling that was made on a plane of another grain (<see cref="ColoursOnGreen"/>).
    /// </summary>
    public static void AddGrain(
        Memory<float> plane, int width, int height, BitMatrix holes, BitMatrix? absent, double fwhm, int seed, int channel, CancellationToken ct)
    {
        if (!holes.Any())
        {
            return;
        }
        using var noise = ScratchMemory.Rent<float>(width * height);
        var values = plane.Span;
        var rms = noise.AsSpan();
        var (_, k) = GrainRound(plane, width, height, holes, Either(holes, absent, width, height), fwhm, rms, ct);
        for (var y = 0; y < height; y++)
        {
            for (var x = holes.NextSetBit(y, 0); x >= 0; x = holes.NextSetBit(y, x + 1))
            {
                if (absent?[y, x] != true)
                {
                    values[y * width + x] += GrainAt(rms[y * width + x], k, seed, channel, x, y);
                }
            }
        }
    }

    // The grain a plane has round its holes: how strong it is at each pixel, into rms, how alike two neighbours are, and what share of its neighbours'
    // draws each pixel takes for that.
    private static (float Rho, double K) GrainRound(
        ReadOnlyMemory<float> plane, int width, int height, BitMatrix holes, BitMatrix excluded, double fwhm, Span<float> rms, CancellationToken ct)
    {
        Noise(plane.Span, width, height, excluded, fwhm, rms);
        var rho = Math.Clamp(LagOneCorrelation(plane.Span, width, height, rms, excluded), 0f, 0.7f);
        var k = rho > 1e-3f ? (1.0 - Math.Sqrt(1.0 - 2.0 * rho * rho)) / (2.0 * rho) : 0.0;
        // What the second differences of the grain drawn by it spread by, at a sigma of 1.
        CapByTheGrainRound(rms, plane, width, height, holes, excluded, Math.Sqrt(6.0 - 8.0 * rho + 2.0 * k * k / (1.0 + 2.0 * k * k)), ct);
        return (rho, k);
    }

    private static float GrainAt(float rms, double k, int seed, int channel, int x, int y)
    {
        double g = 0;
        for (var j = -1; j <= 1; j++)
        {
            var ky = j == 0 ? 1.0 : k;
            for (var i = -1; i <= 1; i++)
            {
                var kx = i == 0 ? 1.0 : k;
                if (kx * ky != 0)
                {
                    g += kx * ky * HashGaussian(seed, channel, x + i, y + j);
                }
            }
        }
        return (float)(rms * g / (1.0 + 2.0 * k * k));
    }

    // Near a hole, the small islands of pixels far off what is round them, in one channel. The steep edge of a nebula and a filament are far off as well,
    // but no islands, and where it is mottled no spot of it stands out.
    internal static BitMatrix Islands(float[] plane, ReadOnlyMemory<float> rms, int width, int height, BitMatrix excluded, BitMatrix nearAHole, CancellationToken ct)
    {
        var (islands, judged) = (new BitMatrix(height, width), new BitMatrix(height, width));
        var (asked, farOff) = (new BitMatrix(height, width), new BitMatrix(height, width));
        var round = new float[(2 * IslandSurroundings + 1) * (2 * IslandSurroundings + 1)];
        var island = new List<(int X, int Y)>(MostInAnIsland + 1);
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                if (nearAHole[y, x] && !excluded[y, x] && !judged[y, x] && IsFarOff(x, y))
                {
                    Judge(x, y);
                }
            }
        }
        return islands;

        // Goes from pixel to pixel that touch until the island ends or is too large for one. What it meets that was judged before is of such a large one.
        void Judge(int x, int y)
        {
            island.Clear();
            Take(x, y);
            var isIsland = true;
            for (var i = 0; isIsland && i < island.Count; i++)
            {
                var (cx, cy) = island[i];
                for (var ny = Math.Max(0, cy - 1); ny <= Math.Min(height - 1, cy + 1); ny++)
                {
                    for (var nx = Math.Max(0, cx - 1); nx <= Math.Min(width - 1, cx + 1); nx++)
                    {
                        if (excluded[ny, nx] || !IsFarOff(nx, ny))
                        {
                            continue;
                        }
                        if (!judged[ny, nx])
                        {
                            Take(nx, ny);
                        }
                        else if (!island.Contains((nx, ny)))
                        {
                            isIsland = false;
                        }
                    }
                }
                isIsland &= island.Count <= MostInAnIsland;
            }
            var standsOut = false;
            for (var i = 0; isIsland && !standsOut && i < island.Count; i++)
            {
                standsOut = StandsOut(island[i].X, island[i].Y);
            }
            isIsland &= standsOut;
            foreach (var (ix, iy) in island)
            {
                islands[iy, ix] = isIsland;
            }
        }

        void Take(int x, int y)
        {
            judged[y, x] = true;
            island.Add((x, y));
        }

        bool IsFarOff(int x, int y)
        {
            if (!asked[y, x])
            {
                asked[y, x] = true;
                var known = KnownRound(x, y);
                var (at, sum) = (y * width + x, 0.0);
                foreach (var value in known)
                {
                    sum += value;
                }
                // Most pixels lie near the mean of those round them and need no more than that: an island moves it by less than half of its depth.
                var sigma = rms.Span[at];
                farOff[y, x] = Math.Abs(plane[at] - sum / known.Length) > IslandSigma / 2 * sigma
                    && Math.Abs(plane[at] - StatisticsHelper.MedianFast(known)) > IslandSigma * sigma;
            }
            return farOff[y, x];
        }

        // Far off by the scatter of the pixels round it too, which is wide where a nebula has small structure of its own.
        bool StandsOut(int x, int y)
        {
            var known = KnownRound(x, y);
            var middle = StatisticsHelper.MedianFast(known);
            foreach (ref var value in known)
            {
                value = Math.Abs(value - middle);
            }
            return Math.Abs(plane[y * width + x] - middle) > IslandSigma * SigmaOfAMad * StatisticsHelper.MedianFast(known);
        }

        // The known pixels of the square round one, itself among them, until the next is asked for.
        Span<float> KnownRound(int x, int y)
        {
            var count = 0;
            for (var ny = Math.Max(0, y - IslandSurroundings); ny <= Math.Min(height - 1, y + IslandSurroundings); ny++)
            {
                for (var nx = Math.Max(0, x - IslandSurroundings); nx <= Math.Min(width - 1, x + IslandSurroundings); nx++)
                {
                    if (!excluded[ny, nx])
                    {
                        round[count++] = plane[ny * width + nx];
                    }
                }
            }
            return round.AsSpan(0, count);
        }
    }

    // The whole of every hole with one of these pixels within EdgeReach of it.
    private static BitMatrix HolesBeside(BitMatrix pixels, BitMatrix holes, int width, int height)
    {
        var (near, beside) = (Either(pixels, null, width, height), new BitMatrix(height, width));
        near.DilateSquare(EdgeReach);
        var open = new Stack<(int X, int Y)>();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (near[y, x])
                {
                    Take(x, y);
                }
                while (open.TryPop(out var at))
                {
                    for (var i = 0; i < 9; i++)
                    {
                        Take(at.X + i % 3 - 1, at.Y + i / 3 - 1);
                    }
                }
            }
        }
        return beside;

        void Take(int x, int y)
        {
            if (x >= 0 && y >= 0 && x < width && y < height && holes[y, x] && !beside[y, x])
            {
                beside[y, x] = true;
                open.Push((x, y));
            }
        }
    }

    private static BitMatrix Either(BitMatrix one, BitMatrix? other, int width, int height)
    {
        var either = new BitMatrix(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                either[y, x] = one[y, x] || (other is { } o && o[y, x]);
            }
        }
        return either;
    }

    // Holds the grain to the photo's own just round each hole, by the second differences (a pixel against the two beside it), which a slope leaves
    // at nothing. The differences of neighbours, the cap before this one, count a slope as noise, and their cells reach what stands beside a
    // hole: over bright red nebula the grain was 1.5 times the photo's (half of 19 holes of 40 px and more, 2026-12-23), above Pismis 24's ridge
    // 2.3 times, a red speckle where a pair of stars had been.
    private static void CapByTheGrainRound(Span<float> rms, ReadOnlyMemory<float> plane, int width, int height, BitMatrix holes, BitMatrix excluded, double spread, CancellationToken ct)
    {
        var differences = new List<float>();
        for (var top = 0; top < height; top += GrainCell)
        {
            ct.ThrowIfCancellationRequested();
            for (var left = 0; left < width; left += GrainCell)
            {
                var (bottom, right) = (Math.Min(height, top + GrainCell), Math.Min(width, left + GrainCell));
                var reach = AnyHole(top, left, bottom, right) ? GrainReach : int.MaxValue;
                for (differences.Clear(); reach <= MostGrainReach && differences.Count < MinGrainDifferences; reach *= 2)
                {
                    differences.Clear();
                    Gather(Math.Max(1, top - reach), Math.Max(1, left - reach), Math.Min(height - 1, bottom + reach), Math.Min(width - 1, right + reach));
                }
                if (differences.Count < MinGrainDifferences)
                {
                    continue;
                }
                var most = (float)(PointSourceFinder.RobustSigmaOf(differences) / spread);
                for (var y = top; y < bottom && most > 0; y++)
                {
                    for (var x = left; x < right; x++)
                    {
                        if (holes[y, x])
                        {
                            rms[y * width + x] = Math.Min(rms[y * width + x], most);
                        }
                    }
                }
            }
        }

        bool AnyHole(int top, int left, int bottom, int right)
        {
            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    if (holes[y, x])
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        void Gather(int top, int left, int bottom, int right)
        {
            var values = plane.Span;
            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    if (excluded[y, x])
                    {
                        continue;
                    }
                    var at = y * width + x;
                    if (!excluded[y, x - 1] && !excluded[y, x + 1] && values[at - 1] - 2f * values[at] + values[at + 1] is var across && float.IsFinite(across))
                    {
                        differences.Add(across);
                    }
                    if (!excluded[y - 1, x] && !excluded[y + 1, x] && values[at - width] - 2f * values[at] + values[at + width] is var down && float.IsFinite(down))
                    {
                        differences.Add(down);
                    }
                }
            }
        }
    }

    // 1 - var(first difference) / (2 var) over present, unexcluded sky, both robust and in the rms map's units.
    private static float LagOneCorrelation(ReadOnlySpan<float> plane, int width, int height, ReadOnlySpan<float> rms, BitMatrix excluded)
    {
        var diffs = new List<float>();
        for (var y = 0; y < height; y += 2)
        {
            for (var x = 0; x + 1 < width; x += 2)
            {
                if (excluded[y, x] || excluded[y, x + 1] || !(rms[y * width + x] > 0))
                {
                    continue;
                }
                diffs.Add((plane[y * width + x + 1] - plane[y * width + x]) / rms[y * width + x]);
            }
        }
        var s = PointSourceFinder.RobustSigma(diffs.ToArray(), null, 1);
        return float.IsFinite(s) ? 1f - s * s / 2f : 0f;
    }

    // A standard normal from a counter-based hash (SplitMix64 then Box-Muller): the same pixel draws the same value on
    // any thread.
    private static double HashGaussian(int seed, int channel, int x, int y)
    {
        var key = unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL ^ ((ulong)(uint)channel << 58) ^ ((ulong)(uint)y << 29) ^ (uint)x);
        var a = SplitMix(ref key);
        var b = SplitMix(ref key);
        var u1 = ((a >> 11) + 0.5) / (1UL << 53);
        var u2 = (b >> 11) / (double)(1UL << 53);
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    private static ulong SplitMix(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
