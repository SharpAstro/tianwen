using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// DSN-1 v4's "Busy button" screen, read off the layout trees and the CPU renderer for the three places that run a long task:
/// the sky-map info panel's Goto (Slewing…, after the Sun's confirm too) and Solve &amp; Sync (Solving…), and the Equipment
/// tab's Discover (Discovering…). Pressed, each keeps its place, shows the spinner before the verb in progress and takes no
/// press; Done holds its result for three seconds on the fake clock and then rests; Failed shows its reason in Error; and no
/// Stop segment grows where the task has no cancel the GUI can reach, which is all three today.
/// </summary>
[Collection(ThemeCollection.Name)]
public class BusyButtonAdoptionTests
{
    private const int Width = 1200;
    private const int Height = 800;

    private static readonly ObjectInfoPanel.PanelPalette Palette = new(
        Background: new RGBAColor32(0x10, 0x10, 0x1C, 0xE0),
        Border: new RGBAColor32(0x50, 0x50, 0x60, 0xFF),
        Text: new RGBAColor32(0xDD, 0xDD, 0xDD, 0xFF),
        DimText: new RGBAColor32(0x80, 0x80, 0x88, 0xFF),
        ButtonText: new RGBAColor32(0xDD, 0xDD, 0xDD, 0xFF),
        GotoBg: new RGBAColor32(0x5A, 0x3A, 0x5A, 0xFF),
        DisabledBg: new RGBAColor32(0x38, 0x38, 0x3C, 0xFF),
        ViewBg: new RGBAColor32(0x3A, 0x4A, 0x5A, 0xFF),
        PinBg: new RGBAColor32(0x3A, 0x5A, 0x3A, 0xFF),
        UnpinBg: new RGBAColor32(0x5A, 0x3A, 0x3A, 0xFF),
        Link: new RGBAColor32(0x7A, 0xB4, 0xE8, 0xFF));

    /// <summary>Every node under <paramref name="node"/>, itself first.</summary>
    private static IEnumerable<Layout.Node> Walk(Layout.Node node)
    {
        yield return node;
        IEnumerable<Layout.Node> children = node switch
        {
            Layout.Node.Stack s => s.Children,
            Layout.Node.Overlay o => [o.Base, o.Top],
            // DIR.Lib 11.134 and later put a button's label one level deeper, inside a Wrap.
            Layout.Node.Wrap w => w.Children,
            _ => [],
        };
        foreach (var child in children)
        {
            foreach (var below in Walk(child))
            {
                yield return below;
            }
        }
    }

    private static List<Layout.Content.Text> Texts(Layout.Node root)
        => Walk(root).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().ToList();

    private static bool HasSpinner(Layout.Node root)
        => Walk(root).OfType<Layout.Node.Leaf>().Any(l => l.Content is Layout.Content.Icon { Kind: Layout.IconKind.Spinner });

    private static bool HasHit(Layout.Node root, string action)
        => Walk(root).Any(n => n.Hit is HitResult.ButtonHit b && b.Action == action);

    private static bool HasStop(Layout.Node root, string action)
        => Walk(root).Any(n => n.Hit is HitResult.ButtonHit b && b.Action == action + "/stop");

    private static Layout.Node GotoRow(Layout.BusyState? state, string? estimate = null, Layout.ConfirmState? ask = null)
    {
        var actions = new ObjectInfoPanel.PanelActions(Goto: () => { }, GotoState: state, GotoEstimate: estimate, GotoAsk: ask, ViewInPlanner: () => { });
        return ObjectInfoPanel.BuildButtonRow(in actions, in Palette).ShouldNotBeNull();
    }

    private static Layout.Node SolveRow(Layout.BusyState? state)
    {
        var actions = new ObjectInfoPanel.PanelActions(SolveSync: () => { }, SolveState: state);
        return ObjectInfoPanel.BuildButtonRow(in actions, in Palette).ShouldNotBeNull();
    }

    // ---- the info panel's Goto and Solve & Sync, on the layout tree ----

    [Fact]
    public void GotoRestsAsItsLabelWithItsHit()
    {
        var row = GotoRow(null);

        Texts(row).ShouldContain(t => t.Value == "Goto");
        HasHit(row, "ObjectInfoGoto").ShouldBeTrue("a press on the rest button posts the goto");
        HasSpinner(row).ShouldBeFalse();
    }

