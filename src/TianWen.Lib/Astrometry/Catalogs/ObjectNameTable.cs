using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TianWen.Lib.Astrometry.Catalogs;

/// <summary>
/// The names people know an object by that no catalogue we read has: "Seagull Nebula" for IC 2177, "Thor's Helmet" for NGC 2359. They
/// are what English Wikipedia calls the article <see cref="ObjectArticleTable"/> verified for the object, and the titles it forwards
/// there, with what a person added (<see cref="Usual"/>, <see cref="ForTheSearch"/>). <c>tools/bake-object-imagery --names</c> writes
/// the file.
/// </summary>
/// <remarks>
/// <para><b>One name is shown, the others are for the search.</b> The catalogue answers to all of them
/// (<see cref="ICelestialObjectDB.TryResolveCommonName"/>, the lists the searches read). An object may have five, and a common name is
/// what the map writes, and weighs in which labels are drawn and in the planner's score, so only the one marked as usual joins the
/// object's own <see cref="CelestialObject.CommonNames"/>, and is what the object is shown by (<see cref="NamesWithUsual"/>).</para>
/// <para><b>A text file</b>, a name and a designation on a line with a tab between and a star after the usual one, in order of the
/// designations: a review reads what a bake brought. A line that is wrong goes into <see cref="Struck"/> with its reason, or the next
/// bake brings it back.</para>
/// </remarks>
internal static partial class ObjectNameTable
{
    /// <summary>The table's data file, as a data file source is asked for it.</summary>
    public const string FileName = "object_names.tsv";

    /// <summary>Titles that forward to an object's article and are no name of the object, each with what it is instead.</summary>
    internal static readonly FrozenDictionary<string, string> Struck = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["30 Doranus"] = "30 Doradus, misspelt",
        ["45 Degree Tidal Stream"] = "a stream of stars that leaves NGC 5466",
        ["Argus Association"] = "a nearer group of stars",
        ["Arp galaxies"] = "the whole catalogue of them",
        ["Bernard's loop"] = "Barnard's, misspelt",
        ["Brightest Messier galaxy"] = "a description",
        ["Cat's Head Nebula"] = "a pillar of dust in it",
        ["CH Camelopardalis"] = "the star in the middle of NGC 1501",
        ["Christmas Tree Galaxy Cluster"] = "MACS J0416.1-2403, galaxies in another part of the sky",
        ["Comet Komorowski"] = "a mistaken discovery of NGC 404",
        ["Creation of the Crab Nebula"] = "a section of the article",
        ["Distance to the Pleiades"] = "a section of the article",
        ["Fri'Chickenisha"] = "nobody's name for M100",
        ["Garren Nebula"] = "not known to the article it leads to",
        ["Global Millimetre VLBI Array"] = "a telescope, which looked at M87",
        ["Horsehoe nebula"] = "Horseshoe, misspelt",
        ["Large Magelannic Cloud"] = "Magellanic, misspelt",
        ["Large Magellanic Cloud center"] = "a place in it",
        ["Large Magellenic Cloud"] = "Magellanic, misspelt",
        ["Lump Star"] = "not known to the article it leads to",
        ["Lynx Cloud"] = "the galaxies about NGC 2273",
        ["Message From The Pleiades"] = "a song",
        ["MQ Triangulum Australis"] = "the brightest star of NGC 6025",
        ["North America Galaxy"] = "a nebula",
        ["Nubebular Minor"] = "Nubecula Minor, misspelt",
        ["Nubecular Major"] = "Nubecula Major, misspelt",
        ["Orion Bar"] = "a ridge in it",
        ["Orion nebulae"] = "a plural",
        ["Pickering's Triangle"] = "another part of the Veil, 0.7 degrees from NGC 6960",
        ["Pickering's Triangular Wisp"] = "another part of the Veil, 0.7 degrees from NGC 6960",
        ["Pleades"] = "the Pleiades, misspelt",
        ["Pleaides"] = "the Pleiades, misspelt",
        ["Pleiadeans"] = "said of people",
        ["Pleiadian"] = "said of people",
        ["Pleideans"] = "said of people",
        ["Pleides"] = "the Pleiades, misspelt",
        ["Ptomely's Cluster"] = "Ptolemy's, misspelt",
        ["Relic galaxy"] = "a kind of galaxy",
        ["Second Galaxy"] = "a place in a novel",
        ["Signus loop"] = "Cygnus, misspelt",
        ["Small Magelannic Cloud"] = "Magellanic, misspelt",
        ["Stephen's quintet"] = "Stephan's, misspelt",
        ["The galaxy where the merging of neutron stars was first detected"] = "a description",
        ["The Pleaides"] = "the Pleiades, misspelt",
        ["Triangulam Galaxy"] = "Triangulum, misspelt",
        ["Triffid Nebula"] = "Trifid, misspelt",
        ["Utah state stellar cluster"] = "a description",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // By what two spellings of one name share, so that a name is struck however it is spelt.
    private static readonly FrozenSet<string> StruckFolded = Struck.Keys.Select(Folded).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The name in an article's title, or null where the title is no name: a designation ("PGC 14897", "NGC1566", "Caldwell 49"), a
    /// title with a word in brackets to tell pages apart, an abbreviation, letters outside plain Latin, or one that is struck. A number
    /// may begin a name ("37 Cluster", "47 Tucanae") and stands nowhere else in one.
    /// </summary>
    internal static string? NameIn(string title)
    {
        var name = title.Replace('\u2019', '\'').Replace('\u2018', '\'').Trim();
        return NameShape().IsMatch(name) && name.Any(char.IsAsciiLetterLower) && !StruckFolded.Contains(Folded(name)) ? name : null;
    }

