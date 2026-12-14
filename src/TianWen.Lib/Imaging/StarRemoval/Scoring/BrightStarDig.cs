using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>Whether a bright star's ring lies on smooth ground or on a gradient.</summary>
public enum DigGround
{
    Smooth,
    Gradient,
}

/// <summary>One bright star of an input master: its position (0-based), its peak in sky noise over its ring, its ground, and its colour (log10 of blue over red light).</summary>
public readonly record struct DigStar(int Y, int X, double PeakSigma, DigGround Ground, double Colour);

/// <summary>The bright stars of an input master, in raster order, and the master's sky noise.</summary>
public sealed record DigStars(ImmutableArray<DigStar> Stars, float Noise);

/// <summary>A plate's disc against its ring's plane at one position, in the ring's sigma, per channel and grey.</summary>
public readonly record struct DigValues(double R, double G, double B, double Grey);

/// <summary>One star of one arm: its master, the star, and the plate's values there.</summary>
public readonly record struct DigRow(string Master, DigStar Star, DigValues Dig);

/// <summary>A whole read: the printed lines, every arm's rows, and each watched star's values per arm.</summary>
public sealed record DigRead(
    IReadOnlyList<string> Lines,
    IReadOnlyDictionary<string, IReadOnlyList<DigRow>> Rows,
    IReadOnlyDictionary<(string Star, string Arm), DigValues> Watched);

/// <summary>
/// The dig a star remover leaves where a bright star was: per bright, isolated star of the INPUT master, the plate's disc
/// against the plane fitted to the plate's own ring, in that ring's sigma, so a dig reads negative. The owner flagged one
/// on NGC 253 (2026-12-15: "there's a black dot in R22 (both seeds) where the bright star was") and wants the model itself
/// not to dig, since StarXTerminator has no fill after it; R23's dig line is registered on this read (#2771). It is the
/// campaign's <c>dig_read.py</c>, kept to its arithmetic, so a line read through either prints the same digits.
/// </summary>
/// <remarks>
/// <para><b>The stars</b> are found in the input alone, so they are the same for every arm. Luminance is the mean of the
/// three planes. A star is a peak of the 3 x 3 mean of luminance that is the largest value within <see cref="RingOuter"/>
/// px (an 81 px square), <see cref="EdgeMargin"/> px or more from every edge, standing at least <see cref="BrightSigma"/>
/// sky noise over the median of its 22-40 px ring. Its ground is smooth when the ring's four quadrant medians lie within
/// <see cref="SmoothSpread"/> sky noise of each other, a gradient up to <see cref="GradientSpread"/>, and a star with any
/// ring pixel over <see cref="BrightSigma"/> sky noise is left out. The sky noise is 1.4826 times the median of the
/// half-sampled luminance less its 5 px median. The colour is log10 of the star's blue light over its red, each the sum
/// of its disc above its ring's median.</para>
/// <para><b>The dig</b>, per channel and grey: a plane is fitted by least squares to the plate's ring, refitted once
/// without the pixels past 3 sigma of the first fit, and the disc's mean less that plane is divided by the second fit's
/// sigma (1.4826 times the median absolute residual of the pixels it was fitted on).</para>
/// <para><b>To the script's digits:</b> a frame is read as the script read it (NaN to zero, infinities to the float32
/// limits; a mono frame as three copies of its plane), and what the script kept in float32 is float32 here: the
/// luminance and grey means, the 3 x 3 filter's output, the medians and the noise, the star's peak over its ring, the
/// spread and the colour's sums and logarithm. The plane fit and everything after it are double, as numpy's least
/// squares are.</para>
/// </remarks>
public static class BrightStarDig
{
    /// <summary>The disc's radius, in pixels.</summary>
    public const int DiscRadius = 8;

    /// <summary>The ring's inner radius, in pixels.</summary>
    public const int RingInner = 22;

    /// <summary>The ring's outer radius, and the isolation radius of a peak, in pixels.</summary>
    public const int RingOuter = 40;

    /// <summary>How far a star must be from every edge, in pixels.</summary>
    public const int EdgeMargin = 150;

    /// <summary>A star's least peak over its ring, and a ring pixel's most, in sky noise.</summary>
    public const float BrightSigma = 300f;

    /// <summary>The widest spread of the ring's quadrant medians on smooth ground, in sky noise.</summary>
    public const float SmoothSpread = 4f;

