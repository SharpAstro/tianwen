using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// Calibrate's inspection (#1644) in the frame group panels, as docs/designs/workbench/Main.dc.html draws it. The Lights panel says what each
// lights group takes for calibration and why; the Darks, Flats, Bias and Flat darks panels say which lights groups take them. Every word is
// the Lib's (CalibrationInspection, the stack's own choice): a missing correction, or one taken that is not the lights' own (a flat of another
// telescope), is said in the warning colour with what fixes it, in words as well as colour.
public sealed partial class WorkbenchScreen<TSurface>
{
    private static bool IsCalibrationGroup(WorkbenchFrameGroup group) => group.Name is "Darks" or "Flats" or "Bias" or "Flat darks";

    // The Lights panel's block: for each lights group a title line with what it takes, then each role it takes or goes without, its reasons dim under it.
    private List<Layout.Node> CalibrationBlock(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var small = BaseFontSize * 0.85f;
        var nodes = new List<Layout.Node>();
        if (state.Calibration is not { } inspection)
        {
            if (state.CalibrationRefusal is { } refusal)
            {
                nodes.Add(Words(refusal, palette.Error, FlowRoom.Panel, small).WithTooltip(refusal));
            }
            else if (state.Calibrating)
            {
                nodes.Add(Words("Reading which calibration the lights take.", palette.DimText, FlowRoom.Panel, small));
            }

            return nodes;
        }

        foreach (var group in inspection.Groups)
        {
            // The line is the control: a press shows the masters and why, or folds them back. A group that goes without something says so in the warning colour even folded.
            var open = state.CalibrationOpen;
            var title = (open ? "▾ " : "▸ ") + (inspection.Groups.Length > 1 ? $"Calibration of {group.Heading}: {group.Summary}" : $"Calibration: {group.Summary}");
            nodes.Add(Words(title, group.NeedsAttention.IsEmpty ? palette.BodyText : palette.Warn, FlowRoom.Panel, BaseFontSize * 0.95f)
                .WithTooltip(open ? "Fold the calibration back to one line" : "Show which masters the lights take and why")
                .Clickable(new HitResult.ButtonHit("Calibration:toggle"), _ => actions.ToggleCalibration(), CursorKind.Pointer));
            if (!open)
            {
                // Folded, a missing master still says why under the line ("no dark: the darks make no set of two frames or more, ..."):
                // "no dark" beside a Darks group that lists a file read as a contradiction until the line was opened.
                foreach (var missing in group.Missing)
                {
                    nodes.Add(Words(missing.Summary, palette.Warn, FlowRoom.Panel, small));
                }

                continue;
            }

            foreach (var pick in group.Picks.Where(static pick => pick.State != CalibrationState.NotNeeded))
            {
                var ink = pick.IsMissing ? palette.Warn : pick.State == CalibrationState.PreCalibrated ? palette.DimText : palette.BodyText;
                nodes.Add(Words($"{pick.RoleName}: {pick.Summary}", ink, FlowRoom.Panel, small));
                if (pick.Reasons.Length > 0)
                {
                    nodes.Add(Words("because " + string.Join("; ", pick.Reasons), palette.DimText, FlowRoom.Panel, small * 0.95f));
                }

                if (pick.Fix.Length > 0)
                {
                    nodes.Add(Words("To fix: " + pick.Fix, palette.Warn, FlowRoom.Panel, small * 0.95f));
                }
            }
        }

        // Groups too small to stack are said once each, so lights the stack leaves out are never silently missing from the list.
        foreach (var line in inspection.LeftOut)
        {
            nodes.Add(Words(line, palette.DimText, FlowRoom.Panel, small));
        }

        return nodes;
    }

    // A calibration group's block: which lights groups take its files and in which role, and why; a set no group takes says so.
    private List<Layout.Node> UsedByBlock(WorkbenchFrameGroup group, WorkbenchState state)
    {
        var palette = GuiTheme.Palette;
        var small = BaseFontSize * 0.85f;
        var nodes = new List<Layout.Node>();
        if (state.Calibration is not { } inspection)
        {
            if (state.CalibrationRefusal is { } refusal)
            {
                nodes.Add(Words(refusal, palette.Error, FlowRoom.Panel, small).WithTooltip(refusal));
            }
            else if (state.Calibrating)
            {
                nodes.Add(Words("Reading which lights take these.", palette.DimText, FlowRoom.Panel, small));
            }

            return nodes;
        }

        // Each (lights group, role) once, with how many of this group's files it takes. The heading as well: a mosaic's nights share a name and not their masters.
        var taken = new Dictionary<(string Slug, string Heading, CalibrationRole Role), (LightGroupCalibration Group, CalibrationPick Pick, int Files)>();
        foreach (var file in group.Details)
        {
            foreach (var (lights, pick) in inspection.TakenBy(file.FullPath))
            {
                var key = (lights.Slug, lights.Heading, pick.Role);
                taken[key] = taken.TryGetValue(key, out var seen) ? (lights, pick, seen.Files + 1) : (lights, pick, 1);
            }
        }

        if (taken.Count == 0)
        {
            nodes.Add(Words("Taken by no lights group", palette.Warn, FlowRoom.Panel, BaseFontSize * 0.95f));
            nodes.Add(Words("The stack takes one master of each kind for a lights group: a dark or bias by its temperature, gain and date, a flat by its filter, telescope, f-number and date. It refuses a dark of "
                + "another gain or far from the lights' exposure, a flat of another filter, and any master of another camera or frame size. "
                + "These lose to another set, do not fit, make no set of two frames, or are a correction that the lights' CALSTAT says is already applied. "
                + "They stay in the capture and calibrate no light.",
                palette.DimText, FlowRoom.Panel, small));
            return nodes;
        }

        foreach (var (lights, pick, files) in taken.Values.OrderBy(static each => each.Group.Heading, StringComparer.Ordinal))
        {
            nodes.Add(Words($"Taken as the {pick.RoleName.ToLowerInvariant()} by {lights.Heading}", palette.BodyText, FlowRoom.Panel, BaseFontSize * 0.95f));
            nodes.Add(Words($"{pick.Name}: {files} of {group.Count} files here, {pick.StateName}. " + string.Join("; ", pick.Reasons), palette.DimText, FlowRoom.Panel, small));
        }

        return nodes;
    }
}
