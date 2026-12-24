using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using TianWen.Lib.Imaging.Sources;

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

    /// <summary>Fills <paramref name="holes"/> in every plane in place; returns each channel's measured noise correlation.</summary>
    public static ImmutableArray<float> Fill(
        float[][] planes, int width, int height, BitMatrix holes, BitMatrix? absent, double fwhm, int seed, float[][]? ceiling, CancellationToken ct)
    {
        var correlation = new float[planes.Length];
        if (!holes.Any())
        {
            return correlation.ToImmutableArray();
        }
        var excluded = new BitMatrix(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                excluded[y, x] = holes[y, x] || (absent is { } a && a[y, x]);
            }
        }
        for (var c = 0; c < planes.Length; c++)
        {
            ct.ThrowIfCancellationRequested();
            var plane = planes[c];
            var skyMap = BackgroundMap.Estimate(plane, width, height, excluded, new BackgroundMapOptions(BlockSize: PointSourceFinder.SkyBlockFor(fwhm)));
            var rms = new float[plane.Length];
            skyMap.FillRms(rms);
            // The grain's level and the ceiling's margin are the rms map's, capped pixel by pixel by the noise the local
            // differences give: the map counts a crowded field's faint stars and a bright nebula's structure as noise
            // (in M42's core a fill sat 0.26 above data whose noise is a hundredth of that, inside a margin of three of
            // the map's sigmas).
            PointSourceFinder.CapByDifferenceNoise(rms, plane, width, height, excluded, PointSourceFinder.SkyBlockFor(fwhm));
            var rho = Math.Clamp(LagOneCorrelation(plane, width, height, rms, excluded), 0f, 0.7f);
            correlation[c] = rho;
            var k = rho > 1e-3f ? (1.0 - Math.Sqrt(1.0 - 2.0 * rho * rho)) / (2.0 * rho) : 0.0;
            var norm = 1.0 + 2.0 * k * k;
            // What the second differences of the grain drawn below spread by, at a sigma of 1.
            CapByTheGrainRound(rms, plane, width, height, holes, excluded, Math.Sqrt(6.0 - 8.0 * rho + 2.0 * k * k / norm), ct);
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
                    if (ceiling is { } top && float.IsFinite(top[c][at]) && plane[at] > top[c][at] + CeilingSigma * rms[at])
                    {
                        plane[at] = top[c][at];
                        continue;
                    }
                    double g = 0;
                    for (var j = -1; j <= 1; j++)
                    {
                        var ky = j == 0 ? 1.0 : k;
                        for (var i = -1; i <= 1; i++)
                        {
                            var kx = i == 0 ? 1.0 : k;
                            if (kx * ky != 0)
                            {
                                g += kx * ky * HashGaussian(seed, c, x + i, y + j);
                            }
                        }
                    }
                    plane[y * width + x] += (float)(rms[y * width + x] * g / norm);
                }
            }
        }
        return correlation.ToImmutableArray();
    }

    // Holds the grain to the photo's own just round each hole, by the second differences (a pixel against the two beside it), which a slope leaves
    // at nothing. The differences of neighbours, the cap before this one, count a slope as noise, and their cells reach what stands beside a
    // hole: over bright red nebula the grain was 1.5 times the photo's (half of 19 holes of 40 px and more, 2026-12-23), above Pismis 24's ridge
    // 2.3 times, a red speckle where a pair of stars had been.
    private static void CapByTheGrainRound(float[] rms, float[] plane, int width, int height, BitMatrix holes, BitMatrix excluded, double spread, CancellationToken ct)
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
            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    if (excluded[y, x])
                    {
                        continue;
                    }
                    var at = y * width + x;
                    if (!excluded[y, x - 1] && !excluded[y, x + 1] && plane[at - 1] - 2f * plane[at] + plane[at + 1] is var across && float.IsFinite(across))
                    {
                        differences.Add(across);
                    }
                    if (!excluded[y - 1, x] && !excluded[y + 1, x] && plane[at - width] - 2f * plane[at] + plane[at + width] is var down && float.IsFinite(down))
                    {
                        differences.Add(down);
                    }
                }
            }
        }
    }

    // 1 - var(first difference) / (2 var) over present, unexcluded sky, both robust and in the rms map's units.
    private static float LagOneCorrelation(float[] plane, int width, int height, float[] rms, BitMatrix excluded)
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
