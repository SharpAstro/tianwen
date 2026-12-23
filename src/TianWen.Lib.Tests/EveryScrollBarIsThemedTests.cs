using System;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard: every list of the app is drawn through <c>GuiTheme.Themed</c>, which gives its scroll bar the palette's colours. The library's own are a fixed
/// blue-grey, near-black on a light page and the one blue on a page at night. While each list stated them for itself, two were found without in review
/// (#1635 and the workbench's), and five more in pictures of the night with every menu (2026-12-23).
/// <para>
/// What it reads: every <c>.cs</c> and <c>.razor</c> under the UI projects (<c>src/TianWen.UI.*</c>), with the comments blanked. Each <c>.WithScroll(</c> is given a
/// <c>GuiTheme.Themed(...)</c>, each <c>.DrawScrollBar(</c> is called on one, and so is the menu each <c>Builder.Dropdown(</c> is given after its anchor. Any
/// other list the library lays out for itself, as the notifications', is not seen here and has a test of its own.
/// </para>
/// </summary>
public class EveryScrollBarIsThemedTests
{
    private const string Themed = "GuiTheme.Themed(";

    private static readonly Regex Scrolled = new(@"\.WithScroll\s*\(\s*", RegexOptions.NonBacktracking);
    private static readonly Regex Drawn = new(@"\.DrawScrollBar\s*\(", RegexOptions.NonBacktracking);
    private static readonly Regex Menu = new(@"\bBuilder\.Dropdown\s*\(", RegexOptions.NonBacktracking);
    private static readonly Regex DrawnThemed = new(@"GuiTheme\.Themed\([\w.]+\)\s*\.DrawScrollBar\s*\(", RegexOptions.NonBacktracking);

    internal static string[] FindBars(string path, string code)
    {
        var themed = DrawnThemed.Matches(code).Select(static m => m.Index + m.Length).ToHashSet();
        return [.. Scrolled.Matches(code).Where(m => !code.AsSpan(m.Index + m.Length).StartsWith(Themed, StringComparison.Ordinal))
            .Concat(Drawn.Matches(code).Where(m => !themed.Contains(m.Index + m.Length)))
            .Concat(Menu.Matches(code).Where(m => !code.AsSpan(SecondArgument(code, m.Index + m.Length)).StartsWith(Themed, StringComparison.Ordinal)))
            .Select(m => $"{path}:{code.AsSpan(0, m.Index).Count('\n') + 1}")];
    }

    /// <summary>Where a call's second argument starts, <paramref name="first"/> being where its first does; the end of the code where it has none.</summary>
    private static int SecondArgument(string code, int first)
    {
        var depth = 0;
        for (var at = first; at < code.Length && depth >= 0; at++)
        {
            if (code[at] is ',' && depth == 0)
            {
                return code.Length - code.AsSpan(at + 1).TrimStart().Length;
            }

            depth += code[at] switch { '(' or '[' or '{' => 1, ')' or ']' or '}' => -1, _ => 0 };
        }

        return code.Length;
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryListIsDrawnThroughTheTheme()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var sources = GlyphTintSourceTests.Sources(root);
        sources.Sum(static s => Scrolled.Count(s.Code) + Drawn.Count(s.Code)).ShouldBeGreaterThan(15, "the app's lists were found");
        sources.Sum(static s => Menu.Count(s.Code)).ShouldBeGreaterThan(5, "and its menus");

        sources.SelectMany(static s => FindBars(s.Path, s.Code)).ShouldBeEmpty(
            "write .WithScroll(GuiTheme.Themed(scroll)), GuiTheme.Themed(scroll).DrawScrollBar(FillRect) or Builder.Dropdown(anchor, GuiTheme.Themed(menu), ...), so that the bar has the palette's colours in every theme");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void TheMatchersSeeTheirFault()
    {
        FindBars("X.cs", "a\n  .WithScroll(_scroll)").ShouldBe(["X.cs:2"]);
        FindBars("X.cs", "a.WithScroll(GuiTheme.Themed(_scroll))").ShouldBeEmpty();
        FindBars("X.cs", "_scroll.DrawScrollBar(FillRect);").ShouldBe(["X.cs:1"]);
        FindBars("X.cs", "GuiTheme.Themed(_scroll).DrawScrollBar(FillRect);").ShouldBeEmpty();
        FindBars("X.cs", "GuiTheme.Themed(_scroll); _scroll.DrawScrollBar(FillRect);").ShouldBe(["X.cs:1"], "the call beside it is not the one that draws");
        FindBars("X.cs", "Layout.Builder.Dropdown(new RectF32(a, b, c, 0f), menu,\n  fontSize: 14f)").ShouldBe(["X.cs:1"], "the anchor's commas are its own");
        FindBars("X.cs", "Layout.Builder.Dropdown(new RectF32(a, b, c, 0f),\n  GuiTheme.Themed(menu), fontSize: 14f)").ShouldBeEmpty();
    }
}
