using DIR.Lib;
using SharpAstro.Raster;

namespace TianWen.UI.Abstractions;

// The one look of the selected row of a list in the workbench (docs/designs/workbench/Import.dc.html, ".grp.sel"): a fill tinted
// with the accent and a bar of the accent at the row's left edge. The Import page's group list and the Main screen's tree both
// build their rows through it, so a selection reads the same wherever it is. The row's own text keeps its ink, so it is judged
// against the tint (WorkbenchImportScreenTests), never against a selection colour of another screen.
public sealed partial class WorkbenchScreen<TSurface>
{
    /// <summary>The width of the accent bar at the left of a selected row, in design units.</summary>
    internal const float SelectedBarWidth = 2f;

    /// <summary>How far the selected row's fill is mixed from the list's background towards the accent.</summary>
    internal const float SelectedTint = 0.08f;

    /// <summary>The fill of a selected row drawn on <paramref name="background"/>.</summary>
    internal static RGBAColor32 SelectedRowFill(RGBAColor32 background) => GuiTheme.Mix(background, GuiTheme.Palette.Accent, SelectedTint);

    /// <summary>
    /// <paramref name="content"/> as a row of a list on <paramref name="background"/>: selected, it is tinted with an accent bar at
    /// the left; not selected, it keeps the same bar's room (transparent) so nothing moves when the selection does.
    /// </summary>
    private static Layout.Node SelectableRow(Layout.Node content, bool selected, RGBAColor32 background)
    {
        var palette = GuiTheme.Palette;
        var fill = selected ? SelectedRowFill(background) : background;
        var bar = Layout.Builder.Spacer().WFixed(SelectedBarWidth).HStar().Bg(selected ? palette.Accent : fill);
        return Layout.Builder.HStack(bar, content.WStar().HStar())
            .WithGap(0f).Bg(fill).BgHover(GuiTheme.Hover(fill)).Radius(4f).WStar();
    }
}
