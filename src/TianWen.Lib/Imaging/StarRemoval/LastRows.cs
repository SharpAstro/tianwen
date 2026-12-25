using System;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>Weighs a small source near the end of a photo against the row or column of pixels that it lies in (#2936).</summary>
/// <remarks>
/// Few frames of a stack reach its last rows, so those are brighter or darker than the photo beside them and up to ten times as noisy. The finder weighs a source
/// against the sky and the noise of a block of the photo, and every peak of the noise in such a row was a star: 410 of them in the first 8 rows of a photo of
/// Orion, where 8 rows elsewhere hold 15. Along the row the noise is the same everywhere: a star stands out of it, and a peak of the noise does not.
/// </remarks>
internal static class LastRows
{
    /// <summary>How near the photo's end is, or that of its data, for a source to be weighed against its row, in pixels.</summary>
    internal const int ReachPx = 10;

    // How far the row is read to either side, in star widths and in pixels at least, and how much of it beside the source is left out.
    private const double HalfLengthFwhm = 12.0, GapFwhm = 1.7, GapPx = 4.0;
    private const int LeastHalfLengthPx = 40, MostHalfLengthPx = 120;

    // With fewer pixels than this the row says nothing.
    private const int LeastPixels = 20;

    /// <summary>
    /// How many noises of its own row the pixel at (<paramref name="x"/>, <paramref name="y"/>) stands over that row, or over its column where the nearest end lies
    /// to a side; all of them as the finder reads them, smoothed to a star's width. NaN where no end is near, or where the row does not say.
    /// </summary>
    internal static double NoisesOverItsRow(ReadOnlySpan<float> light, int width, int height, BitMatrix? absent, int x, int y, double fwhm)
    {
        var photo = new Photo(light, width, height, absent, Math.Max(0.5, fwhm / 2.3548));
        var (left, right, up, down) = (photo.EndAt(x, y, -1, 0), photo.EndAt(x, y, 1, 0), photo.EndAt(x, y, 0, -1), photo.EndAt(x, y, 0, 1));
        if (Math.Min(Math.Min(left, right), Math.Min(up, down)) > ReachPx)
        {
            return double.NaN;
        }
        var (alongX, alongY) = Math.Min(up, down) <= Math.Min(left, right) ? (1, 0) : (0, 1);
        var half = (int)Math.Clamp(HalfLengthFwhm * fwhm, LeastHalfLengthPx, MostHalfLengthPx);
        var gap = Math.Max(GapPx, GapFwhm * fwhm);
        Span<double> row = stackalloc double[(2 * MostHalfLengthPx) + 1];
        var read = 0;
        for (var k = -half; k <= half; k++)
        {
            if (Math.Abs(k) > gap && photo.SmoothedAt(x + (k * alongX), y + (k * alongY)) is var there && double.IsFinite(there))
            {
                row[read++] = there;
            }
        }
        if (read < LeastPixels)
        {
            return double.NaN;
        }
        var (middle, spread) = StatisticsHelper.MedianAndMad(row[..read]);
        return spread > 0 ? (photo.SmoothedAt(x, y) - middle) / (StatisticsHelper.MAD_TO_SD * spread) : double.NaN;
    }

    private readonly ref struct Photo(ReadOnlySpan<float> light, int width, int height, BitMatrix? absent, double sigma)
    {
        private readonly ReadOnlySpan<float> _light = light;

        // How many pixels away the photo or its data ends in one direction; past ReachPx where it goes on. What goes on behind it is a hole and no end.
        public int EndAt(int x, int y, int dx, int dy)
        {
            var end = ReachPx + 1;
            while (end > 1 && !HasLight(x + ((end - 1) * dx), y + ((end - 1) * dy)))
            {
                end--;
            }
            return end;
        }

        // The light at a pixel under the finder's filter, from the pixels that have any; NaN at one that has none.
        public double SmoothedAt(int x, int y)
        {
            if (!HasLight(x, y))
            {
                return double.NaN;
            }
            var reach = (int)Math.Ceiling(3.0 * sigma);
            var (sum, weight) = (0.0, 0.0);
            for (var dy = -reach; dy <= reach; dy++)
            {
                for (var dx = -reach; dx <= reach; dx++)
                {
                    if (HasLight(x + dx, y + dy))
                    {
                        var w = Math.Exp(-((dx * dx) + (dy * dy)) / (2.0 * sigma * sigma));
                        (sum, weight) = (sum + (w * _light[((y + dy) * width) + x + dx]), weight + w);
                    }
                }
            }
            return sum / weight;
        }

        private bool HasLight(int x, int y)
            => x >= 0 && y >= 0 && x < width && y < height && float.IsFinite(_light[(y * width) + x]) && !(absent is { } mask && mask[y, x]);
    }
}
