using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The guard from #2611: a text button is <c>Layout.Builder.Button</c>, never a <c>Builder.Text</c> leaf made
/// clickable with a <c>HitResult.ButtonHit</c>. A hand-made one has its own height, font and padding, so two
/// buttons side by side differ and a row that holds one is cropped; the engine's button is one look.
/// <para>
/// The scan reads the C# of TianWen.UI.Abstractions, .Shared, .Gui, .FitsViewer and .Workbench. For each
/// <c>.Clickable(new HitResult.ButtonHit(...), ...)</c> it walks the fluent chain back to its root call and reports
/// the site when the root is <c>Builder.Text</c>, inside a local helper (<c>Btn</c>, <c>ActionBtn</c>,
/// <c>Button</c>, <c>ChoiceRow</c>) too. A site is keyed by file name and the ButtonHit argument as written,
/// with a count where one key repeats in a file. A <c>Clickable</c> whose hit is not written out as a
/// <c>new HitResult.ButtonHit(...)</c> (a hit passed in as a variable, a SlotHit) is not seen.
/// </para>
/// <para>
/// Left out on purpose: TianWen.UI.Web (Razor, the buttons are HTML buttons) and the TUI in TianWen.Cli
/// (character-cell rows, there is no Builder.Button there).
/// </para>
/// <para>
/// Two lists, and both can only shrink. <c>NotAButton</c> holds what issue #2611 item 5 leaves alone, each entry
/// with the reason it is not a button. <c>NotYetConverted</c> is this flight's worklist of real buttons still
/// made by hand, each tagged with the leg that converts it; it is removed when empty.
/// </para>
/// </summary>
[Trait("Category", "Invariant")]
public class EveryTextButtonIsABuilderButtonTests
{
    private static readonly string[] Projects =
    [
        "TianWen.UI.Abstractions", "TianWen.UI.Shared", "TianWen.UI.Gui",
        "TianWen.UI.FitsViewer", "TianWen.UI.Workbench",
    ];

    private const string SessionButtons = "session-buttons";
    private const string AtlasViewerWorkbenchButtons = "atlas-viewer-workbench-buttons";

    /// <summary>
    /// What issue #2611 item 5 leaves alone, as (file, ButtonHit argument as written, why it is not a button). A
    /// repeated pair counts once per line. Only ever deleted from.
    /// </summary>
    private static readonly (string File, string Hit, string Why)[] NotAButtonSites =
    [
        ("EquipmentTab.DeviceSettings.cs", "action", "Btn is the value cell of a device setting row: it steps the value (Cycle_) or opens its editor (Edit_)"),
        ("EquipmentTab.ProfilePanel.cs", "$\"CycleDesign{otaIndex}\"", "a cycle cell: a press steps the OTA's optical design to the next value"),
        ("EquipmentTab.ProfilePanel.cs", "hit", "CycleRow's value cell: a press steps a mount-limit response to the next value"),
        ("EquipmentTab.cs", "$\"SwitchProfile:{id}\"", "a row of the profile list that happens to be centred: a press picks that profile"),
        ("ImageRendererBase.TonePanel.cs", "\"ToneCurveMode\"", "a cell that cycles the curve mode (steps a value) and is inert while the mode is not live"),
        ("LiveSessionTab.Flats.cs", "\"FlatsSetupSource\"", "a cycle cell: a press steps the flat source to the other value"),
        ("LiveSessionTab.Polar.cs", "\"PolarSrcGuider\"", "half of a Main/Guider choice pair, a segmented control in all but name"),
        ("LiveSessionTab.Polar.cs", "\"PolarSrcMain\"", "half of a Main/Guider choice pair, a segmented control in all but name"),
        ("LiveSessionTab.Polar.cs", "action", "ChoiceRow's value cell: a press steps the setting to its next value"),
        ("LiveSessionTab.Preview.cs", "$\"ViewerOTA{idx}\"", "one of a row of #1, #2.. choosers that selects a camera: a segmented control in all but name"),
        ("PlannerTab.cs", "\"CycleFilter\"", "a cycle cell: a press steps the minimum-rating filter to the next value"),
        ("SessionConfigLayout.cs", "$\"Cycle:{field.Label}\"", "an enum cycle cell of the config form: a press steps the value"),
        ("SkyMapTab.Orrery.cs", "OrreryCentreAction", "a toggle whose label names the mode in force (Centre: Sun or the body): it steps a value"),
        ("SkyMapTab.Orrery.cs", "OrreryScaleAction", "a toggle whose label names the mode in force (Distances: auto or true): it steps a value"),
        ("WorkbenchScreen.NewProject.cs", "KindHitPrefix + place", "the compact kind cell of a file row: dim text that opens the kind menu, a dropdown row"),
        ("WorkbenchScreen.Tree.cs", "\"Frame:\" + file.Place", "the name cell of a file row in the tree: a list row that shows the frame"),
    ];

