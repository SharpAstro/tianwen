using System;
using TianWen.Lib.Geometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>A small source's top, and the light just past a star's own on its eight sides.</summary>
/// <param name="Top">The light at its middle, over a star's width.</param>
/// <param name="Middle">The light of the middle side: a neighbour on up to three of them does not show in it.</param>
/// <param name="Highest">The light of the highest side.</param>
/// <param name="Read">How many of the sides hold a pixel.</param>
internal readonly record struct SourceSides(double Top, double Middle, double Highest, int Read)
{
    /// <summary>How many sides there are.</summary>
    internal const int Count = 8;

    // How far out the sides are read, in the finder's widths and in pixels at least.
    private const double FromFwhm = 0.9, ToFwhm = 1.7, FromPx = 2.0, ToPx = 4.2;

    /// <summary>How far a source stands over its surroundings, by the middle one of its sides.</summary>
    internal double Own => Top - Middle;

    /// <summary>
    /// How far it stands over its highest side, by how far over the middle one: 1 for a star on an even sky, nothing on the edge of something as bright as
    /// itself, and next to nothing on a ridge. NaN where not every side was read, for the highest may be the one that is missing.
    /// </summary>
    internal double OverTheHighest => Read < Count ? double.NaN : Own > 0 ? (Top - Highest) / Own : double.NegativeInfinity;

    /// <summary>How far out <see cref="At"/> reads, in whole pixels.</summary>
    internal static int Reach(double fwhm) => (int)Math.Ceiling(Math.Max(ToPx, ToFwhm * fwhm)) + 1;

    /// <summary>
    /// Reads a source at (<paramref name="x"/>, <paramref name="y"/>) from the pixels of <paramref name="box"/> that hold light. Its top is as wide as the filter of
    /// <see cref="PointSourceFinder"/> for stars of <paramref name="fwhm"/> pixels, so how far it stands over its sides is in the finder's noises as well.
    /// </summary>
    internal static SourceSides At(ReadOnlySpan<float> light, int width, BitMatrix? absent, in PixelRect box, double x, double y, double fwhm)
    {
        var (from, to) = (Math.Max(FromPx, FromFwhm * fwhm), Math.Max(ToPx, ToFwhm * fwhm));
        Span<double> sum = stackalloc double[Count];
        Span<int> pixels = stackalloc int[Count];
        sum.Clear();
        pixels.Clear();
        var (top, weight, sigma) = (0.0, 0.0, Math.Max(0.5, fwhm / 2.3548));
        for (var py = box.Top; py < box.Bottom; py++)
        {
            for (var px = box.Left; px < box.Right; px++)
            {
                var (dx, dy) = (px - x, py - y);
                var r2 = (dx * dx) + (dy * dy);
                var here = light[(py * width) + px];
                if (r2 >= to * to || !float.IsFinite(here) || (absent is { } mask && mask[py, px]))
                {
                    continue;
                }
                if (r2 < from * from)
                {
                    var w = Math.Exp(-r2 / (2.0 * sigma * sigma));
                    (top, weight) = (top + (w * here), weight + w);
                    continue;
                }
                var side = (int)Math.Floor((Math.Atan2(dy, dx) * Count / (2.0 * Math.PI)) + Count + 0.5) % Count;
                sum[side] += here;
                pixels[side]++;
            }
        }
        var (read, highest) = (0, double.NegativeInfinity);
        for (var k = 0; k < Count; k++)
        {
            if (pixels[k] > 0)
            {
                sum[read] = sum[k] / pixels[k];
                highest = Math.Max(highest, sum[read++]);
            }
        }
        return new SourceSides(top / weight, read > 0 ? StatisticsHelper.MedianFast(sum[..read]) : double.NaN, highest, read);
    }
}