    /// <summary>The widest spread on a gradient; a star past it is left out.</summary>
    public const float GradientSpread = 60f;

    private const int Side = (2 * RingOuter) + 1;

    private static readonly (int Dy, int Dx)[] DiscOffsets = Offsets(static (dy, dx) => (dy * dy) + (dx * dx) <= DiscRadius * DiscRadius);

    private static readonly (int Dy, int Dx)[] RingOffsets =
        Offsets(static (dy, dx) => (dy * dy) + (dx * dx) is >= RingInner * RingInner and <= RingOuter * RingOuter);

    // Each ring pixel's quadrant, as the script numbers them: up-left, up-right, down-left, down-right.
    private static readonly int[] RingQuadrant = Array.ConvertAll(RingOffsets, static o => (o.Dy < 0 ? 0 : 2) + (o.Dx < 0 ? 0 : 1));

    /// <summary>The bright stars of <paramref name="input"/> (a mono frame is read as three copies of its plane).</summary>
    public static DigStars Find(Image input) => Find(Planes(input), input.Width, input.Height);

    /// <summary>The dig of <paramref name="plate"/> at (<paramref name="x"/>, <paramref name="y"/>), which must lie <see cref="RingOuter"/> px or more inside every edge.</summary>
    public static DigValues DigAt(Image plate, int x, int y) => DigAt(Planes(plate), plate.Width, x, y);

