using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A build on a developer's machine runs no code analyzers, and CI's build of the whole solution does (#3031): were they off in both, nobody would see what they report.
/// </summary>
[Trait("Category", "Invariant")]
public class AnalyzersRunOnCiTests
{
    [Fact]
    public void CiBuildsTheWholeSolutionWithTheAnalyzersThatALocalBuildLeavesOut()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } source)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }
        var props = File.ReadAllText(Path.Combine(source, "Directory.Build.props"));
        var workflow = File.ReadAllLines(Path.Combine(source, "..", ".github", "workflows", "dotnet.yml"));

        Regex.IsMatch(props, """<PropertyGroup Condition="'\$\(ContinuousIntegrationBuild\)' != 'true'">\s*<RunAnalyzersDuringBuild Condition="'\$\(RunAnalyzersDuringBuild\)' == ''">false<""")
            .ShouldBeTrue("a build leaves the analyzers out only where it is not CI's");
        // The one line that builds all: it names no project.
        var whole = workflow.Where(static line => line.Contains("run: dotnet build -c $BUILD_CONF --no-restore", StringComparison.Ordinal)).ShouldHaveSingleItem();
        whole.ShouldContain("-p:ContinuousIntegrationBuild=true");
        whole.ShouldNotContain("RunAnalyzers");
    }
}
