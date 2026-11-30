using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DIR.Lib;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// The Home screen as the owner's mockup draws it (docs/designs/workbench/Home.dc.html, #2581): shown whenever no project is open.
// The top bar stays (New project and Open, subtle); the page holds the two actions, the recent projects as cards, and Forget on each.
// Nothing here asks the disk: the cards are what WorkbenchActions handed over, refreshed from each project in the background.
public sealed partial class WorkbenchScreen<TSurface>
{
    private readonly ListScrollController _homeScroll = new();

    // A card's one row of controls shares one height; the page's padding is the mockup's 32/40 px, kept as design units.
    private const float HomePadX = 40f;
    private const float HomePadY = 32f;

    // Below this window width (design units) a card stacks its buttons under its words.
    private const float NarrowCardWidth = 760f;

    /// <summary>The hit of a card (its words) and of its buttons is this followed by the project's folder.</summary>
    internal const string HomeOpenHitPrefix = "Home:Open:";

    /// <summary>The hit of a card's Forget is this followed by the project's folder.</summary>
    internal const string HomeForgetHitPrefix = "Home:Forget:";

    /// <summary>The hit of the accent action: New project from a capture folder.</summary>
    internal const string HomeNewHit = "Home:New";

    /// <summary>The hit of the plain action: Open a project.</summary>
    internal const string HomeOpenProjectHit = "Home:OpenProject";

    private Layout.Node BuildHome(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var projects = actions.HomeProjects;
        _imageMenu.Close();

        var waits = actions.ChoiceWaits;
        var fresh = Layout.Builder.Button("New project from a capture folder", Layout.ButtonKind.Accent, actions.NewProject, GuiTheme.Theme,
            tooltip: waits ?? "Make a project from a folder of captured frames: it holds one step, the stack", hit: new HitResult.ButtonHit(HomeNewHit)).WAuto();
        var open = Layout.Builder.Button("Open a project…", Layout.ButtonKind.Standard, actions.ChooseProject, GuiTheme.Theme,
            tooltip: waits ?? "Open a workbench project folder", hit: new HitResult.ButtonHit(HomeOpenProjectHit)).WAuto();

        var rows = new List<Layout.Node>
        {
            Layout.Builder.Text("Home", BaseFontSize * 1.5f, palette.BodyText).WStar(),
            // The two actions wrap under each other when the window is narrow, never cut.
            Layout.Builder.WrapH(waits is not null ? fresh.Disabled(waits) : fresh, waits is not null ? open.Disabled(waits) : open)
                .WithGap(Gap).WStar(),
        };

        if (projects.IsEmpty)
        {
            // Nothing to list (the first start, or the list is still being read): the two actions and one line on what a project is.
            if (!actions.HomeLoading)
            {
                rows.Add(Words("A project is a folder of your captured frames plus the steps that process them. Your frames are read, never written; every result is kept beside the project.",
                    palette.DimText, FlowRoom.Home));
            }
        }
        else
        {
            rows.Add(Layout.Builder.Text("RECENT PROJECTS", BaseFontSize * 0.8f, palette.DimText).WStar().Pad(0f, Gap / 2));
            foreach (var project in projects)
            {
                rows.Add(HomeCard(project, actions));
            }

            rows.Add(Words("Forget only takes a project off this list; its folder and every result stay where they are.", palette.DimText, FlowRoom.Home, BaseFontSize * 0.9f));
        }

        return Layout.Builder.VStack(
                TopBar(state, actions).WStar().HFixed(TopBarHeight),
                Layout.Builder.VStack([.. rows]).WithGap(Gap * 2).Pad(HomePadX, HomePadY).WithScroll(_homeScroll).WStar().HStar())
            .Stretch().Bg(palette.ContentBg);
    }