    /// <summary>
    /// #2611's worklist: real text buttons still made by hand, as (file, ButtonHit argument as written, the leg that
    /// converts it). Only ever deleted from.
    /// </summary>
    private static readonly (string File, string Hit, string Leg)[] NotYetConvertedSites =
    [
        ("FocuserControls.cs", "$\"FocGoto{idSuffix}\"", SessionButtons),
        ("GuiderTab.cs", "\"GuideLoopToggle\"", SessionButtons),
        ("GuiderTab.cs", "\"GuideStarAuto\"", SessionButtons),
        ("GuiderTab.cs", "\"GuideStarClear\"", SessionButtons),
        ("LiveSessionTab.Flats.cs", "\"FlatsCancel\"", SessionButtons),
        ("LiveSessionTab.Flats.cs", "action", SessionButtons),
        ("LiveSessionTab.Polar.cs", "\"PolarCancel\"", SessionButtons),
        ("LiveSessionTab.Polar.cs", "\"PolarDone\"", SessionButtons),
        ("LiveSessionTab.Polar.cs", "\"PolarSetupBack\"", SessionButtons),
        ("LiveSessionTab.Polar.cs", "\"PolarSetupStart\"", SessionButtons),
        ("LiveSessionTab.Preview.cs", "$\"PreviewCapture{otaIndex}\"", SessionButtons),
        ("LiveSessionTab.Preview.cs", "$\"PreviewLive{otaIndex}\"", SessionButtons),
        ("LiveSessionTab.Preview.cs", "$\"PreviewSave{otaIndex}\"", SessionButtons),
        ("LiveSessionTab.Preview.cs", "$\"PreviewStop{otaIndex}\"", SessionButtons),
        ("LiveSessionTab.Strips.cs", "hit", SessionButtons),
        ("MountJogControls.cs", "$\"{idPrefix}{id}\"", SessionButtons),
        ("PlanetaryControlPanel.cs", "\"PlanetaryCaptureToggle\"", SessionButtons),
        ("PlanetaryControlPanel.cs", "id", SessionButtons),
        ("SessionTab.cs", "\"StartSession\"", SessionButtons),
        ("HomeBoardLayout.cs", "hit", AtlasViewerWorkbenchButtons),
        ("NightCalendarPopover.cs", "\"CalendarTonight\"", AtlasViewerWorkbenchButtons),
        ("NotificationsTab.cs", "\"NotificationsClear\"", AtlasViewerWorkbenchButtons),
        ("ObjectInfoPanel.cs", "\"ObjectInfoClose\"", AtlasViewerWorkbenchButtons),
        ("ObjectInfoPanel.cs", "CentreAction", AtlasViewerWorkbenchButtons),
        ("ObjectInfoPanel.cs", "OrreryAction", AtlasViewerWorkbenchButtons),
        ("PlannerTab.cs", "ShowInAtlasAction", AtlasViewerWorkbenchButtons),
        ("SkyMapTab.Orrery.cs", "\"OrreryPlay\"", AtlasViewerWorkbenchButtons),
        ("SkyMapTab.Orrery.cs", "action", AtlasViewerWorkbenchButtons),
        ("SkyMapTab.Search.cs", "\"SearchClose\"", AtlasViewerWorkbenchButtons),
        ("SkyMapTab.TimeControls.cs", "\"SkyTimeNow\"", AtlasViewerWorkbenchButtons),
        ("SkyMapTab.TimeControls.cs", "\"SkyTimeStep:\" + step.Label", AtlasViewerWorkbenchButtons),
        ("WorkbenchScreen.Tree.cs", "PlayHitPrefix + $\"{image}:{index}\"", AtlasViewerWorkbenchButtons),
    ];

    private static readonly Dictionary<string, int> NotAButton = Tally(NotAButtonSites.Select(e => (e.File, e.Hit)));

