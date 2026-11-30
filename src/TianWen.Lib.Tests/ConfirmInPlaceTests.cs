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
/// DSN-1 v4's "Confirm in place" screen, read off the CPU renderer for the three actions that cost something: the profile
/// panel's OTA Remove, the sky-map panel's Goto when the object is the Sun, and the live session's Abort. Each asks in its own
/// place on the first press and posts nothing; only the confirming press posts, once; Cancel, Escape and a press elsewhere
/// close with nothing posted; the second press of a double-click posts nothing; the confirming button holds the keyboard.
/// </summary>
[Collection(ThemeCollection.Name)]
public class ConfirmInPlaceTests
{
    private const int Width = 1200;
    private const int Height = 800;

    private readonly record struct Spot(float X, float Y, float W, float H)
    {
        public float CX => X + W / 2f;
        public float CY => Y + H / 2f;
    }

    /// <summary>One place that asks: how to paint it, find its rest button and strip, press it, and count what it posted.</summary>
    private sealed class Subject(
        PixelWidgetBase<RgbaImage> widget, Action paint, Func<HitResult, bool> isRest,
        string listId, SignalBus bus, Func<int> posts) : IDisposable
    {
        public IDisposable? Owner { get; init; }
        public int Posts => posts();

        public void Paint() => paint();

        /// <summary>Delivers what was posted and repaints.</summary>
        public void Pump()
        {
            bus.ProcessPending(new BackgroundTaskTracker());
            paint();
        }

        public Spot Rest()
        {
            var r = widget.GetRegisteredRegions().First(r => isRest(r.Result));
            return new Spot(r.X, r.Y, r.Width, r.Height);
        }

        public Spot Item(int index)
        {
            var r = widget.GetRegisteredRegions().Single(r => r.Result is HitResult.ListItemHit li && li.ListId == listId && li.Index == index);
            return new Spot(r.X, r.Y, r.Width, r.Height);
        }

        public bool IsAsking => widget.GetRegisteredRegions().Any(r => r.Result is HitResult.ListItemHit li && li.ListId == listId);

        public void Press(Spot s, int clicks = 1)
        {
            UiRouting.Route(widget,
                new InputEvent.MouseDown(s.CX, s.CY, MouseButton.Left, InputModifier.None, clicks),
                new InputEvent.MouseUp(s.CX, s.CY, MouseButton.Left, InputModifier.None));
            Pump();
        }

        public void Key(InputKey key)
        {
            UiRouting.RouteKey(widget, key);
            Pump();
        }

        public void Dispose() => Owner?.Dispose();
    }

