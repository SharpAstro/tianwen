using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// The two pages of New project as the owner's mockups draw them (docs/designs/workbench/Import.dc.html and Workflow.dc.html):
// what is in the capture folder, then which workflow to start from. Each is one layout tree built from what WorkbenchImport says,
// which the actions set from the Lib routines' answers; nothing here asks the disk or a routine.
public sealed partial class WorkbenchScreen<TSurface>
{
    private const float StripHeight = 56f;
    private const float FooterHeight = 64f;
    private const float GroupsWidth = 300f;
    private const float PreviewWidth = 460f;
    private const float TreeRowHeight = 26f;
    private const float TreeIndent = 18f;

    /// <summary>The hit of a file's kind dropdown is this followed by the file's place.</summary>
    internal const string KindHitPrefix = "Kind:";

    private readonly ListScrollController _groupScroll = new();
    private readonly ListScrollController _fileScroll = new();
    private readonly ListScrollController _workflowScroll = new();
    private readonly ListScrollController _previewScroll = new();
    private readonly Dictionary<string, DropdownMenuState<string>> _kindMenus = new(StringComparer.Ordinal);
    private string? _openKindMenu;

    // The file table's columns in the order they are given up when the window is narrow: the sensor temperature first, the file's name and
    // its kind never. Each is (key, column, the narrowest it is worth showing at); a star column's width is its minimum.
    private static readonly (string Key, Layout.TableColumn Column, float Min)[] FileColumnSet =
    [
        ("file", new("File", Layout.Sizing.Star(2f), TextAlign.Near), 190f),
        ("kind", new("Is", Layout.Sizing.Fixed(124f), TextAlign.Near), 124f),
        ("why", new("Because", Layout.Sizing.Star(3f), TextAlign.Near), 170f),
        ("exposure", new("Exposure", Layout.Sizing.Fixed(104f), TextAlign.Far), 104f),
        ("filter", new("Filter", Layout.Sizing.Fixed(132f), TextAlign.Near), 132f),
        ("sensor", new("Sensor", Layout.Sizing.Fixed(88f), TextAlign.Far), 88f),
        ("night", new("Night", Layout.Sizing.Fixed(104f), TextAlign.Near), 104f),
    ];

    // The order the columns are given up in when the window is narrow (the mockup's order has Night last, so this is not the table's).
    private static readonly string[] FileColumnDropOrder = ["night", "sensor", "filter", "exposure"];

    // The width of the window in design units, from the last Render: the columns that fit are shown, the rest are left to the hover of
    // the row's Because column, so a narrow window never cuts a title to an ellipsis.
    private float _designWidth = float.PositiveInfinity;

    // The space between the file table's columns: wide enough that a right-aligned Exposure never touches the Filter title beside it.
    private const float FileTableGap = Gap * 2f;

    private ImmutableArray<(string Key, Layout.TableColumn Column)> FileColumnsFor()
    {
        // The files' own area: the window less the groups column, the page's padding and the scroll bar.
        var room = _designWidth - GroupsWidth - (Gap * 5) - 16f;
        var keep = FileColumnSet.ToList();
        foreach (var drop in FileColumnDropOrder)
        {
            if (keep.Count <= 3 || keep.Sum(static c => c.Min) + ((keep.Count - 1) * FileTableGap) <= room)
            {
                break;
            }

            keep.RemoveAll(c => c.Key == drop);
        }

        return [.. keep.Select(static c => (c.Key, c.Column))];
    }

    // The pages of New project: a title bar, the three-step strip, one reserved line for a refusal, the page and its footer.
    private Layout.Node BuildNewProject(WorkbenchState state, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var import = state.Import;
        var onWorkflow = state.Stage == WorkbenchStage.Workflow;
        return Layout.Builder.VStack(
                Layout.Builder.HStack(
                        Layout.Builder.Text("New project", BaseFontSize, palette.BodyText).WAuto())
                    .WithGap(Gap * 1.5f).CrossCenter().Pad(Gap * 1.5f, 0f).Bg(palette.HeaderBg).WStar().HFixed(TopBarHeight),
                Strip(import, onWorkflow).WStar().HFixed(StripHeight),
                (onWorkflow ? WorkflowPage(import, actions) : ImportPage(import, actions)).WStar().HStar(),
                (onWorkflow ? WorkflowFooter(import, actions) : ImportFooter(import, actions)).WStar().HFixed(FooterHeight))
            .Stretch().Bg(palette.ContentBg);
    }

