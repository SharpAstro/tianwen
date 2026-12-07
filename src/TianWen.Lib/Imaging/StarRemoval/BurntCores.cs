using System;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// One burnt-out emission core a cell's synthetic background holds (<see cref="BurntCores"/>), in the cell's coordinates:
/// the window's centre (the cell's brightest nebula), its Gaussian sigma along both axes in pixels and its major axis's
/// angle, the drawn peak over the clip in the channel that clips first (<see cref="Over"/>, measured above the cell's sky),
/// the gain the nebula was raised by at the centre, which channel clips first, the cell's sky and each channel's clip on
/// the master's unit scale, and how many of the cell's pixels the clip flattened in any channel.
/// </summary>
public sealed record BurntCore(double X, double Y, double SigmaMajorPx, double SigmaMinorPx, double AngleRad, double Over, double Gain,
    int FirstClipped, ImmutableArray<double> Sky, ImmutableArray<double> Clip, int ClippedPixels);

/// <summary>
/// #2642's training half (docs/plans/star-remover-training.md, "A burnt-out emission core kept in the training truth"): in a
/// <see cref="Share"/> of the synthetic background's cells, the cell's own brightest nebula is raised until its first channel
/// reaches <see cref="MinOver"/> to <see cref="MaxOver"/> times that channel's clip, and the whole scene is then clipped per
/// channel the way a stack clips it, so the starless TARGET keeps a burnt-out core and the input holds the same core with
/// the stars on it, clipped with it. Before this no training cell's target stood at the top of the stretched range: of R8's
/// cache's input pixels at a stretched 0.98 or over (116,646 in red) the target kept 5, so a remover learns that anything
/// there is a star, and on the Orion core of C/2025 R3's frame (red clipped at the master's ceiling, green and blue at 0.88
/// and 0.92 stretched) it takes the core in all three channels alike, which the per-channel unstretch then paints green.
/// <para>The core is the nebula's own, not a drawn shape: inside an elliptical Gaussian window of <see cref="MinWindowWidths"/>
/// to <see cref="MaxWindowWidths"/> PSF widths (log-uniform; never a star's width) each channel's light above the cell's sky
/// is multiplied by one factor, largest at the centre, so every pixel keeps its colour and the nebula's texture is raised
/// with it. A cell whose brightest nebula does not stand <see cref="MinNebulaSigma"/> noise sigma above its sky has no
/// nebula to burn and gets none. Every number is drawn first from the caller's stream, a stream of its own, so with the
/// cores off every other draw of the export is the one it was, and a cell without a core is the cell.</para>
/// </summary>
public sealed class BurntCores
{
    /// <summary>The faintest and brightest core: its first channel's peak above the sky over that channel's clip above the
    /// sky, log-uniform. Under 1 the core is bright and unclipped; past 1 it is clipped there, and past the colour's ratio
    /// in the other channels too. About three draws in five clip (ln 2 / ln 6 of them do not).</summary>
    public const double MinOver = 0.5, MaxOver = 3.0;

    /// <summary>The window's Gaussian sigma along its major axis, in PSF FWHMs: never a star's width.</summary>
    public const double MinWindowWidths = 3.0, MaxWindowWidths = 12.0;

    /// <summary>The narrowest window, minor over major.</summary>
    public const double MinAxisRatio = 0.5;

    /// <summary>The cell's brightest nebula stands at least this many noise sigma above its sky, in the channel it stands
    /// highest in, or there is nothing to burn.</summary>
    public const double MinNebulaSigma = 20.0;

    /// <summary>The cell's sky per channel: this quantile of its level.</summary>
    public const double SkyQuantile = 0.1;

    /// <summary>The window's centre keeps this far from the cell's edges.</summary>
    public const int RimPx = 32;

    /// <summary>The window is cut where it falls under exp(-<see cref="WindowCutSigmas"/>^2 / 2).</summary>
    public const double WindowCutSigmas = 4.0;

    /// <param name="psfFwhm">The master's PSF width in pixels.</param>
    /// <param name="clips">Per channel the level a stack of this master clips at, on its unit scale (the channel's brightest
    /// pixel).</param>
    /// <param name="share">The share of cells that hold a core, in (0, 1].</param>
    public BurntCores(double psfFwhm, ImmutableArray<double> clips, double share)
    {
        if (!(psfFwhm > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(psfFwhm), psfFwhm, "a PSF width is positive");
        }
        if (clips.IsDefaultOrEmpty)
        {
            throw new ArgumentException("a burnt core needs each channel's clip", nameof(clips));
        }
        foreach (var clip in clips)
        {
            if (!(clip > 0) || !double.IsFinite(clip))
            {
                throw new ArgumentOutOfRangeException(nameof(clips), clip, "a clip is a positive level");
            }
        }
        if (!IsShare(share))
        {
            throw new ArgumentOutOfRangeException(nameof(share), share, "a share is in (0, 1]");
        }
        PsfFwhm = psfFwhm;
        Clips = clips;
        Share = share;
    }

