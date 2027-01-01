using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The processing app's guided screen as ONE layout tree: a top bar (the project and the image), the step bar left to right,
/// the selected step's panel at the left and the canvas. The canvas is a keyed fill the engine places; the viewer's own
/// renderer is embedded in it (<c>SetContentRegion</c>), so a master looks the same here as in the viewer.
/// </summary>
/// <remarks>
/// Nothing here is positioned by a sum of constants and nothing is measured by hand: the engine is told what each part is.
/// Colours are the theme's alone, so Night is judged by the palette. There is nothing in the top bar for a screen that does
/// not exist yet (Stack, Process, Workflow).
/// </remarks>
public sealed partial class WorkbenchScreen<TSurface> : CompositeWidget<TSurface>
{
    /// <summary>The key of the fill the viewer is embedded in.</summary>
    internal const string CanvasKey = "WorkbenchCanvas";

    /// <summary>The key of the fill under the frame group panel, which says where the engine placed the panel's slot.</summary>
    internal const string PanelKey = "WorkbenchPanel";

    // The keyed fill under the pixel strip, where the values under the pointer are.
    private const string PixelStripKey = "WorkbenchPixelStrip";

    private static float BaseFontSize => GuiTheme.Metrics.BaseFontSize;
    internal const float PanelWidth = 340f;
    private const float Gap = 8f;
    private const float TopBarHeight = 44f;

    /// <summary>What the bar says on Home, where no project names it: the app, as the mockup's Home bar does.</summary>
    internal const string HomeBarTitle = "Workbench";
    private const float JobLinesHeight = 150f;

    private readonly ImageRendererBase<TSurface> _viewer;
    private readonly IReadOnlyList<PixelWidgetBase<TSurface>> _children;
    private readonly ListScrollController _panelScroll = new();
    private readonly ListCursor _viewCursor = new();
    private readonly ListCursor _logLevelCursor = new();
    private readonly ListScrollController _jobScroll = new();
    private readonly DropdownMenuState<string> _imageMenu = new();

    /// <summary>The hit of the image choice's box; its menu hangs under where the frame arranged it.</summary>
    internal const string ImageChoiceHit = "Image:Choose";
    private int _jobLinesDrawn;
    private StepLogLevel _jobLevelDrawn;
    private int _jobScrollFrames;

    /// <param name="renderer">The surface the screen and the viewer draw on.</param>
    /// <param name="viewer">The viewer embedded in the canvas; it takes this widget's window context.</param>
    public WorkbenchScreen(Renderer<TSurface> renderer, ImageRendererBase<TSurface> viewer) : base(renderer)
    {
        _viewer = viewer;
        // The viewer was configured on its own (its face, its scale) before it was embedded, and embedding replaces its
        // context with this widget's: keep what it resolved.
        FontPath = viewer.FontPath;
        EmojiFontPath = viewer.EmojiFontPath;
        DpiScale = viewer.DpiScale;
        _children = [viewer];
        ShareUiContext(viewer);
    }

    /// <inheritdoc/>
    protected override IReadOnlyList<PixelWidgetBase<TSurface>> Children => _onPages ? [] : _children;

    // The pages of New project hold no viewer, so what it painted last is neither drawn nor hit nor listed while they are on show.
    private bool _onPages;

    /// <summary>The viewer is painted over the canvas this widget lays out, after this widget's own tree.</summary>
    protected override int ChildrenUnderOwn => 0;

    /// <summary>Where the canvas was placed by the last frame, in device pixels.</summary>
    public RectF32 CanvasRect { get; private set; }