    // 1 What is in the folder > 2 Choose a workflow > 3 Workbench, with a tick for a step that is done and the folder at the right.
    private Layout.Node Strip(WorkbenchImport? import, bool onWorkflow)
    {
        var palette = GuiTheme.Palette;
        Layout.Node Item(int number, string title, int at)
        {
            var current = number == at;
            var done = number < at;
            Layout.Node mark = done
                ? Layout.Builder.Text("✓", BaseFontSize, palette.Success, TextAlign.Center, TextAlign.Center).WFixed(22f).HFixed(22f)
                : Layout.Builder.Text(number.ToString(CultureInfo.InvariantCulture), BaseFontSize * 0.9f,
                        current ? GuiTheme.GoButtonInk : palette.DimText, TextAlign.Center, TextAlign.Center)
                    .WFixed(22f).HFixed(22f).Bg(current ? GuiTheme.GoButtonBg : palette.ControlFill).Radius(11f);
            return Layout.Builder.HStack(mark, Layout.Builder.Text(title, BaseFontSize, current || done ? palette.BodyText : palette.DimText).WAuto())
                .WithGap(Gap).CrossCenter().WAuto();
        }

        var at = onWorkflow ? 2 : 1;
        var folder = import?.Folder ?? string.Empty;
        // Page 1 repeats the folder at the right; page 2 has nothing there (the mockup), so the strip ends with the last step.
        Layout.Node end = onWorkflow
            ? Layout.Builder.Spacer().WStar().HStar()
            : Layout.Builder.Text(folder, BaseFontSize * 0.9f, palette.DimText, TextAlign.Far, trim: TextTrim.Start).WStar().HStar().WithTooltip(folder);
        return Layout.Builder.HStack(
                Item(1, "What is in the folder", at),
                Layout.Builder.Text("›", BaseFontSize, palette.DimText).WAuto(),
                Item(2, "Choose a workflow", at),
                Layout.Builder.Text("›", BaseFontSize, palette.DimText).WAuto(),
                Item(3, "Workbench", at),
                end)
            .WithGap(Gap * 3).CrossCenter().Pad(Gap * 3, 0f).Bg(palette.PanelBg);
    }

    // ---- Import ----

    private Layout.Node ImportPage(WorkbenchImport? import, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        if (import is null || import.Capture is null)
        {
            _kindMenus.Clear();
            var words = import is { Refusal: not null } ? string.Empty : ReadingWords(import);
            return Layout.Builder.Text(words, BaseFontSize, palette.DimText, TextAlign.Center, TextAlign.Center).WStar().HStar().Pad(Gap * 2);
        }

        return Layout.Builder.HStack(Groups(import, actions).WFixed(GroupsWidth).HStar(), Files(import, actions).WStar().HStar())
            .WStar().HStar();
    }

    // The inventory's progress line: how many file headers are read of how many, and that no pixel is read.
    internal static string ReadingWords(WorkbenchImport? import)
        => import is { HeaderProgress: { Total: > 0 } progress }
            ? $"Reading the folder: {progress.Read} of {progress.Total} file headers read. Only the FITS cards and the folder names are read, no pixels."
            : "Reading the folder: counting its FITS files. Only the FITS cards and the folder names are read, no pixels.";

    // The name a group is listed by: the object for a lights group (several objects in one folder are several groups), else its title.
    internal static string GroupName(DetectedGroup group)
        => group.Kind == DetectedGroupKind.Lights && group.ObjectName.Length > 0 ? group.ObjectName : group.Title;

    // What sets the group apart, without the object a lights group is named by; a lights group says it is lights there.
    internal static string GroupDetail(DetectedGroup group)
    {
        if (group.Kind != DetectedGroupKind.Lights)
        {
            return group.Detail.Length > 0 ? group.Detail : DetailOf(group);
        }

        var rest = group.ObjectName.Length > 0 && group.Detail.StartsWith(group.ObjectName, StringComparison.Ordinal)
            ? group.Detail[group.ObjectName.Length..].TrimStart(' ', '·', ',')
            : group.Detail;
        return rest.Length > 0 ? $"{group.Title} · {rest}" : group.Title;
    }

    private static string MarkOf(DetectedGroupKind kind) => kind switch
    {
        DetectedGroupKind.NeedsALook => "⚠",
        DetectedGroupKind.CometTrack => "◆",
        DetectedGroupKind.NotStacked => "–",
        _ => "✓",
    };

    // The mark keeps its colour on the selected row too: the row is tinted, never filled with a colour of its own (SelectableRow).
    private static RGBAColor32 MarkInk(DetectedGroupKind kind)
    {
        var palette = GuiTheme.Palette;
        return kind switch
        {
            DetectedGroupKind.NeedsALook => palette.Warn,
            DetectedGroupKind.CometTrack => palette.Info,
            DetectedGroupKind.NotStacked => palette.DimText,
            _ => palette.Success,
        };
    }

