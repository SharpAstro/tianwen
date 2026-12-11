using System;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// One burnt-out emission core a cell's synthetic background holds (<see cref="BurntCores"/>), in the cell's coordinates:
/// the window's centre (the cell's brightest smoothed nebula), its Gaussian sigma along both axes in pixels and its major
/// axis's angle, the drawn height in the channel that clips first (<see cref="Over"/>: the centre's level above the cell's
/// sky over that channel's clip above the sky), the scale the smoothed nebula was added at, the centre's smoothed nebula in
/// noise sigma before, which channel clips first, the cell's sky and each channel's clip on the master's unit scale, how
/// many of the cell's pixels the noise-free core put at or past a clip in any channel, how many lumps beside the main one
/// the window holds, and the dark lane's depth (0 for none).
/// </summary>
public sealed record BurntCore(double X, double Y, double SigmaMajorPx, double SigmaMinorPx, double AngleRad, double Over, double Gain,
    double NebulaSigma, int FirstClipped, ImmutableArray<double> Sky, ImmutableArray<double> Clip, int ClippedPixels,
    int Lumps = 0, double LaneDepth = 0);

/// <summary>
/// #2642's training half (docs/plans/star-remover-training.md, "A burnt-out emission core kept in the training truth"): in a
/// <see cref="Share"/> of the synthetic background's cells, the cell's own brightest nebula is raised until its first channel
/// stands <see cref="MinOver"/> to <see cref="MaxOver"/> times that channel's clip, and the whole scene is then clipped per
/// channel as a stack clips it, so the starless TARGET keeps a burnt-out core and the input holds the same core with the
/// stars on it, clipped with it. Before this no training cell's target stood at the top of the stretched range: of R8's
/// cache's input pixels at a stretched 0.98 or over (116,646 in red) the target kept 5, so a remover learns that anything
/// there is a star; on the Orion core of C/2025 R3's frame (red clipped at the master's ceiling, green and blue at 0.88 and
/// 0.92 stretched) it takes the core in all three channels alike, and the per-channel unstretch then paints it green.
/// <para>The core is the nebula's own: the cell's light above its sky, smoothed with a Gaussian of
/// <see cref="SmoothWidths"/> PSF widths (so no compact knot or star-sized lump is raised), is added back at one scale inside
/// a window centred on that smoothed nebula's brightest pixel: an elliptical Gaussian of <see cref="MinWindowWidths"/> to
/// <see cref="MaxWindowWidths"/> PSF widths (log-uniform) with up to <see cref="MaxLumps"/> smaller lumps beside it, and in
/// <see cref="LaneShare"/> of the cores a dark lane across it (the Orion core's bay is one), so a core is irregular as real
/// ones are and never a star's round profile. Every added pixel has the smoothed nebula's colour there, and the nebula
/// round the core rises with it, as round a real burnt core. A cell whose smoothed nebula nowhere stands
/// <see cref="MinNebulaSigma"/> noise sigma above its sky has none to burn and gets no core. Every number is drawn first from
/// the caller's stream, a stream of its own, so with the cores off every other draw of the export is the one it was, and a
/// cell without a core is the cell.</para>
/// </summary>
public sealed class BurntCores
{
    /// <summary>The faintest and brightest core: its first channel's level above the sky at the centre over that channel's
    /// clip above the sky, log-uniform. Under 1 the core is bright and unclipped; past 1 it is clipped there, and past the
    /// colour's ratio in the other channels too. About three draws in five clip (ln 2 / ln 6 of them do not).</summary>
    public const double MinOver = 0.5, MaxOver = 3.0;

    /// <summary>The window's Gaussian sigma along its major axis, in PSF FWHMs: never a star's width.</summary>
    public const double MinWindowWidths = 3.0, MaxWindowWidths = 12.0;

    /// <summary>The narrowest window, minor over major.</summary>
    public const double MinAxisRatio = 0.5;

    /// <summary>The Gaussian sigma, in PSF FWHMs, the nebula is smoothed with before it is raised: a star-sized knot falls
    /// under a twentieth of its peak and only structure wider than a star is raised.</summary>
    public const double SmoothWidths = 2.0;

    /// <summary>The cell's smoothed nebula stands at least this many noise sigma above its sky somewhere inside the rim, in
    /// the channel it stands highest in, or there is nothing to burn. On the probe export of two L-Quad nebula sessions
    /// (eta Carinae and the Eagle of 2026-05) 36 % of the cells reach it.</summary>
    public const double MinNebulaSigma = 5.0;

