using System.IO;
using System.Linq;
using System.Xml.Linq;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The web project blanks <c>NODE_OPTIONS</c> for its emscripten steps (#2906). Where the <c>wasm-tools</c> workload is
/// installed its build links with emcc, whose bundled Node refuses an option such as <c>--use-system-ca</c> and exits 9.
/// CI has no <c>wasm-tools</c> workload in <c>dotnet.yml</c>, so no build there would see the item go: only this test.
/// </summary>
public class EmscriptenNodeOptionsTests
{
    [Fact]
    [Trait("Category", "Invariant")]
    public void TheWebProjectBlanksNodeOptionsForTheEmscriptenSteps()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } src)
        {
            Assert.Skip("the sources are not beside the binaries here");
            return;
        }

        var project = File.ReadAllText(Path.Combine(src, "TianWen.UI.Web", "TianWen.UI.Web.csproj"));

        BlanksNodeOptions(project).ShouldBeTrue(
            "TianWen.UI.Web.csproj must hold <EmscriptenEnvVars Include=\"NODE_OPTIONS=\" /> with no Condition (#2906)");
    }

    /// <summary>
    /// The reading itself, on small texts: the real project holds no commented-out or conditioned item, so on the real
    /// file alone either check could be deleted and nothing would say so.
    /// </summary>
    [Fact]
    public void AnItemInACommentOrUnderAConditionDoesNotCount()
    {
        const string Item = @"<EmscriptenEnvVars Include=""NODE_OPTIONS="" />";

        BlanksNodeOptions($"<Project><ItemGroup>{Item}</ItemGroup></Project>").ShouldBeTrue();
        BlanksNodeOptions($"<Project><ItemGroup><!-- {Item} --></ItemGroup></Project>").ShouldBeFalse();
        BlanksNodeOptions($"<Project><ItemGroup Condition=\"'$(X)' == 'true'\">{Item}</ItemGroup></Project>").ShouldBeFalse();
        BlanksNodeOptions(@"<Project><ItemGroup><EmscriptenEnvVars Include=""NODE_OPTIONS="" Condition=""'$(X)' == 'true'"" /></ItemGroup></Project>")
            .ShouldBeFalse();
    }

    private static bool BlanksNodeOptions(string project)
        => XDocument.Parse(project)
            .Descendants("EmscriptenEnvVars")
            .Any(static item => (string?)item.Attribute("Include") == "NODE_OPTIONS="
                && item.AncestorsAndSelf().All(static element => element.Attribute("Condition") is null));
}
