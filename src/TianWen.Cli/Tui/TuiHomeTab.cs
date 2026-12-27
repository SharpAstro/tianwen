using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;

namespace TianWen.Cli.Tui;

/// <summary>
/// The TUI home screen. Renders the <b>same</b> <see cref="HomeBoardLayout"/> tree the GPU tab does, with
/// the same <see cref="HomeBoardStyle.Default"/> palette and the same <see cref="HomeBoard.BuildCards"/>
/// data -- no per-surface copy of the card, its rows, or its colours.
/// <para>
/// <b>This is the first tree genuinely shared across surface kinds</b>, and it only works because a design
/// unit now resolves per axis (DIR.Lib 6.23) and the cell context is told which convention the tree was
/// authored in (<see cref="CellMeasureContext.PixelAuthored"/>, Console.Lib). Before that, sharing a tree
/// between a pixel surface and a terminal was type-correct and geometrically meaningless: the card's
/// 250-unit width would have become 250 COLUMNS instead of 31.
/// </para>
/// <para>
/// Cards are built here rather than read from <c>GuiAppState.HomeCards</c>: that snapshot is published by
/// the GUI's telemetry poll, which the TUI does not run. The builder is pure, so calling it per frame is
/// the same work the poll would have done.
/// </para>
/// </summary>
internal sealed class TuiHomeTab(
    GuiAppState appState,
    ViewContexts contexts,
    RemoteRigRegistry rigs,
    ITimeProvider timeProvider,
    SignalBus bus) : TuiTabBase
{
    /// <summary>
    /// The board's tree counts in pixel-ish design units because it is shared with the GPU surface, so the
    /// cell mapping has to say how big a cell is rather than assume one unit per cell.
    /// </summary>
    protected override CellMeasureContext MeasureContext => CellMeasureContext.PixelAuthored;

    protected override bool IsReady => true;

    protected override void CreateWidgets()
    {
        // Nothing hosted: the whole screen is layout nodes, so there is no raster sub-widget to place.
    }

    protected override void RenderContent()
    {
        // Pure projection over live state -- see the class remarks for why this is not read from appState.
        appState.HomeCards = Cards?.Invoke() ?? HomeBoard.BuildCards(contexts, rigs, appState, timeProvider.GetUtcNow());
    }

    /// <summary>The cards a test puts on the board, in place of the ones built from live state.</summary>
    internal Func<ImmutableArray<RigCard>>? Cards { get; init; }

    // The keyboard of the board's code fields (#2981), which a click on one takes, and a field that says so as it appears.
    private readonly TextInputFocus _fields = new TextInputFocus();
    private readonly BackgroundTaskTracker _tasks = new BackgroundTaskTracker();

    // The fields of the last frame that take the keyboard as they appear, so each takes it once.
    private ImmutableArray<TextInputState> _opened = [];

    // The keyboard's place in the board's view selector.
    private readonly ListCursor _viewCursor = new();

    protected override Layout.Node BuildLayout()
    {
        // Columns come from the width in DESIGN units, not cells, since that is what the shared builder
        // reasons in. One column is CellMeasureContext.PixelAuthored's 8 design units.
        // Cells to design units on each axis -- the terminal's 8x16 nominal cell, matching
        // CellMeasureContext.PixelAuthored. Both extents matter: the width picks the columns, and the height
        // is what Auto uses to swap the cards for the table when the window has been made too small for them.
        return HomeBoardLayout.Build(
            appState.HomeCards, HomeBoardStyle.Default,
            Content.Width * PixelAuthoredCellWidth, timeProvider.GetUtcNow(),
            DesignHeight.Of(MeasureContext, 1f / PixelAuthoredCellWidth, 1f / PixelAuthoredCellHeight),
            Content.Height * PixelAuthoredCellHeight,
            appState.HomeBoardView, SelectAction, SelectViewAction,
            GuiTheme.State, CycleThemeAction, bus: bus, viewCursor: _viewCursor);
    }

    /// <summary>Design units per character cell, matching <see cref="CellMeasureContext.PixelAuthored"/>'s 8x16.</summary>
    private const float PixelAuthoredCellWidth = 8f;

    /// <inheritdoc cref="PixelAuthoredCellWidth"/>
    private const float PixelAuthoredCellHeight = 16f;

    protected override void OnArranged()
    {
        ImmutableArray<TextInputState> opening =
        [
            .. Arranged
                .Select(static node => node.Node is Layout.Node.Leaf { Content: Layout.Content.TextInput { FocusOnOpen: true } field }
                    ? field.State
                    : null)
                .OfType<TextInputState>(),
        ];
        if (opening.FirstOrDefault(state => !_opened.Contains(state)) is { } appeared)
        {
            _fields.Focus(appeared);
        }
        _opened = opening;
    }

    protected override void PaintHost(string key, Rect<int> rect, bool geometryChanged)
    {
        // No Fill leaves in this tree.
    }

    /// <summary>The header's shape selector, posting the same signal the GUI board's does.</summary>
    private Action<InputModifier>? SelectViewAction(HomeBoardView view) => _ =>
    {
        bus.Post(new SetHomeBoardViewSignal(view));
        NeedsRedraw = true;
    };

    /// <summary>
    /// Advances the theme, posting the same signal the GUI board's control does. The TUI honours it because
    /// every colour it paints comes from the same palette, and Night is the state an observer at the mount
    /// wants whichever surface they happen to be sitting in front of.
    /// </summary>
    private void CycleThemeAction(InputModifier _)
    {
        bus.Post(new CycleUiThemeSignal());
        NeedsRedraw = true;
    }

    /// <summary>Looking at a rig, not driving it -- the same two signals the GUI board posts.</summary>
    private Action<InputModifier>? SelectAction(RigCard card) => _ =>
    {
        if (card.IsLocal)
        {
            bus.Post(new SelectLocalContextSignal());
        }
        else
        {
            bus.Post(new SelectRemoteRigSignal(card.BindingId));
        }
        NeedsRedraw = true;
    };

    // Every card is a Clickable node in the tree, which TuiTabBase dispatches before this, so what is left to wire is the
    // code fields: a click gives one the keyboard, and its keys go to it (a terminal's key brings its character).
    protected override void HandleTabInput(InputEvent evt)
    {
        switch (evt)
        {
            case InputEvent.MouseUp(var x, var y, MouseButton.Left) when TextInputAt(x, y) is { } clicked:
                _fields.Focus(clicked);
                NeedsRedraw = true;
                break;
            // Ctrl+C stays the app's quit, with a field holding the keyboard or not.
            case InputEvent.KeyDown(var key, var modifiers) when _fields.Current is { } field
                && !(key is InputKey.C && modifiers is InputModifier.Ctrl):
                // A field that is off the board by now holds no keyboard.
                if (!CellLayout.TextInputs(Arranged).Contains(field))
                {
                    _fields.Blur();
                    break;
                }
                if (key.ToTextInputKey(modifiers) is null && key.ToChar(modifiers) is { } ch)
                {
                    TextInputInteraction.HandleText(field, ch.ToString());
                }
                else
                {
                    TextInputInteraction.HandleKey(key, modifiers,
                        new TextInputInteraction.KeyContext(_tasks, _fields, () => NeedsRedraw = true));
                }
                NeedsRedraw = true;
                break;
        }
    }
}
