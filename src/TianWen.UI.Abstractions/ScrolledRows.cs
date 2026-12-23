using System;
using DIR.Lib;

namespace TianWen.UI.Abstractions;

/// <summary>The rows of a list whose <see cref="ListScrollController"/> takes its presses: a tap there chooses a row and a drag scrolls.</summary>
internal static class ScrolledRows
{
    /// <summary>
    /// A part of such a row that is a region of its own, as one that says something on hover is. A press ends at the region it lands on, so the part hands it
    /// on to the list's controller, which sees the move and the release after it as ever: without this a tap or a drag begun on the part did nothing.
    /// </summary>
    public static Layout.Node InScrolledRow(this Layout.Node part, HitResult hit, ListScrollController list, Action redraw)
        => part.Pressable(hit, press =>
        {
            if (list.HandleInput(new InputEvent.MouseDown(press.X, press.Y, press.Button, press.Modifiers, press.Clicks)))
            {
                redraw();
            }

            // The controller's gesture, not one the router is to follow.
            return null;
        }, CursorKind.Default);
}