    [Fact]
    public void SolveSyncRestsAsItsLabelWithItsHit()
    {
        var row = SolveRow(null);

        Texts(row).ShouldContain(t => t.Value == "Solve & Sync");
        HasHit(row, "ObjectInfoSolveSync").ShouldBeTrue();
        HasSpinner(row).ShouldBeFalse();
    }

    [Fact]
    public void ABusyGotoShowsTheSpinnerAndSlewingAndTakesNoPress()
    {
        var row = GotoRow(Layout.BusyState.Busy);

        HasSpinner(row).ShouldBeTrue("the spinner sits before the verb in progress");
        var slewing = Texts(row).Single(t => t.Value == "Slewing…");
        slewing.Color.ShouldBe(GuiTheme.Palette.DimText, "the verb in progress is DimText");
        Texts(row).ShouldNotContain(t => t.Value == "Goto", "the busy button keeps its place but not its label");
        HasHit(row, "ObjectInfoGoto").ShouldBeFalse("a busy Goto takes no press");
        Texts(row).ShouldContain(t => t.Value == "View in Planner", "the rest of the row keeps its place");
    }

    [Fact]
    public void ABusySolveSyncShowsTheSpinnerAndSolvingAndTakesNoPress()
    {
        var row = SolveRow(Layout.BusyState.Busy);

        HasSpinner(row).ShouldBeTrue();
        Texts(row).ShouldContain(t => t.Value == "Solving…");
        HasHit(row, "ObjectInfoSolveSync").ShouldBeFalse();
    }

    [Fact]
    public void NoStopSegmentGrowsWhereNoCancelExists()
    {
        HasStop(GotoRow(Layout.BusyState.Busy), "ObjectInfoGoto").ShouldBeFalse("a slew has no abort the GUI reaches from the panel");
        HasStop(SolveRow(Layout.BusyState.Busy), "ObjectInfoSolveSync").ShouldBeFalse("a solve has no cancel the GUI reaches");
    }

    [Fact]
    public void AnEstimateSitsBesideABusyGotoOnlyWhereOneIsKnown()
    {
        Texts(GotoRow(Layout.BusyState.Busy, "about 12 seconds")).ShouldContain(t => t.Value == "about 12 seconds");
        Texts(GotoRow(Layout.BusyState.Busy)).ShouldNotContain(t => t.Value.StartsWith("about", StringComparison.Ordinal));
    }

    [Fact]
    public void DoneShowsItsResultAndTheDoneLabelInSuccess()
    {
        var goto_ = GotoRow(Layout.BusyState.Done("Arrived"));
        Texts(goto_).ShouldContain(t => t.Value == "Arrived");
        HasHit(goto_, "ObjectInfoGoto").ShouldBeFalse("a done button takes no press until it rests");

        var solve = SolveRow(Layout.BusyState.Done("Synced to M 31"));
        Texts(solve).ShouldContain(t => t.Value == "Synced to M 31");
        Texts(solve).Single(t => t.Value == "Synced").Color.ShouldBe(GuiTheme.Palette.Success);
    }

    [Fact]
    public void FailedRestsWithItsReasonBesideItInError()
    {
        var row = SolveRow(Layout.BusyState.Failed("no stars found"));

        Texts(row).Single(t => t.Value == "no stars found").Color.ShouldBe(GuiTheme.Palette.Error);
        HasHit(row, "ObjectInfoSolveSync").ShouldBeTrue("a failed button is the rest button again: a press tries again");
    }

    // ---- the three seconds, on the fake clock ----

