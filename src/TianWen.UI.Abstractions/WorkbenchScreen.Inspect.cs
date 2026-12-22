using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using DIR.Lib;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// Inspect (#1644): the Lights group's panel, as docs/designs/workbench/Main.dc.html draws it. A row is two lines: the light's name with what
// becomes of it, and under it the metrics in columns that sit under the header's. Every cell is WorkbenchInspectTable's; the gate's line is
// drawn under the header, and a value past it carries a mark and a word on hover as well as the warning colour.
public sealed partial class WorkbenchScreen<TSurface>
{
    /// <summary>The width of the panel slot while Inspect is on show (the files panel of the other groups is <see cref="PanelWidth"/>).</summary>
    internal const float InspectPanelWidth = 440f;

    private const float InspectGap = 4f;
    private const float InspectSortHint = 0.85f;
    private const float InspectMarkerWidth = 12f;

    private readonly ListScrollController _inspectScroll = new();

    // The metric columns and their widths, in design units; the one table of the header, the line row and every light's row.
    private static readonly (InspectColumn Column, float Width)[] InspectColumns =
    [
        (InspectColumn.Hfd, 56f),
        (InspectColumn.Fwhm, 52f),
        (InspectColumn.Ellipticity, 62f),
        (InspectColumn.Stars, 48f),
        (InspectColumn.Sky, 52f),
        (InspectColumn.Guiding, 66f),
        (InspectColumn.Grade, 44f),
    ];

    // The columns shown for an inspection: every one, but Guiding only where some light's file states guiding for its exposure. Only
    // TianWen's own capture writes those cards, so for another program's lights the column would read "unknown" down every row: a
    // column nothing can be read from is hidden (no clutter). Made once per inspection, never per frame.
    private (ImmutableArray<LightInspection> For, (InspectColumn Column, float Width)[] Columns) _inspectColumns;

    private (InspectColumn Column, float Width)[] ShownInspectColumns(ImmutableArray<LightInspection> inspection)
    {
        if (_inspectColumns.Columns is { } cached && _inspectColumns.For == inspection)
        {
            return cached;
        }

        var anyGuiding = !inspection.IsDefault && inspection.Any(static group => group.Rows.Any(static row => float.IsFinite(WorkbenchInspectTable.GuideValue(row.Guiding))));
        var columns = anyGuiding ? InspectColumns : [.. InspectColumns.Where(static each => each.Column != InspectColumn.Guiding)];
        _inspectColumns = (inspection, columns);
        return columns;
    }

    /// <summary>What the Guiding column holds, said on its header's hover.</summary>
    internal const string GuidingWords = "Guiding: how far the guiding strayed during this light's own exposure, in arcseconds: its largest excursion where the file states it, else its RMS";

    private bool ShowsInspect(WorkbenchFrameGroup group, WorkbenchActions actions) => group.Name == "Lights" && actions.HasCaptureFolder;

