using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// The workbench screen's frame as docs/designs/workbench/Main.dc.html draws it (#2553 section 3): the toolbar, the project tree, the panel
// slot, the canvas and the status strip. Every mark and every word comes from the actions, which have them from the runner's answer.
public sealed partial class WorkbenchScreen<TSurface>
{
    private const float TreeWidth = 300f;
    private const float ToolbarHeight = 44f;
    private const float RunBarHeight = 44f;
    private const float PixelStripHeight = 24f;
    private const float ProgressWidth = 100f;
    private const float PlaySize = 22f;
    private const float MarkWidth = 16f;
    private const float KindColumnWidth = 72f;
    private const float GradeColumnWidth = 80f;

    /// <summary>The hit of the stretch choice's box.</summary>
    internal const string StretchChoiceHit = "Stretch:Choose";

    /// <summary>The hit of the workflow title's box.</summary>
    internal const string WorkflowChoiceHit = "Workflow:Switch";

    /// <summary>The hit of the + Step button.</summary>
    internal const string AddStepHit = "Tree:AddStep";

    /// <summary>The hit of a step row's ▶ is this followed by the image and the step's place in it.</summary>
    internal const string PlayHitPrefix = "Play:";

    private readonly DropdownMenuState<string> _stretchMenu = new();
    private readonly DropdownMenuState<string> _workflowMenu = new();
    private readonly DropdownMenuState<string> _addMenu = new();
    private readonly ListScrollController _treeScroll = new();
    private ViewerState? _viewerState;

    /// <summary>
    /// Where the panel slot was placed by the last frame, in device pixels: the engine's arrangement of the keyed fill under the panel
    /// (<see cref="PanelKey"/>), read as <see cref="CanvasRect"/> is. Its width (PanelWidth, or InspectPanelWidth while the Lights group shows
    /// Inspect) is stated once, in <c>Build</c>.
    /// </summary>
    internal RectF32 PanelRect { get; private set; }

    // The closed box of a menu: its label and the small chevron at the text's size on the control fill, one control tall. A press toggles
    // the menu, as the engine's own box does (whose caret is a filled triangle). A box that is dimmed (disabled) says why in its tooltip,
    // after the whole of its label, which the box itself may cut.
    private static Layout.Node MenuBox(string label, RGBAColor32 ink, DropdownMenuState<string> menu, string hit, string tooltip, string? disabled = null, RGBAColor32? border = null)
    {
        var palette = GuiTheme.Palette;
        var box = Layout.Builder.HStack(
                Layout.Builder.Text(label, BaseFontSize, ink, trim: TextTrim.End).WStar(),
                Layout.Builder.Text("⌄", BaseFontSize, palette.DimText, TextAlign.Center).WAuto())
            .WithGap(4f).CrossCenter().Pad(Gap, 0f).Bg(palette.ControlFill).BgHover(GuiTheme.Hover(palette.ControlFill))
            .Border(border ?? palette.Separator, 1f, 4f)
            .WStar().HFixed(GuiTheme.Metrics.ButtonHeight)
            .WithTooltip(tooltip)
            .Clickable(new HitResult.ButtonHit(hit), _ => menu.Popover.Toggle(), CursorKind.Pointer);
        return disabled is null ? box : box.Disabled(disabled);
    }

    // A menu's list over everything the frame painted, hung under the box whose hit this is, where this frame arranged it.
    private void RenderMenu(DropdownMenuState<string> menu, string hit, ImmutableArray<Layout.ArrangedNode<float>> arranged, float width, float height)
    {
        if (!menu.IsOpen)
        {
            return;
        }

        var box = arranged.FirstOrDefault(a => a.Node.Hit is HitResult.ButtonHit hitResult && hitResult.Action == hit);
        if (box.Node is null)
        {
            menu.Close();
            return;
        }

        var anchor = new RectF32(box.Bounds.X, box.Bounds.Y, Scale.ToDesignX(box.Bounds.Width), box.Bounds.Height);
        var below = Scale.ToDesignY(height - (box.Bounds.Y + box.Bounds.Height));
        RenderLayout(Layout.Builder.Dropdown(anchor, menu, GuiTheme.Theme, maxHeight: MathF.Max(BaseFontSize, below)),
            new RectF32(0, 0, width, height));
    }

    // ---- Toolbar ----

