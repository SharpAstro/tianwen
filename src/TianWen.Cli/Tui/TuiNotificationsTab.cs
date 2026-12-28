using System.Diagnostics.CodeAnalysis;
using Console.Lib;
using DIR.Lib;
using DIR.Lib.Notifications;
using TianWen.UI.Abstractions;

namespace TianWen.Cli.Tui;

/// <summary>
/// TUI notifications history tab. It draws DIR.Lib's <see cref="NotificationsLayout.BuildList"/> in cells from the same
/// <see cref="NotificationsProjection"/> the GUI's tab draws, so the two hosts draw one declaration (#2230). Newest first.
/// Keyboard: Up/Down scroll one row, PgUp/PgDn page, Home/End jump to ends, C clears. Mouse wheel scrolls; a click on the
/// list's Clear clears.
/// </summary>
internal sealed class TuiNotificationsTab : TuiTabBase
{
    private readonly GuiAppState _appState;
    private readonly ViewContexts _contexts;

    // One projection per tab instance, so the list's scroll position survives a tab switch (Attach rebuilds the widgets,
    // not this).
    private readonly NotificationsProjection _projection = new() { MarksOnFirstLine = true };
    private TextBar? _statusBar;

    public TuiNotificationsTab(GuiAppState appState, ViewContexts contexts)
    {
        _appState = appState;
        _contexts = contexts;

        // A cell host draws no scrollbar (CellLayout). The list scrolls by one cell row, whatever a message takes (a Chinese one
        // wraps over several): one design unit of the pixel-authored convention is 1/16 of a row, so an atom is one row's 16.
        var scroll = _projection.State.ListScroll;
        scroll.Mode = ScrollBarMode.None;
        scroll.AtomDesignUnits = CellRowDesignUnits;
        scroll.WheelStepAtoms = 1f;
    }

    /// <summary>
    /// The shared list is a pixel-authored tree, so it is arranged as one; this tab's own pieces (the rig's line, the
    /// status bar) state their heights in the same units.
    /// </summary>
    protected override CellMeasureContext MeasureContext => CellMeasureContext.PixelAuthored;

    /// <summary>Design units in one cell row under <see cref="CellMeasureContext.PixelAuthored"/>.</summary>
    private const float CellRowDesignUnits = 16f;

    /// <summary>How many rows a wheel notch moves.</summary>
    private const int WheelRows = 3;

    /// <summary>The list's look in cells: no gap between rows (a row is a whole cell row), padding that is one column a side.</summary>
    internal static NotificationsStyle CellStyle { get; } = new()
    {
        FontSize = CellRowDesignUnits,
        Padding = 8f,
        Gap = 0f,
    };

    /// <summary>The list's scroll, in rows from the newest; what a tab switch must keep.</summary>
    internal int ListScrollOffset => (int)_projection.State.ListScroll.Offset;

    [MemberNotNullWhen(true, nameof(_statusBar))]
    protected override bool IsReady => _statusBar is not null;

    private const string StatusKey = "status";

    protected override void CreateWidgets() => _statusBar = new TextBar(Host(StatusKey));

    /// <summary>On a rig's view a line naming the rig, then DIR.Lib's list, then the one-row status bar.</summary>
    protected override Layout.Node BuildLayout()
    {
        var list = NotificationsLayout.BuildList(_projection.Feed, _projection.State, NotificationsProjection.Colors, CellStyle).Stretch();
        var status = Layout.Builder.Fill(key: StatusKey).RowH(CellRowDesignUnits);

        if (TianWen.UI.Abstractions.NotificationFeed.Of(_contexts.Active, _appState).RigName is { } rig)
        {
            var colors = NotificationsProjection.Colors;
            var name = Layout.Builder.Text($" Notes from {rig}", CellRowDesignUnits, colors.Dim, TextAlign.Near, TextAlign.Center, TextTrim.End)
                .WithTooltip($"Notes from {rig}").Bg(colors.Surface).WStar().RowH(CellRowDesignUnits);
            return Layout.Builder.VStack(name, list, status);
        }

        return Layout.Builder.VStack(list, status);
    }

    protected override void PaintHost(string key, Rect<int> rect, bool geometryChanged)
    {
        if (key == StatusKey)
        {
            _statusBar?.Render();
        }
    }

    protected override void RenderContent()
    {
        if (!IsReady) return;

        // The feed of the view on show (P5b part 6): this computer's, or the rig on screen's node's notes.
        _projection.Sync(_contexts.Active, _appState);

        _statusBar.Text(" ↑↓:scroll  PgUp/PgDn:page  Home/End:jump  C:clear  Q:quit");
        _statusBar.RightText(_appState.StatusMessage ?? "");
    }

    protected override void HandleTabInput(InputEvent evt)
    {
        if (!IsReady) return;

        switch (evt)
        {
            case InputEvent.Scroll(var delta, _, _, _):
                if (ScrollRows(delta > 0 ? WheelRows : -WheelRows))
                {
                    NeedsRedraw = true;
                }
                return;

            case InputEvent.KeyDown(var key, _):
                // The helper bool means "did I consume this" for the tab's own use; it must not
                // travel further -- see ITuiTab.HandleInput on why a tab cannot ask the app to exit.
                _ = HandleKey(key);
                break;
        }
    }

    private bool HandleKey(InputKey key)
    {
        var scroll = _projection.State.ListScroll;
        var page = System.Math.Max(1, scroll.VisibleAtoms - 1);
        var moved = key switch
        {
            InputKey.Up => ScrollRows(+1),
            InputKey.Down => ScrollRows(-1),
            InputKey.PageUp => ScrollRows(+page),
            InputKey.PageDown => ScrollRows(-page),
            InputKey.Home => ScrollRows(+int.MaxValue),
            InputKey.End => ScrollRows(-int.MaxValue),
            _ => false,
        };
        if (moved)
        {
            NeedsRedraw = true;
            return false;
        }

        // The same Clear the list's own button runs: this computer's notes on its own view, a rig's hidden here only.
        if (key == InputKey.C)
        {
            _projection.ClearShown();
            NeedsRedraw = true;
        }
        return false;
    }

    /// <summary>
    /// Scrolls the list by <paramref name="rows"/> (positive toward the newest), through the controller's own input so the
    /// clamp and the offset stay its. The event lands in the middle of the list's viewport, which is where the controller
    /// asks for it.
    /// </summary>
    private bool ScrollRows(int rows)
    {
        var scroll = _projection.State.ListScroll;
        var viewport = scroll.Viewport;
        var before = scroll.Offset;
        scroll.HandleInput(new InputEvent.Scroll(rows, viewport.X + viewport.Width / 2f, viewport.Y + viewport.Height / 2f));
        return scroll.Offset != before;
    }
}