    private Layout.Node InspectPanel(WorkbenchFrameGroup group, WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var small = BaseFontSize * 0.85f;
        var inspection = state.Inspection;
        var top = new List<Layout.Node>
        {
            Words("Inspect: " + group.Name, palette.BodyText, FlowRoom.Panel, BaseFontSize * 1.15f),
        };
        if (group.Detail.Length > 0)
        {
            top.Add(Words(group.Detail, palette.DimText));
        }

        if (state.Inspecting && inspection.IsEmpty)
        {
            // The ask walks the lights' headers and the project, never a pixel: the numbers before a stack are the grading run's.
            top.Add(Words("Reading the lights' headers.", palette.DimText, FlowRoom.Panel, small));
        }
        else if (inspection.Length > 0)
        {
            var basis = inspection.All(static each => each.Basis == InspectionBasis.AfterStacking) ? "After stacking, as the stack recorded it."
                : inspection.Any(static each => each.Basis == InspectionBasis.AfterStacking) ? "Before stacking from the Grade step, after it from what the stack recorded."
                : "Before stacking, from the Grade step.";
            top.Add(Words(basis, palette.DimText, FlowRoom.Panel, small));
        }

        // Before a stack the numbers are the window's one grading run's readings, which come when it ends: while it goes, the panel says how
        // far it is (a light it has not reached reads "grading…"), and the line goes with the run. A group the stack answered for waits on nothing.
        if (WorkbenchInspectTable.GradingLineFor(state.Grading, inspection, state.InspectRefusal) is { } gradingLine)
        {
            top.Add(Words(gradingLine, palette.DimText, FlowRoom.Panel, small));
        }

        if (state.InspectRefusal is { } refusal)
        {
            top.Add(Words(refusal, palette.Error, FlowRoom.Panel, small).WithTooltip(refusal));
        }

        // Why the last Reject or Restore did nothing: its own line, for the lights themselves were read.
        if (state.HandRefusal is { } handRefusal)
        {
            top.Add(Words(handRefusal, palette.Error, FlowRoom.Panel, small).WithTooltip(handRefusal));
        }

        top.AddRange(CalibrationBlock(state, actions));
        top.Add(InspectControls(state, actions));

        var list = new List<Layout.Node>();
        // Each light's place, with where its row stands in the scrolled list (headings, the gate's line and notes stand there too), so the
        // scroll is asked for the row itself: one count of what the list holds.
        var order = new List<(string Place, int Atom)>();
        foreach (var each in inspection)
        {
            if (inspection.Length > 1)
            {
                list.Add(Words(each.Heading, palette.BodyText, FlowRoom.Panel, small));
            }

            list.Add(InspectLineRow(each, state));
            if (each.FloorTriggered)
            {
                list.Add(Words("The quality cut was eased: at full strength it would have left out too many lights.", palette.DimText, FlowRoom.Panel, small));
            }

            var prefix = CommonPrefix([.. each.Rows.Select(static row => row.Place)]);
            foreach (var row in WorkbenchInspectTable.Sorted(each.Rows, state.InspectSort, state.InspectDescending))
            {
                order.Add((row.Place, list.Count));
                list.Add(InspectRow(row, each, prefix, state, actions));
            }
        }

        if (list.Count == 0 && !state.Inspecting && state.InspectRefusal is null)
        {
            list.Add(Words("The capture folder holds no lights.", palette.DimText));
        }

        // The current light is brought into view when a step or a key moved it, never while the pointer is over the list: a list under the
        // pointer holds still, so a row is never taken from under it by a blink.
        if (state.InspectScrollToCurrent)
        {
            state.InspectScrollToCurrent = false;
            if (state.InspectCurrent is { } current && order.FindIndex(each => string.Equals(each.Place, current, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at
                && !PointerHovers(PanelRect))
            {
                _inspectScroll.EnsureVisible(order[at].Atom);
            }
        }

        var footer = Words("Click a header to sort, again to turn it round. ▲ marks a value past the quality cut. Click a row to select, Shift or Ctrl to add more. Reject and Restore change the stack step, never the capture folder.",
            palette.DimText, FlowRoom.Panel, small);
        return Layout.Builder.VStack(
                Layout.Builder.VStack([.. top]).WithGap(Gap).Pad(Gap).WStar(),
                // The header and the list share one inset (InspectInset outside, InspectInset inside each row), so a column's header, its
                // gate's line and its cells end at one edge.
                InspectHeader(state, actions).Pad(InspectInset, 0f).WStar(),
                Layout.Builder.VStack([.. list]).WithGap(2f).Pad(InspectInset, 0f).WithScroll(Themed(_inspectScroll)).WStar().HStar(),
                footer.Pad(Gap).WStar())
            .WithGap(0f).Bg(palette.PanelBg).WStar().HStar();
    }

    // Previous, Next and Play (or Stop) blink the lights on the canvas in the order shown; Reject and Restore act on the selected rows.
    private Layout.Node InspectControls(WorkbenchState state, WorkbenchActions actions)
    {
        var order = actions.InspectedInOrder();
        string? none = order.IsEmpty ? "There are no lights to step through" : null;
        Layout.Node Make(string label, string hit, Action press, string tooltip, string? waits, InputKey? key = null)
        {
            var button = Layout.Builder.Button(label, Layout.ButtonKind.Standard, press, GuiTheme.Theme, tooltip: waits ?? tooltip, hit: new HitResult.ButtonHit(hit)).WAuto();
            if (key is { } shortcut)
            {
                button = button.WithShortcut(shortcut);
            }

            return waits is null ? button : button.Disabled(waits);
        }

        var previous = Make("‹ Previous", "InspectPrevious", () => actions.StepBlink(-1), "Show the light before this one on the canvas (Left)", none, InputKey.Left);
        var next = Make("Next ›", "InspectNext", () => actions.StepBlink(1), "Show the next light on the canvas (Right)", none, InputKey.Right);
        var play = state.BlinkPlaying
            ? Make("■ Stop", "InspectStop", actions.StopBlink, "Stop the blink", null)
            : Make("▶ Play", "InspectPlay", actions.PlayBlink, $"Blink through the lights as listed, one every {WorkbenchActions.BlinkInterval.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s", none);
        var reject = Make("Reject", "InspectReject", actions.RejectSelected, "Leave the selected lights out of the stack; the capture folder is not touched", actions.RejectWaits);
        var restore = Make("Restore", "InspectRestore", actions.RestoreSelected, "Put the selected lights back into the stack; the capture folder is not touched", actions.RestoreWaits);
        // The two groups wrap under each other when there is no room, never cut.
        return Layout.Builder.WrapH(previous, next, play, reject, restore).WithGap(Gap / 2).WStar();
    }

    // Half a gap: the inset of the table outside its rows, and of each row's content inside it.
    private const float InspectInset = Gap / 2;

    // File, then the metric columns, each a header that sorts; the column the table is sorted by wears an arrow and says so on hover.
    private Layout.Node InspectHeader(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        Layout.Node Cell(InspectColumn column, float? width)
        {
            var sorted = state.InspectSort == column;
            var name = WorkbenchInspectTable.Name(column);
            var cell = SortHeaderCell(name, sorted ? state.InspectDescending : null, palette, column == InspectColumn.File ? TextAlign.Near : TextAlign.Far, autoWidth: false);
            cell = width is { } w ? cell.WFixed(w) : cell.WStar();
            var sortWords = sorted ? $"Sorted by {name}, {(state.InspectDescending ? "largest first" : "smallest first")}. Press to turn it round" : $"Sort by {name}";
            return cell.WithTooltip(column == InspectColumn.Guiding ? $"{GuidingWords}. {sortWords}" : sortWords)
                .Clickable(new HitResult.ButtonHit("InspectSort:" + column), _ => actions.SortInspect(column), CursorKind.Pointer);
        }

        var outcome = SortHeaderCell("Outcome", state.InspectSort == InspectColumn.Outcome ? state.InspectDescending : null, palette, TextAlign.Far, autoWidth: true).WithTooltip("Sort by Outcome").Clickable(new HitResult.ButtonHit("InspectSort:" + InspectColumn.Outcome), _ => actions.SortInspect(InspectColumn.Outcome), CursorKind.Pointer);
        return Layout.Builder.VStack(
                Layout.Builder.HStack(Cell(InspectColumn.File, null), outcome).WithGap(InspectGap).CrossCenter().WStar(),
                // Right-packed behind a spacer, as each row's cells are.
                Layout.Builder.HStack([Layout.Builder.Spacer().WStar(), .. ShownInspectColumns(state.Inspection).Select(each => Cell(each.Column, each.Width))]).WithGap(InspectGap).CrossCenter().WStar())
            .WithGap(2f).Pad(InspectInset, 2f).Bg(palette.HeaderBg).WStar();
    }

    // A header's name, then a caret icon when the table is sorted by it (down for largest first, up for smallest first); no glyph is appended to the text.
    // The name takes the width its parent has: in a fixed or star-wide cell it is star-wide and leaves the caret its room (a narrow column
    // ellipsises the name, whose whole text the header's hover carries); in an auto-wide cell (Outcome) it is auto-wide, since a star-wide name in
    // an auto-wide stack is given no room of its own and its glyphs spill under the caret and into the File header beside it.
    // A near-aligned name (File, in the wide first cell) is auto-wide with a spacer after its caret, so the caret sits by the name it marks
    // and not at the cell's far end, where it would read as the Outcome header's.
    private static Layout.Node SortHeaderCell(string name, bool? descending, UiPalette palette, TextAlign align, bool autoWidth)
    {
        var ink = descending is null ? palette.DimText : palette.BodyText;
        var size = BaseFontSize * InspectSortHint;
        var nearInStar = !autoWidth && align == TextAlign.Near;
        var text = Layout.Builder.Text(name, size, ink, align, trim: TextTrim.End);
        text = autoWidth || nearInStar ? text.WAuto() : text.WStar();
        Layout.Node[] parts = descending is { } down
            ? [text, Layout.Builder.Icon(down ? Layout.IconKind.CaretDown : Layout.IconKind.CaretUp, size * Layout.Content.Icon.TextSizeRatio, ink)]
            : [text];
        var cell = Layout.Builder.HStack(nearInStar ? [.. parts, Layout.Builder.Spacer().WStar()] : parts).WithGap(2f).CrossCenter();
        return autoWidth ? cell.WAuto() : cell;
    }

    // What the gate drew over each column, under the header: "≤ 3.10" for HFD, "≥ 40" for stars, "-" where the column has none.
    private Layout.Node InspectLineRow(LightInspection inspection, WorkbenchState state)
    {
        var palette = GuiTheme.Palette;
        var drawn = inspection.Limits.Drawn;
        var cells = ShownInspectColumns(state.Inspection).Select(each => Layout.Builder.Text(WorkbenchInspectTable.Line(inspection.Limits, each.Column), BaseFontSize * 0.85f, palette.DimText, TextAlign.Far)
            .WFixed(each.Width).WithTooltip(drawn ? $"The quality cut for {WorkbenchInspectTable.Name(each.Column)}: a light past it is left out" : "No quality cut here: too few measured lights, or the cut is off")).ToArray();
        // Two lines like a light's row, so the columns sit under the header's and the label has the whole width (beside the columns it had six units).
        return Layout.Builder.VStack(
                Layout.Builder.Text("quality cut", BaseFontSize * 0.85f, palette.DimText).WStar(),
                Layout.Builder.HStack([Layout.Builder.Spacer().WStar(), .. cells]).WithGap(InspectGap).CrossCenter().WStar())
            .WithGap(1f).Pad(InspectInset, 0f).WStar();
    }

    private Layout.Node InspectRow(InspectedLight row, LightInspection group, string prefix, WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var picked = state.InspectSelected.Contains(row.Place, StringComparer.OrdinalIgnoreCase);
        var current = string.Equals(state.InspectCurrent, row.Place, StringComparison.OrdinalIgnoreCase);
        var shown = prefix.Length > 0 && row.Place.Length > prefix.Length ? row.Place[prefix.Length..] : row.Place;
        var left = row.IsLeftOut;
        // A light in the stack is the default and reads in body text (the Success green fell under 4.5 to 1 on the Light panel's fill); what goes wrong
        // wears the warning colour. The words say which either way, so colour never carries it alone.
        var outcomeInk = row.Outcome == InspectedOutcome.Unmeasured ? palette.DimText : left ? palette.Warn : palette.BodyText;
        // A light the running grading has not reached says so, never "not measured": its numbers come when the run ends.
        var gradingUnderWay = group.Basis == InspectionBasis.BeforeStacking && WorkbenchInspectTable.GradingUnderWay(state.Grading);
        var why = WorkbenchInspectTable.OutcomeHover(row, gradingUnderWay);
        // The marker of the light on the canvas has a place of its own in every row, so the name is the whole shown text and its hover says the whole place.
        var marker = current
            ? Layout.Builder.Icon(Layout.IconKind.CaretRight, BaseFontSize * 0.85f * Layout.Content.Icon.TextSizeRatio, palette.BodyText).WFixed(InspectMarkerWidth)
            : Layout.Builder.Spacer().WFixed(InspectMarkerWidth);
        var name = Layout.Builder.Text(shown, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(row.Place);
        var outcome = Layout.Builder.Text(WorkbenchInspectTable.OutcomeCell(row, gradingUnderWay), BaseFontSize * 0.85f, outcomeInk, TextAlign.Far, trim: TextTrim.End).WAuto().WithTooltip(why);
        var cells = ShownInspectColumns(state.Inspection).Select(each =>
        {
            var past = WorkbenchInspectTable.PastTheLine(row, each.Column);
            var text = WorkbenchInspectTable.Cell(row, each.Column);
            var unknown = text is "-" or "unknown";
            var ink = past ? palette.Warn : unknown ? palette.DimText : palette.BodyText;
            // The mark is an icon beside the text; the words on hover say it too, so colour and the mark never carry it alone.
            var cellText = Layout.Builder.Text(text, BaseFontSize * 0.85f, ink, TextAlign.Far, trim: TextTrim.End);
            var node = past
                ? Layout.Builder.HStack(cellText.WStar(), Layout.Builder.Icon(Layout.IconKind.CaretUp, BaseFontSize * 0.85f * Layout.Content.Icon.TextSizeRatio, ink)).WithGap(2f).CrossCenter().WFixed(each.Width)
                : cellText.WFixed(each.Width);
            return past ? node.WithTooltip(WorkbenchInspectTable.PastWords(row, each.Column, group.Limits))
                : each.Column == InspectColumn.Guiding && text == "unknown" ? node.WithTooltip("The light's file states no guiding for its exposure, so the quality cut cannot judge it by guiding")
                : node.WithTooltip($"{WorkbenchInspectTable.Name(each.Column)}: {text}");
        }).ToArray();
        var lines = Layout.Builder.VStack(
                Layout.Builder.HStack(marker, name, outcome).WithGap(Gap).CrossCenter().WStar(),
                Layout.Builder.HStack([Layout.Builder.Spacer().WStar(), .. cells]).WithGap(InspectGap).CrossCenter().WStar())
            .WithGap(1f).Pad(InspectInset, 2f).WStar();
        return SelectableRow(lines, picked, palette.PanelBg)
            .Clickable(new HitResult.ButtonHit("Inspect:" + row.Place), modifiers => actions.SelectInspected(row.Place, modifiers), CursorKind.Pointer);
    }
}
