using System;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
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
        ToggleOnBg: new RGBAColor32(0x30, 0x60, 0x40, 0xff), ToggleOffBg: new RGBAColor32(0x40, 0x30, 0x30, 0xff),
        CycleBg: new RGBAColor32(0x30, 0x50, 0x80, 0xff), DisabledBg: new RGBAColor32(0x33, 0x33, 0x3a, 0xff),
        WarnText: new RGBAColor32(0xff, 0xa0, 0x40, 0xff),
        FontSize: 14f, HeaderHeight: 28f, ItemHeight: 26f, LabelWidth: 160f, Padding: 8f,
        ToggleButtonWidth: 60f, CycleButtonWidth: 140f);
}
