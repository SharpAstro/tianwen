using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib.Testing;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The guard from #2611: a text button is <c>Layout.Builder.Button</c>, never a <c>Builder.Text</c> leaf made
/// clickable with a <c>HitResult.ButtonHit</c>. A hand-made one has its own height, font and padding, so two
/// buttons side by side differ and a row that holds one is cropped; the engine's button is one look.
/// <para>
/// The scan is DIR.Lib.Testing's <c>HandMadeTextButtonScan</c>; a missing project folder (a renamed UI project) throws DirectoryNotFoundException, so it reads as a broken scan, not a clean one. It reads the C# of TianWen.UI.Abstractions, .Shared, .Gui, .FitsViewer and .Workbench. For each
/// <c>.Clickable(</c>, <c>.Pressable(</c> and <c>.Follows(</c> of a <c>new HitResult.ButtonHit(...)</c> it walks the fluent chain back to its root call and reports
/// the site when the root is <c>Builder.Text</c> (a local assigned from one too), inside a local helper (<c>Btn</c>, <c>ActionBtn</c>,
/// <c>Button</c>, <c>ChoiceRow</c>) too. A site is keyed by file name and the ButtonHit argument as written,
/// with a count where one key repeats in a file. A <c>Clickable</c> whose hit is not written out as a
/// <c>new HitResult.ButtonHit(...)</c> (a hit passed in as a variable, a SlotHit) is not seen.
/// </para>
/// <para>
/// Left out on purpose: TianWen.UI.Web (Razor, the buttons are HTML buttons) and the TUI in TianWen.Cli
/// (character-cell rows, there is no Builder.Button there).
/// </para>
/// <para>
/// One list, and it can only shrink: <c>NotAButton</c> holds what is not a text button (a list row, a cycle cell,
/// a glyph mark, a cell of a device-pixel strip), each entry with the reason. A new hand-made text button fails the check.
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
        ("MountJogControls.cs", "$\"{idPrefix}MountMove{glyph}\"", "an arrow-glyph jog pad that starts a move on press and stops it on release (a press-and-hold DragCapture), which Builder.Button's click does not do"),
        ("ObjectInfoPanel.cs", "\"ObjectInfoClose\"", "the close X mark in the panel's corner, a glyph with no label, not a text button"),
        ("SkyMapTab.Search.cs", "\"SearchClose\"", "the close X mark of the search window's title bar, a glyph with no label, not a text button"),
        ("WorkbenchScreen.Tree.cs", "PlayHitPrefix + $\"{image}:{index}\"", "the run mark of a step row, a glyph shown only on the selected or hovered row inside a list row, not a labelled button"),
    ];

    private static readonly Dictionary<string, int> NotAButton = HandMadeTextButtonScan.Tally(NotAButtonSites.Select(e => (e.File, e.Hit)));

    [Fact]
    public void NoTextButtonIsMadeByHandOutsideTheLists()
    {
        if (ChromeMeasuresThroughTheEngineTests.FindSourceRoot() is not { } root)
        {
            return;
        }

        var counts = HandMadeTextButtonScan.CountSites(HandMadeTextButtonScan.SourceFiles(root, Projects));

        string.Join(Environment.NewLine, HandMadeTextButtonScan.Unlisted(counts, NotAButton)).ShouldBeEmpty(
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

        var counts = HandMadeTextButtonScan.CountSites(HandMadeTextButtonScan.SourceFiles(root, Projects));

        string.Join(Environment.NewLine, HandMadeTextButtonScan.Stale(counts, NotAButton))
            .ShouldBeEmpty("lower or delete these entries: the work they stood for is done, and the list may only shrink");
    }

    [Fact]
    public void EveryNotAButtonEntrySaysWhy()
    {
        NotAButtonSites.Where(e => e.Why.Length < 12).ShouldBeEmpty("every NotAButton entry says why it is not a button");
    }
}
