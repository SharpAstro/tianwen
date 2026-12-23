using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Session tab's preferences as DSN-1 v4's "Session settings" screen draws them, read off the CPU renderer: each row is
/// a full name, a line saying what it does and its control at the right edge; the three ON/OFF fields are Regular
/// switches whose own press flips the configuration and a press on the row or its words never does; a running session
/// locks the page behind a Warn banner with the switches' values kept; the switch follows the palette in Dark, Light and
/// Night. In the ThemeCollection because the colour cases call <see cref="GuiTheme.Apply"/>, which is process-wide state.
/// </summary>
[Collection(ThemeCollection.Name)]
public class SessionSettingsSwitchTests
{
    private const int Width = 900;

    // Tall enough that the whole form is on the surface: a row scrolled out is not painted, and its switch not registered.
    private const int Height = 2600;

    private static readonly string[] SwitchLabels = ["Unpark Mount", "Refocus on New", "Save Intermed."];

    private static SessionTab<RgbaImage> Render(RgbaImageRenderer renderer, SessionConfiguration config, bool running, float dpi = 1f)
    {
        var tab = new SessionTab<RgbaImage>(renderer);
        tab.State.Configuration = config;
        tab.State.IsSessionRunning = running;
        tab.DpiScale = dpi;
        tab.Render(new GuiAppState(), new PlannerState(), new RectF32(0, 0, Width, Height));
        return tab;
    }