    [Fact]
    public void DoneHoldsThreeSecondsOnTheFakeClockThenRests()
    {
        var clock = new FakeTimeProviderWrapper();
        var outcome = BusyOutcome.Done(clock, "Arrived");
        long Now() => BusyOutcome.Now(clock);

        BusyOutcome.StateFor(running: false, outcome, Now()).Phase.ShouldBe(Layout.BusyPhase.Done);

        clock.Advance(TimeSpan.FromMilliseconds(2900));
        BusyOutcome.StateFor(false, outcome, Now()).Phase.ShouldBe(Layout.BusyPhase.Done, "still held just under three seconds");
        BusyOutcome.IsHolding(outcome, Now()).ShouldBeTrue("the GUI owes the frame that ends it");

        clock.Advance(TimeSpan.FromMilliseconds(200));
        BusyOutcome.StateFor(false, outcome, Now()).Phase.ShouldBe(Layout.BusyPhase.Rest, "three seconds on, the button rests");
        BusyOutcome.IsHolding(outcome, Now()).ShouldBeFalse("and nothing is owed any more");
    }

    [Fact]
    public void ARunningTaskIsBusyWhateverTheLastOutcomeWas()
    {
        var clock = new FakeTimeProviderWrapper();
        var old = BusyOutcome.Failed(clock, "refused");

        BusyOutcome.StateFor(running: true, old, BusyOutcome.Now(clock)).Phase.ShouldBe(Layout.BusyPhase.Busy);
        BusyOutcome.StateFor(running: false, null, BusyOutcome.Now(clock)).Phase.ShouldBe(Layout.BusyPhase.Rest);
    }

    [Fact]
    public void AHeldOutcomeOwesTheFrameThatEndsIt()
    {
        var frames = new GuiFrameScheduler(now: 0, 1000);
        GuiFrameInputs Inputs(bool held) => new(
            GuiTab.Equipment, RunGoingOn: false, PreviewCapturing: false, SlewInFlight: false,
            Changed: false, RedrawPending: false, PendingForPointerMoveAlone: false, PointerMoveChanged: null,
            BusyDoneHeld: held);

        GuiTimeCadence.Interval(GuiTab.Equipment, false, false, false, busyDoneHeld: false).ShouldBe(GuiTimeCadence.Minute);
        GuiTimeCadence.Interval(GuiTab.Equipment, false, false, false, busyDoneHeld: true).ShouldBe(GuiTimeCadence.Progress,
            "a held Done is repainted within half a second of the moment it ends");

        frames.Check(0, Inputs(true) with { RedrawPending = true }).ShouldBeTrue("the first frame");
        frames.Check(100, Inputs(true)).ShouldBeFalse("not due yet");
        frames.Check(600, Inputs(true)).ShouldBeTrue("a frame inside half a second of the end");
    }

    // ---- the three through their tabs on the CPU renderer ----