    [GeneratedRegex(@"^(\d{1,3} (?=[A-Z][a-z]{2}))?[A-Za-z][A-Za-z' \-.,&/]{3,}$")]
    private static partial Regex NameShape();

    /// <summary>
    /// Two spellings of one name are one name: this is what they are compared by, with no case, no apostrophe, any other sign as a
    /// space and no article in front.
    /// </summary>
    internal static string Folded(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                text.Append(char.ToLowerInvariant(c));
            }
            else if (c is not ('\'' or '\u2019' or '\u2018') && text.Length > 0 && text[^1] != ' ')
            {
                text.Append(' ');
            }
        }

        var folded = text.ToString().TrimEnd();
        return folded.StartsWith("the ", StringComparison.Ordinal) ? folded[4..] : folded;
    }

    /// <summary>
    /// The names worth keeping among the titles of one object's article, given what the object is called already: each name once
    /// (<see cref="Folded"/>), in the spelling without an article and with the most capitals. Two that are a letter apart both stay
    /// ("Pacman" and "Pac Man", "Virgo A" and "Vir A"): a search compares letter by letter, and which of them is a misspelling only
    /// a person can say (<see cref="Struck"/>).
    /// </summary>
    internal static ImmutableArray<string> NewNames(IEnumerable<string> titles, IEnumerable<string> ownNames)
    {
        var known = ownNames.Select(Folded).ToHashSet(StringComparer.Ordinal);
        var names = ImmutableArray.CreateBuilder<string>();
        foreach (var title in titles.OrderBy(t => t.StartsWith("The ", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => t.Count(char.IsAsciiLetterUpper)).ThenBy(t => t, StringComparer.Ordinal))
        {
            if (NameIn(title) is { } name && known.Add(Folded(name)))
            {
                names.Add(name);
            }
        }

        return names.DrainToImmutable();
    }

    /// <summary>Reads the table. A line that is no name and designation throws, for <c>CelestialObjectDB</c> to go without.</summary>
    public static List<Row> Read(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var rows = new List<Row>(700);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var tab = line.IndexOf('\t');
            var usual = line.EndsWith(UsualMark, StringComparison.Ordinal);
            var end = usual ? line.Length - UsualMark.Length : line.Length;
            if (tab <= 0 || tab >= end || !CatalogUtils.TryGetCleanedUpCatalogName(line[(tab + 1)..end], out var index))
            {
                throw new InvalidDataException($"Not a name and a designation: '{line}'.");
            }
            rows.Add(new(line[..tab], index, usual));
        }

        return rows;
    }

    // What stands after the designation where the object is shown by the name.
    private const string UsualMark = "\t*";

    /// <summary>Writes the table: three lines that say what it is, then the names in the order of their designations.</summary>
    public static void Write(TextWriter to, IEnumerable<Row> rows)
    {
        to.Write("# Names people know an object by that no catalogue has, from the titles English Wikipedia forwards to its verified article.\n");
        to.Write("# A star marks the one the object is shown by; the others are for the search. Both can be chosen in ObjectNameTable.ByHand.cs.\n");
        to.Write("# Written by tools/bake-object-imagery --names. Take a wrong one out through ObjectNameTable.Struck, not here.\n");
        foreach (var (name, index, usual) in rows.OrderBy(r => r.Index.ToCanonical(), StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal))
        {
            to.Write($"{name}\t{index.ToCanonical()}{(usual ? UsualMark : "")}\n");
        }
    }
}
