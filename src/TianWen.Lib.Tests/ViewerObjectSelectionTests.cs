using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using TianWen.UI.Abstractions.Overlays;
using Xunit;

using TianWen.Lib.Geometry;
namespace TianWen.Lib.Tests
{
    /// <summary>
    /// A left click on the picture selects the catalogued object it landed on, and the selection
    /// persists.
    /// </summary>
    /// <remarks>
    /// <para><b>The resolver existed for weeks with nowhere to put its answer.</b>
    /// <c>ImageRendererBase.FindObjectAt</c> could already say which catalogued object is under a
    /// pixel, and it was wired to right-click alone: the viewer had no notion of a SELECTED object, so
    /// a left click had nothing to write to and nothing to draw. What shipped here is that missing
    /// half, and the user chose click over hover for it.</para>
    /// <para><b>Driven against the REAL catalogue, and the frame is built around whatever it holds.</b>
    /// The WCS is centred on the object's own catalogued coordinates, read out of the database in the
    /// test rather than written down here -- so the case exercises the plumbing (press, tap, resolve,
    /// store) instead of asserting that this file remembers M42's position, and it cannot rot when a
    /// catalogue refresh moves a coordinate by an arcsecond.</para>
    /// </remarks>
    [Collection("Astrometry")]
    public class ViewerObjectSelectionTests
    {
        private const uint WindowW = 900;
        private const uint WindowH = 700;
        private const int ImageW = 600;
        private const int ImageH = 400;

        /// <summary>Two arcseconds per pixel, so the frame spans about 0.33 by 0.22 degrees.</summary>
        private const double ScaleDeg = 2.0 / 3600.0;

        private sealed class SelectionViewer : ImageRendererBase<RgbaImage>
        {
            public SelectionViewer(RgbaImageRenderer renderer) : base(renderer)
            {
                Width = renderer.Width;
                Height = renderer.Height;
                DpiScale = 1f;
                FontPath = AppFace.Text;
            }

            protected override void RenderImageQuad(IPreviewSource? source, ViewerState state,
                in DisplayRendition rendition, WCS? wcs,
                float left, float top, float right, float bottom, uint projW, uint projH,
                RenditionSlot slot, bool sampleBeforeChannels)
                => ImageQuad = (left, top, right, bottom);

            /// <summary>
            /// The screen rectangle the picture was last asked to be drawn into. The GROUND TRUTH for
            /// where a pixel is on screen: pixel i of a frame Width pixels wide occupies the i-th of
            /// Width equal bands across it, whatever any projection helper says.
            /// </summary>
            public (float Left, float Top, float Right, float Bottom) ImageQuad { get; private set; }

            protected override void RenderHistogramQuad(StretchUniforms stretch, HistogramDisplay histogram,
                ViewerState state, float left, float top, float right, float bottom, uint projW, uint projH) { }

            protected override void DrawEllipseOverlay(float cx, float cy, float semiMajor, float semiMinor,
                float rotationRad, RGBAColor32 color, float thickness)
            {
                Ellipses++;
                DrawnEllipses.Add(new DrawnEllipse(cx, cy, semiMajor, semiMinor, rotationRad));
            }

            protected override void FillEllipseOverlay(float cx, float cy, float semiMajor, float semiMinor,
                float rotationRad, RGBAColor32 color)
                => Fills.Add(new DrawnEllipse(cx, cy, semiMajor, semiMinor, rotationRad));

            /// <summary>Every ellipse this frame FILLED, which is the hover wash and nothing else.</summary>
            public List<DrawnEllipse> Fills { get; } = [];

            protected override void DrawCrossOverlay(float cx, float cy, float armLength, RGBAColor32 color) { }

            protected override void DrawLineOverlay(float x0, float y0, float x1, float y1,
                RGBAColor32 color, float thickness) { }

            protected override void OnResize(uint width, uint height) { }

            public override void UploadImageTexture(ReadOnlySpan<float> data, int channel,
                int width, int height) { }

            public override void UploadHistogramData(IPreviewSource source) { }

            protected override HistogramDisplay? GetHistogramDisplay() => null;

            public RectF32 ImageArea => ImageAreaRect;

            /// <summary>
            /// How many ellipses this frame drew. The selection highlight is a PAIR of them, which is
            /// what makes "is it ringed" answerable without a pixel readback.
            /// </summary>
            public int Ellipses { get; set; }

            /// <summary>
            /// Every ellipse this frame drew, in draw order. The COUNT answers "is it ringed"; the
            /// geometry is what answers "is it ringed with the object's own shape", which a count
            /// cannot tell from a circle; and the CENTRE is what answers "is it ringed where the
            /// object's light actually is", which neither of the other two can see.
            /// </summary>
            public List<DrawnEllipse> DrawnEllipses { get; } = [];
        }

        /// <summary>One ellipse as the renderer was asked to draw it, in screen pixels.</summary>
        private readonly record struct DrawnEllipse(
            float Cx, float Cy, float SemiMajor, float SemiMinor, float AngleRad);

        /// <summary>
        /// A sky map whose <c>[O]</c> overlay draws on a CPU surface. The base tab's object overlay is a
        /// no-op (the Vulkan and web tabs override it), so a backdrop built on the bare tab draws no
        /// markers and places no labels; this routes it to the shared primitive path, as
        /// <c>SkyMapObjectOverlayRenderTests</c> does.
        /// </summary>
        private sealed class MapWithObjectOverlay(RgbaImageRenderer renderer) : SkyMapTab<RgbaImage>(renderer)
        {
            /// <summary>
            /// The view matrix the map's resolver and its host read is stamped by the GPU uniform
            /// writer, which a CPU map never runs; stamp it here, as the hover fixture does, or the
            /// map resolves against the identity while it draws the view the frame drove.
            /// </summary>
            protected override void RenderSkyMap(
                ICelestialObjectDB db, RectF32 contentRect,
                DateTimeOffset viewingTime, double siteLat, double siteLon, SiteContext site,
                SkyMapDrawPhase phase = SkyMapDrawPhase.All)
            {
                base.RenderSkyMap(db, contentRect, viewingTime, siteLat, siteLon, site, phase);
                State.CurrentViewMatrix = State.ComputeViewMatrix();
            }

            protected override void RenderObjectOverlay(
                ICelestialObjectDB db, RectF32 contentRect,
                float baseFontSize, SiteContext site, bool clipBelowHorizon, PlannerState plannerState,
                bool showAllOverlays)
                => RenderObjectOverlayPrimitive(db, contentRect, baseFontSize,
                    site, clipBelowHorizon, plannerState, showAllOverlays);
        }

        /// <summary>A frame whose reference pixel is at its own centre, pointed at the given sky position.</summary>
        private static WCS CentredOn(double raHours, double decDeg, double scaleDeg = ScaleDeg) => new WCS(raHours, decDeg)
        {
            CRPix1 = ImageW / 2.0,
            CRPix2 = ImageH / 2.0,
            CD1_1 = -scaleDeg,
            CD1_2 = 0.0,
            CD2_1 = 0.0,
            CD2_2 = -scaleDeg,
        };

        /// <summary>
        /// A blank frame, defaulting to the UnixEpoch/no-site header the plumbing cases use (which
        /// <see cref="SkyAtlasLink.IsKnownCaptureTime"/> and <see cref="FrameSite"/> both read as
        /// UNKNOWN). Site/time are overridable so the site-dependent selection cases can build a
        /// header that answers both.
        /// </summary>
        private static Image SyntheticFrame(
            DateTimeOffset? exposureStart = null, float latitude = float.NaN, float longitude = float.NaN)
        {
            var plane = new float[ImageH, ImageW];
            for (var y = 0; y < ImageH; y++)
            {
                for (var x = 0; x < ImageW; x++)
                {
                    plane[y, x] = 1000f + (y * ImageW) + x;
                }
            }

            return new Image([plane], BitDepth.Int16, 65535f, 0f, 0f,
                new ImageMeta("synth", exposureStart ?? DateTimeOffset.UnixEpoch, TimeSpan.Zero,
                    FrameType.Light, "", 0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN,
                    SensorType.Monochrome, 0, 0, RowOrder.TopDown, latitude, longitude));
        }

        /// <summary>
        /// A viewer over a frame centred on <paramref name="index"/>'s own catalogued position, with the
        /// catalogue already loaded.
        /// </summary>
        /// <remarks>
        /// The <c>AsyncLazy</c> is built from an ALREADY-COMPUTED value, so its peek answers on the
        /// first frame. Built from the lambda form it would answer null until something awaited it,
        /// which is correct in production (the build stays off the render thread) and would make every
        /// case here silently resolve nothing.
        /// </remarks>
        private static async Task<(SelectionViewer Viewer, ViewerState State, AstroImageDocument Document,
            CelestialObject Object)> NewViewerOnAsync(
            RgbaImageRenderer renderer, CatalogIndex index, CancellationToken ct,
            double pointOffsetDeg = 0.0, DateTimeOffset? exposureStart = null,
            float latitude = float.NaN, float longitude = float.NaN, double scaleDeg = ScaleDeg)
        {
            var db = await SharedCatalogDB.InitAsync(ct);
            db.TryLookupByIndex(index, out var obj).ShouldBeTrue($"the catalogue has to hold {index}");

            var viewer = new SelectionViewer(renderer)
            {
                CelestialObjectDB = new DotNext.Threading.AsyncLazy<ICelestialObjectDB>(db),
            };
            viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, ImageW, ImageH);

            // pointOffsetDeg aims the FRAME away from the object, in RA, so the object lands OUTSIDE
            // the sensor while staying near it -- which is the only way to put a clickable marker
            // beside the picture rather than in it.
            var raOffsetHours = pointOffsetDeg / 15.0 / Math.Cos(obj.Dec * Math.PI / 180.0);

