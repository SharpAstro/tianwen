using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>One channel's glow row: how many stars, the median and 90th percentile of the summed excess, and the share over the threshold.</summary>
public readonly record struct GlowChannel(int Stars, double Median, double P90, double AbovePercent, double Threshold);

/// <summary>
/// The glow a star remover leaves AROUND bright stars on a whole master (#1871, #2693; the scorecard's <c>glow_ring.py</c>,
/// whose arithmetic this keeps to the bit). Per bright CLIPPED star of the INPUT (a connected patch at or above
/// <see cref="Clip"/> of the master's peak, no other bright patch within <see cref="Isolation"/> px, a compact core,
/// covered pixels all round it), per channel, input and plate are put in the export's stretch with the INPUT's
/// parameters; the excess is the stretched plate less its own 45-60 px ring's mean, summed over the 10-30 px annulus and
/// divided by the master's own noise in that stretch (the MAD of horizontal neighbour differences over covered pixels).
/// The unit is sigma-pixels, so a wide halo far below one sigma a pixel still counts as an eye sees it.
/// </summary>
/// <remarks>
/// <para>The stretch is the one <c>ChunkedNafnetRunner.ApplyInputStretch</c> had when the row was defined: unit = master
/// over its finite peak, per channel the minimum and the median of the shifted channel over COVERED pixels (finite and
/// not zero, unless the zero or NaN region is enclosed rather than reaching the border, judged per channel), then
/// PixInsight's MTF at the balance that takes that median to 0.25. It is kept as the row defined it, not as the product's
/// stretch has moved since, because the guards' bars were set against these numbers. The MTF is written out as the
/// Python evaluated it, unfused (<see cref="Image.MidtonesTransferFunction"/> fuses its multiply-adds).</para>
/// <para>The threshold of the share is fixed ONCE per master from the input's own stars
/// (<see cref="DeriveThreshold"/>: a tenth of the input's median halo per channel) and kept in the scorecard's config.</para>
/// </remarks>
public static class GlowRing
{
    public const double Inner = 10.0;
    public const double Outer = 30.0;
    public const double SkyInner = 45.0;
    public const double SkyOuter = 60.0;
    public const double Isolation = 60.0;
    public const double MaxCore = 15.0;
    public const double TargetMedian = 0.25;
    public const double MinCovered = 0.9;
    public const double Clip = 0.95;
    public const double Bright = 0.5;
    public const double DefaultDeriveFraction = 0.1;
    private const int Half = 60;
    private const int Side = (2 * Half) + 1;

    /// <summary>The stars found, and the summed excess of the plate and of the input itself per star and channel.</summary>
    public sealed record Measurement(ImmutableArray<(int Y, int X)> Stars, double[][] PlateExcess, double[][] InputExcess);

    /// <summary>Measures <paramref name="plate"/> against <paramref name="master"/> (a mono frame of either is read as three copies of its plane).</summary>
    public static Measurement Measure(Image master, Image plate)
    {
        var (width, height) = (master.Width, master.Height);
        if (plate.Width != width || plate.Height != height)
        {
            throw new ArgumentException($"The plate is {plate.Width}x{plate.Height}, the master {width}x{height}.", nameof(plate));
        }
        var m = Planes(master);
        var p = Planes(plate);
        var s = Parameters(m, width, height);
        var stars = SelectStars(m, width, height, s.Divisor, s.Covered);
        return new Measurement(stars, Excess(p, width, height, s, stars), Excess(m, width, height, s, stars));
    }

    /// <summary>The input's stretch, each channel's covered pixels and its noise in that stretch.</summary>
    internal sealed record Stretching(double Divisor, double[] Mins, double[] Betas, BitMatrix[] Covered, double[] Sigma)
    {
        /// <summary>A value of channel <paramref name="c"/> in the stretch.</summary>
        public double Apply(int c, double value) => Stretch(value, Divisor, Mins[c], Betas[c]);
    }

    /// <summary>The stretch <see cref="Measure"/> puts both images in, from the master (a mono one read as three planes).</summary>
    internal static Stretching Parameters(Image master) => Parameters(Planes(master), master.Width, master.Height);

    /// <summary>Pixels of the 10-30 px annulus the excess is summed over.</summary>
    internal static int AnnulusPixels()
    {
        var n = 0;
        for (var dy = -Half; dy <= Half; dy++)
        {
            for (var dx = -Half; dx <= Half; dx++)
            {
                n += InAnnulus((dy * dy) + (dx * dx)) ? 1 : 0;
            }
        }
        return n;
    }