    // A group the Lib gave no detail line is still given one, so every row is as tall as the others.
    private static string DetailOf(DetectedGroup group) => group.Kind switch
    {
        DetectedGroupKind.CometTrack => group.Files.Length > 0 ? System.IO.Path.GetFileName(group.Files[0].FullPath) : "the comet's track",
        DetectedGroupKind.NeedsALook => "frames to check before stacking",
        DetectedGroupKind.NotStacked => "left out of the stack",
        _ => string.Empty,
    };

    // One sentence a file that needs a look is named in, from the detection's own facts: the kind it could be, and the dark it lacks.
    internal static string NeedsALookReason(DetectedFile file)
    {
        var name = System.IO.Path.GetFileName(file.Place);
        var parts = new List<string>();
        if (file.KindUnknown)
        {
            parts.Add($"{name} has no IMAGETYP card and no folder name: kind unknown.");
        }
        else if (file.Unsure)
        {
            parts.Add($"{name} has no IMAGETYP card and could be {Article(WorkbenchActions.KindLabel(file.Kind))}.");
        }

        if (file.Note is { } note)
        {
            parts.Add($"{name} is a light with {note}.");
        }

        return string.Join(' ', parts);
    }

    // The callout's text: files grouped by the reason they need a look, with a count, and a file named only where it is alone with its reason
    // (the mockup's "One has no IMAGETYP card ..."), so 40 lights without a dark are one sentence and not forty. The per-file sentences are the hover.
    internal static string NeedsALookSummary(IEnumerable<DetectedFile> files)
    {
        var sentences = new List<string>();
        var unknown = files.Count(static f => f.KindUnknown);
        if (unknown > 0)
        {
            sentences.Add(unknown == 1
                ? $"{System.IO.Path.GetFileName(files.First(static f => f.KindUnknown).Place)} has no IMAGETYP card and no folder name: kind unknown."
                : $"{unknown} files have no IMAGETYP card and no folder name: kind unknown.");
        }

        foreach (var byKind in files.Where(static f => f.Unsure && !f.KindUnknown).GroupBy(static f => WorkbenchActions.KindLabel(f.Kind)))
        {
            var count = byKind.Count();
            sentences.Add(count == 1
                ? $"{System.IO.Path.GetFileName(byKind.First().Place)} has no IMAGETYP card and could be {Article(byKind.Key)}."
                : $"{count} files have no IMAGETYP card and could be {Article(byKind.Key)}.");
        }

        foreach (var byNote in files.Where(static f => f.Note is not null).GroupBy(static f => f.Note!))
        {
            var count = byNote.Count();
            sentences.Add(count == 1
                ? $"{System.IO.Path.GetFileName(byNote.First().Place)} is a light with {byNote.Key}."
                : $"{count} lights have {byNote.Key}.");
        }

        return string.Join(' ', sentences);
    }

    private static string Article(string kind) => kind.Length > 0 && "AEIOU".Contains(char.ToUpperInvariant(kind[0])) ? "an " + kind.ToLowerInvariant() : "a " + kind.ToLowerInvariant();

