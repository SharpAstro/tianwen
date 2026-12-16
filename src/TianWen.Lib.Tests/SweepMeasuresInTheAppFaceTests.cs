using System.IO;
using System.Linq;
using Shouldly;
using TianWen.Lib.IO;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Every test of this project measures text in the face the apps draw (<see cref="AppFace.Text"/>), never in the platform's
/// monospace default, so a run on any OS judges what CI judges (the sweep since #2560, the rest since #2562). These guards keep
/// it from drifting back.
/// </summary>
[Trait("Category", "Invariant")]
public class SweepMeasuresInTheAppFaceTests
{
    private static readonly string[] PlatformFaceNames = ["ResolveSystemFont", "FontResolver.", "Consolas", "DejaVuSansMono", "DejaVu Sans Mono", "Courier", "BundledFonts.Resolve()"];

    /// <summary>Tests of the font resolution itself: they call <c>BundledFonts.Resolve()</c> on purpose, to judge what it finds.</summary>
    private static readonly string[] ResolutionTests = ["BundledFontsTests.cs"];

    /// <summary>Every source of the project, not a list of the tests that judge a fit: a new one is written by copying another (#2562).</summary>
    [Fact]
    public void NoTestMeasuresInAPlatformFace()
    {
        var root = ChromeMeasuresThroughTheEngineTests.FindSourceRoot();
        root.ShouldNotBeNull("the source tree was not found by walking up from the test binary; the guard would pass over nothing");

        var folder = Path.Combine(root, typeof(SweepMeasuresInTheAppFaceTests).Assembly.GetName().Name!);
        var sources = FileEnumeration.EnumerateFiles(folder, ".cs", recursive: true)
            .Where(path => !Path.GetRelativePath(folder, path).StartsWith("obj", System.StringComparison.Ordinal))
            .ToArray();
        sources.Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/')).ShouldContain("Helpers/StretchRenderCases.cs", "the guard does not reach the project's subfolders");

        var found = sources
            .Where(path => Path.GetFileName(path) != $"{nameof(SweepMeasuresInTheAppFaceTests)}.cs" && !ResolutionTests.Contains(Path.GetFileName(path)))
            .SelectMany(path => File.ReadAllLines(path).Select((line, i) => (At: $"{Path.GetFileName(path)}:{i + 1}", Code: StripComment(line))))
            .Where(l => PlatformFaceNames.Any(n => l.Code.Contains(n, System.StringComparison.OrdinalIgnoreCase)))
            .Select(l => $"{l.At} {l.Code.Trim()}")
            .ToArray();

        found.ShouldBeEmpty("a test measures in the platform's face, which is another one on each OS and none the apps draw; use AppFace.Text (#2560, #2562)");
    }

    [Fact]
    public void AppFaceFileIsBesideTheTestBinary()
        => File.Exists(AppFace.Text).ShouldBeTrue(
            $"{AppFace.Text} is missing: every text would measure as nothing and every fit would pass");

    [Fact]
    public void AppFaceIsTheFaceTheAppsBundle()
    {
        Path.GetFileName(AppFace.Text).ShouldBe(Path.GetFileName(BundledFonts.BundledTextRelativePath),
            "the apps' text face changed; point AppFace and the test project's TestFonts at it");

        // The name alone would pass a stale or different file under the same name: the bytes must be the ones each app ships.
        var root = ChromeMeasuresThroughTheEngineTests.FindSourceRoot();
        root.ShouldNotBeNull("the source tree was not found by walking up from the test binary");
        var face = File.ReadAllBytes(AppFace.Text);
        foreach (var shipped in new[]
        {
            Path.Combine(root, "TianWen.UI.Gui", BundledFonts.BundledTextRelativePath),
            Path.Combine(root, "TianWen.UI.Web", "wwwroot", BundledFonts.BundledTextRelativePath),
        })
        {
            File.Exists(shipped).ShouldBeTrue(shipped);
            File.ReadAllBytes(shipped).ShouldBe(face, $"{shipped} is not the face the tests measure in");
        }
    }

    private static string StripComment(string line)
    {
        var i = line.IndexOf("//", System.StringComparison.Ordinal);
        return i < 0 ? line : line[..i];
    }
}
