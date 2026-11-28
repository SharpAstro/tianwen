using System;
using System.Globalization;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// How the workbench words a frame's exposure and a sensor temperature (#2572), once, so the Import page, the group panel of the
/// Main screen and the verb's printout all read the same: <c>60 s</c>, <c>1/4000 s</c>, <c>−5 °C</c>.
/// </summary>
public static class CaptureWords
{
    /// <summary>The true minus sign the mockups draw a negative temperature with.</summary>
    public const char Minus = '−';

    /// <summary>An exposure shorter than this is worded as a fraction of a second (<c>1/4000 s</c>).</summary>
    internal const double FractionBelowSeconds = 0.1;

    /// <summary>An exposure in words: <c>60 s</c>, <c>2.5 s</c>, <c>1/4000 s</c> for a short one; empty where there is none.</summary>
    public static string Seconds(double seconds)
    {
        if (!(seconds > 0) || !double.IsFinite(seconds))
        {
            return string.Empty;
        }

        if (seconds < FractionBelowSeconds)
        {
            var denominator = Math.Round(1.0 / seconds);
            if (denominator >= 2)
            {
                return $"1/{denominator.ToString("0", CultureInfo.InvariantCulture)} s";
            }
        }

        return $"{seconds.ToString("0.###", CultureInfo.InvariantCulture)} s";
    }

    /// <summary>A sensor temperature in words, with a true minus: <c>−5 °C</c>, <c>0 °C</c>; empty where there is none (NaN).</summary>
    public static string Temperature(double celsius)
    {
        if (!double.IsFinite(celsius))
        {
            return string.Empty;
        }

        var magnitude = Math.Abs(celsius).ToString("0.#", CultureInfo.InvariantCulture);
        var negative = celsius < 0 && magnitude != "0";
        return $"{(negative ? Minus : string.Empty)}{magnitude} °C";
    }
}