    /// <summary>
    /// Every text the last frame drew shorter than it is: the whole text, what the painter's own fit shows of it in its arranged
    /// width, and where it was drawn: of a row at the edge of a scrolled list, the part the list shows, which is the part the pointer
    /// can reach. The capture tests ask that each of these carries its whole text on hover.
    /// </summary>
    internal ImmutableArray<(string Full, string Shown, RectF32 Bounds)> CutTexts()
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        CollectPaintedNodes(nodes);
        var ctx = MeasureContext();
        var cut = ImmutableArray.CreateBuilder<(string, string, RectF32)>();
        var lists = new Stack<(int Depth, RectF32 Shows)>();
        foreach (var node in nodes)
        {
            while (lists.TryPeek(out var ended) && ended.Depth >= node.Depth)
            {
                lists.Pop();
            }

            var drawn = new RectF32(node.Bounds.X, node.Bounds.Y, node.Bounds.Width, node.Bounds.Height);
            if (lists.TryPeek(out var list))
            {
                var (left, top) = (MathF.Max(drawn.X, list.Shows.X), MathF.Max(drawn.Y, list.Shows.Y));
                drawn = new RectF32(left, top, MathF.Min(drawn.X + drawn.Width, list.Shows.X + list.Shows.Width) - left,
                    MathF.Min(drawn.Y + drawn.Height, list.Shows.Y + list.Shows.Height) - top);
            }

            if (node.Node.Scroll is not null)
            {
                lists.Push((node.Depth, drawn));
            }

            if (node.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } && text.Value.Length > 0)
            {
                var shown = TextFit.ForWidth(Renderer, text.Value, ctx.FontPath, ctx.Fallback, text.FontSize * ctx.FontScale, node.Bounds.Width, text.Trim).Text;
                if (shown != text.Value)
                {
                    cut.Add((text.Value, shown, drawn));
                }
            }
        }

        return cut.ToImmutable();
    }

    /// <summary>
    /// Where each text leaf of the last frame puts its glyphs across: the shown text (after its trim) measured, placed in its slot by its
    /// alignment. A slot narrower than its glyphs overflows, so this, not the slot, says whether another node is drawn over the words.
    /// </summary>
    internal ImmutableArray<(string Text, RectF32 Glyphs)> TextGlyphExtents()
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        CollectPaintedNodes(nodes);
        var ctx = MeasureContext();
        var extents = ImmutableArray.CreateBuilder<(string, RectF32)>();
        foreach (var node in nodes)
        {
            if (node.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } && text.Value.Length > 0)
            {
                var shown = TextFit.ForWidth(Renderer, text.Value, ctx.FontPath, ctx.Fallback, text.FontSize * ctx.FontScale, node.Bounds.Width, text.Trim).Text;
                var width = Width(shown, ctx, text.FontSize);
                var x = text.HAlign switch
                {
                    TextAlign.Far => node.Bounds.X + node.Bounds.Width - width,
                    TextAlign.Center => node.Bounds.X + ((node.Bounds.Width - width) / 2f),
                    _ => node.Bounds.X,
                };
                extents.Add((text.Value, new RectF32(x, node.Bounds.Y, width, node.Bounds.Height)));
            }
        }

        return extents.ToImmutable();
    }

    /// <summary>Paints the screen and the viewer in its canvas.</summary>
    public void Render(WorkbenchState state, WorkbenchActions actions, ViewerState viewerState, IPreviewSource? source, float width, float height)
    {
        BeginFrame();
        _viewerState = viewerState;
        var palette = GuiTheme.Palette;
        FillRect(0, 0, width, height, palette.ContentBg);

        // A word wider than its flow is broken at the width the engine arranged the flow at (Flow): arranged once, and again in
        // the same frame only when a flow's width changed (the first frame, a resize, a new DPI), so a break is never a frame late.
        var bounds = new RectF32(0, 0, width, height);
        // Home (no project on show and none on its way open) and the pages of New project hold no canvas: the viewer is neither drawn nor hit.
        var onHome = actions.OnHome;
        var onPages = state.Stage != WorkbenchStage.Workbench || onHome;
        _onPages = onPages;
        _designWidth = Scale.ToDesignX(width);
        Layout.Node BuildScreen() => onHome ? BuildHome(state, actions) : onPages ? BuildNewProject(state, actions) : Build(state, actions);
        var arranged = ArrangeLayout(BuildScreen(), bounds);
        if (TookRooms(arranged))
        {
            arranged = ArrangeLayout(BuildScreen(), bounds);
        }

        // The second build's flows are never looked up (the next frame's build fills the map afresh), so say they are done with.
        _flows.Clear();
        PaintLayout(arranged, drawFill: onHome ? (fill, rect) => DrawHomeFill(fill, rect, actions) : onPages ? null : (fill, rect) =>
        {
            if (PaletteTiles.TryOfPicture(fill.Key, out var tile) && actions.PalettePictureOf(tile) is { } picture)
            {
                _viewer.DrawRaster(PaletteTiles.PictureKey(tile), picture, rect);
            }
        });

        // A move over the picture repaints the strip's numbers, and the viewer's info panel's where `I` opened it; nothing at all where no picture is on show.
        _viewer.HostReadout = onPages || !ShowsPixel(actions) ? default(RectF32) : ArrangedFills.RectOf(arranged, PixelStripKey);
        if (onPages)
        {
            // The pages of New project hold no canvas: the viewer is not drawn, and the only overlay is a file's kind menu.
            CanvasRect = default;
            PanelRect = default;
            if (!onHome)
            {
                RenderKindMenu(arranged, width, height);
            }

            return;
        }

        CanvasRect = ArrangedFills.RectOf(arranged, CanvasKey);
        PanelRect = ArrangedFills.RectOf(arranged, PanelKey);

        var drewPicture = false;
        var listView = false;
        if (CanvasRect.Width > 0f && CanvasRect.Height > 0f)
        {
            if (actions.Opening is { } opening)
            {
                // Never the no-project text while a project is on its way open: the canvas names it and says what is being done.
                RenderLayout(Layout.Builder.VStack(
                        Layout.Builder.Text(opening.Words, BaseFontSize, palette.DimText, TextAlign.Center, TextAlign.Center, trim: TextTrim.End)
                            .WStar().HStar().WithTooltip(opening.Words))
                    .Pad(Gap * 2).Bg(palette.ContentBg), CanvasRect);
            }
            else if (state.SelectedFrames is not null && state.PreviewFrame is null)
            {
                RenderCanvas(() => CanvasWords("Click a file in the list to see it here.").Bg(palette.ContentBg));
            }
            else if (actions.EffectiveView() is WorkbenchViewKind.Log)
            {
                // The list views carry their own header, so no caption or zoom tag is laid over them.
                var log = actions.Log();
                FollowLog(state, log);
                RenderCanvas(() => LogView(state, actions, log));
                listView = true;
            }
            else if (actions.EffectiveView() is WorkbenchViewKind.Files)
            {
                RenderCanvas(() => FilesView(actions));
                listView = true;
            }
            else if (state.SelectedFrames is null && state.OriginalNote is { } note && actions.EffectiveView() is WorkbenchViewKind.Original)
            {
                RenderCanvas(() => CanvasWords(note).Bg(palette.PanelBg));
            }
            else if (actions.Wanted() is { Input: null, File: null })
            {
                // Nothing to draw (a project that could not be read, an image with no steps and no file): the viewer still holds the last
                // picture it was given, which is another project's or another step's, so it is not drawn under this one's name.
                RenderCanvas(() => CanvasWords(NoPictureWords).Bg(palette.ContentBg));
            }
            else
            {
                _viewer.SetSurfaceSize((uint)Renderer.Width, (uint)Renderer.Height);
                _viewer.SetContentRegion(CanvasRect);
                // The texture upload a document swap asks for happens inside Render's PrepareFrame, before anything samples the
                // channel views.
                _viewer.Render(source, viewerState);
                drewPicture = true;
            }

            // The caption and the zoom over the canvas, drawn by the workbench after the viewer so each is said once.
            if (!listView)
            {
                RenderLayout(CanvasOverlay(actions, viewerState, drewPicture), CanvasRect);
            }
        }

        RenderMenu(_imageMenu, ImageChoiceHit, arranged, width, height);
        RenderMenu(_stretchMenu, StretchChoiceHit, arranged, width, height);
        RenderMenu(_workflowMenu, WorkflowChoiceHit, arranged, width, height);
        RenderMenu(_addMenu, AddStepHit, arranged, width, height);
        foreach (var (key, menu) in _settingMenus.ToList())
        {
            RenderMenu(menu, SettingHitPrefix + key, arranged, width, height);
        }

        RenderKindMenu(arranged, width, height);
    }

    // What stands on the canvas in place of a picture. The screen arranges the canvas, and what stands on it is a tree of its own, arranged after
    // it: the width the engine gives its flows is read back here as the screen's are (TookRooms), and it is built again in the same frame only
    // when that width changed. Until it was read, a long path in a line of the log was as wide as it liked and cut at the canvas's edge.
    private void RenderCanvas(Func<Layout.Node> build)
    {
        var arranged = ArrangeLayout(build(), CanvasRect);
        if (TookRooms(arranged))
        {
            arranged = ArrangeLayout(build(), CanvasRect);
        }

        _flows.Clear();
        PaintLayout(arranged);
    }

    // A sentence in the middle of the canvas in place of a picture, on as many lines as it needs. A note that names a file was one line, cut at the
    // canvas's edge with nothing to say the rest. The words hug their longest line, so a short sentence stands in the middle across as well, and
    // it is the row around them that has the width they may use.
    private Layout.Node CanvasWords(string text)
    {
        var row = Layout.Builder.HStack(Layout.Builder.Spacer().WStar(), Words(text, ReadableDim(GuiTheme.Palette), FlowRoom.Canvas).WAuto(), Layout.Builder.Spacer().WStar())
            .WStar();
        _flows[row] = FlowRoom.Canvas;
        return Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), row, Layout.Builder.Spacer().HStar()).Pad(Gap * 2).WStar().HStar();
    }

    /// <summary>What the canvas says where the project on show has no picture to draw.</summary>
    internal const string NoPictureWords = "There is no picture to show here.";

    // Top left what the canvas shows ("Output of Remove stars (stale)", "Light · 60 s · −5 °C · good"), top right the zoom ("Fit · 22 %"); on a
    // before/after split a tag at each side says which half is which. Each text sits on a small tag of its own, as the mockup's tags do, and
    // an empty text draws nothing: no band across the canvas, so the picture is never veiled.
    private Layout.Node CanvasOverlay(WorkbenchActions actions, ViewerState viewerState, bool drewPicture)
    {
        var caption = CanvasCaption(actions);
        var zoom = drewPicture ? ZoomWords(viewerState) : string.Empty;
        var rows = new List<Layout.Node>();
        if (caption.Length > 0 || zoom.Length > 0)
        {
            // Each tag hugs its text and ends in an ellipsis (whole text on hover) only when the row is short, so a long caption never
            // runs under the zoom tag; the engine measures the text, nothing here guesses a width.
            rows.Add(Layout.Builder.HStack(
                    caption.Length > 0 ? CanvasTag(caption) : Layout.Builder.Spacer().WAuto(),
                    Layout.Builder.Spacer().WStar(),
                    zoom.Length > 0 ? CanvasTag(zoom) : Layout.Builder.Spacer().WAuto())
                .WithGap(Gap).CrossCenter().Pad(Gap * 1.5f, Gap / 2).WStar());
        }

        // The free height goes above the split's tags, so they sit at the foot of the canvas as the mockup's do (bottom: 72px, which is
        // its 56px pixel strip plus a margin; the strip is below this canvas here). With no split it ends the column.
        rows.Add(Layout.Builder.Spacer().HStar());
        if (drewPicture && actions.SelectedStepCaption is { } step && actions.EffectiveView() is WorkbenchViewKind.Comparison)
        {
            var before = $"Input · {step.Input ?? "original"}";
            var after = $"Output · {step.Title}";
            // Two tags wider than the canvas share it, each ending in an ellipsis with its whole text on hover.
            rows.Add(Layout.Builder.HStack(CanvasTag(before), Layout.Builder.Spacer().WStar(), CanvasTag(after))
                .WithGap(Gap).Pad(Gap * 2f, Gap * 2f).WStar());
        }

        return Layout.Builder.VStack([.. rows]).WStar().HStar();
    }

    // A small translucent tag behind one text of the canvas; a long text ends in an ellipsis with the whole text on hover.
    private Layout.Node CanvasTag(string text)
    {
        var palette = GuiTheme.Palette;
        return Layout.Builder.HStack(Layout.Builder.Text(text, BaseFontSize * 0.9f, palette.BodyText, trim: TextTrim.End).WStarUpToContent())
            .CrossCenter().Pad(Gap, Gap / 2).Bg(palette.HeaderBg.WithAlpha(217)).Radius(4f)
            .WStarUpToContent().WithTooltip(text);
    }

    internal string CanvasCaption(WorkbenchActions actions)
    {
        if (actions.PreviewedFile is { } file)
        {
            // "Light · 60 s · −5 °C · maybe cloud": a field the file does not state is left out.
            var grade = file.Kind == FrameType.Light && file.Grade is { } graded ? GradeWords(graded) : null;
            return string.Join(" · ", new[]
            {
                file.Kind.ToString(),
                file.ExposureSeconds > 0 ? CaptureWords.Seconds(file.ExposureSeconds) : null,
                float.IsNaN(file.SensorTemperatureC) ? null : CaptureWords.Temperature(file.SensorTemperatureC),
                grade,
            }.Where(static part => !string.IsNullOrEmpty(part)));
        }

        if (actions.SelectedStepCaption is not { } step)
        {
            return string.Empty;
        }

        return actions.EffectiveView() is WorkbenchViewKind.Result
            ? $"Output of {step.Title}{(step.Stale ? " (stale)" : string.Empty)}"
            : actions.EffectiveView() is WorkbenchViewKind.Original
                ? step.Input is { } input ? $"Input of {step.Title}: {input}" : $"Input of {step.Title}"
                : $"{step.Title}: input and output";
    }

    // "Fit · 22 %" while the picture is fitted to the canvas, "100 %" once the person chose a zoom.
    internal static string ZoomWords(ViewerState viewerState)
    {
        var percent = $"{Math.Round(viewerState.Zoom * 100f, MidpointRounding.AwayFromZero):0} %";
        return viewerState.ZoomToFit ? $"Fit · {percent}" : percent;
    }

    private Layout.Node Build(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        // The canvas column: the viewer's region over the 44 px run bar (and the open log above it); the pixel strip runs under all three columns.
        var canvasColumn = Layout.Builder.VStack(
                Layout.Builder.Fill(key: CanvasKey).WStar().HStar(),
                RunBar(state, actions).WStar())
            .WStar().HStar();
        var panelWidth = actions.SelectedFrameGroup is { } shownGroup && ShowsInspect(shownGroup, actions) ? InspectPanelWidth : PanelWidth;
        var body = Layout.Builder.HStack(
                Tree(state, actions).WFixed(TreeWidth).HStar(),
                // The keyed fill under the panel is how PanelRect asks the engine where the slot went.
                Layout.Builder.Overlay(Layout.Builder.Fill(key: PanelKey).WStar().HStar(), Panel(state, actions).WStar().HStar()).WFixed(panelWidth).HStar(),
                canvasColumn)
            .WStar().HStar();
        var rows = new List<Layout.Node> { TopBar(state, actions).WStar().HFixed(TopBarHeight) };
        rows.Add(Toolbar(state, actions).WStar().HFixed(ToolbarHeight));
        rows.Add(body);
        rows.Add(Layout.Builder.Overlay(Layout.Builder.Fill(key: PixelStripKey).WStar().HStar(), PixelStrip(state, actions).WStar().HStar()).WStar().HFixed(PixelStripHeight));
        return Layout.Builder.VStack([.. rows]).Stretch().Bg(palette.ContentBg);
    }

    // The project, the image and Open project, on one row of one height and one middle.
    private Layout.Node TopBar(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var view = state.View;
        var parts = new List<Layout.Node>();
        var folder = view?.Folder ?? string.Empty;
        var waits = actions.ChoiceWaits;
        // The app's name is the window title's, so the bar starts with the target and the folder, dim: "10P/Tempel 2 · C:\temp\tempel\workdir".
        // A refused New project is said in words in this row, in the place of the folder, whole text on hover: no band of its own, so
        // nothing is reserved for it and nothing moves when it comes.
        if (state.NewProjectRefusal is { } refusal)
        {
            parts.Add(Layout.Builder.Text(refusal, BaseFontSize, palette.Error, trim: TextTrim.End).WStar().HStar().WithTooltip(refusal));
        }
        else if (actions.Opening is { } opening)
        {
            // The project is named from the moment it is chosen, with the folder it is read from.
            var where = $"{opening.Name} · {opening.Folder}";
            parts.Add(Layout.Builder.Text(where, BaseFontSize * 0.9f, palette.DimText, trim: TextTrim.Start)
                .WStar().HStar().WithTooltip(where));
        }
        else if (view is null)
        {
            // No project: the mockup's Home bar names the app, whole (never a label cut down to a letter); the filler keeps the buttons
            // at the right edge.
            parts.Add(Layout.Builder.Text(HomeBarTitle, BaseFontSize, palette.BodyText).WAuto());
            parts.Add(Layout.Builder.Fill().WStar().HStar());
        }
        else
        {
            var where = actions.Target is { Length: > 0 } target ? $"{target} · {folder}" : folder;
            parts.Add(Layout.Builder.Text(where, BaseFontSize * 0.9f, palette.DimText, trim: TextTrim.Start)
                .WStar().HStar().WithTooltip(where));
        }
        // While a project is being opened the images on hand are the old one's, and a choice of one would open that project again.
        if (actions.Opening is null && view is { ImageName: { } name } && view.ImageNames.Length > 1 && HasImagesOfTheirOwn(view))
        {
            parts.Add(ImageChoice(view, actions, waits));
        }
        else
        {
            _imageMenu.Close();
            // A single image has no choice to make and the mockup's bar names none: its name (a fixture's "m", a folder's) is never a
            // stray label beside the buttons; the canvas and the panel carry it.
        }

        // While a run goes it writes the store, and while a press of Process this master lays out its chain that press opens its
        // own result, so no other project or image is read: the controls stay where they are, dimmed, and say why on hover
        // (WorkbenchActions.ChoiceWaits; WorkbenchActions refuses them too).
        // Both are subtle, as the mockup draws them: the toolbar's Run is the one accent of the view.
        var kind = Layout.ButtonKind.Subtle;
        var open = Layout.Builder.Button("Open… ›", kind, actions.ChooseProject, GuiTheme.Theme,
            tooltip: "Open a workbench project folder");
        var fresh = Layout.Builder.Button("New project", kind, actions.NewProject, GuiTheme.Theme,
            tooltip: "Make a project from a folder of captured frames, with the steps of the workflow you choose");
        parts.Add(DimmedFor(waits, fresh));
        parts.Add(DimmedFor(waits, open));
        if (view is not null)
        {
            // Close project: back to Home with the project let go. Refused, with its reason on hover, while a run holds the project.
            var close = Layout.Builder.Button("Close project", kind, () => actions.CloseProject(), GuiTheme.Theme,
                tooltip: "Close this project and go back to Home; its results are kept");
            parts.Add(DimmedFor(waits, close));
        }
        return Layout.Builder.HStack([.. parts]).WithGap(Gap).CrossCenter().Pad(Gap, 0f).Bg(palette.HeaderBg);
    }

    // Whether the project holds more than one image that starts on its own (from frames or a file, not from another image's result): only
    // then is the image choice in the bar. Images that go on from one another are the one tree of steps the panel on the left draws, each
    // row opening its image, so a choice of them says the tree again (the mockup's bar has none); images that start apart (the red, green
    // and blue a combine takes) are told apart there by nothing else.
    internal static bool HasImagesOfTheirOwn(WorkbenchView view)
        => view.Project is { } project && project.Images.Count(static image => image.From is null && !image.Edits.IsEmpty) > 1;

    // Image names are the user's own and can be many and long, so the choice is the engine's dropdown: a box that shows the image on
    // show, ellipsised inside its share of the row with the whole name on hover, and a menu of every image to pick from directly.
    private Layout.Node ImageChoice(WorkbenchView view, WorkbenchActions actions, string? waits)
    {
        var names = view.ImageNames;
        var current = view.ImageName ?? string.Empty;
        var at = names.IndexOf(current);
        _imageMenu.Items = [.. names.Select(static name => DropdownItem.Text(name))];
        _imageMenu.OnSelect = item => actions.ChooseImage(item.Value);
        if (waits is not null)
        {
            _imageMenu.Close();
        }

        // A node's own hover text wins over its disabled reason, so while the choice waits the reason is the hover text, whole name first.
        var tooltip = waits is not null
            ? $"{current}. {waits}"
            : $"{current}: image {at + 1} of {names.Length}. Press to choose another";
        // The same box every other workbench menu draws (small chevron at the text's size), not the engine's filled-triangle caret.
        return MenuBox(current, GuiTheme.Palette.BodyText, _imageMenu, ImageChoiceHit, tooltip, waits);
    }

    // The selected step (#2553 section 3): its name with an on/off, what it does, its state in words with what fixes it, its settings as
    // controls, what it gives, what serves it, and the command line folded away.
    private Layout.Node Panel(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var rows = new List<Layout.Node>();
        if (actions.SelectedFrameGroup is { } frameGroup)
        {
            return FramesPanel(frameGroup, state, actions);
        }

        if (actions.Panel() is not { } panel)
        {
            // While a project is being opened neither the old one's refusal nor "select a step" is true of it.
            rows.Add(Words(actions.Opening is { } opening ? $"The steps of {opening.Name} can be set when the project is open."
                : state.View is { Refusal: { } refusal } ? refusal : "Select a step to see what it does.", ReadableDim(palette)));
            return Column(rows);
        }

        var step = panel.Step;
        // The title wraps in the room it has: a sentence is never cut mid-word. Beside it the step's switch.
        // The mockup's switch (DSN-1's on/off control); the slider with a numeric field still waits on DIR.Lib#330.
        var waits = actions.Jobs.IsRunning ? WorkbenchActions.StepsWaitForTheRun : null;
        var isOn = step.State is not StepState.Off;
        var on = Layout.Builder.Switch(isOn, actions.SetStepEnabled, GuiTheme.Theme, disabledReason: waits,
                tooltip: isOn ? "The step is on: switch it off and the steps after it take its input" : "The step is off: switch it on to run it",
                hit: new HitResult.ButtonHit(StepSwitchHit)).WAuto();
        // The title ends in an ellipsis (the whole title on hover) in the room the switch leaves it, so the switch is always whole beside it
        // and the panel's edge never cuts it (the mockup's place for it, owner's call 2026-11-28).
        rows.Add(Layout.Builder.HStack(
                Layout.Builder.Text(step.Title, BaseFontSize * 1.15f, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(step.Title),
                on)
            .WithGap(Gap).CrossCenter().WStar());
        if (panel.Summary.Length > 0)
        {
            rows.Add(Words(panel.Summary, palette.DimText));
        }

        // One mark set with the tree, and the state in the mockup's words with the runner's message folded in.
        var stateInk = step.Running ? palette.Accent : step.State is StepState.Refused or StepState.Blocked ? palette.Error : step.Changed ? palette.Warn : step.State is StepState.Kept or StepState.Ran ? palette.Success : palette.DimText;
        rows.Add(Layout.Builder.HStack(
                Layout.Builder.Text(step.Mark, BaseFontSize, stateInk).WAuto(),
                Words(step.StateLine, palette.BodyText).WStar())
            .WithGap(4f).WStar().WithTooltip(step.Hover));

        if (actions.ComparisonRefusal is { } noComparison)
        {
            // What the canvas cannot say: the comparison was asked for and cannot be shown.
            rows.Add(Words($"The result is shown alone. {noComparison}", palette.DimText));
        }

        if (panel.SettingsRefusal is { } settingsRefusal)
        {
            rows.Add(Words(settingsRefusal, palette.Error));
        }

        // The mockup's panel: the few settings a person changes are shown with the step, one row each with what it does on hover; the
        // rest of the engine's options are folded under More settings, so the panel reads as a step and not as a list of options.
        var controls = actions.SettingControls();
        var everyday = controls.Where(static control => control.Field.Everyday).ToImmutableArray();
        var more = controls.Where(static control => !control.Field.Everyday).ToImmutableArray();
        if (everyday.IsEmpty && panel.SettingsRefusal is null)
        {
            // The mockup's sentence for a step with nothing to set (sel.plain), dim, with no heading; one whose options are all folded
            // runs as it is.
            rows.Add(Words(more.IsEmpty ? "This step has no settings to change." : "It runs with the recommended settings.", palette.DimText));
        }

        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var control in everyday)
        {
            rows.Add(SettingControl(control, state, actions, waits, live));
        }

        if (!more.IsEmpty)
        {
            var moreOpen = state.MoreSettingsOpen;
            rows.Add(Layout.Builder.Button(moreOpen ? $"More settings ({more.Length}) ⌃" : $"More settings ({more.Length}) ⌄", Layout.ButtonKind.Subtle,
                actions.ToggleMoreSettings, GuiTheme.Theme, tooltip: "Every option of this step; hover one to see what it does").WAuto());
            if (moreOpen)
            {
                foreach (var control in more)
                {
                    rows.Add(SettingControl(control, state, actions, waits, live));
                }
            }
        }

        foreach (var stale in _settingMenus.Keys.Where(key => !live.Contains(key)).ToList())
        {
            _settingMenus.Remove(stale);
        }

        if (state.SettingRefusal is { } settingRefusal)
        {
            rows.Add(Words(settingRefusal, palette.Error));
        }

        rows.Add(Heading("Gives"));
        foreach (var (name, result) in actions.Gives())
        {
            rows.Add(Layout.Builder.HStack(
                    Layout.Builder.Text(name, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(name),
                    Layout.Builder.Text(result, BaseFontSize, palette.DimText, TextAlign.Far, trim: TextTrim.End).WAuto())
                .WithGap(Gap).CrossCenter().WStar());
        }

        if (panel.ServedBy.Length > 0)
        {
            rows.Add(Heading("Served by"));
            rows.Add(Words(panel.ServedBy, palette.BodyText));
        }

        // The command line is folded away: the line can be a path wide, and what a person came to do is in the settings.
        var open = state.CommandLineOpen;
        rows.Add(Layout.Builder.Button(open ? "Command line ⌃" : "Command line ⌄", Layout.ButtonKind.Subtle, actions.ToggleCommandLine, GuiTheme.Theme,
            tooltip: "The command that does this step from a terminal").WAuto());
        if (open)
        {
            if (panel.CommandLine.IsEmpty)
            {
                rows.Add(Words("There is no command line until the step can be planned.", palette.DimText));
            }
            else
            {
                rows.Add(CommandLineText(panel, palette.BodyText));
                rows.Add(Layout.Builder.HStack(
                        Layout.Builder.Button("Copy", Layout.ButtonKind.Standard, actions.CopyCommandLine, GuiTheme.Theme,
                            tooltip: "Put the command line on the clipboard").WAuto(),
                        Layout.Builder.Text(state.CommandCopied ? "Copied to the clipboard" : string.Empty, BaseFontSize * 0.85f, palette.DimText)
                            .WStar())
                    .WithGap(Gap).CrossCenter().WStar());
            }
        }

        // The extras after the mockup's sections: the stack's masters.
        AddMasters(rows, state, actions, panel);
        return Column(rows);
    }

    /// <summary>The hit of a setting's control is this followed by the setting's name (a dropdown's, by its key).</summary>
    internal const string SettingHitPrefix = "Setting:";

    /// <summary>The room for a palette's small picture here, in design units. The picture is fitted into it, so a tile is the same before its picture has been read.</summary>
    private const float PalettePictureHeight = 105f;
    private const int PaletteColumns = 2;

    /// <summary>The hit of the selected step's on/off (not a step row's hit, which begins with Step:).</summary>
    internal const string StepSwitchHit = "StepSwitch:On";

    private readonly Dictionary<string, DropdownMenuState<string>> _settingMenus = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextInputState> _settingInputs = new(StringComparer.Ordinal);

    // One setting as the control its kind asks for (OperationSettingsForm): a switch for on/off, a dropdown for one of a few, a field for a
    // number or text, and the value in words for a list or a record, which is edited in the project file. What it does stands under it.
    private Layout.Node SettingControl(WorkbenchSettingControl control, WorkbenchState state, WorkbenchActions actions, string? waits, HashSet<string> live)
    {
        var palette = GuiTheme.Palette;
        var field = control.Field;
        var name = field.Name;
        var key = $"{state.View?.ImageName}:{state.SelectedStep}:{name}";
        live.Add(key);
        // What a setting does is said on hover, never as a paragraph under each control: the panel stays a column of controls.
        var hover = control.Summary.Length > 0 ? $"{control.Label}: {control.Summary}" : control.Label;
        Layout.Node Said(Layout.Node edit) => edit.WithTooltip(hover);
        // The label and the control on one row, one height and one middle; the label ends in an ellipsis with the whole on hover.
        Layout.Node Labelled(Layout.Node edit)
            => Layout.Builder.HStack(
                    Layout.Builder.Text(control.Label, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(hover),
                    edit.WFixed(BaseFontSize * 9f))
                .WithGap(Gap).CrossCenter().WStar();

        switch (field.Kind)
        {
            case OperationSettingKind.Bool:
            {
                // The label on the left (its whole explanation on hover) and a switch on the right, as the mockup draws an on/off setting.
                var isOn = string.Equals(control.Value, "true", StringComparison.OrdinalIgnoreCase);
                var flip = Layout.Builder.Switch(isOn, flag => actions.SetSetting(name, flag ? "true" : "false"), GuiTheme.Theme,
                    disabledReason: waits, tooltip: hover, hit: new HitResult.ButtonHit(SettingHitPrefix + name)).WAuto();
                return Said(Layout.Builder.HStack(
                        Layout.Builder.Text(control.Label, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(hover),
                        flip)
                    .WithGap(Gap).CrossCenter().WStar());
            }

            case OperationSettingKind.Choice when PaletteTiles.AreOffered(field.Choices):
            {
                // What a palette is called does not say what it makes of a picture, so each is shown on the step's own input.
                var chosen = Enum.TryParse<LinePalette>(control.Value, out var on) ? on : null as LinePalette?;
                var tiles = PaletteTiles.Build([.. LinePalette.All], one => one == chosen, Choose, one => actions.HasPalettePictures ? actions.PalettePictureOf(one) is not null : null,
                    PalettePictureHeight, PaletteColumns, BaseFontSize, tile => DimmedFor(waits, tile));
                void Choose(LinePalette? one)
                {
                    if (one is { } other && other != chosen)
                    {
                        actions.SetSetting(name, other.ToString());
                    }
                }
                return Layout.Builder.VStack(
                        Layout.Builder.Text(control.Label, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(hover),
                        tiles)
                    .WithGap(Gap * 0.5f).WStar();
            }

            case OperationSettingKind.Choice:
            {
                if (!_settingMenus.TryGetValue(key, out var menu))
                {
                    menu = new DropdownMenuState<string>();
                    _settingMenus[key] = menu;
                }

                // A setting that can be left out offers that first, in words: its box was empty, and a value once chosen could not be given back.
                menu.Items = [.. field.Nullable ? [new DropdownItem<string>(field.Shown(string.Empty), string.Empty)] : ImmutableArray<DropdownItem<string>>.Empty,
                    .. field.Choices.Select(choice => new DropdownItem<string>(field.Shown(choice), choice))];
                menu.OnSelect = item => actions.SetSetting(name, item.Value);
                if (waits is not null)
                {
                    menu.Close();
                }

                var shown = field.Shown(control.Value);
                return Labelled(MenuBox(shown, palette.BodyText, menu, SettingHitPrefix + key,
                    $"{control.Label}: {shown}. {waits ?? "Press to choose another"}", waits));
            }

            case OperationSettingKind.Integer or OperationSettingKind.Number or OperationSettingKind.Text:
            {
                // A number is a field, saved with Enter, until DIR.Lib#330 (a slider with a numeric field) lands. A field that is not being
                // typed in follows the runner's answer, never what was typed and not saved.
                if (!_settingInputs.TryGetValue(key, out var input))
                {
                    input = new TextInputState { Placeholder = field.Default ?? "none" };
                    input.OnCommit = text =>
                    {
                        actions.SetSetting(name, text);
                        return System.Threading.Tasks.Task.CompletedTask;
                    };
                    _settingInputs[key] = input;
                }

                if (!input.IsActive && input.Text != control.Value)
                {
                    input.Text = control.Value;
                }

                return Labelled(DimmedFor(waits, Layout.Builder.TextInput(input, BaseFontSize).WStar().HFixed(GuiTheme.Metrics.ButtonHeight)
                    .WithTooltip($"{control.Label}: press Enter to save. Empty is {(field.Nullable ? "left out" : "not allowed")}")));
            }

            default:
            {
                // MISSING: a list or record setting has no control yet (a list of entries with add and remove); until one exists it is
                // said in words: how many entries it holds (the control's count, from the JSON node), never the JSON. It is edited in the
                // project file.
                var said = control.Entries switch { 0 => "none", 1 => "1 entry, in project.json", var n => $"{n} entries, in project.json" };
                var meaning = control.Entries == 0 ? said : $"{control.Label}: this panel cannot edit a list yet; it is set in the project's project.json.";
                return Said(Layout.Builder.HStack(
                        Layout.Builder.Text(control.Label, BaseFontSize, palette.DimText).WAuto(),
                        Layout.Builder.Text(said, BaseFontSize, palette.BodyText, TextAlign.Far, trim: TextTrim.End).WStar().WithTooltip(meaning))
                    .WithGap(Gap).CrossCenter().WStar());
            }
        }
    }

    // The stack step's masters, one row each as the runner answered them: the group's name (ellipsised inside its share of the row with
    // the whole name on hover) and Process this master, on one height and one middle. While a run goes, a read is in flight or a
    // press is still laying out its chain, every button is dimmed and says why on hover. A refusal of the last press is said beside.
    private void AddMasters(List<Layout.Node> rows, WorkbenchState state, WorkbenchActions actions, WorkbenchStepPanel panel)
    {
        if (!panel.ShowsMasters)
        {
            return;
        }

        var palette = GuiTheme.Palette;
        rows.Add(Heading("Masters"));
        if (panel.Masters.IsEmpty)
        {
            rows.Add(Words(panel.Step.State is StepState.Kept or StepState.Ran
                ? "The stack gave no masters."
                : "The masters come once the stack has run: one for each target and filter group.", palette.DimText));
        }

        var waits = actions.ProcessMasterWaits;
        foreach (var group in panel.Masters)
        {
            var name = group;
            var process = Layout.Builder.Button("Process this master", Layout.ButtonKind.Standard, () => actions.ProcessMaster(name), GuiTheme.Theme,
                tooltip: $"Add {name}'s enhance as its chain of single steps, then open the result");
            rows.Add(Layout.Builder.HStack(
                    Layout.Builder.Text(name, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(name),
                    DimmedFor(waits, process).WAuto())
                .WithGap(Gap).CrossCenter().WStar());
        }

        if (state.MasterRefusal is { } refusal)
        {
            rows.Add(Words(refusal, palette.Error));
        }
    }

    private Layout.Node Column(List<Layout.Node> rows)
        => Layout.Builder.VStack([.. rows]).Pad(Gap).WithGap(Gap).Bg(GuiTheme.Palette.PanelBg).WithScroll(GuiTheme.Themed(_panelScroll));

    /// <summary>
    /// The ink of text a person reads while working (the log, a file's kind and size): DimText is chrome nobody reads and in Night
    /// measures under the 4.5:1 body bar, so there it is BodyText (docs/plans/colour-theme.md).
    /// </summary>
    internal static RGBAColor32 ReadableDim(UiPalette palette)
        => GuiTheme.State == UiThemeState.Night ? palette.BodyText : palette.DimText;

    /// <summary>
    /// A control that cannot be used now: dimmed, and its hover text says why. The control as it is where <paramref name="why"/> is null.
    /// A node's own hover text stands before the reason it is disabled for, so a control that was only disabled still said what it would do
    /// and never why it does not.
    /// </summary>
    private static Layout.Node DimmedFor(string? why, Layout.Node control) => why is null ? control : control.WithTooltip(why).Disabled(why);

    private static Layout.Node Heading(string text)
        => Layout.Builder.Text(text.ToUpperInvariant(), BaseFontSize * 0.8f, GuiTheme.Palette.DimText).WStar();

    // A sentence that wraps rather than clips (the engine's flow of words, as the viewer's panels do).
    private Layout.Node Words(string text, RGBAColor32 color, FlowRoom where = FlowRoom.Panel, float size = 0f)
        => Flow(text.Split(' ', StringSplitOptions.RemoveEmptyEntries), color, tooltip: null, where, size);

    // The command as one flow of arguments, wrapped, never cut. An argument too long for the panel (a path) is broken into pieces
    // that each fit, so every character is on screen; Copy puts the unbroken line on the clipboard, and each piece's hover text
    // is its whole argument.
    private Layout.Node CommandLineText(WorkbenchStepPanel panel, RGBAColor32 color)
        => Flow([.. panel.CommandLine.Select(static raw => StepCommandLine.Display([raw]))], color, tooltip: static word => word, FlowRoom.Panel);

    // Where a flow of words stands: straight in the panel's column, on the canvas (the log, the files, a sentence in place of a picture), in a
    // list of a page. Each has one width the engine arranges, read back by TookRooms.
    private enum FlowRoom { Panel, Canvas, Groups, Cards, Preview, Tree, Footer, Home }

    // The width, in surface units, the last arrange gave each kind of flow; infinite until a frame has arranged one.
    private readonly float[] _rooms = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];

    // The flows this build made, by reference, so the arranged tree tells which node is which flow.
    private readonly Dictionary<Layout.Node, FlowRoom> _flows = new(ReferenceEqualityComparer.Instance);

    // Reads the width the engine arranged each kind of flow at. True when one differs from the width the build broke words
    // against, so the caller builds again with the arranged widths.
    private bool TookRooms(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        Span<float> seen = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
        foreach (var node in arranged)
        {
            if (_flows.TryGetValue(node.Node, out var where))
            {
                seen[(int)where] = MathF.Min(seen[(int)where], node.Bounds.Width);
            }
        }

        _flows.Clear();
        var changed = false;
        for (var i = 0; i < _rooms.Length; i++)
        {
            if (!float.IsPositiveInfinity(seen[i]) && MathF.Abs(seen[i] - _rooms[i]) > 0.5f)
            {
                _rooms[i] = seen[i];
                changed = true;
            }
        }

        return changed;
    }

    // Words in one wrapping flow with no gap of the engine's own between leaves: the space between two words is the trailing
    // space of the first, so the pieces of one broken word sit edge to edge and read as the word, never as a space inside a path.
    private Layout.Node Flow(IReadOnlyList<string> words, RGBAColor32 color, Func<string, string>? tooltip, FlowRoom where, float size = 0f)
    {
        var fontSize = size > 0f ? size : BaseFontSize;
        var ctx = MeasureContext();
        var room = _rooms[(int)where];
        var nodes = new List<Layout.Node>();
        for (var w = 0; w < words.Count; w++)
        {
            var word = words[w];
            var text = w < words.Count - 1 ? word + " " : word;
            foreach (var piece in Pieces(text, room, ctx, fontSize))
            {
                var leaf = Layout.Builder.Text(piece, fontSize, color);
                nodes.Add(tooltip is null ? leaf : leaf.WithTooltip(tooltip(word)));
            }
        }

        var flow = Layout.Builder.WrapH([.. nodes]).WithGap(0f).WStar();
        _flows[flow] = where;
        return flow;
    }

    // The text in the longest runs the engine measures as fitting the room, each ending after a path separator where one lies in
    // its second half, so a path breaks at a folder where it can. A text that fits is one run.
    private static List<string> Pieces(string text, float room, Layout.IMeasureContext<float> ctx, float fontSize)
    {
        var pieces = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            if (Width(text[start..], ctx, fontSize) <= room)
            {
                pieces.Add(text[start..]);
                break;
            }

            // The longest prefix that fits, found by halving: widths grow with every character added.
            var (fits, over) = (start + 1, text.Length);
            while (over - fits > 1)
            {
                var mid = (fits + over) / 2;
                if (Width(text[start..mid], ctx, fontSize) <= room)
                {
                    fits = mid;
                }
                else
                {
                    over = mid;
                }
            }

            var half = start + ((fits - start) / 2);
            var cut = text.LastIndexOfAny(['\\', '/', '-', '_', '.'], fits - 1, fits - start);
            var end = cut >= half ? cut + 1 : fits;
            pieces.Add(text[start..end]);
            start = end;
        }

        return pieces;
    }

    private static float Width(string text, Layout.IMeasureContext<float> ctx, float fontSize)
        => Layout.Engine.Measure(Layout.Builder.Text(text, fontSize), new Layout.Size<float>(float.PositiveInfinity, float.PositiveInfinity), ctx).Width;
}