    /// <summary>The cell's sky per channel: this quantile of its level.</summary>
    public const double SkyQuantile = 0.1;

    /// <summary>The window's centre keeps this far from the cell's edges.</summary>
    public const int RimPx = 32;

    /// <summary>The window is cut where it falls under exp(-<see cref="WindowCutSigmas"/>^2 / 2).</summary>
    public const double WindowCutSigmas = 4.0;

    /// <summary>The most lumps beside the main one (0 to this, uniform). A lump is an elliptical Gaussian of
    /// <see cref="MinLumpScale"/> to 1 times the main one's size, centred up to <see cref="MaxLumpOffset"/> main sigmas
    /// from the centre, at <see cref="MinLumpWeight"/> to 1 of its weight.</summary>
    public const int MaxLumps = 3;

    /// <summary>A lump's smallest size against the main one, its farthest centre in main sigmas, its smallest weight.</summary>
    public const double MinLumpScale = 0.35, MaxLumpOffset = 1.5, MinLumpWeight = 0.3;

    /// <summary>The share of cores with a dark lane across them, the lane's depth range (the light it takes at its axis), its
    /// Gaussian sigma range in main sigmas (never a hairline: the probe's first lanes, at 0.15 to 0.4, read as a scratch),
    /// and its axis's distance from the centre in minor sigmas.</summary>
    public const double LaneShare = 0.5, MinLaneDepth = 0.5, MaxLaneDepth = 0.9, MinLaneWidth = 0.3, MaxLaneWidth = 0.8,
        MinLaneOffset = 0.3, MaxLaneOffset = 1.2;

    /// <summary>How many numbers <see cref="AddTo"/> takes from its stream, always.</summary>
    public const int NumbersDrawn = 5 + 1 + (MaxLumps * 6) + 6;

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
    /// Draws a core into a <see cref="Share"/> of the cells from <paramref name="random"/>: raises the cell's brightest smoothed
    /// nebula in <paramref name="planes"/> (one <paramref name="size"/> px cell per channel, the noise-free level) and returns
    /// the core, or null for a cell without one. The planes are NOT clipped here: the caller draws the noise at the raised
    /// level and clips after (<see cref="ClipInPlace(float[][], ReadOnlySpan{double})"/>), as a stack's subs clip. With
    /// <paramref name="tile"/> (R15's context) the planes are a wider square round the cell's tile: the core is placed in the
    /// tile, in its coordinates, on the tile's own sky and its brightest smoothed nebula inside the tile's rim, as a cell drawn
    /// alone places it, and raised over the whole square; its clipped pixels are the tile's.
    /// </summary>
    public BurntCore? AddTo(float[][] planes, int size, ReadOnlySpan<double> noiseSigma, Random random, TileInDraw? tile = null)
    {
        // Every number first, so the stream is the same whatever the cell holds.
        var holds = random.NextDouble() < Share;
        var over = MinOver * Math.Pow(MaxOver / MinOver, random.NextDouble());
        var major = PsfFwhm * MinWindowWidths * Math.Pow(MaxWindowWidths / MinWindowWidths, random.NextDouble());
        var minor = major * (MinAxisRatio + ((1 - MinAxisRatio) * random.NextDouble()));
        var angle = random.NextDouble() * Math.PI;
        var lumps = Math.Min(MaxLumps, (int)(random.NextDouble() * (MaxLumps + 1)));
        // Each lump: its centre's distance and direction from the main one, its size, axis ratio, angle and weight; all
        // MaxLumps are drawn, used or not.
        Span<double> lump = stackalloc double[MaxLumps * 6];
        for (var k = 0; k < lump.Length; k++)
        {
            lump[k] = random.NextDouble();
        }
        var hasLane = random.NextDouble() < LaneShare;
        var laneDepth = MinLaneDepth + ((MaxLaneDepth - MinLaneDepth) * random.NextDouble());
        var laneWidthUnit = MinLaneWidth + ((MaxLaneWidth - MinLaneWidth) * random.NextDouble());
        var laneOffsetUnit = (MinLaneOffset + ((MaxLaneOffset - MinLaneOffset) * random.NextDouble())) * (random.NextDouble() < 0.5 ? -1 : 1);
        var laneAngle = random.NextDouble() * Math.PI;
        var channels = planes.Length;
        var on = tile ?? TileInDraw.Whole(size);
        if (!holds || channels == 0 || on.TileSize <= 2 * RimPx)
        {
            return null;
        }
        // A window that would not fit the cell is held to a sixth of it, so its 3-sigma reach stays inside.
        var cap = on.TileSize / 6.0;
        if (major > cap)
        {
            minor *= cap / major;
            major = cap;
        }

        var sky = new double[channels];
        var nebula = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            sky[c] = Quantile(tile is null ? planes[c] : OnTile(planes[c], size, on), SkyQuantile);
            nebula[c] = SmoothedAbove(planes[c], size, sky[c], SmoothWidths * PsfFwhm);
        }