    private static Subject Remove(float dpi = 1f)
    {
        var renderer = new RgbaImageRenderer(Width, Height);
        var bus = new SignalBus();
        var posts = 0;
        bus.Subscribe<UpdateProfileSignal>(_ => posts++);
        var none = NoneDevice.Instance.DeviceUri;
        var data = new ProfileData(Mount: none, Guider: none,
            OTAs: [new OTAData("Esprit", 1000, Camera: none, Cover: null, Focuser: null, FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null)]);
        var app = new GuiAppState { ActiveProfile = new Profile(Guid.NewGuid(), "Test", data) };
        var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = dpi, FontPath = FontResolver.ResolveSystemFont(), Bus = bus };
        void Paint() => tab.Render(app, new RectF32(0, 0, Width, Height));
        var subject = new Subject(tab, Paint,
            r => r is HitResult.ButtonHit { Action: "RemoveOta0" }, "equipment-remove-ota-0", bus, () => posts) { Owner = renderer };
        Paint();
        return subject;
    }

    private static async Task<(Subject Subject, List<SkyMapSlewToObjectSignal> Slews)> SunGotoAsync(bool failedBefore = false)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var renderer = new RgbaImageRenderer(Width, Height);
        var bus = new SignalBus();
        var slews = new List<SkyMapSlewToObjectSignal>();
        bus.Subscribe<SkyMapSlewToObjectSignal>(slews.Add);
        var now = new DateTimeOffset(2026, 6, 21, 22, 0, 0, TimeSpan.Zero);
        var tab = new SkyMapTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = FontResolver.ResolveSystemFont(), Bus = bus };
        tab.State.Search.InfoPanel = SkyMapInfoPanelData.FromPosition("Sun", 6.0, 23.0, 45.0, -75.0, now, default) with { Index = CatalogIndex.Sol };
        var planner = new PlannerState { ObjectDb = db, SiteLatitude = 45.0, SiteLongitude = -75.0, SiteTimeZone = TimeSpan.Zero, PlanningDate = now };
        var clock = new FakeTimeProviderWrapper(now);
        if (failedBefore)
        {
            tab.State.GotoOutcome = BusyOutcome.Failed(clock, "mount refused");
            tab.State.GotoOutcomeTarget = "Sun";
        }
        void Paint() => tab.Render(planner, new RectF32(0, 0, Width, Height), clock);
        var subject = new Subject(tab, Paint,
            r => r is HitResult.ButtonHit { Action: "ObjectInfoGoto" }, "skymap-sun-goto-confirm", bus, () => slews.Count) { Owner = renderer };
        Paint();
        return (subject, slews);
    }

    private static Subject Abort()
    {
        var renderer = new RgbaImageRenderer(Width, Height);
        var bus = new SignalBus();
        var posts = 0;
        bus.Subscribe<ConfirmAbortSessionSignal>(_ => posts++);
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = FontResolver.ResolveSystemFont(), Bus = bus };
        var state = new LiveSessionState { IsRunning = true };
        void Paint() => tab.Render(state, new RectF32(0, 0, Width, Height), SystemTimeProvider.Instance);
        var subject = new Subject(tab, Paint,
            r => r is HitResult.ButtonHit { Action: "AbortSession" }, "live-session-abort-confirm", bus, () => posts) { Owner = renderer };
        Paint();
        return subject;
    }

    public static TheoryData<string> Places => ["remove", "sun", "abort"];

    private static async Task<Subject> OpenAsync(string place) => place switch
    {
        "remove" => Remove(),
        "sun" => (await SunGotoAsync()).Subject,
        _ => Abort(),
    };

    [Theory]
    [MemberData(nameof(Places))]
    public async Task TheFirstPressAsksInPlaceAndPostsNothing(string place)
    {
        using var s = await OpenAsync(place);
        s.IsAsking.ShouldBeFalse();

        s.Press(s.Rest());

        s.IsAsking.ShouldBeTrue("the first press opens the question");
        s.Posts.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task TheConfirmingPressPostsOnceAndCloses(string place)
    {
        using var s = await OpenAsync(place);
        s.Press(s.Rest());

        s.Press(s.Item(0));

        s.Posts.ShouldBe(1);
        s.IsAsking.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task CancelClosesWithNothingPosted(string place)
    {
        using var s = await OpenAsync(place);
        s.Press(s.Rest());

        s.Press(s.Item(1));

        s.IsAsking.ShouldBeFalse();
        s.Posts.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task EscapeClosesWithNothingPosted(string place)
    {
        using var s = await OpenAsync(place);
        s.Press(s.Rest());

        s.Key(InputKey.Escape);

        s.IsAsking.ShouldBeFalse();
        s.Posts.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task APressElsewhereClosesWithNothingPosted(string place)
    {
        using var s = await OpenAsync(place);
        s.Press(s.Rest());

        s.Press(new Spot(2f, 2f, 0f, 0f));

        s.IsAsking.ShouldBeFalse();
        s.Posts.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task TheSecondPressOfADoubleClickPostsNothing(string place)
    {
        using var s = await OpenAsync(place);
        var rest = s.Rest();
        s.Press(rest);

        // The second press of the double-click lands where the first one did.
        s.Press(rest, clicks: 2);
        s.Posts.ShouldBe(0, "a clumsy double-click lands nothing");

        // Nor does a double-click on the confirming button itself: the question stays open.
        s.IsAsking.ShouldBeTrue();
        s.Press(s.Item(0), clicks: 2);
        s.Posts.ShouldBe(0);
    }

    [Fact]
    public async Task AFailedSunSlewAsksAgainAndPostsNothingOnTheRetry()
    {
        var (s, slews) = await SunGotoAsync(failedBefore: true);
        using var _ = s;

        s.Press(s.Rest());

        s.IsAsking.ShouldBeTrue("the retry of a failed Sun slew asks first");
        slews.ShouldBeEmpty();
    }

    [Fact]
    public void AnAbortQuestionLeftOpenWhenTheRunEndsIsGoneForTheNextRun()
    {
        var renderer = new RgbaImageRenderer(Width, Height);
        using var _ = renderer;
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = 1f, FontPath = FontResolver.ResolveSystemFont(), Bus = new SignalBus() };
        var state = new LiveSessionState { IsRunning = true };
        void Paint() => tab.Render(state, new RectF32(0, 0, Width, Height), SystemTimeProvider.Instance);
        bool Asking() => tab.GetRegisteredRegions().Any(r => r.Result is HitResult.ListItemHit { ListId: "live-session-abort-confirm" });
        Paint();
        UiRouting.RouteKey(tab, InputKey.Escape);
        Paint();
        Asking().ShouldBeTrue();

        state.IsRunning = false;
        Paint();
        state.IsRunning = true;
        Paint();

        Asking().ShouldBeFalse("a new run does not open already asking");
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task TheConfirmingButtonHoldsTheKeyboard(string place)
    {
        using var s = await OpenAsync(place);
        s.Press(s.Rest());

        s.Key(InputKey.Enter);

        s.Posts.ShouldBe(1, "Enter on the confirming button confirms once");
        s.IsAsking.ShouldBeFalse();
    }

    [Fact]
    public async Task TheSunGotoPostsTheSlewConfirmed()
    {
        var (s, slews) = await SunGotoAsync();
        using var _ = s;
        s.Press(s.Rest());
        s.Press(s.Item(0));

        var slew = slews.ShouldHaveSingleItem();
        slew.Index.ShouldBe(CatalogIndex.Sol);
        slew.Confirmed.ShouldBeTrue("the handler refuses a Sun slew that does not say so");
    }

    [Fact]
    public void EscapeInARunningSessionAsksTheSameQuestionAsAbort()
    {
        using var s = Abort();

        s.Key(InputKey.Escape);

        s.IsAsking.ShouldBeTrue();
        s.Posts.ShouldBe(0);
    }

    [Fact]
    public void TheRemoveLabelRestsInError()
    {
        using var s = Remove();
        var rest = s.Rest();
        var surface = ((RgbaImageRenderer)s.Owner!).Surface;
        var error = GuiTheme.Palette.Error;

        var found = false;
        for (var y = (int)rest.Y; y < (int)(rest.Y + rest.H) && !found; y++)
        {
            for (var x = (int)rest.X; x < (int)(rest.X + rest.W) && !found; x++)
            {
                var i = (y * Width + x) * 4;
                found = Math.Abs(surface.Pixels[i] - error.Red) < 40 && Math.Abs(surface.Pixels[i + 1] - error.Green) < 40
                    && Math.Abs(surface.Pixels[i + 2] - error.Blue) < 40;
            }
        }
        found.ShouldBeTrue("the label's ink is the palette's Error");
    }
}
