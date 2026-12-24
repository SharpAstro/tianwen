using System;
using System.Collections.Generic;
using System.Linq;

namespace TianWen.Lib.Devices.Usb;

/// <summary>A device that left USB, as <see cref="UsbWords"/> speaks of it.</summary>
/// <param name="Name">What a person knows it as.</param>
/// <param name="LeftAt">When it left.</param>
internal readonly record struct UsbAway(string Name, DateTimeOffset LeftAt)
{
    /// <summary>When it was back; null while it is not.</summary>
    public DateTimeOffset? BackAt { get; init; }

    /// <summary>When one like it was plugged in elsewhere, which may be it or another (<see cref="UsbIncident.PerhapsBack"/>); null when none was.</summary>
    public DateTimeOffset? PerhapsBackAt { get; init; }

    /// <summary>Whether it left because its hub did (<see cref="UsbIncident.HubItLeftWith"/>).</summary>
    public bool WithItsHub { get; init; }

    /// <summary>Whether that hub is attached now.</summary>
    public bool IsHubBack { get; init; }

    /// <summary>Whether it has had the time to come back: until then "not back" says too much.</summary>
    public bool IsOver { get; init; }

    /// <summary>Whether it came back after the incident had been said without it.</summary>
    public bool IsNews { get; init; }
}

/// <summary>The one wording of what happened on USB (#1745): in the log, in a run's notes, and beside a device's fault.</summary>
internal static class UsbWords
{
    /// <summary>How many devices one line names before it counts the rest.</summary>
    private const int MostNames = 6;

    /// <summary>
    /// An incident, in a sentence or two. <paramref name="inUse"/> is whether the node was using the devices: then they "dropped off", and
    /// what to check is said for those that did not come back. A stick that somebody pulled out "left", and needs no advice. Of one that may
    /// be back it is said that it went, and no more.
    /// </summary>
    public static string Incident(IReadOnlyCollection<UsbAway> away, bool inUse)
    {
        var went = inUse ? "dropped off" : "left";
        var (hubBack, hubMissing, _) = Split(away.Where(static a => a.WithItsHub));
        var (ownBack, ownMissing, _) = Split(away.Where(static a => !a.WithItsHub));
        var (_, _, unknown) = Split(away);
        // Something of it is back, or the hub is: it reset. A hub that is gone with all of it was unplugged, or has lost its power.
        var isHubGone = hubMissing.Length > 0 && hubBack.Length == 0 && !hubMissing.Any(static a => a.IsHubBack);

        var said = new List<string>();
        if (hubBack.Length > 0)
        {
            var gone = $"A USB hub reset: {NamesOf(hubBack)} {(hubBack.Length == 1 ? "was" : "were")} gone for {Longest(hubBack)}";
            said.Add(hubMissing.Length == 0 ? $"{gone}." : $"{gone}, and {NamesOf(hubMissing)} did not come back.");
        }
        else if (hubMissing.Length > 0)
        {
            said.Add(isHubGone ? $"A USB hub {went}, and {NamesOf(hubMissing)} with it." : $"A USB hub reset, and {NamesOf(hubMissing)} did not come back.");
        }

        if (ownBack.Length > 0)
        {
            said.Add($"{NamesOf(ownBack)} {went} USB and came back after {Longest(ownBack)}.");
        }
        if (ownMissing.Length > 0)
        {
            said.Add(inUse ? $"{NamesOf(ownMissing)} {went} USB and {(ownMissing.Length == 1 ? "is" : "are")} not back." : $"{NamesOf(ownMissing)} {went} USB.");
        }
        if (unknown.Length > 0)
        {
            said.Add($"{NamesOf(unknown)} {went} USB.");
        }

        if (inUse && hubMissing.Length + ownMissing.Length is > 0 and var missing)
        {
            said.Add(isHubGone && ownMissing.Length == 0 ? $"Check {WhatToCheck(isItsHub: true)}."
                : missing == 1 ? $"Check {WhatToCheck(isItsHub: false)}."
                : "Check their power and their cables.");
        }
        return string.Join(' ', said);
    }

