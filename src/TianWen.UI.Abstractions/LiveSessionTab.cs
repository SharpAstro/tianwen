using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Renderer-agnostic live session monitor tab. Shows session phase, timeline,
    /// per-OTA panels with exposure countdown, guide graph, and exposure log.
    /// <para>
    /// Split by concern across partials (the <c>ImageRendererBase</c> convention): this core file
    /// holds the shared state/colours and the <c>Render</c> orchestration, with one file each for
    /// <c>.Input</c> (mouse + keyboard), <c>.Strips</c> (top strip, timeline, bottom strip,
    /// abort-confirm), <c>.Panels</c> (per-OTA panels, cooling sparkline, exposure log),
    /// <c>.Charts</c> (guide graph, V-curve), <c>.Preview</c> (mini-viewer toolbar, preview
    /// timeline, capture controls, mount section), and <c>.Polar</c> (polar-alignment mode).
    /// Add a new concern as a new partial; don't grow this file back into a monolith.
    /// </para>
    /// </summary>
    public partial class LiveSessionTab<TSurface>(Renderer<TSurface> renderer) : CompositeWidget<TSurface>(renderer)
    {
        /// <summary>
        /// The widgets this tab painted this frame, rebuilt as it paints: the planetary view in
        /// <see cref="LiveSessionMode.Planetary"/>, else the <see cref="PreviewView"/>. A view registers its controls on
        /// itself, so a router asking only this tab missed every one of them: Start did nothing and a button lit only
        /// when some other change drew a frame (found in the ZWO live check, 2026-09-28). The tab's own regions are
        /// asked first, which is right because everything it paints over the view (the mode menu, a prompt, the
        /// quit's question) is its own. The preview was not listed while it was chromeless and the tab drew a toolbar
        /// for it; it draws its own now (P1 of docs/plans/live-session-preview.md).
        /// </summary>
        private readonly List<PixelWidgetBase<TSurface>> _children = [];

        /// <inheritdoc/>
        protected override IReadOnlyList<PixelWidgetBase<TSurface>> Children => _children;

        /// <summary>The live session state for keyboard handling. Set during Render.</summary>
        public LiveSessionState? State { get; set; }

        /// <summary>
        /// Name of the rig being watched, or null when this is the local node's own session. Set by the
        /// host from the active view context.
        /// <para>
        /// Used only by the prompt overlay, and only to sharpen its wording: a prompt that
        /// <c>RequiresPhysicalPresence</c> is warned about either way, but when the hardware is at the far
        /// end of a link the warning can name where the operator would have to be.
        /// </para>
        /// </summary>
        public string? RemoteRigName { get; set; }

        private ImageRendererBase<TSurface>? _previewView;

        /// <summary>
        /// The shared full image viewer (same widget as the FITS viewer / planetary tab) used to show the
        /// last captured frame in every mode but Planetary. Set by the host. It shows its OWN toolbar and status
        /// line (P1 of docs/plans/live-session-preview.md; until then it was chromeless and this tab drew a smaller
        /// toolbar of its own), with what a preview can use (<see cref="ToolbarOffer.LivePreview"/>), fed by a
        /// lightweight <see cref="LiveFramePreviewSource"/>. This tab is its host: it runs the solve, through the
        /// node, and says when the solve can run; every other press and key is the viewer's own.
        /// </summary>
        public ImageRendererBase<TSurface>? PreviewView
        {
            get => _previewView;
            set
            {
                _previewView = value;
                if (value is not null)
                {
                    value.Offer = ToolbarOffer.LivePreview;
                    value.ToolbarPressPolicy = PressPreviewToolbar;
                    value.HostCanRun = PreviewCanRun;
                }
            }
        }

        /// <summary>Lightweight live-frame source feeding <see cref="PreviewView"/> (subsampled stats, no per-frame document).</summary>
        private readonly LiveFramePreviewSource _previewSource = new();

        // The question of the Abort button (and of Escape in a running session); the tree is rebuilt every frame, so the tab holds it.
        private readonly Layout.ConfirmState _abortAsk = new() { ListId = "live-session-abort-confirm" };

        /// <summary>Per-instance viewer state for the embedded preview: the viewer's toolbar and status line, no info
        /// panel or file list, and the histogram off until H.</summary>
        private readonly ViewerState _previewState = new()
        {
            ShowInfoPanel = false,
            ShowFileList = false,
            ShowHistogram = false,
        };

        /// <summary>Full planetary capture view (viewer + control strip), shown in <see cref="LiveSessionMode.Planetary"/>. Set by the host.</summary>
        public IPlanetaryViewWidget<TSurface>? PlanetaryView { get; set; }

        /// <summary>The live planetary capture controller driving <see cref="LiveSessionMode.Planetary"/>. Set by the host (DI singleton).</summary>
        public PlanetaryCaptureController? PlanetaryCapture { get; set; }

        /// <summary>The Preview mode's live view (#1111), whose frames take the pane while it runs. Set by the host (DI singleton).</summary>
        public LiveViewController? LiveView { get; set; }

        /// <summary>Whether the pane drew the live view's frame last time, so a switch to or from it re-uploads the texture.</summary>
        private bool _showingLive;

        /// <summary>The stretch the pane had before a live view took it, given back when the still shows again.</summary>
        private StretchMode? _stretchBeforeLive;

        /// <summary>Tracks which image reference is currently displayed to avoid redundant uploads.</summary>
        private Image? _displayedImage;

        /// <summary>The preview viewer's rect this frame: a press or the wheel inside it is the viewer's.</summary>
        private RectF32 _viewerImageRect;

        /// <summary>Which OTA's frame the preview shows, and so which OTA its Solve button solves.</summary>
        private int? _displayedOta;

        // Layout constants (at 1x scale)
        private static readonly float BaseFontSize = GuiTheme.Metrics.BaseFontSize;
        private const float BaseTopStripHeight = 28f;
        private const float BaseTimelineHeight = 48f;
        private const float BaseBotStripHeight = 100f;
        // 280, not 240: the Preview's mount block (Track, Speed, the moves and Home / Park / Unpark / Set park) shares it.
        private const float BaseOtaPanelW       = 280f;
        private const float BaseRightPanelW    = 325f;
        // What a telescope's panel is squeezed to at the most while a session runs: it holds readouts then, which end in an ellipsis. Before one it holds buttons.
        private const float LeastRunningOtaPanelW = 180f;
        // Narrower than this the right panel, and the sentence that stands where the preview would, hold nothing that could be read.
        private const float LeastRightPanelW   = 200f;

        // The parts of the tab's Frame, each a leaf that is painted where it was arranged.
        private const string TopStripPart = "topStrip";
        private const string PlanetaryPart = "planetary";
        private const string TimelinePart = "timeline";
        private const string TelescopesPart = "telescopes";
        private const string PickerPart = "picker";
        private const string PicturePart = "picture";
        private const string RightPart = "right";
        private const string BottomStripPart = "bottomStrip";

        private const float BaseGuideRmsH      = 20f;
        private const float BasePadding        = 6f;
        private const float BaseRowHeight      = 20f;
        private const float BaseProgressBarH   = 14f;

        // Colors. The palette-derived ones are PROPERTIES, not static readonly fields: a field
        // initialiser snapshots the palette at type-init, so this tab went on painting the startup
        // scheme through every theme switch. RGBAColor32 is a struct, so reading through allocates
        // nothing. What literals remain are CATEGORICAL series (index N, no severity to express)
        // or the two-trace exemption, each noted at its declaration.
        private static RGBAColor32 ContentBg        => GuiTheme.Palette.ContentBg;
        private static RGBAColor32 PanelBg          => GuiTheme.Palette.PanelBg;
        private static RGBAColor32 HeaderBg         => GuiTheme.Palette.HeaderBg;
        private static RGBAColor32 HeaderText       => GuiTheme.Palette.HeaderText;
        private static RGBAColor32 BodyText         => GuiTheme.Palette.BodyText;
        private static RGBAColor32 DimText          => GuiTheme.Palette.DimText;
        private static RGBAColor32 BrightText       => GuiTheme.Palette.BodyText;
        private static RGBAColor32 SeparatorColor   => GuiTheme.Palette.Separator;
        private static RGBAColor32 GraphBg          => GuiTheme.Palette.ContentBg;
        // RA and Dec keep blue and orange in EVERY state, Night included (user, 2026-08-08). Night has
        // neither blue nor green to spend, and two warm hues twenty degrees apart do not separate at
        // speed on a scrolling plot, so recolouring these would invent a dash-or-weight distinction for
        // the rule's sake on the surface most likely to be read at a glance. See
        // docs/plans/colour-theme.md, "Semantic hue survives".
        private static readonly RGBAColor32 RaColor          = new RGBAColor32(0x44, 0x88, 0xff, 0xff); // blue
        private static readonly RGBAColor32 DecColor         = new RGBAColor32(0xff, 0x88, 0x44, 0xff); // orange
        private static RGBAColor32 AbortBg          => GuiTheme.Palette.Error;
        private static RGBAColor32 RowAltBg         => GuiTheme.AltRowBg;
        private static RGBAColor32 ProgressBg       => GuiTheme.Palette.Separator;
        private static RGBAColor32 ProgressFill     => GuiTheme.Palette.Success;
        // Timeline colours (bg, tick, now-needle) now live in SessionTimelineRenderer (the paint-owning control).
        // Mount activity is severity-shaped, so it takes the semantic roles: in motion is a caution,
        // solving is informational, tracking is the good state.
        private static RGBAColor32 StatusSlewing    => GuiTheme.Palette.Warn;
        private static RGBAColor32 StatusSolving    => GuiTheme.Palette.Info;
        private static RGBAColor32 StatusTracking   => GuiTheme.Palette.Success;
        // V-curve chart colours now live in VCurveChartRenderer (the paint-owning control).

        // Per-camera color palette (temp = solid, power = same hue lighter)
        // Categorical: camera index N, no severity to express, so a role lookup would collapse
        // them onto one another. Stays local and fixed, like the schedule's target colours.
        private static readonly RGBAColor32[] CameraTempColors =
        [
            new RGBAColor32(0x44, 0x88, 0xff, 0xff), // blue
            new RGBAColor32(0x44, 0xcc, 0x44, 0xff), // green
            new RGBAColor32(0xcc, 0x44, 0xcc, 0xff), // magenta
            new RGBAColor32(0xff, 0xcc, 0x44, 0xff), // yellow
        ];
        private static readonly RGBAColor32[] CameraPowerColors =
        [
            new RGBAColor32(0xff, 0x66, 0x44, 0xff), // orange-red
            new RGBAColor32(0xff, 0x88, 0x66, 0xff), // light orange
            new RGBAColor32(0xff, 0x66, 0x88, 0xff), // pink
            new RGBAColor32(0xff, 0xaa, 0x66, 0xff), // peach
        ];

        /// <summary>
        /// The colours of camera <paramref name="i"/>'s temperature and of its cooler's power. At night they are the accent and its lesser weight: the night
        /// spends no blue, and which camera it is stands over its column.
        /// </summary>
        private static (RGBAColor32 Temp, RGBAColor32 Power) CoolingColors(int i)
            => GuiTheme.State is UiThemeState.Night
                ? (GuiTheme.Palette.Accent, DimText)
                : (CameraTempColors[i % CameraTempColors.Length], CameraPowerColors[i % CameraPowerColors.Length]);

        /// <summary>The fill, the ink and the hover fill of a cell that is one of several to press: a wash of the accent while it is the chosen one.</summary>
        private static (RGBAColor32 Bg, RGBAColor32 Ink, RGBAColor32 Hover) ChoiceColors(bool chosen)
            => chosen
                ? (GuiTheme.PrimaryButtonBg, GuiTheme.PrimaryButtonInk, GuiTheme.PrimaryButtonHoverBg)
                : (GuiTheme.NeutralButtonBg, BodyText, GuiTheme.Hover(GuiTheme.NeutralButtonBg));

        // Shared stepper button styling for the preview capture controls (exposure / gain). Values are
        // design units -- the layout engine scales the [-]/[+] button width and glyph font by dpiScale.
        // The disabled colours are unused (the preview steppers are always enabled) but the style record
        // requires them. Button bg matches the former local stepBg.
        private static FormRowLayout.StepperStyle PreviewStepperStyle => new(
            GuiTheme.NeutralButtonBg, BodyText,
            GuiTheme.NeutralButtonBg, DimText,
            BaseFontSize * 0.85f, 28f);

        /// <summary>Render the complete live session tab.</summary>
        public void Render(
            LiveSessionState state,
            RectF32 contentRect,
            ITimeProvider timeProvider)
        {
            State = state;
            BeginFrame();
            _children.Clear();

            var fontPath = FontPath;
            var dpiScale = DpiScale;
            var fs = BaseFontSize * dpiScale;
            var pad = BasePadding * dpiScale;
            var rowH = BaseRowHeight * dpiScale;

            // Background (layout-DSL node, not a hand-drawn FillRect -- the DeviceList row-leaf idiom)
            RenderLayout(Layout.Builder.Spacer().Bg(ContentBg), contentRect);

            var frame = ArrangeLayout(Frame(state, hasPicker: state.OtaCount > 1 && PreviewView is not null), contentRect);

            // Top strip: phase pill + activity + clock
            RenderTopStrip(state, PartOf(frame, TopStripPart), fs, timeProvider);

            // Planetary mode: the full image viewer + capture strip own everything below the top strip and
            // reuse the focuser/mount controls via signals -- the session timeline / OTA / exposure-log panels
            // don't apply, so render the planetary view (which draws its own chrome) and return. The mode-pill
            // dropdown overlay is re-drawn here so mode switching still works.
            if (state.Mode == LiveSessionMode.Planetary)
            {
                var planetaryRect = PartOf(frame, PlanetaryPart);
                if (PlanetaryView is { } planetaryView)
                {
                    // Planetary captures a single OTA (index 0); hand its focuser telemetry to the view so the
                    // control panel can show position + jog (the jog posts JogFocuserSignal(0, ...)).
                    var focuser = state.PreviewOTATelemetry.Length > 0
                        ? state.PreviewOTATelemetry[0]
                        : PreviewOTATelemetry.Unknown;
                    planetaryView.RenderPlanetary(PlanetaryCapture, focuser, planetaryRect);
                    _children.Add(planetaryView.Widget);
                }
                else
                {
                    RenderLayout(Layout.Builder.Spacer().Bg(GraphBg), planetaryRect);
                    DrawText("Planetary view unavailable", fontPath,
                        planetaryRect.X, planetaryRect.Y, planetaryRect.Width, planetaryRect.Height,
                        fs, DimText, TextAlign.Center, TextAlign.Center);
                }

                if (state.ModeDropdown.IsOpen)
                {
                    RenderModeMenu(state.ModeDropdown, fs);
                }

                // Prompts can fire in any mode -- draw the overlay here too so the planetary early-return
                // path doesn't swallow it (future dark-frame flows).
                if (state.PendingPrompt is { } planetaryPrompt)
                {
                    RenderSessionPrompt(contentRect, planetaryPrompt);
                }
                if (state.ControlRequest is { } planetaryRequest)
                {
                    RenderControlRequest(contentRect, planetaryRequest);
                }
                if (state.QuitDialog is { } planetaryQuit)
                {
                    RenderQuitDialog(contentRect, planetaryQuit);
                }
                return;
            }

            // Timeline: phase bars + observation segments + now needle
            RenderTimeline(state, PartOf(frame, TimelinePart), fs, timeProvider);

            // Bottom strip: compact guide graph + RMS + ABORT
            RenderBottomStrip(state, PartOf(frame, BottomStripPart));

            // Center: mini viewer; rendered FIRST so panels paint over any overflow
            var pictureRect = PartOf(frame, PicturePart);
            if (pictureRect.Width > 100 && PreviewView is { } viewer)
            {
                var pst = _previewState;

                // Polar mode publishes a refreshed WcsAnnotation each frame from the latest live solve so the
                // viewer overlays the pole crosses, 5'/15'/30' rings, and axis CircledCross on the live frame.
                // Before the first Phase A solve completes (LastPolarSolve still null), fall back to the
                // lightweight "J2000 pole preview" so the user already sees the crosshair + 30' ring while the
                // rotation runs. Cleared when polar mode exits so the annotation doesn't leak. The annotation
                // is on the WIDGET; its projection WCS is the live frame's own, in the source's findings (set
                // below).
                if (state.Mode == LiveSessionMode.PolarAlign)
                {
                    if (state.LastPolarSolve is { Overlay: { } overlay })
                    {
                        viewer.Annotation = PolarAnnotationBuilder.Build(overlay);
                    }
                    else if (state.PreviewPlateSolveResult?.Solution is { } wcs)
                    {
                        viewer.Annotation = PolarAnnotationBuilder.BuildJ2000PolePreview(wcs.CenterDec);
                    }
                    else
                    {
                        viewer.Annotation = WcsAnnotation.Empty;
                    }
                    // Freeze stretch only while refining: probe rungs ramp exposure 50x (100ms -> 5000ms) and
                    // the stretch must track each rung. Once locked at one exposure for the refining loop the
                    // stretch is stable, so we freeze to skip the per-frame subsampled scan on the UI thread.
                    pst.FreezeStretchStats = state.PolarPhase
                        is PolarAlignmentPhase.Refining
                        or PolarAlignmentPhase.Aligned;
                }
                else
                {
                    viewer.Annotation = WcsAnnotation.Empty;
                    pst.FreezeStretchStats = false;
                }

                // Check if a new frame arrived for the selected camera
                var images = state.LastCapturedImages;
                var selectedIdx = pst.SelectedCameraIndex;

                // A live view (#1111) takes the pane while it runs, unless another OTA is picked: its newest frame, copied in
                // on this thread every frame whether shown or not, so a switch back to it shows the camera now.
                var liveFrameArrived = LiveView?.Tick() ?? false;
                var liveSource = LiveView is { LiveOta: { } liveOta, Source: { } source } && (selectedIdx < 0 || selectedIdx == liveOta)
                    ? source : null;
                var showLive = liveSource is not null;
                if (showLive != _showingLive || (showLive && liveFrameArrived))
                {
                    pst.NeedsTextureUpdate = true;
                }
                if (showLive != _showingLive)
                {
                    // A rendered live frame (a camera's JPEG) opens with the stretch off, as a pre-stretched file does in the
                    // viewer; the still's stretch comes back with the still.
                    if (showLive)
                    {
                        _stretchBeforeLive = pst.StretchMode;
                        if (liveSource is { IsPreStretched: true })
                        {
                            pst.StretchMode = StretchMode.None;
                        }
                    }
                    else if (_stretchBeforeLive is { } before)
                    {
                        pst.StretchMode = before;
                        _stretchBeforeLive = null;
                    }
                }
                _showingLive = showLive;
                Image? latestImage = null;
                int? latestOta = null;
                if (selectedIdx >= 0 && selectedIdx < images.Length)
                {
                    latestImage = images[selectedIdx];
                    latestOta = selectedIdx;
                }
                else
                {
                    // Auto: show first available
                    for (var i = 0; i < images.Length; i++)
                    {
                        if (images[i] is { } img)
                        {
                            latestImage = img;
                            latestOta = i;
                            break;
                        }
                    }
                }

                // Normalise + (unless frozen) re-scan stats into the live source, then flag a re-upload. A
                // frame its owner already gave back is refused and NOT marked shown, so _displayedImage
                // stays the frame whose pixels are on screen and the solve binding below cannot attach a
                // WCS to an exposure nobody saw; asking again next frame costs one failed lease.
                if (latestImage is not null && !ReferenceEquals(latestImage, _displayedImage)
                    && _previewSource.AcceptFrame(latestImage, pst.FreezeStretchStats))
                {
                    _displayedImage = latestImage;
                    _displayedOta = latestOta;
                    pst.NeedsTextureUpdate = true;
                    // A fresh frame invalidates any prior solve until the user requests a new plate solve:
                    // AcceptFrame dropped the previous frame's findings. Without that, the grid would be
                    // drawn over a frame the WCS doesn't actually describe.
                }

                // Bind the live preview's plate-solve result whenever the displayed frame is the one that
                // produced it. The signal handler stores the solve into LiveSessionState; we record it in the
                // live source's findings, which the GLSL grid, its labels and the WcsAnnotation paths read
                // for any source. Only when it changes: this runs every frame, and a record per frame is
                // garbage for nothing.
                if (state.PreviewPlateSolveResult?.Solution is { } solveWcs
                    && _displayedImage is not null
                    && ReferenceEquals(_displayedImage, latestImage)
                    && !Nullable.Equals(_previewSource.Findings.Wcs, solveWcs))
                {
                    _previewSource.Findings = _previewSource.Findings with { Wcs = solveWcs };
                }

                // The Solve button reads as solving while the node solves the frame on show.
                pst.IsPlateSolving = !showLive && _displayedOta is { } shownOta && IsPreviewSolving(state, shownOta);

                // The viewer arranges its own toolbar, picture and status line within this rect, and projects over
                // the full surface. With more than one OTA, the picker row above it says whose frame it is.
                _viewerImageRect = pictureRect;

                viewer.SetSurfaceSize((uint)Renderer.Width, (uint)Renderer.Height);
                viewer.SetContentRegion(pictureRect);
                // The texture upload NeedsTextureUpdate asks for happens inside Render's PrepareFrame,
                // before anything in the frame samples the channel views; see the remarks there.
                viewer.Render(liveSource ?? _previewSource, pst);
                // Its toolbar registers on the viewer itself, so the router has to be told it is here.
                _children.Add(viewer);
            }
            else if (pictureRect.Width > 0)
            {
                var placeholderText = state.IsRunning && state.Phase is SessionPhase.Observing
                    ? "Waiting for first frame\u2026"
                    : !state.IsRunning
                        ? "\u2190 Take a preview exposure"
                        : "";
                // Whole or not at all: what is left between the panels can be narrower than the sentence.
                RenderLayout(
                    Layout.Builder.HStack(
                            Layout.Builder.Text(placeholderText, BaseFontSize, DimText, TextAlign.Center, TextAlign.Center).Stretch().CollapseBelow(LeastRightPanelW))
                        .Bg(GraphBg),
                    pictureRect);
            }

            // Left: per-OTA panels (paints over viewer overflow on the left)
            if (PartOf(frame, TelescopesPart) is { Width: > 0 } otaRect)
            {
                RenderOTAPanels(state, otaRect, fs, pad, rowH, timeProvider);
            }

            // Right: exposure log (paints over viewer overflow on the right)
            if (PartOf(frame, RightPart) is { Width: > 0 } rightRect)
            {
                RenderExposureLog(state, rightRect, fs, pad, rowH);
            }

            // The OTA picker over the preview, with more than one OTA (after panels). The viewer's toolbar is its own.
            if (PartOf(frame, PickerPart) is { Width: > 100 } pickerRect)
            {
                RenderOtaPicker(_previewState, pickerRect, fs);
            }

            // Mode dropdown overlay -- rendered LAST so its hit regions win paint-order
            // hit testing. Backdrop closes on click-outside. Width and anchor are set
            // by the trigger inside RenderTopStrip.
            if (state.ModeDropdown.IsOpen)
            {
                RenderModeMenu(state.ModeDropdown, fs);
            }

            // Session-driven user prompt (e.g. "switch on the manual panel") -- topmost overlay so its
            // buttons win paint-order hit testing over everything below.
            if (state.PendingPrompt is { } pendingPrompt)
            {
                RenderSessionPrompt(contentRect, pendingPrompt);
            }

            // A request for control of this computer's rig is the app's too (P6b): over a run's prompt, under the quit's.
            if (state.ControlRequest is { } controlRequest)
            {
                RenderControlRequest(contentRect, controlRequest);
            }

            // The quit's question is the app's, not the run's: over everything, a prompt included.
            if (state.QuitDialog is { } quit)
            {
                RenderQuitDialog(contentRect, quit);
            }
        }

        /// <summary>
        /// The tab's frame: its strips, and between them the telescopes' panels, the picture (under its picker, with <paramref name="hasPicker"/>) and the right
        /// panel. The picture has what the panels leave. Where there is no room for both of those, the one with the buttons keeps its width and the other
        /// gives way: narrower first, and left out once nothing on it could be read. (Each kept its own width in every window, and the right panel was
        /// painted over the telescopes': a second telescope's readouts, or the preview's buttons.)
        /// </summary>
        private static Layout.Node Frame(LiveSessionState state, bool hasPicker)
        {
            var topStrip = Layout.Builder.Fill(key: TopStripPart).RowH(BaseTopStripHeight);
            if (state.Mode == LiveSessionMode.Planetary)
            {
                return Layout.Builder.VStack(topStrip, Layout.Builder.Fill(key: PlanetaryPart).Stretch());
            }

            var picture = Layout.Builder.Fill(key: PicturePart).Stretch();
            if (hasPicker)
            {
                picture = Layout.Builder.VStack(Layout.Builder.Fill(key: PickerPart).RowH(BaseRowHeight), picture).Stretch();
            }

            // Each panel is as wide as what it says of itself, which a stack serves before the picture.
            var whole = state.OtaCount * BaseOtaPanelW;
            var least = state.IsRunning ? state.OtaCount * LeastRunningOtaPanelW : whole;
            var telescopes = Layout.Builder.Fill(minWidth: whole, key: TelescopesPart).HStar();
            var right = Layout.Builder.Fill(minWidth: BaseRightPanelW, key: RightPart).WStarUpToContent().HStar();
            var rightHasTheButtons = state.Mode is LiveSessionMode.Flats || (state.Mode is LiveSessionMode.PolarAlign && !state.IsRunning);
            var middle = rightHasTheButtons
                ? Layout.Builder.HStack(Layout.Builder.HStack(telescopes.WStarUpToContent().CollapseBelow(least), picture).Stretch(), right)
                : Layout.Builder.HStack(telescopes.WStarUpToContent(min: least), picture, right.CollapseBelow(LeastRightPanelW));

            return Layout.Builder.VStack(
                topStrip,
                Layout.Builder.Fill(key: TimelinePart).RowH(BaseTimelineHeight),
                middle.Stretch(),
                Layout.Builder.Fill(key: BottomStripPart).RowH(BaseBotStripHeight));
        }

        /// <summary>Where a part of the <see cref="Frame"/> stands; empty where it gave way.</summary>
        private static RectF32 PartOf(ImmutableArray<Layout.ArrangedNode<float>> frame, string part)
        {
            foreach (var (node, bounds) in frame)
            {
                if (node is Layout.Node.Leaf { Content: Layout.Content.Fill fill } && fill.Key == part)
                {
                    return new RectF32(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                }
            }
            return default;
        }

        /// <summary>
        /// The mode menu, declared. Both call sites went through <c>RenderDropdownMenu</c> with the same
        /// four colours spelled out twice; the node owns the backdrop, the Escape claim and the z-order,
        /// so neither site has to be "rendered last" any more.
        /// </summary>
        /// <remarks>
        /// <c>maxHeight</c> is the space between the anchor and the bottom of the window, which is what
        /// the rendered form worked out internally and what makes a long list scroll rather than run off
        /// the edge. A Builder call has no viewport, so the caller states it.
        /// </remarks>
        private void RenderModeMenu<T>(DropdownMenuState<T> menu, float fontSize)
        {
            var viewport = new RectF32(0f, 0f, Renderer.Width, Renderer.Height);
            var anchor = new RectF32(menu.AnchorX, menu.AnchorY, menu.AnchorWidth, 0f);
            RenderLayout(
                Layout.Builder.Dropdown(anchor, menu,
                    fontSize: fontSize,
                    textColor: BodyText,
                    background: GuiTheme.Palette.HeaderBg,
                    highlight: GuiTheme.Palette.Selection,
                    maxHeight: MathF.Max(fontSize, viewport.Size.Y - menu.AnchorY)),
                viewport,
                // The font size and the anchor are device pixels (the mode pill's arranged rect), so the
                // tree is too. The default context would scale it as design units and square the DPI.
                scale: DesignScale.One);
        }

    }
}
