using System;
using System.Collections.Generic;
using DIR.Lib;
using SharpAstro.Raster;

namespace TianWen.UI.Abstractions;

/// <summary>
/// A question over everything else of a tab, or a refusal that has to be read: a dimmed backdrop, and a card centred on it that holds a title, the
/// message, an optional note and the answers. The one card of the live session's questions (a run's prompt, the quit's, a request for control) and of the
/// equipment tab's refused profile switch.
/// </summary>
/// <remarks>
/// <para>The backdrop takes a press itself, so nothing under the question is pressed through it.</para>
/// <para>
/// The card is as wide as its room, up to <see cref="MaxWidth"/>, its sentences wrap in it, and its height is what the engine measures of them. With every
/// sentence on one line it was as wide as the longest: a request for control is about 1300 units long, so at 150 % a window under 1950 px cut off what
/// allowing it gives. Placed by hand at a stated width before that, the quit's message ran out of its card (found live, 2026-09-28).
/// </para>
/// </remarks>
internal static class QuestionCard
{
    private const float MaxWidth = 560f;

    private static float FontSize => GuiTheme.Metrics.BaseFontSize;

    /// <param name="backdropHit">What the backdrop's own region is called.</param>
    /// <param name="bar">The colour of the bar along the card's top.</param>
    /// <param name="note">What stands under the message: a <see cref="Note"/>, the <see cref="Keys"/>, or null for nothing.</param>
    /// <param name="answers">The buttons, as high as they are: the <see cref="Answers"/>, or a row of the caller's own.</param>
    public static Layout.Node Build(string backdropHit, RGBAColor32 bar, string title, string message, Layout.Node? note, Layout.Node answers)
    {
        var gap = GuiTheme.Metrics.Padding;
        var rows = new List<Layout.Node>
        {
            Layout.Builder.Text(title, FontSize * 1.1f, GuiTheme.Palette.BodyText).WStar(),
            FormRowLayout.Paragraph(message, FontSize, GuiTheme.Palette.BodyText),
        };
        if (note is not null)
        {
            rows.Add(note);
        }
        rows.Add(answers);

        var card = Layout.Builder.VStack(
                Layout.Builder.Spacer().RowH(2f).Bg(bar),
                Layout.Builder.VStack([.. rows]).WithGap(gap).Pad(gap).WStar())
            .Bg(GuiTheme.Palette.PanelBg).WStar(max: MaxWidth);

        return Layout.Builder.Overlay(
            Layout.Builder.Spacer().Stretch().Bg(new RGBAColor32(0x00, 0x00, 0x00, 0xaa))
                .Clickable(new HitResult.ButtonHit(backdropHit), _ => { }, CursorKind.Default),
            Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), card, Layout.Builder.Spacer().HStar())
                .CrossCenter().PadX(gap));
    }

    /// <summary>A sentence under the message, a step smaller.</summary>
    public static Layout.Node Note(string text, RGBAColor32 color) => FormRowLayout.Paragraph(text, FontSize * 0.92f, color);

    /// <summary>The keys that answer, from a hint that sets them three spaces apart ("Enter: Decline   A: Allow"): each stays in one piece where the row wraps.</summary>
    public static Layout.Node Keys(string hint)
    {
        var keys = hint.Split("   ", StringSplitOptions.RemoveEmptyEntries);
        var nodes = new Layout.Node[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            nodes[i] = Layout.Builder.Text(keys[i], FontSize * 0.92f, GuiTheme.Palette.BodyText);
        }
        return Layout.Builder.WrapH(nodes).WithGap(FontSize).WStar();
    }

    /// <summary>Two answers, the default on the right, each half the card; one above the other where the longer one's words need more than that.</summary>
    public static Layout.Node Answers(Layout.Node other, Layout.Node @default)
    {
        var gap = GuiTheme.Metrics.Padding;
        return Layout.Builder.Grid(2, other, @default).WithGaps(gap, gap).WStar()
            .OrWhenNarrow(Layout.Builder.VStack(other, @default).WithGap(gap).WStar());
    }
}
