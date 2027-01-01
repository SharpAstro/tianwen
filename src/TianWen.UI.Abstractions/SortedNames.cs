using System;
using System.Collections.Generic;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Adds names to the catalogue's own list of them, which is sorted already
/// (<see cref="ICelestialObjectDB.CreateAutoCompleteList"/>).
/// </summary>
internal static class SortedNames
{
    /// <summary>
    /// <paramref name="sorted"/> and <paramref name="more"/> as one list, ordinal-ignore-case ascending. Only
    /// <paramref name="more"/> is sorted here (in place): the catalogue's tens of thousands are in order already, and
    /// comparing them all again for the sake of a few thousand comets is time a browser has on one thread only.
    /// </summary>
    public static string[] With(string[] sorted, List<string> more)
    {
        more.Sort(StringComparer.OrdinalIgnoreCase);

        var merged = new string[sorted.Length + more.Count];
        var next = 0;
        var taken = 0;
        foreach (var name in more)
        {
            // Everything of the sorted list that comes before this name goes over in one copy.
            var end = taken + FirstAfter(sorted.AsSpan(taken), name);
            sorted.AsSpan(taken, end - taken).CopyTo(merged.AsSpan(next));
            next += end - taken;
            taken = end;
            merged[next++] = name;
        }

        sorted.AsSpan(taken).CopyTo(merged.AsSpan(next));
        return merged;
    }

    /// <summary>How many of <paramref name="sorted"/> come before <paramref name="name"/> or are the same as it.</summary>
    private static int FirstAfter(ReadOnlySpan<string> sorted, string name)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (StringComparer.OrdinalIgnoreCase.Compare(sorted[middle], name) <= 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }
        return low;
    }
}