    // One project: its target, the capture folder (ellipsised at the start so the folder's own name stays, the whole path on hover), the
    // workflow and when it was last opened, and its state as a mark plus words (never colour alone); Open or Continue and Forget beside.
    private Layout.Node HomeCard(RecentProject project, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var folder = project.Folder;
        var target = project.Target.Length > 0 ? project.Target : WorkbenchOpening.NameOf(folder);
        var workflow = BuiltInWorkflows.All.FirstOrDefault(t => string.Equals(t.Id, project.Workflow, StringComparison.Ordinal))?.Title
            ?? (project.Workflow.Length > 0 ? project.Workflow : "No workflow");
        var opened = project.LastOpened == default
            ? "not opened yet"
            : $"opened {project.LastOpened.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
        var missing = project.State == RecentProjectState.Missing;
        var (mark, ink, words) = project.State switch
        {
            RecentProjectState.Finished => ("✓", palette.Success, project.Words),
            RecentProjectState.Unfinished => ("◐", palette.Warn, project.Words),
            RecentProjectState.Failed => ("✕", palette.Error, project.Words),
            RecentProjectState.Missing => ("⚠", palette.BodyText, project.Words.Length > 0 ? $"{project.Words}: {folder}" : $"Folder not found: {folder}"),
            _ => ("○", palette.DimText, project.Words.Length > 0 ? project.Words : "Not read yet"),
        };
        var line = $"{workflow} · {opened}";
        var openLabel = missing ? "Locate folder…" : project.State == RecentProjectState.Finished ? "Open" : "Continue";
        var openTip = missing ? "The folder is not there: choose where the project is now" : $"Open {target}";

        var open = Layout.Builder.Button(openLabel, Layout.ButtonKind.Standard, missing ? actions.ChooseProject : () => actions.OpenRecent(folder), GuiTheme.Theme,
            tooltip: openTip, hit: new HitResult.ButtonHit(HomeOpenHitPrefix + folder + (missing ? ":locate" : string.Empty))).WAuto();
        var forget = Layout.Builder.Button("Forget", Layout.ButtonKind.Subtle, () => actions.ForgetRecent(folder), GuiTheme.Theme,
            tooltip: "Take it off this list. The folder and its files are not touched.", hit: new HitResult.ButtonHit(HomeForgetHitPrefix + folder)).WAuto();

        var info = Layout.Builder.VStack(
                Layout.Builder.Text(target, BaseFontSize * 1.1f, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(target),
                Layout.Builder.Text(folder, BaseFontSize * 0.9f, palette.DimText, trim: TextTrim.Start).WStar().WithTooltip(folder),
                Layout.Builder.Text(line, BaseFontSize * 0.9f, palette.DimText, trim: TextTrim.End).WStar().WithTooltip(line),
                Layout.Builder.HStack(
                        Layout.Builder.Text(mark, BaseFontSize, ink, TextAlign.Center).WFixed(BaseFontSize * 1.4f),
                        Layout.Builder.Text(words, BaseFontSize * 0.9f, palette.BodyText, trim: TextTrim.End).WStar())
                    .WithGap(4f).CrossCenter().WStar().WithTooltip(words))
            .WithGap(4f).WStar();
        // A press on the words of a card does what its Open button does (a missing folder opens nothing, so its words are inert).
        if (!missing)
        {
            info = info.Clickable(new HitResult.ButtonHit(HomeOpenHitPrefix + folder + ":card"), _ => actions.OpenRecent(folder), CursorKind.Pointer);
        }

        // A narrow window puts the buttons under the words (the mockup's .narrow card), so no control is ever cut; a wide one keeps them at the right.
        var buttons = Layout.Builder.HStack(open, forget).WithGap(Gap).CrossCenter().WAuto();
        Layout.Node body = _designWidth < NarrowCardWidth
            ? Layout.Builder.VStack(info, Layout.Builder.HStack(buttons, Layout.Builder.Spacer().WStar()).WStar()).WithGap(Gap).WStar()
            : Layout.Builder.HStack(info, buttons).WithGap(Gap * 2).CrossCenter().WStar();
        // A hovered card moves toward the page's fill, away from the words' ink, so the dim lines keep their contrast on it.
        var fill = missing ? palette.ContentBg : palette.PanelBg;
        return body.Pad(Gap * 1.5f).Bg(fill).BgHover(GuiTheme.Hover(fill, palette.ContentBg)).Radius(6f).WStar();
    }
}
