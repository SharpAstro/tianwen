using System;
using System.Collections.Immutable;

namespace TianWen.UI.Abstractions.Overlays;

/// <summary>
/// How far apart the lines of the equatorial grid over a picture stand, and what is written where one leaves it. The one rule for the lines (the uniforms of
/// <c>image.frag</c>) and for their labels, which used to hold a copy each.
/// </summary>
/// <param name="RaSeconds">From one meridian to the next, in seconds of time. It divides the 24 hours, so the meridian of 0h is one of them and its two neighbours are alike.</param>
/// <param name="DecArcsec">From one parallel to the next, in arcseconds.</param>
public readonly record struct EquatorialGridSpacing(double RaSeconds, double DecArcsec)
{
    /// <summary>About how many lines of a kind cross the shorter side of the view, at most.</summary>
    private const double LinesAcross = 8;

    private static readonly ImmutableArray<double> RaSteps =
    [
        0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30,                     // seconds
        60, 120, 300, 600, 1200, 1800,                          // minutes
        3600, 7200, 10800, 21600,                               // hours
    ];

    private static readonly ImmutableArray<double> DecSteps =
    [
        1, 2, 5, 10, 15, 30,                                    // arcseconds
        60, 120, 300, 600, 900, 1800,                           // arcminutes
        3600, 7200, 18000, 36000, 90000, 180000,                // degrees
    ];

    public double RaHours => RaSeconds / 3600;

    public double DecDegrees => DecArcsec / 3600;

    /// <summary>The finest steps that leave a view's lines an eighth of it apart on the sky.</summary>
    /// <remarks>
    /// A step in right ascension is only cos(dec) as wide on the sky, so towards a pole the meridians take a larger one. While they did not, a view of 1.5 degrees with a
    /// pole in it had 1,440 of them, a pixel or two apart: one sheet of the grid's colour over the picture, which is what a polar alignment showed, since it turns the
    /// grid on. Where the pole is in the view they are measured half a view away from it, about where the picture ends.
    /// </remarks>
    /// <param name="viewArcsec">The shorter side of the view.</param>
    /// <param name="centreDecDeg">The declination in the middle of the view.</param>
    public static EquatorialGridSpacing For(double viewArcsec, double centreDecDeg)
    {
        var apart = viewArcsec / LinesAcross;
        // Not Math.Clamp: a wide field zoomed far out is over 180 degrees across, where half a view is more than 90 and Clamp throws for a min above its max.
        var fromPoleDeg = Math.Min(Math.Max(90 - Math.Abs(centreDecDeg), viewArcsec / 2 / 3600), 90);
        return new EquatorialGridSpacing(StepOf(RaSteps, apart / 15 / Math.Sin(fromPoleDeg * Math.PI / 180)), StepOf(DecSteps, apart));

        static double StepOf(ImmutableArray<double> steps, double atLeast)
        {
            foreach (var step in steps)
            {
                if (step >= atLeast)
                {
                    return step;
                }
            }

            return steps[^1];
        }
    }

    /// <summary>The hours of a meridian, to the unit the step is in: two that are next to each other never read the same.</summary>
    public string RaLabel(double raHours)
    {
        // Rounded to the label's own precision BEFORE it is split into units: flooring the minutes of 0.9 h read
        // 53.99999 and printed 53 (#1994).
        // Wrapped after rounding, so 23h59m59.96s reads 0h and never 24h.
        var totalSec = Math.Round(raHours * 3600.0, RaSeconds >= 1 ? 0 : 1) % (24.0 * 3600.0);
        var h = (int)Math.Floor(totalSec / 3600.0);
        var mi = (int)Math.Floor((totalSec - (h * 3600.0)) / 60.0);
        var s = totalSec - (h * 3600.0) - (mi * 60.0);
        return RaSeconds switch
        {
            >= 3600 => $"{h}h",
            >= 60 => $"{h}h{mi:D2}m",
            >= 1 => $"{h}h{mi:D2}m{s:00}s",
            _ => $"{h}h{mi:D2}m{s:00.0}s",
        };
    }

    /// <summary>The degrees of a parallel, to the unit the step is in.</summary>
    public string DecLabel(double decDeg)
    {
        var sign = decDeg >= 0 ? "+" : "-";
        // Rounded to the label's own precision BEFORE it is split (#1994): flooring the minutes of -29.9 deg read
        // 53.99999 and the label said -29d53' on the line that is -29d54', a whole arcminute (50 px) off.
        var totalSec = Math.Round(Math.Abs(decDeg) * 3600.0, DecArcsec >= 60 ? 0 : 1);
        var d = (int)Math.Floor(totalSec / 3600.0);
        var mi = (int)Math.Floor((totalSec - (d * 3600.0)) / 60.0);
        var s = totalSec - (d * 3600.0) - (mi * 60.0);
        return DecArcsec switch
        {
            >= 3600 => $"{sign}{d}\u00b0",
            >= 60 => $"{sign}{d}\u00b0{mi:D2}'",
            _ => $"{sign}{d}\u00b0{mi:D2}'{s:00.0}\"",
        };
    }
}