    /// <summary>Whether <paramref name="share"/> is one the cores take, (0, 1].</summary>
    public static bool IsShare(double share) => share > 0 && share <= 1;

    /// <summary>The master's PSF width in pixels.</summary>
    public double PsfFwhm { get; }

    /// <summary>Per channel the level the scene is clipped at.</summary>
    public ImmutableArray<double> Clips { get; }

    /// <summary>The share of cells that hold a core.</summary>
    public double Share { get; }

    /// <summary>
    /// Draws a core into a <see cref="Share"/> of the cells from <paramref name="random"/>: raises the cell's brightest nebula in
    /// <paramref name="planes"/> (one <paramref name="size"/> px cell per channel, the noise-free level) and returns the core,
    /// or null for a cell without one. The planes are NOT clipped here: the caller draws the noise at the raised level and
    /// clips after (<see cref="ClipInPlace"/>), as a stack's subs clip.
    /// </summary>
    public BurntCore? AddTo(float[][] planes, int size, ReadOnlySpan<double> noiseSigma, Random random)
    {
        // Every number first, so the stream is the same whatever the cell holds.
        var holds = random.NextDouble() < Share;
        var over = MinOver * Math.Pow(MaxOver / MinOver, random.NextDouble());
        var major = PsfFwhm * MinWindowWidths * Math.Pow(MaxWindowWidths / MinWindowWidths, random.NextDouble());
        var minor = major * (MinAxisRatio + ((1 - MinAxisRatio) * random.NextDouble()));
        var angle = random.NextDouble() * Math.PI;
        if (!holds)
        {
            return null;
        }
        var channels = planes.Length;
        if (channels == 0 || size <= 2 * RimPx)
        {
            return null;
        }
        // A window that would not fit the cell is held to a sixth of it, so its 3-sigma reach stays inside.
        var cap = size / 6.0;
        if (major > cap)
        {
            minor *= cap / major;
            major = cap;
        }

        var sky = new double[channels];
        for (var c = 0; c < channels; c++)
        {
            sky[c] = Quantile(planes[c], SkyQuantile);
        }
        var (sx, sy, standing) = BrightestNebula(planes, size, sky, noiseSigma, Math.Max(1, (int)Math.Round(PsfFwhm)));
        if (!(standing >= MinNebulaSigma))
        {
            return null;
        }

        // The channel that clips first: the one whose nebula at the centre stands closest to its clip, above the sky.
        var spot = (sy * size) + sx;
        var first = -1;
        var best = 0.0;
        for (var c = 0; c < channels; c++)
        {
            var clip = c < Clips.Length ? Clips[c] : Clips[^1];
            var above = planes[c][spot] - sky[c];
            var room = clip - sky[c];
            if (above > 0 && room > 0 && above / room > best)
            {
                best = above / room;
                first = c;
            }
        }
        if (first < 0)
        {
            return null;
        }
        // The centre's light above the sky, raised to over times the clip's height above the sky; a nebula already that
        // bright is left as it is and only clipped.
        var gain = Math.Max(1.0, over / best);

        var (sin, cos) = Math.SinCos(angle);
        var reach = (int)Math.Ceiling(WindowCutSigmas * major);
        var cut = WindowCutSigmas * WindowCutSigmas;
        for (var y = Math.Max(0, sy - reach); y <= Math.Min(size - 1, sy + reach); y++)
        {
            for (var x = Math.Max(0, sx - reach); x <= Math.Min(size - 1, sx + reach); x++)
            {
                var dx = x - sx;
                var dy = y - sy;
                var u = ((dx * cos) + (dy * sin)) / major;
                var v = ((-dx * sin) + (dy * cos)) / minor;
                var r2 = (u * u) + (v * v);
                if (r2 >= cut)
                {
                    continue;
                }
                var factor = 1.0 + ((gain - 1.0) * Math.Exp(-0.5 * r2));
                var i = (y * size) + x;
                for (var c = 0; c < channels; c++)
                {
                    var above = planes[c][i] - sky[c];
                    if (above > 0)
                    {
                        planes[c][i] = (float)(sky[c] + (factor * above));
                    }
                }
            }
        }

        var clips = ImmutableArray.CreateBuilder<double>(channels);
        var clipped = 0;
        for (var c = 0; c < channels; c++)
        {
            clips.Add(c < Clips.Length ? Clips[c] : Clips[^1]);
        }
        for (var i = 0; i < size * size; i++)
        {
            for (var c = 0; c < channels; c++)
            {
                if (planes[c][i] >= clips[c])
                {
                    clipped++;
                    break;
                }
            }
        }
        return new BurntCore(sx, sy, major, minor, angle, over, gain, first, [.. sky], clips.MoveToImmutable(), clipped);
    }