    // The groups found, one row each (mark, name, detail, count), and what needs a look said once under them.
    private Layout.Node Groups(WorkbenchImport import, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var capture = import.Capture!;
        var rows = new List<Layout.Node>
        {
            Layout.Builder.Text("FOUND", BaseFontSize * 0.8f, palette.DimText).WStar().Pad(Gap, 0f),
            InventoryLine(import),
        };
        for (var i = 0; i < capture.Groups.Length; i++)
        {
            var group = capture.Groups[i];
            var selected = i == import.SelectedGroup;
            var ink = palette.BodyText;
            var dim = palette.DimText;
            var at = i;
            // Mark, name and count share one row (one middle); the detail is a line of its own under the name, always there.
            var detail = GroupDetail(group);
            var name = GroupName(group);
            rows.Add(SelectableRow(Layout.Builder.VStack(
                    Layout.Builder.HStack(
                            Layout.Builder.Text(MarkOf(group.Kind), BaseFontSize, MarkInk(group.Kind), TextAlign.Center).WFixed(18f),
                            Layout.Builder.Text(name, BaseFontSize, ink, trim: TextTrim.End).WStar(),
                            Layout.Builder.Text(group.Files.Length.ToString(CultureInfo.InvariantCulture), BaseFontSize, dim, TextAlign.Far).WAuto())
                        .WithGap(Gap).CrossCenter().WStar(),
                    Layout.Builder.HStack(
                            Layout.Builder.Spacer().WFixed(18f),
                            Layout.Builder.Text(detail, BaseFontSize * 0.85f, dim, trim: TextTrim.End).WStar().WithTooltip(detail))
                        .WithGap(Gap).WStar())
                .Pad(Gap, Gap / 2).WStar(), selected, palette.PanelBg)
                .WithTooltip($"{name} · {detail}")
                .Clickable(new HitResult.ButtonHit($"Group:{i}"), _ => actions.SelectGroup(at), CursorKind.Pointer));
        }

        if (capture.Notes.Length > 0 || import.NeedsALook > 0)
        {
            rows.Add(Layout.Builder.Spacer().HFixed(Gap));
        }

        if (import.NeedsALook > 0)
        {
            var files = capture.Groups.First(static g => g.Kind == DetectedGroupKind.NeedsALook).Files;
            var reasons = NeedsALookSummary(files);
            var perFile = files.Select(NeedsALookReason).Where(static r => r.Length > 0).ToList();
            var everyFile = string.Join('\n', perFile.Take(15)) + (perFile.Count > 15 ? $"\nand {perFile.Count - 15} more" : string.Empty);

            rows.Add(Layout.Builder.VStack(
                    Layout.Builder.Text($"⚠ {import.NeedsALook} {(import.NeedsALook == 1 ? "file needs" : "files need")} a look", BaseFontSize, palette.Warn).WStar(),
                    Words(reasons, palette.DimText, FlowRoom.Groups))
                .WithGap(4f).Pad(Gap).Bg(palette.RaisedBg).Radius(6f).WStar().WithTooltip(everyFile.Length > 0 ? everyFile : reasons));
            // A file whose kind the cards and the folder leave open is read from its pixels only if the person asks.
            if (import.KindUnknown > 0 && !import.PixelsAsked)
            {
                var unknown = import.KindUnknown;
                var ask = Layout.Builder.Button(unknown == 1 ? "Read the pixels of the 1 unknown file" : $"Read the pixels of the {unknown} unknown files",
                    Layout.ButtonKind.Standard, actions.ReadPixelsOfUnknown, GuiTheme.Theme,
                    tooltip: "Guess their kind from the pixels (an even field is a flat, near black a dark or bias); a guess is marked with a ?, and your own answer stands over it").WStar();
                rows.Add(import.Detecting ? ask.Disabled("The folder is being read") : ask);
            }
        }

        foreach (var note in capture.Notes)
        {
            rows.Add(Words(note, palette.DimText, FlowRoom.Groups).Pad(Gap, 0f));
        }

        return Layout.Builder.VStack([.. rows]).WithGap(4f).Pad(Gap * 1.5f, Gap * 2).Bg(palette.PanelBg).WithScroll(Themed(_groupScroll));
    }

    // The inventory line over the groups: how many headers were read, of how many objects, and that no pixel was read.
    private Layout.Node InventoryLine(WorkbenchImport import)
    {
        var (read, total) = import.HeaderProgress;
        var objects = import.Objects;
        var parts = new List<string> { $"Read {(import.Detecting ? read : total)} of {total} file headers" };
        if (!import.Detecting)
        {
            parts.Add(objects == 1 ? "1 object" : $"{objects} objects");
        }

        if (!import.PixelsAsked)
        {
            parts.Add("no pixels read");
        }

        var line = string.Join(" · ", parts);
        return Words(line, GuiTheme.Palette.DimText, FlowRoom.Groups).Pad(Gap, 0f);
    }

    // The chosen group's files as a table: the engine lays out the header and the rows from the same columns, so a title stays over its values.
    private Layout.Node Files(WorkbenchImport import, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var group = import.Group;
        if (group is null)
        {
            return Layout.Builder.Text("This folder holds no frames.", BaseFontSize, palette.DimText, TextAlign.Center, TextAlign.Center).WStar().HStar();
        }

        // The mockup's heading row: the group's name, what sets it apart, and at the right the hint about how the kinds were found.
        const string hint = "Read from the FITS cards and the folder names; lights are graded later, in the workbench";
        var groupDetail = GroupDetail(group);
        var heading = Layout.Builder.HStack(
                Layout.Builder.Text(GroupName(group), BaseFontSize * 1.15f, palette.BodyText).WAuto(),
                Layout.Builder.Text(groupDetail, BaseFontSize, palette.DimText, trim: TextTrim.End).WStar(2f).WithTooltip(groupDetail),
                Layout.Builder.Text(hint, BaseFontSize * 0.85f, palette.DimText, TextAlign.Far, trim: TextTrim.End).WStar().WithTooltip(hint))
            .WithGap(Gap * 1.5f).CrossCenter().Pad(Gap * 2.5f, 0f).WStar().HFixed(TopBarHeight);

        var style = new Layout.TableStyle(palette.PanelBg, palette.DimText, GuiTheme.Hover(palette.PanelBg), palette.Accent) { Gap = FileTableGap };
        var rowHeight = GuiTheme.Metrics.ButtonHeight + Gap;
        var columns = FileColumnsFor();
        var span = columns.Select(static c => c.Column).ToArray();
        var rows = new List<Layout.Node>
        {
            Layout.Builder.TableHeader(span, null, null, in style, BaseFontSize * 0.85f, "Files:").WStar().HFixed(rowHeight),
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in group.Files)
        {
            seen.Add(file.Place);
            var cells = FileCells(file, actions);
            rows.Add(Layout.Builder.TableRow(span, [.. columns.Select(c => cells[c.Key])], in style)
                .WStar().HFixed(rowHeight).Bg(palette.ContentBg));
        }

        // A menu of a file this page no longer shows is forgotten, so the dictionary is as long as the table, not as the session.
        foreach (var stale in _kindMenus.Keys.Where(key => !seen.Contains(key)).ToList())
        {
            _kindMenus.Remove(stale);
        }

        return Layout.Builder.VStack(
                heading,
                Layout.Builder.VStack([.. rows]).WithGap(1f).WStar().WithScroll(Themed(_fileScroll)).HStar())
            .WStar().HStar().Bg(palette.ContentBg);
    }