    private static Stretching Parameters(float[][] m, int width, int height)
    {
        // The divisor: the largest finite value over every channel, never under the smallest normal double.
        var peak = double.NegativeInfinity;
        foreach (var plane in m)
        {
            foreach (var v in plane)
            {
                if (float.IsFinite(v) && v > peak)
                {
                    peak = v;
                }
            }
        }
        var divisor = Math.Max(peak, 2.2250738585072014E-308);

        var covered = new BitMatrix[3];
        var mins = new double[3];
        var betas = new double[3];
        for (var c = 0; c < 3; c++)
        {
            covered[c] = Covered(m[c], width, height);
            var unit = new List<double>(m[c].Length);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (covered[c][y, x])
                    {
                        unit.Add(m[c][(y * width) + x] / divisor);
                    }
                }
            }
            if (unit.Count == 0)
            {
                (mins[c], betas[c]) = (0.0, 0.5);
                continue;
            }
            var min = double.PositiveInfinity;
            foreach (var u in unit)
            {
                // numpy's min: NaN when any value is NaN.
                min = double.IsNaN(u) || double.IsNaN(min) ? double.NaN : Math.Min(min, u);
            }
            var shifted = new double[unit.Count];
            for (var i = 0; i < shifted.Length; i++)
            {
                shifted[i] = unit[i] - min;
            }
            var median = NumpyParity.MedianInPlace(shifted);
            mins[c] = min;
            betas[c] = median > 0 ? Image.MidtonesBalanceFor(median, TargetMedian) : 0.5;
        }

        var sigma = new double[3];
        for (var c = 0; c < 3; c++)
        {
            sigma[c] = NoiseSigma(m[c], width, height, covered[c], divisor, mins[c], betas[c]);
        }
        return new Stretching(divisor, mins, betas, covered, sigma);
    }

    /// <summary>The three rows <c>glow_ring.py</c> printed for a plate, in its wording, which the scorecard parses.</summary>
    public static IReadOnlyList<string> Lines(Measurement measurement, ReadOnlySpan<double> thresholds)
    {
        if (thresholds.Length != 3)
        {
            throw new ArgumentException("three thresholds, R, G and B", nameof(thresholds));
        }
        var lines = new List<string>(3);
        foreach (var (c, name) in new[] { (0, 'R'), (1, 'G'), (2, 'B') })
        {
            var row = Channel(measurement, c, thresholds[c]);
            lines.Add($"glow {name} n {row.Stars} median {PythonFormat.Fixed(row.Median, 3)} p90 {PythonFormat.Fixed(row.P90, 3)} " +
                      $"above {PythonFormat.Fixed(row.AbovePercent, 1)} % (threshold {PythonFormat.Fixed(row.Threshold, 4)})");
        }
        return lines;
    }

    /// <summary>One channel's row: the plate's summed excess over the stars, against <paramref name="threshold"/>.</summary>
    public static GlowChannel Channel(Measurement measurement, int channel, double threshold)
    {
        var column = new double[measurement.Stars.Length];
        var above = 0;
        for (var k = 0; k < column.Length; k++)
        {
            column[k] = measurement.PlateExcess[k][channel];
            if (column[k] > threshold)
            {
                above++;
            }
        }
        var median = NumpyParity.Median(column);
        var p90 = NumpyParity.Percentile(column, 90);
        var share = column.Length == 0 ? double.NaN : (double)above / column.Length * 100;
        return new GlowChannel(column.Length, median, p90, share, threshold);
    }

    /// <summary>
    /// The thresholds fixed once per master from its own stars: <paramref name="fraction"/> of the input's median summed
    /// excess per channel, and the two lines <c>glow_ring.py --derive-threshold</c> printed.
    /// </summary>
    public static (double[] Thresholds, IReadOnlyList<string> Lines) DeriveThreshold(Measurement own, double fraction = DefaultDeriveFraction)
    {
        var medians = new double[3];
        for (var c = 0; c < 3; c++)
        {
            var column = new double[own.Stars.Length];
            for (var k = 0; k < column.Length; k++)
            {
                column[k] = own.InputExcess[k][c];
            }
            medians[c] = NumpyParity.MedianInPlace(column);
        }
        var thresholds = new double[3];
        for (var c = 0; c < 3; c++)
        {
            thresholds[c] = fraction * medians[c];
        }
        var lines = new[]
        {
            $"{own.Stars.Length} stars; input halo median " + string.Join(' ', Array.ConvertAll(medians, static v => PythonFormat.Fixed(v, 2))),
            "glow threshold " + string.Join(' ', Array.ConvertAll(thresholds, static v => PythonFormat.Fixed(v, 4))),
        };
        return (thresholds, lines);
    }

    // A mono frame reads as three copies of its plane, as glow_ring.py's three_planes; a frame of more channels keeps its first three.
    private static float[][] Planes(Image image)
    {
        var planes = new float[3][];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = image.GetChannelSpan(image.ChannelCount == 1 ? 0 : c).ToArray();
        }
        return planes;
    }

    // Covered: not part of an absent region (non-finite or exactly zero, in this channel) that reaches the border, four-way.
    private static BitMatrix Covered(float[] plane, int width, int height)
    {
        var candidate = new BitMatrix(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var v = plane[(y * width) + x];
                if (!float.IsFinite(v) || v == 0f)
                {
                    candidate[y, x] = true;
                }
            }
        }
        var absent = Image.BorderConnected(candidate);
        var covered = new BitMatrix(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                covered[y, x] = !absent[y, x];
            }
        }
        return covered;
    }

    // glow_ring.py's stretch of one value: the MTF of (value / divisor - min) clipped at zero, unfused.
    private static double Stretch(double value, double divisor, double min, double beta)
    {
        var x = (value / divisor) - min;
        x = double.IsNaN(x) ? x : Math.Max(x, 0.0);
        var xc = double.IsNaN(x) ? x : Math.Min(Math.Max(x, 0.0), 1.0);
        return (beta - 1.0) * xc / ((((2.0 * beta) - 1.0) * xc) - beta);
    }

    // 1.4826 x the MAD of horizontal neighbour differences of the stretched input over covered pairs, over sqrt 2.
    private static double NoiseSigma(float[] plane, int width, int height, BitMatrix covered, double divisor, double min, double beta)
    {
        var differences = new List<double>(plane.Length);
        for (var y = 0; y < height; y++)
        {
            var previous = Stretch(plane[y * width], divisor, min, beta);
            for (var x = 1; x < width; x++)
            {
                var current = Stretch(plane[(y * width) + x], divisor, min, beta);
                if (covered[y, x] && covered[y, x - 1])
                {
                    differences.Add(current - previous);
                }
                previous = current;
            }
        }
        var d = differences.ToArray();
        var median = NumpyParity.Median(d);
        for (var i = 0; i < d.Length; i++)
        {
            d[i] = Math.Abs(d[i] - median);
        }
        return 1.4826 * NumpyParity.MedianInPlace(d) / Math.Sqrt(2);
    }

    private static ImmutableArray<(int Y, int X)> SelectStars(float[][] m, int width, int height, double divisor, BitMatrix[] covered)
    {
        // The channels' largest value over the divisor (NaN when any channel is NaN, as numpy's max).
        var unit = new double[width * height];
        for (var i = 0; i < unit.Length; i++)
        {
            double a = m[0][i], b = m[1][i], c = m[2][i];
            unit[i] = double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c) ? double.NaN : Math.Max(a, Math.Max(b, c)) / divisor;
        }
        var (labels, boxes) = Label(unit, width, height);
        var found = ImmutableArray.CreateBuilder<(int, int)>();
        for (var i = 1; i <= boxes.Count; i++)
        {
            var (x0, y0, x1, y1) = boxes[i - 1];
            long sumY = 0, sumX = 0, count = 0;
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    var k = (y * width) + x;
                    if (labels[k] == i && unit[k] >= Clip)
                    {
                        sumY += y - y0;
                        sumX += x - x0;
                        count++;
                    }
                }
            }
            if (count == 0)
            {
                continue;
            }
            var cy = (int)Math.Round((double)sumY / count, MidpointRounding.ToEven) + y0;
            var cx = (int)Math.Round((double)sumX / count, MidpointRounding.ToEven) + x0;
            if (cy < Half || cx < Half || cy >= height - Half || cx >= width - Half)
            {
                continue;
            }
            if (WiderThanCore(labels, width, i, x0, y0, x1, y1, cx, cy)
                || HasNeighbour(labels, width, i, cx, cy)
                || !CoveredRound(covered, cx, cy))
            {
                continue;
            }
            found.Add((cy, cx));
        }
        return found.ToImmutable();
    }

    private static bool WiderThanCore(int[] labels, int width, int label, int x0, int y0, int x1, int y1, int cx, int cy)
    {
        var limit = MaxCore * MaxCore;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                if (labels[(y * width) + x] == label)
                {
                    long dy = y - cy, dx = x - cx;
                    if ((dy * dy) + (dx * dx) > limit)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool HasNeighbour(int[] labels, int width, int label, int cx, int cy)
    {
        var limit = Isolation * Isolation;
        for (var dy = -Half; dy <= Half; dy++)
        {
            for (var dx = -Half; dx <= Half; dx++)
            {
                if ((dy * dy) + (dx * dx) >= limit)
                {
                    continue;
                }
                var l = labels[((cy + dy) * width) + cx + dx];
                if (l != 0 && l != label)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Every channel covered on at least MinCovered of the annulus and of the sky ring.
    private static bool CoveredRound(BitMatrix[] covered, int cx, int cy)
    {
        int annulus = 0, annulusCovered = 0, ring = 0, ringCovered = 0;
        for (var dy = -Half; dy <= Half; dy++)
        {
            for (var dx = -Half; dx <= Half; dx++)
            {
                var all = covered[0][cy + dy, cx + dx] && covered[1][cy + dy, cx + dx] && covered[2][cy + dy, cx + dx];
                var r2 = (dy * dy) + (dx * dx);
                if (InAnnulus(r2))
                {
                    annulus++;
                    annulusCovered += all ? 1 : 0;
                }
                if (InSkyRing(r2))
                {
                    ring++;
                    ringCovered += all ? 1 : 0;
                }
            }
        }
        return (double)annulusCovered / annulus >= MinCovered && (double)ringCovered / ring >= MinCovered;
    }

    // Radii are integer offsets' distances, so each bound is compared exactly on the squared distance.
    private static bool InAnnulus(int r2) => r2 >= Inner * Inner && r2 < Outer * Outer;

    private static bool InSkyRing(int r2) => r2 >= SkyInner * SkyInner && r2 < SkyOuter * SkyOuter;

    private static double[][] Excess(float[][] planes, int width, int height, Stretching s, ImmutableArray<(int Y, int X)> stars)
    {
        var result = new double[stars.Length][];
        var ring = new List<double>();
        var annulus = new List<double>();
        for (var k = 0; k < stars.Length; k++)
        {
            var (y, x) = stars[k];
            result[k] = new double[3];
            for (var c = 0; c < 3; c++)
            {
                ring.Clear();
                annulus.Clear();
                for (var dy = -Half; dy <= Half; dy++)
                {
                    for (var dx = -Half; dx <= Half; dx++)
                    {
                        var r2 = (dy * dy) + (dx * dx);
                        var inRing = InSkyRing(r2);
                        var inAnnulus = InAnnulus(r2);
                        if (!inRing && !inAnnulus)
                        {
                            continue;
                        }
                        var v = s.Apply(c, planes[c][((y + dy) * width) + x + dx]);
                        if (inRing && double.IsFinite(v))
                        {
                            ring.Add(v);
                        }
                        if (inAnnulus)
                        {
                            annulus.Add(v);
                        }
                    }
                }
                var sky = NumpyParity.Mean(ring.ToArray());
                var excess = new double[annulus.Count];
                for (var i = 0; i < excess.Length; i++)
                {
                    excess[i] = annulus[i] - sky;
                }
                result[k][c] = NumpyParity.NanSum(excess) / s.Sigma[c];
            }
        }
        return result;
    }

    // scipy's label at its default structure (four-way) of the values at or above Bright, numbered in raster order of
    // each region's first pixel, with each region's bounding box.
    private static (int[] Labels, List<(int X0, int Y0, int X1, int Y1)> Boxes) Label(double[] unit, int width, int height)
    {
        var labels = new int[unit.Length];
        var boxes = new List<(int, int, int, int)>();
        var stack = new Stack<int>();
        for (var start = 0; start < unit.Length; start++)
        {
            if (!(unit[start] >= Bright) || labels[start] != 0)
            {
                continue;
            }
            var label = boxes.Count + 1;
            var (x0, y0) = (start % width, start / width);
            var (x1, y1) = (x0, y0);
            labels[start] = label;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var k = stack.Pop();
                var (px, py) = (k % width, k / width);
                (x0, y0, x1, y1) = (Math.Min(x0, px), Math.Min(y0, py), Math.Max(x1, px), Math.Max(y1, py));
                Visit(k - width, py > 0);
                Visit(k + width, py < height - 1);
                Visit(k - 1, px > 0);
                Visit(k + 1, px < width - 1);
            }
            boxes.Add((x0, y0, x1, y1));

            void Visit(int n, bool inside)
            {
                if (inside && labels[n] == 0 && unit[n] >= Bright)
                {
                    labels[n] = label;
                    stack.Push(n);
                }
            }
        }
        return (labels, boxes);
    }
}
