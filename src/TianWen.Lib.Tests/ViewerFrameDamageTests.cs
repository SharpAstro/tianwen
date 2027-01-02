using System;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// What a frame repaints after a gesture over the viewer: the rects it says it changed, or everything.
    /// </summary>
    /// <remarks>
    /// <para>The contract is SAFE BY DEFAULT: a frame requested without saying what changed must be
    /// a full repaint. That is what lets a new input path be written by someone who has never
    /// heard of damage -- they get the old behaviour, not a stale window. Half these tests exist to pin
    /// that direction rather than the narrowing, because narrowing wrongly is the failure that shows on
    /// screen and it is the one nobody would think to test for.</para>
    /// <para>Offline because the inspector cannot help here: it has no bare-move verb (its drag presses a
    /// button, which is a PAN, which is legitimately a full repaint), so the case this whole thing exists
    /// for -- moving the pointer across the image with no button down -- is unreachable from synthetic
    /// input.</para>
    /// </remarks>
    [Collection("UI")]
    public class ViewerFrameDamageTests
    {
        private const uint SurfaceW = 1000;
        private const uint SurfaceH = 600;
        private const int ImageW = 400;
        private const int ImageH = 300;

        // The info panel lists the values under the pointer and nothing else of the viewer's shows them: the status bar did once, and was repainted on every
        // pixel crossed for long after they had left it.
        [Fact]
        public async Task AMoveOverTheImageRepaintsTheReadoutAlone()
        {
            var (window, viewer, state) = await NewViewerAsync();
            state.ShowInfoPanel = true;
            window.Loop.Frame();

            // Inside the pane, so the readout changes.
            window.Handle(new InputEvent.MouseMove(500f, 300f)).ShouldBeTrue();

            window.Draw().ShouldBe([viewer.InfoPanel], "a readout change must NOT ask for a full repaint");
            window.Loop.Ask().ShouldBeFalse("nor for one after it");
        }

        [Fact]
        public async Task WithNoReadoutOnShowAMoveOverTheImageAsksForNoFrame()
        {
            var (window, _, state) = await NewViewerAsync();
            state.ShowInfoPanel = false;
            window.Loop.Frame();

            window.Handle(new InputEvent.MouseMove(500f, 300f)).ShouldBeFalse("nothing that anybody sees has changed");

            state.CursorPixelInfo.ShouldNotBeNull("the menu of a right click still knows the pixel");
            window.Loop.Ask().ShouldBeFalse();
        }

        // A host that shows the values in a place of its own, and for a while does not.
        [Fact]
        public async Task AHostsOwnReadoutIsWhatAMoveRepaints()
        {
            var (window, viewer, state) = await NewViewerAsync();
            state.ShowInfoPanel = false;
            window.Loop.Frame();
            var strip = new RectF32(0f, 576f, 1000f, 24f);
            viewer.HostReadout = strip;

            window.Handle(new InputEvent.MouseMove(500f, 300f)).ShouldBeTrue();
            window.Draw().ShouldBe([strip]);

            viewer.HostReadout = default(RectF32);
            window.Handle(new InputEvent.MouseMove(520f, 310f)).ShouldBeFalse("its place is not on show");
        }

        // The workbench has a pixel strip of its own, and `I` opens the info panel beside it: both show the values under the pointer.
        [Fact]
        public async Task AHostsReadoutAndTheOpenInfoPanelAreBothRepainted()
        {
            var (window, viewer, state) = await NewViewerAsync();
            state.ShowInfoPanel = true;
            window.Loop.Frame();
            var strip = new RectF32(0f, 576f, 1000f, 24f);
            viewer.HostReadout = strip;

            window.Handle(new InputEvent.MouseMove(500f, 300f)).ShouldBeTrue();

            window.Draw().ShouldBe([strip, viewer.InfoPanel]);
        }

        [Fact]
        public async Task AMoveThatChangesNothingAsksForNoFrameAtAll()
        {
            var (window, _, _) = await NewViewerAsync();
            window.Loop.Frame();

            // Twice to the same place: the second changes no readout.
            window.Handle(new InputEvent.MouseMove(500f, 300f));
            window.Draw();
            window.Handle(new InputEvent.MouseMove(500f, 300f)).ShouldBeFalse();

            // Nothing said and no frame asked for. The loop repaints nothing.
            window.Loop.Ask().ShouldBeFalse();
        }

        [Fact]
        public async Task APanDamagesEverythingBecauseTheImageItselfMoved()
        {
            var (window, _, _) = await NewViewerAsync();
            window.Loop.Frame();

            // Press starts the pan, so the move is a drag rather than a hover.
            window.Handle(new InputEvent.MouseDown(500f, 300f, MouseButton.Left, InputModifier.None, 1));
            window.Loop.Settle();
            window.Handle(new InputEvent.MouseMove(520f, 310f));

            window.Draw().ShouldBeEmpty("the image moved, so the pane is not the only thing that changed");
        }

        [Fact]
        public async Task AKeyPressDamagesEverything()
        {
            // The safety property: a path that asks for a frame without declaring anything gets a full
            // repaint. Every input path not specifically taught about damage must behave like this, so
            // this test is really about all of them.
            var (window, _, _) = await NewViewerAsync();
            window.Loop.Frame();

            window.Handle(new InputEvent.KeyDown(InputKey.T, InputModifier.None));

            window.Draw().ShouldBeEmpty();
        }

        /// <summary>
        /// A non-declaring event in the SAME frame as a narrowing one forces the frame full.
        /// </summary>
        /// <remarks>
        /// This is the test that has teeth, and the reason the two above do not. Several events are
        /// dispatched between frames, so a readout move followed by a key press is ordinary -- and
        /// were a key not a full frame whatever was said before it the frame would repaint the readout only,
        /// silently dropping whatever the key changed. Asserting a lone key press yields "repaint everything"
        /// cannot catch that: with nothing declared the answer is already "everything".
        /// </remarks>
        [Fact]
        public async Task ANonDeclaringEventAfterANarrowingOneForcesAFullRepaint()
        {
            var (window, _, _) = await NewViewerAsync();
            window.Loop.Frame();

            window.Handle(new InputEvent.MouseMove(500f, 300f)).ShouldBeTrue();
            window.Handle(new InputEvent.KeyDown(InputKey.T, InputModifier.None));

            window.Draw().ShouldBeEmpty(
                "the key press changed something undeclared, so the readout's narrow region is not enough");
        }

        [Fact]
        public async Task DeclaredDamageIsConsumedByTheFrameThatTakesIt()
        {
            // Or every later frame inherits a region belonging to a change already painted, and the
            // accumulation only grows.
            var (window, _, _) = await NewViewerAsync();
            window.Loop.Frame();

            window.Handle(new InputEvent.MouseMove(500f, 300f));
            window.Draw().ShouldNotBeEmpty();

            window.Loop.Ask().ShouldBeFalse("nothing has been declared since");
        }

        private static async Task<(ViewerInAWindow Window, DamageViewer Viewer, ViewerState State)>
            NewViewerAsync()
        {
            var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = new DamageViewer(renderer);
            var plane = new float[ImageH, ImageW];
            for (var y = 0; y < ImageH; y++)
            {
                for (var x = 0; x < ImageW; x++)
                {
                    plane[y, x] = 1000f + y * ImageW + x;
                }
            }

            var document = await AstroImageDocument.AdoptImageAsync(
                new Image([plane], BitDepth.Int16, 65535f, 0f, 0f,
                    new ImageMeta("synth", DateTimeOffset.UnixEpoch, TimeSpan.Zero, FrameType.Light, "",
                        0f, 0f, -1, FocuserPositions.None, Filter.None, 1, 1, float.NaN, SensorType.Monochrome, 0, 0,
                        RowOrder.TopDown, float.NaN, float.NaN)),
                DebayerAlgorithm.None);

            viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, ImageW, ImageH);

            var state = new ViewerState
            {
                HideChrome = false,
                ShowFileList = false,
                ShowHistogram = false,
                StretchMode = StretchMode.None,
                Zoom = 1f,
                ZoomToFit = false,
            };
            return (new ViewerInAWindow(viewer, renderer, document, state), viewer, state);
        }

        private sealed class DamageViewer : ImageRendererBase<RgbaImage>
        {
            public DamageViewer(RgbaImageRenderer renderer) : base(renderer)
            {
                Width = renderer.Width;
                Height = renderer.Height;
            }

            /// <summary>The arranged rects the damage assertions compare against.</summary>

            public RectF32 InfoPanel => InfoPanelRect;

            protected override void RenderImageQuad(IPreviewSource? source, ViewerState state,
                in DisplayRendition rendition, WCS? wcs,
                float left, float top, float right, float bottom, uint projW, uint projH,
                RenditionSlot slot, bool sampleBeforeChannels) { }

            protected override void RenderHistogramQuad(StretchUniforms stretch, HistogramDisplay histogram,
                ViewerState state, float left, float top, float right, float bottom, uint projW, uint projH) { }

            protected override void DrawEllipseOverlay(float cx, float cy, float semiMajor, float semiMinor,
                float angleRad, RGBAColor32 color, float thickness) { }

            protected override void DrawCrossOverlay(float cx, float cy, float armLength, RGBAColor32 color) { }

            protected override void DrawLineOverlay(float x0, float y0, float x1, float y1,
                RGBAColor32 color, float thickness) { }

            protected override void OnResize(uint width, uint height) { }

            public override void UploadImageTexture(ReadOnlySpan<float> data, int channel,
                int imageWidth, int imageHeight) { }

            public override void UploadHistogramData(IPreviewSource source) { }

            protected override HistogramDisplay? GetHistogramDisplay() => null;

        }
    }
}