    /// <summary>
    /// Reads every master of <paramref name="set"/> and every arm's plate of it, and prints the read: the script's lines (each
    /// master's star count and sky noise, the smooth and gradient tables, the colour thirds), then the brightest tenth of
    /// smooth-ground stars (by peak, over every master of the set) and the watched stars.
    /// </summary>
    /// <exception cref="InvalidDataException">A file does not read as FITS, a plate is not its master's size, or a watched star is too near an edge.</exception>
    public static DigRead Run(DigSet set, Action<string>? progress = null)
    {
        var lines = new List<string>();
        var rows = set.Arms.ToDictionary(static a => a.Label, static _ => new List<DigRow>(), StringComparer.Ordinal);
        var watched = new Dictionary<(string Star, string Arm), DigValues>();
        var smoothPeaks = new List<double>();
        var smoothColours = new List<double>();
        foreach (var master in set.Masters)
        {
            var (input, width, height) = ReadPlanes(master.Path);
            var found = Find(input, width, height);
            var smooth = found.Stars.Count(static s => s.Ground == DigGround.Smooth);
            lines.Add($"{master.Name}: {smooth} smooth, {found.Stars.Length - smooth} on a gradient (sky noise {PythonFormat.Scientific(found.Noise, 2)})");
            progress?.Invoke(lines[^1]);
            foreach (var star in found.Stars.Where(static s => s.Ground == DigGround.Smooth))
            {
                smoothPeaks.Add(star.PeakSigma);
                smoothColours.Add(star.Colour);
            }
            var watch = set.Watch.Where(w => w.Master == master.Name).ToArray();
            foreach (var w in watch)
            {
                if (w.X < RingOuter || w.Y < RingOuter || w.X >= width - RingOuter || w.Y >= height - RingOuter)
                {
                    throw new InvalidDataException($"The watched star '{w.Name}' at ({w.X}, {w.Y}) is within {RingOuter} px of an edge of {master.Path} ({width}x{height}).");
                }
            }
            foreach (var arm in set.Arms)
            {
                if (!arm.Plates.TryGetValue(master.Name, out var platePath))
                {
                    continue;
                }
                var (plate, plateWidth, plateHeight) = ReadPlanes(platePath);
                if (plateWidth != width || plateHeight != height)
                {
                    throw new InvalidDataException($"The plate {platePath} is {plateWidth}x{plateHeight}, its master {master.Path} {width}x{height}.");
                }
                var list = rows[arm.Label];
                foreach (var star in found.Stars)
                {
                    list.Add(new DigRow(master.Name, star, DigAt(plate, width, star.X, star.Y)));
                }
                foreach (var w in watch)
                {
                    watched[(w.Name, arm.Label)] = DigAt(plate, width, w.X, w.Y);
                }
            }
        }

        foreach (var ground in new[] { DigGround.Smooth, DigGround.Gradient })
        {
            lines.Add(string.Empty);
            lines.Add($"# {GroundName(ground)} ground: per arm, the grey disc against the ring's plane, in the ring's sigma (a dig is negative)");
            lines.Add(TableHeader());
            foreach (var arm in set.Arms)
            {
                var grey = rows[arm.Label].Where(r => r.Star.Ground == ground).Select(static r => r.Dig.Grey).ToArray();
                if (grey.Length > 0)
                {
                    lines.Add(TableRow(arm.Label, grey, 0));
                }
            }
        }

        if (smoothColours.Count > 0)
        {
            // The script took the thirds from its first arm's rows, which are every master's stars when that arm covers them all.
            var lower = NumpyParity.Percentile(smoothColours.ToArray(), 33.3);
            var upper = NumpyParity.Percentile(smoothColours.ToArray(), 66.7);
            lines.Add(string.Empty);
            lines.Add($"# smooth ground by the star's colour (log10 B/R of its light; thirds at {PythonFormat.Fixed(lower, 2, plus: true)} and " +
                      $"{PythonFormat.Fixed(upper, 2, plus: true)}): per arm, the median R / G / B / grey of the disc against the ring's plane, in the ring's sigma");
            foreach (var (name, lo, hi) in new[] { ("bluest third", upper, 9.0), ("middle third", lower, upper), ("reddest third", -9.0, lower) })
            {
                lines.Add(string.Empty);
                lines.Add($"## {name}");
                foreach (var arm in set.Arms)
                {
                    var third = rows[arm.Label].Where(r => r.Star.Ground == DigGround.Smooth && lo <= r.Star.Colour && r.Star.Colour < hi).ToArray();
                    if (third.Length == 0)
                    {
                        continue;
                    }
                    var medians = new[]
                    {
                        NumpyParity.Median(third.Select(static r => r.Dig.R).ToArray()),
                        NumpyParity.Median(third.Select(static r => r.Dig.G).ToArray()),
                        NumpyParity.Median(third.Select(static r => r.Dig.B).ToArray()),
                        NumpyParity.Median(third.Select(static r => r.Dig.Grey).ToArray()),
                    };
                    var dug = third.Count(static r => r.Dig.Grey < -0.25);
                    lines.Add($"{arm.Label,-16} {third.Length,4} " + string.Join(" / ", medians.Select(static m => PythonFormat.Fixed(m, 2, plus: true))) +
                              $"   grey dug < -0.25: {PythonFormat.Fixed(100.0 * ((double)dug / third.Length), 0)}%");
                }
            }

            var threshold = NumpyParity.Percentile(smoothPeaks.ToArray(), 90);
            lines.Add(string.Empty);
            lines.Add($"# the brightest tenth of smooth-ground stars, peak {PythonFormat.Fixed(threshold, 1)} sky noise or more over the ring " +
                      $"({smoothPeaks.Count(p => p >= threshold)} stars): per arm, the grey disc against the ring's plane, in the ring's sigma");
            lines.Add(TableHeader());
            foreach (var arm in set.Arms)
            {
                var grey = rows[arm.Label].Where(r => r.Star.Ground == DigGround.Smooth && r.Star.PeakSigma >= threshold).Select(static r => r.Dig.Grey).ToArray();
                if (grey.Length > 0)
                {
                    lines.Add(TableRow(arm.Label, grey, 1));
                }
            }
        }

        if (set.Watch.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("# watched stars: per arm, R / G / B / grey of the disc against the ring's plane, in the ring's sigma");
            foreach (var w in set.Watch)
            {
                lines.Add(string.Empty);
                lines.Add($"## {w.Name} ({w.Master}, x {w.X}, y {w.Y})");
                foreach (var arm in set.Arms)
                {
                    if (watched.TryGetValue((w.Name, arm.Label), out var v))
                    {
                        lines.Add($"{arm.Label,-16} " + string.Join(" / ", new[] { v.R, v.G, v.B, v.Grey }.Select(static m => PythonFormat.Fixed(m, 2, plus: true))));
                    }
                }
            }
        }

        return new DigRead(lines, rows.ToDictionary(static p => p.Key, static p => (IReadOnlyList<DigRow>)p.Value, StringComparer.Ordinal), watched);
    }

