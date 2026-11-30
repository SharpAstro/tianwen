namespace TianWen.UI.Abstractions;

// These two keys are top-level types, not nested in SkyMapTab<TSurface>, and must stay so (#2598). A type nested in a
// generic class is itself generic over that class's parameters, so as nested types they were
// SkyMapTab<TSurface>.ObjectPanelKey, shared over every reference-type surface. On the web's Mono AOT build the panel's
// KeptLayout over that shared struct ran in the interpreter, which called the compiled Equals through a gsharedvt
// wrapper whose signature did not match it: the wasm trapped with "function signature mismatch" the first time an
// object's panel was drawn, and the runtime was dead from then on (the Sky Atlas stayed on "Loading star catalog...").
// Neither key uses TSurface, and as closed, non-generic structs the AOT compiler compiles the comparison directly.

/// <summary>
/// Everything the object panel is built from: what it shows of the object (<c>SkyMapTab.ShownOnPanel</c>), its options,
/// which buttons it offers and their states, whether a comet's sparkline takes room, the host (the sky or the orrery,
/// whose buttons act differently) and the display scale. The handlers in the kept trees act on the object they were
/// made for, which the key names.
/// </summary>
internal readonly record struct ObjectPanelKey(
    SkyMapInfoPanelData Shown, ObjectInfoPanel.PanelDisplayOptions Options, ObjectPanelShownActions Buttons,
    bool HasCurve, bool InOrrery, float DpiScale);

/// <summary>
/// The object panel's actions as what they show: whether each button is there and in what state. Their handlers are
/// made again every frame, so they are not compared; the kept tree's act on the same object.
/// </summary>
internal readonly record struct ObjectPanelShownActions(
    bool Close, bool Goto, bool GotoEnabled, Layout.BusyState? GotoState, string? GotoEstimate, bool ViewInPlanner,
    bool TogglePin, bool IsPinned, bool SolveSync, Layout.BusyState? SolveState, string? ArticleUrl, string? AtlasUrl,
    bool AtlasOpened, bool Orrery, bool Centre, bool GotoAsking)
{
    public ObjectPanelShownActions(in ObjectInfoPanel.PanelActions actions)
        : this(actions.Close is not null, actions.Goto is not null, actions.GotoEnabled, actions.GotoState, actions.GotoEstimate,
            actions.ViewInPlanner is not null, actions.TogglePin is not null, actions.IsPinned,
            actions.SolveSync is not null, actions.SolveState, actions.ArticleUrl, actions.AtlasUrl,
            actions.AtlasOpened is not null, actions.Orrery is not null, actions.Centre is not null,
            // Whether Goto is asking is what the kept tree draws (the question or the button), so it is in the key.
            actions.GotoAsk is { IsAsking: true })
    {
    }
}
