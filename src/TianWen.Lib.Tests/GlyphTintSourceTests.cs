using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: a colour glyph's night colours are the palette's <c>ColorGlyphTint</c>, handed to a renderer by DIR.Lib's
/// <c>Renderer.UsePalette</c> where a frame picks its palette. No app sets a renderer's tint itself (SharpAstro/.github#35, tianwen #2848).
/// <para>
/// What it reads: every <c>.cs</c> and <c>.razor</c> under the UI projects (<c>src/TianWen.UI.*</c>, none of them a test project), with the
/// comments blanked. (a) The one <c>ColorGlyphTint</c> statement is the palette's own in <c>GuiTheme.cs</c>; (b) the two files that paint a
/// frame on a renderer they own, <c>VkGuiRenderer.cs</c> and <c>VkPlannerTab.cs</c>, each call <c>UsePalette</c>.
/// </para>
/// </summary>
public class GlyphTintSourceTests
{
    private const string PaletteOwner = "TianWen.UI.Abstractions/GuiTheme.cs";

    private static readonly string[] UsePaletteCallers =
    [
        "TianWen.UI.Gui/VkGuiRenderer.cs",
        "TianWen.UI.Gui/VkPlannerTab.cs",
    ];

    private static readonly Regex TintAssignment = new(@"\bColorGlyphTint\b\s*=([^=]|$)", RegexOptions.NonBacktracking);
    private static readonly Regex UsePaletteCall = new(@"\.UsePalette\s*\(", RegexOptions.NonBacktracking);

    internal static string[] FindTintAssignments(string path, string code)
        => path == PaletteOwner ? [] : [.. TintAssignment.Matches(code).Select(m => $"{path}:{code.AsSpan(0, m.Index).Count('\n') + 1}")];

    internal static bool CallsUsePalette(string code) => UsePaletteCall.IsMatch(code);

    // A frame the GUI paints on a renderer: a bare BeginFrame() or a CPU surface of its own (so a new GUI renderer is found
    // here, not only if someone adds it to UsePaletteCallers).
    private static readonly Regex PaintsAFrame = new(@"(^|[^.\w])BeginFrame\s*\(\s*\)|new\s+RgbaImageRenderer\s*\(", RegexOptions.NonBacktracking);

    internal static bool PaintsOnARenderer(string code) => PaintsAFrame.IsMatch(code);

    /// <summary>True where the first <c>UsePalette</c> comes after the first <c>BeginFrame()</c> and before the first <c>RenderContent(</c>.</summary>
    internal static bool PaletteIsHandedOverInOrder(string code)
    {
        var begin = code.IndexOf("BeginFrame()", StringComparison.Ordinal);
        var use = UsePaletteCall.Match(code);
        var content = code.IndexOf("RenderContent(", begin < 0 ? 0 : begin, StringComparison.Ordinal);
        return begin >= 0 && use.Success && use.Index > begin && content > use.Index;
    }

    /// <summary>The UI projects' sources, their comments blanked.</summary>
    internal static (string Path, string Code)[] Sources(string root)
    {
        var sep = Path.DirectorySeparatorChar;
        return [.. Directory.EnumerateDirectories(root, "TianWen.UI.*")
            .SelectMany(project => new[] { ".cs", ".razor" }.SelectMany(extension => FileEnumeration.EnumerateFiles(project, extension, recursive: true)))
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Full: f))
            .Where(f => !f.Path.Contains(".Tests", StringComparison.Ordinal) && !f.Path.Contains(".E2E", StringComparison.Ordinal))
            .Select(f => (f.Path, Code: NoWallClockDeadlineTests.BlankComments(File.ReadAllText(f.Full))))];
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void NoAppSetsARenderersColourGlyphTint()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var sources = Sources(root);
        sources.Length.ShouldBeGreaterThan(100, "the UI projects' sources were found");

        sources.SelectMany(s => FindTintAssignments(s.Path, s.Code)).ShouldBeEmpty(
            "the palette states the tint (GuiTheme.NightPalette) and the frame hands it over by UsePalette; never set a renderer's (#2848)");
        sources.Single(s => s.Path == PaletteOwner).Code.ShouldContain("ColorGlyphTint");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryFramePaintedByTheGuiHandsItsPaletteToTheRenderer()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var sources = Sources(root);
        foreach (var caller in UsePaletteCallers)
        {
            CallsUsePalette(sources.Single(s => s.Path == caller).Code).ShouldBeTrue($"{caller} calls Renderer.UsePalette before it paints");
        }

        // The order: after BeginFrame (which would reset a palette), before the tab content paints.
        PaletteIsHandedOverInOrder(sources.Single(s => s.Path == "TianWen.UI.Gui/VkGuiRenderer.cs").Code).ShouldBeTrue(
            "VkGuiRenderer hands the palette over after BeginFrame() and before RenderContent(");

        // A GUI file that paints a frame on a renderer of its own is on the list, or it is a new renderer owing UsePalette.
        var painters = sources.Where(s => s.Path.StartsWith("TianWen.UI.Gui/", StringComparison.Ordinal) && PaintsOnARenderer(s.Code)).Select(s => s.Path);
        painters.Where(p => !UsePaletteCallers.Contains(p)).ShouldBeEmpty(
            "a GUI file that paints a frame must call UsePalette and be added to UsePaletteCallers (#2848)");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void TheMatchersSeeTheirFault()
    {
        FindTintAssignments("TianWen.UI.Gui/X.cs", "void F() {\n renderer.ColorGlyphTint = tint;\n}").ShouldBe(["TianWen.UI.Gui/X.cs:2"]);
        FindTintAssignments(PaletteOwner, "x with { ColorGlyphTint = t }").ShouldBeEmpty();
        CallsUsePalette("void F() { renderer.BeginFrame(); }").ShouldBeFalse();
        CallsUsePalette("void F() { _renderer.UsePalette(Palette); }").ShouldBeTrue();
        PaletteIsHandedOverInOrder("BeginFrame(); r.UsePalette(p); RenderContent(a);").ShouldBeTrue();
        PaletteIsHandedOverInOrder("BeginFrame(); RenderContent(a); r.UsePalette(p);").ShouldBeFalse();
        PaletteIsHandedOverInOrder("r.UsePalette(p); BeginFrame(); RenderContent(a);").ShouldBeFalse();
        PaintsOnARenderer("void F() { BeginFrame(); }").ShouldBeTrue();
        PaintsOnARenderer("var r = new RgbaImageRenderer(w, h);").ShouldBeTrue();
        PaintsOnARenderer("frames.BeginFrame(flagged, a, b)").ShouldBeFalse();
    }
}