    private static (SkyMapTab<RgbaImage> Tab, PlannerState Planner, FakeTimeProviderWrapper Clock, RgbaImageRenderer Renderer) SkyMap(
        ICelestialObjectDB db, bool sun = false)
    {
        var renderer = new RgbaImageRenderer(Width, Height);
        var now = new DateTimeOffset(2026, 6, 21, 22, 0, 0, TimeSpan.Zero);
        var tab = new SkyMapTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = FontResolver.ResolveSystemFont(), Bus = new SignalBus() };
        tab.State.Search.InfoPanel = SkyMapInfoPanelData.FromPosition(sun ? "Sun" : "Test Object", 6.0, 23.0, 45.0, -75.0, now, default)
            with { Index = sun ? CatalogIndex.Sol : null };
        var planner = new PlannerState { ObjectDb = db, SiteLatitude = 45.0, SiteLongitude = -75.0, SiteTimeZone = TimeSpan.Zero, PlanningDate = now };
        return (tab, planner, new FakeTimeProviderWrapper(now), renderer);
    }

    private static void Paint(SkyMapTab<RgbaImage> tab, PlannerState planner, FakeTimeProviderWrapper clock)
        => tab.Render(planner, new RectF32(0, 0, Width, Height), clock);

    // Every word the frame laid out: text leaves and tooltips (a result beside a busy button held in a row is its tooltip).
    private static string[] Words(SkyMapTab<RgbaImage> tab)
        => [.. tab.GetCapturedLayout().SelectMany(a => new[]
            {
                a.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } ? text.Value : null,
                a.Node.Tooltip,
            }).OfType<string>()];

    private static bool Has(PixelWidgetBase<RgbaImage> widget, string action)
        => widget.GetRegisteredRegions().Any(r => r.Result is HitResult.ButtonHit b && b.Action == action);

    [Fact]
    public async Task TheSkyMapsGotoRestsGoesBusyAndComesBackWhenTheSlewEnds()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var (tab, planner, clock, renderer) = SkyMap(db);
        using var _ = renderer;
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeTrue("rest");

        tab.State.ActiveSlewTarget = new SlewTargetInfo("Test Object", 6.0, 23.0);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeFalse("a slew in flight: the button is busy and takes no press");
        Has(tab, "ObjectInfoGoto/stop").ShouldBeFalse("and grows no Stop, there is no abort to reach");

        tab.State.ActiveSlewTarget = null;
        tab.State.GotoOutcome = BusyOutcome.Done(clock, "Arrived");
        tab.State.GotoOutcomeTarget = "Test Object";
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeFalse("Done holds its result");

        clock.Advance(TimeSpan.FromSeconds(3));
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeTrue("three seconds on the fake clock, the button rests");
    }

    /// <summary>
    /// Slewing and the outcome are the slewed-to object's: another object's panel keeps a resting Goto while the mount slews
    /// elsewhere, and shows no Arrived or reason of a goto that was not its own.
    /// </summary>
    [Fact]
    public async Task AnotherObjectsGotoRestsWhileTheMountSlewsElsewhereAndShowsNoOutcomeOfThatSlew()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var (tab, planner, clock, renderer) = SkyMap(db);
        using var _ = renderer;

        tab.State.ActiveSlewTarget = new SlewTargetInfo("Some Other Object", 1.0, -10.0);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeTrue("the slew is another object's: this panel's Goto rests");

        tab.State.ActiveSlewTarget = null;
        tab.State.GotoOutcome = BusyOutcome.Failed(clock, "mount refused");
        tab.State.GotoOutcomeTarget = "Some Other Object";
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeTrue("and it is still the rest button");
        Words(tab).ShouldNotContain("mount refused", "the other goto's reason is not shown here, as text or tooltip");

        tab.State.GotoOutcome = BusyOutcome.Done(clock, "Arrived");
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeTrue("nor its Done");
        Words(tab).ShouldNotContain("Arrived");

        // The same outcome, named for this panel's object, does show: the test above is not blind to it.
        tab.State.GotoOutcomeTarget = "Test Object";
        Paint(tab, planner, clock);
        Words(tab).ShouldContain("Arrived");
    }

    [Fact]
    public async Task TheSunsGotoAsksThenRunsIntoTheBusyButton()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var (tab, planner, clock, renderer) = SkyMap(db, sun: true);
        using var _ = renderer;
        var slews = new List<SkyMapSlewToObjectSignal>();
        var bus = tab.Bus.ShouldNotBeNull();
        bus.Subscribe<SkyMapSlewToObjectSignal>(slews.Add);
        Paint(tab, planner, clock);

        void Press(string action)
        {
            var r = tab.GetRegisteredRegions().First(r => r.Result is HitResult.ButtonHit b && b.Action == action);
            UiRouting.Route(tab,
                new InputEvent.MouseDown(r.X + r.Width / 2f, r.Y + r.Height / 2f, MouseButton.Left, InputModifier.None, 1),
                new InputEvent.MouseUp(r.X + r.Width / 2f, r.Y + r.Height / 2f, MouseButton.Left, InputModifier.None));
            bus.ProcessPending(new BackgroundTaskTracker());
            Paint(tab, planner, clock);
        }

        Press("ObjectInfoGoto");
        slews.ShouldBeEmpty("the first press only asks");

        var confirm = tab.GetRegisteredRegions().First(r => r.Result is HitResult.ListItemHit { Index: 0 });
        UiRouting.Route(tab,
            new InputEvent.MouseDown(confirm.X + confirm.Width / 2f, confirm.Y + confirm.Height / 2f, MouseButton.Left, InputModifier.None, 1),
            new InputEvent.MouseUp(confirm.X + confirm.Width / 2f, confirm.Y + confirm.Height / 2f, MouseButton.Left, InputModifier.None));
        bus.ProcessPending(new BackgroundTaskTracker());
        slews.Count.ShouldBe(1);
        slews[0].Confirmed.ShouldBeTrue();

        // The handler sets the slew; the next frame is the busy button.
        tab.State.ActiveSlewTarget = new SlewTargetInfo("Sun", 6.0, 23.0);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoGoto").ShouldBeFalse("after the confirm the Sun's Goto runs into the busy button");
    }

    [Fact]
    public async Task TheMountsSolveSyncGoesBusyAndShowsItsFailureThenRests()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var (tab, planner, clock, renderer) = SkyMap(db);
        using var _ = renderer;
        tab.State.Search.InfoPanel = tab.State.Search.InfoPanel!.Value with { IsMount = true };
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoSolveSync").ShouldBeTrue("rest");

        tab.State.SolveSyncInProgress = true;
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoSolveSync").ShouldBeFalse("busy: no press");

        tab.State.SolveSyncInProgress = false;
        tab.State.SolveOutcome = BusyOutcome.Failed(clock, "no stars found");
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        Paint(tab, planner, clock);
        Has(tab, "ObjectInfoSolveSync").ShouldBeTrue("a failed solve is the rest button again, with the reason beside it");

        clock.Advance(TimeSpan.FromSeconds(3));
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        tab.State.SolveOutcome.ShouldNotBeNull();
        BusyOutcome.IsHolding(tab.State.SolveOutcome, tab.Ui.MotionMilliseconds).ShouldBeFalse("the reason is dropped after the hold");
    }

    private static (EquipmentTab<RgbaImage> Tab, GuiAppState App, FakeTimeProviderWrapper Clock, RgbaImageRenderer Renderer) Equipment()
    {
        var renderer = new RgbaImageRenderer(Width, Height);
        var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = FontResolver.ResolveSystemFont(), Bus = new SignalBus() };
        var app = new GuiAppState { ActiveProfile = new Profile(Guid.NewGuid(), "Test", ProfileData.Empty) };
        return (tab, app, new FakeTimeProviderWrapper(), renderer);
    }

    [Fact]
    public void DiscoverRestsGoesBusyShowsTheCountForThreeSecondsAndRests()
    {
        var (tab, app, clock, renderer) = Equipment();
        using var _ = renderer;
        void Paint() => tab.Render(app, new RectF32(0, 0, Width, Height));
        Paint();
        Has(tab, "Discover").ShouldBeTrue("rest");

        tab.State.IsDiscovering = true;
        Paint();
        Has(tab, "Discover").ShouldBeFalse("busy: Discovering… takes no press");
        Has(tab, "Discover/stop").ShouldBeFalse("and has no Stop, the discovery has no cancel the GUI reaches");

        tab.State.IsDiscovering = false;
        tab.State.DiscoverOutcome = BusyOutcome.Done(clock, "Found 3 devices");
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        Paint();
        Has(tab, "Discover").ShouldBeFalse("Done holds the found count");

        clock.Advance(TimeSpan.FromSeconds(3));
        tab.Ui.MotionMilliseconds = BusyOutcome.Now(clock);
        Paint();
        Has(tab, "Discover").ShouldBeTrue("three seconds on, it rests");
    }

    [Fact]
    public void ADiscoverPressTakesItsShiftFromThePress()
    {
        var (tab, app, _, renderer) = Equipment();
        using var _r = renderer;
        var posted = new List<DiscoverDevicesSignal>();
        var bus = tab.Bus.ShouldNotBeNull();
        bus.Subscribe<DiscoverDevicesSignal>(posted.Add);
        tab.Render(app, new RectF32(0, 0, Width, Height));

        app.LastClickModifiers = InputModifier.Shift;
        var r = tab.GetRegisteredRegions().First(r => r.Result is HitResult.ButtonHit { Action: "Discover" });
        UiRouting.Route(tab,
            new InputEvent.MouseDown(r.X + r.Width / 2f, r.Y + r.Height / 2f, MouseButton.Left, InputModifier.Shift, 1),
            new InputEvent.MouseUp(r.X + r.Width / 2f, r.Y + r.Height / 2f, MouseButton.Left, InputModifier.Shift));
        bus.ProcessPending(new BackgroundTaskTracker());

        posted.Count.ShouldBe(1);
        posted[0].IncludeFake.ShouldBeTrue("Shift includes the fake devices");
    }
}