    /// <summary>
    /// Clips every channel of <paramref name="planes"/> at its level in <paramref name="clips"/>, as a stack's sensor clips the
    /// sum of everything on a pixel; a NaN stays. Returns how many values it lowered.
    /// </summary>
    public static int ClipInPlace(float[][] planes, ReadOnlySpan<double> clips)
    {
        var lowered = 0;
        for (var c = 0; c < planes.Length; c++)
        {
            var clip = (float)(c < clips.Length ? clips[c] : clips[^1]);
            var plane = planes[c];
            for (var i = 0; i < plane.Length; i++)
            {
                if (plane[i] > clip)
                {
                    plane[i] = clip;
                    lowered++;
                }
            }
        }
        return lowered;
    }

    /// <summary><see cref="ClipInPlace(float[][], ReadOnlySpan{double})"/> for two-dimensional planes.</summary>
    public static int ClipInPlace(float[][,] planes, ReadOnlySpan<double> clips)
    {
        var lowered = 0;
        for (var c = 0; c < planes.Length; c++)
        {
            var clip = (float)(c < clips.Length ? clips[c] : clips[^1]);
            var plane = planes[c];
            for (var y = 0; y < plane.GetLength(0); y++)
            {
                for (var x = 0; x < plane.GetLength(1); x++)
                {
                    if (plane[y, x] > clip)
                    {
                        plane[y, x] = clip;
                        lowered++;
                    }
                }
            }
        }
        return lowered;
    }

    // The brightest spot of the cell's nebula inside the rim: each pixel's light above the sky in noise sigma, in the channel
    // it stands highest in, averaged over a box of half-width `half`, so one bright texture pixel does not choose it.
    private static (int X, int Y, double Standing) BrightestNebula(float[][] planes, int size, double[] sky, ReadOnlySpan<double> noiseSigma, int half)
    {
        var standing = new double[size * size];
        for (var i = 0; i < standing.Length; i++)
        {
            var s = double.NegativeInfinity;
            for (var c = 0; c < planes.Length; c++)
            {
                var noise = c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1];
                var v = planes[c][i];
                if (noise > 0 && float.IsFinite(v))
                {
                    s = Math.Max(s, (v - sky[c]) / noise);
                }
            }
            standing[i] = double.IsFinite(s) ? s : 0;
        }
        // A summed-area table for the box means.
        var sum = new double[(size + 1) * (size + 1)];
        for (var y = 0; y < size; y++)
        {
            var row = 0.0;
            for (var x = 0; x < size; x++)
            {
                row += standing[(y * size) + x];
                sum[((y + 1) * (size + 1)) + x + 1] = sum[(y * (size + 1)) + x + 1] + row;
            }
        }
        var (bx, by, bv) = (-1, -1, double.NegativeInfinity);
        for (var y = RimPx; y < size - RimPx; y++)
        {
            for (var x = RimPx; x < size - RimPx; x++)
            {
                int x0 = x - half, x1 = x + half + 1, y0 = y - half, y1 = y + half + 1;
                var box = sum[(y1 * (size + 1)) + x1] - sum[(y0 * (size + 1)) + x1] - sum[(y1 * (size + 1)) + x0] + sum[(y0 * (size + 1)) + x0];
                var mean = box / ((x1 - x0) * (y1 - y0));
                if (mean > bv)
                {
                    (bx, by, bv) = (x, y, mean);
                }
            }
        }
        return (bx, by, bv);
    }

    private static double Quantile(float[] plane, double q)
    {
        var finite = new float[plane.Length];
        var n = 0;
        foreach (var v in plane)
        {
            if (float.IsFinite(v))
            {
                finite[n++] = v;
            }
        }
        if (n == 0)
        {
            return 0;
        }
        var span = finite.AsSpan(0, n);
        span.Sort();
        return span[Math.Clamp((int)(q * (n - 1)), 0, n - 1)];
    }
}
