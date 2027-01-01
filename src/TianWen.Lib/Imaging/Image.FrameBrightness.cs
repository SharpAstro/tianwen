using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>A star of a raw mosaic: where it stands on it, and its light over the sky round it in red, green and blue.</summary>
internal readonly record struct StarLight(Vector2 At, Vector3 Light);

/// <summary>How bright a raw mosaic shows its sky and its stars, in red, green and blue: what one frame of a field is compared with another by (<see cref="SharedContrast"/>).</summary>
/// <param name="Sky">Its sky over its pedestal, the median of the colour's photosites.</param>
/// <param name="Noise">How far one photosite of that sky scatters.</param>
/// <param name="Stars">Its stars that can be compared, the brightest first: they stand by themselves and are not burnt out.</param>
internal sealed record FrameBrightness(Vector3 Sky, Vector3 Noise, ImmutableArray<StarLight> Stars);

public partial class Image
{
    /// <summary>
    /// A star's light is added up out to so many of its frame's half-flux diameters. In diameters and not in pixels, for the seeing changes over a night, and a fixed circle would hold less
    /// of a star's light when it does. What lies further out (0.1 % of a Gaussian, 7 % of a star with the wings of a Moffat profile of 3) is the same share in every frame. Twice the diameter
    /// brings in more of the sky's noise than of the star: over 31 lights of an Orion night blue then lay 1.2 % off a smooth course and not 0.9.
    /// </summary>
    private const float StarLightReach = 1.5f;

    private const float LeastStarLightReachPx = 4f, MostStarLightReachPx = 12f;

    /// <summary>The ring in which the sky round a star is read begins a pixel beyond its light and is so wide.</summary>
    private const int StarLightRingPx = 4;

    /// <summary>Of so many stars, the brightest, the light is read. On those 31 lights 670 said a frame's share to 0.5 % in red and green and 0.9 in blue, 100 to 0.8 and 1.2.</summary>
    private const int MostStarLights = 1000;

    /// <summary>So many differences between neighbours say a colour's noise to a few thousandths.</summary>
    private const int NoiseDifferences = 30_000;

    /// <summary>
    /// Reads how bright this raw mosaic shows its sky and <paramref name="stars"/>, colour by colour. A star's light is the sum of the colour's photosites round it, each standing for the pixels
    /// of its cell. A narrow star has more or less of it by where it stands between them, which many stars together have not (<see cref="ColourSums"/> has the same to say of their places).
    /// </summary>
    /// <param name="stars">The stars found on it.</param>
    /// <exception cref="ArgumentException">This is no mosaic.</exception>
    internal FrameBrightness BrightnessOf(StarList stars)
    {
        if (!IsCfaMosaic)
        {
            throw new ArgumentException($"A frame's brightness by colour is read off its mosaic; this one has {ChannelCount} channel(s), {imageMeta.SensorType}.", nameof(stars));
        }

        var sky = Normalizer.ComputeCfaStats(this);
        var pattern = imageMeta.SensorType.GetBayerPatternMatrix(imageMeta.BayerOffsetX & 1, imageMeta.BayerOffsetY & 1);
        return new FrameBrightness(new Vector3(Over(sky.Red), Over(sky.Green), Over(sky.Blue)), NoiseByColour(pattern), StarLights(stars, pattern));

        static float Over(NormalizationStats of) => of.PerChannelMedian[0] - of.PerChannelFloor[0];
    }

    private ImmutableArray<StarLight> StarLights(StarList stars, int[,] pattern)
    {
        var candidates = OffsetCandidates(stars, ChannelOffsetOptions.Default);
        if (candidates.Count == 0)
        {
            return [];
        }

        var plane = GetChannelSpan(0);
        var (width, height) = (Width, Height);
        var taken = Math.Min(candidates.Count, MostStarLights);
        var sizes = new float[taken];
        for (var i = 0; i < taken; i++)
        {
            sizes[i] = candidates[i].HFD;
        }
        var reach = Math.Clamp(StarLightReach * StatisticsHelper.MedianFast(sizes), LeastStarLightReachPx, MostStarLightReachPx);
        var (within, from, to) = (reach * reach, (reach + 1f) * (reach + 1f), (reach + 1f + StarLightRingPx) * (reach + 1f + StarLightRingPx));
        var half = (int)MathF.Ceiling(reach + 1f + StarLightRingPx);
        var read = ImmutableArray.CreateBuilder<StarLight>(taken);
        var ring = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            ring[c] = new float[((2 * half) + 1) * ((2 * half) + 1)];
        }

