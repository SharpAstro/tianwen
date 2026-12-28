using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: the event loop owns the caret's blink and its rest (#2723, SharpAstro/.github#13). A host that blinks it by
/// hand (a per-tab <c>CaretPhase</c>, a <c>CaretBlink.PhaseAt</c> compared in the redraw check, a timed need for the next flip)
/// asks for two frames a second for as long as a field has the keyboard, and never lets the caret rest.
/// <para>
/// What it reads: every <c>.cs</c> and <c>.razor</c> of the projects under <c>src/</c> that are neither test nor E2E projects, comments
/// blanked. No hit may set <c>CaretPhase</c> (reading the loop's phase is allowed), nor name <c>PaintedCaretPhase</c>, <c>CaretBlink.PhaseAt</c> or <c>UntilCaretFlips</c>, and
/// <c>tianwen-gui</c>'s <c>Program.cs</c> hands the loop the window's settings (<c>Ui = guiRenderer.Ui</c>). Nor may a hit name
/// <c>SetTextInputArea</c> or <c>OnTextEditing</c>: the loop places the input method too (#3018), and a host's own call wins over it.
/// </para>
/// </summary>
[Trait("Category", "Invariant")]
public class NoHostDrivesTheCaretTests
{
    private static readonly Regex Forbidden = new(@"\bCaretPhase\s*=[^=]|\bPaintedCaretPhase\b|CaretBlink\s*\.\s*PhaseAt|\bUntilCaretFlips\b", RegexOptions.NonBacktracking);
    private static readonly Regex PlacesTheInputMethod = new(@"\bSetTextInputArea\b|\bOnTextEditing\b", RegexOptions.NonBacktracking);
    private static readonly Regex HandsTheLoopItsUi = new(@"\bUi\s*=\s*guiRenderer\.Ui\b", RegexOptions.NonBacktracking);

    [Fact]
    public void NoHostBlinksTheCaretByHand()
        => NoSourceMatches(Forbidden, "SdlEventLoop owns the caret's blink and rest (SdlEventLoop.Ui); a host that blinks it by hand asks for two frames a second");

    [Fact]
    public void NoHostPlacesTheInputMethodByHand()
        => NoSourceMatches(PlacesTheInputMethod, "SdlEventLoop places the input method from the window's settings (SdlEventLoop.Ui); a host's own call wins over it");

    private static void NoSourceMatches(Regex forbidden, string why)
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var sep = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateDirectories(root)
            .SelectMany(project => new[] { ".cs", ".razor" }.SelectMany(extension => FileEnumeration.EnumerateFiles(project, extension, recursive: true)))
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Full: f))
            .Where(f => !f.Path.Contains(".Tests", StringComparison.Ordinal) && !f.Path.Contains(".E2E", StringComparison.Ordinal))
            .ToArray();
        files.Length.ShouldBeGreaterThan(100, "the sources were found");

        var hits = files.SelectMany(file =>
        {
            var code = NoWallClockDeadlineTests.BlankComments(File.ReadAllText(file.Full));
            return forbidden.Matches(code).Select(match => $"{file.Path}:{code.AsSpan(0, match.Index).Count('\n') + 1}");
        }).ToArray();

        hits.ShouldBeEmpty(why);
    }

    [Fact]
    public void TheGuiHandsTheLoopItsWindowSettings()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var program = Path.Combine(root, "TianWen.UI.Gui", "Program.cs");
        HandsTheLoopItsUi.IsMatch(NoWallClockDeadlineTests.BlankComments(File.ReadAllText(program))).ShouldBeTrue("without Ui the loop does not blink or rest the caret");
    }
}
