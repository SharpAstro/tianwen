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
/// Every emoji that the UI draws is seen at night, on every ground it may rest on, and whole. The other tests of the night's emoji ask whether they are in its one
/// hue, and a glyph that is as good as black is: with SharpAstro.Fonts 3.3 the planner's sun had no rays and its snowflake was in pieces, and all of them passed.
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
        var (seen, unseen) = (0, new List<string>());
        foreach (var (rune, _, night) in EmojiOfTheUi(pixelsPerEm))
        {
            seen++;
            foreach (var (name, ground) in Grounds)
            {
                var contrasts = night.Select(c => (double)RGBAColor32.ContrastRatio(c, ground)).Order().ToArray();
                if (contrasts[contrasts.Length * 3 / 4] is var quarter && quarter < GuiTheme.MarkContrast)
                {
                    unseen.Add($"{rune} U+{rune.Value:X4} on {name}: {quarter:F2}:1");
                }
            }
        }

        seen.ShouldBeGreaterThan(30, "the UI's emoji were found and drawn");
        unseen.ShouldBeEmpty();
    }

    /// <summary>
    /// What is not dark in the glyph, 0.4 as bright as its brightest pixel, is told apart from the ground (1.5:1), but for the shade along the edge of a tile. With
    /// SharpAstro.Fonts 3.4 every glyph had its bright quarter, and the house of the side bar had lost its roof and the target its outer ring.
    /// </summary>
    [Theory]
    [Trait("Category", "Invariant")]
    [InlineData(14f)]
    [InlineData(20f)]
    [InlineData(32f)]
    public void ItKeepsItsOutline(float pixelsPerEm)
    {
        var (seen, lost) = (0, new List<string>());
        foreach (var (rune, day, night) in EmojiOfTheUi(pixelsPerEm))
        {
            seen++;
            var notDark = day.Max(static c => c.Luminance) * 0.4f;
            foreach (var (name, ground) in Grounds)
            {
                var gone = day.Zip(night).Count(p => p.First.Luminance >= notDark && RGBAColor32.ContrastRatio(p.Second, ground) < 1.5);
                if (gone > day.Count * 0.15)
                {
                    lost.Add($"{rune} U+{rune.Value:X4} on {name}: {gone} of {day.Count} pixels");
                }
            }
        }

        seen.ShouldBeGreaterThan(30, "the UI's emoji were found and drawn");
        lost.ShouldBeEmpty();
    }

    // What an icon rests on at night. A pressed control is brighter still, for as long as the button is down.
    private static readonly (string Name, RGBAColor32 Color)[] Grounds =
    [
        ("the page", GuiTheme.NightPalette.ContentBg), ("a panel", GuiTheme.NightPalette.PanelBg), ("a header", GuiTheme.NightPalette.HeaderBg),
        ("a control", GuiTheme.NightPalette.ControlFill), ("a control under the pointer", GuiTheme.NightPalette.ControlFillHover),
        ("a selected row", GuiTheme.NightPalette.Selection),
    ];

    // The solid pixels of every emoji in the UI's sources, in the glyph's own colours and in the night's, in one order.
    private static IEnumerable<(Rune Rune, List<RGBAColor32> Day, List<RGBAColor32> Night)> EmojiOfTheUi(float pixelsPerEm)
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            yield break;
        }

        var tint = GuiTheme.NightPalette.ColorGlyphTint ?? throw new InvalidOperationException("the night palette states no tint for colour glyphs");
        var rasterizer = new ManagedFontRasterizer();
        foreach (var rune in GlyphTintSourceTests.Sources(root).SelectMany(static s => RunesOf(s.Code)).Distinct())
        {
            var glyph = rasterizer.RasterizeGlyph(AppFace.Emoji, pixelsPerEm, rune);
            if (glyph.IsColored)
            {
                yield return (rune, SolidPixels(glyph), SolidPixels(tint.Apply(glyph)));
            }
        }
    }

    private static List<RGBAColor32> SolidPixels(RgbaGlyphBitmap glyph)
        => [.. glyph.Rgba.Chunk(4).Where(static p => p[3] >= GlyphTint.SolidAlpha).Select(static p => new RGBAColor32(p[0], p[1], p[2]))];

    [Fact]
    public void AnEmojiIsFoundHoweverItIsWritten()
        => RunesOf("""Icon("\U0001F319") + '\u2600' + "\uD83C\uDFAF" + "🌌" """).Select(static r => r.Value).ShouldBe([0x1F319, 0x2600, 0x1F3AF, 0x1F30C]);
}
