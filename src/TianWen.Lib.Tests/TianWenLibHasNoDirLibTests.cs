using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// TianWen.Lib does not depend on DIR.Lib (#2826): it draws with SharpAstro.Raster, and the UI projects own the
/// layout and font homes. A reference or a using directive put back would pull the whole UI library into every
/// consumer of the package without anything failing, so the project file and the sources are read here.
/// </summary>
public partial class TianWenLibHasNoDirLibTests
{
    [GeneratedRegex(@"<(SiblingReference|PackageReference|ProjectReference)\b[^>]*(SharpAstro\.DIR|DIR\.Lib)", RegexOptions.IgnoreCase)]
    private static partial Regex DirReference { get; }

    [GeneratedRegex(@"^\s*(global\s+)?using\s+(static\s+)?(\w+\s*=\s*)?DIR\.", RegexOptions.Multiline)]
    private static partial Regex DirUsing { get; }

    [Fact]
    [Trait("Category", "Invariant")]
    public void TianWenLibReferencesNoDirLibAndUsesNoDirNamespace()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } src)
        {
            Assert.Skip("the sources are not beside the binaries here");
            return;
        }

        var libDir = Path.Combine(src, "TianWen.Lib");
        var csproj = File.ReadAllText(Path.Combine(libDir, "TianWen.Lib.csproj"));
        var withoutComments = Regex.Replace(csproj, @"<!--.*?-->", "", RegexOptions.Singleline);

        DirReference.IsMatch(withoutComments).ShouldBeFalse(
            "TianWen.Lib.csproj references SharpAstro.DIR or DIR.Lib: draw with SharpAstro.Raster instead");

        var offenders = Directory.EnumerateFiles(libDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => DirUsing.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(libDir, f))
            .ToArray();

        offenders.ShouldBeEmpty("a TianWen.Lib source imports a DIR namespace");
    }
}