        Span<int> inRing = stackalloc int[3];
        Span<int> inside = stackalloc int[3];
        Span<double> light = stackalloc double[3];
        for (var i = 0; i < candidates.Count && read.Count < MostStarLights; i++)
        {
            var star = candidates[i];
            var (x, y) = ((int)MathF.Round(star.XCentroid), (int)MathF.Round(star.YCentroid));
            if (x < half || y < half || x + half >= width || y + half >= height || IsSaturatedAt(0, star.XCentroid, star.YCentroid))
            {
                continue;
            }

            inRing.Clear();
            inside.Clear();
            light.Clear();
            for (var py = y - half; py <= y + half; py++)
            {
                var row = plane.Slice(py * width, width);
                for (var px = x - half; px <= x + half; px++)
                {
                    var away = ((px - star.XCentroid) * (px - star.XCentroid)) + ((py - star.YCentroid) * (py - star.YCentroid));
                    if (away > to)
                    {
                        continue;
                    }
                    var colour = pattern[py & 1, px & 1];
                    if (away <= within)
                    {
                        light[colour] += row[px];
                        inside[colour]++;
                    }
                    else if (away >= from && !float.IsNaN(row[px]))
                    {
                        ring[colour][inRing[colour]++] = row[px];
                    }
                }
            }

            var shown = Vector3.Zero;
            for (var c = 0; c < 3; c++)
            {
                // Half of the pixels are green and a quarter each red and blue: a photosite stands for two, or for four.
                shown[c] = inRing[c] == 0
                    ? float.NaN
                    : (float)((light[c] - (inside[c] * (double)StatisticsHelper.MedianFast(ring[c].AsSpan(0, inRing[c])))) * (c == (int)CfaChannel.Green ? 2 : 4));
            }
            // Not a number where a photosite of it has no data.
            if (float.IsFinite(shown.X + shown.Y + shown.Z))
            {
                read.Add(new StarLight(new Vector2(star.XCentroid, star.YCentroid), shown));
            }
        }
        return read.ToImmutable();
    }

    /// <summary>The noise of each colour's photosites, from how far one stands off the next of its colour in the row: a sky that slopes adds next to nothing to that.</summary>
    private Vector3 NoiseByColour(int[,] pattern)
    {
        var plane = GetChannelSpan(0);
        var (width, height) = (Width, Height);
        var noise = Vector3.Zero;
        // Rows of two, evenly spread, so many that a place of the pattern gives half of the differences of green, and red's or blue's one place all of theirs.
        var pairs = Math.Max(1, height / 2);
        var every = Math.Max(1, (int)((long)pairs * (width / 2) / NoiseDifferences));
        using var room = ScratchMemory.Rent<float>(2 * ((pairs / every) + 1) * ((width / 2) + 1));
        var differences = room.AsSpan();
        for (var c = 0; c < 3; c++)
        {
            var count = 0;
            for (var pair = every / 2; pair < pairs; pair += every)
            {
                for (var down = 0; down < 2 && (2 * pair) + down < height; down++)
                {
                    var y = (2 * pair) + down;
                    if (pattern[down, 0] != c && pattern[down, 1] != c)
                    {
                        continue;
                    }
                    var row = plane.Slice(y * width, width);
                    for (var x = pattern[down, 0] == c ? 0 : 1; x + 2 < width; x += 2)
                    {
                        var off = MathF.Abs(row[x + 2] - row[x]);
                        if (!float.IsNaN(off))
                        {
                            differences[count++] = off;
                        }
                    }
                }
            }
            // A difference holds the noise of two.
            noise[c] = count == 0 ? float.NaN : Scatter(differences[..count]) / MathF.Sqrt(2f);
        }
        return noise;
    }

    /// <summary>
    /// How far <paramref name="off"/>, distances in any order, scatter, which it reorders. What lies more than three times that off is no noise but the side of a star or of a nebula's core, and a
    /// second look goes without it: where such places were a fourteenth of a drawn frame, one look read a tenth too much and the second 2 %.
    /// </summary>
    private static float Scatter(Span<float> off)
    {
        var most = 3f * StatisticsHelper.MAD_TO_SD * StatisticsHelper.MedianFast(off);
        var near = 0;
        foreach (var each in off)
        {
            if (each <= most)
            {
                off[near++] = each;
            }
        }
        return StatisticsHelper.MedianFast(off[..near]) * StatisticsHelper.MAD_TO_SD;
    }
}