        // The centre: the smoothed nebula's brightest pixel inside the rim, in noise sigma in the channel it stands highest in.
        var (sx, sy, standing) = (-1, -1, double.NegativeInfinity);
        for (var y = RimPx; y < on.TileSize - RimPx; y++)
        {
            for (var x = RimPx; x < on.TileSize - RimPx; x++)
            {
                var i = on.Index(x, y, size);
                for (var c = 0; c < channels; c++)
                {
                    var noise = c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1];
                    if (noise > 0 && nebula[c][i] / noise > standing)
                    {
                        (sx, sy, standing) = (x, y, nebula[c][i] / noise);
                    }
                }
            }
        }
        if (!(standing >= MinNebulaSigma))
        {
            return null;
        }

        // The channel that clips first: the one whose smoothed nebula at the centre stands highest against its clip.
        var spot = on.Index(sx, sy, size);
        var first = -1;
        var best = 0.0;
        for (var c = 0; c < channels; c++)
        {
            var room = Clip(c) - sky[c];
            if (nebula[c][spot] > 0 && room > 0 && nebula[c][spot] / room > best)
            {
                best = nebula[c][spot] / room;
                first = c;
            }
        }
        if (first < 0)
        {
            return null;
        }
        // The scale the smoothed nebula is added at, so the first channel's level at the centre stands `over` times its clip
        // above the sky; a nebula already that bright gets nothing added and is only clipped.
        var room0 = Clip(first) - sky[first];
        var gain = Math.Max(0.0, ((over * room0) - (planes[first][spot] - sky[first])) / nebula[first][spot]);

        // The window: the main ellipse at the centre and its lumps, normalised to 1 at the centre; then the lane.
        var parts = new (double X, double Y, double Major, double Minor, double Sin, double Cos, double Weight)[1 + lumps];
        var (sin, cos) = Math.SinCos(angle);
        parts[0] = (sx, sy, major, minor, sin, cos, 1.0);
        for (var k = 0; k < lumps; k++)
        {
            var at = lump.Slice(k * 6, 6);
            var (ds, dc) = Math.SinCos(2 * Math.PI * at[1]);
            var scale = MinLumpScale + ((1 - MinLumpScale) * at[2]);
            var lumpMajor = major * scale;
            var lumpMinor = lumpMajor * (MinAxisRatio + ((1 - MinAxisRatio) * at[3]));
            var (ls, lc) = Math.SinCos(at[4] * Math.PI);
            parts[k + 1] = (sx + (MaxLumpOffset * at[0] * major * dc), sy + (MaxLumpOffset * at[0] * major * ds), lumpMajor, lumpMinor, ls, lc,
                MinLumpWeight + ((1 - MinLumpWeight) * at[5]));
        }
        var cut = WindowCutSigmas * WindowCutSigmas;
        double Window(int x, int y)
        {
            var w = 0.0;
            foreach (var p in parts)
            {
                var dx = x - p.X;
                var dy = y - p.Y;
                var u = ((dx * p.Cos) + (dy * p.Sin)) / p.Major;
                var v = ((-dx * p.Sin) + (dy * p.Cos)) / p.Minor;
                var r2 = (u * u) + (v * v);
                if (r2 < cut)
                {
                    w += p.Weight * Math.Exp(-0.5 * r2);
                }
            }
            return w;
        }
        var atCentre = Window(sx, sy);
        var (laneSin, laneCos) = Math.SinCos(laneAngle);
        var laneWidth = laneWidthUnit * major;
        var laneOffset = laneOffsetUnit * minor;
        var reach = (int)Math.Ceiling((WindowCutSigmas + MaxLumpOffset) * major);
        // The core is in the tile's coordinates (tx, ty); x and y walk the square round it.
        for (var y = Math.Max(0, sy + on.OffsetY - reach); y <= Math.Min(size - 1, sy + on.OffsetY + reach); y++)
        {
            var ty = y - on.OffsetY;
            for (var x = Math.Max(0, sx + on.OffsetX - reach); x <= Math.Min(size - 1, sx + on.OffsetX + reach); x++)
            {
                var tx = x - on.OffsetX;
                var window = Window(tx, ty);
                if (window <= 0)
                {
                    continue;
                }
                window /= atCentre;
                if (hasLane)
                {
                    // Distance from the lane's axis: a line at laneAngle, laneOffset from the centre.
                    var across = ((tx - sx) * -laneSin) + ((ty - sy) * laneCos) - laneOffset;
                    window *= 1.0 - (laneDepth * Math.Exp(-0.5 * across * across / (laneWidth * laneWidth)));
                }
                var w = gain * window;
                var i = (y * size) + x;
                for (var c = 0; c < channels; c++)
                {
                    if (float.IsFinite(planes[c][i]))
                    {
                        planes[c][i] = (float)(planes[c][i] + (w * nebula[c][i]));
                    }
                }
            }
        }

        var clips = ImmutableArray.CreateBuilder<double>(channels);
        for (var c = 0; c < channels; c++)
        {
            clips.Add(Clip(c));
        }
        var clipped = 0;
        for (var t = 0; t < on.TileSize * on.TileSize; t++)
        {
            var i = on.Index(t % on.TileSize, t / on.TileSize, size);
            for (var c = 0; c < channels; c++)
            {
                if (planes[c][i] >= clips[c])
                {
                    clipped++;
                    break;
                }
            }
        }
        return new BurntCore(sx, sy, major, minor, angle, over, gain, standing, first, [.. sky], clips.MoveToImmutable(), clipped,
            lumps, hasLane ? laneDepth : 0.0);
    }

    private double Clip(int c) => c < Clips.Length ? Clips[c] : Clips[^1];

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

    /// <summary>
    /// A plane's light above <paramref name="sky"/>, held at zero under it, smoothed with a separable Gaussian of
    /// <paramref name="sigmaPx"/> (cut at three sigma; the edge mirrors). A NaN counts as the sky.
    /// </summary>
    internal static float[] SmoothedAbove(float[] plane, int size, double sky, double sigmaPx)
    {
        var radius = Math.Max(1, (int)Math.Ceiling(3.0 * sigmaPx));
        var kernel = new double[(2 * radius) + 1];
        var total = 0.0;
        for (var k = -radius; k <= radius; k++)
        {
            kernel[k + radius] = Math.Exp(-0.5 * k * k / (sigmaPx * sigmaPx));
            total += kernel[k + radius];
        }
        for (var k = 0; k < kernel.Length; k++)
        {
            kernel[k] /= total;
        }
        var above = new float[size * size];
        for (var i = 0; i < above.Length; i++)
        {
            var v = plane[i];
            above[i] = float.IsFinite(v) && v > sky ? (float)(v - sky) : 0f;
        }
        var rows = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var s = 0.0;
                for (var k = -radius; k <= radius; k++)
                {
                    s += kernel[k + radius] * above[(y * size) + Mirror(x + k, size)];
                }
                rows[(y * size) + x] = (float)s;
            }
        }
        var smoothed = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var s = 0.0;
                for (var k = -radius; k <= radius; k++)
                {
                    s += kernel[k + radius] * rows[(Mirror(y + k, size) * size) + x];
                }
                smoothed[(y * size) + x] = (float)s;
            }
        }
        return smoothed;
    }

    private static int Mirror(int i, int size)
    {
        if (size == 1)
        {
            return 0;
        }
        while (i < 0 || i >= size)
        {
            i = i < 0 ? -i : (2 * (size - 1)) - i;
        }
        return i;
    }

    // The tile's own pixels of a square round it, row-major.
    private static float[] OnTile(float[] plane, int size, TileInDraw at)
    {
        var tile = new float[at.TileSize * at.TileSize];
        for (var y = 0; y < at.TileSize; y++)
        {
            plane.AsSpan(at.Index(0, y, size), at.TileSize).CopyTo(tile.AsSpan(y * at.TileSize, at.TileSize));
        }
        return tile;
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
