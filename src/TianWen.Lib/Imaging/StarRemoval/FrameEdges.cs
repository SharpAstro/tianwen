using System;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>Weighs a small source against the row or column of pixels that it lies in, where a part of a stack's frames ends (#2936).</summary>
/// <remarks>
/// <para>Few frames of a stack reach its last rows, so those are brighter or darker than the photo beside them and up to ten times as noisy; and further in, where some
/// of the frames end, the sky steps down. The finder weighs a source against the sky and the noise of a block of the photo, and every peak of the noise in such a
/// row was a star: 410 of them in the first 8 rows of a photo of Orion, where 8 rows elsewhere hold 15.</para>
/// <para>Along the row the sky and the noise are the same everywhere: a star stands out of it, and a peak of the noise does not. Elsewhere that is no question to ask, for in
/// a crowd or on a nebula a faint star does not stand out of its row either.</para>
/// </remarks>
internal static class FrameEdges
{
    /// <summary>How near the photo's end is, or that of its data, for a source to be weighed against its row, in pixels.</summary>
    internal const int ReachPx = 10;

    // How far the row is read to either side, in star widths and in pixels at least, and how much of it beside the source is left out.
    private const double HalfLengthFwhm = 12.0, GapFwhm = 1.7, GapPx = 4.0;
    private const int LeastHalfLengthPx = 40, MostHalfLengthPx = 120;

    // With fewer pixels than this the row says nothing.
    private const int LeastPixels = 20;

    // A step: the level of the rows falls by so many noises of a pixel from one row to the next but one, and by so many times more than over the two rows before those and
    // the two after. A nebula seldom ends that sharply along a row of the sensor: looked for all over the photo it would have cost one in 16 of the stars that the
    // catalogue lacks in the Tarantula and the Lagoon, and none on four other photos. So it is asked near the photo's ends only, where it cost none of 185 on five.
    private const int StepWithinPx = 140;
    private const double LeastStep = 1.2, LeastSharpness = 3.0;

    /// <summary>
    /// How many noises of its own row the pixel at (<paramref name="x"/>, <paramref name="y"/>) stands over that row, or over its column where the photo's end or the
    /// step lies to a side; all of them as the finder reads them, smoothed to a star's width. NaN where neither is near, or where the row does not say.
    /// </summary>
    internal static double NoisesOverItsRow(ReadOnlySpan<float> light, int width, int height, BitMatrix? absent, int x, int y, double fwhm)
    {
        var photo = new Photo(light, width, height, absent, Math.Max(0.5, fwhm / 2.3548));
        var half = (int)Math.Clamp(HalfLengthFwhm * fwhm, LeastHalfLengthPx, MostHalfLengthPx);
        var gap = Math.Max(GapPx, GapFwhm * fwhm);
        var (toSide, toTopOrBottom) = (Math.Min(photo.EndAt(x, y, -1, 0), photo.EndAt(x, y, 1, 0)), Math.Min(photo.EndAt(x, y, 0, -1), photo.EndAt(x, y, 0, 1)));
        if (Math.Min(toSide, toTopOrBottom) <= ReachPx)
        {
            return photo.NoisesOver(new Line(x, y, IsRow: toTopOrBottom <= toSide), half, gap);
        }
        var noises = double.NaN;
        foreach (var line in (ReadOnlySpan<Line>)[new Line(x, y, IsRow: true), new Line(x, y, IsRow: false)])
        {
            var (across, size) = line.IsRow ? (y, height) : (x, width);
            if (Math.Min(across, size - 1 - across) <= StepWithinPx && photo.IsAboveAStep(line, half))
            {
                noises = double.IsNaN(noises) ? photo.NoisesOver(line, half, gap) : Math.Min(noises, photo.NoisesOver(line, half, gap));
            }
        }
        return noises;
    }

    // The row through a pixel, or the column.
    private readonly record struct Line(int X, int Y, bool IsRow)
    {
        public (int X, int Y) At(int along) => IsRow ? (X + along, Y) : (X, Y + along);

        public Line Beside(int across) => IsRow ? this with { Y = Y + across } : this with { X = X + across };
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

        // How far the pixel that the line goes through stands over the line, in the line's own noises; NaN where the line does not say.
        public double NoisesOver(Line line, int half, double gap)
        {
            Span<double> row = stackalloc double[(2 * MostHalfLengthPx) + 1];
            var read = 0;
            for (var along = -half; along <= half; along++)
            {
                if (Math.Abs(along) > gap && line.At(along) is var (x, y) && SmoothedAt(x, y) is var there && double.IsFinite(there))
                {
                    row[read++] = there;
                }
            }
            if (read < LeastPixels)
            {
                return double.NaN;
            }
            var (middle, spread) = StatisticsHelper.MedianAndMad(row[..read]);
            return spread > 0 ? (SmoothedAt(line.X, line.Y) - middle) / (StatisticsHelper.MAD_TO_SD * spread) : double.NaN;
        }

        // Whether the line lies on the upper side of a step that runs along it, within ReachPx.
        public bool IsAboveAStep(Line line, int half)
        {
            var least = LeastStep * NoiseOf(line, half);
            if (!(least > 0))
            {
                return false;
            }
            // The levels of the lines from so many on the one side to so many on the other; a step that far away is looked at to two lines past its foot.
            const int Beside = ReachPx + 4;
            Span<double> levels = stackalloc double[(2 * Beside) + 1];
            for (var across = -Beside; across <= Beside; across++)
            {
                levels[across + Beside] = LevelOf(line.Beside(across), half);
            }
            foreach (var side in (ReadOnlySpan<int>)[-1, 1])
            {
                for (var away = 0; away <= ReachPx; away++)
                {
                    var (before, top, foot, after) = (levels[Beside + (side * (away - 2))], levels[Beside + (side * away)], levels[Beside + (side * (away + 2))],
                        levels[Beside + (side * (away + 4))]);
                    if (top - foot >= Math.Max(least, LeastSharpness * Math.Max(Math.Abs(before - top), Math.Abs(foot - after))) && levels[Beside] - foot >= least)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // The middle of a line's pixels; NaN where it has too few.
        private double LevelOf(Line line, int half)
        {
            Span<double> pixels = stackalloc double[(2 * MostHalfLengthPx) + 1];
            var read = 0;
            for (var along = -half; along <= half; along++)
            {
                if (line.At(along) is var (x, y) && HasLight(x, y))
                {
                    pixels[read++] = _light[(y * width) + x];
                }
            }
            return read < LeastPixels ? double.NaN : StatisticsHelper.MedianFast(pixels[..read]);
        }

        // The noise of a line's pixels, by how much each differs from the next, so that no nebula and no star is in it.
        private double NoiseOf(Line line, int half)
        {
            Span<double> steps = stackalloc double[2 * MostHalfLengthPx];
            var read = 0;
            for (var along = -half; along < half; along++)
            {
                if (line.At(along) is var (x, y) && line.At(along + 1) is var (nextX, nextY) && HasLight(x, y) && HasLight(nextX, nextY))
                {
                    steps[read++] = _light[(nextY * width) + nextX] - _light[(y * width) + x];
                }
            }
            return read < LeastPixels ? double.NaN : StatisticsHelper.MAD_TO_SD * StatisticsHelper.MedianAndMad(steps[..read]).Mad / Math.Sqrt(2.0);
        }

        // The light at a pixel under the finder's filter, from the pixels that have any; NaN at one that has none.
        private double SmoothedAt(int x, int y)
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
