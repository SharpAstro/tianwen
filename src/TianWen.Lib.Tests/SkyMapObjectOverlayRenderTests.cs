using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Offline render test for the shared CPU-primitive object-overlay path
/// (<c>SkyMapTab.RenderObjectOverlayPrimitive</c>) that the browser sky map uses in place of the
/// desktop GPU instanced-ellipse pipeline. Rendered over the CPU <see cref="RgbaImageRenderer"/>; no
/// GPU/device, so it pins that the [O] overlay actually draws markers + labels (the net-new code), by
/// diffing an overlay-off frame against an overlay-on frame over a DSO-dense region.
/// </summary>
[Collection("Astrometry")]
public sealed class SkyMapObjectOverlayRenderTests
{
    // A SkyMapTab over the CPU surface that routes the object overlay through the shared primitive path
    // (exactly what WebSkyMapTab does over WebGL) and publishes the view matrix each frame the way the
    // real GPU pipelines do, so the overlay + label projections have a matrix consistent with the centre.
    private sealed class OverlayTestSkyMapTab(RgbaImageRenderer renderer) : SkyMapTab<RgbaImage>(renderer)
    {
        protected override void RenderSkyMap(
            ICelestialObjectDB db, RectF32 contentRect,
            DateTimeOffset viewingTime, double siteLat, double siteLon, SiteContext site,
            SkyMapDrawPhase phase = SkyMapDrawPhase.All)
        {
            base.RenderSkyMap(db, contentRect, viewingTime, siteLat, siteLon, site, phase); // background fill
            State.CurrentViewMatrix = State.ComputeViewMatrix();
        }

        protected override void RenderObjectOverlay(
            ICelestialObjectDB db, RectF32 contentRect,
            float baseFontSize, SiteContext site, bool clipBelowHorizon, PlannerState plannerState,
            bool showAllOverlays)
            => RenderObjectOverlayPrimitive(db, contentRect, baseFontSize,
                site, clipBelowHorizon, plannerState, showAllOverlays);

        // The names the last frame drew before the objects': planets, comets, radiants.
        public RectF32[] NamesBefore => [.. LabelReservations().Select(r => new RectF32(r.X, r.Y, r.W, r.H))];
    }

    [Fact]
    public async Task ObjectOverlay_Primitive_DrawsMarkersAndLabels_OverDenseRegion()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        const int w = 900, h = 900;
        using var renderer = new RgbaImageRenderer(w, h);
        // Font is a widget-owned property now (host-set), not a Render argument.
        var tab = new OverlayTestSkyMapTab(renderer) { FontPath = AppFace.Text };