    private static string Seconds(double seconds)
        => seconds > 0 ? CaptureWords.Seconds(seconds) : "—";

    // The grade is the Lib's verdict in a word, never a share: good, or the cause that holds it down (LightGrading.Verdict). A frame
    // the Lib could not grade is said not to be graded. Shown by the frame group panel; the import does not grade.
    private static string GradeWords(DetectedGrade grade)
        => grade.Causes != GradeCause.None
            ? string.Join(", ", new[]
            {
                (grade.Causes & GradeCause.Cloud) != 0 ? "maybe cloud" : null,
                (grade.Causes & GradeCause.Sunrise) != 0 ? "sunrise" : null,
                (grade.Causes & GradeCause.Sunset) != 0 ? "sunset" : null,
            }.OfType<string>())
            : grade.Share > 0f ? "good" : "not graded";

    // The Because cell: the Lib's reason; a light with no dark reads "IMAGETYP = Light, but no dark at −2 °C", in its own group and under Needs a look.
    internal static string BecauseWords(DetectedFile file)
        => file.Note is { } note ? $"{file.Why}, but {note}" : file.Why;

    private Dictionary<string, Layout.Node> FileCells(DetectedFile file, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        Layout.Node Cell(string text, RGBAColor32 ink, TextAlign align = TextAlign.Near, string? tooltip = null)
            => Layout.Builder.Text(text, BaseFontSize, ink, align, trim: align == TextAlign.Near ? TextTrim.End : TextTrim.Start).WithTooltip(tooltip ?? text);

        var why = BecauseWords(file);
        return new Dictionary<string, Layout.Node>
        {
            // The bare file name; the place (its folder inside the capture) is in the hover.
            ["file"] = Layout.Builder.Text(System.IO.Path.GetFileName(file.Place), BaseFontSize, palette.BodyText, trim: TextTrim.Middle).WithTooltip(file.Place),
            ["kind"] = KindCell(file, actions.Reassign),
            ["why"] = Cell(why, file.Note is not null ? palette.Warn : palette.DimText),
            ["exposure"] = Cell(Seconds(file.ExposureSeconds), palette.BodyText, TextAlign.Far),
            ["filter"] = Cell(file.Filter.Length > 0 ? file.Filter : "—", palette.BodyText),
            ["sensor"] = Cell(float.IsFinite(file.SensorTemperatureC) ? CaptureWords.Temperature(file.SensorTemperatureC) : "—", palette.BodyText, TextAlign.Far),
            ["night"] = Cell(file.Night is { } night ? night.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "—", palette.BodyText),
        };
    }