    /// <summary>
    /// Writes every arm's rows as the script's <c>dig-rows.json</c> laid them out: per arm label, one array per star of master,
    /// ground, x, y, peak, [R, G, B, grey] and colour (a NaN as null).
    /// </summary>
    public static void WriteRows(DigRead read, Stream stream)
    {
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        foreach (var (arm, rows) in read.Rows)
        {
            writer.WriteStartArray(arm);
            foreach (var row in rows)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(row.Master);
                writer.WriteStringValue(GroundName(row.Star.Ground));
                writer.WriteNumberValue(row.Star.X);
                writer.WriteNumberValue(row.Star.Y);
                Number(writer, row.Star.PeakSigma);
                writer.WriteStartArray();
                Number(writer, row.Dig.R);
                Number(writer, row.Dig.G);
                Number(writer, row.Dig.B);
                Number(writer, row.Dig.Grey);
                writer.WriteEndArray();
                Number(writer, row.Star.Colour);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();

        static void Number(Utf8JsonWriter w, double v)
        {
            if (double.IsFinite(v))
            {
                w.WriteNumberValue(v);
            }
            else
            {
                w.WriteNullValue();
            }
        }
    }

    internal static DigStars Find(float[][] planes, int width, int height)
    {
        var lum = new float[width * height];
        for (var i = 0; i < lum.Length; i++)
        {
            lum[i] = (planes[0][i] + planes[1][i] + planes[2][i]) / 3f;
        }
        var noise = SkyNoise(lum, width, height);
        var peak = NumpyParity.UniformFilter(lum, width, height, 3);
        var top = NumpyParity.MaximumFilter(peak, width, height, Side);
        var bright = BrightSigma * noise;
        var ring = new float[RingOffsets.Length];
        var quadrants = new float[4][];
        var quadrantCounts = new int[4];
        foreach (var q in RingQuadrant)
        {
            quadrantCounts[q]++;
        }
        for (var q = 0; q < 4; q++)
        {
            quadrants[q] = new float[quadrantCounts[q]];
        }
        var disc = new float[DiscOffsets.Length];
        var flux = new float[3];
        var found = ImmutableArray.CreateBuilder<DigStar>();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var at = (y * width) + x;
                if (peak[at] != top[at] || y < EdgeMargin || x < EdgeMargin || y >= height - EdgeMargin || x >= width - EdgeMargin)
                {
                    continue;
                }
                Gather(lum, width, y, x, RingOffsets, ring);
                var ground = MedianOf(ring);
                if (peak[at] - ground < bright)
                {
                    continue;
                }
                Array.Clear(quadrantCounts);
                for (var k = 0; k < ring.Length; k++)
                {
                    var q = RingQuadrant[k];
                    quadrants[q][quadrantCounts[q]++] = ring[k];
                }
                var highest = float.NegativeInfinity;
                var lowest = float.PositiveInfinity;
                foreach (var quadrant in quadrants)
                {
                    var m = NumpyParity.MedianInPlace(quadrant);
                    highest = Math.Max(highest, m);
                    lowest = Math.Min(lowest, m);
                }
                var spread = (highest - lowest) / noise;
                var ringPeak = float.NegativeInfinity;
                foreach (var v in ring)
                {
                    ringPeak = Math.Max(ringPeak, v - ground);
                }
                if (spread > GradientSpread || ringPeak > bright)
                {
                    continue;
                }
                for (var c = 0; c < 3; c++)
                {
                    Gather(planes[c], width, y, x, RingOffsets, ring);
                    var level = MedianOf(ring);
                    Gather(planes[c], width, y, x, DiscOffsets, disc);
                    for (var k = 0; k < disc.Length; k++)
                    {
                        disc[k] = Math.Max(disc[k] - level, 0f);
                    }
                    flux[c] = NumpyParity.Sum((ReadOnlySpan<float>)disc);
                }
                found.Add(new DigStar(y, x, (peak[at] - ground) / noise, spread <= SmoothSpread ? DigGround.Smooth : DigGround.Gradient,
                    Colour(flux[2], flux[0])));
            }
        }
        return new DigStars(found.ToImmutable(), noise);
    }

    internal static DigValues DigAt(float[][] planes, int width, int x, int y)
    {
        var ring = new double[RingOffsets.Length];
        var disc = new double[DiscOffsets.Length];
        Span<double> result = stackalloc double[4];
        for (var c = 0; c < 4; c++)
        {
            for (var k = 0; k < ring.Length; k++)
            {
                ring[k] = Sample(planes, c, ((y + RingOffsets[k].Dy) * width) + x + RingOffsets[k].Dx);
            }
            for (var k = 0; k < disc.Length; k++)
            {
                disc[k] = Sample(planes, c, ((y + DiscOffsets[k].Dy) * width) + x + DiscOffsets[k].Dx);
            }
            result[c] = DiscAgainstRingPlane(ring, disc);
        }
        return new DigValues(result[0], result[1], result[2], result[3]);
    }

    /// <summary>A frame's three planes as the script read them: NaN to zero, infinities to the float32 limits, a mono frame three times.</summary>
    internal static float[][] Planes(Image image)
    {
        if (image.ChannelCount == 2)
        {
            throw new InvalidDataException("A frame of two channels is neither mono nor colour.");
        }
        var planes = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            var source = image.GetChannelSpan(image.ChannelCount == 1 ? 0 : c);
            var plane = new float[source.Length];
            for (var i = 0; i < plane.Length; i++)
            {
                var v = source[i];
                plane[i] = float.IsNaN(v) ? 0f : float.IsPositiveInfinity(v) ? float.MaxValue : float.IsNegativeInfinity(v) ? float.MinValue : v;
            }
            planes[c] = plane;
        }
        return planes;
    }

    private static (float[][] Planes, int Width, int Height) ReadPlanes(string path)
        => Image.TryReadFitsFile(path, out var image)
            ? (Planes(image), image.Width, image.Height)
            : throw new InvalidDataException($"Cannot read the FITS file {path}.");

    private static string GroundName(DigGround ground) => ground == DigGround.Smooth ? "smooth" : "gradient";

    private static string TableHeader() => $"{"arm",-16} {"stars",5} {"median",7} {"10th pct",9} {"dug < -0.25",12} {"dug < -0.5",11}";

    private static string TableRow(string label, double[] grey, int percentDecimals)
    {
        var dug25 = grey.Count(static g => g < -0.25);
        var dug50 = grey.Count(static g => g < -0.5);
        return $"{label,-16} {grey.Length,5} {PythonFormat.Fixed(NumpyParity.Median(grey), 2, 7, plus: true)} " +
               $"{PythonFormat.Fixed(NumpyParity.Percentile(grey, 10), 2, 9, plus: true)} " +
               $"{PythonFormat.Fixed(100.0 * ((double)dug25 / grey.Length), percentDecimals, 11)}% " +
               $"{PythonFormat.Fixed(100.0 * ((double)dug50 / grey.Length), percentDecimals, 10)}%";
    }

    // 1.4826 times the median of the half-sampled luminance less its 5 px median filter, in float32 as the script had it.
    private static float SkyNoise(float[] lum, int width, int height)
    {
        int smallWidth = (width + 1) / 2, smallHeight = (height + 1) / 2;
        var small = new double[smallWidth * smallHeight];
        for (var y = 0; y < smallHeight; y++)
        {
            for (var x = 0; x < smallWidth; x++)
            {
                small[(y * smallWidth) + x] = lum[(2 * y * width) + (2 * x)];
            }
        }
        var smoothed = NumpyParity.MedianFilter(small, smallWidth, smallHeight, 5);
        var residual = new float[small.Length];
        for (var i = 0; i < residual.Length; i++)
        {
            residual[i] = MathF.Abs((float)small[i] - (float)smoothed[i]);
        }
        return 1.4826f * NumpyParity.MedianInPlace(residual);
    }

    // log10 of the blue light over the red, each kept at 1e-9 or more as the script's max(fl, 1e-9) kept it.
    private static double Colour(float blue, float red)
    {
        const float Floor = 1e-9f;
        if (blue < Floor && red < Floor)
        {
            return 0.0;
        }
        return MathF.Log10(Math.Max(blue, Floor) / Math.Max(red, Floor));
    }

    private static float Sample(float[][] planes, int channel, int at)
        => channel < 3 ? planes[channel][at] : (planes[0][at] + planes[1][at] + planes[2][at]) / 3f;

    private static void Gather(float[] plane, int width, int y, int x, (int Dy, int Dx)[] offsets, float[] into)
    {
        for (var k = 0; k < offsets.Length; k++)
        {
            into[k] = plane[((y + offsets[k].Dy) * width) + x + offsets[k].Dx];
        }
    }

    private static float MedianOf(float[] values)
    {
        var copy = new float[values.Length];
        values.CopyTo(copy, 0);
        return NumpyParity.MedianInPlace(copy);
    }

    // The script's dig: lstsq of the ring on [1, x, y], once on every ring pixel and once on those within 3 sigma of that
    // fit, then the disc's mean less the second plane over the second fit's sigma.
    private static double DiscAgainstRingPlane(double[] ring, double[] disc)
    {
        var n = ring.Length;
        var ok = new bool[n];
        Array.Fill(ok, true);
        var residual = new double[n];
        var kept = new double[n];
        double c0 = 0, cx = 0, cy = 0, sigma = double.NaN;
        for (var pass = 0; pass < 2; pass++)
        {
            if (!TryFitPlane(ring, ok, out c0, out cx, out cy))
            {
                return double.NaN;
            }
            var m = 0;
            for (var k = 0; k < n; k++)
            {
                residual[k] = ring[k] - (c0 + (RingOffsets[k].Dx * cx) + (RingOffsets[k].Dy * cy));
                if (ok[k])
                {
                    kept[m++] = Math.Abs(residual[k]);
                }
            }
            sigma = 1.4826 * NumpyParity.MedianInPlace(kept.AsSpan(0, m));
            for (var k = 0; k < n; k++)
            {
                ok[k] = Math.Abs(residual[k]) < 3 * sigma;
            }
        }
        if (!(sigma > 0))
        {
            return double.NaN;
        }
        var excess = new double[disc.Length];
        for (var k = 0; k < disc.Length; k++)
        {
            excess[k] = disc[k] - (c0 + (DiscOffsets[k].Dx * cx) + (DiscOffsets[k].Dy * cy));
        }
        return NumpyParity.Mean(excess) / sigma;
    }

    // Least squares of the kept ring pixels on [1, x, y] through the normal equations, solved with partial pivoting.
    private static bool TryFitPlane(double[] ring, bool[] ok, out double c0, out double cx, out double cy)
    {
        double s1 = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0, sv = 0, sxv = 0, syv = 0;
        for (var k = 0; k < ring.Length; k++)
        {
            if (!ok[k])
            {
                continue;
            }
            double x = RingOffsets[k].Dx, y = RingOffsets[k].Dy, v = ring[k];
            s1 += 1;
            sx += x;
            sy += y;
            sxx += x * x;
            sxy += x * y;
            syy += y * y;
            sv += v;
            sxv += x * v;
            syv += y * v;
        }
        (c0, cx, cy) = (0, 0, 0);
        if (s1 < 3)
        {
            return false;
        }
        double[,] a = { { s1, sx, sy, sv }, { sx, sxx, sxy, sxv }, { sy, sxy, syy, syv } };
        for (var col = 0; col < 3; col++)
        {
            var pivot = col;
            for (var row = col + 1; row < 3; row++)
            {
                if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col]))
                {
                    pivot = row;
                }
            }
            if (a[pivot, col] == 0)
            {
                return false;
            }
            if (pivot != col)
            {
                for (var j = 0; j < 4; j++)
                {
                    (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
                }
            }
            for (var row = col + 1; row < 3; row++)
            {
                var f = a[row, col] / a[col, col];
                for (var j = col; j < 4; j++)
                {
                    a[row, j] -= f * a[col, j];
                }
            }
        }
        var z = new double[3];
        for (var row = 2; row >= 0; row--)
        {
            var s = a[row, 3];
            for (var j = row + 1; j < 3; j++)
            {
                s -= a[row, j] * z[j];
            }
            z[row] = s / a[row, row];
        }
        (c0, cx, cy) = (z[0], z[1], z[2]);
        return true;
    }

    private static (int Dy, int Dx)[] Offsets(Func<int, int, bool> keep)
    {
        var offsets = new List<(int, int)>();
        for (var dy = -RingOuter; dy <= RingOuter; dy++)
        {
            for (var dx = -RingOuter; dx <= RingOuter; dx++)
            {
                if (keep(dy, dx))
                {
                    offsets.Add((dy, dx));
                }
            }
        }
        return [.. offsets];
    }
}
