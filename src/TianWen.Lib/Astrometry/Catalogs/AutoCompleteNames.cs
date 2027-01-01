using System;
using System.Collections.Generic;
using System.Linq;

namespace TianWen.Lib.Astrometry.Catalogs;

/// <summary>
/// Makes the list a search completes from (<see cref="ICelestialObjectDB.CreateAutoCompleteList"/>) in parts, so that a
/// host whose one thread also draws can do something else between two of them
/// (<see cref="ICelestialObjectDB.PrepareAutoCompleteListAsync"/>). The whole is half a second or more in a browser.
/// </summary>
internal static class AutoCompleteNames
{
    /// <summary>How many objects, or names, one part takes: some ten to twenty milliseconds in a browser.</summary>
    private const int PerPart = 4096;

    /// <summary>
    /// Every canonical designation of <paramref name="indices"/>, each once, and the <paramref name="commonNames"/>,
    /// ordinal-ignore-case ascending. One item for each part of the work, which is what that part put in order; the last
    /// item is the whole list. Sorted in short runs that are then merged two by two, since a sort of everything is one
    /// piece that cannot be left in the middle.
    /// </summary>
    public static IEnumerable<string[]> InParts(IReadOnlyCollection<CatalogIndex> indices, IReadOnlyCollection<string> commonNames)
    {
        var seen = new HashSet<string>((int)(indices.Count * 1.3f));
        var runs = new Queue<string[]>();

        foreach (var part in indices.Chunk(PerPart))
        {
            var names = new List<string>(2 * part.Length);
            foreach (var index in part)
            {
                AddOnce(index.ToCanonical(CanonicalFormat.Normal));
                AddOnce(index.ToCanonical(CanonicalFormat.Alternative));
            }
            yield return Sorted([.. names]);

            void AddOnce(string name)
            {
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }
        }

        foreach (var part in commonNames.Chunk(PerPart))
        {
            yield return Sorted(part);
        }

        while (runs.Count > 1)
        {
            var merged = Merge(runs.Dequeue(), runs.Dequeue());
            runs.Enqueue(merged);
            yield return merged;
        }

        yield return runs.Count > 0 ? runs.Dequeue() : [];

        string[] Sorted(string[] names)
        {
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            runs.Enqueue(names);
            return names;
        }
    }

    private static string[] Merge(string[] first, string[] second)
    {
        var merged = new string[first.Length + second.Length];
        var ofFirst = 0;
        var ofSecond = 0;
        for (var next = 0; next < merged.Length; next++)
        {
            merged[next] = ofSecond == second.Length
                || (ofFirst < first.Length && StringComparer.OrdinalIgnoreCase.Compare(first[ofFirst], second[ofSecond]) <= 0)
                ? first[ofFirst++]
                : second[ofSecond++];
        }
        return merged;
    }
}