            var document = await AstroImageDocument.AdoptImageAsync(
                SyntheticFrame(exposureStart, latitude, longitude), DebayerAlgorithm.None,
                CentredOn(obj.RA + raOffsetHours, obj.Dec, scaleDeg),
                filePath: "synthetic.fits", cancellationToken: ct);

            var state = new ViewerState
            {
                ShowFileList = false,
                ShowInfoPanel = false,
                ShowHistogram = false,
                StretchMode = StretchMode.None,
                ZoomToFit = false,
                Zoom = 1f,
            };

            return (viewer, state, document, obj);
        }

        /// <summary>Presses and releases at the same point: a tap, not a drag.</summary>
        private static void TapAt(SelectionViewer viewer, float x, float y)
        {
            UiRouting.Route(viewer,
                new InputEvent.MouseDown(x, y),
                new InputEvent.MouseUp(x, y));
        }

        /// <summary>Where the frame's reference pixel is on screen -- i.e. where the object is.</summary>
        private static (float X, float Y) ObjectOnScreen(SelectionViewer viewer, ViewerState state)
        {
            var area = viewer.ImageArea;
            return (area.X + (area.Width / 2f), area.Y + (area.Height / 2f));
        }

        /// <summary>
        /// <b>The feature, in one case.</b> A tap on the object selects it, by name.
        /// </summary>
        /// <remarks>
        /// <b>M51 rather than M42, and the reason is measured.</b> The resolver answers NEAREST
        /// CENTRE, and at the middle of the Orion Nebula three catalogued objects sit within 0.2
        /// arcseconds of each other (NGC 1976 itself, then HIP 26221 = HD 37022 = theta1 Ori C), while
        /// a click quantises to a whole image pixel -- 2 arcseconds at this plate scale. Which of the
        /// three wins there is decided by the rounding, so no assertion about it could mean anything.
        /// M51's nearest other drawn object is its own companion NGC 5195 at 265 arcseconds, an order
        /// of magnitude outside the click tolerance, so the answer is the object and not the density.
        /// </remarks>
        [Fact]
        public async Task ATapOnAnObjectSelectsIt()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);

            var selection = state.SelectedObject.ShouldNotBeNull();
            selection.Canonical.ShouldBe("M51 · NGC 5194");
            selection.LinkToken.ShouldStartWith(obj.Index.ToCanonical());
            selection.RA.ShouldBe(obj.RA, 1e-9);
            selection.Dec.ShouldBe(obj.Dec, 1e-9);
            selection.Name.ShouldNotBeNullOrEmpty("the panel needs something to print");
        }

        /// <summary>
        /// A DRAG does not select. This is the case that would be broken by resolving on the press:
        /// a press on the picture is the start of a pan, so every drag would leave whatever was under
        /// the finger selected.
        /// </summary>
        [Fact]
        public async Task ADragDoesNotSelect()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);

            UiRouting.Route(viewer,
                new InputEvent.MouseDown(x, y),
                new InputEvent.MouseMove(x + 60f, y + 40f),
                new InputEvent.MouseUp(x + 60f, y + 40f));

            state.SelectedObject.ShouldBeNull("a drag is a pan, not a question about what is under it");
        }

        /// <summary>
        /// A tap on empty sky clears the selection -- the dismissal that needs no key, and the reason
        /// the resolver's "nothing there" answer is not simply ignored.
        /// </summary>
        [Fact]
        public async Task ATapOnEmptySkyClearsTheSelection()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);
            state.SelectedObject.ShouldNotBeNull();

            // The frame's own corner: a tenth of a degree from the centre at this plate scale, which is
            // several times the click tolerance (2 percent of the field).
            var area = viewer.ImageArea;
            TapAt(viewer, area.X + (area.Width / 2f) - 250f, area.Y + (area.Height / 2f) - 150f);

            state.SelectedObject.ShouldBeNull();
        }

        /// <summary>
        /// The selection survives repainting, which is what separates it from a hover: it is stored
        /// state, not something re-derived from where the pointer happens to be.
        /// </summary>
        [Fact]
        public async Task TheSelectionSurvivesARepaint()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);
            var selected = state.SelectedObject.ShouldNotBeNull();

            // Three frames, and a pointer excursion in between: nothing here should touch it.
            viewer.HandleInput(new InputEvent.MouseMove(x + 200f, y + 100f));
            viewer.Render(document, state);
            viewer.Render(document, state);

            state.SelectedObject.ShouldBe(selected);
        }

        /// <summary>
        /// <b>An object BESIDE the picture can be selected.</b> Reported live: "i also couldn't click
        /// on any object outside the frame".
        /// </summary>
        /// <remarks>
        /// <para>The overlay draws objects the gather found beside the frame as well as in it -- that
        /// is what the in-frame label tier is about -- and a marker you can see is one you expect to be
        /// able to click. But the selection resolved its position through
        /// <c>UpdateCursorFromScreenPosition</c>, the pixel READOUT's resolver, which nulls both cursor
        /// fields off-raster because there is no pixel there to report. So the click got nothing and
        /// CLEARED, which is indistinguishable from clicking empty sky.</para>
        /// <para>A sky position needs only the WCS. The frame here is aimed a fifth of a degree away
        /// from the object: at 2 arcseconds per pixel that is 360 image pixels, which clears the sensor half-width (300) while staying inside the pane half-width (450) at 1:1 -- a marker outside the picture AND on screen, which is the only place this bug lives.
        /// the raster with room to spare -- asserted below rather than asserted-by-arithmetic, since
        /// the whole point is that the pixel is off the sensor.</para>
        /// </remarks>
        [Fact]
        public async Task AnObjectBesideThePictureCanBeSelected()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj) = await NewViewerOnAsync(
                renderer, CatalogIndex.NGC5194, ct, pointOffsetDeg: 0.20);

            viewer.Render(document, state);

            // Where the object projects, in the frame's own pixel coordinates -- outside the raster.
            var wcs = document.Findings.Wcs.ShouldNotBeNull();
            var px = wcs.SkyToPixel(obj.RA, obj.Dec).ShouldNotBeNull();
            (px.X < -0.5 || px.X >= ImageW - 0.5).ShouldBeTrue(
                $"the object has to be off the sensor for this to test anything (x={px.X:F1})");

            // Where the marker is drawn: the one mapping every overlay uses, over a layout whose
            // origin is the centred uncropped frame, which is what the viewer's placement is here.
            var area = viewer.ImageArea;
            var layout = new ViewportLayout(
                WindowWidth: WindowW, WindowHeight: WindowH,
                ImageWidth: ImageW, ImageHeight: ImageH,
                Zoom: state.Zoom, PanOffset: state.PanOffset,
                AreaLeft: area.X, AreaTop: area.Y, AreaWidth: area.Width, AreaHeight: area.Height,
                DpiScale: 1f);
            var (sxd, syd) = WcsAnnotationLayer.ImageToScreen(px.X, px.Y, layout);
            var sx = (float)sxd;
            var sy = (float)syd;

            (sx >= area.X && sx < area.X + area.Width).ShouldBeTrue("the marker must be on screen");

            TapAt(viewer, sx, sy);

            var selection = state.SelectedObject.ShouldNotBeNull();
            selection.Canonical.ShouldBe("M51 · NGC 5194");
        }

        /// <summary>
        /// A tap on an object's overlay LABEL selects that object, however far from its centre the
        /// letters were placed.
        /// </summary>
        /// <remarks>
        /// <para><b>The letters are the thing the user is pointing at, and the resolver knew nothing
        /// about them.</b> It answered with the nearest catalogue CENTRE to the tap, and a label sits
        /// beside its marker, further away than the click tolerance reaches: on the 10P master, a tap
        /// on the label of each of seven ellipse-marked galaxies selected a neighbour three times and
        /// nothing once. The tap here is at the label's far corner, and the case asserts that corner
        /// is beyond the tolerance first, or a small label near a big marker could pass by proximity
        /// alone.</para>
        /// <para>The box comes from the viewer's own record of what it drew, not from re-deriving the
        /// slot: which side the placement pass chose is its business, and the test only needs to know
        /// where the letters ended up. At ten arcseconds a pixel rather than the harness's two, so
        /// M51's own outline is 34 pixels across its semi-major axis and the label's far corner lies
        /// OUTSIDE it -- a tap inside the outline would select M51 through the marker, and the case
        /// would pass with the label path deleted. Asserted, since that is what makes it a label
        /// test.</para>
        /// </remarks>
        /// <summary>
        /// While the sky is drawn behind the frame the MAP owns the objects, and the frame's own
        /// overlay keeps the INSIDE of the frame and the map takes everything else.
        /// </summary>
        /// <remarks>
        /// <para>The two are the same catalogue drawn from different transforms, and this one reaches
        /// PAST the frame's edge on purpose so a click beside the picture can still select -- which is
        /// exactly the band the map also draws. Left to both, every object out there was drawn and
        /// labelled twice, at slightly different sizes because the transforms disagree by a hair.
        /// Reported on the Sadr field, where Ced 176d, Cr 421 and LDN 897 each carried two labels.</para>
        /// <para><b>Standing this overlay down entirely was the first fix and it cost more than it
        /// paid.</b> The map's markers go BEHIND the photograph by design, so the objects the picture
        /// is OF became the only ones on screen with no marker: on an M8 frame, M8 and M20 sat
        /// unlabelled while every catalogue object around them was named. Splitting by region keeps
        /// the duplicate fix and gives the subject its marker back.</para>
        /// <para>The assertion is on the DRAWN set rather than on pixels because two labels a hair
        /// apart are not something a pixel comparison can be trusted to catch, while "which producer
        /// drew what" is exact.</para>
        /// </remarks>
        [Fact]
        public async Task TheFramesOwnObjectOverlayKeepsTheInsideWhileTheSkyTakesTheOutside()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;

            viewer.Render(document, state);
            var withoutSky = viewer.DrawnOverlayObjects;
            withoutSky.ShouldNotBeEmpty(
                "the frame's own overlay draws while there is no sky behind it");

            // Everything SkyBackdropActive wants beyond the solution the frame already carries: a map,
            // a catalogue carrier and a clock.
            var db = await SharedCatalogDB.InitAsync(ct);
            var tab = new SkyMapTab<RgbaImage>(renderer) { FontPath = AppFace.Text };
            tab.State.ViewDrivenExternally = true;
            viewer.SkyBackdrop = tab;
            viewer.SkyTimeProvider = new FakeTimeProviderWrapper(
                new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero));
            viewer.SkyPlannerState = new PlannerState
            {
                ObjectDb = db,
                SiteLatitude = 48.0,
                SiteLongitude = 11.0,
                SiteTimeZone = TimeSpan.Zero,
                PlanningDate = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero),
            };
            state.ShowSkyBackdrop = true;

            viewer.Render(document, state);
            var withSky = viewer.DrawnOverlayObjects;

            // The subject keeps its marker -- this is the whole complaint, and the half the
            // stand-down version got wrong.
            withSky.ShouldNotBeEmpty(
                "the object the photograph is OF must still be marked once the sky is behind it");
            withSky.ShouldContain(d => d.Index == CatalogIndex.NGC5194,
                "the frame's own subject is exactly what this overlay is for");

            // And it no longer reaches into the band the map owns, which is where the duplicates were.
            var frame = viewer.Placement;
            foreach (var drawn in withSky)
            {
                drawn.ScreenX.ShouldBeInRange(frame.OffsetX, frame.OffsetX + frame.DrawW,
                    "an object outside the picture belongs to the map while it is drawing");
                drawn.ScreenY.ShouldBeInRange(frame.OffsetY, frame.OffsetY + frame.DrawH);
            }

            withSky.Length.ShouldBeLessThanOrEqualTo(withoutSky.Length,
                "confining to the frame can only ever draw fewer");
        }

        [Fact]
        public async Task ATapOnAnObjectsLabelSelectsIt()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(
                renderer, CatalogIndex.NGC5194, ct, scaleDeg: 10.0 / 3600.0);
            state.ShowOverlays = true;

            viewer.Render(document, state);

            var drawn = viewer.DrawnOverlayObjects.First(d => d.Index == CatalogIndex.NGC5194);
            var box = drawn.LabelBox.ShouldNotBeNull("the overlay labels M51 at 100 percent");

            // The corner of the label furthest from the marker, one pixel inside the box and inside
            // the picture, so the press arms a tap at all.
            var area = viewer.ImageArea;
            var (cx, cy) = (drawn.ScreenX, drawn.ScreenY);
            var x = Math.Clamp(MathF.Abs(box.X - cx) > MathF.Abs(box.X + box.W - cx) ? box.X + 1f : box.X + box.W - 1f,
                area.X + 1f, area.X + area.Width - 1f);
            var y = Math.Clamp(MathF.Abs(box.Y - cy) > MathF.Abs(box.Y + box.H - cy) ? box.Y + 1f : box.Y + box.H - 1f,
                area.Y + 1f, area.Y + area.Height - 1f);

            // Two percent of a 1.67 degree field is the tolerance here, 12 pixels at 10 arcseconds
            // each; and the marker's own extent plus the hit slack is what the marker path reaches.
            var distancePx = MathF.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
            distancePx.ShouldBeGreaterThan(30f,
                "the tap has to be well beyond the click tolerance, or proximity would answer for the label");
            distancePx.ShouldBeGreaterThan(drawn.Marker.SemiMajorPx + 8f,
                "and outside M51's own outline, or the marker would answer for the label");

            TapAt(viewer, x, y);

            var selection = state.SelectedObject.ShouldNotBeNull("a tap on the label selects");
            selection.Canonical.ShouldBe("M51 · NGC 5194");
        }

        /// <summary>
        /// With the overlay on, the SELECTED object's overlay label is not drawn: the ring names it, and
        /// the ring's name box is what the overlay records as that object's label.
        /// </summary>
        /// <remarks>
        /// <para><b>Two copies of one name on top of each other is what "the text is mangled" was.</b>
        /// The ring draws the name beside itself in the accent colour, and the overlay placed the same
        /// name in the label's usual slot beside the marker, which for a right-slot label is the same
        /// place. So the ring's name is the object's ONE label this frame: the overlay leaves the
        /// object out of its label pass and reserves the ring's box, which is what keeps a neighbour's
        /// label off it too.</para>
        /// <para>Asserted through the viewer's record of what it drew rather than through pixels: a
        /// label box at the ring's right edge, clear of the ring's own extent, and no other placed
        /// label intersecting it. A slot-0 placement at the marker's edge fails the first assertion by
        /// M51's whole semi-minor axis.</para>
        /// </remarks>
        [Fact]
        public async Task TheSelectedObjectsOverlayLabelStepsAsideForTheRingsName()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;

            viewer.Render(document, state);
            var baseline = EllipsesWithoutSelection(viewer, document, state);

            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);
            state.SelectedObject.ShouldNotBeNull().Canonical.ShouldBe("M51 · NGC 5194");

            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            var outer = SelectionRing(viewer, baseline, replacesMarker: true);

            var drawn = viewer.DrawnOverlayObjects.First(d => d.Index == CatalogIndex.NGC5194);
            drawn.NamedByRing.ShouldBeTrue(
                "the overlay draws no label of its own for the selected object; the ring names it");
            var box = drawn.LabelBox.ShouldNotBeNull("the ring's name stands in as the object's label");

            // Clear of the ring: at least its semi-minor axis to the right of the centre, and no
            // further than its semi-major axis plus the gap.
            box.X.ShouldBeGreaterThan(drawn.ScreenX + outer.SemiMinor,
                "the name sits beyond the ring, not in the overlay's own slot beside the marker");
            box.X.ShouldBeLessThanOrEqualTo(drawn.ScreenX + outer.SemiMajor + 8f,
                "and no further than the ring's widest extent plus the gap");

            foreach (var other in viewer.DrawnOverlayObjects)
            {
                if (other.Index == CatalogIndex.NGC5194 || other.LabelBox is not { } theirs)
                {
                    continue;
                }

                var overlaps = box.X < theirs.X + theirs.W && box.X + box.W > theirs.X
                    && box.Y < theirs.Y + theirs.H && box.Y + box.H > theirs.Y;
                overlaps.ShouldBeFalse($"{other.Index.ToCanonical()}'s label must not land on the ring's name");
            }
        }

        /// <summary>
        /// An object a few arcseconds across a coordinate-grid cell boundary from the tap is still the
        /// nearest object, and is found.
        /// </summary>
        /// <remarks>
        /// <para><b>The grid answers for ONE cell, a degree of Dec by four minutes of RA, and the
        /// resolver asked only the cell under the tap.</b> An object across the boundary was invisible
        /// however close it was: NGC 7204A sits at Dec -31.05, and a tap 20 arcseconds north of it
        /// resolved nothing with the marker under the pointer. The overlay is OFF here so the drawn
        /// record cannot answer, which leaves the catalogue search as the whole resolver.</para>
        /// <para>The object is chosen from the real catalogue for sitting within 4 to 11 arcseconds of
        /// a whole degree of Dec, and the tap mirrors it across that degree: twice the gap away, inside
        /// the half-arcminute tolerance, and in the other cell by construction -- which the case
        /// asserts before tapping, so a catalogue refresh that moves the object cannot turn it into a
        /// same-cell case that passes for nothing.</para>
        /// </remarks>
        [Fact]
        public async Task AnObjectJustAcrossAGridCellBoundaryIsStillFound()
        {
            var ct = TestContext.Current.CancellationToken;
            var db = await SharedCatalogDB.InitAsync(ct);

            CatalogIndex? pick = null;
            foreach (var index in db.AllObjectIndices)
            {
                if (!db.TryLookupByIndex(index, out var candidate)
                    || !OverlayEngine.IsExtendedObjectType(candidate.ObjectType)
                    || !double.IsFinite(candidate.RA) || !double.IsFinite(candidate.Dec)
                    || Math.Abs(candidate.Dec) > 80.0)
                {
                    continue;
                }

                var gapDeg = Math.Abs(candidate.Dec - Math.Round(candidate.Dec));
                if (gapDeg is > 0.001 and < 0.003 && (pick is not { } p || (ulong)index < (ulong)p))
                {
                    pick = index;
                }
            }

            var target = pick.ShouldNotBeNull("the catalogue holds thousands of objects; one sits near a whole degree");

            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj) = await NewViewerOnAsync(renderer, target, ct);
            viewer.Render(document, state);

            var boundary = Math.Round(obj.Dec);
            var tapDec = boundary + (boundary - obj.Dec);
            ((int)(tapDec + 90.0)).ShouldNotBe((int)(obj.Dec + 90.0),
                "the tap has to be in the other grid cell, or the case tests nothing");

            var wcs = document.Findings.Wcs.ShouldNotBeNull();
            var px = wcs.SkyToPixel(obj.RA, tapDec).ShouldNotBeNull();
            var area = viewer.ImageArea;
            var layout = new ViewportLayout(
                WindowWidth: WindowW, WindowHeight: WindowH,
                ImageWidth: ImageW, ImageHeight: ImageH,
                Zoom: state.Zoom, PanOffset: state.PanOffset,
                AreaLeft: area.X, AreaTop: area.Y, AreaWidth: area.Width, AreaHeight: area.Height,
                DpiScale: 1f);
            var (sx, sy) = WcsAnnotationLayer.ImageToScreen(px.X, px.Y, layout);

            TapAt(viewer, (float)sx, (float)sy);

            var selection = state.SelectedObject.ShouldNotBeNull(
                $"{obj.Index.ToCanonical()} is {2 * Math.Abs(boundary - obj.Dec) * 3600:F1} arcseconds from the tap");
            selection.LinkToken.ShouldStartWith(obj.Index.ToCanonical());
        }

        /// <summary>
        /// A click FAR outside the frame names nothing, and that bound is not about the projection's
        /// maths.
        /// </summary>
        /// <remarks>
        /// <para>A gnomonic deprojection is exact and single-valued anywhere short of 90 degrees, so
        /// nothing breaks arithmetically out here. What does not hold is the SOLUTION: a plate solve is
        /// fitted to the stars ON the sensor, and asking it about a point degrees beyond one answers
        /// with a confidence it never earned. Zoomed to a hundredth, one screen pixel is 0.055 degrees,
        /// so a press a few hundred pixels off the picture is well past the five-degree bound.</para>
        /// <para><b>Asserted through the context MENU, not through the selection</b>, and the first
        /// draft of this case is why. Asserting "nothing gets selected out there" passes with the bound
        /// raised to 89 degrees -- because there is no catalogued object at that position either way,
        /// so it was testing the emptiness of that patch of sky rather than the bound. The menu answers
        /// the question directly: it offers a sky position when it has one and refuses to open at all
        /// when it does not, so the two clicks below differ in outcome for exactly one reason.</para>
        /// </remarks>
        [Fact]
        public async Task AClickFarOutsideTheFrameClaimsNoSkyPosition()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            state.Zoom = 0.01f;
            viewer.Render(document, state);

            var area = viewer.ImageArea;
            var cx = area.X + (area.Width / 2f);
            var cy = area.Y + (area.Height / 2f);

            // Two screen pixels out is 0.11 degrees at this zoom: off the raster (the whole frame is
            // six pixels wide here) and well inside the bound, so the menu has a position to offer.
            viewer.TryOpenImageContextMenu(state, cx + 2f, cy).ShouldBeTrue(
                "just beside the picture there is still a sky position");
            state.ToolbarDropdown.Close();

            // Three hundred out is 16.7 degrees, past the bound.
            viewer.TryOpenImageContextMenu(state, cx + 300f, cy).ShouldBeFalse(
                "past the bound the frame's solution may not be asked, so there is nothing to offer");

            // And the selection agrees: a tap out there names nothing. Weaker than the two lines above
            // on its own -- see the remarks -- but it is the gesture the user actually makes. (The frame
            // centre no longer names M 51 at this zoom: the field is past 30 degrees, where the overlay's
            // cutoff hides it, and a click follows the overlay, #709.)
            TapAt(viewer, cx, cy);
            state.SelectedObject.ShouldBeNull("M 51 is fainter than this field's cutoff");
            TapAt(viewer, cx + 300f, cy);
            state.SelectedObject.ShouldBeNull();
        }

        /// <summary>
        /// A click can only ever name something the overlay would have DRAWN -- which the resolver's
        /// own documentation had always claimed and, until this went looking, was not true.
        /// </summary>
        /// <remarks>
        /// <para><b>Found by writing the case above.</b> A tap on the middle of M42 answered "HH 1146",
        /// a Herbig-Haro object: <see cref="ObjectType.HerbigHaroObj"/> is in neither
        /// <see cref="OverlayEngine.IsExtendedObjectType"/> nor <see cref="OverlayEngine.IsStarType"/>,
        /// so the overlay filters it out deliberately -- the same way it filters a star-forming region
        /// -- while the resolver, which gathers from the same grid but applied no type gate, was happy
        /// to name it. Clicking a nebula and being told the name of something drawn nowhere is the
        /// defect; the fix is the overlay's own two predicates, asked from the same class.</para>
        /// <para>M42 is the right fixture for this and the wrong one for the case above, for one
        /// reason: its core holds five HH objects inside 12 arcseconds. It is the densest field of
        /// undrawn types in the catalogue, so it is where a missing gate shows.</para>
        /// </remarks>
        [Fact]
        public async Task ATapNeverNamesATypeTheOverlayFiltersOut()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC1976, ct);
            var db = await SharedCatalogDB.InitAsync(ct);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);

            var selection = state.SelectedObject.ShouldNotBeNull();
            selection.LinkToken.StartsWith("HH ", StringComparison.Ordinal).ShouldBeFalse(
                "a Herbig-Haro object is drawn nowhere, so a click may not name one");

            // Said as the rule rather than as a list of designations, so it holds for any object the
            // rounding happens to pick out of that core.
            db.TryLookupByIndex(
                CatalogIndex.NGC1976, out _).ShouldBeTrue();
            (selection.LinkToken.StartsWith("NGC", StringComparison.Ordinal)
                || selection.LinkToken.StartsWith("HIP", StringComparison.Ordinal)
                || selection.LinkToken.StartsWith("HD", StringComparison.Ordinal))
                .ShouldBeTrue($"expected a drawn type, got {selection.LinkToken}");
        }

        /// <summary>
        /// <b>A click names only what the overlay draws at this field (#709).</b> M 51 (V about 8.4)
        /// sits between the extended cutoff of a field over 30 degrees (8.0) and that of a field under
        /// a degree (20.0): clicked on a wide field it is not named, clicked on a narrow one it is.
        /// </summary>
        [Fact]
        public async Task ATapNeverNamesAnObjectFainterThanTheFieldsCutoff()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);

            // Wide: 200 arcsec a pixel over the short side of the area is far past 1800 arcmin.
            var (wide, wideState, wideDoc, obj) = await NewViewerOnAsync(
                renderer, CatalogIndex.NGC5194, ct, scaleDeg: 200.0 / 3600.0);
            wide.Render(wideDoc, wideState);
            var wideArea = wide.ImageArea;
            var wideFov = Math.Min(wideArea.Width, wideArea.Height) / wideState.Zoom * 200.0 / 60.0;

            var vMag = (double)obj.V_Mag;
            double.IsNaN(vMag).ShouldBeFalse("the fixture needs a magnitude to straddle the cutoff");
            // The band edge the fixture stands on: a retuned table fails here, not silently below.
            OverlayEngine.GetExtendedMagCutoff(wideFov).ShouldBe(8.0);
            vMag.ShouldBeGreaterThan(8.0);
            OverlayEngine.GetExtendedMagCutoff(1200.0 / 60.0).ShouldBe(20.0);

            var (wx, wy) = ObjectOnScreen(wide, wideState);
            TapAt(wide, wx, wy);
            (wideState.SelectedObject?.LinkToken ?? "").StartsWith(obj.Index.ToCanonical(), StringComparison.Ordinal)
                .ShouldBeFalse("M 51 is fainter than the wide field's cutoff, so the overlay hides it and a click may not name it");

            var (narrow, narrowState, narrowDoc, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            narrow.Render(narrowDoc, narrowState);
            var (nx, ny) = ObjectOnScreen(narrow, narrowState);
            TapAt(narrow, nx, ny);
            narrowState.SelectedObject.ShouldNotBeNull().LinkToken.ShouldStartWith(obj.Index.ToCanonical());
        }

        /// <summary>
        /// <b>A star without a magnitude that no star catalogue lists is a faint one to the click too.</b> HH 30's star
        /// waits for a field under half a degree, as it does in the overlay.
        /// </summary>
        [Theory]
        [InlineData(1.0, false)]
        [InlineData(0.4, true)]
        public async Task ATapNamesAStarOfUnknownBrightnessOnlyOnANarrowField(double fovDeg, bool named)
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var db = await SharedCatalogDB.InitAsync(ct);
            db.TryLookupByIndex("HH 30", out var star).ShouldBeTrue();
            Half.IsNaN(star.V_Mag).ShouldBeTrue();

            // The field is the short side of the image area, which a first paint measures.
            var (probe, probeState, probeDoc, _) = await NewViewerOnAsync(renderer, star.Index, ct);
            probe.Render(probeDoc, probeState);
            var shortSide = Math.Min(probe.ImageArea.Width, probe.ImageArea.Height);

            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, star.Index, ct, scaleDeg: fovDeg / shortSide);
            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);

            TapAt(viewer, x, y);

            (state.SelectedObject?.Index == star.Index).ShouldBe(named, state.SelectedObject?.Name);
        }

        /// <summary>
        /// The highlight is drawn, and drawn with the OVERLAY OFF -- the resolver needs only a WCS and
        /// the catalogue, so an object can be selected at every rung of the context ladder, and a
        /// selection that draws nothing cannot be told from a click that missed.
        /// </summary>
        /// <remarks>
        /// Counted rather than read back from pixels because the ring's PRESENCE is the question; a
        /// shaped object's ring is one ellipse, so the count rises by one over a frame with no
        /// selection.
        /// </remarks>
        /// <summary>
        /// <b>Hovering an object washes it in its own shape, before any click.</b> The wash is the
        /// ring a click would draw, filled: for M 51 an ellipse, centred where the object is drawn.
        /// Off the picture the wash is gone the next frame.
        /// </summary>
        [Fact]
        public async Task HoveringAnObjectWashesItInItsOwnShape()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;
            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);

            viewer.HandleInput(new InputEvent.MouseMove(x, y));
            state.HoverObject.ShouldNotBeNull().Index.ShouldBe(CatalogIndex.NGC5194);

            viewer.Fills.Clear();
            viewer.Render(document, state);
            var wash = viewer.Fills.ShouldHaveSingleItem();
            wash.SemiMajor.ShouldBeGreaterThan(wash.SemiMinor, "M 51 is washed as its ellipse, not as a spot");
            wash.Cx.ShouldBe(x, 1.5f);
            wash.Cy.ShouldBe(y, 1.5f);

            // Over the toolbar, which is not the picture: no resolve, no wash.
            viewer.HandleInput(new InputEvent.MouseMove(viewer.ImageArea.X + 5f, 1f));
            state.HoverObject.ShouldBeNull();
            viewer.Fills.Clear();
            viewer.Render(document, state);
            viewer.Fills.ShouldBeEmpty();
        }

        /// <summary>
        /// <b>The wash and the click are one answer.</b> A tap where the wash is selects the object
        /// the wash named, because both go through the same resolver.
        /// </summary>
        [Fact]
        public async Task ATapWhereTheWashIsSelectsWhatTheWashNamed()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;
            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);

            viewer.HandleInput(new InputEvent.MouseMove(x, y));
            var hovered = state.HoverObject.ShouldNotBeNull();

            TapAt(viewer, x, y);

            state.SelectedObject.ShouldNotBeNull().Index.ShouldBe(hovered.Index);
        }

        /// <summary>
        /// With neither the object overlay nor the sky behind the frame, nothing on screen names an object, so hovering
        /// one washes nothing; a click still selects it.
        /// </summary>
        [Fact]
        public async Task NoWashWhileNoObjectsAreShown()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = false;
            state.ShowSkyBackdrop = false;
            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);

            viewer.HandleInput(new InputEvent.MouseMove(x, y));
            state.HoverObject.ShouldBeNull();
            viewer.Fills.Clear();
            viewer.Render(document, state);
            viewer.Fills.ShouldBeEmpty();

            TapAt(viewer, x, y);
            state.SelectedObject.ShouldNotBeNull().Index.ShouldBe(CatalogIndex.NGC5194);
        }

        [Fact]
        public async Task TheHighlightDrawsWithTheOverlayOff()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            state.ShowOverlays = false;
            state.ShowStarOverlay = false;

            viewer.Render(document, state);
            viewer.Ellipses = 0;
            viewer.Render(document, state);
            var withoutSelection = viewer.Ellipses;

            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);

            viewer.Ellipses = 0;
            viewer.Render(document, state);

            viewer.Ellipses.ShouldBe(withoutSelection + 1,
                "a shaped object's selection ring is one ellipse, and nothing else changed between the frames");
        }

        /// <summary>
        /// How many ellipses a frame draws with NOTHING selected. The picture draws some of its own
        /// (a detected-star marker, say), so the selection's pair has to be counted against that
        /// rather than assumed to be all of them.
        /// </summary>
        private static int EllipsesWithoutSelection(
            SelectionViewer viewer, AstroImageDocument document, ViewerState state,
            SkyMapInfoPanelData? restore = null)
        {
            var held = restore ?? state.SelectedObject;
            state.SelectedObject = null;
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            var count = viewer.DrawnEllipses.Count;
            state.SelectedObject = held;
            return count;
        }

        /// <summary>
        /// A star's selection pair out of the frame's ellipses: exactly two more than the baseline,
        /// and the LAST two, since the highlight draws after the picture's own markers.
        /// </summary>
        private static (DrawnEllipse Inner, DrawnEllipse Outer)
            SelectionRings(SelectionViewer viewer, int baseline)
        {
            var drawn = viewer.DrawnEllipses;
            drawn.Count.ShouldBe(baseline + 2,
                "a star's selection ring is a pair, and nothing else changed between the two frames");
            return (drawn[^2], drawn[^1]);
        }

        /// <summary>
        /// A shaped object's selection ring out of the frame's ellipses, always the last, since the
        /// highlight draws after the picture's own markers. With the overlay ON the ring REPLACES the
        /// object's own marker (one for one, so the count is the baseline's); with it off there is no
        /// marker to replace and the count rises by one. One ring, because a pair scaled uniformly
        /// from the object's own ellipse fuses along the minor axis and splits along the major on
        /// anything elongated.
        /// </summary>
        private static DrawnEllipse SelectionRing(SelectionViewer viewer, int baseline, bool replacesMarker)
        {
            var drawn = viewer.DrawnEllipses;
            drawn.Count.ShouldBe(replacesMarker ? baseline : baseline + 1, replacesMarker
                ? "the selection ring stands in for the object's own overlay ellipse, one for one"
                : "a shaped object's selection ring is one ring, and nothing else changed between the two frames");
            return drawn[^1];
        }

        /// <summary>
        /// An EXTENDED object is ringed by its own outline, not by a circle: the ring carries the
        /// catalogue's axis ratio, which is the whole difference between "something is selected here"
        /// and "this galaxy is selected".
        /// </summary>
        /// <remarks>
        /// <b>Checked against the catalogue's own axes rather than a literal.</b> A fixed expected
        /// ratio would rot the moment an OpenNGC refresh re-measures M51, and would not tell a marker
        /// that traces the shape from one that merely happens to be elliptical -- this reads the
        /// major/minor the database holds and asks the ring to match it.
        /// </remarks>
        [Fact]
        public async Task TheRingTracesAnExtendedObjectsOwnEllipse()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            var db = await SharedCatalogDB.InitAsync(ct);

            db.TryGetShape(CatalogIndex.NGC5194, out var shape)
                .ShouldBeTrue("the fixture depends on M51 carrying a catalogued shape");
            var catalogueRatio = (double)shape.MinorAxis / (double)shape.MajorAxis;
            catalogueRatio.ShouldBeLessThan(0.95,
                "an object whose axes are nearly equal could not tell an ellipse from a circle");

            viewer.Render(document, state);
            var baseline = EllipsesWithoutSelection(viewer, document, state);

            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);

            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);

            var ring = SelectionRing(viewer, baseline, replacesMarker: false);

            (ring.SemiMinor / ring.SemiMajor).ShouldBe((float)catalogueRatio, 0.01f,
                "the ring carries the object's OWN axis ratio, not a circle's");
            MathF.Abs(ring.AngleRad).ShouldBeGreaterThan(0.01f,
                "M51's catalogued position angle is not zero, so the ring is not axis-aligned");
        }

        /// <summary>
        /// A tap on an object the SKY MAP drew beside the picture selects it. The frame's own
        /// catalogue search stops five degrees from the frame, so before this a marker the map drew
        /// out there could be seen and not clicked (NGC 7000 on an M31 frame). The candidate is
        /// whatever the map's own resolver answers at a point in the band the map owns, so the test
        /// asks the same question the tap will, rather than guessing which object is out there.
        /// </summary>
        [Fact]
        public async Task ATapOnAMapObjectBesideThePictureSelectsIt()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;

            var db = await SharedCatalogDB.InitAsync(ct);
            var when = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);
            var tab = new MapWithObjectOverlay(renderer) { FontPath = AppFace.Text };
            tab.State.ViewDrivenExternally = true;
            // The map's Objects layer, off by default: what draws the markers and labels beside the picture.
            tab.State.ShowObjectOverlay = true;
            viewer.SkyBackdrop = tab;
            viewer.SkyTimeProvider = new FakeTimeProviderWrapper(when);
            viewer.SkyPlannerState = new PlannerState
            {
                ObjectDb = db,
                SiteLatitude = 48.0,
                SiteLongitude = 11.0,
                SiteTimeZone = TimeSpan.Zero,
                PlanningDate = when,
            };
            state.ShowSkyBackdrop = true;
            viewer.Render(document, state);

            // Walk the band the map owns (in the pane, outside the picture) until the map's resolver
            // names something there; that point and that object are the fixture.
            var frame = viewer.Placement;
            var pane = viewer.ImageArea;
            (float X, float Y, CatalogIndex Index)? found = null;
            for (var y = pane.Y + 8f; y < pane.Y + pane.Height - 8f && found is null; y += 12f)
            {
                for (var x = pane.X + 8f; x < pane.X + pane.Width - 8f; x += 12f)
                {
                    var insidePicture = x >= frame.OffsetX && x < frame.OffsetX + frame.DrawW
                        && y >= frame.OffsetY && y < frame.OffsetY + frame.DrawH;
                    if (insidePicture) continue;
                    if (SkyMapSearchActions.ResolveHoverAtScreenPoint(tab.State, db, when, x, y, null) is { IsEphemeris: false } hit)
                    {
                        found = (x, y, hit.Index);
                        break;
                    }
                }
            }

            var (tapX, tapY, expected) = found.ShouldNotBeNull(
                "the fixture needs the map to draw at least one catalogue object beside the picture");

            TapAt(viewer, tapX, tapY);

            state.SelectedObject.ShouldNotBeNull("a marker you can see is a marker you can click")
                .Index.ShouldBe(expected, "and it is the object the map's own resolver named there");

            // And its ring is placed by the MAP's projection, on the object the map drew, not by the
            // frame's WCS, which put NGC 7320's ring 330 px from the galaxy thirty degrees off M31.
            db.TryLookupByIndex(expected, out var expectedObject).ShouldBeTrue();
            var rect = tab.State.LastContentRect;
            var ppr = SkyMapProjection.PixelsPerRadian(rect.Height, tab.State.FieldOfViewDeg);
            SkyMapProjection.ProjectWithMatrix(expectedObject.RA, expectedObject.Dec, tab.State.CurrentViewMatrix, ppr,
                rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f), out var mapX, out var mapY).ShouldBeTrue();
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            var ring = viewer.DrawnEllipses[^1];
            ring.Cx.ShouldBe(mapX, 2f, "the ring is centred where the map projects the object");
            ring.Cy.ShouldBe(mapY, 2f);

            // And the map names it, in this viewer's colour, in its own label: the viewer draws no
            // second name beside the map's.
            tab.State.HostSelection.ShouldNotBeNull("the map is told what the host selected")
                .Index.ShouldBe(expected);

            // The control: with the map not drawing, the same tap is beyond the frame's five degrees
            // and selects nothing, which is what this path exists to change.
            state.SelectedObject = null;
            state.ShowSkyBackdrop = false;
            viewer.Render(document, state);
            TapAt(viewer, tapX, tapY);
            state.SelectedObject.ShouldBeNull("the frame's own search does not reach the band the map owns");
            tab.State.HostSelection.ShouldBeNull("and a map that is not painted is told of no selection");
        }

        /// <summary>
        /// <b>Hovering a map object beside the picture washes it in its own shape, and the map draws no
        /// second wash.</b> The viewer resolves the pointer through the map's resolver and rings the
        /// object with the map's own shape solver, so the wash under the pointer is the SMC's ellipse;
        /// the map, whose selection this host owns, leaves the wash to the host too, or the same object
        /// carried two washes of two sizes (seen live on NGC 346 inside the SMC, 2026-09-22).
        /// </summary>
        [Fact]
        public async Task HoveringAMapObjectBesideThePictureWashesItsShapeOnce()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;

            var db = await SharedCatalogDB.InitAsync(ct);
            var when = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);
            var tab = new MapWithObjectOverlay(renderer) { FontPath = AppFace.Text };
            tab.State.ViewDrivenExternally = true;
            tab.State.ShowObjectOverlay = true;
            viewer.SkyBackdrop = tab;
            viewer.SkyTimeProvider = new FakeTimeProviderWrapper(when);
            viewer.SkyPlannerState = new PlannerState
            {
                ObjectDb = db,
                SiteLatitude = 48.0,
                SiteLongitude = 11.0,
                SiteTimeZone = TimeSpan.Zero,
                PlanningDate = when,
            };
            state.ShowSkyBackdrop = true;
            state.ZoomToFit = false;
            state.Zoom = 0.05f;
            viewer.Render(document, state);
            viewer.Render(document, state);

            // Put the SMC, far from the M 51 frame, under the pane's centre by solving the pan for it.
            db.TryLookupByIndex(CatalogIndex.NGC0292, out var smc).ShouldBeTrue();
            var area = viewer.ImageArea;
            var cx = area.X + (area.Width * 0.5f);
            var cy = area.Y + (area.Height * 0.5f);
            var wcs = document.Findings.Wcs.ShouldNotBeNull();
            var placed = viewer.Placement;
            SkyBackdropView.TryPlaceSkyPoint(in wcs, area, placed.Scale, smc.RA, smc.Dec, cx, cy,
                placed.OffsetX, placed.OffsetY, out var ox, out var oy).ShouldBeTrue();
            state.PanOffset = (state.PanOffset.X + (ox - placed.OffsetX), state.PanOffset.Y + (oy - placed.OffsetY));
            viewer.Render(document, state);
            viewer.Render(document, state);

            viewer.HandleInput(new InputEvent.MouseMove(cx + 2f, cy + 2f));
            state.HoverObject.ShouldNotBeNull().Index.ShouldBe(CatalogIndex.NGC0292);
            tab.State.HoverTarget.ShouldBeNull("the host owns the wash, so the map tracks no hover of its own");

            viewer.Fills.Clear();
            viewer.Render(document, state);
            var wash = viewer.Fills.ShouldHaveSingleItem();
            wash.SemiMajor.ShouldBeGreaterThan(wash.SemiMinor * 1.3f, "the SMC is 300 by 180 arcmin, washed as that ellipse");
            wash.SemiMajor.ShouldBeGreaterThan(40f, "150 arcmin at this field is well over 40 px, not the 12 px disc of a shapeless entry");
            wash.Cx.ShouldBe(cx, 2f);
            wash.Cy.ShouldBe(cy, 2f);
        }

        /// <summary>
        /// A tap on a map object's LABEL beside the picture selects the object. The map's label regions
        /// win the hit test over the viewer's own press, and used to consume the tap into a signal
        /// nothing in the viewer subscribes to; the map now hands the object's position to its host.
        /// </summary>
        [Fact]
        public async Task ATapOnAMapObjectsLabelBesideThePictureSelectsIt()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.ShowOverlays = true;

            var db = await SharedCatalogDB.InitAsync(ct);
            var when = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);
            var tab = new MapWithObjectOverlay(renderer) { FontPath = AppFace.Text };
            tab.State.ViewDrivenExternally = true;
            // The map's Objects layer, off by default: what draws the markers and labels beside the picture.
            tab.State.ShowObjectOverlay = true;
            viewer.SkyBackdrop = tab;
            viewer.SkyTimeProvider = new FakeTimeProviderWrapper(when);
            viewer.SkyPlannerState = new PlannerState
            {
                ObjectDb = db,
                SiteLatitude = 48.0,
                SiteLongitude = 11.0,
                SiteTimeZone = TimeSpan.Zero,
                PlanningDate = when,
            };
            state.ShowSkyBackdrop = true;
            viewer.Render(document, state);
            // The map places labels only on a frame the view did not move in; the first frame set it.
            viewer.Render(document, state);

            // The map's own label regions, as it registered them; one whose box lies outside the picture.
            var frame = viewer.Placement;
            var labelRegions = tab.GetRegisteredRegions()
                .Where(r => r.Result is HitResult.ButtonHit { Action: { } act } && act.StartsWith("SkyMapObjectLabel:"))
                .ToList();
            labelRegions.ShouldNotBeEmpty("the map places object labels on a settled frame");
            var beside = labelRegions.FirstOrDefault(r =>
                !(r.X + (r.Width * 0.5f) >= frame.OffsetX && r.X + (r.Width * 0.5f) < frame.OffsetX + frame.DrawW
                  && r.Y + (r.Height * 0.5f) >= frame.OffsetY && r.Y + (r.Height * 0.5f) < frame.OffsetY + frame.DrawH));
            beside.Width.ShouldBeGreaterThan(0f,
                "the fixture needs the map to place at least one object label beside the picture");
            var (labelX, labelY) = (beside.X + (beside.Width * 0.5f), beside.Y + (beside.Height * 0.5f));

            TapAt(viewer, labelX, labelY);

            var selected = state.SelectedObject.ShouldNotBeNull("a label you can see is a label you can click");
            beside.Result.ShouldBe(new HitResult.ButtonHit($"SkyMapObjectLabel:{selected.Name}"), "and it selects what it says");
            viewer.Render(document, state);
            tab.State.HostSelection.ShouldNotBeNull().Index.ShouldBe(selected.Index.ShouldNotBeNull(),
                "and the map is told to name it in the host's colour");
        }

        /// <summary>
        /// A STAR keeps the circular ring even when the catalogue hands it a shape. Antares sits
        /// inside the rho Ophiuchi dark-cloud complex, so a cross-linked shape on a star is a real
        /// case, and it must not acquire a nebula's ellipse.
        /// </summary>
        /// <remarks>
        /// The selection is built directly rather than clicked for: the point is the CLASSIFIER, and
        /// pointing a synthetic frame at a star that happens to carry a stray shape would test the
        /// catalogue's current cross-links instead of the rule.
        /// </remarks>
        [Fact]
        public async Task AStarKeepsTheCircularRingEvenCarryingAShape()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            // A star at the frame's centre, carrying an emphatically elongated shape.
            state.SelectedObject = SkyMapInfoPanelData.FromPosition(
                    "Antares-like", obj.RA, obj.Dec, double.NaN, double.NaN, DateTimeOffset.UnixEpoch, default)
                with
            {
                ObjType = ObjectType.Star,
                Shape = new CelestialObjectShape((Half)40f, (Half)4f, (Half)30f),
            };

            var baseline = EllipsesWithoutSelection(viewer, document, state, restore: state.SelectedObject);

            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);

            var (inner, outer) = SelectionRings(viewer, baseline);
            foreach (var ring in new[] { inner, outer })
            {
                ring.SemiMinor.ShouldBe(ring.SemiMajor, 1e-3f,
                    "a star's ring is a circle however elongated the shape hung off it is");
                ring.AngleRad.ShouldBe(0f, 1e-6f, "and a circle has no position angle to carry");
            }
        }

        // --- every WCS-drawn thing lands on the object's own LIGHT ---
        //
        // A catalogued object and the detected star at its position are one and the same, and a plate
        // solve is what makes that true: the solver fits the WCS so that SkyToPixel(catalogue) IS the
        // detected centroid, to a fraction of a pixel. So the overlay that draws the measured centroid
        // (RenderStarOverlay) and every overlay that draws from the WCS -- the selection ring, the
        // catalogue marker, the readout under the pointer -- have to agree on the screen point. Nothing
        // below asserts a convention; each case asserts that two independent paths through one picture
        // agree, which is the only form of this question a test can answer on its own.
        //
        // The bug these were written for: until 2026-09-11 every WCS consumer in the viewer carried a
        // private copy of the pixel-to-screen arithmetic written when a WCS answered 1-based, and the
        // 2026-09-05 fix that made it 0-based could not reach any of them. Measured here first: the
        // ring 12 screen pixels off the star at 8:1, exactly 1.5 image pixels.

        /// <summary>
        /// A viewer at 8:1 over a frame whose one detected star sits exactly where the WCS projects
        /// <paramref name="index"/>, which is what a solved frame means. The picture's own star circle
        /// is then the ground truth every WCS-drawn thing is measured against.
        /// </summary>
        /// <remarks>
        /// <b>8:1 so the answer is not a rounding.</b> The disagreement this exists for is a fixed number
        /// of IMAGE pixels, so it scales with the zoom while every tolerance stays in screen pixels: at
        /// 1:1 a pixel and a half is arguable, at 8:1 it is twelve screen pixels and two circles that do
        /// not even touch.
        /// </remarks>
        private static async Task<(SelectionViewer Viewer, ViewerState State, AstroImageDocument Document,
            CelestialObject Object, (double X, double Y) Pixel)> NewViewerWithAStarOnAsync(
            RgbaImageRenderer renderer, CatalogIndex index, CancellationToken ct)
        {
            var (viewer, state, document, obj) = await NewViewerOnAsync(renderer, index, ct);
            state.Zoom = 8f;

            var wcs = document.Findings.Wcs.ShouldNotBeNull();
            var px = wcs.SkyToPixel(obj.RA, obj.Dec).ShouldNotBeNull();
            document.RecordStars(new StarList(new ConcurrentBag<ImagedStar>(
            [
                new ImagedStar(HFD: 4f, StarFWHM: 3f, SNR: 50f, Flux: 1000f,
                    XCentroid: (float)px.X, YCentroid: (float)px.Y, Ellipticity: 0f)
            ])));
            return (viewer, state, document, obj, px);
        }

        /// <summary>
        /// The picture's own circle for its one detected star, and how many ellipses a frame then holds
        /// with nothing else drawn on it. Counted against a frame with the star overlay OFF rather than
        /// assumed to be the only ellipse, since the picture draws some of its own.
        /// </summary>
        private static (DrawnEllipse Star, int Baseline) StarCircle(
            SelectionViewer viewer, ViewerState state, AstroImageDocument document)
        {
            var heldSelection = state.SelectedObject;
            var heldOverlays = state.ShowOverlays;
            state.SelectedObject = null;
            state.ShowOverlays = false;
            state.ShowStarOverlay = false;
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            var baseline = viewer.DrawnEllipses.Count;

            state.ShowStarOverlay = true;
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            viewer.DrawnEllipses.Count.ShouldBe(baseline + 1,
                "the star overlay draws one circle for the one detected star");
            var star = viewer.DrawnEllipses[^1];

            state.SelectedObject = heldSelection;
            state.ShowOverlays = heldOverlays;
            return (star, baseline + 1);
        }

        /// <summary>
        /// A star-typed selection of <paramref name="obj"/>: it rings as a circle, so a comparison is
        /// of two centres rather than of two shapes.
        /// </summary>
        private static SkyMapInfoPanelData StarSelectionOf(CelestialObject obj)
            => SkyMapInfoPanelData.FromPosition(
                    obj.DisplayName, obj.RA, obj.Dec, double.NaN, double.NaN,
                    DateTimeOffset.UnixEpoch, default)
                with
            { ObjType = ObjectType.Star };

        private static void ShouldBeDrawnOn(DrawnEllipse drawn, DrawnEllipse star, string what)
        {
            drawn.Cx.ShouldBe(star.Cx, 0.01f, $"{what} names the star the picture shows, so it is drawn on it");
            drawn.Cy.ShouldBe(star.Cy, 0.01f, $"{what} names the star the picture shows, so it is drawn on it");
        }

        /// <summary>
        /// The star's circle sits in the middle of the star's own cell of the picture's quad -- the
        /// one assertion here that is against the PICTURE and not against another overlay.
        /// </summary>
        /// <remarks>
        /// Every other case in this group compares two overlays, which proves they agree and nothing
        /// more: route them all through one wrong helper and they agree wrongly together. This one
        /// takes the rectangle the renderer was asked to draw the picture into, divides it into the
        /// frame's pixels, and asks that the star's circle be at the centre of the star's pixel.
        /// Under an off-centre crop as well, because the quad still covers the whole frame and only
        /// its origin moves.
        /// </remarks>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheStarCircleIsAtTheCentreOfItsPixelOnThePicturesOwnQuad(bool offCentreCrop)
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _, px) = await NewViewerWithAStarOnAsync(renderer, CatalogIndex.NGC5194, ct);
            if (offCentreCrop)
            {
                state.Zoom = 2f;
                state.DisplayCrop = new PixelRect(0, 0, 400, 300);
            }

            var (star, _) = StarCircle(viewer, state, document);
            var quad = viewer.ImageQuad;

            var cellW = (quad.Right - quad.Left) / ImageW;
            var cellH = (quad.Bottom - quad.Top) / ImageH;
            cellW.ShouldBe(state.Zoom, 1e-4f, "the quad is the whole frame at the zoom, crop or no crop");
            star.Cx.ShouldBe(quad.Left + (((float)px.X + 0.5f) * cellW), 0.01f,
                "the circle is drawn at the centre of the star's own cell of the picture");
            star.Cy.ShouldBe(quad.Top + (((float)px.Y + 0.5f) * cellH), 0.01f,
                "the circle is drawn at the centre of the star's own cell of the picture");
        }

        /// <summary>The selection ring, the first place the bug was measured.</summary>
        [Fact]
        public async Task TheRingIsDrawnWhereTheStarsLightIs()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj, _) = await NewViewerWithAStarOnAsync(renderer, CatalogIndex.NGC5194, ct);

            var (star, baseline) = StarCircle(viewer, state, document);

            state.SelectedObject = StarSelectionOf(obj);
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            var (inner, outer) = SelectionRings(viewer, baseline);

            ShouldBeDrawnOn(inner, star, "the inner ring");
            ShouldBeDrawnOn(outer, star, "the outer ring");
        }

        /// <summary>The catalogue overlay's own marker for the object, the same measurement.</summary>
        /// <remarks>
        /// The overlay draws every catalogued object in and beside the field, so the object's marker is
        /// the ellipse drawn NEAREST the star. M51's nearest catalogued neighbour, NGC 5195, is 265
        /// arcseconds away -- over 250 screen pixels even at 2x -- so nearest is unambiguous.
        /// Measured with the star overlay OFF, so the star's own circle cannot be the ellipse found.
        /// At 2x, not the helper's 8x: M51's catalogued semi-minor axis is about 350 arcseconds, so from 4x
        /// up its ellipse holds the whole 900 x 700 pane inside it, none of its ring is on screen, and the
        /// overlay rightly does not draw it (OverlayEngine.RingEnclosesRect).
        /// </remarks>
        [Fact]
        public async Task TheCatalogueMarkerIsDrawnWhereTheStarsLightIs()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _, _) = await NewViewerWithAStarOnAsync(renderer, CatalogIndex.NGC5194, ct);
            state.Zoom = 2f;

            var (star, _) = StarCircle(viewer, state, document);

            state.ShowStarOverlay = false;
            state.ShowOverlays = true;
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);

            viewer.DrawnEllipses.ShouldNotBeEmpty("the overlay draws M51's marker as an ellipse");
            var marker = viewer.DrawnEllipses.MinBy(e =>
                ((e.Cx - star.Cx) * (e.Cx - star.Cx)) + ((e.Cy - star.Cy) * (e.Cy - star.Cy)));
            ShouldBeDrawnOn(marker, star, "the object's own marker");
        }

        /// <summary>
        /// The readout under the star names the star's pixel and reports the star's sky position.
        /// </summary>
        /// <remarks>
        /// The pixel INDEX is the control: it was right before too. The sky position is the
        /// measurement. The readout used to ask the WCS about the pixel one to the right and one
        /// below, two arcseconds off on this plate, so the coordinates shown for a star were never
        /// the star's.
        /// </remarks>
        [Fact]
        public async Task TheReadoutUnderTheStarNamesItsPixelAndItsSky()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj, px) = await NewViewerWithAStarOnAsync(renderer, CatalogIndex.NGC5194, ct);

            var (star, _) = StarCircle(viewer, state, document);

            viewer.HandleInput(new InputEvent.MouseMove(star.Cx, star.Cy));

            var at = state.CursorImagePosition.ShouldNotBeNull();
            at.X.ShouldBe(WcsAnnotationLayer.PixelIndex(px.X));
            at.Y.ShouldBe(WcsAnnotationLayer.PixelIndex(px.Y));
            var info = state.CursorPixelInfo.ShouldNotBeNull();
            info.RA.ShouldNotBeNull().ShouldBe(obj.RA, 1e-8,
                "the star's own right ascension, not the next pixel's");
            info.Dec.ShouldNotBeNull().ShouldBe(obj.Dec, 1e-7,
                "the star's own declination, not the next pixel's");
        }

        /// <summary>
        /// Under an off-centre display crop the ring and the readout still land on the star: every
        /// overlay's origin is the placement the quad was DRAWN at, which carries the crop.
        /// </summary>
        /// <remarks>
        /// Each overlay used to build its own layout from the zoom and the pan, which derives the
        /// origin of the centred UNCROPPED frame, while the placement centres the crop. For a crop off
        /// the frame's centre the two differ by the crop's own offset -- here 100 image pixels in x and
        /// 50 in y -- so a marker drawn through the derived origin sat that far from its object the
        /// moment an off-centre auto-crop was on. Centred crops hid it, which is most of them. At 2:1
        /// rather than 8:1 so the star stays inside the pane with no pan; the offset is still hundreds
        /// of screen pixels and the half-pixel term still three.
        /// </remarks>
        [Fact]
        public async Task UnderAnOffCentreCropEveryOverlayStillLandsOnTheStar()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, obj, px) = await NewViewerWithAStarOnAsync(renderer, CatalogIndex.NGC5194, ct);

            // The left 400 by 300 of a 600 by 400 frame: the star at the frame's centre is inside it,
            // 100 pixels right of and 50 below the crop's own centre.
            state.Zoom = 2f;
            state.DisplayCrop = new PixelRect(0, 0, 400, 300);

            var (star, baseline) = StarCircle(viewer, state, document);

            state.SelectedObject = StarSelectionOf(obj);
            viewer.DrawnEllipses.Clear();
            viewer.Render(document, state);
            var (inner, outer) = SelectionRings(viewer, baseline);
            ShouldBeDrawnOn(inner, star, "the inner ring");
            ShouldBeDrawnOn(outer, star, "the outer ring");

            viewer.HandleInput(new InputEvent.MouseMove(star.Cx, star.Cy));
            var at = state.CursorImagePosition.ShouldNotBeNull();
            at.X.ShouldBe(WcsAnnotationLayer.PixelIndex(px.X), "the readout names the star's pixel, crop or no crop");
            at.Y.ShouldBe(WcsAnnotationLayer.PixelIndex(px.Y));
        }

        // --- the floating panel's Alt/Az and rise/transit/set are baked in at the CAPTURE instant ---

        /// <summary>
        /// A frame with no site and no usable capture time carries no Alt/Az on its selection -- the
        /// "omit rather than lie" rule the shared panel is built around (<see cref="ObjectInfoPanel"/>),
        /// pinned here at the SOURCE of the value rather than only in the panel's own string-formatting
        /// cases.
        /// </summary>
        [Fact]
        public async Task WithNoSiteOrCaptureTimeTheSelectionCarriesNoAltAz()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);

            var selection = state.SelectedObject.ShouldNotBeNull();
            double.IsNaN(selection.AltDeg).ShouldBeTrue(
                "the header carries neither a site nor a usable capture time, so there is no honest Alt/Az to state");
        }

        /// <summary>
        /// With BOTH a site and a real capture time, the selection's Alt/Az is resolved AT THAT
        /// INSTANT -- never the reader's wall clock, which is the whole reason it is baked in once at
        /// the click rather than re-solved every frame the panel is open.
        /// </summary>
        /// <remarks>
        /// Checked against an independently-written altitude formula rather than a literal: a fixed
        /// expected number would drift the moment M51's catalogued position is refreshed, and would
        /// not tell a genuinely wrong Alt/Az from a stale one -- this instead re-derives what the
        /// answer OUGHT to be from the same site/time the fixture states, using maths this production
        /// code did not write.
        /// </remarks>
        [Fact]
        public async Task WithASiteAndACaptureTimeTheSelectionCarriesAltAzAtThatInstant()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);

            // A real night: 2026-06-16 22:00 UTC from a mid-northern site.
            var captured = new DateTimeOffset(2026, 6, 16, 22, 0, 0, TimeSpan.Zero);
            var (viewer, state, document, obj) = await NewViewerOnAsync(
                renderer, CatalogIndex.NGC5194, ct, exposureStart: captured, latitude: 45f, longitude: -75f);

            viewer.Render(document, state);
            var (x, y) = ObjectOnScreen(viewer, state);
            TapAt(viewer, x, y);

            var selection = state.SelectedObject.ShouldNotBeNull();
            double.IsNaN(selection.AltDeg).ShouldBeFalse("both the site and the capture time are known");
            selection.TransitTime.ShouldNotBeNull();

            var site = SiteContext.Create(45.0, -75.0, captured);
            var ha = (site.LST - obj.RA) * Math.PI / 12.0;
            var expectedAlt = Math.Asin(
                (site.SinLat * Math.Sin(obj.Dec * Math.PI / 180.0))
                + (site.CosLat * Math.Cos(obj.Dec * Math.PI / 180.0) * Math.Cos(ha))) * 180.0 / Math.PI;
            selection.AltDeg.ShouldBe(expectedAlt, 1e-6);
        }

        // --- the floating panel's own BLANK area must not fall through to the picture beneath it ---

        /// <summary>
        /// A press on the panel's blank body -- not a button, not the close X -- must not fall through
        /// to the picture underneath it. The panel floats bottom-left of the image area, well away
        /// from the object at the frame's centre, so an unswallowed press there resolves "nothing
        /// here" and CLEARS the selection -- indistinguishable from a click on empty sky.
        /// </summary>
        /// <remarks>
        /// Fixed together with the atlas's own copy of this panel (<c>SkyMapInfoPanelClickTests</c>),
        /// which had the identical gap: both panels share <see cref="ObjectInfoPanel"/>'s layout, and
        /// both drew their background as a plain fill with no <c>Clickable</c> region.
        /// </remarks>
        [Fact]
        public async Task APressOnThePanelsBlankAreaDoesNotClearTheSelection()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (ox, oy) = ObjectOnScreen(viewer, state);
            TapAt(viewer, ox, oy);
            var selected = state.SelectedObject.ShouldNotBeNull();

            // Render once more so the panel's background click region is registered for THIS frame --
            // a widget's clickables live only as long as the paint that produced them.
            viewer.Render(document, state);

            var ph = await PanelDesignHeightAsync(CatalogIndex.NGC5194, ct);

            var area = viewer.ImageArea;
            var px = area.X + 22f;
            // Halfway down the coordinates row, the third: text with nothing to press on it, so the panel's
            // own background is what answers. It used to be 40 percent of the height up from the bottom, which
            // was blank before the panel carried a picture and lands on the picture (itself a control) now.
            var panelTop = area.Y + area.Height - 12f - ph;
            var py = panelTop + ObjectInfoPanel.DesignTitleRowHeight + (ObjectInfoPanel.DesignRowHeight * 1.5f);
            TapAt(viewer, px, py);

            state.SelectedObject.ShouldBe(selected,
                "the panel's own blank area must swallow the press, not hand it to the picture underneath");
        }

        /// <summary>
        /// The panel's own design height for this fixture, derived as <c>RenderSelectionPanel</c> derives it: no
        /// site, so no Alt/Az rows; the object's picture and article when the catalogue has them; Close and the
        /// links. It used to assume no picture and no article, which M51 has both of, and the short-pane test
        /// below stayed green only while the Atlas button made the estimate tall enough.
        /// </summary>
        private static async Task<float> PanelDesignHeightAsync(CatalogIndex index, CancellationToken ct)
        {
            var db = await SharedCatalogDB.InitAsync(ct);
            var options = new ObjectInfoPanel.PanelDisplayOptions(Picture: ObjectInfoPanel.PictureFor(index, db));
            var actions = new ObjectInfoPanel.PanelActions(Close: () => { },
                ArticleUrl: ObjectInfoPanel.ArticleUrlFor(index, db), AtlasUrl: SkyAtlasLink.BaseUrl);
            return ObjectInfoPanel.DesignHeight(in options, in actions);
        }

        /// <summary>
        /// A CHROMELESS host draws no floating panel. The docked section this replaced was suppressed
        /// in those hosts by their own <c>ShowInfoPanel: false</c>, and a live preview embedded in a
        /// session tab is the one place a panel over the picture is an intrusion rather than the point
        /// -- the same rule the status bar, the dropdowns and the tooltip already follow.
        /// </summary>
        [Fact]
        public async Task AChromelessHostDrawsNoFloatingPanel()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, WindowH);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var (ox, oy) = ObjectOnScreen(viewer, state);
            TapAt(viewer, ox, oy);
            state.SelectedObject.ShouldNotBeNull();

            state.HideChrome = true;
            viewer.Render(document, state);

            var ph = await PanelDesignHeightAsync(CatalogIndex.NGC5194, ct);
            var area = viewer.ImageArea;
            var px = area.X + 22f;
            var py = MathF.Max(area.Y, area.Y + area.Height - ph - 12f) + (ph * 0.5f);

            (viewer.HitTest(px, py) is HitResult.ButtonHit { Action: "SelectionPanelBackground" })
                .ShouldBeFalse("a chromeless host paints no panel, so nothing there can claim a press");
        }

        /// <summary>
        /// In a pane SHORTER than the panel, the panel's top stops at the image area rather than
        /// climbing out of it. Nothing clips this panel, so it has to overflow somewhere: the clamp
        /// picks the button row off the bottom over the object's NAME off the top.
        /// </summary>
        [Fact]
        public async Task AShortPaneKeepsThePanelsTopInsideTheImageArea()
        {
            var ct = TestContext.Current.CancellationToken;
            using var renderer = new RgbaImageRenderer(WindowW, 220);
            var (viewer, state, document, _) = await NewViewerOnAsync(renderer, CatalogIndex.NGC5194, ct);

            viewer.Render(document, state);
            var ph = await PanelDesignHeightAsync(CatalogIndex.NGC5194, ct);
            var area = viewer.ImageArea;
            area.Height.ShouldBeLessThan(ph + 12f,
                "the fixture only exercises the clamp while the pane is shorter than the panel");

            var (ox, oy) = ObjectOnScreen(viewer, state);
            TapAt(viewer, ox, oy);
            state.SelectedObject.ShouldNotBeNull();

            // Render again so this frame's regions are the ones being probed.
            viewer.Render(document, state);

            var px = area.X + 22f;
            (viewer.HitTest(px, area.Y + 4f) is HitResult.ButtonHit { Action: "SelectionPanelBackground" })
                .ShouldBeTrue("clamped to the top of the image area, the panel starts there");
            (viewer.HitTest(px, area.Y - 8f) is HitResult.ButtonHit { Action: "SelectionPanelBackground" })
                .ShouldBeFalse("and it must not reach above the image area into the toolbar");
        }
    }
}
