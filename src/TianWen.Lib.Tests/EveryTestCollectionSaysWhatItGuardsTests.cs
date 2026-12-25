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
/// A source guard: a test class joins a collection only where that collection has a definition, whose summary says what it guards.
/// <para>
/// Why: xUnit runs the classes of a collection one after another. <c>Imaging</c> was a collection by subject: it had no definition
/// and guarded nothing, every new imaging class copied it from its neighbours, and 279 classes became one chain of 454 s on CI's
/// Windows machines, one test at a time on four cores from the eighth minute on. Twice in three days it took the job to its limit of
/// 15 minutes (#2900, #2950). A class of more than a few seconds that joins a chain for no reason brings that back.
/// </para>
/// </summary>
[Trait("Category", "Invariant")]
public class EveryTestCollectionSaysWhatItGuardsTests
{
    // Collections by subject from before this guard. A name leaves the list with its collection, or with a definition that says why
    // its classes must not run side by side; none is added.
    private static readonly string[] Unexplained = 
        ["Astrometry", "Catalog", "Device", "Devices", "Encoding", "Flats", "Guider", "Hosting", "Scheduling", "Session", "Skywatcher", "Stacking", "UI"];

    private static readonly Regex Used = new("""\[Collection\("(?<name>[^"]+)"\)""", RegexOptions.NonBacktracking);
    private static readonly Regex Defined = new("""^\s*\[CollectionDefinition\((?<name>"[^"]*"|[^,)]+)""", RegexOptions.NonBacktracking);

    // The names used with no documented definition, and every definition with no summary (by its argument, so one named by a
    // constant is caught too).
    private static string[] WithoutADefinition(string[] texts)
    {
        var used = texts.SelectMany(text => Used.Matches(NoWallClockDeadlineTests.BlankComments(text)))
            .Select(match => match.Groups["name"].Value);
        var definitions = texts.SelectMany(Definitions).ToArray();
        var documented = definitions.Where(definition => definition.HasSummary).Select(definition => definition.Name);
        var bare = definitions.Where(definition => !definition.HasSummary).Select(definition => definition.Name);
        return [.. used.Except(documented, StringComparer.Ordinal).Union(bare, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<(string Name, bool HasSummary)> Definitions(string text)
    {
        var lines = text.Split('\n');
        var code = NoWallClockDeadlineTests.BlankComments(text).Split('\n');
        for (var i = 0; i < code.Length; i++)
        {
            if (Defined.Match(code[i]) is not { Success: true } match)
            {
                continue;
            }

            // The doc comment and other attributes standing directly on the definition.
            var hasSummary = false;
            for (var above = i - 1; above >= 0 && lines[above].TrimStart() is var line
                && (line.StartsWith("///", StringComparison.Ordinal) || line.StartsWith('[')); above--)
            {
                hasSummary |= line.StartsWith("///", StringComparison.Ordinal) && line.Contains("<summary>", StringComparison.Ordinal);
            }

            yield return (match.Groups["name"].Value.Trim('"'), hasSummary);
        }
    }

    [Fact]
    public void EveryCollectionSaysWhatItGuards()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the sources are not beside the test binary");
            return;
        }

        var sep = Path.DirectorySeparatorChar;
        var texts = Directory.EnumerateDirectories(root, "TianWen.Lib.Tests*")
            .SelectMany(project => FileEnumeration.EnumerateFiles(project, ".cs", recursive: true))
            .Where(file => !file.Contains($"{sep}obj{sep}", StringComparison.Ordinal)
                && !file.Contains($"{sep}bin{sep}", StringComparison.Ordinal)
                && Path.GetFileName(file) != $"{nameof(EveryTestCollectionSaysWhatItGuardsTests)}.cs")
            .Select(File.ReadAllText)
            .ToArray();
        texts.Length.ShouldBeGreaterThan(100, "premise: the test projects were found");

        var unexplained = WithoutADefinition(texts);
        unexplained.Except(Unexplained, StringComparer.Ordinal).ShouldBeEmpty(
            "xUnit runs a collection's classes one after another. Leave the class out of a collection, or give the collection a "
            + "[CollectionDefinition] whose summary says why its classes must not run side by side.");
        Unexplained.Except(unexplained, StringComparer.Ordinal).ShouldBeEmpty("this collection is gone or explained: take it off the list");
    }

    [Theory]
    [InlineData("[Collection(\"Imaging\")] public class A { }", "Imaging")]
    [InlineData("[Collection(\"Viewer\")] public class A { }\n/// <summary>Why.</summary>\n[CollectionDefinition(\"Viewer\", DisableParallelization = true)]\npublic class V { }", "")]
    [InlineData("[Collection(\"Imaging\")] public class A { }\n[CollectionDefinition(\"Imaging\")]\npublic class I;", "Imaging")]
    [InlineData("/// <remarks>No summary.</remarks>\n[CollectionDefinition(Name)]\npublic class T { }", "Name")]
    [InlineData("[Collection(ThemeCollection.Name)] public class A { }", "")]
    [InlineData("// [Collection(\"Imaging\")] was here\npublic class A { }", "")]
    public void TheGuardSeesACollectionWithoutADocumentedDefinitionAndNothingElse(string code, string found) =>
        string.Join(",", WithoutADefinition([code])).ShouldBe(found);
}