    /// <summary>What to check on a device that USB lost, itself or its hub.</summary>
    public static string WhatToCheck(bool isItsHub) => isItsHub ? "the hub's power and its cable" : "its power and its cable";

    /// <summary>What came back after the incident had been said without it (<see cref="UsbAway.IsNews"/>), and what still has not.</summary>
    public static string Late(IReadOnlyCollection<UsbAway> away)
    {
        var (back, missing, _) = Split(away);
        var now = back.Where(static a => a.IsNews).ToArray();
        var said = $"{NamesOf(now)} {(now.Length == 1 ? "is" : "are")} back on USB after {Longest(now)}.";
        return missing.Length == 0 ? said : $"{said} {NamesOf(missing)} still {(missing.Length == 1 ? "is" : "are")} not.";
    }

    /// <summary>
    /// What USB did to one device, as a sentence for the line about its fault: "its" and "it" are the device that line names.
    /// </summary>
    /// <param name="last">How it went the last time.</param>
    /// <param name="times">How often it left, that time included.</param>
    /// <param name="timesWithItsHub">How many of those were its hub's doing.</param>
    /// <param name="now">When the fault is said.</param>
    public static string Beside(UsbAway last, int times, int timesWithItsHub, DateTimeOffset now)
    {
        var ago = Span(now - last.LeftAt);
        var when = times == 1 ? $"{ago} earlier" : $"{times} times, the last {ago} earlier";
        var isItsHub = timesWithItsHub == times;
        var what = !isItsHub ? "It dropped off USB" : last.BackAt is null && !last.IsHubBack ? "Its USB hub dropped off" : "Its USB hub reset";
        var since = last switch
        {
            { BackAt: not null } => isItsHub || times > 1 ? "" : " and came back",
            { IsOver: false } or { PerhapsBackAt: not null } => "",
            _ when isItsHub && last.IsHubBack => ", and it is not back",
            _ => times > 1 ? ", and is not back" : " and is not back",
        };
        return $"{what} {when}{since}.";
    }

    /// <summary>What was plugged in.</summary>
    public static string Arrived(IReadOnlyList<string> names) => $"{Names(names)} arrived on USB.";

    /// <summary>"A", "A and B", "A, B and C", "A, B, C, D, E, F and 3 more".</summary>
    public static string Names(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        > MostNames => $"{string.Join(", ", names.Take(MostNames))} and {names.Count - MostNames} more",
        var count => $"{string.Join(", ", names.Take(count - 1))} and {names[^1]}",
    };

    /// <summary>A length of time as it is spoken of: "less than 1 s", "35 s", "12 min", "2 h 5 min".</summary>
    public static string Span(TimeSpan span) => span switch
    {
        { TotalSeconds: < 1 } => "less than 1 s",
        { TotalSeconds: < 90 } => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{span.TotalSeconds:0} s"),
        { TotalMinutes: < 90 } => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{span.TotalMinutes:0} min"),
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(int)span.TotalHours} h {span.Minutes} min"),
    };

    private static string NamesOf(IReadOnlyCollection<UsbAway> away) => Names([.. away.Select(static a => a.Name)]);

    private static string Longest(IReadOnlyCollection<UsbAway> back)
        => Span(back.Max(static a => a.BackAt is { } at && at > a.LeftAt ? at - a.LeftAt : TimeSpan.Zero));

    /// <summary>What is back, what is not, and what may be either.</summary>
    private static (UsbAway[] Back, UsbAway[] Missing, UsbAway[] Unknown) Split(IEnumerable<UsbAway> away)
    {
        var all = away.ToLookup(static a => (IsBack: a.BackAt is not null, MayBe: a is { BackAt: null, PerhapsBackAt: not null }));
        return ([.. all[(true, false)]], [.. all[(false, false)]], [.. all[(false, true)]]);
    }
}
