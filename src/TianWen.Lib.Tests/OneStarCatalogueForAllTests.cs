using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: a test that reads the star catalogue takes the shared one (<see cref="SharedCatalogDB"/>), and only a test OF the loading
/// makes one of its own.
/// <para>
/// Why: a loaded catalogue takes about 3 s to read and stays at about 100 MB. The shared one had been there for long, but nothing held a new
/// test to it: 26 places loaded their own, and six classes kept theirs for the life of the process (#2895).
/// </para>
/// </summary>
[Trait("Category", "Invariant")]
public class OneStarCatalogueForAllTests
{
    // With the type at the "new", or left to the variable's own.
    private static readonly Regex Load = new(@"\bnew CelestialObjectDB\b|\bCelestialObjectDB\s+\w+\s*=\s*new\s*\(", RegexOptions.NonBacktracking);

    // Who loads a catalogue of its own, and why. A file stands here for what it tests, never because one of its own was at hand.
    private static readonly Dictionary<string, string> OfTheirOwn = new(StringComparer.Ordinal)
    {
        ["SharedCatalogDB.cs"] = "the shared load itself",
        ["CelestialObjectDBBenchmarkTests.cs"] = "times the load",
        ["CelestialObjectDBDuplicateTests.cs"] = "fills an empty one by hand",
        ["CelestialObjectDBUsualNameTests.cs"] = "fills an empty one by hand",
        ["CoreStarsTests.cs"] = "reads one that was never loaded",
        ["DataFileSourceTests.cs"] = "loads from the files a test hands it",
        ["HdHipCrossSnapshotTests.cs"] = "applies a snapshot to an empty one",
        ["HttpDataFilesTests.cs"] = "loads from the files a test hands it",
        ["RealFrameSolveTests.cs"] = "prints what a cold load costs, phase by phase",
        ["SimbadMergeSnapshotTests.cs"] = "applies a snapshot to an empty one",
        ["SolveTimingProbe.cs"] = "times a cold load",
        ["Tycho2BulkInjectionTests.cs"] = "hands the stars in by hand",
        ["Tycho2FovExploratoryTests.cs"] = "prints what a fresh load leaves",
        ["Tycho2MappableResourceTests.cs"] = "times a fresh load",
        ["Tycho2PartialCatalogTests.cs"] = "loads a part of the stars",
    };

    private static string[] HitsIn(string file, string text)
    {
        var code = NoWallClockDeadlineTests.BlankComments(text);
        return [.. Load.Matches(code).Select(match => $"{file}:{code.AsSpan(0, match.Index).Count('\n') + 1}")];
    }

    [Fact]
    public void OnlyATestOfTheLoadingLoadsACatalogueOfItsOwn()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the sources are not beside the test binary");
            return;
        }

        var sep = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateDirectories(root, "TianWen.Lib.Tests*")
            .SelectMany(project => FileEnumeration.EnumerateFiles(project, ".cs", recursive: true))
            .Where(file => !file.Contains($"{sep}obj{sep}", StringComparison.Ordinal)
                && !file.Contains($"{sep}bin{sep}", StringComparison.Ordinal)
                && Path.GetFileName(file) != $"{nameof(OneStarCatalogueForAllTests)}.cs")
            .ToArray();
        files.Length.ShouldBeGreaterThan(100, "premise: the test projects were found");

        var hits = files.Select(file => (Name: Path.GetFileName(file), Hits: HitsIn(Path.GetRelativePath(root, file), File.ReadAllText(file))))
            .Where(static file => file.Hits.Length > 0)
            .ToArray();

        hits.Where(file => !OfTheirOwn.ContainsKey(file.Name)).SelectMany(static file => file.Hits).ShouldBeEmpty(
            "a test that reads the star catalogue takes SharedCatalogDB.InitAsync. A test of the loading itself is named in this class, with its reason.");
        OfTheirOwn.Keys.Except(hits.Select(static file => file.Name)).ShouldBeEmpty("a file that loads none of its own any more comes off the list");
    }

    [Theory]
    [InlineData("var db = new CelestialObjectDB();", 1)]
    [InlineData("var db = new CelestialObjectDB { ForceLiveHdHipCrossWithCapture = true };", 1)]
    [InlineData("var db = new CelestialObjectDB(files);", 1)]
    [InlineData("CelestialObjectDB db = new();", 1)]
    [InlineData("private static readonly CelestialObjectDB Db = new(files);", 1)]
    [InlineData("CelestialObjectDB db = new CelestialObjectDB();", 1)]
    [InlineData("ICelestialObjectDB db = await SharedCatalogDB.InitAsync(ct);", 0)]
    [InlineData("var db = await SharedCatalogDB.InitAsync(ct);", 0)]
    [InlineData("var db = new FakeCelestialObjectDB();", 0)]
    [InlineData("// new CelestialObjectDB() was here\nvar db = await SharedCatalogDB.InitAsync(ct);", 0)]
    public void TheGuardSeesALoadAndNothingElse(string code, int hits) => HitsIn("a.cs", code).Length.ShouldBe(hits);
}