    // What the file is taken for, as a dropdown of the kinds a stack takes. The label is the Lib's answer (the kind the detection
    // now gives it, after any reassignment), and a guess carries a question mark, so colour is not the only mark of an unsure kind.
    private Layout.Node KindCell(DetectedFile file, Action<string, TianWen.Lib.Imaging.FrameType?> reassign, bool compact = false)
    {
        var palette = GuiTheme.Palette;
        if (file.IsCometTrack)
        {
            return Layout.Builder.Text("Comet track", BaseFontSize, palette.Info).WithTooltip(file.Why);
        }

        if (!_kindMenus.TryGetValue(file.Place, out var menu))
        {
            menu = new DropdownMenuState<string>();
            _kindMenus[file.Place] = menu;
        }

        var place = file.Place;
        menu.Items = [.. WorkbenchActions.KindChoices.Select(static choice => DropdownItem.Text(choice.Label))];
        menu.OnSelect = item =>
        {
            var chosen = WorkbenchActions.KindChoices.FirstOrDefault(choice => choice.Label == item.Value);
            reassign(place, chosen.Kind);
        };
        var label = (file.KindUnknown ? "Unknown" : WorkbenchActions.KindLabel(file.Kind) + (file.Unsure ? "?" : string.Empty)) + (file.Reassigned ? " ✎" : string.Empty);
        var tooltip = file.Reassigned ? $"{file.Why}. Press to change it, or to take your answer back." : $"{file.Why}. Press to change it.";
        // The box is as tall as a control with the row's breathing room above and below, and ends in the small chevron at the text's
        // size (the engine's own box ends in a filled caret); a press toggles the menu as the engine's box does.
        // The text stays the ink; only the box's border says look here (a guess or a light with no dark), and the label's "?" says it too.
        if (compact)
        {
            // The workbench's file list: the kind as dim text, as the mockup draws it; a press opens the same menu.
            return Layout.Builder.Text(label, BaseFontSize * 0.9f, file.NeedsALook ? palette.Warn : palette.DimText, trim: TextTrim.End)
                .WithTooltip(tooltip).WStar().HStar()
                .Clickable(new HitResult.ButtonHit(KindHitPrefix + place), _ => menu.Popover.Toggle(), CursorKind.Pointer);
        }

        var box = MenuBox(label, palette.BodyText, menu, KindHitPrefix + place, tooltip, border: file.NeedsALook ? palette.Warn : null);
        return Layout.Builder.VStack(Layout.Builder.Spacer().HStar(), box, Layout.Builder.Spacer().HStar()).WStar().HStar();
    }

