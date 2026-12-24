using System;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// The two greens of a colour camera, brought to one level where the sensor holds them at two (#2922).
/// </summary>
/// <remarks>
/// <para><b>Why.</b> A demosaic takes both for one colour, so a step between them goes into the demosaiced green row by row. It is the same in
/// every frame, so stacking makes it stand out instead of averaging it away: the ASI462MC's greens stand 0.22 of a pixel's noise apart, and the
/// stack of 280 of its frames (Helix, 2024-08-18) had neighbouring rows a third of its noise apart in green.</para>
/// <para><b>Only where they surely stand apart</b> (<see cref="LeastApart"/>). On one night of each other colour camera and filter of the archive,
/// 16 of them, the greens are within 0.04 of a pixel's noise (measured 2026-12-24), and such a frame is handed back as it came.</para>
/// <para><b>One step for the whole frame</b>, half of it to each green, so that green keeps its level as a whole. Over that night it is 0.75 to 0.89 percent
/// of the sky, and within a frame it does not follow the light (-0.2 percent from its dark to its bright places, each frame good to 2).</para>
/// </remarks>
internal static class GreenBalance
{
    /// <summary>From how far apart the greens are brought to one level, in a pixel's noise.</summary>
    internal const float LeastApart = 0.1f;

    /// <summary>And from how many times its own error on: a small frame reads the step off few photosites.</summary>
    private const float LeastErrors = 5f;

    /// <summary>About how many photosites are read.</summary>
    private const int Samples = 1 << 17;

    /// <summary>
    /// How far the greens of the odd rows stand over those of the even rows, and a pixel's noise there. Each is judged against the mean of the
    /// four greens diagonally beside it, which are all of the other kind, so a sky that slopes across the frame reads as no step.
    /// Both are 0 where there is nothing to read: no mosaic, or a frame without noise.
    /// </summary>
    internal static (float Step, float Noise, int Count) Read(Image mosaic)
    {
        if (!mosaic.IsCfaMosaic || mosaic.Width < 4 || mosaic.Height < 4)
        {
            return default;
        }
        var (width, height) = (mosaic.Width, mosaic.Height);
        var plane = mosaic.GetChannelSpan(0);
        Span<(int Row, int Col)> starts = stackalloc (int Row, int Col)[2];
        mosaic.CfaPhaseStarts(CfaChannel.Green, starts);
        var (row, col) = starts[0].Row == 1 ? starts[0] : starts[1];

        // Every so many cells both ways, so that the frame is read evenly.
        var stride = 2 * Math.Max(1, (int)Math.Sqrt((double)width * height / 4 / Samples));
        using var rented = ArrayPoolHelper.Rent<float>(((height / stride) + 1) * ((width / stride) + 1));
        var count = 0;
        for (var y = row; y < height - 1; y += stride)
        {
            for (var x = col == 0 ? 2 : col; x < width - 1; x += stride)
            {
                var i = (y * width) + x;
                var step = plane[i] - (0.25f * (plane[i - width - 1] + plane[i - width + 1] + plane[i + width - 1] + plane[i + width + 1]));
                if (float.IsFinite(step))
                {
                    rented[count++] = step;
                }
            }
        }
        if (count < 16)
        {
            return default;
        }

        // The mean of the ones within three of their scatter about their middle: stars go, and unlike the middle it does not sit on a camera's
        // steps of 4 or 16 counts.
        var samples = rented.AsSpan(0, count);
        using var ranked = ArrayPoolHelper.Rent<float>(count);
        var scratch = ranked.AsSpan(0, count);
        samples.CopyTo(scratch);
        var middle = StatisticsHelper.MedianFast(scratch);
        for (var i = 0; i < count; i++)
        {
            scratch[i] = MathF.Abs(samples[i] - middle);
        }
        var scatter = 1.4826f * StatisticsHelper.MedianFast(scratch);
        if (!(scatter > 0f))
        {
            return default;
        }
        double sum = 0;
        var within = 0;
        foreach (var step in samples)
        {
            if (MathF.Abs(step - middle) <= 3f * scatter)
            {
                sum += step;
                within++;
            }
        }
        // One photosite less the mean of four others scatters by the root of 1.25.
        return ((float)(sum / within), scatter / MathF.Sqrt(1.25f), within);
    }

    /// <summary>
    /// <paramref name="mosaic"/> with its greens on one level, or itself where they are on one already. <paramref name="apart"/> is how far they
    /// stood apart, in a pixel's noise, and 0 where nothing was done. The caller owns what comes back; where that is a new frame, the one given is
    /// released.
    /// </summary>
    internal static Image Level(Image mosaic, out float apart)
    {
        apart = 0f;
        var (step, noise, count) = Read(mosaic);
        // Read cell by cell, every green counts for one kind or the other, so the two means' errors add up: the root of 2 / count.
        if (count == 0 || MathF.Abs(step) < Math.Max(LeastApart, LeastErrors * MathF.Sqrt(2f / count)) * noise)
        {
            return mosaic;
        }
        apart = MathF.Abs(step) / noise;

        var (width, height) = (mosaic.Width, mosaic.Height);
        var levelled = Image.CreateChannelData(1, height, width);
        var plane = MemoryMarshal.CreateSpan(ref levelled[0][0, 0], levelled[0].Length);
        mosaic.GetChannelSpan(0).CopyTo(plane);
        Span<(int Row, int Col)> starts = stackalloc (int Row, int Col)[2];
        mosaic.CfaPhaseStarts(CfaChannel.Green, starts);
        foreach (var (row, col) in starts)
        {
            var half = row == 1 ? -0.5f * step : 0.5f * step;
            for (var y = row; y < height; y += 2)
            {
                var line = plane.Slice(y * width, width);
                for (var x = col; x < width; x += 2)
                {
                    // A calibrated light is never below 0, and what is absent (NaN) stays so.
                    line[x] = MathF.Max(0f, line[x] + half);
                }
            }
        }
        var result = new Image(levelled, BitDepth.Float32, mosaic.MaxValue, 0f, mosaic.Pedestal, mosaic.ImageMeta, mosaic.SamplesAreUnitReferred);
        mosaic.Release();
        return result;
    }
}
