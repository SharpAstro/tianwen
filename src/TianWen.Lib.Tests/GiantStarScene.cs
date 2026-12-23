using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Tests;

/// <summary>
/// A drawn photo with one giant star on it and the same photo without it, noise and all, so what <see cref="GiantStarRemoval"/>
/// leaves can be held against the truth pixel by pixel: a sloping sky, a nebula beside the giant, a field of small stars, and the
/// giant's burnt middle, halo, rays, spikes and off-centre reflection.
/// </summary>
internal sealed class GiantStarScene
{
    /// <summary>The noise of the sky, one pixel of one colour.</summary>
    public const float Noise = 1e-4f;

    /// <summary>What the camera burns out at.</summary>
    public const float Ceiling = 0.9f;

    /// <summary>Four more giants, for one with a nebula of its own to be held against, or for enough burnt-out stars.</summary>
    public static readonly ImmutableArray<(double Dx, double Dy, double Share)> FourOthers = [(-360, -340, .9), (350, 365, .6), (-355, 345, 1.3), (365, -350, .7)];

    /// <summary>The sky at the photo's left edge.</summary>
    public const float Sky = 0.05f;
    private const double StarBeta = 3;

    public required int Size { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }
    public required float[][,] Photo { get; init; }
    public required float[][,] Truth { get; init; }
    public required ImmutableArray<(double X, double Y, double Peak)> Stars { get; init; }

    /// <summary>Draws something more on the photo and on the truth, in every colour: how high it stands over the sky by how far from its
    /// middle.</summary>
    public void Add(double x, double y, int reach, Func<double, double> height)
    {
        for (var py = Math.Max(0, (int)y - reach); py <= Math.Min(Size - 1, (int)y + reach); py++)
        {
            for (var px = Math.Max(0, (int)x - reach); px <= Math.Min(Size - 1, (int)x + reach); px++)
            {
                var more = height(Math.Sqrt(((px - x) * (px - x)) + ((py - y) * (py - y))));
                foreach (var plane in (float[][,])[.. Photo, .. Truth])
                {
                    plane[py, px] = (float)Math.Min(plane[py, px] + more, Ceiling);
                }
            }
        }
    }

    public Image PhotoImage => ImageOf(Photo);

    public Image TruthImage => ImageOf(Truth);

    public static Image ImageOf(float[][,] planes) => new(planes, BitDepth.Float32, Ceiling, 0f, 0f, new ImageMeta());