        // A fixed winter night at a mid-northern site so the sky is dark and positions are deterministic.
        var state = new PlannerState
        {
            ObjectDb = db,
            SiteLatitude = 48.0,
            SiteLongitude = 11.0,
            SiteTimeZone = TimeSpan.FromHours(1),
            PlanningDate = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.FromHours(1)),
        };
        var time = new FakeTimeProviderWrapper(state.PlanningDate.Value);
        var content = new RectF32(0, 0, w, h);

        // First render initialises the view to the celestial pole; then aim at the Sagittarius Milky Way
        // (RA 18h, Dec -24 deg), packed with Messier nebulae / clusters, at a wide FOV, overlay OFF.
        tab.State.ShowObjectOverlay = false;
        tab.Render(state, content, time);

        tab.State.CenterRA = 18.0;
        tab.State.CenterDec = -24.0;
        tab.State.FieldOfViewDeg = 30.0;

        tab.Render(state, content, time);
        byte[] off = [.. renderer.Surface.Pixels];

        // Same view, overlay ON. Only the [O] catalog markers + labels differ between the two frames,
        // so the pixel diff IS the overlay footprint.
        tab.State.ShowObjectOverlay = true;
        tab.Render(state, content, time);
        var on = renderer.Surface.Pixels;

        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "skymap-overlay-on.png"),
            PngWriter.Encode(on, renderer.Surface.Width, renderer.Surface.Height));

        long changed = 0;
        for (var i = 0; i + 3 < on.Length && i + 3 < off.Length; i += 4)
        {
            if (on[i] != off[i] || on[i + 1] != off[i + 1] || on[i + 2] != off[i + 2])
            {
                changed++;
            }
        }

        // A DSO-dense 30-degree field draws many marker ellipses/crosses + label glyphs; the overlay
        // footprint is well into the thousands of pixels. 500 cleanly separates "the overlay drew" from
        // "nothing changed" (the pre-wiring web behaviour, where the base RenderObjectOverlay is a no-op).
        changed.ShouldBeGreaterThan(500,
            "enabling the [O] overlay drew too few pixels; the primitive overlay path may not be rendering");

        // The overlay-on render must ALSO register clickable label regions, so a click on a label selects
        // the object (the web-only "clicking the label doesn't select" bug: the CPU/primitive path drew the
        // label text but registered no hit region, unlike the desktop GPU path). See SkyMapTab.ObjectOverlay.
        var labelRegions = tab.GetRegisteredRegions()
            .Count(r => r.Result is HitResult.ButtonHit { Action: { } act } && act.StartsWith("SkyMapObjectLabel:"));
        labelRegions.ShouldBeGreaterThan(0,
            "the [O] overlay should register clickable label regions so label clicks select the object");
    }

    /// <summary>
    /// Labels are skipped on a frame where the VIEW MOVED, and drawn again once it holds still.
    ///
    /// <para>Measured in the browser over a 40-frame dense zoom, placement plus text was 3,275 ms
    /// against 1,253 for the candidate gather, 605 for the markers and 306 for the projection --
    /// about half of every frame, spent on text sliding past too fast to read. Markers are NOT
    /// skipped, so the sky itself never goes blank.</para>
    ///
    /// <para><b>The first frame must count as still.</b> The previous-view seeds are NaN and NaN
    /// compares unequal to everything, so deriving "moved" from them alone made the very first render
    /// suppress its own labels -- which a host that debounces a repaint hides, and a host that never
    /// repaints by itself (this renderer) makes permanent. That is the regression this pins; it was
    /// caught by the test above going red, not by review.</para>
    /// </summary>
    [Fact]
    public async Task Labels_AreSkippedWhileTheViewMoves_AndComeBackWhenItStops()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);

        const int w = 900, h = 900;
        using var renderer = new RgbaImageRenderer(w, h);
        var tab = new OverlayTestSkyMapTab(renderer) { FontPath = AppFace.Text };
        var state = new PlannerState
        {
            ObjectDb = db,
            SiteLatitude = 48.0,
            SiteLongitude = 11.0,
            SiteTimeZone = TimeSpan.FromHours(1),
            PlanningDate = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.FromHours(1)),
        };
        var time = new FakeTimeProviderWrapper(state.PlanningDate.Value);
        var content = new RectF32(0, 0, w, h);

        int LabelRegions() => tab.GetRegisteredRegions()
            .Count(r => r.Result is HitResult.ButtonHit { Action: { } act } && act.StartsWith("SkyMapObjectLabel:"));

        tab.State.ShowObjectOverlay = true;
        tab.State.CenterRA = 18.0;
        tab.State.CenterDec = -24.0;
        tab.State.FieldOfViewDeg = 30.0;

        // First frame: no previous view, so nothing moved.
        tab.Render(state, content, time);
        tab.OverlayLabelsPending.ShouldBeFalse("the first frame has no previous view and so no motion");
        LabelRegions().ShouldBeGreaterThan(0, "the first frame must draw labels");

        // A zoom: this frame moved.
        tab.State.FieldOfViewDeg = 24.0;
        tab.Render(state, content, time);
        tab.OverlayLabelsPending.ShouldBeTrue("a moving frame owes the host a settle repaint");
        LabelRegions().ShouldBe(0, "labels must be skipped while the view is moving");

        // Held still: the settle frame draws them again.
        tab.Render(state, content, time);
        tab.OverlayLabelsPending.ShouldBeFalse();
        LabelRegions().ShouldBeGreaterThan(0, "labels must come back once the view stops");

        // A PAN moves the view too, by centre rather than by field of view.
        tab.State.CenterRA = 18.5;
        tab.Render(state, content, time);
        tab.OverlayLabelsPending.ShouldBeTrue("a pan is motion just as much as a zoom is");
        LabelRegions().ShouldBe(0);
    }

    // The middle of a night of this month at the test site, and the map looking at one place of it, at rest.
    private static OverlayTestSkyMapTab At(
        RgbaImageRenderer renderer, ICelestialObjectDB db, int month, double ra, double dec, double fov, float dpi, out DateTimeOffset night, double latitude = 48.0,
        SignalBus? bus = null)
    {
        night = new DateTimeOffset(2026, month, 21, 0, 0, 0, TimeSpan.FromHours(1));
        var state = new PlannerState { ObjectDb = db, SiteLatitude = latitude, SiteLongitude = 11.0, SiteTimeZone = TimeSpan.FromHours(1), PlanningDate = night };
        var time = new FakeTimeProviderWrapper(night);
        var content = new RectF32(0, 0, renderer.Width, renderer.Height);
        var tab = new OverlayTestSkyMapTab(renderer) { FontPath = AppFace.Text, DpiScale = dpi, RecordPlacedLabels = true, Bus = bus };
        tab.State.ShowObjectOverlay = true;
        tab.Render(state, content, time);
        (tab.State.CenterRA, tab.State.CenterDec, tab.State.FieldOfViewDeg) = (ra, dec, fov);
        tab.Render(state, content, time); // the view moved, so this frame has no labels
        tab.Render(state, content, time);
        return tab;
    }

    private static string[] LabelsOf(OverlayTestSkyMapTab tab)
        => [.. tab.GetRegisteredRegions().Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action)
            .Where(a => a.StartsWith("SkyMapObjectLabel:", StringComparison.Ordinal)).Select(a => a["SkyMapObjectLabel:".Length..])];

    /// <summary>
    /// The browser's map drew every label at its own fixed side whether another stood there or not. In the reported view (2026-12-28,
    /// twenty degrees about the Hyades at 175 %) six names lay on Lynds 1551 and three on T Tauri, and none could be read.
    /// </summary>
    [Theory]
    [InlineData("hyades", 12, 4.5, 16.0, 20.0, 1.75f)] // the report
    [InlineData("hyades-100", 12, 4.5, 16.0, 20.0, 1f)]
    [InlineData("lynds-1551", 12, 4.526, 18.13, 0.45, 1.75f)] // narrow enough for the stars behind its jets
    [InlineData("orion", 12, 5.6, -3.0, 25.0, 1.5f)]
    [InlineData("sagittarius", 6, 18.0, -24.0, 30.0, 1.5f)]
    [InlineData("half-the-sky", 6, 18.0, 20.0, 90.0, 1f)] // crowded: the labels keep their sides, and give way
    public async Task NoLabelStandsOverAnother(string name, int month, double ra, double dec, double fov, float dpi)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        using var renderer = new RgbaImageRenderer(1400, 900);

        var tab = At(renderer, db, month, ra, dec, fov, dpi, out _);
        HomeSharingTests.Keep(renderer, "labels-" + name);

        var boxes = tab.PlacedMapLabels.ConvertAll(l => l.Box);
        boxes.Count.ShouldBeGreaterThan(3, "labels are what this is about");
        boxes.Where((box, i) => boxes.Skip(i + 1).Any(other => Overlap(box, other))).Count()
            .ShouldBe(0, $"labels over another, of {boxes.Count}: {string.Join(", ", LabelsOf(tab))}");
    }

    private static bool Overlap(RectF32 a, RectF32 b)
        => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    /// <summary>
    /// The map had room for 80 names at every zoom and used it: over a quarter of the sky there were sixty, most of them bare numbers
    /// (reported 2026-12-29). Zoomed out it names fewer, and what it names is what people know.
    /// </summary>
    [Theory]
    [InlineData("desk", 1400u, 900u)]
    [InlineData("phone", 390u, 620u)]
    public async Task TheNamesThinOutAsTheMapIsZoomedOut(string pane, uint width, uint height)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        using var renderer = new RgbaImageRenderer(width, height);

        string[] Names(double fov)
        {
            var tab = At(renderer, db, 6, 18.0, -10.0, fov, 1f, out _);
            HomeSharingTests.Keep(renderer, $"names-{pane}-{fov:0}");
            return LabelsOf(tab);
        }

        var (near, mid, wide, all) = (Names(30.0), Names(60.0), Names(90.0), Names(150.0));

        TestContext.Current.TestOutputHelper?.WriteLine($"{pane}: {near.Length} names at 30 degrees, {mid.Length} at 60, {wide.Length} at 90, {all.Length} at 150");
        mid.Length.ShouldBeLessThan(near.Length, string.Join(", ", near));
        wide.Length.ShouldBeLessThan(mid.Length, string.Join(", ", mid));
        all.Length.ShouldBeLessThan(wide.Length, string.Join(", ", wide));
        all.Length.ShouldBeGreaterThanOrEqualTo(4, string.Join(", ", all));
        foreach (var names in new[] { wide, all })
        {
            names.Where(n => n.Any(char.IsAsciiDigit) && !(n[0] == 'M' && n.Skip(1).All(char.IsAsciiDigit))).ShouldBeEmpty("a bare number: " + string.Join(", ", names));
            names.ShouldBeUnique();
        }
        wide.ShouldContain("Lagoon Nebula");
        wide.ShouldContain("Antares");
    }

    /// <summary>
    /// A planet's name is drawn before the objects' names, by a routine that looks at nothing: in the reported view "Uranus" stood on
    /// "IC 2016". An object's name gives way to it, and to a comet's and a radiant's, which come the same way.
    /// </summary>
    [Fact]
    public async Task AnObjectsNameGivesWayToAPlanets()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        using var renderer = new RgbaImageRenderer(1400, 900);

        var tab = At(renderer, db, 12, 4.5, 16.0, 20.0, 1.75f, out _);

        var uranus = tab.NamesBefore.ShouldHaveSingleItem();
        tab.PlacedMapLabels.Count.ShouldBeGreaterThan(3);
        tab.PlacedMapLabels.Where(l => Overlap(l.Box, uranus)).ShouldBeEmpty(string.Join(", ", LabelsOf(tab)));
    }

    /// <summary>
    /// A click on an object's marker, its name's click too, opens the object the map drew there. Both of these have other entries
    /// cross-linked to them: 47 Tucanae a star's numbers at the same place, the Prawn Nebula a star inside it. The Coathanger and M24 are
    /// made of stars, and one of those lies in the middle.
    /// </summary>
    [Theory]
    [InlineData("NGC 104", "47 Tucanae", 12, 5.0)]
    [InlineData("IC 4628", "Prawn Nebula", 6, 5.0)]
    [InlineData("IC 4628", "Prawn Nebula", 6, 30.0)]
    [InlineData("Cr 399", "Coathanger", 7, 30.0)]
    [InlineData("IC 4715", "Small Sagittarius Star Cloud", 6, 30.0)]
    public async Task AClickOnAMarkerOpensTheObjectTheMapDrew(string designation, string name, int month, double fov)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        db.TryLookupByIndex(designation, out var drawn).ShouldBeTrue();
        using var renderer = new RgbaImageRenderer(1400, 900);
        var tab = At(renderer, db, month, drawn.RA, drawn.Dec, fov, 1f, out var night, latitude: -35.0); // all of them stand high enough there
        LabelsOf(tab).ShouldContain(name);
        var search = new SkyMapSearchState();
        var site = SiteContext.Create(-35.0, 11.0, night);

        SkyMapSearchActions.SelectObjectByClick(search, tab.State, db, -35.0, 11.0, night, site,
            renderer.Width / 2f, renderer.Height / 2f, tab.State.CurrentViewMatrix,
            SkyMapProjection.PixelsPerRadian(renderer.Height, fov), renderer.Width / 2f, renderer.Height / 2f).ShouldBeTrue();

        var panel = search.InfoPanel.ShouldNotBeNull();
        panel.Name.ShouldBe(name);
        panel.Index.ShouldBe(drawn.Index);
    }

    /// <summary>
    /// A written name opens the object it names, also where a smaller entry lies on the same spot. A click on the marker takes the
    /// smallest there, and the name's click did the same: "Tadpoles Nebula" opened Sh2-236, half an arcminute beside its middle.
    /// </summary>
    [Theory]
    [InlineData("IC 410", "Tadpoles Nebula", 12, 5.0)]
    [InlineData("IC 1795", "Fish Head Nebula", 10, 5.0)]
    [InlineData("NGC 5457", "Pinwheel Galaxy", 4, 5.0)]
    public async Task AClickOnANameOpensWhatItSays(string designation, string name, int month, double fov)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        db.TryLookupByIndex(designation, out var drawn).ShouldBeTrue();
        using var renderer = new RgbaImageRenderer(1400, 900);
        var bus = new SignalBus();
        var clicks = new System.Collections.Generic.List<SkyMapClickSelectSignal>();
        bus.Subscribe<SkyMapClickSelectSignal>(clicks.Add);
        var tab = At(renderer, db, month, drawn.RA, drawn.Dec, fov, 1f, out var night, bus: bus);

        var label = tab.GetRegisteredRegions().Single(r => r.Result is HitResult.ButtonHit { Action: var action } && action == "SkyMapObjectLabel:" + name);
        label.OnClick.ShouldNotBeNull()(InputModifier.None);
        bus.ProcessPending();

        var click = clicks.ShouldHaveSingleItem();
        SkyMapSearchActions.SelectAtScreenPoint(tab.State, db, 48.0, 11.0, night, click.ScreenX, click.ScreenY, click.Modifiers, [], named: click.Named)
            .ShouldBeTrue();
        var panel = tab.State.Search.InfoPanel.ShouldNotBeNull();
        panel.Name.ShouldBe(name);
        panel.Index.ShouldBe(drawn.Index);
    }

    /// <summary>
    /// An association counted as a star (<see cref="ObjectType"/>'s IsStar) and was held to the brightness a star needs, so the only two
    /// bright ones, known to everyone with binoculars, were on no map wider than two degrees.
    /// </summary>
    [Theory]
    [InlineData("Cr 399", "Coathanger", 7)]
    [InlineData("IC 4715", "Small Sagittarius Star Cloud", 6)]
    public async Task ABrightAssociationIsNamedOnAWideMap(string designation, string name, int month)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        db.TryLookupByIndex(designation, out var drawn).ShouldBeTrue();
        using var renderer = new RgbaImageRenderer(1400, 900);

        LabelsOf(At(renderer, db, month, drawn.RA, drawn.Dec, 30.0, 1f, out _)).ShouldContain(name);
    }

    /// <summary>
    /// The stars behind the jets of Lynds 1551 have no magnitude in the catalogue, and one without a magnitude was drawn at every
    /// field, where a star has to be of the first magnitude. They wait for a narrow field, for the eye and for the pointer alike.
    /// </summary>
    [Theory]
    [InlineData(20.0, false)]
    [InlineData(0.45, true)]
    public async Task AStarOfUnknownBrightnessWaitsForANarrowField(double fov, bool shown)
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        db.TryLookupByIndex("HH 30", out var star).ShouldBeTrue();
        star.ObjectType.IsStar.ShouldBeTrue("the catalogue has the star under the jet's number");
        Half.IsNaN(star.V_Mag).ShouldBeTrue();
        using var renderer = new RgbaImageRenderer(1400, 900);

        var tab = At(renderer, db, 12, star.RA, star.Dec, fov, 1.75f, out var night);

        LabelsOf(tab).Contains(star.DisplayName).ShouldBe(shown, string.Join(", ", LabelsOf(tab)));
        var search = new SkyMapSearchState();
        SkyMapSearchActions.SelectObjectByClick(search, tab.State, db, 48.0, 11.0, night, SiteContext.Create(48.0, 11.0, night),
            renderer.Width / 2f, renderer.Height / 2f, tab.State.CurrentViewMatrix,
            SkyMapProjection.PixelsPerRadian(renderer.Height, fov), renderer.Width / 2f, renderer.Height / 2f, preferPointSource: true);
        (search.InfoPanel?.Index == star.Index).ShouldBe(shown, search.InfoPanel?.Name);
    }
}
