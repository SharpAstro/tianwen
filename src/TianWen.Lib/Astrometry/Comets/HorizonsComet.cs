using System;
using System.Text.RegularExpressions;

namespace TianWen.Lib.Astrometry.Comets;

/// <summary>
/// How Horizons is asked for a comet, and why it gave no ephemeris: the one wording both sources send
/// (<see cref="HorizonsCometSource"/> for elements, <see cref="HorizonsObserverSource"/> for a track).
/// </summary>
internal static partial class HorizonsComet
{
    /// <summary>
    /// The <c>COMMAND</c> that selects one comet by its canonical designation.
    ///
    /// <para><c>CAP</c> picks the apparition in progress. <b><c>NOFRAG</c> keeps the pieces of a comet that
    /// broke up out of the match</b>: without it <c>DES=73P</c> means the comet and all its fragments, and
    /// Horizons answers with the list of 74, HTTP 200 and no ephemeris (#3037, 14 comets). A fragment asked
    /// for by its own name (<c>73P-B</c>) is still found.</para>
    /// </summary>
    public static string Command(string designation) => $"'DES={designation};CAP;NOFRAG;'";

    /// <summary>Why <paramref name="response"/> holds no ephemeris, for a reply the caller could not read one from.</summary>
    public static HorizonsRefusal ReadRefusal(string response)
    {
        if (SeveralMatchesPattern().Match(response) is { Success: true } several)
        {
            return new HorizonsRefusal(HorizonsRefusalKind.SeveralMatches, $"{several.Groups[1].Value} records match the designation");
        }

        if (response.Contains("No matches found", StringComparison.OrdinalIgnoreCase))
        {
            return new HorizonsRefusal(HorizonsRefusalKind.NoRecord, "Horizons has no record of it");
        }

        if (EndedPattern().Match(response) is { Success: true } ended)
        {
            return new HorizonsRefusal(HorizonsRefusalKind.EphemerisEnded, $"its ephemeris ends at {ended.Groups[1].Value}");
        }

        return new HorizonsRefusal(HorizonsRefusalKind.Unreadable, $"no usable record in the reply ({response.Length} characters)");
    }

    // "(74 matches. To SELECT, enter record # (integer), followed by semi-colon.)"
    [GeneratedRegex(@"\(([0-9]+) matches\. To SELECT")]
    private static partial Regex SeveralMatchesPattern();

    // "No ephemeris for target "Shoemaker-Levy 9 (D/1993 F2-Q2)" after A.D. 1994-JUL-21 00:45:01.1836 TDB". Only "after":
    // the same line with "prior to" is a date too early, which waiting mends.
    [GeneratedRegex("No ephemeris for target \".*\" after (?:A\\.D\\. )?([0-9]{4}-[A-Za-z]{3}-[0-9]{2})")]
    private static partial Regex EndedPattern();
}

/// <summary>What kind of answer took the place of an ephemeris.</summary>
internal enum HorizonsRefusalKind
{
    /// <summary>Nothing this code knows: an outage page, a changed format, a record that failed its sanity checks.</summary>
    Unreadable,

    /// <summary>The designation matches more than one record, so none was picked.</summary>
    SeveralMatches,

    /// <summary>Horizons does not hold the comet.</summary>
    NoRecord,

    /// <summary>Horizons holds it, and its trajectory ends before the date asked for (Shoemaker-Levy 9 reached Jupiter).</summary>
    EphemerisEnded,
}

/// <summary>Why Horizons gave no ephemeris, with the reason in words for a log.</summary>
internal readonly record struct HorizonsRefusal(HorizonsRefusalKind Kind, string Reason)
{
    /// <summary>
    /// True when the answer is about the comet and not about the request or the moment, so asking again soon
    /// gives it again. Several matches is not settled: it is our request that is wrong, and has to stay seen.
    /// </summary>
    public bool IsSettled => Kind is HorizonsRefusalKind.NoRecord or HorizonsRefusalKind.EphemerisEnded;
}
