using System.IO;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: the nightly native compile (<c>heavy-tests.yml</c>, <c>native-programs</c>) takes the apps' LFS set from
/// <c>APP_LFS_INCLUDE</c> of <c>dotnet.yml</c> and never spells it again. A spelling that fell behind would still find the
/// cache entry of the old set and pass, with the new objects left as pointers.
/// </summary>
[Trait("Category", "Invariant")]
public class NightlyTakesTheAppsLfsListTests
{
    // The shape the job's sed reads.
    private static readonly Regex AppList = new(@"^  APP_LFS_INCLUDE: '[^']+'\r?$", RegexOptions.Multiline | RegexOptions.NonBacktracking);
    private static readonly Regex BuildEntry = new(@"include: (.+?)\r?\n\s+cache-prefix: lfs-build\r?$", RegexOptions.Multiline | RegexOptions.NonBacktracking);

    [Fact]
    public void TheNightlyReadsTheListOfDotnetYml()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var workflows = Path.Combine(root, "..", ".github", "workflows");
        AppList.Count(File.ReadAllText(Path.Combine(workflows, "dotnet.yml")))
            .ShouldBe(1, "heavy-tests.yml reads APP_LFS_INCLUDE out of dotnet.yml as one single-quoted line");

        var nightly = File.ReadAllText(Path.Combine(workflows, "heavy-tests.yml"));
        var includes = BuildEntry.Matches(nightly);
        includes.Count.ShouldBe(1, "the native compile takes one lfs-build entry");
        includes[0].Groups[1].Value.ShouldBe("${{ steps.app-lfs.outputs.include }}");
    }
}