    private static (float X, float Y, float Width, float Height) Region(SessionTab<RgbaImage> tab, string action)
    {
        var r = tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit h && h.Action == action).ToList();
        r.Count.ShouldBe(1, $"exactly one hit named {action}");
        return (r[0].X, r[0].Y, r[0].Width, r[0].Height);
    }

    private static (float X, float Y) Centre((float X, float Y, float Width, float Height) r) => (r.X + r.Width / 2f, r.Y + r.Height / 2f);

    private static SessionConfiguration With(string label, bool on) => label switch
    {
        "Unpark Mount" => SessionTabState.DefaultConfiguration with { UnparkMount = on },
        "Refocus on New" => SessionTabState.DefaultConfiguration with { AlwaysRefocusOnNewTarget = on },
        _ => SessionTabState.DefaultConfiguration with { SaveIntermediates = on },
    };

    private static bool Value(SessionConfiguration c, string label) => label switch
    {
        "Unpark Mount" => c.UnparkMount,
        "Refocus on New" => c.AlwaysRefocusOnNewTarget,
        _ => c.SaveIntermediates,
    };

    [Theory]
    [InlineData("Unpark Mount", false)]
    [InlineData("Unpark Mount", true)]
    [InlineData("Refocus on New", false)]
    [InlineData("Refocus on New", true)]
    [InlineData("Save Intermed.", false)]
    [InlineData("Save Intermed.", true)]
    public void APressOnTheSwitchFlipsThePreference(string label, bool before)
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var tab = Render(renderer, With(label, before), running: false);

        var (x, y) = Centre(Region(tab, $"Toggle:{label}"));
        UiRouting.RoutePress(tab, x, y);

        Value(tab.State.Configuration, label).ShouldBe(!before);
        tab.State.IsDirty.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void TheSwitchIsARegularTrackAtEveryScaleAndItsPressFlips(float dpi)
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var tab = Render(renderer, SessionTabState.DefaultConfiguration with { UnparkMount = false }, running: false, dpi);

        var sw = Region(tab, "Toggle:Unpark Mount");
        sw.Width.ShouldBe(40f * dpi, 1f, "a Regular track is 40 design units wide");
        sw.Height.ShouldBe(22f * dpi, 1f, "and 22 high");
        var (x, y) = Centre(sw);
        UiRouting.RoutePress(tab, x, y);
        tab.State.Configuration.UnparkMount.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Unpark Mount")]
    [InlineData("Refocus on New")]
    [InlineData("Save Intermed.")]
    public void APressOnTheRowOrItsWordsSelectsItButNeverFlipsIt(string label)
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var config = With(label, false);
        var tab = Render(renderer, config, running: false);
        var sw = Region(tab, $"Toggle:{label}");

        // The select region is the name over the description, to the left of the control.
        var field = SessionConfigGroups.Groups.SelectMany(g => g.Fields).Single(f => f.Label == label);
        var idx = SessionConfigGroups.Groups.SelectMany(g => g.Fields).ToList().IndexOf(field);
        var words = tab.GetRegisteredRegions()
            .Single(r => r.Result is HitResult.ListItemHit { ListId: "ConfigField" } li && li.Index == idx);
        words.X.ShouldBeLessThan(sw.X, "the words sit left of the switch");

        UiRouting.RoutePress(tab, words.X + 12f, words.Y + words.Height / 2f);

        tab.State.SelectedFieldIndex.ShouldBe(idx);
        Value(tab.State.Configuration, label).ShouldBeFalse("a press on the words never flips the preference");

        // Beside the switch, in the row's own padding: nothing flips either.
        UiRouting.RoutePress(tab, sw.X + sw.Width + 2f, sw.Y + sw.Height / 2f);
        Value(tab.State.Configuration, label).ShouldBeFalse("a press beside the switch never flips the preference");
    }

    [Fact]
    public void EveryPreferenceDrawsItsFullNameAndItsDescription()
    {
        var tree = SessionConfigLayout.Build(SessionConfigGroups.Groups, SessionTabState.DefaultConfiguration, -1, false, 80f, Style());
        var texts = Texts(tree);

        foreach (var field in SessionConfigGroups.Groups.SelectMany(g => g.Fields))
        {
            field.Description.ShouldNotBeEmpty($"{field.Label} says what it does");
            texts.ShouldContain(field.Name);
            texts.ShouldContain(field.Description);
        }

        // The cut labels are the terminal's; the page spells them out.
        texts.ShouldContain("Unpark mount");
        texts.ShouldContain("Refocus on a new target");
        texts.ShouldContain("Save intermediate frames");
        texts.ShouldNotContain("Save Intermed.");
        texts.ShouldNotContain("Refocus on New");
    }

    private static readonly ConfigFieldDescriptor[] Fields = [.. SessionConfigGroups.Groups.SelectMany(static g => g.Fields)];

    /// <summary>The page in the app's own face, <paramref name="width"/> by <paramref name="height"/> design units large, and what was drawn on it.</summary>
    private static (SessionTab<RgbaImage> Tab, WireframeFrame Frame) Drawn(float width, float height, float dpi, SessionConfiguration? config = null,
        bool running = false, int chosen = -1, GuiAppState? app = null, PlannerState? planner = null)
    {
        var (w, h) = ((uint)(width * dpi), (uint)(height * dpi));
        using var renderer = new WireframeRenderer(w, h);
        var tab = new SessionTab<RgbaImage>(renderer) { DpiScale = dpi, FontPath = AppFace.Text };
        tab.State.Configuration = config ?? SessionTabState.DefaultConfiguration;
        tab.State.IsSessionRunning = running;
        tab.State.SelectedFieldIndex = chosen;
        renderer.Begin();
        tab.Render(app ?? new GuiAppState(), planner ?? new PlannerState(), new RectF32(0, 0, w, h));
        return (tab, renderer.Frame);
    }

    private static GuiAppState OneTelescope(string cameraQuery = "") => new GuiAppState
    {
        ActiveProfile = new Profile(Guid.NewGuid(), "Observatory",
            new ProfileData(Mount: NoneDevice.Instance.DeviceUri, Guider: NoneDevice.Instance.DeviceUri,
                OTAs: [new OTAData("Main telescope", 530, Camera: new Uri($"Camera://FakeDevice/FakeCamera1{cameraQuery}#Camera"), Cover: null, Focuser: null,
                    FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null)])),
    };

    private static PlannerState OneTarget(string name) => new PlannerState
    {
        Proposals = [new ProposedObservation(new Target(5.58, -5.39, name, null), SubExposure: TimeSpan.FromSeconds(120))],
    };

    /// <summary>
    /// A window with room shows every name and description whole. The words' column once lost its own padding, and was measured at a size
    /// the renderer does not draw at, so the longest descriptions ended in an ellipsis however wide the window was.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    public void EveryFieldsWordsAreDrawnWholeWhereThereIsRoom(float dpi)
    {
        var (_, frame) = Drawn(1500f, Height, dpi);

        var drawn = frame.Texts.Select(static t => t.Text).ToHashSet(StringComparer.Ordinal);
        Fields.SelectMany(static f => new[] { f.Name, f.Description }).Where(words => !drawn.Contains(words)).ShouldBeEmpty();
    }

    /// <summary>In a window too narrow for them words end in an ellipsis, and their row says the whole of them on hover. A row whose words are whole says nothing twice.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void WordsCutInANarrowWindowAreWholeOnHover(float dpi)
    {
        var (tab, frame) = Drawn(480f, Height, dpi);

        var drawn = frame.Texts.Select(static t => t.Text).ToHashSet(StringComparer.Ordinal);
        var rows = tab.GetRegisteredRegions().Where(static r => r.Result is HitResult.ListItemHit { ListId: SessionConfigLayout.FieldListId }).ToList();
        rows.Count.ShouldBe(Fields.Length, "premise: every row is on the surface");
        var cut = 0;
        foreach (var row in rows)
        {
            var field = Fields[((HitResult.ListItemHit)row.Result).Index];
            var whole = drawn.Contains(field.Name) && drawn.Contains(field.Description);
            row.Tooltip.ShouldBe(whole ? null : $"{field.Name}: {field.Description}");
            cut += whole ? 0 : 1;
        }

        cut.ShouldBeInRange(1, Fields.Length - 1, "premise: the window is too narrow for some of the words and wide enough for others");
    }

    /// <summary>The words give way to the controls: these stand as far from the form's scroll bar in a narrow window as in a wide one.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void TheWordsOfANarrowWindowPushNoControlTowardsTheScrollBar(float dpi)
    {
        ToTheBar(480f).ShouldBe(ToTheBar(1500f), 0.5f);

        float ToTheBar(float width)
        {
            var (tab, frame) = Drawn(width, 700f, dpi);
            var (viewport, content) = tab.FormArea;
            content.Width.ShouldBeLessThan(viewport.Width, "premise: the form overflows, so its scroll bar is there");
            return content.X + content.Width - frame.Regions
                .Where(static r => r.Result is HitResult.ButtonHit h && (h.Action.StartsWith("Inc:") || h.Action.StartsWith("Toggle:") || h.Action.StartsWith("Cycle:")))
                .Max(static r => r.Rect.X + r.Rect.Width);
        }
    }

    /// <summary>
    /// The focus filter's cell is a control like the steppers it stands among, as wide and as tall and in their column, and its value and its
    /// mark are read on it in every theme, with the pointer on it and without. On its wash of the accent they were at 1.8:1 at night.
    /// </summary>
    [Theory]
    [MemberData(nameof(Themes))]
    public void TheFocusFiltersCellStandsAsASteppersAndIsReadInEveryTheme(UiThemeState state)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            var (tab, _) = Drawn(1500f, Height, 1f);

            var cell = Region(tab, "Cycle:Focus Filter");
            var (dec, inc) = (Region(tab, "Dec:Dither Pixels"), Region(tab, "Inc:Dither Pixels"));
            cell.X.ShouldBe(dec.X, 0.5f);
            (cell.X + cell.Width).ShouldBe(inc.X + inc.Width, 0.5f);
            cell.Height.ShouldBe(inc.Height, 0.5f);

            var nodes = new List<Layout.ArrangedNode<float>>();
            tab.CollectPaintedNodes(nodes);
            var painted = nodes.Single(static n => n.Node.Hit is HitResult.ButtonHit { Action: "Cycle:Focus Filter" }).Node;
            RGBAColor32[] fills = [painted.Background.ShouldNotBeNull(), painted.HoverBackground.ShouldNotBeNull()];
            var inks = Flatten(painted).OfType<Layout.Node.Leaf>().Select(static l => l.Content switch
            {
                Layout.Content.Text text => text.Color,
                Layout.Content.Icon icon => icon.Color,
                _ => null as RGBAColor32?,
            }).OfType<RGBAColor32>().ToList();
            inks.Count.ShouldBe(2, "the value and the mark that steps it");
            foreach (var ink in inks)
            {
                foreach (var fill in fills)
                {
                    RGBAColor32.ContrastRatio(ink, fill).ShouldBeGreaterThanOrEqualTo(4.5f, $"{state}: {ink} on {fill}");
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    /// <summary>The cell names its value in words, and stepping through the values moves nothing under the pointer.</summary>
    [Fact]
    public void SteppingTheFocusFilterNamesItInWordsAndMovesNothing()
    {
        (FocusFilterStrategy Strategy, string Words)[] values =
        [
            (FocusFilterStrategy.Auto, "Auto"),
            (FocusFilterStrategy.UseLuminance, "Luminance"),
            (FocusFilterStrategy.UseScheduledFilter, "Scheduled"),
        ];
        var places = new List<(float X, float Y, float Width, float Height)>();
        foreach (var (strategy, words) in values)
        {
            var (tab, frame) = Drawn(1500f, Height, 1f, SessionTabState.DefaultConfiguration with { FocusFilterStrategy = strategy });
            frame.Texts.Select(static t => t.Text).ShouldContain(words);
            places.Add(Region(tab, "Cycle:Focus Filter"));
        }

        places.Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public void ARunningSessionShowsTheBannerAndLocksEverySwitchWithItsValueKept()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var config = SessionTabState.DefaultConfiguration with { UnparkMount = true, AlwaysRefocusOnNewTarget = false };
        var tab = Render(renderer, config, running: true);

        var tree = SessionConfigLayout.Build(SessionConfigGroups.Groups, config, -1, true, 80f, Style(),
            onIncrement: _ => _ => { });
        Texts(tree).ShouldContain("The session is running: its settings are locked until it stops.");

        foreach (var label in SwitchLabels)
        {
            var (x, y) = Centre(Region(tab, $"Toggle:{label}"));
            var before = tab.State.Configuration;
            UiRouting.RoutePress(tab, x, y);
            tab.State.Configuration.ShouldBe(before, $"{label} takes no press while a session runs");
        }

        tab.State.Configuration.UnparkMount.ShouldBeTrue("the locked switch keeps its value");
        tab.State.Configuration.AlwaysRefocusOnNewTarget.ShouldBeFalse();
    }

    /// <summary>
    /// The cameras' settings and the targets' exposures are locked with the form while a session runs. Their steppers went on taking presses beside a
    /// banner that says the settings are locked, and nothing of the run changed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARunningSessionLocksItsCamerasAndItsExposuresToo(bool running)
    {
        foreach (var stepper in new[]
        {
            "Dec:Setpoint:0", "Inc:Setpoint:0", "Dec:Gain:0", "Inc:Gain:0", "Dec:Offset:0", "Inc:Offset:0", "Dec:Exp:0", "Inc:Exp:0",
        })
        {
            var planner = OneTarget("M42");
            // A gain and an offset the profile states, which a press of either button moves off: one that nobody knows has no "less".
            var (tab, _) = Drawn(1500f, Height, 1f, running: running, app: OneTelescope("?gain=100&offset=20"), planner: planner);
            var before = Values();

            var (x, y) = Centre(Region(tab, stepper));
            UiRouting.RoutePress(tab, x, y);

            (Values() == before).ShouldBe(running, stepper);

            (sbyte, int?, int?, TimeSpan?) Values()
            {
                var camera = tab.State.CameraSettings[0];
                return (camera.SetpointTempC, camera.Gain, camera.Offset, planner.Proposals[0].SubExposure);
            }
        }
    }

    public static TheoryData<UiThemeState, bool> ThemesAtRestAndRunning => new()
    {
        { UiThemeState.Dark, false }, { UiThemeState.Dark, true },
        { UiThemeState.Light, false }, { UiThemeState.Light, true },
        { UiThemeState.Night, false }, { UiThemeState.Night, true },
    };

    /// <summary>
    /// What the chosen row says is read on that row's own fill in every theme, a locked value too. The other rows' dimmed ink stands at 2.94:1 on it
    /// at night (<c>GuiThemeTests.NightDimTextOnSelectionIsKnowinglyBelowTheFloor</c>), and the row's description was in it.
    /// </summary>
    [Theory]
    [MemberData(nameof(ThemesAtRestAndRunning))]
    public void WhatTheChosenRowSaysIsReadOnItsFillInEveryTheme(UiThemeState state, bool running)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            var fill = GuiTheme.Palette.Selection;

            foreach (var (name, words) in new[] { ("Deterioration threshold", 3), ("Unpark mount", 2) })
            {
                var (tab, _) = Drawn(1500f, Height, 1f, running: running, chosen: Array.FindIndex(Fields, f => f.Name == name));

                var nodes = new List<Layout.ArrangedNode<float>>();
                tab.CollectPaintedNodes(nodes);
                var row = nodes.Single(n => n.Node.Background == fill).Node;
                var inks = Flatten(row).OfType<Layout.Node.Leaf>().Select(static l => l.Content).OfType<Layout.Content.Text>().ToList();
                inks.Count.ShouldBe(words, $"{name}: its name, what it does, and the value of a stepper");
                foreach (var ink in inks)
                {
                    RGBAColor32.ContrastRatio(ink.Color, fill).ShouldBeGreaterThanOrEqualTo(state == UiThemeState.Night ? 3.4f : 4.5f, $"{state}: \"{ink.Value}\"");
                }
                // By day the dimmed ink is read there too, and a locked value is told from one that can be changed by it.
                if (running && state != UiThemeState.Night && words == 3)
                {
                    inks[2].Color.ShouldBe(GuiTheme.Palette.DimText, $"{state}: \"{inks[2].Value}\" is locked");
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    /// <summary>The panel beside the form stands in from its edge as the form does. Its headings and rows stood flush against the rule between the two.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void ThePanelBesideTheFormIsInsetAsTheFormIs(float dpi)
    {
        var (tab, frame) = Drawn(1500f, Height, dpi, app: OneTelescope(), planner: OneTarget("M42"));
        var form = tab.FormArea.Viewport;
        var inset = LeftOf("Cooling Rates", edge: form.X) - form.X;
        inset.ShouldBeGreaterThan(4f * dpi, "premise: the form's headings stand in from its edge");

        var panel = form.X + form.Width;
        foreach (var words in new[] { "Camera Settings", "Main telescope", "Setpoint", "Gain", "Observations", "#", "1" })
        {
            // The rule between the two is a unit wide.
            (LeftOf(words, edge: panel) - panel).ShouldBeInRange(inset, inset + 2f * dpi, words);
        }

        float LeftOf(string words, float edge) => frame.Texts.Where(t => t.Text == words && t.Ink.X >= edge).Min(static t => t.Ink.X);
    }

    /// <summary>What a target's rows say stands in the middle of each. The name and the time window hung at the top of theirs, and so did the heading "Target".</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void ATargetsWordsStandInTheMiddleOfTheirRows(float dpi)
    {
        var planner = OneTarget("M42");
        planner.AstroDark = new DateTimeOffset(2026, 1, 10, 20, 0, 0, TimeSpan.Zero);
        planner.AstroTwilight = planner.AstroDark.AddHours(9);
        var (_, frame) = Drawn(1500f, Height, dpi, app: OneTelescope(), planner: planner);

        Middle(Line("Target")).ShouldBe(Middle(Line("Exp")), dpi);
        foreach (var words in new[] { "1", "M42", "(9h 00m)" })
        {
            // Each row has a fill of its own, painted over the panel's.
            var row = frame.Fills.Last(f => f.Rect.Y <= Middle(Line(words)) && Middle(Line(words)) < f.Rect.Y + f.Rect.Height
                && f.Rect.X <= Line(words).X && Line(words).X < f.Rect.X + f.Rect.Width).Rect;
            row.Height.ShouldBeLessThan(40f * dpi, $"premise: that is the row of {words}");
            Middle(Line(words)).ShouldBe(row.Y + row.Height / 2f, dpi, words);
        }

        // The panel stands to the right of the form, which has words of its own.
        RectF32 Line(string words) => frame.Texts.Last(t => t.Text == words || (words.StartsWith('(') && t.Text.EndsWith(words))).Ink;
        static float Middle(RectF32 ink) => ink.Y + ink.Height / 2f;
    }

    /// <summary>The page's one action is as wide as its panel and has its words in the middle, while it waits too.</summary>
    [Theory]
    [InlineData(false, "\u25B6 Start Session")]
    [InlineData(true, "Session running\u2026")]
    public void TheStartButtonHasItsWordsInItsMiddle(bool running, string words)
    {
        var (_, frame) = Drawn(1500f, Height, 1f, running: running, app: OneTelescope(), planner: OneTarget("M42"));
        var button = frame.Regions.Last(static r => r.Result is HitResult.ButtonHit { Action: "StartSession" }).Rect;
        var ink = frame.Texts.Single(t => t.Text == words).Ink;

        button.Width.ShouldBeGreaterThan(ink.Width + 40f, "premise: the button is wider than its words need");
        (ink.X + ink.Width / 2f).ShouldBe(button.X + button.Width / 2f, 1f);
    }

    /// <summary>A target's name that its column cuts is whole on hover.</summary>
    [Fact]
    public void ALongTargetsNameIsWholeOnHover()
    {
        const string name = "NGC 2237, the Rosette Nebula in Monoceros, with its open cluster NGC 2244";
        var (tab, frame) = Drawn(1500f, Height, 1f, planner: OneTarget(name));

        frame.Texts.Select(static t => t.Text).ShouldNotContain(name, "premise: the column cuts it");
        tab.GetRegisteredRegions().Select(static r => r.Tooltip).ShouldContain(name);
    }

    [Fact]
    public void WithNoSessionRunningThereIsNoBanner()
    {
        var tree = SessionConfigLayout.Build(SessionConfigGroups.Groups, SessionTabState.DefaultConfiguration, -1, false, 80f, Style());
        Texts(tree).ShouldNotContain(SessionConfigLayout.LockedBanner);
    }

    public static TheoryData<UiThemeState> Themes => new() { UiThemeState.Dark, UiThemeState.Light, UiThemeState.Night };

    [Theory]
    [MemberData(nameof(Themes))]
    public void TheSwitchTrackIsTheAccentWhenOnAndHeaderBgWhenOffInEveryTheme(UiThemeState state)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            var palette = GuiTheme.Palette;

            foreach (var on in new[] { true, false })
            {
                using var renderer = new RgbaImageRenderer(Width, Height);
                var tab = Render(renderer, SessionTabState.DefaultConfiguration with { UnparkMount = on }, running: false);
                var sw = Region(tab, "Toggle:Unpark Mount");

                // Sample the track on the side the knob is not on, at the vertical centre.
                var sx = (int)(on ? sw.X + 6f : sw.X + sw.Width - 6f);
                var sy = (int)(sw.Y + sw.Height / 2f);
                var i = (sy * Width + sx) * 4;
                var px = renderer.Surface.Pixels;
                var got = new RGBAColor32(px[i], px[i + 1], px[i + 2], 255);

                got.ShouldBe(on ? palette.Accent : palette.HeaderBg, $"{state}, {(on ? "on" : "off")}: the track colour");
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    /// <summary>
    /// The page at the design's size (1280 by 720), at rest and running, in each theme: running, the banner's wash (the theme's
    /// Warn over the row colour) is on the page; at rest it is not. With <c>TIANWEN_WIREFRAME_PICTURES</c> set to a folder, both
    /// renders are saved there beside the wireframe sweep's, to be looked at against the design's settings render.
    /// </summary>
    [Theory]
    [MemberData(nameof(Themes))]
    public void TheLockedPagesBannerIsTheThemesWarnWashOnlyWhileASessionRuns(UiThemeState state)
    {
        const int pageW = 1280, pageH = 720;
        var pictures = Environment.GetEnvironmentVariable("TIANWEN_WIREFRAME_PICTURES") is { Length: > 0 } folder
            ? System.IO.Directory.CreateDirectory(folder).FullName
            : null;
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            var wash = RGBAColor32.Mix(GuiTheme.Palette.ContentBg, GuiTheme.Palette.Warn, 0.18f);

            foreach (var running in new[] { false, true })
            {
                using var renderer = new RgbaImageRenderer(pageW, pageH);
                var tab = new SessionTab<RgbaImage>(renderer) { FontPath = AppFace.Text };
                tab.State.Configuration = SessionTabState.DefaultConfiguration with { UnparkMount = true };
                tab.State.IsSessionRunning = running;
                tab.Render(new GuiAppState(), new PlannerState(), new RectF32(0, 0, pageW, pageH));
                var px = renderer.Surface.Pixels;

                if (pictures is not null)
                {
                    System.IO.File.WriteAllBytes(
                        System.IO.Path.Combine(pictures, $"session-settings_{state}_{(running ? "running" : "at-rest")}_{pageW}x{pageH}.png".ToLowerInvariant()),
                        SharpAstro.Png.PngWriter.Encode(px, pageW, pageH));
                }

                var washed = 0;
                for (var i = 0; i + 3 < px.Length; i += 4)
                {
                    if (px[i] == wash.Red && px[i + 1] == wash.Green && px[i + 2] == wash.Blue) washed++;
                }

                if (running)
                {
                    washed.ShouldBeGreaterThan(pageW * 4, $"{state}, running: the banner is a band of the Warn wash across the form");
                }
                else
                {
                    washed.ShouldBeLessThan(pageW, $"{state}, at rest: no banner");
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    [Fact]
    public void NightsSwitchPaintsNoBlueOnOrOff()
    {
        try
        {
            GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);

            foreach (var on in new[] { true, false })
            {
                using var renderer = new RgbaImageRenderer(Width, Height);
                var tab = Render(renderer, SessionTabState.DefaultConfiguration with { UnparkMount = on }, running: false);
                var sw = Region(tab, "Toggle:Unpark Mount");
                var px = renderer.Surface.Pixels;
                byte maxBlue = 0;
                for (var y = (int)sw.Y; y < (int)(sw.Y + sw.Height); y++)
                {
                    for (var x = (int)sw.X; x < (int)(sw.X + sw.Width); x++)
                    {
                        maxBlue = Math.Max(maxBlue, px[(y * Width + x) * 4 + 2]);
                    }
                }

                maxBlue.ShouldBe((byte)0, $"Night, {(on ? "on" : "off")}: the switch carries no blue");
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static string[] Texts(Layout.Node tree) =>
        Flatten(tree).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToArray();

    private static System.Collections.Generic.IEnumerable<Layout.Node> Flatten(Layout.Node node)
    {
        yield return node;
        switch (node)
        {
            case Layout.Node.Stack s:
                foreach (var c in s.Children) foreach (var n in Flatten(c)) yield return n;
                break;
            case Layout.Node.Wrap w:
                foreach (var c in w.Children) foreach (var n in Flatten(c)) yield return n;
                break;
            case Layout.Node.Dock d:
                foreach (var dc in d.Docked) foreach (var n in Flatten(dc.Child)) yield return n;
                foreach (var n in Flatten(d.Fill)) yield return n;
                break;
            case Layout.Node.Grid g:
                foreach (var c in g.Cells) foreach (var n in Flatten(c)) yield return n;
                break;
            case Layout.Node.Overlay o:
                foreach (var n in Flatten(o.Base)) yield return n;
                foreach (var n in Flatten(o.Top)) yield return n;
                break;
        }
    }

    private static SessionConfigStyle Style() => new(
        Stepper: new FormRowLayout.StepperStyle(
            new RGBAColor32(0x2a, 0x2a, 0x3a, 0xff), new RGBAColor32(0xff, 0xff, 0xff, 0xff),
            new RGBAColor32(0x33, 0x33, 0x3a, 0xff), new RGBAColor32(0x80, 0x80, 0x80, 0xff), 14f, 28f),
        HeaderBg: new RGBAColor32(0x24, 0x24, 0x32, 0xff), HeaderText: new RGBAColor32(0xff, 0xff, 0xff, 0xff),
        BodyText: new RGBAColor32(0xff, 0xff, 0xff, 0xff), DimText: new RGBAColor32(0x80, 0x80, 0x80, 0xff),
        RowBg: new RGBAColor32(0x10, 0x10, 0x18, 0xff), RowAltBg: new RGBAColor32(0x1a, 0x1a, 0x24, 0xff),
        SelectedRowBg: new RGBAColor32(0x2a, 0x6b, 0xb8, 0xff),
        DisabledBg: new RGBAColor32(0x33, 0x33, 0x3a, 0xff),
        WarnText: new RGBAColor32(0xff, 0xa0, 0x40, 0xff),
        FontSize: 14f, HeaderHeight: 28f, ItemHeight: 26f, LabelWidth: 160f, Padding: 8f);
}
