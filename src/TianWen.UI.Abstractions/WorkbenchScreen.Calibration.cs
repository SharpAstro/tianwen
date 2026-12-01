using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// Calibrate's inspection (#1644) in the frame group panels, as docs/designs/workbench/Main.dc.html draws it. The Lights panel says what each
// lights group takes for calibration and why; the Darks, Flats, Bias and Flat darks panels say which lights groups take them. Every word is
// the Lib's (CalibrationInspection): a missing correction is said in the warning colour with what fixes it, in words as well as colour.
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
            nodes.Add(Words(title, group.Missing.IsEmpty ? palette.BodyText : palette.Warn, FlowRoom.Panel, BaseFontSize * 0.95f)
                .WithTooltip(open ? "Fold the calibration back to one line" : "Show which masters the lights take and why")
                .Clickable(new HitResult.ButtonHit("Calibration:toggle"), _ => actions.ToggleCalibration(), CursorKind.Pointer));
            if (!open)
            {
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

        // Each (lights group, role) once, with how many of this group's files it takes.
        var taken = new Dictionary<(string Slug, CalibrationRole Role), (LightGroupCalibration Group, CalibrationPick Pick, int Files)>();
        foreach (var file in group.Details)
        {
            foreach (var (lights, pick) in inspection.TakenBy(file.FullPath))
            {
                var key = (lights.Slug, pick.Role);
                taken[key] = taken.TryGetValue(key, out var seen) ? (lights, pick, seen.Files + 1) : (lights, pick, 1);
            }
        }

        if (taken.Count == 0)
        {
            nodes.Add(Words("Taken by no lights group", palette.Warn, FlowRoom.Panel, BaseFontSize * 0.95f));
            nodes.Add(Words("No lights group takes these: another exposure, gain, camera or filter than the lights, a correction their CALSTAT says is already applied, or not wanted here. They stay in the capture and are left out of the stack.",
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
