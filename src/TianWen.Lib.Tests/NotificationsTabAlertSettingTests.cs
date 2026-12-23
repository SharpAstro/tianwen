using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Console.Lib;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2507: the Notifications tab's desktop alert choice. The tab is rendered on the CPU renderer, a click on the choice's
/// painted region goes through the <see cref="InputRouter"/> as a real press does, and the level and the save are read
/// back. In memory, against a fake sink.
/// </summary>
// In the ThemeCollection because the palette tests call GuiTheme.Apply (process-wide), and the render tests here read the palette.
[Collection(ThemeCollection.Name)]
public class NotificationsTabAlertSettingTests(ITestOutputHelper output)
{
    internal sealed class Sink : IDesktopAlert
    {
        public bool IsAvailable { get; set; } = true;

        public string? Refusal { get; set; }

        public DesktopAlertResult Show(DesktopAlert alert) => Refusal is { } why ? DesktopAlertResult.Unavailable(why) : DesktopAlertResult.Ok;
    }

    private static DesktopAlerts AlertsOn(Sink sink)
        => new(sink, new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero)), () => false);

    private sealed record Painted(NotificationsTab<RgbaImage> Tab, SignalBus Bus, List<DesktopAlertLevel> Chosen);

    private static Painted Paint(RgbaImageRenderer renderer, GuiAppState app, ViewContext view, float dpiScale = 1f)
    {
        var bus = new SignalBus();
        var chosen = new List<DesktopAlertLevel>();
        bus.Subscribe<SetDesktopAlertLevelSignal>(s => chosen.Add(s.Level));
        var tab = new NotificationsTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = AppFace.Text, Bus = bus };
        tab.Render(app, view, new RectF32(0, 0, renderer.Width, renderer.Height));
        return new Painted(tab, bus, chosen);
    }

    private static ClickableRegion[] ChoiceRegions(NotificationsTab<RgbaImage> tab)
        => [.. tab.GetRegisteredRegions().Where(r => r.Result is HitResult.ButtonHit { Action: var a } && a.StartsWith("DesktopAlert"))];

    private static ClickableRegion Region(NotificationsTab<RgbaImage> tab, string action)
        => ChoiceRegions(tab).Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a == action);

    private static void Click(Painted painted, ClickableRegion region)
    {
        var (x, y) = (region.X + region.Width / 2f, region.Y + region.Height / 2f);
        var router = new InputRouter(painted.Tab.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => [painted.Tab] };
        router.Handle(new InputEvent.MouseDown(x, y));
        router.Handle(new InputEvent.MouseUp(x, y));
        painted.Bus.ProcessPending();
    }

    [Theory]
    [InlineData("DesktopAlertOff", DesktopAlertLevel.Off, 1f)]
    [InlineData("DesktopAlertAll", DesktopAlertLevel.AllWarnings, 1f)]
    [InlineData("DesktopAlertOff", DesktopAlertLevel.Off, 1.5f)]
    [InlineData("DesktopAlertAll", DesktopAlertLevel.AllWarnings, 1.5f)]
    public void AClickOnASegmentPostsItsLevel(string action, DesktopAlertLevel expected, float dpiScale)
    {
        using var renderer = new RgbaImageRenderer(1200, 600);
        var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) };
        var painted = Paint(renderer, app, new ViewContexts().Local, dpiScale);

        Click(painted, Region(painted.Tab, action));

        painted.Chosen.ShouldBe([expected]);
    }

    private static ClickableRegion? ClearRegion(NotificationsTab<RgbaImage> tab)
        => tab.GetRegisteredRegions().FirstOrDefault(r => r.Result is DIR.Lib.Notifications.NotificationHit { Part: DIR.Lib.Notifications.NotificationPart.Clear });

    // The strip's geometry from the painted regions: the three segments inside the content rect, equal and abutting, and, where
    // the width cannot hold the rig's name and the choice on one row, the choice on a second row. The list below shares the
    // content rect and starts where the strip ends: its Clear lies under the strip, inside the rect.
    [Theory]
    [InlineData(1000, 1f, false)]
    [InlineData(1000, 1.5f, false)]
    [InlineData(560, 1f, null)]
    [InlineData(560, 1.5f, null)]
    [InlineData(420, 1.5f, null)]
    public void TheStripAndTheListShareTheContentRectWithoutOverlap(int width, float dpiScale, bool? mustWrap)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 260u);
        var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) };
        app.RecordNotification(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero), NotificationSeverity.Error, "A failure");
        var views = new ViewContexts();
        var rig = views.GetOrAddRemote("node-a", "Observatory Pi on the east pier");
        var tab = Paint(renderer, app, rig, dpiScale).Tab;

        var segments = ChoiceRegions(tab).OrderBy(r => r.X).ToArray();
        // A strip row is a button tall plus its 3 unit padding top and bottom, never less than the header height.
        var oneRow = MathF.Max(GuiTheme.Metrics.HeaderHeight, GuiTheme.Metrics.ButtonHeight + 6f) * dpiScale;
        var wraps = segments[0].Y > oneRow - 0.5f;
        if (mustWrap is { } expected)
        {
            wraps.ShouldBe(expected);
        }
        var stripH = oneRow * (wraps ? 2f : 1f);

        segments.Length.ShouldBe(3);
        foreach (var r in segments)
        {
            r.X.ShouldBeGreaterThanOrEqualTo(0f);
            (r.X + r.Width).ShouldBeLessThanOrEqualTo(width + 0.5f);
            r.Y.ShouldBeGreaterThanOrEqualTo(0f);
            (r.Y + r.Height).ShouldBeLessThanOrEqualTo(stripH + 0.5f);
        }
        segments[1].Width.ShouldBe(segments[0].Width, 1f);
        segments[2].Width.ShouldBe(segments[0].Width, 1f);
        // The segments are declared with a 1 unit gap: neither apart nor overlapping.
        (segments[1].X - (segments[0].X + segments[0].Width)).ShouldBe(1f * dpiScale, 1f);
        (segments[2].X - (segments[1].X + segments[1].Width)).ShouldBe(1f * dpiScale, 1f);

        // The list's own regions start under the strip.
        var clear = ClearRegion(tab).ShouldNotBeNull();
        clear.Y.ShouldBeGreaterThanOrEqualTo(stripH - 0.5f);
        (clear.X + clear.Width).ShouldBeLessThanOrEqualTo(width + 0.5f);
        (clear.Y + clear.Height).ShouldBeLessThanOrEqualTo(260f + 0.5f);
    }

    [Fact]
    public void ARigsViewNamesTheRigInTheStripAndThisComputersDoesNot()
    {
        var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) };
        var rig = new ViewContexts().GetOrAddRemote("node-a", "Observatory Pi");

        static bool Names(Layout.Node? strip, string text) => strip is not null
            && Layout.Engine.Arrange(strip, new Rect<int>(0, 0, 1200, 80), CellMeasureContext.PixelAuthored)
                .Any(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var v } } && v.Contains(text, StringComparison.Ordinal));

        var local = NotificationFeed.Of(new ViewContexts().Local, app);
        var remote = NotificationFeed.Of(rig, app);
        Names(NotificationsTab<RgbaImage>.BuildStrip(remote, app, _ => { }, 80f), "Observatory Pi").ShouldBeTrue();
        Names(NotificationsTab<RgbaImage>.BuildStrip(local, app, _ => { }, 80f), "Notes from").ShouldBeFalse();
    }

    [Fact]
    public void WithNothingOfTianWensToHoldThereIsNoStrip()
    {
        var local = NotificationFeed.Of(new ViewContexts().Local, new GuiAppState());

        NotificationsTab<RgbaImage>.BuildStrip(local, new GuiAppState(), _ => { }, 80f).ShouldBeNull();
    }

    [Fact]
    public void APressOnTheListsClearFoundThroughTheTabsRegionsEmptiesThisComputersNotes()
    {
        using var renderer = new RgbaImageRenderer(1000, 400);
        var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) };
        app.RecordNotification(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero), NotificationSeverity.Error, "A failure");
        app.RecordNotification(new DateTimeOffset(2026, 11, 27, 22, 1, 0, TimeSpan.Zero), NotificationSeverity.Info, "Another");
        var views = new ViewContexts();
        var painted = Paint(renderer, app, views.Local);

        Click(painted, ClearRegion(painted.Tab).ShouldNotBeNull());

        app.Notifications.ShouldBeEmpty();
    }

    // The shrink branch, pinned without a font: where the words want more than the surface leaves, the three segments, the
    // two gaps, the ring, the padding and the row's own gap end exactly at the surface's edge (the surfaces here leave
    // more than the half-size floor of the shrink).
    [Theory]
    [InlineData(450f)]
    [InlineData(550f)]
    public void WhereTheWordsAreTooWideTheChoiceEndsAtTheSurfaceEdgeAndTheWordsShrink(float surface)
    {
        var (segment, font) = NotificationsTab<RgbaImage>.FitSegments(widestWord: 200f, surface);

        var ring = 2f * GuiTheme.Metrics.ControlEdgeWidth;
        var end = 10f + 8f + 3f * segment + 2f * 1f + ring + 10f;
        end.ShouldBe(surface, 0.01f);
        font.ShouldBeLessThan(13f * 0.85f);
        segment.ShouldBeLessThan(208f);
    }

    [Fact]
    public void WhereTheWordsFitTheSegmentsKeepTheirWantedWidthAndFont()
    {
        var (segment, font) = NotificationsTab<RgbaImage>.FitSegments(widestWord: 40f, surfaceWidthDesign: 1000f);

        segment.ShouldBe(48f);
        font.ShouldBe(13f * 0.85f);
    }

    /// <summary>At night the chosen level has an edge inside its segment, which stands clear of the word: it was half a pixel from it at 150 % (2026-12-23).</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void TheChosenLevelsEdgeStandsClearOfItsWordAtNight(float dpiScale) => AtNight(() =>
    {
        using var renderer = new RgbaImageRenderer((uint)(1000 * dpiScale), 600);
        var painted = Paint(renderer, new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) }, new ViewContexts().Local, dpiScale);

        // Along the middle of the segment, over the height of its word's small letters: which columns hold anything but the segment's fill. A segment that
        // starts between two pixels is drawn from the one to the other that its two sides fall on, so those are the columns that are its own.
        var segment = Region(painted.Tab, "DesktopAlertErrors");
        var (pixels, width, middle, fill) = (renderer.Surface.Pixels, (int)renderer.Width, (int)(segment.Y + segment.Height / 2f), GuiTheme.Chosen.Fill);
        var (left, right) = ((int)segment.X, (int)(segment.X + segment.Width));
        var inked = Enumerable.Range(left, right - left).Select(x => Enumerable.Range(middle - 3, 7)
            .Any(y => !pixels.AsSpan((y * width + x) * 4, 3).SequenceEqual((byte[])[fill.Red, fill.Green, fill.Blue]))).ToArray();
        Clear(inked).ShouldBeGreaterThanOrEqualTo((int)(3 * dpiScale), "between the edge's left side and the word");
        Clear([.. Enumerable.Reverse(inked)]).ShouldBeGreaterThanOrEqualTo((int)(3 * dpiScale), "between the word and the edge's right side");

        // The columns of bare fill after the edge's.
        static int Clear(bool[] columns) => columns.SkipWhile(static inked => !inked).SkipWhile(static inked => inked).TakeWhile(static inked => !inked).Count();
    });

    /// <summary>The list is the library's, and so would be the colours of its scroll bar, a fixed blue-grey: the tab hands it the palette's.</summary>
    [Fact]
    public void TheListsScrollBarTakesThePalettesColours() => AtNight(() =>
    {
        using var renderer = new RgbaImageRenderer(900, 300);
        var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) };
        for (var i = 0; i < 40; i++)
        {
            app.RecordNotification(new DateTimeOffset(2026, 11, 27, 22, i, 0, TimeSpan.Zero), NotificationSeverity.Info, $"Entry {i}");
        }

        var nodes = new List<Layout.ArrangedNode<float>>();
        Paint(renderer, app, new ViewContexts().Local).Tab.CollectPaintedNodes(nodes);

        var list = nodes.Select(static n => n.Node.Scroll).OfType<ListScrollController>().ShouldHaveSingleItem();
        list.MaxOffset.ShouldBeGreaterThan(0f, "forty entries are higher than the window, so the bar shows");
        (list.TrackColor, list.ThumbColor).ShouldBe((GuiTheme.Palette.Separator, GuiTheme.Palette.SeparatorStrong));
    });

    private static void AtNight(Action look)
    {
        GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
        try
        {
            look();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    [Fact]
    public void TheChoiceIsDrawnAboveTheListOnThisComputersFeed()
    {
        using var renderer = new RgbaImageRenderer(1200, 600);
        var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink()) };
        app.RecordNotification(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero), NotificationSeverity.Error, "A failure");

        var tab = Paint(renderer, app, new ViewContexts().Local).Tab;

        ChoiceRegions(tab).Length.ShouldBe(3);
        ClearRegion(tab).ShouldNotBeNull();
    }

    [Fact]
    public void WithAlertsUnavailableOrAbsentTheChoiceIsNotDrawn()
    {
        using var renderer = new RgbaImageRenderer(1200, 600);

        ChoiceRegions(Paint(renderer, new GuiAppState { DesktopAlerts = AlertsOn(new Sink { IsAvailable = false }) },
            new ViewContexts().Local).Tab).ShouldBeEmpty();
        ChoiceRegions(Paint(renderer, new GuiAppState(), new ViewContexts().Local).Tab).ShouldBeEmpty();
    }

    // Kept output only (TIANWEN_KEEP_TEST_OUTPUT=1): the tab in the test's own dated output folder under the original temp, narrow and wide, at both scales and in every
    // palette, to be looked at.
    [Theory]
    [InlineData(560, 1f, UiThemeState.Dark)]
    [InlineData(560, 1.5f, UiThemeState.Dark)]
    [InlineData(1000, 1f, UiThemeState.Dark)]
    [InlineData(1000, 1.5f, UiThemeState.Dark)]
    [InlineData(560, 1.5f, UiThemeState.Light)]
    [InlineData(1000, 1f, UiThemeState.Light)]
    [InlineData(560, 1.5f, UiThemeState.Night)]
    [InlineData(1000, 1f, UiThemeState.Night)]
    public void TheHeaderRendersWithTheChoiceAtBothScales(int width, float dpiScale, UiThemeState state)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            using var renderer = new RgbaImageRenderer((uint)width, 260u);
            var app = new GuiAppState { DesktopAlerts = AlertsOn(new Sink { Refusal = "Disabled: toasts are off for this app" }) };
            var now = new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero);
            app.RecordNotification(now, NotificationSeverity.Error, "Mount://ASCOMDevice/ASCOM.OnStep.Telescope refused the slew to Sharpless 2-132");
            app.RecordNotification(now, NotificationSeverity.Warning, "Guiding RMS 0.9 arcsec");
            app.RecordNotification(now, NotificationSeverity.Info, "Session started");
            var bus = new SignalBus();
            var tab = new NotificationsTab<RgbaImage>(renderer) { DpiScale = dpiScale, FontPath = AppFace.Text, Bus = bus };

            tab.Render(app, new ViewContexts().Local, new RectF32(0, 0, renderer.Width, renderer.Height));

            ChoiceRegions(tab).Length.ShouldBe(3);
            if (TestOutput.KeepRequested)
            {
                // The test's own dated folder under the original temp, kept because it was asked for; never beside the binary.
                var dir = SharedTestData.CreateTempTestOutputDir("NotificationsAlerts");
                System.IO.File.WriteAllBytes(
                    System.IO.Path.Combine(dir, $"notifications-alerts-{state}-{width}-{dpiScale:0.0}.png"),
                    PngWriter.Encode(renderer.Surface.Pixels, renderer.Surface.Width, renderer.Surface.Height));
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // ui-changes.md: a control's edge is 3:1 against what it is drawn on, and its words 4.5:1 on their fill (3.4:1 at night,
    // GuiThemeTests' floor for that palette), in every palette; at night nothing spends blue. The list's Clear is DIR.Lib's; the strip's controls are drawn with the body text on
    // the same rest fill, hover and ring as the choice's unchosen segments, so these pairs are its pairs too.
    [Theory]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Dark)]
    [InlineData(UiThemeState.Night)]
    public void TheHeaderControlsStandOffTheHeaderAndTheirWordsReadInEveryPalette(UiThemeState state)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            var header = GuiTheme.Palette.HeaderBg;
            var edge = NotificationsTab<RgbaImage>.HeaderControlEdge;
            var style = NotificationsTab<RgbaImage>.AlertChoiceStyle(80f);
            var rest = style.UnselectedFill.ShouldNotBeNull();
            rest.ShouldBe(NotificationsTab<RgbaImage>.HeaderControlFill);
            var textFloor = state == UiThemeState.Night ? 3.4f : 4.5f;

            RGBAColor32.ContrastRatio(edge, header).ShouldBeGreaterThanOrEqualTo(3.0f, $"{state}: the ring on the header");
            RGBAColor32.ContrastRatio(style.SelectedContent, style.SelectedFill).ShouldBeGreaterThanOrEqualTo(4.5f, $"{state}: the chosen word");
            RGBAColor32.ContrastRatio(style.UnselectedContent, rest).ShouldBeGreaterThanOrEqualTo(textFloor, $"{state}: a word at rest");
            RGBAColor32.ContrastRatio(style.UnselectedContent, style.HoverFill).ShouldBeGreaterThanOrEqualTo(textFloor, $"{state}: a word hovered");
            if (state == UiThemeState.Night)
            {
                foreach (var colour in new[] { edge, style.SelectedFill, style.SelectedContent, rest, style.UnselectedContent, style.HoverFill })
                {
                    colour.Blue.ShouldBe((byte)0);
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // Every kind DesktopAlerts.IsSafetyKind holds is named in the words a person reads, and nothing else is; a kind added to (or
    // taken from) that list fails here until the tooltip and this table say so too.
    [Fact]
    public void TheTooltipNamesEverySafetyKind()
    {
        var words = new Dictionary<NoteKind, string>
        {
            [NoteKind.SessionAborted] = "aborted",
            [NoteKind.MountLimit] = "mount limit",
            [NoteKind.RunStoppedUnwatched] = "no one was watching",
            [NoteKind.RunFaulted] = "fault",
        };
        var tooltip = NotificationsTab<RgbaImage>.AlertTooltip(AlertsOn(new Sink()));

        words.Keys.ShouldAllBe(kind => DesktopAlerts.IsSafetyKind(kind));
        foreach (var kind in Enum.GetValues<NoteKind>().Where(DesktopAlerts.IsSafetyKind))
        {
            words.ShouldContainKey(kind, $"{kind} alerts at Errors and safety: name it in NotificationsTab.AlertTooltip and here");
            tooltip.ShouldContain(words[kind]);
        }
    }

    [Fact]
    public async Task AChoiceChangesTheLevelAndIsSavedForTheNextStart()
    {
        var external = new FakeExternal(output);
        var alerts = AlertsOn(new Sink());

        await DesktopAlertSettings.ChooseAsync(alerts, DesktopAlertLevel.AllWarnings, external, TestContext.Current.CancellationToken);

        alerts.Level.ShouldBe(DesktopAlertLevel.AllWarnings);
        (await DesktopAlertSettings.LoadAsync(external, TestContext.Current.CancellationToken)).ShouldBe(DesktopAlertLevel.AllWarnings);
    }

    [Fact]
    public async Task TheTooltipSaysWhyWindowsRefusedTheLastAlert()
    {
        var alerts = AlertsOn(new Sink { Refusal = "Disabled: toasts are off for this app" });
        NotificationsTab<RgbaImage>.AlertTooltip(alerts).ShouldNotContain("did not show");

        alerts.Offer(new NotificationEntry(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero), NotificationSeverity.Error, "A failure", NoteKind.None), null, null);
        alerts.Complete();
        await alerts.RunAsync(TestContext.Current.CancellationToken);

        NotificationsTab<RgbaImage>.AlertTooltip(alerts).ShouldContain("toasts are off for this app");
    }
}
