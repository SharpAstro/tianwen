using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Pins the PROPERTIES the three palettes were chosen for, not their hex values. The values also
    /// live in <c>docs/plans/colour-theme-mocks/</c> (the studio and the PNG renderer), which are
    /// design artifacts free to drift once the decision is made -- so the guarantees have to be
    /// asserted here, against the palettes the app actually paints with.
    /// </summary>
    // In the ThemeCollection (serial, nothing beside it) because two of these call GuiTheme.Apply, which mutates PROCESS-WIDE
    // state. They restore it in a finally, but that is not atomic with respect to a test running in
    // parallel -- and PlannerTabLayoutTests renders real pixels offline, so a theme flip landing
    // mid-render is exactly the kind of thing that would flake once a month and never reproduce (it did: #2169).
    [Collection(ThemeCollection.Name)]
    public class GuiThemeTests
    {
        // WCAG relative luminance. RGBAColor32.Luminance is the NTSC gamma-encoded approximation,
        // which is fine for a "is this dark" test and wrong for a contrast ratio.
        private static double Linear(byte c)
        {
            var v = c / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        private static double Luminance(RGBAColor32 c)
            => 0.2126 * Linear(c.Red) + 0.7152 * Linear(c.Green) + 0.0722 * Linear(c.Blue);

        private static double Contrast(RGBAColor32 a, RGBAColor32 b)
        {
            double x = Luminance(a), y = Luminance(b);
            return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        }

        public static TheoryData<string> DaylightStates => new() { "Light", "Dark" };

        private static UiPalette ByName(string name) => name switch
        {
            "Light" => GuiTheme.LightPalette,
            "Dark" => GuiTheme.DarkPalette,
            _ => GuiTheme.NightPalette,
        };

        // Light and Dark have the luminance headroom for a full three-step text ladder, so they are
        // held to AAA for body text and AA for the de-emphasised one. Night is exempt and has its
        // own, weaker guarantee below -- see the ceiling test.
        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void LightAndDarkClearAaaForBodyAndAaForDim(string state)
        {
            var p = ByName(state);

            Contrast(p.BodyText, p.PanelBg).ShouldBeGreaterThanOrEqualTo(7.0);
            Contrast(p.DimText, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5);
            Contrast(p.Accent, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5);
        }

        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void EverySeverityIsLegibleOnItsPanel(string state)
        {
            var p = ByName(state);

            Contrast(p.Info, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5);
            Contrast(p.Warn, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5);
            Contrast(p.Error, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5);
        }

        /// <summary>A category's colour, which has no role to be looked up by: itself by day, and at night its own light in the accent, translucent where it was.</summary>
        [Fact]
        public void AColourWithoutARoleIsItsOwnLightAtNight()
        {
            var snow = new RGBAColor32(50, 55, 70, 180);
            GuiTheme.InHueAtNight(snow).ShouldBe(snow);
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
                GuiTheme.InHueAtNight(new RGBAColor32(255, 255, 255, 255)).ShouldBe(GuiTheme.NightPalette.Accent);
                var atNight = GuiTheme.InHueAtNight(snow);
                (atNight.Blue, atNight.Alpha).ShouldBe(((byte)0, snow.Alpha));
                atNight.Red.ShouldBeGreaterThan(GuiTheme.InHueAtNight(new RGBAColor32(20, 50, 40, 180)).Red, "a clear hour's fill is the darker one at night too");
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // Every (text role, surface role) pair the UI actually paints, checked in one place. This exists
        // because eyeballing screenshots missed three real failures that arithmetic caught at once:
        // SeparatorStrong used as placeholder text (1.5-1.9:1, invisible in ALL three states), DimText on
        // the green Success fill (1.4:1), and Night's own Info at 2.46:1. A role lookup makes a colour
        // consistent, not legible; only the pairing is legible or not.
        //
        // Night is held to a LOWER floor than Light and Dark, and that is not a concession to sloppiness:
        // red on black caps at 5.25:1, so the whole ladder lives under that ceiling and a 4.5 floor would
        // leave no room for a secondary weight at all. 3.4 keeps every pair perceptible while preserving
        // the body/dim distinction; the standing rule is that anything which MUST be read uses BodyText.
        public static TheoryData<string, string, string> TextPairs => new()
        {
            { "BodyText",   "PanelBg",   "body text on a panel" },
            { "BodyText",   "ContentBg", "body text on the backdrop" },
            { "BodyText",   "HeaderBg",  "body text on chrome" },
            { "BodyText",   "Selection", "text on a selected row" },
            { "DimText",    "PanelBg",   "secondary text on a panel" },
            { "DimText",    "ContentBg", "secondary text on the backdrop" },
            { "DimText",    "HeaderBg",  "the status bar clock" },
            { "HeaderText", "HeaderBg",  "a header label" },
            { "HeaderText", "PanelBg",   "a panel header" },
            { "Accent",     "PanelBg",   "an accented value" },
            { "Accent",     "HeaderBg",  "a pinned planning date" },
            // Selection was a blue wash and Accent text on it measured 4.48:1 / 4.40:1 once the accent went orange (#2025).
            { "Accent",     "Selection", "an accented value on a selected row" },
            { "Info",       "PanelBg",   "an info message" },
            { "Warn",       "PanelBg",   "a warning" },
            { "Warn",       "HeaderBg",  "the status message in the top bar" },
            { "Error",      "PanelBg",   "an error" },
            { "Success",    "PanelBg",   "a positive mark" },
        };

        private static RGBAColor32 Role(UiPalette p, string name) => name switch
        {
            "ContentBg" => p.ContentBg,
            "PanelBg" => p.PanelBg,
            "HeaderBg" => p.HeaderBg,
            "Selection" => p.Selection,
            "BodyText" => p.BodyText,
            "DimText" => p.DimText,
            "HeaderText" => p.HeaderText,
            "Accent" => p.Accent,
            "Info" => p.Info,
            "Warn" => p.Warn,
            "Error" => p.Error,
            "Success" => p.Success,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "unknown role"),
        };

        [Theory]
        [MemberData(nameof(TextPairs))]
        public void EveryTextPairIsPerceptibleInEveryState(string text, string surface, string usage)
        {
            foreach (var state in new[] { "Light", "Dark", "Night" })
            {
                var p = ByName(state);
                var floor = state == "Night" ? 3.4 : 4.5;
                var ratio = Contrast(Role(p, text), Role(p, surface));

                ratio.ShouldBeGreaterThanOrEqualTo(
                    floor,
                    $"{state}: {text} on {surface} ({usage}) is {ratio:F2}:1, below the {floor:F1} floor");
            }
        }

        // The one text pair deliberately left OUT of the matrix above, recorded here so it is a decision
        // rather than a gap: Night's DimText on Selection is 2.94:1.
        //
        // Lightening Selection to lift it is the wrong trade, and the numbers say so. A selection fill is
        // SUPPOSED to be subtle: it measures 1.27:1 in Light and 1.28:1 in Dark against the panel it sits
        // on, and Night's 1.21:1 is the same order, so it is not anomalous. Pushing Night's lighter to
        // "fix" the dim label drops BodyText on Selection from 4.11 to about 2.9, trading a pair that
        // works for a fill nobody asked to be louder. So the standing rule resolves it instead: anything
        // that must be read on a selected row uses BodyText.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void ASelectionFillIsSubtleInEveryStateByDesign(string state)
        {
            var p = ByName(state);

            // Present, but nowhere near a text-contrast ratio; all three states sit in a narrow band.
            var visibility = Contrast(p.Selection, p.PanelBg);
            visibility.ShouldBeGreaterThan(1.15);
            visibility.ShouldBeLessThan(1.6);

            // Which is what makes BodyText the required choice on a selected row.
            Contrast(p.BodyText, p.Selection).ShouldBeGreaterThanOrEqualTo(state == "Night" ? 3.4 : 4.5);
        }

        [Fact]
        public void NightDimTextOnSelectionIsKnowinglyBelowTheFloor()
        {
            var p = GuiTheme.NightPalette;

            Contrast(p.DimText, p.Selection).ShouldBeLessThan(3.4);
            Contrast(p.BodyText, p.Selection).ShouldBeGreaterThanOrEqualTo(3.4);
        }

        // A filled semantic chip takes ink from its FILL, never a text role. The bug this pins shipped in
        // the chrome sweep: Connect All fills with Success and labelled itself DimText, which measured
        // 1.4:1 on the Dark green. Any FIXED ink is wrong too, because a semantic fill's lightness flips
        // between states, so the check is that InkOn's answer clears AA on the fill in every state.
        [Theory]
        [InlineData("Success")]
        [InlineData("Warn")]
        [InlineData("Error")]
        [InlineData("Info")]
        public void InkOnAFilledChipIsLegibleAgainstThatFill(string fillRole)
        {
            foreach (var state in new[] { "Light", "Dark", "Night" })
            {
                var fill = Role(ByName(state), fillRole);
                var ratio = Contrast(GuiTheme.InkOn(fill), fill);

                ratio.ShouldBeGreaterThanOrEqualTo(
                    4.5, $"{state}: ink on the {fillRole} fill is {ratio:F2}:1");
            }
        }

        // The home board's status dot is a THREE-way mark -- offline / online / running, drawn from
        // DimText / Success / Info -- so those three must be three colours. Leaving Success to its
        // accent fallback shipped a real regression: in Dark, Info IS Accent, so online and running
        // drew the identical dot and the board silently lost a state. The fallback is right only
        // where the green channel is unavailable, and that is Night alone (below).
        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void SuccessIsItsOwnMarkWhereThereIsGreenToSpend(string state)
        {
            var p = ByName(state);

            p.Success.ShouldNotBe(p.Info);
            p.Success.ShouldNotBe(p.Accent);
            p.Success.ShouldNotBe(p.DimText);
            Contrast(p.Success, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5);
        }

        // ...and in Night it deliberately IS the accent. The mode's whole point is that green cannot
        // be spent, so a positive mark has to borrow a hue that exists rather than invent one.
        [Fact]
        public void NightSuccessBorrowsTheAccentBecauseGreenIsUnavailable()
            => GuiTheme.NightPalette.Success.ShouldBe(GuiTheme.NightPalette.Accent);

        // #2125: the button that starts something is the brand's accent, solid, so it outranks the selected segment's
        // mix and is never the green of a state. Its label must hold while the pointer is on it too: the 55 % mix the
        // green had, taken to the orange, falls under 4.5:1 once hovered, which is why the fill is the full accent.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void TheGoButtonIsTheAccentAndCarriesItsLabelAtRestAndHovered(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");

                var fill = GuiTheme.GoButtonBg;
                fill.ShouldBe(GuiTheme.Palette.Accent);
                fill.ShouldNotBe(GuiTheme.Chosen.Fill);
                if (state != "Night")
                {
                    fill.ShouldNotBe(GuiTheme.Palette.Success);
                }

                Contrast(GuiTheme.GoButtonInk, fill).ShouldBeGreaterThanOrEqualTo(4.5, $"{state}: at rest");
                var hovered = GuiTheme.Hover(fill);
                Contrast(GuiTheme.GoButtonInk, hovered).ShouldBeGreaterThanOrEqualTo(4.5, $"{state}: hovered");

                // A control's edge against what it sits on: the top bar (Connect All) and a panel.
                Contrast(fill, GuiTheme.Palette.HeaderBg).ShouldBeGreaterThanOrEqualTo(3.0, $"{state}: on the header");
                Contrast(fill, GuiTheme.Palette.PanelBg).ShouldBeGreaterThanOrEqualTo(3.0, $"{state}: on a panel");
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // The rail's active-tab bar is a mark: it has to stand off the active plate it is drawn on and the
        // rail beside it, and at night it may spend no blue.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void TheRailAccentStandsOffTheActivePlateAndTheRail(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");

                var mark = GuiTheme.RailAccent;
                mark.ShouldBe(GuiTheme.Palette.Accent);
                Contrast(mark, GuiTheme.Palette.Selection).ShouldBeGreaterThanOrEqualTo(3.0, $"{state}: on the active plate");
                Contrast(mark, GuiTheme.Palette.PanelBg).ShouldBeGreaterThanOrEqualTo(3.0, $"{state}: on the rail");
                if (state == "Night")
                {
                    mark.Blue.ShouldBe((byte)0);
                }
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // C2c introduced DERIVED fills (Mix of two roles) for buttons, alt rows and the sky ramp. A
        // derived colour can land anywhere, so its label needs the same guarantee a stated role gets,
        // and only InkOn can give it: the mix moves with the theme, so no fixed ink can be right.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void EveryDerivedButtonFillCanCarryItsLabel(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");

                (string Name, RGBAColor32 Fill)[] fills =
                [
                    ("NeutralButtonBg", GuiTheme.NeutralButtonBg),
                    ("Chosen", GuiTheme.Chosen.Fill),
                    ("GoButtonBg", GuiTheme.GoButtonBg),
                    ("DangerButtonBg", GuiTheme.DangerButtonBg),
                ];

                foreach (var (name, fill) in fills)
                {
                    var ratio = Contrast(GuiTheme.InkOn(fill), fill);
                    ratio.ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"{state}: ink on {name} is {ratio:F2}:1");
                }

                // One is labelled with an ink of its own; so is what is chosen (WhatIsChosenIsReadAtRestAndUnderThePointer).
                Contrast(GuiTheme.Palette.BodyText, GuiTheme.DangerButtonBg).ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"{state}: a danger button's words");
            }
            finally
            {
                // Static app state: hand it back the way every other test expects to find it.
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // A phase is written on its colour in the session's pill and on its bar in the timeline, a mode on its colour in the pill that opens
        // the mode menu. Each was the body text, which the dim ones carried at 1.0:1 to 3.6:1.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void EveryPhaseAndModeIsReadOnItsColour(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");

                foreach (var phase in Enum.GetValues<SessionPhase>())
                {
                    var color = LiveSessionActions.PhaseColor(phase);
                    Contrast(GuiTheme.InkOn(color), color).ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"{state}: {phase}");
                }

                foreach (var mode in Enum.GetValues<LiveSessionMode>())
                {
                    var color = LiveSessionActions.ModeColor(mode);
                    var ink = GuiTheme.InkOn(color);
                    Contrast(ink, color).ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"{state}: {mode}");
                    Contrast(ink, GuiTheme.HoverAwayFrom(ink, color)).ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"{state}: {mode} under the pointer");
                }
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // The colours of cameras, axes and targets are picked for lines, and a word in one stands on whatever panel it comes to.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void AWordKeepsItsColourAsFarAsItIsRead(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");
                var palette = GuiTheme.Palette;

                RGBAColor32[] inks =
                [
                    new RGBAColor32(0x44, 0x88, 0xff, 0xff), new RGBAColor32(0x44, 0xcc, 0x44, 0xff), new RGBAColor32(0xff, 0x88, 0x44, 0xff),
                    new RGBAColor32(38, 70, 83, 0xff), palette.DimText, palette.Accent, palette.Warn, palette.Error,
                ];
                foreach (var fill in new[] { palette.PanelBg, palette.ContentBg, palette.Separator, palette.Selection, GuiTheme.SkyBand(0.09f) })
                {
                    var pole = GuiTheme.InkOn(fill);
                    foreach (var ink in inks)
                    {
                        var read = GuiTheme.ReadableInk(fill, ink);
                        Contrast(read, fill).ShouldBeGreaterThanOrEqualTo(GuiTheme.WordContrast, $"{state}: {ink} on {fill}");
                        if (Contrast(ink, fill) >= GuiTheme.WordContrast)
                        {
                            read.ShouldBe(ink, $"{state}: read on {fill} as it is");
                            continue;
                        }

                        // No further than it must: a step less and it is not read.
                        var steps = Enumerable.Range(1, 10).First(step => GuiTheme.Mix(ink, pole, step / 10f) == read);
                        Contrast(GuiTheme.Mix(ink, pole, (steps - 1) / 10f), fill).ShouldBeLessThan(GuiTheme.WordContrast, $"{state}: {ink} on {fill}");
                    }
                }

                // A fill that carries no ink gives the best there is: at night a wash of the accent, which is why nothing stands on one there.
                var wash = GuiTheme.Mix(palette.PanelBg, palette.Accent, 0.55f);
                GuiTheme.ReadableInk(wash, palette.BodyText).ShouldBe(state == "Night" ? GuiTheme.InkOn(wash) : palette.BodyText);
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // The twilight ramp has ONE job beyond looking like sky: civil must read brighter than nautical,
        // which must read brighter than astronomical. That ordering is why SkyBand is anchored on black
        // rather than on ContentBg -- anchoring on the page inverts it in Light, where "further from the
        // ground" means darker, so civil twilight would render darker than astronomical in one state.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void TheTwilightRampKeepsItsOrderingInEveryState(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");

                var civil = Luminance(GuiTheme.SkyBand(0.26f));
                var nautical = Luminance(GuiTheme.SkyBand(0.19f));
                var astro = Luminance(GuiTheme.SkyBand(0.13f));

                civil.ShouldBeGreaterThan(nautical, $"{state}: civil twilight must be the brightest band");
                nautical.ShouldBeGreaterThan(astro, $"{state}: nautical must sit above astronomical");

                // And labels over that sky stay legible, which BodyText could not manage: it is near-black
                // in Light, where the plot is still a dark sky panel.
                Contrast(GuiTheme.SkyInk(), GuiTheme.SkyBand(0.09f)).ShouldBeGreaterThanOrEqualTo(4.5);
            }
            finally
            {
                // Static app state: hand it back the way every other test expects to find it.
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // An alternate row must be VISIBLE against the panel and still subtle enough not to read as a
        // selection. Deriving it (halfway to ContentBg) is what makes it correct in both directions:
        // darker than the panel on a dark ground, lighter on a light one, with nobody picking a sign.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void AnAlternateRowIsVisibleButQuieterThanASelection(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");

                var banding = Contrast(GuiTheme.AltRowBg, GuiTheme.Palette.PanelBg);
                banding.ShouldBeGreaterThan(1.0, $"{state}: the alt row is indistinguishable from the panel");
                banding.ShouldBeLessThan(Contrast(GuiTheme.Palette.Selection, GuiTheme.Palette.PanelBg) + 0.15);

                Contrast(GuiTheme.Palette.BodyText, GuiTheme.AltRowBg)
                    .ShouldBeGreaterThanOrEqualTo(state == "Night" ? 3.4 : 4.5);
            }
            finally
            {
                // Static app state: hand it back the way every other test expects to find it.
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        private static UiThemeState ByState(string state) => state switch
        {
            "Light" => UiThemeState.Light,
            "Dark" => UiThemeState.Dark,
            "Night" => UiThemeState.Night,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "unknown state"),
        };

        // NightSpendsNoBlueAtAll below checks the palette's stated roles, and that was not enough: a
        // DERIVED colour can reintroduce the channel the roles carefully avoid. It did. SkyInk was
        // InkOn(sky), InkOn returns whichever of white or near-black measures better, and against a
        // dark plot that is always white, so Night's chart title rendered pure white -- full blue AND
        // full green, on the one screen whose whole purpose is to spend neither. The user caught it in
        // a screenshot. Everything derived is therefore checked here too.
        [Fact]
        public void NightSpendsNoBlueInAnyDERIVEDColourEither()
        {
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);

                (string Name, RGBAColor32 Value)[] derived =
                [
                    ("AltRowBg", GuiTheme.AltRowBg),
                    ("NeutralButtonBg", GuiTheme.NeutralButtonBg),
                    ("Chosen.Fill", GuiTheme.Chosen.Fill),
                    ("Chosen.Lit", GuiTheme.Chosen.Lit),
                    ("Chosen.Ink", GuiTheme.Chosen.Ink),
                    ("GoButtonBg", GuiTheme.GoButtonBg),
                    ("DangerButtonBg", GuiTheme.DangerButtonBg),
                    ("SkyInk", GuiTheme.SkyInk()),
                    ("SkyBand(0.05)", GuiTheme.SkyBand(0.05f)),
                    ("SkyBand(0.13)", GuiTheme.SkyBand(0.13f)),
                    ("SkyBand(0.19)", GuiTheme.SkyBand(0.19f)),
                    ("SkyBand(0.26)", GuiTheme.SkyBand(0.26f)),
                    ("InkOn(Success)", GuiTheme.InkOn(GuiTheme.Palette.Success)),
                    ("InkOn(Warn)", GuiTheme.InkOn(GuiTheme.Palette.Warn)),
                    ("InkOn(Error)", GuiTheme.InkOn(GuiTheme.Palette.Error)),
                    ("InkOn(DimText)", GuiTheme.InkOn(GuiTheme.Palette.DimText)),
                    ("InkOn(ContentBg)", GuiTheme.InkOn(GuiTheme.Palette.ContentBg)),
                    .. Enum.GetValues<SessionPhase>().Select(p => ($"PhaseColor({p})", LiveSessionActions.PhaseColor(p))),
                    .. Enum.GetValues<LiveSessionMode>().Select(m => ($"ModeColor({m})", LiveSessionActions.ModeColor(m))),
                ];

                foreach (var (name, value) in derived)
                {
                    value.Blue.ShouldBe((byte)0, $"Night: {name} spends blue");
                }

                // And the sky panel's ink is still readable, which is the constraint that made the
                // white fallback tempting in the first place.
                Contrast(GuiTheme.SkyInk(), GuiTheme.SkyBand(0.09f)).ShouldBeGreaterThanOrEqualTo(3.4);
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // By day the fill of what is chosen is a wash of the accent. The accent on it is 2.3:1, and that is what the planetary panel wrote a chosen filter, planet
        // and depth in. At night no ink of the palette reads on such a wash, so there it is a dark fill, and the accent round it and on it says that it is chosen.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void WhatIsChosenIsReadAtRestAndUnderThePointer(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");
                var palette = GuiTheme.Palette;
                var chosen = GuiTheme.Chosen;

                chosen.Lit.ShouldNotBe(chosen.Fill, $"{state}: it lights under the pointer");
                Contrast(chosen.Ink, chosen.Fill).ShouldBeGreaterThanOrEqualTo(4.5, state);
                Contrast(chosen.Ink, chosen.Lit).ShouldBeGreaterThanOrEqualTo(4.5, $"{state}: under the pointer");
                if (state == "Night")
                {
                    chosen.Ink.ShouldBe(palette.Accent);
                    var edge = chosen.Edge.ShouldNotBeNull();
                    edge.ShouldBe(palette.Accent);
                    // The fill says nothing there, so the edge is seen on the fill and on everything a choice stands on.
                    foreach (var ground in new[] { chosen.Fill, palette.ContentBg, palette.PanelBg, palette.HeaderBg, palette.Separator, GuiTheme.AltRowBg })
                    {
                        Contrast(edge, ground).ShouldBeGreaterThanOrEqualTo(3.0, $"the edge on {ground}");
                    }

                    // A button to press has an edge too, only 2:1 away in colour: the form tells them apart.
                    chosen.EdgeWidth.ShouldBeGreaterThan(GuiTheme.Metrics.ControlEdgeWidth);
                }
                else
                {
                    chosen.Edge.ShouldBeNull($"{state}: the fill says it");
                    Contrast(chosen.Ink, chosen.Fill).ShouldBe(Math.Max(Contrast(palette.BodyText, chosen.Fill), Contrast(palette.ContentBg, chosen.Fill)));
                    Contrast(chosen.Ink, chosen.Fill).ShouldBeGreaterThan(Contrast(palette.HeaderText, chosen.Fill), $"{state}: the accent on its own wash");
                    Contrast(chosen.Ink, chosen.Lit).ShouldBeGreaterThan(Contrast(chosen.Ink, chosen.Fill), $"{state}: a hover takes nothing from the words");
                }
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // An edge or a ring round a control says one of two things at night, that it is chosen or that the keyboard is on it. Both were the accent.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        [InlineData("Night")]
        public void TheKeyboardsRingIsNotTheEdgeOfWhatIsChosen(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");
                var palette = GuiTheme.Palette;

                foreach (var ground in new[] { palette.ContentBg, palette.PanelBg, palette.HeaderBg })
                {
                    Contrast(palette.Focus, ground).ShouldBeGreaterThanOrEqualTo(3.0, $"{state}: the ring on {ground}");
                }

                if (GuiTheme.Chosen.Edge is { } edge)
                {
                    HueGap(palette.Focus, edge).ShouldBeGreaterThanOrEqualTo(15.0, $"{state}: focus {Hue(palette.Focus):F1}, chosen {Hue(edge):F1}");
                    Contrast(palette.Focus, edge).ShouldBeGreaterThanOrEqualTo(1.5, $"{state}: and brighter, for an eye that sees one hue");
                }
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // Everything the panel offers to choose, with something chosen of each: the filter in the beam, the planet and the stream's depth.
        // Every word and mark of it is asked for its contrast with the fill it stands on, at rest and under the pointer.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        public void WhatIsChosenOnThePlanetaryPanelIsReadByDay(string state)
        {
            try
            {
                GuiTheme.Apply(ByState(state), desktopIsDark: state != "Light");
                var telemetry = PlanetaryControlPanelTests.Rig with
                {
                    FilterWheelConnected = true,
                    FilterName = "Green",
                    FilterPosition = 2,
                    FilterSlots = ["Luminance", "Red", "Green", "Blue"],
                };
                using var renderer = new RgbaImageRenderer((uint)PlanetaryControlPanel.BaseWidth, 1400);
                var host = new PlanetaryControlPanelTests.Host(renderer) { DpiScale = 1f, FontPath = AppFace.Text };
                var (panel, capture) = (new PlanetaryControlPanel(), new NodePlanetaryCapture());
                var bounds = new RectF32(0f, 0f, PlanetaryControlPanel.BaseWidth, 1400f);
                host.Paint(panel, capture, telemetry, bus: null, bounds);
                host.Press("PlanetSaturn");
                host.Paint(panel, capture, telemetry, bus: null, bounds);

                var nodes = new List<Layout.ArrangedNode<float>>();
                host.CollectPaintedNodes(nodes);
                foreach (var chosen in new[] { "Filter2", "PlanetSaturn", "Depth16" })
                {
                    var control = nodes.Single(n => n.Node.Hit is HitResult.ButtonHit hit && hit.Action == chosen).Node;
                    var inked = Inked(control, ground: []).ToList();
                    inked.ShouldNotBeEmpty(chosen);
                    foreach (var (content, ink, fills) in inked)
                    {
                        fills.ShouldNotBeEmpty($"{chosen}: {content} stands on a fill");
                        foreach (var fill in fills)
                        {
                            Contrast(ink, fill).ShouldBeGreaterThanOrEqualTo(content is Layout.Content.Icon ? 3.0 : 4.5, $"{state}, {chosen}: {content} on {fill}");
                        }
                    }
                }
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }

            // Every text and mark under a node, with its ink and the fills it is drawn on: those of the nearest node that has one.
            static IEnumerable<(Layout.Content Content, RGBAColor32 Ink, RGBAColor32[] Fills)> Inked(Layout.Node node, RGBAColor32[] ground)
            {
                RGBAColor32[] fills = node.Background is { } rest ? node.HoverBackground is { } hovered ? [rest, hovered] : [rest] : ground;
                return node switch
                {
                    Layout.Node.Leaf { Content: Layout.Content.Text text } => [(text, text.Color, fills)],
                    Layout.Node.Leaf { Content: Layout.Content.Icon icon } => [(icon, icon.Color, fills)],
                    Layout.Node.Stack stack => stack.Children.SelectMany(child => Inked(child, fills)),
                    _ => [],
                };
            }
        }

        // The planetary capture panel's scroll bar is drawn by DIR.Lib in colours the panel states, since 11.25; left
        // to DIR.Lib's defaults it was blue-grey on every theme, Night included (#1635 review round 1, B1).
        [Fact]
        public void ThePlanetaryPanelsScrollBarSpendsNoBlueAtNight()
        {
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
                var panel = new PlanetaryControlPanel();

                panel.Build(new NodePlanetaryCapture(), PreviewOTATelemetry.Unknown, default, bus: null);

                panel.Scroll.TrackColor.ShouldBe(GuiTheme.Palette.Separator);
                panel.Scroll.ThumbColor.ShouldBe(GuiTheme.Palette.SeparatorStrong);
                panel.Scroll.TrackColor.Blue.ShouldBe((byte)0);
                panel.Scroll.ThumbColor.Blue.ShouldBe((byte)0);
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // The panel scrolls in most windows, and its bar lay on the right side of the ring round the recenter choice, whole on the other three (2026-12-23).
        [Theory]
        [InlineData(1f)]
        [InlineData(1.5f)]
        public void TheRingRoundTheRecenterChoiceIsWholeBesideTheScrollBar(float scale)
        {
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
                using var renderer = new RgbaImageRenderer((uint)(PlanetaryControlPanel.BaseWidth * scale), (uint)(700 * scale));
                var host = new PlanetaryControlPanelTests.Host(renderer) { DpiScale = scale, FontPath = AppFace.Text };
                host.Ui.KeyboardListId = PlanetaryControlPanel.RecenterListId;
                var panel = new PlanetaryControlPanel();

                host.Paint(panel, new NodePlanetaryCapture(), PlanetaryControlPanelTests.Rig, bus: null, new RectF32(0f, 0f, renderer.Width, renderer.Height));

                panel.Scroll.MaxOffset.ShouldBeGreaterThan(0f, "the panel is higher than its window, so its bar shows");
                var segment = host.GetRegisteredRegions().First(static r => r.Result is HitResult.ListItemHit { ListId: PlanetaryControlPanel.RecenterListId });
                var (pixels, width, y) = (renderer.Surface.Pixels, (int)renderer.Width, (int)(segment.Y + segment.Height / 2f));
                // The ring's amber, all but the faint pixel a curve may leave beside it; the accent has less than half its green.
                var ring = Enumerable.Range(0, width).Select(x => (y * width + x) * 4).Count(at => pixels[at] >= 0xd0 && pixels[at + 1] is >= 0x90 and <= 0xb0 && pixels[at + 2] < 0x10);
                ring.ShouldBe(2 * (int)MathF.Round(GuiTheme.Metrics.FocusRingWidth * scale), "across the middle of the control the ring is met twice, each time in its whole width");
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // A menu longer than its room scrolls, in a list the library builds: its bar takes the colours from the same place as every other list's.
        [Fact]
        public void AMenusScrollBarTakesThePalettesColours()
        {
            var bar = GuiTheme.Themed(new DropdownMenuState<string>()).Scroll;

            (bar.TrackColor, bar.ThumbColor).ShouldBe((GuiTheme.Palette.Separator, GuiTheme.Palette.SeparatorStrong));
        }

        // The rule Night exists to keep: blue is the most rod-stimulating channel per unit radiance
        // (V' ~0.61 at the sRGB blue primary against ~0.0155 at red), so it is zero everywhere. A
        // single stray blue component would undo the mode's whole purpose while still looking red.
        [Fact]
        public void NightSpendsNoBlueAtAll()
        {
            var p = GuiTheme.NightPalette;

            RGBAColor32[] roles =
            [
                p.ContentBg, p.PanelBg, p.HeaderBg, p.Separator, p.SeparatorStrong,
                p.BodyText, p.DimText, p.HeaderText,
                p.Accent, p.AccentAlt, p.Selection, p.Focus,
                p.Info, p.Warn, p.Error, p.Success,
            ];

            foreach (var role in roles)
            {
                role.Blue.ShouldBe((byte)0);
            }
        }

        // Green carries 71.5% of relative luminance, so a true amber warn out-shouts a red error --
        // the reason Warn is a burnt orange here rather than the amber it is in Dark. If someone
        // "corrects" it back toward amber this goes red.
        [Fact]
        public void NightErrorOutshoutsWarn()
            => Luminance(GuiTheme.NightPalette.Error)
                .ShouldBeGreaterThan(Luminance(GuiTheme.NightPalette.Warn));

        // The second chart trace must not be drawn in the warning colour. Ember's own Night had
        // AccentAlt == Warn, which is invisible in a swatch row and obvious on a two-trace graph.
        [Fact]
        public void NightAccentAltDoesNotCollideWithWarn()
            => GuiTheme.NightPalette.AccentAlt.ShouldNotBe(GuiTheme.NightPalette.Warn);

        // Red on black caps at 5.25:1, so the whole Night ladder lives under that ceiling. Body
        // still clears AA; DimText provably cannot also clear it AND stay distinguishable from body,
        // which is why the rule is "anything that must be read uses BodyText".
        [Fact]
        public void NightBodyClearsAaAndDimIsDeliberatelyBelowIt()
        {
            var p = GuiTheme.NightPalette;
            var body = Contrast(p.BodyText, p.PanelBg);
            var dim = Contrast(p.DimText, p.PanelBg);

            body.ShouldBeGreaterThanOrEqualTo(4.5);
            body.ShouldBeLessThan(5.3);          // the red-on-black ceiling, not a target
            dim.ShouldBeLessThan(body);          // still reads as secondary
            dim.ShouldBeGreaterThanOrEqualTo(3.0);
        }

        private static double Hue(RGBAColor32 c)
        {
            double r = c.Red / 255.0, g = c.Green / 255.0, b = c.Blue / 255.0;
            var max = Math.Max(r, Math.Max(g, b));
            var d = max - Math.Min(r, Math.Min(g, b));
            if (d == 0)
            {
                return 0;
            }

            var h = max == r ? ((g - b) / d) % 6 : max == g ? ((b - r) / d) + 2 : ((r - g) / d) + 4;
            return ((h * 60) + 360) % 360;
        }

        private static double HueGap(RGBAColor32 a, RGBAColor32 b)
        {
            var d = Math.Abs(Hue(a) - Hue(b));
            return Math.Min(d, 360 - d);
        }

        // The logo's sharp is #e04a00 (NightPalette.BodyText, --mark on the site). The accent that runs through the UI
        // is that orange in every palette, not the blue it was in Light and Dark (#2025). Ten degrees is the family:
        // Light's #b83c00 is the same hue, Dark's #ff5e00 sits 2 degrees off, and the old blue was 190 away.
        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void TheAccentIsTheLogosOrangeFamily(string state)
        {
            var logo = new RGBAColor32(0xe0, 0x4a, 0x00, 0xff);
            var p = ByName(state);

            HueGap(p.Accent, logo).ShouldBeLessThanOrEqualTo(10.0, $"{state}: Accent {Hue(p.Accent):F1} degrees, the logo {Hue(logo):F1}");
            HueGap(p.Accent, GuiTheme.NightPalette.Accent).ShouldBeLessThanOrEqualTo(10.0);
        }

        // An orange accent next to an orange warning reads a highlighted control as a warning, which is why Warn was
        // re-hued towards yellow (#2025). The bounds come from the values and are set just under them, so a drift back
        // fails: the old Warn (Light #8a5000, Dark #e8a33c, both near 36 degrees) was only 16 and 11 degrees from the
        // new Accent, under the 25 here. Accent and Error (the red end) are the closest pair, 15 degrees in Light and
        // 18 in Dark, which is why Error also differs in lightness and saturation and why severity carries a form cue
        // as well as hue; the bound is the least that still separates them.
        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void AccentWarnAndErrorStayApartByHue(string state)
        {
            var p = ByName(state);

            HueGap(p.Accent, p.Warn).ShouldBeGreaterThanOrEqualTo(25.0, $"{state}: Accent {Hue(p.Accent):F1}, Warn {Hue(p.Warn):F1}");
            HueGap(p.Accent, p.Error).ShouldBeGreaterThanOrEqualTo(15.0, $"{state}: Accent {Hue(p.Accent):F1}, Error {Hue(p.Error):F1}");
            HueGap(p.Warn, p.Error).ShouldBeGreaterThanOrEqualTo(35.0, $"{state}: Warn {Hue(p.Warn):F1}, Error {Hue(p.Error):F1}");
        }

        // Info is its own blue, not the accent: SkyBand draws the twilight ramp from its hue, and the home board's dot
        // needs Info, Success and DimText three ways apart.
        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void InfoIsNotTheAccentAndStaysBlue(string state)
        {
            var p = ByName(state);

            p.Info.ShouldNotBe(p.Accent);
            Hue(p.Info).ShouldBeInRange(190.0, 230.0, $"{state}: Info is {Hue(p.Info):F1} degrees");
            HueGap(p.Info, p.Accent).ShouldBeGreaterThan(120.0);
        }

        // The text an EquipmentTab draws on the accent's mixes: BodyText on Mix(PanelBg, Accent, 0.45) (the edit and
        // cycle buttons), on Mix(.., 0.55) (GuiTheme.Chosen, the segmented control, Create Profile) and on
        // Mix(.., Warn, 0.5) (the Force pill). At rest each must clear AA. A pointer over one mixes it 16% towards
        // the ink, which lightens a dark fill and so costs a dark theme contrast; Dark's Primary hover is 4.09:1,
        // under AA, and the floors below are what each measures, because the accent cannot be both 4.5:1 on HeaderBg
        // and dark enough to hold 4.5:1 hovered (no orange clears both). It was 2.90:1 as the blue, so it is a gain,
        // recorded as a floor rather than hidden.
        [Theory]
        [MemberData(nameof(DaylightStates))]
        public void BodyTextIsLegibleOnTheAccentAndWarnMixesAtRestAndHovered(string state)
        {
            var p = ByName(state);

            (string Name, RGBAColor32 Fill, double HoverFloor)[] fills =
            [
                ("Edit (Accent .45)", GuiTheme.Mix(p.PanelBg, p.Accent, 0.45f), 4.5),
                ("Primary (Accent .55)", GuiTheme.Mix(p.PanelBg, p.Accent, 0.55f), 4.0),
                ("Force (Warn .5)", GuiTheme.Mix(p.PanelBg, p.Warn, 0.5f), 3.2),
            ];

            foreach (var (name, fill, hoverFloor) in fills)
            {
                var rest = Contrast(p.BodyText, fill);
                var hover = Contrast(p.BodyText, GuiTheme.Hover(fill, p.BodyText));

                rest.ShouldBeGreaterThanOrEqualTo(4.5, $"{state}: BodyText on {name} is {rest:F2}:1");
                hover.ShouldBeGreaterThanOrEqualTo(hoverFloor, $"{state}: BodyText on {name} hovered is {hover:F2}:1");
            }
        }

        // Night is out of scope for the accent change (#2025) and is a dark-adaptation palette with constraints of its
        // own, so every role is pinned to its exact value: a recolour of Light or Dark that touched it would be caught
        // here, not by a screenshot. The roles it does not state (HeaderText, Success) fall back to Accent.
        [Fact]
        public void NightPaletteIsPinnedToItsExactValues()
        {
            var p = GuiTheme.NightPalette;

            static RGBAColor32 Rgb(byte r, byte g, byte b) => new(r, g, b, 0xff);

            p.ContentBg.ShouldBe(Rgb(0x00, 0x00, 0x00));
            p.PanelBg.ShouldBe(Rgb(0x0c, 0x04, 0x00));
            p.HeaderBg.ShouldBe(Rgb(0x18, 0x08, 0x00));
            p.Separator.ShouldBe(Rgb(0x2e, 0x12, 0x00));
            p.SeparatorStrong.ShouldBe(Rgb(0x4d, 0x1e, 0x00));
            p.BodyText.ShouldBe(Rgb(0xe0, 0x4a, 0x00));
            p.DimText.ShouldBe(Rgb(0xb8, 0x3c, 0x00));
            p.Accent.ShouldBe(Rgb(0xff, 0x6a, 0x00));
            p.AccentAlt.ShouldBe(Rgb(0xa8, 0x3c, 0x00));
            p.Selection.ShouldBe(Rgb(0x3a, 0x10, 0x00));
            p.Info.ShouldBe(Rgb(0xe0, 0x4a, 0x00));
            p.Warn.ShouldBe(Rgb(0xcc, 0x5c, 0x00));
            p.Error.ShouldBe(Rgb(0xff, 0x15, 0x00));
            p.HeaderText.ShouldBe(p.Accent);
            p.Focus.ShouldBe(Rgb(0xff, 0xb0, 0x00));
            p.Success.ShouldBe(p.Accent);
            p.ColorGlyphTint.ShouldNotBeNull();
            p.ColorGlyphTint.Value.Dark.ShouldBe(p.ContentBg);
            p.ColorGlyphTint.Value.Bright.ShouldBe(p.Accent);
            p.ColorGlyphTint.Value.Dark.Blue.ShouldBe((byte)0);
            p.ColorGlyphTint.Value.Bright.Blue.ShouldBe((byte)0);
        }

        [Fact]
        public void LightAndDarkStateNoColourGlyphTint()
        {
            GuiTheme.LightPalette.ColorGlyphTint.ShouldBeNull();
            GuiTheme.DarkPalette.ColorGlyphTint.ShouldBeNull();
        }

        [Fact]
        public void IsDarkAgreesWithTheStates()
        {
            GuiTheme.LightPalette.IsDark.ShouldBeFalse();
            GuiTheme.DarkPalette.IsDark.ShouldBeTrue();
            GuiTheme.NightPalette.IsDark.ShouldBeTrue();
        }

        // A desktop has no way to ask for dark adaptation, so inferring Night from "the OS is dark"
        // would drop an observer into red chrome at their desk.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SystemNeverResolvesToNight(bool desktopIsDark)
            => GuiTheme.Resolve(UiThemeState.System, desktopIsDark)
                .ShouldBe(desktopIsDark ? GuiTheme.DarkPalette : GuiTheme.LightPalette);

        // Apply reports whether the palette MOVED, which is what lets a consumer rebuild anything it
        // projects from the palette only then instead of every frame.
        [Fact]
        public void ApplyReportsOnlyRealChanges()
        {
            try
            {
                // Establish a known starting palette without asserting on the return value: the
                // suite's entry state is Dark, so an Apply(Dark) here would legitimately report no
                // change and the assertions below would be testing the wrong transition.
                GuiTheme.Apply(UiThemeState.Light, desktopIsDark: false);
                GuiTheme.Palette.ShouldBe(GuiTheme.LightPalette);

                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true).ShouldBeTrue();
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true).ShouldBeFalse();

                // System + a dark desktop resolves to the same palette Dark did, so nothing moved
                // even though the STATE did.
                GuiTheme.Apply(UiThemeState.System, desktopIsDark: true).ShouldBeFalse();
                GuiTheme.State.ShouldBe(UiThemeState.System);

                GuiTheme.Apply(UiThemeState.System, desktopIsDark: false).ShouldBeTrue();
                GuiTheme.Palette.ShouldBe(GuiTheme.LightPalette);

                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: false).ShouldBeTrue();
                GuiTheme.Palette.ShouldBe(GuiTheme.NightPalette);
            }
            finally
            {
                // Static app state: hand it back the way every other test expects to find it.
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // F12 (SharpCap's night-vision key). Toggling off must return to where Night was entered
        // FROM, not to a fixed default: an observer who plans in Light by day would otherwise be
        // dumped into Dark at dawn by a key they pressed to get OUT of a mode.
        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        public void NightTogglesOnAndBackToWhereItCameFrom(string from)
        {
            try
            {
                var origin = from == "Light" ? UiThemeState.Light : UiThemeState.Dark;
                GuiTheme.Apply(origin, desktopIsDark: origin == UiThemeState.Dark);

                GuiTheme.ToggleNight().ShouldBeTrue();
                GuiTheme.State.ShouldBe(UiThemeState.Night);
                GuiTheme.Palette.ShouldBe(GuiTheme.NightPalette);

                GuiTheme.ToggleNight().ShouldBeTrue();
                GuiTheme.State.ShouldBe(origin);
                GuiTheme.Palette.ShouldBe(ByName(from));
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // System is a state, not a palette, so toggling out of Night must restore the STATE -- if it
        // restored the resolved palette instead, a rig left on System would be pinned to whatever the
        // desktop happened to be at the moment F12 was first pressed.
        [Fact]
        public void TogglingOutOfNightRestoresSystemAsAState()
        {
            try
            {
                GuiTheme.Apply(UiThemeState.System, desktopIsDark: true);

                GuiTheme.ToggleNight().ShouldBeTrue();
                GuiTheme.State.ShouldBe(UiThemeState.Night);

                // Palette does not move (System + dark desktop already resolved to DarkPalette), but
                // the STATE does -- which is exactly the case a palette-only check would miss.
                GuiTheme.ToggleNight().ShouldBeTrue();
                GuiTheme.State.ShouldBe(UiThemeState.System);
                GuiTheme.Palette.ShouldBe(GuiTheme.DarkPalette);
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // The viewer follows the shared state rather than holding a second scheme, which is what
        // makes it go Night with everything else.
        [Fact]
        public void ViewerThemeFollowsTheSharedPalette()
        {
            try
            {
                GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
                ViewerTheme.Palette.ShouldBe(GuiTheme.NightPalette);
                // Its own metrics stay its own: an 18px base font against the GUI's 14px.
                ViewerTheme.Metrics.BaseFontSize.ShouldBe(18f);
                GuiTheme.Metrics.BaseFontSize.ShouldBe(14f);
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }

        // Four clicks return you to where you started, which is the property that makes a cycler
        // usable at all: every state is reachable and none is a dead end.
        [Fact]
        public void TheCycleVisitsAllFourStatesAndComesBack()
        {
            var seen = new[]
            {
                UiThemeState.System.Next(),
                UiThemeState.System.Next().Next(),
                UiThemeState.System.Next().Next().Next(),
                UiThemeState.System.Next().Next().Next().Next(),
            };

            seen.ShouldBe([UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night, UiThemeState.System]);
        }

        // The composition invariant between the two theme controls. Night is entered from the CYCLER
        // here, so the remembered "state before Night" has to come from the cycler too -- otherwise F12
        // restores whatever the last toggle recorded, which is stale exactly when both are used, and the
        // observer who cycled into Night at the mount is dropped somewhere they never chose.
        [Fact]
        public void CyclingIntoNightIsWhatF12ThenRestoresFrom()
        {
            try
            {
                GuiTheme.Apply(UiThemeState.Light, desktopIsDark: false);

                GuiTheme.CycleTheme();
                GuiTheme.State.ShouldBe(UiThemeState.Dark);

                GuiTheme.CycleTheme();
                GuiTheme.State.ShouldBe(UiThemeState.Night);

                GuiTheme.ToggleNight();
                GuiTheme.State.ShouldBe(UiThemeState.Dark, "F12 returns to where the CYCLE entered Night");
            }
            finally
            {
                GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
            }
        }
    }
}
