using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DIR.Lib;
using SharpAstro.Fonts.Rendering;
using SharpAstro.Raster;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Every emoji that the UI draws is seen at night, on every ground it may rest on. The other tests of the night's emoji ask whether they are in its one hue, and a
/// glyph that is as good as black is: with SharpAstro.Fonts 3.3 the planner's sun had no rays and its snowflake was in pieces, and all of them passed.
/// <para>
/// What it reads: the emoji in every <c>.cs</c> and <c>.razor</c> under the UI projects (<see cref="GlyphTintSourceTests.Sources"/>), written out or as an escape, so
/// one that is new in the UI is read as well. What it measures is the colour of each solid pixel at full strength, as a contrast is stated, not the pixel mixed with
/// its ground: the soft edge of a glyph has less.
/// </para>
/// </summary>
public class EveryEmojiIsSeenAtNightTests
{
    private static readonly Regex Escape = new(@"\\U(?<long>[0-9A-Fa-f]{8})|\\u(?<short>[0-9A-Fa-f]{4})", RegexOptions.NonBacktracking);

    /// <summary>The characters of <paramref name="code"/> beyond ASCII, those written as an escape included.</summary>
    internal static IEnumerable<Rune> RunesOf(string code)
        => Escape.Replace(code, static m => m.Groups["long"] is { Success: true } four
                ? char.ConvertFromUtf32(int.Parse(four.ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                : ((char)int.Parse(m.Groups["short"].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString())
            .EnumerateRunes().Where(static rune => !rune.IsAscii);

    [Theory]
    [Trait("Category", "Invariant")]
    [InlineData(14f)]
    [InlineData(20f)]
    [InlineData(32f)]
    public void AQuarterOfItsFaceHasTheContrastOfAnIcon(float pixelsPerEm)
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var night = GuiTheme.NightPalette;
        var tint = night.ColorGlyphTint ?? throw new InvalidOperationException("the night palette states no tint for colour glyphs");
        // A pressed control is brighter still (2.8:1), for as long as the button is down.
        (string Name, RGBAColor32 Color)[] grounds =
        [
            ("the page", night.ContentBg), ("a panel", night.PanelBg), ("a header", night.HeaderBg), ("a control", night.ControlFill),
            ("a control under the pointer", night.ControlFillHover), ("a selected row", night.Selection),
        ];

        var rasterizer = new ManagedFontRasterizer();
        var (seen, unseen) = (0, new List<string>());
        foreach (var rune in GlyphTintSourceTests.Sources(root).SelectMany(static s => RunesOf(s.Code)).Distinct())
        {
            var glyph = rasterizer.RasterizeGlyph(AppFace.Emoji, pixelsPerEm, rune);
            if (!glyph.IsColored)
            {
                continue;
            }

            seen++;
            var face = tint.Apply(glyph).Rgba;
            foreach (var (name, ground) in grounds)
            {
                var contrasts = Enumerable.Range(0, face.Length / 4)
                    .Where(i => face[(4 * i) + 3] >= GlyphTint.SolidAlpha)
                    .Select(i => (double)RGBAColor32.ContrastRatio(new RGBAColor32(face[4 * i], face[(4 * i) + 1], face[(4 * i) + 2]), ground))
                    .Order().ToArray();
                if (contrasts[contrasts.Length * 3 / 4] is var quarter && quarter < GuiTheme.MarkContrast)
                {
                    unseen.Add($"{rune} U+{rune.Value:X4} on {name}: {quarter:F2}:1");
                }
            }
        }

        seen.ShouldBeGreaterThan(30, "the UI's emoji were found and drawn");
        unseen.ShouldBeEmpty();
    }

    [Fact]
    public void AnEmojiIsFoundHoweverItIsWritten()
        => RunesOf("""Icon("\U0001F319") + '\u2600' + "\uD83C\uDFAF" + "🌌" """).Select(static r => r.Value).ShouldBe([0x1F319, 0x2600, 0x1F3AF, 0x1F30C]);
}
