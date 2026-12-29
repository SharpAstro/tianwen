using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The run's one line about colour alignment (#1993): how many frames had their red and blue offsets from green measured, how
/// many gave no reading and so align with zero offsets, and what the measured ones read (the median over frames,
/// and the range, since the split changes with altitude and a range is how a session shows it). And one more where the lens draws a colour larger
/// than green (#2916), by what share, which is the run's: the mosaic's, which drizzle takes out, and where frames were demosaiced the share the
/// demosaic left, which is the one a debayered stack takes out.
/// </summary>
internal static class ColourAlignmentReport
{
    public static void Log(ILogger logger, IReadOnlyList<ChannelOffsetsResult> measured, int unmeasured, Vector3 larger, Vector3? demosaicedLarger = null)
    {
        if (measured.Count == 0)
        {
            logger.LogWarning(
                "  colour alignment: no frame gave a reading ({Unmeasured} frames aligned with zero offsets): too few stars, or a colour that could not be read",
                unmeasured);
            return;
        }

        var (redX, redY, blueX, blueY) = (new double[measured.Count], new double[measured.Count], new double[measured.Count], new double[measured.Count]);
        for (var i = 0; i < measured.Count; i++)
        {
            redX[i] = measured[i].Red.Dx;
            redY[i] = measured[i].Red.Dy;
            blueX[i] = measured[i].Blue.Dx;
            blueY[i] = measured[i].Blue.Dy;
        }

        var message = "  colour alignment: {Measured} of {Total} frames measured, {Unmeasured} aligned with zero offsets (no reading); "
            + "median offset from green: red ({RedX:+0.000;-0.000},{RedY:+0.000;-0.000}) px, blue ({BlueX:+0.000;-0.000},{BlueY:+0.000;-0.000}) px, "
            + "longest red {MaxRed:F3} px, longest blue {MaxBlue:F3} px";
        var total = measured.Count + unmeasured;
        var level = unmeasured > 0 ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level, message,
            measured.Count, total, unmeasured,
            Median(redX), Median(redY), Median(blueX), Median(blueY),
            Longest(measured, static r => r.Red), Longest(measured, static r => r.Blue));
        if (larger != Vector3.Zero || (demosaicedLarger ?? Vector3.Zero) != Vector3.Zero)
        {
            var corner = measured[0].Middle.Length();
            LogLarger(logger, "on the raw mosaic", larger, corner, "a drizzled stack's frames");
            if (demosaicedLarger is { } left)
            {
                LogDemosaiced(logger, left, corner);
            }
        }
    }

    /// <summary>What a demosaic leaves of how much larger the lens draws a colour: said with the rest, or once it is read, where it waited for the way of stacking.</summary>
    public static void LogDemosaiced(ILogger logger, Vector3 larger, float corner)
        => LogLarger(logger, "in the demosaiced planes", larger, corner, "a debayered stack's frames");

    private static void LogLarger(ILogger logger, string where, Vector3 share, float corner, string takenFrom) => logger.LogInformation(
        "  colour alignment: {Where} the lens draws red {RedLarger:+0.000;-0.000;0} % and blue {BlueLarger:+0.000;-0.000;0} % larger than green, "
            + "{RedCorner:0.00} and {BlueCorner:0.00} px in the corners; taken out of {TakenFrom}",
        where, share.X * 100, share.Z * 100, Math.Abs(share.X) * corner, Math.Abs(share.Z) * corner, takenFrom);

    private static double Median(double[] values) => StatisticsHelper.MedianFast(values);

    private static double Longest(IReadOnlyList<ChannelOffsetsResult> measured, Func<ChannelOffsetsResult, ChannelOffset> pick)
    {
        var longest = 0.0;
        foreach (var reading in measured)
        {
            longest = Math.Max(longest, pick(reading).Length);
        }
        return longest;
    }
}