    /// <summary>Draws the scene.</summary>
    /// <param name="size">The photo's side.</param>
    /// <param name="channels">1 for a mono photo, 3 for a colour one.</param>
    /// <param name="spikes">Whether a spider's four spikes cross the giant.</param>
    /// <param name="reflection">Whether a faint off-centre disc lies on it.</param>
    /// <param name="stars">How many small stars.</param>
    /// <param name="nebula">How high a nebula 90 px from the giant stands over the sky, in units of the noise.</param>
    /// <param name="seed">What the noise and the stars are drawn from.</param>
    /// <param name="beside">A second giant this far from the first, with this share of its light and neither spikes nor a
    /// reflection; `Stays` for one the photo without the giant still holds.</param>
    /// <param name="starFwhm">How wide the photo draws a star, pixels.</param>
    /// <param name="bright">An ordinary star this far from the giant with its top at this share of the ceiling, which stays.</param>
    /// <param name="strength">How many times its usual light the giant has.</param>
    /// <param name="centred">A reflection centred on the giant, this wide and this many times the noise high.</param>
    /// <param name="lit">A nebula the giant lights, round about it: how wide (one sigma) and how many times the noise high in blue, less
    /// in the other colours. It stays.</param>
    /// <param name="others">More giants, this far from the first, each with this share of its light.</param>
    /// <param name="wisps">How much higher and lower than its middle the lit nebula's wisps stand, as a share of it. They run through the
    /// giant's place, 44 px from one to the next.</param>
    /// <param name="lobes">How much more and less light each giant has two and three times round it, as a share of its halo, each its own
    /// way: no two stars of a real photo have quite the same glow.</param>
    /// <param name="knot">A bright knot of the nebula this far from the giant: how wide (one sigma) and how many times the noise high. It
    /// stays.</param>
    public static GiantStarScene Draw(int size, int channels, bool spikes, bool reflection, int stars, double nebula, int seed,
        (double Dx, double Dy, double Share, bool Stays)? beside = null, double starFwhm = 2.6, (double Dx, double Dy, double Share)? bright = null,
        double strength = 1, (double RadiusPx, double Light)? centred = null, (double WidePx, double Light)? lit = null,
        ImmutableArray<(double Dx, double Dy, double Share)> others = default, double wisps = 0, double lobes = 0,
        (double Dx, double Dy, double WidePx, double Light)? knot = null)
    {
        others = others.IsDefault ? [] : others;
        var rng = new Random(seed);
        var (gx, gy) = ((size / 2) + 3.3, (size / 2) - 6.2);
        var field = ImmutableArray.CreateBuilder<(double X, double Y, double Peak)>(stars);
        while (field.Count < stars)
        {
            // Many faint ones and few bright ones, none in a giant's middle.
            var (x, y) = (rng.NextDouble() * size, rng.NextDouble() * size);
            if (Math.Sqrt(((x - gx) * (x - gx)) + ((y - gy) * (y - gy))) > 36
                && (beside is not { } b || Math.Sqrt(Math.Pow(x - gx - b.Dx, 2) + Math.Pow(y - gy - b.Dy, 2)) > 36)
                && others.All(o => Math.Sqrt(Math.Pow(x - gx - o.Dx, 2) + Math.Pow(y - gy - o.Dy, 2)) > 36))
            {
                field.Add((x, y, Math.Min(6 / Math.Pow(1 - rng.NextDouble(), 1 / .9), 2500)));
            }
        }

        // The share of the giant's light each colour gets, and of a star's.
        double[] giantColour = channels == 1 ? [strength] : [strength, .7 * strength, .45 * strength], starColour = channels == 1 ? [1] : [.8, 1, .9];
        double[] litColour = channels == 1 ? [1] : [.35, .7, 1];
        var phase = new double[24];
        for (var k = 0; k < phase.Length; k++)
        {
            phase[k] = rng.NextDouble() * 2 * Math.PI;
        }
        var (photo, truth) = (new float[channels][,], new float[channels][,]);
        for (var c = 0; c < channels; c++)
        {
            var own = new double[size, size];
            foreach (var (x, y, peak) in field)
            {
                Stamp(own, size, x, y, peak * starColour[c], starFwhm, reach: (int)(5.4 * starFwhm));
            }
            if (bright is { } strong)
            {
                Stamp(own, size, gx + strong.Dx, gy + strong.Dy, strong.Share * (Ceiling - Sky) / Noise * starColour[c], starFwhm, reach: 80);
            }
            (photo[c], truth[c]) = (new float[size, size], new float[size, size]);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var (dx, dy) = (x - gx, y - gy);
                    var r = Math.Sqrt((dx * dx) + (dy * dy));
                    // In units of the noise: a slope, a nebula 90 px from the giant, the small stars.
                    var (nx, ny) = (dx - 85, dy + 30);
                    var ground = (4.0 * x / size) + (nebula * Math.Exp(-((nx * nx) + (ny * ny)) / (2.0 * 45 * 45))) + own[y, x]
                        + (lit is { } glow ? litColour[c] * glow.Light * Math.Exp(-r * r / (2 * glow.WidePx * glow.WidePx)) * (1 + (wisps * Wisp(dx, dy))) : 0)
                        + (knot is { } one ? one.Light * Math.Exp(-(((dx - one.Dx) * (dx - one.Dx)) + ((dy - one.Dy) * (dy - one.Dy))) / (2 * one.WidePx * one.WidePx)) : 0);
                    var giant = giantColour[c] * GiantLight(dx, dy, r, spikes, reflection, phase, starFwhm, (lobes, .4))
                        + (centred is { } disc ? disc.Light / (1 + Math.Exp((r - disc.RadiusPx) / 3)) : 0);
                    var (second, stays) = (0.0, false);
                    if (beside is { } other)
                    {
                        var (ox, oy) = (dx - other.Dx, dy - other.Dy);
                        // Its rays are the telescope's, so they are the first one's.
                        second = other.Share * giantColour[c] * GiantLight(ox, oy, Math.Sqrt((ox * ox) + (oy * oy)), spikes: false, reflection: false, phase, starFwhm, (lobes, 1.7));
                        stays = other.Stays;
                    }
                    var rest = 0.0;
                    for (var k = 0; k < others.Length; k++)
                    {
                        var (ox, oy) = (dx - others[k].Dx, dy - others[k].Dy);
                        rest += others[k].Share * giantColour[c] * GiantLight(ox, oy, Math.Sqrt((ox * ox) + (oy * oy)), spikes, reflection: false, phase, starFwhm, (lobes, 3 + (2.1 * k)));
                    }
                    var noise = StarInjection.Gaussian(rng);
                    truth[c][y, x] = (float)Math.Min(Sky + (Noise * (ground + noise + (stays ? second : 0))), Ceiling);
                    photo[c][y, x] = (float)Math.Min(Sky + (Noise * (ground + noise + giant + second + rest)), Ceiling);
                }
            }
        }
        return new GiantStarScene { Size = size, X = gx, Y = gy, Photo = photo, Truth = truth, Stars = field.DrainToImmutable() };
    }

    // Wisps that run down to the right, a third as steep as they are long.
    private static double Wisp(double dx, double dy) => Math.Cos((2 * Math.PI * ((dy * .949) - (dx * .316)) / 44) + .9);

    private static double Moffat(double r, double fwhm)
    {
        var alpha = fwhm / (2 * Math.Sqrt(Math.Pow(2, 1 / StarBeta) - 1));
        return Math.Pow(1 + (r * r / (alpha * alpha)), -StarBeta);
    }

    private static void Stamp(double[,] plane, int size, double x, double y, double peak, double fwhm, int reach)
    {
        for (var py = Math.Max(0, (int)y - reach); py <= Math.Min(size - 1, (int)y + reach); py++)
        {
            for (var px = Math.Max(0, (int)x - reach); px <= Math.Min(size - 1, (int)x + reach); px++)
            {
                plane[py, px] += peak * Moffat(Math.Sqrt(((px - x) * (px - x)) + ((py - y) * (py - y))), fwhm);
            }
        }
    }

    // The giant in units of the noise: a star's own form far past the ceiling, a halo that falls as real ones do, fine rays in it,
    // and what the telescope adds. `own` is what this star's glow has that the others' have not: by how much, and which way.
    private static double GiantLight(double dx, double dy, double r, bool spikes, bool reflection, double[] phase, double starFwhm, (double Share, double Turn) own)
    {
        var angle = Math.Atan2(dy, dx);
        var rays = 0.0;
        for (var k = 0; k < phase.Length; k++)
        {
            rays += Math.Cos(((k + 6) * angle) + phase[k]);
        }
        var lobes = own.Share * (Math.Cos((2 * angle) + own.Turn) + (.6 * Math.Cos((3 * angle) - (2 * own.Turn))));
        var halo = 520 * Math.Pow(12 / Math.Max(r, 5), 2.4) * (1 + (.018 * rays) + lobes);
        var light = (2e6 * Moffat(r, starFwhm)) + halo;
        if (reflection)
        {
            // A disc 38 px wide, a little to the right of the star, its edge a pixel or two soft.
            var off = Math.Sqrt(((dx - 7) * (dx - 7)) + ((dy - 3) * (dy - 3)));
            light += 14 / (1 + Math.Exp((off - 38) / 1.2));
        }
        if (spikes)
        {
            foreach (var line in (double[])[.31, .31 + (Math.PI / 2)])
            {
                var (sin, cos) = Math.SinCos(line);
                var (along, across) = (Math.Abs((dx * cos) + (dy * sin)), (dy * cos) - (dx * sin));
                light += 900 * Math.Pow(20 / Math.Max(along, 10), 1.6) * Math.Exp(-across * across / (2 * 1.2 * 1.2));
            }
        }
        return light;
    }
}