    private static readonly Dictionary<string, int> NotYetConverted = Tally(NotYetConvertedSites.Select(e => (e.File, e.Hit)));

    private static Dictionary<string, int> Tally(IEnumerable<(string File, string Hit)> entries)
    {
        var tally = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (file, hit) in entries)
        {
            var key = $"{file}|{hit}";
            tally[key] = tally.GetValueOrDefault(key) + 1;
        }

        return tally;
    }

    /// <summary>One hand-made site: where, and the ButtonHit argument as written.</summary>
    internal readonly record struct Site(int Line, string HitArgument);

    /// <summary>
    /// Every <c>.Clickable(new HitResult.ButtonHit(arg), ...)</c> of <paramref name="source"/> whose fluent chain
    /// starts at <c>Builder.Text</c>.
    /// </summary>
    internal static List<Site> FindHandMadeTextButtons(string source)
    {
        var sites = new List<Site>();
        const string marker = ".Clickable(";
        var from = 0;
        while (source.IndexOf(marker, from, StringComparison.Ordinal) is var at and >= 0)
        {
            from = at + marker.Length;
            var open = at + marker.Length - 1;
            var close = MatchForward(source, open);
            if (close < 0)
            {
                continue;
            }

            var argStart = open + 1;
            while (argStart < close && char.IsWhiteSpace(source[argStart]))
            {
                argStart++;
            }

            const string hit = "new HitResult.ButtonHit(";
            if (string.CompareOrdinal(source, argStart, hit, 0, hit.Length) != 0)
            {
                continue;
            }

            var hitOpen = argStart + hit.Length - 1;
            var hitClose = MatchForward(source, hitOpen);
            if (hitClose < 0)
            {
                continue;
            }

            if (ChainRoot(source, at) == "Text")
            {
                var arg = Normalise(source.Substring(hitOpen + 1, hitClose - hitOpen - 1));
                sites.Add(new Site(1 + source.Take(at).Count(c => c == '\n'), arg));
            }
        }

        return sites;
    }

    private static string Normalise(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Index of the ')' matching the '(' at <paramref name="open"/>, strings skipped; -1 if none.</summary>
    private static int MatchForward(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            switch (s[i])
            {
                case '"':
                    i = SkipStringForward(s, i);
                    if (i < 0)
                    {
                        return -1;
                    }

                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return -1;
    }

    private static int SkipStringForward(string s, int quote)
    {
        for (var i = quote + 1; i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++;
            }
            else if (s[i] == '"')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The name of the call that starts the fluent chain whose last link is the '.' at
    /// <paramref name="dot"/>, or "" when the chain starts at something that is not a call.
    /// </summary>
    private static string ChainRoot(string s, int dot)
    {
        var i = dot - 1;
        while (true)
        {
            i = SkipWhitespaceBack(s, i);
            if (i < 0 || s[i] != ')')
            {
                return "";
            }

            var open = MatchBackward(s, i);
            if (open < 0)
            {
                return "";
            }

            var end = SkipWhitespaceBack(s, open - 1);
            if (end >= 0 && s[end] == '>')
            {
                // a generic call: Name<T>(...)
                var lt = s.LastIndexOf('<', end);
                if (lt < 0)
                {
                    return "";
                }

                end = lt - 1;
            }

            var start = end;
            while (start >= 0 && (char.IsLetterOrDigit(s[start]) || s[start] == '_'))
            {
                start--;
            }

            if (start == end)
            {
                return "";
            }

            var name = s.Substring(start + 1, end - start);
            var before = SkipWhitespaceBack(s, start);
            if (before >= 0 && s[before] == '.')
            {
                var receiver = SkipWhitespaceBack(s, before - 1);
                if (receiver >= 0 && s[receiver] == ')')
                {
                    i = receiver;
                    continue;
                }
            }

            return name;
        }
    }

    private static int SkipWhitespaceBack(string s, int i)
    {
        while (i >= 0 && char.IsWhiteSpace(s[i]))
        {
            i--;
        }

        return i;
    }

    private static int MatchBackward(string s, int close)
    {
        var depth = 0;
        for (var i = close; i >= 0; i--)
        {
            switch (s[i])
            {
                case '"':
                    i = SkipStringBackward(s, i);
                    if (i < 0)
                    {
                        return -1;
                    }

                    break;
                case ')':
                    depth++;
                    break;
                case '(':
                    if (--depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return -1;
    }

    private static int SkipStringBackward(string s, int quote)
    {
        for (var i = quote - 1; i >= 0; i--)
        {
            if (s[i] == '"' && (i == 0 || s[i - 1] != '\\'))
            {
                return i;
            }
        }

        return -1;
    }

    private static IEnumerable<string> SourceFiles(string sourceRoot)
    {
        foreach (var project in Projects)
        {
            var dir = Path.Combine(sourceRoot, project);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                yield return file;
            }
        }
    }

    private static Dictionary<string, int> CountSites(string sourceRoot)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in SourceFiles(sourceRoot))
        {
            foreach (var site in FindHandMadeTextButtons(File.ReadAllText(file)))
            {
                var key = $"{Path.GetFileName(file)}|{site.HitArgument}";
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        return counts;
    }

    [Fact]
    public void NoTextButtonIsMadeByHandOutsideTheLists()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } root)
        {
            return;
        }

        var counts = CountSites(root);
        var report = new StringBuilder();
        foreach (var (key, count) in counts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var allowed = NotAButton.GetValueOrDefault(key) + NotYetConverted.GetValueOrDefault(key);
            if (count > allowed)
            {
                report.AppendLine($"[\"{key.Replace("\"", "\\\"")}\"] = {count} (listed {allowed})");
            }
        }

        report.ToString().ShouldBeEmpty(
            "a Builder.Text leaf is made clickable with a ButtonHit. Use Layout.Builder.Button, or, if it is not a "
            + "button (a list row, a cycle cell, a [+] header), list it in NotAButton with the reason.");
    }

    [Fact]
    public void NoListedEntryIsStale()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } root)
        {
            return;
        }

        var counts = CountSites(root);
        var stale = NotAButton.Select(kv => (kv.Key, kv.Value, List: nameof(NotAButton)))
            .Concat(NotYetConverted.Select(kv => (kv.Key, kv.Value, List: nameof(NotYetConverted))))
            .Where(e => counts.GetValueOrDefault(e.Key) < e.Value)
            .Select(e => $"{e.List}: {e.Key} lists {e.Value}, the scan finds {counts.GetValueOrDefault(e.Key)}")
            .ToArray();

        stale.ShouldBeEmpty("lower or delete these entries: the work they stood for is done, and the list may only shrink");
    }

    [Fact]
    public void AnEntryIsOnOneListOnlyAndSaysWhy()
    {
        NotAButton.Keys.Intersect(NotYetConverted.Keys).ShouldBeEmpty();
        NotAButtonSites.Where(e => e.Why.Length < 12).ShouldBeEmpty("every NotAButton entry says why it is not a button");
        NotYetConvertedSites.Where(e => e.Leg is not (SessionButtons or AtlasViewerWorkbenchButtons)).ShouldBeEmpty();
    }

    [Fact]
    public void TheScannerFlagsAPlantedTextButton()
    {
        const string planted = """
            var node = Layout.Builder.Text("Go", 12f, color, TextAlign.Center, TextAlign.Center)
                .Bg(bg).BgHover(Hover(bg))
                .Clickable(new HitResult.ButtonHit("X"), _ => Go());
            """;

        FindHandMadeTextButtons(planted).ShouldBe([new Site(3, "\"X\"")]);
    }

    [Fact]
    public void TheScannerFlagsAHelperThatBuildsOne()
    {
        const string planted = """
            Layout.Node Btn(string label, string action, Action<InputModifier> onClick) =>
                Layout.Builder.Text(label, 12f, c, TextAlign.Center, TextAlign.Center)
                    .Bg(bg).Clickable(new HitResult.ButtonHit(action), onClick);
            """;

        FindHandMadeTextButtons(planted).Select(s => s.HitArgument).ShouldBe(["action"]);
    }

    [Fact]
    public void TheScannerPassesABuilderButton()
    {
        const string planted = """
            var node = Layout.Builder.Button("Go", hit: new HitResult.ButtonHit("X"), onClick: _ => Go());
            var other = Layout.Builder.Icon(kind, 12f, c).Clickable(new HitResult.ButtonHit("Y"), _ => Go());
            var row = Layout.Builder.HStack(a, b).Clickable(new HitResult.SlotHit<int>(1), null);
            """;

        FindHandMadeTextButtons(planted).ShouldBeEmpty();
    }
}
