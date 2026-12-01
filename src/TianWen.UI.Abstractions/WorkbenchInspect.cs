using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>The columns of the Inspect table that a header press sorts by (#1644).</summary>
public enum InspectColumn
{
    /// <summary>The light's place inside the capture.</summary>
    File,
    Hfd,
    Fwhm,
    Ellipticity,
    Stars,
    Sky,
    Guiding,
    Grade,
    Outcome,
}

/// <summary>
/// What the Inspect table shows of an inspection, away from its widgets: the sort, the words of a cell, which values stand past the gate's
/// line, and what a row says it is. One source for the screen and for the tests.
/// </summary>
public static class WorkbenchInspectTable
{
    /// <summary>The rows in the order the table shows them: by <paramref name="column"/>, a value not known always last, ties by place.</summary>
    public static ImmutableArray<InspectedLight> Sorted(ImmutableArray<InspectedLight> rows, InspectColumn column, bool descending)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return [];
        }

        var byPlace = StringComparer.OrdinalIgnoreCase;
        if (column == InspectColumn.File)
        {
            return [.. descending ? rows.OrderByDescending(static row => row.Place, byPlace) : rows.OrderBy(static row => row.Place, byPlace)];
        }

        // A value not known sorts after every known one, whichever way the column runs.
        var known = rows.Where(row => float.IsFinite(Key(row, column))).ToList();
        var unknown = rows.Where(row => !float.IsFinite(Key(row, column))).OrderBy(static row => row.Place, byPlace);
        var ordered = descending
            ? known.OrderByDescending(row => Key(row, column)).ThenBy(static row => row.Place, byPlace)
            : known.OrderBy(row => Key(row, column)).ThenBy(static row => row.Place, byPlace);
        return [.. ordered.Concat(unknown)];
    }

    private static float Key(InspectedLight row, InspectColumn column) => column switch
    {
        InspectColumn.Hfd => row.Hfd,
        InspectColumn.Fwhm => row.Fwhm,
        InspectColumn.Ellipticity => row.Ellipticity,
        InspectColumn.Stars => row.Measured ? row.Stars : float.NaN,
        InspectColumn.Sky => row.Background,
        InspectColumn.Guiding => GuideValue(row.Guiding),
        InspectColumn.Grade => row.GradeShare,
        InspectColumn.Outcome => (int)row.Outcome,
        _ => float.NaN,
    };

    /// <summary>The number a light's guiding is judged by: its peak where it states one, else its total RMS; NaN where its cards state none.</summary>
    public static float GuideValue(GuidingStats? guiding)
        => guiding is { } g ? (float.IsFinite(g.Peak) ? g.Peak : g.RmsTotal) : float.NaN;

    /// <summary>The cell of <paramref name="column"/> for <paramref name="row"/>: a value not known reads <c>-</c>, and guiding not stated reads <c>unknown</c>.</summary>
    public static string Cell(InspectedLight row, InspectColumn column) => column switch
    {
        InspectColumn.Hfd => Number(row.Hfd, "0.00"),
        InspectColumn.Fwhm => Number(row.Fwhm, "0.00"),
        InspectColumn.Ellipticity => Number(row.Ellipticity, "0.000"),
        InspectColumn.Stars => row.Measured ? row.Stars.ToString(CultureInfo.InvariantCulture) : "-",
        InspectColumn.Sky => Number(row.Background, "0"),
        InspectColumn.Guiding => float.IsFinite(GuideValue(row.Guiding)) ? Number(GuideValue(row.Guiding), "0.00") : "unknown",
        InspectColumn.Grade => float.IsFinite(row.GradeShare) ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(row.GradeShare * 100):0} %") : "-",
        _ => string.Empty,
    };

    private static string Number(float value, string format) => float.IsFinite(value) ? value.ToString(format, CultureInfo.InvariantCulture) : "-";

    /// <summary>True when <paramref name="row"/>'s value in <paramref name="column"/> stands past the line the gate drew over it (a mark and a word say so as well as the colour).</summary>
    public static bool PastTheLine(InspectedLight row, InspectColumn column) => column switch
    {
        InspectColumn.Hfd => row.GateReasons.HasFlag(FrameRejectReason.HfdTooBroad),
        InspectColumn.Ellipticity => row.GateReasons.HasFlag(FrameRejectReason.EllipticityTooHigh),
        InspectColumn.Stars => row.GateReasons.HasFlag(FrameRejectReason.StarCountTooLow),
        InspectColumn.Guiding => row.GateReasons.HasFlag(FrameRejectReason.GuidingTooPoor),
        _ => false,
    };

    /// <summary>The line the gate drew over <paramref name="column"/>, as the line row shows it; <c>-</c> where the column has none or the gate drew none.</summary>
    public static string Line(FrameGateLimits limits, InspectColumn column)
    {
        if (!limits.Drawn)
        {
            return "-";
        }

        return column switch
        {
            InspectColumn.Hfd => "≤ " + limits.HfdAbove.ToString("0.00", CultureInfo.InvariantCulture),
            InspectColumn.Ellipticity => "≤ " + limits.EllipticityAbove.ToString("0.000", CultureInfo.InvariantCulture),
            InspectColumn.Stars => "≥ " + limits.StarsBelow.ToString("0", CultureInfo.InvariantCulture),
            InspectColumn.Guiding when limits.GuidingDrawn => "≤ " + limits.GuidingAbove.ToString("0.00", CultureInfo.InvariantCulture),
            _ => "-",
        };
    }

    /// <summary>What the hover says of a value past its line.</summary>
    public static string PastWords(InspectedLight row, InspectColumn column, FrameGateLimits limits)
        => $"{Name(column)} {Cell(row, column)} is past the gate's line ({Line(limits, column)}); the stack leaves this light out unless you keep it";

    /// <summary>The column's name as its header and its hover say it.</summary>
    public static string Name(InspectColumn column) => column switch
    {
        InspectColumn.File => "File",
        InspectColumn.Hfd => "HFD",
        InspectColumn.Fwhm => "FWHM",
        InspectColumn.Ellipticity => "Ellipticity",
        InspectColumn.Stars => "Stars",
        InspectColumn.Sky => "Sky",
        InspectColumn.Guiding => "Guiding",
        InspectColumn.Grade => "Grade",
        _ => "Outcome",
    };

    /// <summary>What becomes of the light, in words that say who decided: the person's word first, then the gate's.</summary>
    public static string OutcomeWords(InspectedLight row)
    {
        if (row.Hand == HandState.Rejected)
        {
            return "left out by you";
        }

        if (row.Hand == HandState.Kept)
        {
            return "put back by you";
        }

        return row.Outcome switch
        {
            InspectedOutcome.Unmeasured => "not measured",
            InspectedOutcome.Stacked => "stacked",
            InspectedOutcome.LeftOutByGate => "left out by the gate",
            InspectedOutcome.LeftOutByHand => "left out by you",
            InspectedOutcome.KeptByHand => "put back by you",
            _ => "left out: " + (row.Fate?.ToString() ?? "by the stack"),
        };
    }

    /// <summary>Why the row left out (or kept) says so, for its hover: the gate's reasons in words.</summary>
    public static string WhyWords(InspectedLight row)
    {
        var reasons = new System.Collections.Generic.List<string>();
        foreach (var (flag, words) in new[]
        {
            (FrameRejectReason.HfdTooBroad, "stars too broad"),
            (FrameRejectReason.EllipticityTooHigh, "stars too elongated"),
            (FrameRejectReason.StarCountTooLow, "too few stars"),
            (FrameRejectReason.GuidingTooPoor, "guiding too poor"),
        })
        {
            if (row.GateReasons.HasFlag(flag))
            {
                reasons.Add(words);
            }
        }

        return reasons.Count == 0 ? OutcomeWords(row) : $"{OutcomeWords(row)} ({string.Join(", ", reasons)})";
    }

    /// <summary>True for a row Reject can act on: not already left out by hand.</summary>
    public static bool CanReject(InspectedLight row) => row.Hand != HandState.Rejected;

    /// <summary>True for a row Restore can act on: one left out by you, by the gate or by the stack, not one already in.</summary>
    public static bool CanRestore(InspectedLight row)
        => row.Hand == HandState.Rejected
            || (row.Hand == HandState.None && row.Outcome is InspectedOutcome.LeftOutByGate or InspectedOutcome.LeftOutOtherwise);
}
