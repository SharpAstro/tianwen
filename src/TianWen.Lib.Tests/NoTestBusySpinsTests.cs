using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: no test project uses <c>SpinWait</c>, <c>SpinUntil</c> or <c>SpinOnce</c>.
/// <para>
/// Why: a reader or a sweep that spins to win a race holds a core while it waits, and only finds the fault by luck (#2803: the
/// lens-hold wait order was read by a spinning reader, and the recording against interlude claim was swept for 300 rounds of up to
/// 400 us of spinning each). A test that needs a known order uses a clock that notes it, or a seam that stops the code at the known
/// point, as <c>LiveSessionPreviewViewerTests</c> and <c>PlanetaryCaptureInterludeTests</c> now do. The fake-clock pump's yields are
/// a separate rule (#2081, <see cref="OneThreadMovesTheFakeClockTests"/>) and are not matched here.
/// </para>
/// </summary>
[Trait("Category", "Invariant")]
public class NoTestBusySpinsTests
{
    private static readonly Regex Spin = new(@"\b(?:SpinWait|SpinUntil|SpinOnce)\b", RegexOptions.NonBacktracking);

    private static string[] HitsIn(string file, string text)
    {
        var code = NoWallClockDeadlineTests.BlankComments(text);
        // SpinWait.SpinUntil names two of the words: one hit per line, not per word.
        return [.. Spin.Matches(code).Select(match => $"{file}:{code.AsSpan(0, match.Index).Count('\n') + 1}").Distinct()];
    }

    [Fact]
    public void NoTestBusySpins()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the sources are not beside the test binary");
            return;
        }

        var sep = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateDirectories(root, "TianWen.Lib.Tests*")
            .Concat(Directory.EnumerateDirectories(root, "TianWen.UI.Web.E2E"))
            .SelectMany(project => FileEnumeration.EnumerateFiles(project, ".cs", recursive: true))
            .Where(file => !file.Contains($"{sep}obj{sep}", StringComparison.Ordinal)
                && !file.Contains($"{sep}bin{sep}", StringComparison.Ordinal)
                && Path.GetFileName(file) != $"{nameof(NoTestBusySpinsTests)}.cs")
            .ToArray();
        files.Length.ShouldBeGreaterThan(100, "premise: the test projects were found");

        files.SelectMany(file => HitsIn(Path.GetRelativePath(root, file), File.ReadAllText(file))).ShouldBeEmpty(
            "a test never busy-spins. Wait on a clock that notes the order, or a seam that stops the code at the known point.");
    }

    [Theory]
    [InlineData("Thread.SpinWait(1);", 1)]
    [InlineData("SpinWait.SpinUntil(() => done, 100);", 1)]
    [InlineData("var s = new SpinWait();", 1)]
    [InlineData("spinner.SpinOnce();", 1)]
    [InlineData("await Task.Yield();", 0)]
    [InlineData("// Thread.SpinWait(1) was here\nawait Task.Yield();", 0)]
    public void TheGuardSeesASpinAndNothingElse(string code, int hits) => HitsIn("a.cs", code).Length.ShouldBe(hits);
}
