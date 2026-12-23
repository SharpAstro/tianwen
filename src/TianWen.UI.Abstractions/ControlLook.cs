using DIR.Lib;
using SharpAstro.Raster;

namespace TianWen.UI.Abstractions;

/// <summary>
/// How a control stands: its fill, the fill it lights to under the pointer, the ink of its words and marks, and the edge round it where it has one.
/// </summary>
/// <remarks>
/// One value and not four colours, because it is only right whole. At night what is chosen stands on a dark fill that says nothing by itself, so a place that
/// took the fill and forgot the edge would show no choice at all. <see cref="GuiTheme"/> hands the looks out: <see cref="GuiTheme.Chosen"/>,
/// <see cref="GuiTheme.ChosenOr"/> and <see cref="GuiTheme.ValueButtonOr"/>.
/// </remarks>
/// <param name="EdgeWidth">In design units; read only where there is an <paramref name="Edge"/>.</param>
public readonly record struct ControlLook(RGBAColor32 Fill, RGBAColor32 Lit, RGBAColor32 Ink, RGBAColor32? Edge = null, float EdgeWidth = 1f)
{
    /// <summary>
    /// The ink of a word or a mark that has a colour of its own (a lesser word, a state) where it stands on this look: that colour as far as it is read on the
    /// fill (<see cref="GuiTheme.ReadableInk(RGBAColor32, RGBAColor32)"/>), but <see cref="Ink"/> inside an edge, where the words say what the edge says.
    /// </summary>
    public RGBAColor32 InkFor(RGBAColor32 own) => Edge is null ? GuiTheme.ReadableInk(Fill, own) : Ink;

    /// <summary>The style of a group of segments whose chosen one stands like this and whose others take the three colours given.</summary>
    /// <param name="scale">The surface's pixels per design unit, for a tree laid out in device pixels (<see cref="DesignScale.One"/>); 1 in every other.</param>
    public Layout.ButtonGroupStyle InGroup(RGBAColor32 unselectedFill, RGBAColor32 unselectedInk, RGBAColor32 unselectedLit, float scale = 1f)
        => new Layout.ButtonGroupStyle(Fill, unselectedFill, Ink, unselectedInk, unselectedLit) { SelectedEdge = Edge, SelectedEdgeWidth = EdgeWidth * scale };
}

/// <summary>Draws a <see cref="ControlLook"/>'s edge round a declared control.</summary>
public static class ControlLookExtensions
{
    extension(Layout.Node control)
    {
        /// <summary>This control with the edge of <paramref name="look"/> round it, or the control itself where the look has none. The last call of its chain.</summary>
        /// <remarks>
        /// The edge is laid OVER the control and takes no room, as <see cref="Layout.ButtonGroupStyle.SelectedEdge"/> is: a border of the control's own is part
        /// of its measure, so what was chosen would grow by it and push its neighbours. It goes round the control's own corners. What a row reads of its
        /// children is handed on to the node that stands in for the control. A cell grid draws no edge, since a border there costs a column either side; the ink
        /// says it.
        /// </remarks>
        /// <param name="scale">The surface's pixels per design unit, for a tree laid out in device pixels (<see cref="DesignScale.One"/>); 1 in every other.</param>
        public Layout.Node WithEdgeOf(in ControlLook look, float scale = 1f)
            => look.Edge is { } edge
                ? Layout.Builder.Overlay(control, Layout.Builder.Spacer().Stretch().Border(edge, look.EdgeWidth * scale, control.CornerRadius).OrInCells(Layout.Builder.Spacer())) with
                {
                    Width = control.Width,
                    Height = control.Height,
                    LeadingGap = control.LeadingGap,
                    CollapseThreshold = control.CollapseThreshold,
                }
                : control;
    }
}
