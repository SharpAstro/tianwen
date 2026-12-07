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

    // Below this window width (design units) a card stacks its buttons under its words and drops its picture, as the mockup's .narrow card does.
    private const float NarrowCardWidth = 760f;

    // From this window width (design units) the cards stand in two columns, as the mockup's wide sample does.
    private const float TwoColumnWidth = 1200f;

    // The mockup's picture slot, kept at 96x64 in design units.
    private const float ThumbWidth = 96f;
    private const float ThumbHeight = 64f;

    // The first-start text is held to the mockup's 460 px column, centred.
    private const float FirstStartWidth = 460f;

    /// <summary>The hit of a card (its words) and of its buttons is this followed by the project's folder.</summary>
    internal const string HomeOpenHitPrefix = "Home:Open:";

    /// <summary>The hit of a card's Forget is this followed by the project's folder.</summary>
    internal const string HomeForgetHitPrefix = "Home:Forget:";

    /// <summary>The hit of the accent action: New project from a capture folder.</summary>
    internal const string HomeNewHit = "Home:New";

    /// <summary>The hit of the plain action: Open a project.</summary>
    internal const string HomeOpenProjectHit = "Home:OpenProject";

    /// <summary>The key of a card's picture slot is this followed by the project's folder.</summary>
    internal const string HomeThumbKeyPrefix = "Home:Thumb:";

    // The key of the leaf a missing card's dashed border is painted into.
    private const string HomeDashKeyPrefix = "Home:Dash:";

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
        // The two actions wrap under each other when there is no room, never cut.
        var buttons = Layout.Builder.WrapH(waits is not null ? fresh.Disabled(waits) : fresh, waits is not null ? open.Disabled(waits) : open).WithGap(Gap);

        Layout.Node page;
        if (projects.IsEmpty)
        {
            // Nothing to list (the first start, or the list is still being read): the title, the two actions and one line on what a
            // project is, centred in the window as the mockup's first-start sample is. The line is laid out while the list is still read
            // (in the background colour), so the centred column keeps its height and the buttons do not move under the pointer when an
            // empty list comes in.
            var column = new List<Layout.Node>
            {
                Layout.Builder.Text("Home", BaseFontSize * 1.5f, palette.BodyText, TextAlign.Center).WStar(),
                buttons.WStar(),
                Words("A project is a folder of your captured frames plus the steps that process them. Your frames are read, never written; every result is kept beside the project.",
                    // While the list is still read it may turn out to hold projects, so the line is laid out (it keeps the column's height)
                    // and drawn in the background colour (it still shows in Texts(), ScreenText() and the inspector, but is not
                    // visible): the first-start copy never flashes before a non-empty list arrives.
                    actions.HomeLoading ? palette.ContentBg : palette.DimText, FlowRoom.Home),
            };

            var width = MathF.Min(FirstStartWidth, MathF.Max(120f, _designWidth - 2f * HomePadX));
            page = Layout.Builder.VStack(
                    Layout.Builder.Spacer().HStar(),
                    Layout.Builder.HStack(
                            Layout.Builder.Spacer().WStar(),
                            Layout.Builder.VStack([.. column]).WithGap(Gap * 2).WFixed(width),
                            Layout.Builder.Spacer().WStar())
                        .WStar(),
                    Layout.Builder.Spacer().HStar())
                .Pad(HomePadX, HomePadY).WStar().HStar();
        }
        else
        {
            var rows = new List<Layout.Node>
            {
                // The title and the two actions share one row where there is room, and stand under each other when the window is narrow.
                _designWidth < NarrowCardWidth
                    ? Layout.Builder.VStack(Layout.Builder.Text("Home", BaseFontSize * 1.5f, palette.BodyText).WStar(), buttons.WStar()).WithGap(Gap).WStar()
                    : Layout.Builder.HStack(Layout.Builder.Text("Home", BaseFontSize * 1.5f, palette.BodyText).WStar(), buttons.WAuto()).WithGap(Gap).CrossCenter().WStar(),
                Layout.Builder.Text("RECENT PROJECTS", BaseFontSize * 0.8f, palette.DimText).WStar(),
            };

            var cards = projects.Select(project => HomeCard(project, actions)).ToArray();
            rows.Add(_designWidth >= TwoColumnWidth
                ? Layout.Builder.Grid(2, cards).WithGaps(Gap, Gap).WithAutoRows().WStar()
                : Layout.Builder.VStack(cards).WithGap(Gap).WStar());
            rows.Add(Words("Forget only takes a project off this list; its folder and every result stay where they are.", palette.DimText, FlowRoom.Home, BaseFontSize * 0.9f));
            page = Layout.Builder.VStack([.. rows]).WithGap(Gap * 2).Pad(HomePadX, HomePadY).WithScroll(Themed(_homeScroll)).WStar().HStar();
        }

        return Layout.Builder.VStack(TopBar(state, actions).WStar().HFixed(TopBarHeight), page)
            .Stretch().Bg(palette.ContentBg);
    }

    // One project: the picture of its last result, its target, the capture folder (ellipsised at the start so the folder's own name stays,
    // the whole path on hover), the workflow and when it was last opened, and its state as a mark plus words (never colour alone);
    // Open or Continue and Forget beside. A missing folder is a card with a dashed border.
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

        var open = Layout.Builder.Button(openLabel, Layout.ButtonKind.Standard, missing ? () => actions.LocateRecent(folder) : () => actions.OpenRecent(folder), GuiTheme.Theme,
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

        var buttons = Layout.Builder.HStack(open, forget).WithGap(Gap).CrossCenter().WAuto();
        Layout.Node body = _designWidth < NarrowCardWidth
            // A narrow window puts the buttons under the words and drops the picture (the mockup's .narrow card), so no control is ever cut.
            ? Layout.Builder.VStack(info, Layout.Builder.HStack(buttons, Layout.Builder.Spacer().WStar()).WStar()).WithGap(Gap).WStar()
            : Layout.Builder.HStack(Thumb(folder, missing, actions), info, buttons).WithGap(Gap * 1.4f).CrossCenter().WStar();

        var fill = missing ? palette.ContentBg : palette.PanelBg;
        // A hovered card moves toward the page's fill, away from the words' ink, so the dim lines keep their contrast on it.
        var hover = GuiTheme.Hover(fill, palette.ContentBg);
        if (missing)
        {
            // The dashes are painted into a leaf under the body (DrawHomeFill), so the body carries no fill of its own.
            return Layout.Builder.Overlay(Layout.Builder.Fill(key: HomeDashKeyPrefix + folder).WStar().HStar(), body.Pad(Gap * 1.5f))
                .Bg(fill).BgHover(hover).Radius(6f).WStar();
        }

        return body.Pad(Gap * 1.5f).Bg(fill).BgHover(hover).Border(palette.Separator, 1f, 6f).WStar();
    }

    // The 96x64 slot: the picture of the project's last result, painted into the leaf by DrawHomeFill, or a frame with the words in it.
    private Layout.Node Thumb(string folder, bool missing, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var slot = Layout.Builder.Fill(key: HomeThumbKeyPrefix + folder).WStar().HStar();
        Layout.Node node = !missing && actions.HomePictureOf(folder) is not null
            ? slot
            : Layout.Builder.Overlay(slot, Layout.Builder.Text("no preview", BaseFontSize * 0.85f, palette.DimText,
                TextAlign.Center, TextAlign.Center, trim: TextTrim.End).WStar().HStar().WithTooltip("This project has no result to show yet"));
        return node.WFixed(ThumbWidth).HFixed(ThumbHeight).Bg(palette.ContentBg).Border(palette.Separator, 1f, 4f);
    }

    // Paints the Home screen's own leaves: a card's picture, and the dashed border of a missing card.
    private void DrawHomeFill(Layout.Content.Fill fill, RectF32 rect, WorkbenchActions actions)
    {
        var key = fill.Key ?? string.Empty;
        if (key.StartsWith(HomeThumbKeyPrefix, StringComparison.Ordinal))
        {
            var folder = key[HomeThumbKeyPrefix.Length..];
            if (actions.HomePictureOf(folder) is { } picture)
            {
                _viewer.DrawRaster(folder, picture, rect);
            }
        }
        else if (key.StartsWith(HomeDashKeyPrefix, StringComparison.Ordinal))
        {
            var color = GuiTheme.Palette.SeparatorStrong;
            var thick = (int)MathF.Max(1f, MathF.Round(DpiScale));
            var step = (6f + 4f) * DpiScale;
            var dash = 6f * DpiScale;
            for (var x = rect.X; x < rect.X + rect.Width; x += step)
            {
                var run = (int)MathF.Max(1f, MathF.Min(dash, rect.X + rect.Width - x));
                FillRect((int)x, (int)rect.Y, run, thick, color);
                FillRect((int)x, (int)(rect.Y + rect.Height) - thick, run, thick, color);
            }

            for (var y = rect.Y; y < rect.Y + rect.Height; y += step)
            {
                var run = (int)MathF.Max(1f, MathF.Min(dash, rect.Y + rect.Height - y));
                FillRect((int)rect.X, (int)y, thick, run, color);
                FillRect((int)(rect.X + rect.Width) - thick, (int)y, thick, run, color);
            }
        }
    }
}