    // One accent Run to the selected step, Stop, the picture choice, Fit, 1:1 and the stretch: one height and one middle.
    private Layout.Node Toolbar(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var running = actions.Jobs.IsRunning;
        var title = actions.SelectedStepTitle;
        var runLabel = title is null ? "▶ Run" : $"▶ Run to “{ShortTitle(title)}”";
        var run = RunButton(actions, runLabel);
        var stop = Layout.Builder.Button("■ Stop", Layout.ButtonKind.Subtle, actions.CancelRun, GuiTheme.Theme,
            tooltip: "End the run; the steps then show what the runner says of them").WAuto();
        // The mockup's stretch button names what it chooses ("Stretch: Auto"); where the row has no room for the word (the five-way view
        // switch at 1280 wide, 1.5 dpi) it carries the mode alone, the tooltip naming it.
        Layout.Node Row(bool named) => Layout.Builder.HStack([.. Parts(named)]).WithGap(Gap).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg);
        List<Layout.Node> Parts(bool named) => new()
        {
            run,
            DimmedFor(running ? null : "No run is going", stop),
            // What a run to the selected step does is the Run button's tooltip: a sentence beside the button said the button again.
            Layout.Builder.Fill().WStar().HStar(),
            ViewChoice(actions),
            Layout.Builder.Fill().WFixed(1f).HFixed(BaseFontSize * 1.4f).Bg(palette.Separator),
            Layout.Builder.Button("Fit", Layout.ButtonKind.Subtle, () => { if (_viewerState is { } v) { ViewerActions.ZoomToFit(v); } }, GuiTheme.Theme,
                tooltip: "Fit the picture to the canvas").WAuto(),
            Layout.Builder.Button("1:1", Layout.ButtonKind.Subtle, () => { if (_viewerState is { } v) { ViewerActions.ZoomToActual(v); } }, GuiTheme.Theme,
                tooltip: "Show one picture pixel for each screen pixel").WAuto(),
            StretchChoice(named),
        };
        return Row(named: true).OrWhenNarrow(Row(named: false));
    }

    // The one Run button (toolbar and empty-canvas card): accent while it can go, a plain disabled button while not. What it says on hover is
    // the offer's one sentence either way: what the run makes and what is kept, or why none can start.
    private static Layout.Node RunButton(WorkbenchActions actions, string label)
    {
        var offer = actions.RunToHereOffer();
        var run = Layout.Builder.Button(label, offer.CanRun ? Layout.ButtonKind.Accent : Layout.ButtonKind.Standard, actions.RunToHere, GuiTheme.Theme, tooltip: offer.Label).WAuto();
        return DimmedFor(offer.CanRun ? null : offer.Label, run);
    }

    // Output, Input, Before and after, Log and Files as one choice. A segment with nothing to show is dimmed and says why on hover, never
    // hidden, so the switch never moves: Output and Before and after wait for the step's image, Files needs a step.
    private Layout.Node ViewChoice(WorkbenchActions actions)
    {
        var offer = actions.ViewOffer();
        var noOutput = offer.ResultNote ?? "This step has no output yet";
        var hasStep = actions.SelectedStepTitle is not null;
        var noStep = "Select a step to see its files";
        var kinds = new List<Layout.ButtonGroupOption<WorkbenchViewKind>>
        {
            new(WorkbenchViewKind.Result, "Output") { Hit = new HitResult.ButtonHit("View:Result"), DisabledReason = offer.ResultOffered ? null : noOutput },
            new(WorkbenchViewKind.Original, "Input") { Hit = new HitResult.ButtonHit("View:Original") },
            new(WorkbenchViewKind.Comparison, "Before / after") { Hit = new HitResult.ButtonHit("View:Comparison"),
                DisabledReason = offer.ComparisonOffered ? null : offer.ComparisonNote ?? (offer.ResultOffered ? "This step has no input picture to set against its output" : noOutput) },
            new(WorkbenchViewKind.Log, "Log") { Hit = new HitResult.ButtonHit("View:Log") },
            new(WorkbenchViewKind.Files, "Files") { Hit = new HitResult.ButtonHit("View:Files"), DisabledReason = hasStep ? null : noStep },
        };

        return Layout.Builder.Segmented<WorkbenchViewKind>([.. kinds], actions.EffectiveView(), actions.ChooseView, GuiTheme.Theme,
            _viewCursor, "WorkbenchViews", BaseFontSize).WAuto();
    }

    // A hover text only where there is text: an empty one would still be drawn, as an empty bubble.
    private static Layout.Node Hover(Layout.Node node, string text) => text.Length == 0 ? node : node.WithTooltip(text);

    // A step's title can be a sentence: the buttons carry the start of it (short enough that the toolbar, with its five-way view switch, fits a 1280 window), the tooltip and the panel the whole.
    private static string ShortTitle(string title) => title.Length > 18 ? title[..17] + "…" : title;

    private static string StretchLabel(StretchMode mode) => mode switch
    {
        StretchMode.Auto => "Auto",
        StretchMode.Linked => "Linked",
        StretchMode.Unlinked => "Unlinked",
        StretchMode.Luma => "Luma",
        StretchMode.Planetary => "Planetary",
        _ => "Linear",
    };

    /// <summary>The word the stretch button names its choice with, where the toolbar has room for it.</summary>
    internal const string StretchWord = "Stretch";

    private Layout.Node StretchChoice(bool named)
    {
        var viewerState = _viewerState;
        _stretchMenu.Items = [.. ViewerActions.StretchLinkModes.Select(static mode => DropdownItem.Text(StretchLabel(mode)))];
        _stretchMenu.OnSelect = item =>
        {
            var chosen = ViewerActions.StretchLinkModes.FirstOrDefault(mode => StretchLabel(mode) == item.Value);
            if (viewerState is not null)
            {
                ViewerActions.ChooseStretchLink(viewerState, chosen);
            }
        };
        var current = StretchLabel(viewerState?.StretchModeOn ?? ViewerActions.DefaultStretchMode);
        return Layout.Builder.Button(named ? $"{StretchWord}: {current} ⌄" : $"{current} ⌄", Layout.ButtonKind.Subtle, () => _stretchMenu.Popover.Toggle(), GuiTheme.Theme,
            tooltip: $"Stretch: how the picture is stretched for the screen (now {current})", hit: new HitResult.ButtonHit(StretchChoiceHit)).WAuto();
    }

    // ---- Tree ----

    private Layout.Node Tree(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var rows = new List<Layout.Node>();
        var items = actions.Tree();
        var frames = state.Frames;

        // The Frames section: each group selectable, with its count. Reading says so until the capture folder has answered.
        rows.Add(SectionLabel("FRAMES"));
        if (frames is null)
        {
            rows.Add(Words(actions.Opening is { } opening ? $"The frames of {opening.Name} are listed when the project is open." : actions.HasCaptureFolder ? "Reading the capture folder." : "This project has no capture folder, so there are no frames to list.", palette.DimText, FlowRoom.Tree).Pad(Gap, 0f));
        }
        else if (frames.Groups.IsEmpty)
        {
            rows.Add(Words("The capture folder could not be read.", palette.DimText, FlowRoom.Tree).Pad(Gap, 0f));
        }

        foreach (var group in frames?.Groups ?? [])
        {
            var selected = state.SelectedFrames == group.Name;
            var ink = group.Count > 0 ? palette.BodyText : palette.DimText;
            var name = group.Name;
            // A coloured mark beside the name and the count, as the mockup draws it: a tick for a group with files, a warning for
            // the files that need a look, a dash for those left out; colour never carries it alone.
            var (mark, markInk) = group.Name switch
            {
                "Needs a look" => ("⚠", palette.Warn),
                "Not stacked" => ("–", palette.DimText),
                _ when group.Count > 0 => ("✓", palette.Success),
                _ => ("○", palette.DimText),
            };
            if (selected)
            {
                markInk = GuiTheme.Mix(markInk, palette.BodyText, 0.35f);
            }

            rows.Add(SelectableRow(Layout.Builder.HStack(
                        Layout.Builder.Text(mark, BaseFontSize, markInk, TextAlign.Center).WFixed(MarkWidth),
                        Layout.Builder.Text(group.Name, BaseFontSize, ink, trim: TextTrim.End).WStar(),
                        Layout.Builder.Text(group.Count.ToString(CultureInfo.InvariantCulture), BaseFontSize * 0.9f, palette.DimText, TextAlign.Far).WAuto())
                    .WithGap(4f).CrossCenter().Pad(Gap / 2, 0f), selected, palette.PanelBg)
                .HFixed(TreeRowHeight)
                .WithTooltip($"{group.Name}: {group.Count} {(group.Count == 1 ? "file" : "files")}")
                .Clickable(new HitResult.ButtonHit($"Frames:{name}"), _ => actions.SelectFrames(name), CursorKind.Pointer));
        }

        rows.Add(SectionLabel("WORKFLOW").Pad(0f, Gap));
        if (actions.Opening is { } opening2)
        {
            // In the place the tree will be: what is being done and how far, then the steps the project file holds, none marked up to date or not run yet.
            rows.Add(OpeningProgress(opening2));
        }

        if (items.IsEmpty && actions.Opening is null)
        {
            rows.Add(Words(state.View is { Refusal: { } refusal } ? refusal : "This project has no steps yet.",
                ReadableDim(palette), FlowRoom.Tree).Pad(Gap, 0f));
        }

        foreach (var item in items)
        {
            rows.Add(TreeRow(item, state, actions));
        }

        return Layout.Builder.VStack(
                TreeHeader(state, actions).WStar(),
                Layout.Builder.VStack([.. rows]).WithGap(1f).Pad(Gap / 2, Gap / 2).WithScroll(Themed(_treeScroll)).WStar().HStar(),
                Legend(items))
            .Bg(palette.PanelBg);
    }

    // The key to the tree's marks on one line under it, cut with an ellipsis where the panel is narrow and whole on hover: wrapped, it took
    // three lines of the tree's room at every width for something read once.
    private static Layout.Node Legend(ImmutableArray<WorkbenchTreeRow> items)
    {
        var legend = string.Concat(StepWording.LegendFor(items.Select(static item => item.Mark))).TrimEnd(' ', '·');
        // The text is held in a row so the padding is the row's: a leaf's own padding left it at the window's edge.
        return Layout.Builder.HStack(Layout.Builder.Text(legend, BaseFontSize * 0.85f, ReadableDim(GuiTheme.Palette), trim: TextTrim.End)
                .WStar().WithTooltip(legend))
            .Pad(Gap, Gap / 2).WStar();
    }

    // "Opening 10p_tempel: reading the frames' fingerprints, 212 of 540" over a bar that fills with it. Nothing is a guess: the words and the
    // fraction are the runner's count (FrameDigestProgress), and with no count yet the bar is empty and the words say what is being read.
    private Layout.Node OpeningProgress(WorkbenchOpening opening)
    {
        var palette = GuiTheme.Palette;
        var shown = Math.Clamp(opening.Fraction ?? 0f, 0f, 1f);
        var bar = Layout.Builder.HStack(
                Layout.Builder.Fill().WStar(Math.Max(shown, 0.001f)).HStar().Bg(palette.Success),
                Layout.Builder.Fill().WStar(Math.Max(1f - shown, 0.001f)).HStar().Bg(palette.RaisedBg))
            .WStar().HFixed(BaseFontSize * 0.5f).Radius(3f);
        return Layout.Builder.VStack(Words(opening.Words, palette.BodyText, FlowRoom.Tree), bar)
            .WithGap(Gap / 2).Pad(Gap, Gap / 2).WStar().WithTooltip(opening.Words);
    }

    private static Layout.Node SectionLabel(string text)
        => Layout.Builder.Text(text, BaseFontSize * 0.8f, ReadableDim(GuiTheme.Palette)).WStar().Pad(Gap, 0f);

    // The workflow's name with the dropdown that switches it, then + Step and Remove; the question a switch asks before it replaces the
    // person's changes, and why the last change was refused, when there is one.
    private Layout.Node TreeHeader(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        // One reason for + Step, Remove and the workflow (WorkbenchActions.StepsWait): a run, an opening, or an earlier change on its way.
        var waits = actions.StepsWait;
        if (waits is not null)
        {
            // A menu left open would take a choice that is then refused.
            _workflowMenu.Close();
            _addMenu.Close();
        }

        _workflowMenu.Items = [.. BuiltInWorkflows.All.Select(static t => DropdownItem.Text(t.Title))];
        _workflowMenu.OnSelect = item =>
        {
            if (BuiltInWorkflows.All.FirstOrDefault(t => t.Title == item.Value) is { } template)
            {
                actions.SwitchWorkflow(template.Id);
            }
        };
        _addMenu.Items = [.. actions.AddableSteps().Select(static t => DropdownItem.Text(t.Title))];
        _addMenu.OnSelect = item =>
        {
            if (actions.AddableSteps().FirstOrDefault(t => t.Title == item.Value) is { Id: { } id })
            {
                actions.AddStepAfterSelected(id);
            }
        };
        var hasProject = state.View?.Project is not null;
        var canRemove = state.SelectedFrames is null && state.SelectedStep >= 0;
        // One row as the mockup draws it: the workflow's name (it opens the menu that switches workflow), then + Step and Remove, all subtle.
        var add = Layout.Builder.Button("+ Step ›", Layout.ButtonKind.Subtle, () => _addMenu.Popover.Toggle(), GuiTheme.Theme,
            tooltip: "Add a step after the selected one, from the operations there are", hit: new HitResult.ButtonHit(AddStepHit)).WAuto();
        var remove = Layout.Builder.Button("Remove", Layout.ButtonKind.Subtle, actions.RemoveSelected, GuiTheme.Theme,
            tooltip: "Remove the selected step").WAuto();
        // The name is whole beside + Step and Remove where the tree has the room; where it has not, the buttons go to a row of their own
        // under it and the name takes the whole row ("Custom wor…" was the workflow's name at every width). Narrower still, it ends in an
        // ellipsis with the whole name on hover, so Remove is never cut. The chevron is a node of its own, so an ellipsised name never loses
        // the only mark that says the name opens a menu.
        // An earlier change is read back in a moment: the name keeps its ink through it, or it would blink at every press.
        var held = !hasProject || actions.Opening is not null || actions.Jobs.IsRunning;
        var titleInk = held ? palette.DimText : palette.BodyText;
        Layout.Node Title(bool whole)
        {
            var name = Layout.Builder.Text(actions.WorkflowTitle, BaseFontSize, titleInk, trim: TextTrim.End);
            var titleText = Layout.Builder.HStack(
                    whole ? name.WAuto() : name.WStar(),
                    Layout.Builder.Text("⌄", BaseFontSize, palette.DimText, TextAlign.Center).WFixed(BaseFontSize * 1.2f))
                .WithGap(2f).CrossCenter().Pad(Gap / 2, 0f);
            titleText = whole ? titleText.WAuto() : titleText.WStar();
            return hasProject && waits is null
                ? titleText.BgHover(GuiTheme.Hover(palette.PanelBg)).Radius(4f)
                    .WithTooltip($"{actions.WorkflowTitle} ⌄ (the workflow this project's steps came from; choose another to switch to it)")
                    .Clickable(new HitResult.ButtonHit(WorkflowChoiceHit), _ => _workflowMenu.Popover.Toggle(), CursorKind.Pointer)
                : titleText.WithTooltip($"{actions.WorkflowTitle} ⌄ ({waits ?? "the project is being opened or could not be read"})");
        }

        var addShown = DimmedFor(waits ?? (hasProject ? null : "The project could not be read: steps cannot be added"), add);
        var removeShown = DimmedFor(waits ?? (canRemove ? null : "Select a step to remove it"), remove);
        var oneRow = Layout.Builder.HStack(Title(whole: true), Layout.Builder.Fill().WStar(), addShown, removeShown)
            .WithGap(Gap / 2).CrossCenter().Pad(Gap, 0f).WStar();
        var twoRows = Layout.Builder.VStack(
                // The chevron stays beside a name that fits the row; only a name wider than the tree is cut, the chevron at the row's end.
                Layout.Builder.HStack(Title(whole: true), Layout.Builder.Fill().WStar()).CrossCenter().WStar()
                    .OrWhenNarrow(Layout.Builder.HStack(Title(whole: false)).CrossCenter().WStar()),
                Layout.Builder.HStack(Layout.Builder.Fill().WStar(), addShown, removeShown).WithGap(Gap / 2).CrossCenter().WStar())
            .WithGap(Gap / 4).Pad(Gap, 0f).WStar();
        var rows = new List<Layout.Node> { oneRow.OrWhenNarrow(twoRows) };
        if (state.PendingSwitch is { } pending)
        {
            var confirm = Layout.Builder.Button("Switch workflow", Layout.ButtonKind.Accent, actions.ConfirmSwitch, GuiTheme.Theme).WAuto();
            rows.Add(Layout.Builder.VStack(
                    Words(WorkbenchActions.SwitchWords(pending.Changes), palette.BodyText, FlowRoom.Tree),
                    Layout.Builder.HStack(
                            DimmedFor(waits, confirm),
                            Layout.Builder.Button("Keep my steps", Layout.ButtonKind.Standard, actions.CancelSwitch, GuiTheme.Theme).WAuto())
                        .WithGap(Gap).WStar())
                .WithGap(Gap / 2).Pad(Gap).Bg(palette.RaisedBg).Radius(6f).WStar());
        }

        if (state.TreeRefusal is { } refusal)
        {
            rows.Add(Words(refusal, palette.Error, FlowRoom.Tree).Pad(Gap, 0f));
        }

        if (state.TreeNote is { } note)
        {
            rows.Add(Words(note, ReadableDim(palette), FlowRoom.Tree).Pad(Gap, 0f));
        }

        if (actions.MissingTrack is { } missing)
        {
            // The one refusal of a workflow the person can lift with a press, so the press stands with the words, on every open.
            var words = new List<Layout.Node>
            {
                Words(state.FetchingTrack is { } doing ? doing + "…"
                    : actions.CanFetchTrack ? "The comet stack waits for the comet's track."
                    : $"The comet stack waits for the comet's track: {missing} is not there.", palette.BodyText, FlowRoom.Tree),
            };
            if (actions.CanFetchTrack)
            {
                words.Add(Layout.Builder.HStack(DimmedFor(waits, Layout.Builder.Button("Fetch the track", Layout.ButtonKind.Standard, actions.FetchMissingTrack, GuiTheme.Theme,
                    tooltip: "Ask JPL Horizons where the comet stood through the night, and keep the answer in the project").WAuto())).WStar());
            }

            rows.Add(Layout.Builder.VStack([.. words]).WithGap(Gap / 2).Pad(Gap).Bg(palette.RaisedBg).Radius(6f).WStar());
        }

        return Layout.Builder.VStack([.. rows]).WithGap(Gap).Pad(0f, Gap);
    }

    // A step: its number, its mark from the runner's answer, its title, and a ▶ that runs every step up to it. The ▶'s room is always
    // there, so nothing moves when the pointer comes. A split and a join say so; a branch is drawn one level in.
    private Layout.Node TreeRow(WorkbenchTreeRow item, WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var row = item.Row;
        var indent = Layout.Builder.Spacer().WFixed(row.Depth * TreeIndent).HStar();
        if (row.EditIndex < 0)
        {
            return Layout.Builder.HStack(indent,
                    Layout.Builder.Text(row.Label, BaseFontSize, palette.DimText, trim: TextTrim.End).WStar())
                .CrossCenter().Pad(Gap, 0f).WStar().HFixed(TreeRowHeight).WithTooltip(row.Label);
        }

        var selected = item.Selected;
        var fill = selected ? SelectedRowFill(palette.PanelBg) : palette.PanelBg;
        var ink = item.State is StepState.Off ? palette.DimText : palette.BodyText;
        var markInk = item.Running ? palette.Accent : item.State switch
        {
            StepState.Kept or StepState.Ran => palette.Success,
            StepState.Refused or StepState.Blocked => palette.Error,
            StepState.WillRun when item.Mark == "↻" => palette.Warn,
            _ => palette.DimText,
        };
        // A coloured mark on the accent tint of the selected row is pulled toward the body ink so it keeps its 4.5:1 there.
        if (selected)
        {
            markInk = GuiTheme.Mix(markInk, palette.BodyText, 0.35f);
        }

        var note = row.Kind switch
        {
            WorkflowRowKind.Split => "splits",
            WorkflowRowKind.Join => "joins",
            _ => string.Empty,
        };
        var (image, index) = (row.Image, row.EditIndex);
        var current = string.Equals(image, state.View?.ImageName, StringComparison.Ordinal);
        var hit = current ? $"Step:{index}" : $"TreeStep:{image}:{index}";
        var hover = $"{row.Label}: {item.Words}{(note.Length > 0 ? $" ({note})" : string.Empty)}"
            + (row.Detail.Length > 0 ? $". {row.Detail}" : string.Empty);
        // The mark is drawn on the selected row and, by DrawHoveredPlayMarks, on the row under the pointer: every row showing one was noise.
        // The slot itself is always there and always lights, so nothing moves when the pointer comes. While no run can start the selected row's
        // mark is dimmed on the row's own fill and the slot says why (RunWaits): a ▶ that did nothing said nothing either.
        var playHit = new HitResult.ButtonHit(PlayHitPrefix + $"{image}:{index}");
        Layout.Node play = !item.Runs ? Layout.Builder.Spacer().WFixed(PlaySize).HStar()
            : actions.RunWaits is { } runWaits
                ? Layout.Builder.Text(selected ? "▶" : string.Empty, BaseFontSize * 0.75f, palette.BodyText, TextAlign.Center, TextAlign.Center)
                    .WFixed(PlaySize).HFixed(PlaySize).Bg(fill).Radius(4f)
                    .Clickable(playHit, null).Disabled(runWaits)
                : Layout.Builder.Text(selected ? "▶" : string.Empty, BaseFontSize * 0.75f, GuiTheme.GoButtonInk, TextAlign.Center, TextAlign.Center)
                    .WFixed(PlaySize).HFixed(PlaySize).Bg(selected ? GuiTheme.GoButtonBg : fill).BgHover(GuiTheme.GoButtonBg).Radius(4f)
                    .WithTooltip($"Run every step up to {row.Label}; steps already up to date are kept")
                    .Clickable(playHit, _ => actions.RunToRow(image, index), CursorKind.Pointer);
        var rowWaits = actions.RowWaits(image);
        // Mark, title, note and the ▶ slot, as the mockup draws a step: no number. The selected row takes the list's shared selected look.
        return SelectableRow(Layout.Builder.HStack(
                    indent,
                    Layout.Builder.Text(item.Mark, BaseFontSize, markInk, TextAlign.Center).WFixed(MarkWidth),
                    Layout.Builder.Text(row.Label, BaseFontSize, ink, trim: TextTrim.End).WStar(),
                    Layout.Builder.Text(note, BaseFontSize * 0.85f, palette.DimText, TextAlign.Far).WAuto(),
                    play)
                .WithGap(4f).CrossCenter().Pad(Gap / 2, 0f), selected, palette.PanelBg)
            .HFixed(TreeRowHeight + 2f)
            .WithTooltip(rowWaits is null ? hover : $"{hover}. {rowWaits}")
            .Clickable(new HitResult.ButtonHit(hit), _ => actions.SelectTreeRow(image, index), rowWaits is null ? CursorKind.Pointer : CursorKind.NotAllowed);
    }

    // The ▶ of the row under the pointer, drawn over its slot (a layout node has no ink of its own for hover). The row is the slot's height
    // and the tree's width, so the pointer anywhere on the row shows it.
    private void DrawHoveredPlayMarks(ImmutableArray<Layout.ArrangedNode<float>> arranged)
    {
        foreach (var node in arranged)
        {
            if (node.Node.IsDisabled || node.Node.Hit is not HitResult.ButtonHit { Action: { } action } || !action.StartsWith(PlayHitPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var b = node.Bounds;
            if (b.Width <= 0f || !PointerHovers(new RectF32(0f, b.Y - 1f, TreeWidth * DpiScale, b.Height + 2f)))
            {
                continue;
            }

            DrawText("▶", FontPath, b.X, b.Y, b.Width, b.Height, BaseFontSize * 0.75f * DpiScale, GuiTheme.GoButtonInk, TextAlign.Center, TextAlign.Center);
        }
    }

    // ---- Panel slot: a frame group's files (the selected step's panel is Panel) ----

    // The group's files, one row each: its name (a click shows it on the canvas), what it is taken for (the dropdown of the Import page, saved
    // through the same Lib routine) and its grade where the lights were graded. The selected file's row is marked.
    private Layout.Node FramesPanel(WorkbenchFrameGroup group, WorkbenchState state, WorkbenchActions actions)
    {
        if (ShowsInspect(group, actions))
        {
            return InspectPanel(group, state, actions);
        }

        var palette = GuiTheme.Palette;
        var rows = new List<Layout.Node>
        {
            Words(group.Name, palette.BodyText, FlowRoom.Panel, BaseFontSize * 1.15f),
        };
        // The group's detail line (the Import page's, with the temperature), dim under the name.
        if (group.Detail.Length > 0)
        {
            rows.Add(Words(group.Detail, palette.DimText));
        }

        // The grade is the Grade step's (#2649): while it runs, the line says how far it is.
        if (group.Name == "Lights" && state.Grading is { Total: > 0 } grading && grading.Done < grading.Total)
        {
            rows.Add(Words(WorkbenchInspectTable.GradingProgress(grading), palette.DimText, FlowRoom.Panel, BaseFontSize * 0.85f));
        }

        // Which lights groups take these calibration frames and why (Calibrate's inspection).
        if (IsCalibrationGroup(group))
        {
            rows.AddRange(UsedByBlock(group, state));
        }

        // The columns' header: File, Kind, Grade right-aligned over its column.
        if (!group.Details.IsEmpty)
        {
            rows.Add(Layout.Builder.HStack(
                    Layout.Builder.Text("File", BaseFontSize * 0.85f, palette.DimText).WStar(),
                    Layout.Builder.Text("Kind", BaseFontSize * 0.85f, palette.DimText).WFixed(KindColumnWidth),
                    Layout.Builder.Text("Grade", BaseFontSize * 0.85f, palette.DimText, TextAlign.Far).WFixed(GradeColumnWidth))
                .WithGap(Gap / 2).CrossCenter().Pad(Gap, 0f).WStar());
        }

        var prefix = CommonPrefix([.. group.Details.Select(static f => f.Place)]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        DetectedFile? selectedFile = null;
        foreach (var file in group.Details)
        {
            seen.Add(file.Place);
            var picked = string.Equals(state.PreviewFrame, file.FullPath, StringComparison.OrdinalIgnoreCase);
            var full = file.FullPath;
            // The grade is a short word on the file's row, dim when the file was not graded, as the Import table has it.
            var graded = file.Grade is { } g && (g.Causes != GradeCause.None || g.Share > 0f);
            var gradingNow = group.Name == "Lights" && state.Grading is { Total: > 0 } run && run.Done < run.Total;
            var gradeWord = file.Grade is { } given ? GradeWords(given) : gradingNow ? WorkbenchInspectTable.GradingWord : "not graded";
            var gradeInk = file.Grade is { Causes: GradeCause.None, Share: > 0f } ? palette.Success
                : graded ? palette.Warn : palette.DimText;
            // The name without what every file of the group starts with; the whole path is on hover.
            var shown = prefix.Length > 0 && file.Place.Length > prefix.Length ? file.Place[prefix.Length..] : file.Place;
            var name = Layout.Builder.Text(shown, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().HStar()
                .WithTooltip(file.FullPath)
                .Clickable(new HitResult.ButtonHit("Frame:" + file.Place), _ => actions.ShowFrameFile(full), CursorKind.Pointer);
            var gradeCell = Layout.Builder.Text(gradeWord, BaseFontSize * 0.85f, gradeInk, TextAlign.Far, trim: TextTrim.End)
                .WFixed(GradeColumnWidth).WithTooltip($"Grade: {gradeWord}");
            var line = SelectableRow(Layout.Builder.HStack(name, KindCell(file, actions.ReassignFrame, compact: true).WFixed(KindColumnWidth).HStar(), gradeCell)
                    .WithGap(Gap / 2).CrossCenter().Pad(Gap / 2, 0f), picked, palette.PanelBg)
                .HFixed(TreeRowHeight + 6f);
            rows.Add(line);
            if (picked)
            {
                selectedFile = file;
            }
        }

        // The selected file's details, a few dim lines: what the picture is not told, and why it is taken for what it is.
        if (selectedFile is { } chosen)
        {
            rows.Add(Heading("Selected file"));
            rows.Add(Words(chosen.Place, palette.BodyText));
            var facts = new List<string>();
            if (chosen.ExposureSeconds > 0)
            {
                facts.Add(CaptureWords.Seconds(chosen.ExposureSeconds));
            }

            if (chosen.Filter.Length > 0)
            {
                facts.Add(chosen.Filter);
            }

            if (float.IsFinite(chosen.SensorTemperatureC))
            {
                facts.Add(CaptureWords.Temperature(chosen.SensorTemperatureC));
            }

            if (chosen.Gain > 0)
            {
                facts.Add($"gain {chosen.Gain.ToString(CultureInfo.InvariantCulture)}");
            }

            if (chosen.Camera.Length > 0)
            {
                facts.Add(chosen.Camera);
            }

            if (facts.Count > 0)
            {
                rows.Add(Words(string.Join(", ", facts), palette.DimText));
            }

            if (chosen.Why.Length > 0)
            {
                rows.Add(Words($"Taken for {chosen.Kind}: {chosen.Why}", palette.DimText));
            }

            if (chosen.Note is { Length: > 0 } note)
            {
                rows.Add(Words(note, palette.Warn));
            }
        }

        // Files the detection has not described yet (or a project whose frames were given by place only) are listed by their places.
        if (group.Details.IsEmpty)
        {
            foreach (var file in group.Files)
            {
                rows.Add(Layout.Builder.Text(file, BaseFontSize, palette.BodyText, trim: TextTrim.Start).WStar().WithTooltip(file));
            }
        }

        foreach (var stale in _kindMenus.Keys.Where(key => !seen.Contains(key)).ToList())
        {
            _kindMenus.Remove(stale);
        }

        if (group.Count == 0)
        {
            rows.Add(Words("The capture folder holds no file of this kind.", palette.DimText));
        }

        // The mockup's footer sentence, last in the panel.
        rows.Add(Words("Change a file's kind from its menu; a left-out file is not stacked.", palette.DimText));
        return Column(rows);
    }

    // What every name starts with, cut back to the last separator so a name is never cut mid-word: "10PTempel2_light_" for the lights.
    // One file has no prefix to strip.
    private static string CommonPrefix(string[] places)
    {
        if (places.Length < 2)
        {
            return string.Empty;
        }

        var prefix = places[0];
        foreach (var place in places)
        {
            var n = 0;
            while (n < prefix.Length && n < place.Length && char.ToUpperInvariant(prefix[n]) == char.ToUpperInvariant(place[n]))
            {
                n++;
            }

            prefix = prefix[..n];
        }

        var cut = prefix.LastIndexOfAny(['_', '-', '/', ' ', '.']);
        return cut < 0 ? string.Empty : prefix[..(cut + 1)];
    }

    // ---- Canvas ----

    // The Log view: the last run's lines at the level the person chose, under a header that carries the level selector. The one place
    // the log lives.
    private Layout.Node LogView(WorkbenchState state, WorkbenchActions actions, WorkbenchLog log)
    {
        var palette = GuiTheme.Palette;
        var levels = Layout.Builder.Segmented<StepLogLevel>(
            [
                new(StepLogLevel.Normal, "Normal") { Hit = new HitResult.ButtonHit("LogLevel:Normal") },
                new(StepLogLevel.Detailed, "Detailed") { Hit = new HitResult.ButtonHit("LogLevel:Detailed") },
            ],
            state.LogLevel, actions.SetLogLevel, GuiTheme.Theme, _logLevelCursor, "WorkbenchLogLevel", BaseFontSize * 0.9f).WAuto();
        // The heading says whose log it is: the selected step's own, kept from the run that made it, or the last run's, which may have
        // covered other steps than the one selected (WorkbenchActions.Log).
        var title = log.Title;
        var header = Layout.Builder.HStack(
                Hover(Layout.Builder.Text(title, BaseFontSize * 0.9f, ReadableDim(palette), trim: TextTrim.End).WStar(), title),
                levels)
            .WithGap(Gap).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg).WStar().HFixed(RunBarHeight * 0.75f);
        return Layout.Builder.VStack(header, LogLines(state, actions, log).WStar().HStar()).Bg(palette.ContentBg).WStar().HStar();
    }

    // The Files view: what the step takes and gave, one row each (path, kind, size, state), a left-out frame with why.
    private Layout.Node FilesView(WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var list = actions.Files();
        var title = actions.SelectedStepTitle ?? "this step";
        var counts = list is null ? string.Empty
            : $": {list.Taken} taken, {list.LeftOut} left out, {list.Results} {(list.Results == 1 ? "result" : "results")}";
        var summary = $"Files of {title}{counts}";
        // What the counts cannot say yet stands at the header's right end, so no row moves when the answer comes.
        var note = actions.FilesNote;
        var header = Layout.Builder.HStack(
                Hover(Layout.Builder.Text(summary, BaseFontSize * 0.9f, ReadableDim(palette), trim: TextTrim.End).WStar(), summary),
                note is null ? Layout.Builder.Spacer().WAuto()
                    : Layout.Builder.Text(note, BaseFontSize * 0.9f, ReadableDim(palette), TextAlign.Far, trim: TextTrim.End).WStarUpToContent().WithTooltip(note))
            .WithGap(Gap).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg).WStar().HFixed(RunBarHeight * 0.75f);
        var rows = new List<Layout.Node>();
        if (list is null || list.Rows.IsEmpty)
        {
            rows.Add(Words("This step has no files yet: its input is read when it runs.", ReadableDim(palette), FlowRoom.Canvas));
        }
        else
        {
            foreach (var role in new[] { WorkbenchFileRoles.Input, WorkbenchFileRoles.LeftOut, WorkbenchFileRoles.Result })
            {
                var of = list.Rows.Where(r => r.Role == role).ToList();
                if (of.Count == 0)
                {
                    continue;
                }

                rows.Add(SectionLabel(role == WorkbenchFileRoles.Input ? "INPUTS" : role == WorkbenchFileRoles.LeftOut ? "LEFT OUT" : "RESULTS"));
                // Each part of the list has its own bound: one for all of them left a capture of many frames with no left-out file and no
                // result on show. Files left out for one reason stand under it together, so forty darks do not say it forty times.
                string? said = null;
                foreach (var row in of.GroupBy(static r => r.Why, StringComparer.Ordinal).SelectMany(static each => each).Take(ShownFileRows))
                {
                    if (row.Why is { Length: > 0 } why && !string.Equals(why, said, StringComparison.Ordinal))
                    {
                        rows.Add(Words("Left out: " + why, palette.Warn, FlowRoom.Canvas));
                        said = why;
                    }

                    rows.Add(FileRow(actions, row));
                }

                if (of.Count > ShownFileRows)
                {
                    rows.Add(Words($"{of.Count - ShownFileRows} more are not listed here.", ReadableDim(palette), FlowRoom.Canvas));
                }
            }
        }

        var body = Layout.Builder.VStack([.. rows]).WithGap(Gap / 2).Pad(Gap).Bg(palette.ContentBg).WithScroll(Themed(_filesScroll));
        return Layout.Builder.VStack(header, body.WStar().HStar()).Bg(palette.ContentBg).WStar().HStar();
    }

    // One file: the path ends in an ellipsis at its start when long (the whole path on hover), then kind, size, state and the buttons; one height.
    private Layout.Node FileRow(WorkbenchActions actions, WorkbenchFileRow row)
    {
        var palette = GuiTheme.Palette;
        var size = BaseFontSize * 0.9f;
        var stateColour = row.State is "left out" ? palette.Warn : row.State is "taken" or "up to date" ? palette.Success : ReadableDim(palette);
        var parts = new List<Layout.Node>
        {
            Layout.Builder.Text(row.Place, size, palette.BodyText, trim: TextTrim.Start).WStar().WithTooltip(row.FullPath),
            Layout.Builder.Text(row.Kind, size, ReadableDim(palette), trim: TextTrim.End).WFixed(BaseFontSize * 6f),
            Layout.Builder.Text(actions.FileSize(row.FullPath), size, ReadableDim(palette), TextAlign.Far).WFixed(BaseFontSize * 5.5f),
            Layout.Builder.Text(row.State, size, stateColour, trim: TextTrim.End).WFixed(BaseFontSize * 6f),
        };
        if (row.IsPicture)
        {
            parts.Add(Layout.Builder.Button("Show", Layout.ButtonKind.Subtle, () => actions.ShowFile(row), GuiTheme.Theme,
                tooltip: "Show this picture in the viewer").WAuto());
        }

        var reveal = Layout.Builder.Button("Reveal", Layout.ButtonKind.Subtle, () => actions.Reveal(row), GuiTheme.Theme,
            tooltip: "Show this file in the file manager").WAuto();
        parts.Add(DimmedFor(actions.RevealFile is null ? "This window cannot open the file manager" : null, reveal));
        return Layout.Builder.HStack([.. parts]).WithGap(Gap).CrossCenter().WStar();
    }

    private readonly ListScrollController _filesScroll = new();

    // Files of one role built into the layout at once.
    private const int ShownFileRows = 300;

    // ---- Run bar and pixel strip ----

    // The last run and its progress: 44 px inside the canvas column. The log is the canvas's Log view, not a second place here.
    private Layout.Node RunBar(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var (words, fraction, failed) = actions.LastRun();
        var (made, total) = actions.MadeCount();
        var done = total == 0 ? 0f : (float)made / total;
        var shown = fraction is { } f ? (float)Math.Clamp(f, 0d, 1d) : done;
        var bar = Layout.Builder.HStack(
                Layout.Builder.Fill().WStar(Math.Max(shown, 0.001f)).HStar().Bg(failed ? palette.Error : palette.Success),
                Layout.Builder.Fill().WStar(Math.Max(1f - shown, 0.001f)).HStar().Bg(palette.RaisedBg))
            .WFixed(ProgressWidth).HFixed(BaseFontSize * 0.5f).Radius(3f);
        var timing = actions.RunTiming();
        // While a run goes the bar and the words say where it is; the count of steps made waits for the run's end, so the words keep the room.
        var count = total == 0 || actions.Jobs.IsRunning ? string.Empty : StepWording.Count(made, total);
        var full = Layout.Builder.HStack(
                // While a run goes the words are the run's own, and the label gives its room to them.
                Layout.Builder.Text(actions.Jobs.IsRunning ? string.Empty : "Last run:", BaseFontSize * 0.9f, ReadableDim(palette)).WAuto(),
                // The words at their whole width and a spacer after them: a star child counts as nothing in the width that decides the
                // form, so words that took the star would let the full form be chosen with no room left for them.
                Layout.Builder.Text(words, BaseFontSize * 0.9f, failed ? palette.Error : palette.BodyText).WAuto().WithTooltip(words),
                Layout.Builder.Fill().WStar(),
                Hover(Layout.Builder.Text(timing, BaseFontSize * 0.9f, ReadableDim(palette), trim: TextTrim.End).WAuto(), timing),
                bar,
                Layout.Builder.Text(count, BaseFontSize * 0.9f, ReadableDim(palette), TextAlign.Far).WAuto())
            .WithGap(Gap).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg).WStar().HFixed(RunBarHeight);
        // A column too narrow for the label, the timing and the count beside the bar (the canvas beside a wide Inspect panel) shows
        // the words alone before the bar, cut with an ellipsis, and the whole line on hover: never text drawn over text.
        var whole = string.Join(" · ", new[] { words, timing, count }.Where(static part => part.Length > 0));
        var narrow = Layout.Builder.HStack(
                Layout.Builder.Text(words, BaseFontSize * 0.9f, failed ? palette.Error : palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(whole),
                bar)
            .WithGap(Gap).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg).WStar().HFixed(RunBarHeight);
        return full.OrWhenNarrow(narrow);
    }

    // The pixel under the pointer on the left (dashes when the pointer is off the picture) and where the results are kept on the right;
    // 24 px across the whole window. The Log and Files views show no picture, so they show no readout; the strip keeps its height.
    // The results' place is named from the project's own folder ("workdir\store", as the mockup words it), the top bar already
    // carrying the whole path; the whole path is on hover.
    private Layout.Node PixelStrip(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var (kept, whole) = state.View is { } view
            ? ($"Results kept in {Path.Combine(Path.GetFileName(Path.TrimEndingDirectorySeparator(view.Folder)), StepStore.FolderName)}",
                $"Results kept in {Path.Combine(view.Folder, StepStore.FolderName)}")
            : (string.Empty, string.Empty);
        var pixel = actions.EffectiveView() is WorkbenchViewKind.Log or WorkbenchViewKind.Files ? string.Empty : PixelWords(_viewerState?.CursorPixelInfo);
        return Layout.Builder.HStack(
                Hover(Layout.Builder.Text(pixel, BaseFontSize * 0.85f, palette.DimText, trim: TextTrim.End).WAuto(), pixel),
                Hover(Layout.Builder.Text(kept, BaseFontSize * 0.85f, palette.DimText, TextAlign.Far, trim: TextTrim.Start).WStar(), whole))
            .WithGap(Gap * 2f).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg);
    }

    /// <summary>The pixel readout as the mockup words it: <c>x 120 y 45 · R 0.12 G 0.10 B 0.08</c>, dashes where the pointer is off the picture.</summary>
    internal static string PixelWords(PixelInfo? info)
    {
        if (info is not { } p)
        {
            return "x \u2014 y \u2014 · R \u2014 G \u2014 B \u2014";
        }

        static string Value(float v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        return p.Values.Length >= 3
            ? $"x {p.X} y {p.Y} · R {Value(p.Values[0])} G {Value(p.Values[1])} B {Value(p.Values[2])}"
            : $"x {p.X} y {p.Y} · {(p.Values.Length == 1 ? Value(p.Values[0]) : "\u2014")}";
    }

    // Every line the run said, newest last, in a scroll of its own.
    private Layout.Node LogLines(WorkbenchState state, WorkbenchActions actions, WorkbenchLog log)
    {
        var palette = GuiTheme.Palette;
        var job = actions.Jobs.State;
        var lines = log.Lines;
        if (lines.Count == 0)
        {
            return Words(log.Empty, ReadableDim(palette), FlowRoom.Canvas).Pad(Gap).Bg(palette.ContentBg);
        }

        // Only the end of a long log is built each frame: the list is a scroll of its own, and a log of thousands of lines is no layout to
        // measure whole. What came before is one line that says so.
        var first = Math.Max(0, lines.Count - ShownLogLines);
        var nodes = new List<Layout.Node>(lines.Count - first + 1);
        // What the log dropped is counted per level, so the number is of lines this level would have shown.
        var dropped = (log.FromTheStore ? 0 : job.DroppedAt(state.LogLevel)) + first;
        if (dropped > 0)
        {
            // The step's own log says in its first line what it did not keep; here only what is not built into the view is counted.
            nodes.Add(Words(log.FromTheStore
                ? $"{dropped} earlier lines are not shown here."
                : $"{dropped} earlier lines are not shown (the log keeps the last {WorkbenchJobs.MostLines:N0} of a run).", ReadableDim(palette), FlowRoom.Canvas));
        }

        for (var i = first; i < lines.Count; i++)
        {
            // An item line sits under its stage's line, one step in, so the stages still read down the left edge.
            nodes.Add(Words(lines[i].Level is StepLogLevel.Detailed ? "  " + lines[i].Text : lines[i].Text, ReadableDim(palette), FlowRoom.Canvas));
        }

        return Layout.Builder.VStack([.. nodes]).WithGap(Gap / 2).Pad(Gap).Bg(palette.ContentBg).WithScroll(Themed(_jobScroll));
    }

    // Keeps the newest line in view. Once a frame, before the log is built: a frame may build it twice (RenderCanvas).
    private void FollowLog(WorkbenchState state, WorkbenchLog log)
    {
        if (log.Lines.Count == 0)
        {
            return;
        }

        if (log.Lines.Count != _jobLinesDrawn || state.LogLevel != _jobLevelDrawn)
        {
            // A new line, or another level, scrolls the list to its end, so the newest is the one in view. The end is that of the list
            // as it was measured last, so it is asked for on two frames: the second one has the new list's height.
            (_jobLinesDrawn, _jobLevelDrawn) = (log.Lines.Count, state.LogLevel);
            _jobScrollFrames = 2;
        }

        if (_jobScrollFrames > 0)
        {
            _jobScrollFrames--;
            _jobScroll.ScrollToEnd();
        }
    }

    /// <summary>Scrolls the log to its first line, which is where the "earlier lines" note stands; a test reads that note there.</summary>
    internal void ScrollLogToStart() => _jobScroll.AtomOffset = 0;

    // The lines of the log built into the layout at once.
    internal const int ShownLogLines = 400;
}