    // The menu of the file whose kind box is open, over everything, hung under its box where this frame arranged it. One is open at a
    // time: pressing another box closes the one before it.
    private void RenderKindMenu(ImmutableArray<Layout.ArrangedNode<float>> arranged, float width, float height)
    {
        var open = _kindMenus.Where(static pair => pair.Value.IsOpen).Select(static pair => pair.Key).ToList();
        if (_openKindMenu is { } before && open.Count > 1 && open.Contains(before))
        {
            _kindMenus[before].Close();
            open.Remove(before);
        }

        _openKindMenu = open.FirstOrDefault();
        if (_openKindMenu is not { } place)
        {
            return;
        }

        var menu = _kindMenus[place];
        var box = arranged.FirstOrDefault(a => a.Node.Hit is HitResult.ButtonHit hit && hit.Action == KindHitPrefix + place);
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

    // A refusal shows in the footer beside the buttons, in the room of the sentence it replaces, wrapped and never cut: it takes no
    // band of its own, so the page does not move when one comes or goes (the mockup's strip has nothing under it).
    private Layout.Node FooterNote(string? refusal, Layout.Node usual)
        => refusal is null ? usual : Words(refusal, GuiTheme.Palette.Error, FlowRoom.Footer, BaseFontSize * 0.9f).WithTooltip(refusal);

    private Layout.Node ImportFooter(WorkbenchImport? import, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var folder = import is null ? string.Empty : TianWen.Lib.Imaging.Workbench.WorkbenchProjects.WorkdirOf(import.Folder);
        var words = $"The project and every result are kept in {folder}; your frames are read, never written.";
        var waits = import switch
        {
            null => "There is no folder on show",
            { Detecting: true } => import.HeaderProgress.Total > 0
                ? $"The folder is being read: {import.HeaderProgress.Read} of {import.HeaderProgress.Total} file headers"
                : "The folder is being read",
            { Reassigning: true } => "Your answer is being saved",
            { Workflows.IsDefaultOrEmpty: true } => "The folder has not been read yet",
            _ => null,
        };
        var next = Layout.Builder.Button("Choose a workflow ›", Layout.ButtonKind.Accent, actions.ChooseAWorkflow, GuiTheme.Theme,
            tooltip: waits ?? "Go on to the workflows that fit these frames").WAuto().WithShortcut(InputKey.Enter);
        var cancel = Layout.Builder.Button("Cancel", Layout.ButtonKind.Standard, actions.CancelImport, GuiTheme.Theme,
            tooltip: "Leave New project; the project this created is taken back").WAuto();
        return Layout.Builder.HStack(
                FooterNote(import?.Refusal, Layout.Builder.Text(words, BaseFontSize * 0.9f, palette.DimText, trim: TextTrim.Middle).WStar().HStar().WithTooltip(words)),
                cancel,
                waits is not null ? next.Disabled(waits) : next)
            .WithGap(Gap * 1.5f).CrossCenter().Pad(Gap * 3, 0f).Bg(palette.PanelBg);
    }

    // ---- Workflow ----

    private static string StepsWords(WorkflowChoice choice)
        => choice.StepCount == 1 ? "1 step" : $"{choice.StepCount} steps";

    private Layout.Node WorkflowPage(WorkbenchImport? import, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        if (import is null)
        {
            return Layout.Builder.Text(string.Empty, BaseFontSize, palette.DimText).WStar().HStar();
        }

        var cards = new List<Layout.Node> { Layout.Builder.Text("FITS THESE FRAMES", BaseFontSize * 0.8f, palette.DimText).WStar() };
        var fitting = import.Workflows.Where(static w => w.Answer.Fit.Fits && w.Id != BuiltInWorkflows.Empty).ToList();
        if (fitting.Count == 0)
        {
            cards.Add(Words("None of the workflows with steps fits these frames; the reasons are below. Start from an empty one and add the steps you want.", palette.DimText, FlowRoom.Cards));
        }

        foreach (var choice in fitting)
        {
            cards.Add(Card(choice, import.ChosenWorkflow == choice.Id, actions));
        }

        var rest = import.Workflows.Where(static w => !w.Answer.Fit.Fits).ToList();
        if (rest.Count > 0)
        {
            cards.Add(Layout.Builder.Text("DOES NOT FIT", BaseFontSize * 0.8f, palette.DimText).WStar().Pad(0f, Gap));
            foreach (var choice in rest)
            {
                // The mockup draws these at opacity .55; a blended ink would fall under 4.5:1, so the card is dimmed by role instead:
                // the title in the dim ink too, no hover and no pointer (the card cannot be chosen).
                cards.Add(Layout.Builder.VStack(
                        Layout.Builder.Text(choice.Answer.Template.Title, BaseFontSize, palette.DimText, trim: TextTrim.End).WStar()
                            .WithTooltip(choice.Answer.Template.Title),
                        Words(choice.Answer.Fit.Why, palette.DimText, FlowRoom.Cards))
                    .WithGap(4f).Pad(Gap * 1.5f).Bg(palette.PanelBg).Radius(6f).WStar());
            }
        }

        cards.Add(EmptyWorkflowButton(import, actions));

        return Layout.Builder.HStack(
                Layout.Builder.VStack([.. cards]).WithGap(Gap * 1.25f).Pad(Gap * 3, Gap * 2.5f).WithScroll(Themed(_workflowScroll)).WStar().HStar(),
                Preview(import).WFixed(PreviewWidth).HStar())
            .WStar().HStar();
    }

    // "Start from an empty workflow": a standard button under the Does-not-fit list, left-aligned (the mockup's align-self:flex-start).
    private Layout.Node EmptyWorkflowButton(WorkbenchImport import, WorkbenchActions actions)
    {
        var empty = Layout.Builder.Button("Start from an empty workflow", Layout.ButtonKind.Standard, () => actions.UseWorkflow(BuiltInWorkflows.Empty),
            GuiTheme.Theme, tooltip: "Make the project with no steps; add them in the workbench").WAuto();
        return Layout.Builder.HStack(import.Applying ? empty.Disabled("The workflow is being written") : empty, Layout.Builder.Spacer().WStar())
            .WStar().Pad(0f, Gap);
    }

    // A workflow that fits: its name, how many steps, and why in one line. A press selects it, a double-click uses it.
    private Layout.Node Card(WorkflowChoice choice, bool selected, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var fill = selected ? palette.Selection : palette.PanelBg;
        var ink = selected ? palette.SelectionText : palette.BodyText;
        var dim = selected ? palette.SelectionText : palette.DimText;
        var id = choice.Id;
        var title = choice.Answer.Template.Title;
        return Layout.Builder.VStack(
                Layout.Builder.HStack(
                        Layout.Builder.Text(title, BaseFontSize * 1.1f, ink, trim: TextTrim.End).WStar().WithTooltip(title),
                        Layout.Builder.Text(StepsWords(choice), BaseFontSize * 0.9f, dim).WAuto())
                    .WithGap(Gap).CrossCenter().WStar(),
                Words(choice.Answer.Fit.Why, dim, FlowRoom.Cards))
            .WithGap(4f).Pad(Gap * 1.5f).Bg(fill).BgHover(GuiTheme.Hover(fill)).Radius(6f).WStar()
            .WithTooltip($"{title}: {choice.Answer.Template.Summary}")
            .Border(selected ? palette.Accent : fill, 2f, 6f)
            .Clickable(new HitResult.ButtonHit($"Workflow:{id}"), _ => actions.ChooseWorkflow(id), CursorKind.Pointer)
            .DoubleClickable(_ => actions.UseWorkflow(id));
    }

    // The chosen workflow as the tree it becomes. A split's branches are indented one level, a join comes back out.
    private Layout.Node Preview(WorkbenchImport import)
    {
        var palette = GuiTheme.Palette;
        var chosen = import.Workflows.FirstOrDefault(w => w.Id == import.ChosenWorkflow);
        var rows = new List<Layout.Node> { Layout.Builder.Text("WHAT IT WILL DO", BaseFontSize * 0.8f, palette.DimText).WStar() };
        if (chosen is null)
        {
            rows.Add(Words("Choose a workflow to see its steps.", palette.DimText, FlowRoom.Preview));
        }
        else
        {
            var title = chosen.Answer.Template.Title;
            rows.Add(Layout.Builder.Text(title, BaseFontSize * 1.15f, palette.BodyText, trim: TextTrim.End).WStar().WithTooltip(title));
            var steps = chosen.Tree.Where(static row => row.Kind is not (WorkflowRowKind.Source or WorkflowRowKind.Image)).ToList();
            if (steps.Count == 0)
            {
                rows.Add(Words("No steps: add them in the workbench.", palette.DimText, FlowRoom.Preview));
            }

            foreach (var row in steps)
            {
                var note = row.Note;
                var full = note.Length > 0 ? $"{row.Label}: {note}" : row.Label;
                rows.Add(Layout.Builder.HStack(
                        Layout.Builder.Spacer().WFixed(row.Depth * TreeIndent).HStar(),
                        Layout.Builder.Text(row.Kind == WorkflowRowKind.Branch ? WorkflowMarks.Branch : row.Kind == WorkflowRowKind.Split ? WorkflowMarks.Split : row.Kind == WorkflowRowKind.Join ? WorkflowMarks.Join : WorkflowMarks.Step, BaseFontSize, palette.DimText).WFixed(14f),
                        Layout.Builder.Text(row.Label, BaseFontSize, palette.BodyText, trim: TextTrim.End).WStar(2f),
                        Layout.Builder.Text(note, BaseFontSize * 0.85f, palette.DimText, TextAlign.Far, trim: TextTrim.End).WStar())
                    .WithGap(Gap).CrossCenter().WStar().HFixed(TreeRowHeight).WithTooltip(full));
            }

            // What the workflow goes without on this computer, and what each step needs: known before the project is made.
            foreach (var without in chosen.LeftOut)
            {
                rows.Add(Words(without, palette.BodyText, FlowRoom.Preview));
            }

            rows.Add(Words("Every step can be changed, switched off or removed in the workbench, and steps added anywhere.", palette.DimText, FlowRoom.Preview));
        }

        return Layout.Builder.VStack([.. rows]).WithGap(Gap).Pad(Gap * 2.5f).Bg(palette.PanelBg).WithScroll(Themed(_previewScroll));
    }

    private Layout.Node WorkflowFooter(WorkbenchImport? import, WorkbenchActions actions)
    {
        var palette = GuiTheme.Palette;
        var applying = import is { Applying: true };
        var waits = applying ? "The workflow is being written"
            : import?.ChosenWorkflow is null ? "No workflow fits: start from an empty one"
            : null;
        var back = Layout.Builder.Button("‹ Back", Layout.ButtonKind.Standard, actions.BackToImport, GuiTheme.Theme,
            tooltip: "Back to what is in the folder").WAuto();
        // While the project is made (a comet's track is fetched in it) Cancel stops it and the page stays; the progress line takes the hint's place.
        var stop = Layout.Builder.Button("Cancel", Layout.ButtonKind.Standard, actions.CancelImport, GuiTheme.Theme,
            tooltip: "Stop making the project: nothing is written and nothing is fetched").WAuto();
        var use = Layout.Builder.Button("Use selected workflow ›", Layout.ButtonKind.Accent, () => actions.UseWorkflow(), GuiTheme.Theme,
            tooltip: waits ?? "Make the project with this workflow and open the workbench").WAuto().WithShortcut(InputKey.Enter);
        const string hint = "Or double-click a workflow, or press Enter";
        var note = applying && import is { ApplyNote.Length: > 0 } ? import.ApplyNote + " ..." : applying ? "Making the project ..." : hint;
        var noteNode = Layout.Builder.Text(note, BaseFontSize * 0.9f, applying ? palette.BodyText : palette.DimText, applying ? TextAlign.Near : TextAlign.Far, trim: TextTrim.End)
            .WStar().HStar().WithTooltip(note);
        return Layout.Builder.HStack(
                applying ? stop : back,
                FooterNote(import?.Refusal, noteNode),
                waits is not null ? use.Disabled(waits) : use)
            .WithGap(Gap * 1.5f).CrossCenter().Pad(Gap * 3, 0f).Bg(palette.PanelBg);
    }
}

/// <summary>
/// The workflow preview marks. The mockup draws a fork U+2442 for a split and U+2443 for a join, but DejaVu Sans (the bundled face) lacks
/// the Optical Character Recognition block and would draw them blank, so the nearest forks it has stand in: curly logical and U+22CF (one
/// stem branching in two) and curly logical or U+22CE (two joining into one). A bullet marks a step.
/// </summary>
internal static class WorkflowMarks
{
    public const string Branch = "\u21b3";
    public const string Split = "\u22cf";
    public const string Join = "\u22ce";
    public const string Step = "\u2022";
}
