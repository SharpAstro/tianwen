using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Structural tests for <see cref="EquipmentPanelLayout"/> -- the bridge that turns the data-driven
    /// equipment content models (<see cref="DeviceSlotRow"/> / <see cref="OtaSummaryRow"/>) into the single
    /// <see cref="Layout.Node"/> tree both the GPU and TUI painters consume. Asserts the per-OTA loop, the
    /// whole-row clickable Hit carrying the <see cref="AssignTarget"/>, and the active-slot highlight.
    /// </summary>
    public class EquipmentPanelLayoutTests
    {
        private static DeviceSlotRow[] OtaSlots(int i) =>
        [
            new DeviceSlotRow("Camera", "Cam", true, new AssignTarget.OTALevel(i, "Camera")),
            new DeviceSlotRow("Focuser", "Foc", true, new AssignTarget.OTALevel(i, "Focuser")),
            new DeviceSlotRow("Filter Wheel", "FW", true, new AssignTarget.OTALevel(i, "FilterWheel")),
            new DeviceSlotRow("Cover", "Cov", false, new AssignTarget.OTALevel(i, "Cover")),
        ];

        private static DeviceSlotRow[] ProfileSlots() =>
        [
            new DeviceSlotRow("Mount", "FakeMount", true, new AssignTarget.ProfileLevel("Mount")),
            new DeviceSlotRow("Guider", "None", false, new AssignTarget.ProfileLevel("Guider")),
        ];

        private static IEnumerable<Layout.Node> Flatten(Layout.Node node)
        {
            yield return node;
            switch (node)
            {
                case Layout.Node.Stack s:
                    foreach (var child in s.Children)
                    {
                        foreach (var n in Flatten(child)) yield return n;
                    }
                    break;
                case Layout.Node.Wrap w:
                    foreach (var child in w.Children)
                    {
                        foreach (var n in Flatten(child)) yield return n;
                    }
                    break;
                case Layout.Node.Dock d:
                    foreach (var dc in d.Docked)
                    {
                        foreach (var n in Flatten(dc.Child)) yield return n;
                    }
                    foreach (var n in Flatten(d.Fill)) yield return n;
                    break;
                case Layout.Node.Grid g:
                    foreach (var cell in g.Cells)
                    {
                        foreach (var n in Flatten(cell)) yield return n;
                    }
                    break;
                case Layout.Node.Overlay o:
                    foreach (var n in Flatten(o.Base)) yield return n;
                    foreach (var n in Flatten(o.Top)) yield return n;
                    break;
            }
        }

        private static IEnumerable<string> TextLeaves(Layout.Node tree) =>
            Flatten(tree)
                .OfType<Layout.Node.Leaf>()
                .Select(l => l.Content)
                .OfType<Layout.Content.Text>()
                .Select(t => t.Value);

        private static IEnumerable<Layout.IconKind> IconLeaves(Layout.Node tree) =>
            Flatten(tree)
                .OfType<Layout.Node.Leaf>()
                .Select(l => l.Content)
                .OfType<Layout.Content.Icon>()
                .Select(i => i.Kind);

        [Fact]
        public void Build_LoopsOverEachOta_OneHeaderPerTelescope()
        {
            var otas = new[]
            {
                new OtaSummaryRow(0, "Newt", "f=500mm", OtaSlots(0), null),
                new OtaSummaryRow(1, "Refractor", "f=900mm", OtaSlots(1), null),
            };

            var tree = EquipmentPanelLayout.Build("Rig", ProfileSlots(), otas, EquipmentPanelStyle.Default);

            var headers = TextLeaves(tree).Where(t => t.StartsWith("Telescope #")).ToList();
            headers.ShouldBe(["Telescope #0: Newt", "Telescope #1: Refractor"]);
        }

        [Fact]
        public void Build_AddingAnOta_AddsAnotherSection()
        {
            var one = EquipmentPanelLayout.Build("Rig", ProfileSlots(),
                [new OtaSummaryRow(0, "A", "", OtaSlots(0), null)], EquipmentPanelStyle.Default);
            var two = EquipmentPanelLayout.Build("Rig", ProfileSlots(),
                [new OtaSummaryRow(0, "A", "", OtaSlots(0), null), new OtaSummaryRow(1, "B", "", OtaSlots(1), null)],
                EquipmentPanelStyle.Default);

            TextLeaves(one).Count(t => t.StartsWith("Telescope #")).ShouldBe(1);
            TextLeaves(two).Count(t => t.StartsWith("Telescope #")).ShouldBe(2);
        }

        [Fact]
        public void Build_EachOtaSection_HasFourClickableSubSlotRows()
        {
            var otas = new[]
            {
                new OtaSummaryRow(0, "A", "", OtaSlots(0), null),
                new OtaSummaryRow(1, "B", "", OtaSlots(1), null),
            };

            var tree = EquipmentPanelLayout.Build("Rig", ProfileSlots(), otas, EquipmentPanelStyle.Default);

            var ota0Rows = Flatten(tree).Count(n =>
                n.Hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.OTALevel { OtaIndex: 0 } });
            var ota1Rows = Flatten(tree).Count(n =>
                n.Hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.OTALevel { OtaIndex: 1 } });

            ota0Rows.ShouldBe(4);
            ota1Rows.ShouldBe(4);
        }

        [Fact]
        public void Build_ProfileSlotRow_CarriesSlotHitForAssignment()
        {
            var tree = EquipmentPanelLayout.Build("Rig", ProfileSlots(), [], EquipmentPanelStyle.Default);

            var mount = Flatten(tree).SingleOrDefault(n =>
                n.Hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.ProfileLevel { Field: "Mount" } });

            mount.ShouldNotBeNull();
            mount.ShouldBeOfType<Layout.Node.Stack>(); // the whole row, not just a leaf
        }

        [Fact]
        public void Build_ActiveSlot_GetsActiveBackground_OthersNormal()
        {
            var style = EquipmentPanelStyle.Default;
            var active = new AssignTarget.ProfileLevel("Mount");

            var tree = EquipmentPanelLayout.Build("Rig", ProfileSlots(), [], style, activeSlot: active);

            Layout.Node? RowFor(string field) => Flatten(tree).FirstOrDefault(n =>
                n.Hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.ProfileLevel p } && p.Field == field);

            RowFor("Mount").ShouldNotBeNull().Background.ShouldBe(style.SlotActive.Fill);
            RowFor("Guider").ShouldNotBeNull().Background.ShouldBe(style.SlotNormal);
        }

        [Fact]
        public void Build_OnSlotClick_WiresHandlerToEachRow()
        {
            var clicked = new List<AssignTarget>();
            var tree = EquipmentPanelLayout.Build("Rig", ProfileSlots(), [], EquipmentPanelStyle.Default,
                onSlotClick: slot => _ => clicked.Add(slot));

            var mount = Flatten(tree).First(n =>
                n.Hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.ProfileLevel { Field: "Mount" } });

            mount.OnClick.ShouldNotBeNull();
            mount.OnClick!(InputModifier.None);
            clicked.ShouldHaveSingleItem().ShouldBe(new AssignTarget.ProfileLevel("Mount"));
        }

        [Fact]
        public void Build_FilterTable_RendersOneRowPerFilter()
        {
            var filters = new[]
            {
                new FilterSlotRow(1, "L", 0),
                new FilterSlotRow(2, "R", -15),
                new FilterSlotRow(3, "G", 10),
            };
            var otas = new[] { new OtaSummaryRow(0, "A", "", OtaSlots(0), filters) };

            var tree = EquipmentPanelLayout.Build("Rig", ProfileSlots(), otas, EquipmentPanelStyle.Default);

            // Each filter name appears as a text leaf inside the filter sub-table.
            var names = TextLeaves(tree).Where(t => t is "L" or "R" or "G").ToList();
            names.ShouldBe(["L", "R", "G"], ignoreOrder: true);
        }

        [Fact]
        public void ToggleHeaderRow_HasHitAndLabel()
        {
            var row = FormRowLayout.ToggleHeaderRow(
                "    Filters (3) [+]", 20f,
                new RGBAColor32(0x1a, 0x1a, 0x26, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff),
                12f, new HitResult.ButtonHit("ToggleFilters0"), _ => { });
            row.Hit.ShouldNotBeNull();
            row.Hit.ShouldBeOfType<HitResult.ButtonHit>();
            TextLeaves(row).ShouldContain("    Filters (3) [+]");
        }

        /// <summary>
        /// The row carries the field itself, not a keyed hole for one. It used to emit a
        /// <see cref="Layout.Content.Fill"/> that the caller had to match with a dictionary entry and a
        /// painter lambda; the field is now in the tree, so "is there a field in this row" is answerable
        /// from the row -- which is exactly what a mistyped key used to make unanswerable.
        /// </summary>
        [Fact]
        public void LabeledInputRow_CarriesTheLabelAndTheFieldItself()
        {
            var input = new TextInputState { Placeholder = "-33.8" };

            var row = FormRowLayout.LabeledInputRow(
                "  Lat:", 50f, 24f, 6f, 12f, new RGBAColor32(0x80, 0x80, 0x80, 0xff), input);

            TextLeaves(row).ShouldContain("  Lat:");
            var fields = Flatten(row).OfType<Layout.Node.Leaf>()
                .Select(l => l.Content).OfType<Layout.Content.TextInput>().ToList();
            fields.ShouldHaveSingleItem().State.ShouldBeSameAs(input);
            Flatten(row).OfType<Layout.Node.Leaf>().Any(l => l.Content is Layout.Content.Fill)
                .ShouldBeFalse("the escape hatch is gone, not merely unused");
        }

        [Fact]
        public void StepperRow_HasDecValueInc()
        {
            var clicked = new List<string>();
            var row = FormRowLayout.StepperRow(
                "Offset", "+5", 20f, 4f, 12f, 24f,
                new RGBAColor32(0x1a, 0x1a, 0x26, 0xff),
                new RGBAColor32(0x2a, 0x40, 0x5a, 0xff),
                new RGBAColor32(0x80, 0x80, 0x80, 0xff),
                new RGBAColor32(0xff, 0xff, 0xff, 0xff),
                new RGBAColor32(0xff, 0xff, 0xff, 0xff),
                "Dec", _ => clicked.Add("dec"),
                "Inc", _ => clicked.Add("inc"));
            TextLeaves(row).ShouldContain("Offset");
            TextLeaves(row).ShouldContain("+5");
            // The dec/inc marks are IconKind.Minus/Plus now, not "-"/"+" text runs (CLAUDE.md's rule
            // that a mark is an Icon, never a symbol character in a Text run).
            IconLeaves(row).ShouldContain(Layout.IconKind.Minus);
            IconLeaves(row).ShouldContain(Layout.IconKind.Plus);
            var dec = Flatten(row).First(n => n.Hit is HitResult.ButtonHit { Action: "Dec" });
            dec.OnClick.ShouldNotBeNull();
            dec.OnClick!(InputModifier.None);
            clicked.ShouldContain("dec");
        }

        [Fact]
        public void InsetPillButton_PutsHitOnOuterNode_BackgroundOnInnerPill()
        {
            var clicked = false;
            var row = FormRowLayout.InsetPillButton(
                "Cancel", 12f,
                new RGBAColor32(0x35, 0x35, 0x42, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff),
                new HitResult.ButtonHit("CancelForce"), _ => clicked = true);

            // Full-height click target lives on the OUTER stack (so margin clicks hit the button, not
            // whatever is behind it); the coloured background lives on the INNER pill (the inset band).
            row.ShouldBeOfType<Layout.Node.Stack>();
            row.Hit.ShouldBeOfType<HitResult.ButtonHit>();
            row.Background.ShouldBeNull();
            TextLeaves(row).ShouldContain("Cancel");

            var pillBackgrounds = Flatten(row).Where(n => n.Background is not null).ToList();
            pillBackgrounds.ShouldHaveSingleItem();

            row.OnClick.ShouldNotBeNull();
            row.OnClick!(InputModifier.None);
            clicked.ShouldBeTrue();
        }

        [Fact]
        public void InsetPillButton_NullHit_LeavesCellInertButStillDrawn()
        {
            var row = FormRowLayout.InsetPillButton(
                "On", 12f,
                new RGBAColor32(0x30, 0x60, 0x90, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff),
                hit: null, onClick: null);

            // A pending/inert segment registers no hit (clicks fall through) but still paints its pill.
            row.Hit.ShouldBeNull();
            Flatten(row).Where(n => n.Background is not null).ToList().ShouldHaveSingleItem();
            TextLeaves(row).ShouldContain("On");
        }

        private static readonly FormRowLayout.StepperStyle TestStepperStyle = new(
            new RGBAColor32(0x2a, 0x2a, 0x35, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff),
            new RGBAColor32(0x33, 0x33, 0x33, 0xff), new RGBAColor32(0x80, 0x80, 0x80, 0xff),
            12f, 24f);

        [Fact]
        public void StepperControl_IsDecValueInc_WithClickableButtons()
        {
            var clicked = new List<string>();
            var ctrl = FormRowLayout.StepperControl(TestStepperStyle,
                "-", "Dec:Exp", _ => clicked.Add("dec"),
                "+", "Inc:Exp", _ => clicked.Add("inc"),
                "5s", 12f, new RGBAColor32(0xff, 0xff, 0xff, 0xff), enabled: true);

            // Control-only stepper: [dec | value | inc] in order, value carries no hit. The dec/inc
            // marks are IconKind.Minus/Plus leaves now, not "-"/"+" text runs.
            TextLeaves(ctrl).ShouldBe(["5s"]);
            IconLeaves(ctrl).ShouldBe([Layout.IconKind.Minus, Layout.IconKind.Plus]);

            var dec = Flatten(ctrl).First(n => n.Hit is HitResult.ButtonHit { Action: "Dec:Exp" });
            var inc = Flatten(ctrl).First(n => n.Hit is HitResult.ButtonHit { Action: "Inc:Exp" });
            dec.Background.ShouldNotBeNull();
            inc.Background.ShouldNotBeNull();
            dec.OnClick.ShouldNotBeNull();
            dec.OnClick!(InputModifier.None);
            inc.OnClick!(InputModifier.None);
            clicked.ShouldBe(["dec", "inc"]);
        }

        /// <summary>
        /// <b>Every mark a step / jog / pan button shows is an Icon leaf, and the horizontal pair is
        /// the one that could not be until DIR.Lib 9.2.</b>
        /// </summary>
        /// <remarks>
        /// A glyph in a text run draws .notdef wherever the face lacks it, and the face is the host's,
        /// so the rule is that a MARK is baked. IconKind had no left/right member, so nine buttons
        /// across three files went on passing a character; they all resolve through this one place now,
        /// which is what stops one of them drifting back. The double guillemets a coarse jog uses still
        /// have no member and deliberately stay a run -- the fallthrough is not a loose end.
        /// </remarks>
        [Theory]
        [InlineData("◀", Layout.IconKind.CaretLeft)]
        [InlineData("‹", Layout.IconKind.CaretLeft)]
        [InlineData("▶", Layout.IconKind.CaretRight)]
        [InlineData("›", Layout.IconKind.CaretRight)]
        [InlineData("▲", Layout.IconKind.CaretUp)]
        [InlineData("▼", Layout.IconKind.CaretDown)]
        [InlineData("+", Layout.IconKind.Plus)]
        [InlineData("-", Layout.IconKind.Minus)]
        public void StepMark_IsAnIconLeafForEveryGlyphIconKindNames(string glyph, Layout.IconKind expected)
        {
            var mark = FormRowLayout.StepMark(glyph, 12f, new RGBAColor32(0xff, 0xff, 0xff, 0xff));

            IconLeaves(mark).ShouldBe([expected]);
            TextLeaves(mark).ShouldBeEmpty("a mark is never a character in a text run");
        }

        [Fact]
        public void StepMark_FallsBackToARunForAGlyphWithNoMember()
        {
            // The coarse jog's double guillemet. A run is also still the right answer for a WORD.
            var mark = FormRowLayout.StepMark("«", 12f, new RGBAColor32(0xff, 0xff, 0xff, 0xff));

            IconLeaves(mark).ShouldBeEmpty();
            TextLeaves(mark).ShouldBe(["«"]);
        }

        [Fact]
        public void StepperControl_Disabled_KeepsHitSurfaceButDropsHandlers()
        {
            var ctrl = FormRowLayout.StepperControl(TestStepperStyle,
                "-", "Dec", _ => { }, "+", "Inc", _ => { },
                "5s", 12f, new RGBAColor32(0xff, 0xff, 0xff, 0xff), enabled: false);

            // Disabled keeps the hit regions (layout / hit-test surface is unchanged) but drops the
            // click handlers so the dimmed control reads as inert.
            var dec = Flatten(ctrl).First(n => n.Hit is HitResult.ButtonHit { Action: "Dec" });
            dec.Hit.ShouldNotBeNull();
            dec.OnClick.ShouldBeNull();
        }
    }
}
