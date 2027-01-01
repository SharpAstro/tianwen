// TODO high priority: cached offscreen framebuffer for partial UI redraws
//
// Problem: every mouse move that changes the status bar pixel readout triggers a full
// Vulkan render pass (image quad + stretch shader + histogram + stars + toolbar + status bar).
// Even with the pixel-change gate and 30fps throttle, GPU usage spikes to 15-25% on mouse hover.
//
// Solution: two-layer rendering with a cached offscreen framebuffer.
//
// Layer 1: Image content (expensive, rarely changes):
//   Render image quad + stretch shader + star overlay + WCS grid + histogram
//   into a VkImage offscreen framebuffer. Only re-render when:
//   - New image loaded (NeedsTextureUpdate)
//   - Stretch parameters changed (mode, shadows, midtones, highlights, boost, HDR)
//   - Zoom changed, or a pan left the cached margin (constraint 3 below)
//   - Star overlay toggled
//   - WCS grid toggled
//   - Channel view changed
//
// Layer 2: UI chrome (cheap, changes on mouse move):
//   Each frame: blit cached Layer 1 framebuffer → render toolbar, status bar,
//   file list, info panel on top. This is just text quads; very cheap.
//
// THREE CONSTRAINTS, each already paid for elsewhere. Read them before writing the code.
//
// 1. The cache render MUST ride the frame: no extra submit, no extra fence, no wait, and never a
//    barrier against an image this process does not currently own. That last one is exactly the
//    inspector screenshot mistake (SdlVulkan.Renderer 57eceb8) -- ReadbackSwapchainRgba ran after
//    vkQueuePresentKHR and transitioned the presented image without re-acquiring it, which the
//    Khronos layer reports as a WRITE_AFTER_PRESENT hazard and which entitles the driver to park the
//    whole queue, making it the leading candidate for the Adreno stuck-fence wedge. Note this is NOT
//    a new upstream feature: VulkanContext.ThumbnailCapture.cs is already a secondary render target
//    on the LIVE device, opened on the frame's own command buffer from the OnPreRenderPass hook,
//    with the projection redirected and the pre-baked pipelines binding unchanged (its render pass
//    keeps the swapchain's attachment formats, sample count and subpass refs). The cached layer is
//    that class with three changes: finalLayout ShaderReadOnlyOptimal rather than TransferSrcOptimal,
//    no readback buffer and no copy, and it persists across frames instead of being consumed once.
//
// 2. ONE TARGET PER FRAME-IN-FLIGHT, never one shared target. Re-rendering a shared cache writes an
//    image the previous submitted frame is still sampling -- the hazard VkFontAtlas.Grow guards with
//    a drain, and which "the Adreno X1-85 punishes by failing the next vkQueueSubmit". Draining per
//    dirty frame is not the answer here: during a zoom drag EVERY frame is dirty, so the stall would
//    land on the hot path. With MaxFramesInFlight targets a content change marks all of them dirty
//    and each re-renders on its next turn, so a change costs 2 image renders and then nothing, and a
//    continuous zoom is never worse than today.
//
// 3. The cache is IMAGE-space with a margin, not pane-space, or panning gains nothing -- a pane-sized
//    cache invalidates on every pan, which is a case this exists to fix. Allocate pane + margin once
//    at capacity and never resize on the render thread (ThumbnailCapture holds the same discipline:
//    "fixed allocated capacity, never resized on the render thread"); re-allocate only on window
//    resize, which already drains. A pan inside the margin is then a blit at an offset and a pan
//    beyond it re-renders. At 1.5x linear margin on a 1920x1080 pane that is 18.7 MB per slot, 37 MB
//    for two.
//
// Expected impact: mouse-hover GPU usage drops from ~20% to <2% (just text rendering).
// The full image render only runs on actual content changes (~1-5 fps during interaction).
// Ablation on a solved frame, 1:1 and maximized: 2.94 ms baseline, 4.22 ms with the A/B split,
// 4.97 ms with Calibrate + NeutBg -- so the shader, not the chrome, is what a redraw costs.
//
// Files to change:
//   - SdlVulkan.Renderer: a sampleable variant of ThumbnailCapture (finalLayout, no readback). The
//     bounded-drain half is DONE (7.25.2661): TryWaitAllFramesIdle is public, and it is the form a
//     consumer owning GPU images should call to honour the rule in constraint 2 -- NOT
//     TryWaitPriorFramesIdle, which skips the current frame's fence by design and is therefore wrong
//     for a destroy that runs between frames (SharpAstro/tianwen#197)
//   - TianWen.UI.Shared/VkFitsImagePipeline.cs: offscreen framebuffer management
//   - TianWen.UI.Shared/VkImageRenderer.cs: split RenderImageQuad into cached/blit paths
//   - TianWen.UI.Abstractions/ImageRendererBase.cs: add ImageContentDirty flag logic
//   - TianWen.UI.Abstractions/ViewerState.cs: add ImageContentDirty state (a per-slot dirty mask,
//     not one bool, per constraint 2)

using System;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions.Overlays;
using TianWen.Lib;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Renderer-agnostic base class for the FITS image viewer widget.
    /// Contains all layout, toolbar, file list, info panel, status bar, grid labels,
    /// star overlay, object overlay, histogram chrome, keyboard and mouse wheel handling.
    /// Subclasses implement 6 abstract methods for the GPU-specific rendering.
    /// </summary>
    public abstract partial class ImageRendererBase<TSurface>(Renderer<TSurface> renderer) : CompositeWidget<TSurface>(renderer)
    {
        /// <summary>Reference to the viewer state from the last Render call.</summary>
        private ViewerState? _state;

        /// <summary>Reference to the document from the last Render call.</summary>
        private AstroImageDocument? _document;

        // The source being previewed. For a still image this is the same object as _document
        // (AstroImageDocument implements IPreviewSource); for a SER it is a SerPreviewSource and
        // _document is null (still-only features inactive). The display path reads _source; the
        // still-only features (plate solve / stars / colour cal / info panel) read _document.
        private IPreviewSource? _source;

        /// <summary>Width of the viewport in pixels.</summary>
        protected uint Width { get; set; }

        /// <summary>Height of the viewport in pixels.</summary>
        protected uint Height { get; set; }

        /// <summary>Width of the loaded image in pixels.</summary>
        protected int ImageWidth { get; set; }

        /// <summary>Height of the loaded image in pixels.</summary>
        protected int ImageHeight { get; set; }

        /// <summary>Number of channel textures currently uploaded (1 = mono/single channel, 3 = RGB).</summary>
        public int ChannelTextureCount { get; set; }

        /// <summary>Image source mode for the GPU shader (processed channels, raw mono, or raw Bayer).</summary>
        public int ImageSourceMode { get; set; }

        /// <summary>Bayer pattern X offset (0 or 1).</summary>
        public int BayerOffsetX { get; set; }

        /// <summary>Bayer pattern Y offset (0 or 1).</summary>
        public int BayerOffsetY { get; set; }

        /// <summary>In-shader Bayer demosaic for the RawBayer path (see <see cref="GpuDebayerMode"/> for
        /// the full mode list). Derived from <see cref="ViewerState.DebayerAlgorithm"/> and refreshed in
        /// <see cref="UploadDocumentTextures"/>; the initial value is what the default resolves to for a
        /// still CFA frame, so the first frame after an upload is not a different demosaic from every
        /// frame after it.
        ///
        /// <para>Resolved rather than taken raw: the default is
        /// <see cref="DebayerAlgorithm.Auto"/>, which has no shader mode, and this is a field
        /// initialiser -- it runs in the constructor of every viewer, before any frame exists to resolve
        /// against. A still CFA mosaic is the right assumption because it is the only shape this value
        /// is ever read for, and an upload overwrites it before anything is drawn.</para></summary>
        public int RawBayerDebayerMode { get; set; } = GpuDebayerMode(
            ViewerActions.DefaultDebayerAlgorithm.ResolveAuto(
                isBayerMosaic: true, isColour: false, isVideoStream: false));

        /// <summary>Maps a <see cref="DebayerAlgorithm"/> to the GPU live-demosaic mode written into
        /// <c>stretchBlend.z</c> for the RawBayer shader path: <c>0</c> = bilinear colour, <c>1</c> = MHC colour,
        /// <c>2</c> = raw mosaic (no demosaic, grey CFA pattern), <c>3</c> = monochrome, <c>4</c> = VNG colour.
        ///
        /// <para>Every algorithm the selector offers (<see cref="ViewerActions.DebayerAlgorithms"/>) has its
        /// own shader branch, each a transcription of the CPU implementation of the same name, so the screen
        /// and a Save agree by construction rather than by resemblance.</para>
        ///
        /// <para><see cref="DebayerAlgorithm.AHD"/> is the exception and is why it is not in the selector:
        /// the shader has no AHD, so it answers MHC here. That mapping stays for a state persisted before
        /// AHD was withdrawn -- such a viewer keeps looking exactly as it did -- but it is the one entry
        /// where the display and a Save disagree.</para></summary>
        public static int GpuDebayerMode(DebayerAlgorithm algorithm) => algorithm switch
        {
            DebayerAlgorithm.None => 2,         // raw mosaic, no demosaic
            DebayerAlgorithm.BilinearMono => 3, // monochrome
            DebayerAlgorithm.VNG => 4,          // VNG colour
            DebayerAlgorithm.MHCHeld => 5,      // MHC colour, held between its neighbours
            // Auto is a UI intent with no shader branch, and reaching here means a producer forgot to
            // call ResolveAuto. Throwing rather than falling through to MHC on purpose: silently
            // rendering as MHC is the exact failure this whole area exists to prevent, and it would
            // look like a working viewer that ignores three quarters of the rule.
            DebayerAlgorithm.Auto => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm,
                "DebayerAlgorithm.Auto must be resolved via ResolveAuto before the shader mode is asked."),
            _ => 1,                             // MHC colour (AHD, no longer selectable, falls back to MHC)
        };

        // DPI scale is the inherited PixelWidgetBase.DpiScale -- set by the host (SDL DisplayScale) at
        // startup + resize; layout helpers and the ~16 derived px properties below all read it.

        /// <summary>
        /// Lazy-initialized celestial object database used for object overlays.
        /// </summary>
        public DotNext.Threading.AsyncLazy<ICelestialObjectDB>? CelestialObjectDB { get; set; }

        /// <summary>
        /// The object catalog if it has finished loading AND loaded successfully; null otherwise.
        /// <b>The only safe way to read <see cref="CelestialObjectDB"/> from a draw path.</b>
        /// </summary>
        /// <remarks>
        /// <para><c>AsyncLazy&lt;T&gt;.Value</c> is <c>Result&lt;T&gt;?</c> -- null until the value is
        /// computed, so reading it never waits, which is what makes the catalog's ~500 ms build
        /// invisible: the frame draws without objects and they appear once it lands.</para>
        /// <para><b>But <c>Result&lt;T&gt;.Value</c> RETHROWS when the result is a failure</b>
        /// ("Extracts the actual result. Exception: this result is not successful"), and three draw
        /// paths reached for it directly -- the frame's object overlay, the context menu's
        /// nearest-object lookup, and the sky map's catalog hand-off. A catalog that failed to load is
        /// an anticipated state, not a theoretical one: the warm path has an <c>onError</c> that puts
        /// the reason in the status bar. Before this, that same failure would have been rethrown from
        /// every subsequent frame instead. <c>TryGet</c> is the accessor that asks without throwing.</para>
        /// </remarks>
        protected ICelestialObjectDB? LoadedCatalog
            => CelestialObjectDB?.Value is { } result && result.TryGet(out var db) ? db : null;

        /// <summary>The viewer state the last render pass was given, for a backend that needs it
        /// outside the render call it was handed to.</summary>
        protected ViewerState? CurrentViewerState => _state;

        /// <summary>The preview source the last render pass was given, for the same reason.</summary>
        protected IPreviewSource? CurrentPreviewSource => _source;

        /// <summary>Whether this frame has already asked the catalog to load, so the ladder's ask is
        /// one-shot rather than a task allocation per frame while it loads.</summary>
        private bool _catalogWarmRequested;

        /// <summary>
        /// Starts the object-catalog load when a context rung needs it and it is not loaded. Cheap and
        /// idempotent; the load itself is off-thread and the overlays appear when it lands.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Asked once per FRAME rather than from the key, the click and the wheel that each move the
        /// ladder, because those are three call sites for one rule and the fourth (a state restored
        /// with the rung already up) has no press to hang off at all. The state is the question; the
        /// render pass is where it is asked.
        /// </para>
        /// <para>
        /// It lives here rather than in <see cref="ViewerActions"/> because the database handle does:
        /// that class is pure over <see cref="ViewerState"/>. Before this, the Objects button was
        /// DISABLED until something else warmed the catalog, so a frame carrying its own WCS -- rather
        /// than one solved here, which warms it on the way past -- could never reach the overlays.
        /// </para>
        /// </remarks>
        private void WarmCatalogIfContextNeedsIt(ViewerState state)
        {
            if (_catalogWarmRequested
                || state.OverlayLevel < ViewerOverlayLevel.Objects
                || CelestialObjectDB is not { IsValueCreated: false } lazy)
            {
                return;
            }

            _catalogWarmRequested = true;
            RunGuarded(async ct =>
            {
                await lazy.WithCancellation(ct).ConfigureAwait(false);
                // The frame that asked is long gone by the time a cold catalog lands (~500 ms), and
                // nothing else is redrawing while the user waits for it.
                state.NeedsRedraw = true;
            },
            "Object catalog load",
            onError: ex => state.StatusMessage = $"Catalog unavailable: {TianWen.Lib.StatusText.FromException(ex)}");
        }

        /// <summary>
        /// Runs background work under the host's tracker when it set one, and standalone when it did
        /// not -- guarded and logged either way, so the two paths differ only in whether shutdown
        /// drains it.
        /// </summary>
        private void RunGuarded(Func<CancellationToken, Task> work, string label,
            Action<Exception> onError, Action? onFinally = null)
        {
            var logger = Logger ?? NullLogger.Instance;
            if (Tracker is { } tracker)
            {
                tracker.RunGuarded(work, AppToken, logger, label, onError: onError, onFinally: onFinally);
            }
            else
            {
                _ = BackgroundTaskTracker.RunGuardedAsync(work, AppToken, logger, label,
                    onError: onError, onFinally: onFinally);
            }
        }

        /// <summary>
        /// Caller-driven sky-position annotations rendered through the active WCS.
        /// Defaults to <see cref="WcsAnnotation.Empty"/>; consumers (polar-alignment
        /// mode, mosaic composer, plate-solve verification, etc.) push annotations
        /// in to overlay markers + rings on the live frame. Reset to
        /// <see cref="WcsAnnotation.Empty"/> when the consumer is done.
        /// </summary>
        public WcsAnnotation Annotation { get; set; } = WcsAnnotation.Empty;

        /// <summary>
        /// What is known about the frame on show beyond its pixels, from its SOURCE whatever kind it is: the WCS
        /// the grid, the selection, the overlays, the sky and <see cref="Annotation"/> project through, and the
        /// stars the overlay draws. It replaced an override a host set for a live frame, which a still image
        /// ignored, so two places said where a frame was (step 2 of P1, docs/plans/live-session-preview.md).
        /// </summary>
        private FrameFindings Findings => _source?.Findings ?? FrameFindings.None;

        // -----------------------------------------------------------------------
        // Base layout constants (at 1x scale)
        // -----------------------------------------------------------------------

        private const float BaseInfoPanelWidth = 300f;
        private const float BaseStatusBarHeight = 24f;
        private const float BaseToolbarHeight = 40f;
        private const float BaseFileListWidth = 300f;
        protected const float BaseFontSize = 18f;
        private const float BaseToolbarFontSize = 18f;
        private const float BasePanelPadding = 6f;
        private const float BaseButtonPaddingH = 12f;
        private const float BaseButtonSpacing = 4f;
        private const float BaseButtonGroupSpacing = 14f;

        // SER transport bar: a thin strip at the bottom of the image pane (shown only for a sequence).
        private const float BaseTransportHeight = 34f;

        // Histogram constants
        private const float BaseHistogramWidth = 256f;
        private const float BaseHistogramHeight = 128f;
        private const float BaseHistogramMargin = 8f;

        // Scaled accessors
        private float InfoPanelWidth => BaseInfoPanelWidth * DpiScale;
        private float StatusBarHeight => BaseStatusBarHeight * DpiScale;
        /// <summary>Height of ONE toolbar row. The band is this times the rows the run needed.</summary>
        private float ToolbarRowHeight => BaseToolbarHeight * DpiScale;
        // The band as it actually stands this frame, so every consumer of it (the histogram's
        // pre-arrangement fallback, GetImageAreaSize, the public ScaledToolbarHeight the GPU grid reads)
        // follows a wrap instead of assuming one row.
        private float ToolbarHeight => ToolbarRowHeight * _toolbarRows;
        private float TransportHeight => BaseTransportHeight * DpiScale;
        // Honor the user-resizable width when state is bound; fall back to the
        // historical 300px constant when state hasn't been attached yet (e.g.
        // during initial layout queries before Render(state) has run).
        // Once the layout has arranged the list, ITS width is the one source: a narrow window gives the list
        // less than the dragged width (FileListExtentThatLeavesTheInfoPanelItsWidth), and the painter must follow.
        private float FileListWidth =>
            _layout.FileList is { Width: > 0f } arranged
                ? arranged.Width
                : (_state is { } s ? s.FileListWidthBase : BaseFileListWidth) * DpiScale;

        private float FontSize => BaseFontSize * DpiScale;
        private float ToolbarFontSize => BaseToolbarFontSize * DpiScale;
        private float PanelPadding => BasePanelPadding * DpiScale;
        private float ButtonPaddingH => BaseButtonPaddingH * DpiScale;
        private float ButtonSpacing => BaseButtonSpacing * DpiScale;
        private float ButtonGroupSpacing => BaseButtonGroupSpacing * DpiScale;

        /// <summary>Scaled toolbar height in pixels.</summary>
        public float ScaledToolbarHeight => ToolbarHeight;

        /// <summary>Scaled status bar height in pixels.</summary>
        public float ScaledStatusBarHeight => StatusBarHeight;

        /// <summary>Scaled file list width in pixels.</summary>
        public float ScaledFileListWidth => FileListWidth;

        /// <summary>Scaled info panel width in pixels.</summary>
        public float ScaledInfoPanelWidth => InfoPanelWidth;

        // -----------------------------------------------------------------------
        // Local chrome colours
        //
        // The shared/role colours (toolbar strip, panel backgrounds, header text,
        // separators, file-selection highlight) live on ViewerTheme. These are the
        // per-widget *state* colours -- a button at rest, lit, on and off, the file
        // list's hover band, the resize handle, the slider's track. They are the
        // palette's too, read per paint: as fixed greys and blues they were dark
        // blocks on Light's strip, with file names at 1.6:1, and spent blue at Night.
        // Only what is drawn on the PICTURE has colours of its own (MapColors).
        // -----------------------------------------------------------------------

        /// <summary>A toolbar button that can be pressed: a step off the strip it stands on.</summary>
        private static RGBAColor32 ToolbarButtonBg => GuiTheme.Hover(ViewerTheme.ToolbarBg);

        /// <summary>The same under the pointer: a second step.</summary>
        private static RGBAColor32 ToolbarButtonHoverBg => GuiTheme.Hover(ToolbarButtonBg);

        /// <summary>A button that does nothing for this frame: half way back to the strip.</summary>
        private static RGBAColor32 ToolbarButtonDisabledBg => GuiTheme.Mix(ViewerTheme.ToolbarBg, ToolbarButtonBg, 0.5f);

        /// <summary>
        /// The colours of what is drawn on the photo as on the sky atlas: the grid's labels, the objects' markers and names, the wash under the
        /// pointer and the star marks. The theme's in a window; a renderer whose picture is looked at elsewhere states its own.
        /// </summary>
        protected virtual SkyMapColors MapColors => SkyMapColors.Current;

        /// <summary>
        /// The idle fill of a choice: the palette's panel colour moved a step toward its ink, so a segment reads as a button on the
        /// panel it sits in, in Light and Night as in Dark (P36, #1345).
        /// </summary>
        private static RGBAColor32 ChoiceFill => GuiTheme.Hover(ViewerTheme.Palette.PanelBg);

        /// <summary>
        /// The style of the viewer's choice groups of MORE than four (the planetary filter's six) and the
        /// transport's Raw / Stack / Auto switch. A choice of four or fewer is a <see cref="PopoverChoice{T}"/>. Fills, text and hover
        /// all come from the palette, read per paint since the palette changes with the theme.
        /// </summary>
        /// <param name="scale">The pixels per design unit of a tree laid out in device pixels; 1 in a popover, whose tree is in design units.</param>
        private static Layout.ButtonGroupStyle PlanetaryChoiceStyle(float scale = 1f)
        {
            var palette = ViewerTheme.Palette;
            return GuiTheme.ChosenOr(new ControlLook(palette.Selection, palette.Selection, palette.BodyText))
                .InGroup(ChoiceFill, palette.BodyText, GuiTheme.Hover(ChoiceFill), scale);
        }

        /// <summary>
        /// A choice of four or fewer in a viewer popover: DSN-1's segmented control (<see cref="Layout.Builder.Segmented{T}(ReadOnlySpan{Layout.ButtonGroupOption{T}}, T, Action{T}?, UiTheme, ListCursor, string, string?, bool, float)"/>)
        /// in the viewer's theme, the chosen option a raised neutral pill, the segments sharing the row's width. The Enhance popover's
        /// backend, the planet, the telescope's design, the sharpening strength and the colour saturation, the tone popover's star
        /// stretch and colour look, and the background popover's neutralisation.
        /// </summary>
        /// <remarks>
        /// <b>No arrow keys.</b> Each option keeps its own hit (<c>PlanetSaturn</c>, <c>NeutraliseMean</c>...), which tests and
        /// inspector scripts press it by, and Segmented puts an option with a hit of its own off its arrow walk. So Left and Right
        /// step none of these, as they stepped none of the button groups before; the one cursor below is what Segmented asks for
        /// and is never moved.
        /// </remarks>
        /// <param name="listId">The control's declared list, one per control.</param>
        /// <param name="equalSegments">The segments share the row equally, for options whose words are of a length; false sizes each
        /// segment to its word and the track to them, for words of very different lengths (an equal share gives "Green pivot" less
        /// room than it needs while "Off" sits in empty space).</param>
        // Never inlined, or no program with the viewer in it publishes with native AOT (dotnet/runtime#139017): inlined, the compiler meets
        // ColourLook, the one class among the choices, only after its scan of the types is over. A release is all that would show it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Layout.Node PopoverChoice<T>(ReadOnlySpan<Layout.ButtonGroupOption<T>> options, T selected, Action<T> onSelect, string listId,
            bool equalSegments = true)
        {
            var choice = Layout.Builder.Segmented(options, selected, onSelect, ViewerTheme.Theme, _popoverChoiceCursor, listId,
                lockedReason: null, fillTrack: equalSegments, BaseFontSize);
            return equalSegments ? choice.WStar() : choice;
        }

        /// <summary>The cursor every <see cref="PopoverChoice{T}"/> hands Segmented; never moved (no option is on the arrow walk).</summary>
        private readonly ListCursor _popoverChoiceCursor = new();
        // Shared chrome for every track slider (WB / wavelet / scrub) -- identical at all call sites; the
        // DrawTrackSlider control lives in DIR.Lib PixelWidgetBase and takes these two colours as a param:
        // the track that is not filled, and the handle, which is what a hand looks for.
        private static TrackSliderChrome TrackChrome => new TrackSliderChrome(ViewerTheme.Palette.SeparatorStrong, ViewerTheme.Palette.BodyText);

        /// <summary>
        /// The played part of a dial whose hue only sets its group apart (the Tone and the Background popover's, the wavelets'):
        /// <paramref name="byDay"/>, and at night the accent or the shade given, since the hues spend blue there and the words beside the
        /// dials name them. A channel's own hue (the white balance's) is not one of these.
        /// </summary>
        private static RGBAColor32 DialFill(RGBAColor32 byDay, RGBAColor32? atNight = null)
            => GuiTheme.State is UiThemeState.Night ? atNight ?? ViewerTheme.Palette.Accent : byDay;

        // -----------------------------------------------------------------------
        // Abstract methods: GPU-specific rendering
        // -----------------------------------------------------------------------

        /// <summary>
        /// Renders the image quad with stretch uniforms, optional WCS grid, and viewport placement.
        /// </summary>
        /// <param name="rendition">How to display the frame. The split passes a DIFFERENT rendition
        /// per half, which is the whole point of it being a parameter rather than read from state.</param>
        /// <param name="slot">Which display-parameter slot the backend should read. The split's two
        /// draws share one command buffer, so they must not share a slot.</param>
        /// <param name="sampleBeforeChannels">Sample the retained pre-enhance pixels rather than the
        /// live ones. A backend with nothing retained must fall back to the live pixels.</param>
        protected abstract void RenderImageQuad(IPreviewSource? source, ViewerState state,
            in DisplayRendition rendition, WCS? wcs,
            float left, float top, float right, float bottom, uint projW, uint projH,
            RenditionSlot slot, bool sampleBeforeChannels);

        /// <summary>
        /// Renders the histogram quad with the given stretch uniforms.
        /// </summary>
        protected abstract void RenderHistogramQuad(StretchUniforms stretch,
            HistogramDisplay histogram, ViewerState state,
            float left, float top, float right, float bottom, uint projW, uint projH);

        /// <summary>
        /// Fills an ellipse at a screen position: the hover wash's one primitive. Virtual with a
        /// default on the abstraction's affine fill (DIR.Lib 10.4), which every backend implements
        /// natively, so a host overrides it only to observe it.
        /// </summary>
        protected virtual void FillEllipseOverlay(float cx, float cy, float semiMajor, float semiMinor,
            float rotationRad, RGBAColor32 color)
        {
            var (u, v) = OverlayEngine.EllipseAxes(semiMajor, semiMinor, rotationRad);
            Renderer.FillEllipse((cx, cy), u, v, color);
        }

        /// <summary>
        /// Draws an ellipse overlay (outline or filled) at the given screen position.
        /// </summary>
        protected abstract void DrawEllipseOverlay(float cx, float cy,
            float semiMajor, float semiMinor, float angleRad, RGBAColor32 color, float thickness);

        /// <summary>
        /// Draws a cross marker at the given screen position.
        /// </summary>
        protected abstract void DrawCrossOverlay(float cx, float cy, float armLength, RGBAColor32 color);

        /// <summary>
        /// Draws a straight line between two screen positions. Used by the
        /// polar-alignment overlay's correction-direction arrow shaft (the
        /// arrowhead is composed from two additional line segments).
        /// </summary>
        protected abstract void DrawLineOverlay(float x0, float y0, float x1, float y1, RGBAColor32 color, float thickness);

        /// <summary>
        /// Called when the viewport is resized.
        /// </summary>
        protected abstract void OnResize(uint width, uint height);

        /// <summary>
        /// Uploads image texture data for the given channel.
        /// </summary>
        public abstract void UploadImageTexture(ReadOnlySpan<float> data, int channel,
            int imageWidth, int imageHeight);

        /// <summary>
        /// Uploads 8-bit image texture data for the given channel, as UNORM texels that sample to the
        /// same [0,1] the float path uploads. False means this backend has no 8-bit path, and the
        /// caller uploads the widened floats instead.
        /// </summary>
        /// <remarks>
        /// <para><b>The override IS the capability declaration.</b> That is why no companion
        /// "supports 8-bit textures" flag exists to consult: a flag beside this method would state one
        /// fact twice and let a backend advertise a texel format it never implemented, a disagreement
        /// only a runtime throw could then catch. Here the sole way to claim 8-bit uploads is to
        /// perform one, so there is nothing to disagree with, and a further format later costs ONE
        /// member rather than two.</para>
        /// <para>A backend that declines must upload NOTHING, because the caller goes on to fill the
        /// same channel slot from the floats. Declining is always safe: the float plane draws the same
        /// picture, and for every source except a retained 8-bit raster it is the only one there is.</para>
        /// </remarks>
        protected virtual bool TryUploadImageTexture(ReadOnlySpan<byte> data, int channel,
            int imageWidth, int imageHeight) => false;

        /// <summary>
        /// Lets a backend free per-channel device storage that the view just uploaded no longer
        /// samples. <paramref name="liveSlotCount"/> is the number of texture SLOTS the pass populated.
        /// </summary>
        /// <remarks>
        /// <para>A no-op default is right here, unlike the 8-bit upload above: a backend with no
        /// per-channel device storage genuinely has nothing to release, so silence is the correct answer
        /// rather than a missing implementation.</para>
        /// <para><b>Populated slots is NOT <see cref="ChannelTextureCount"/>.</b> That uniform is the
        /// shader's output arity -- raw Bayer sets it to 3 while uploading a single mosaic texture that
        /// the shader demosaics. Passing it would keep two stale full-size textures alive on exactly the
        /// path that needs one; passing too few would free one the shader samples.</para>
        /// </remarks>
        protected virtual void ReleaseUnusedChannelTextures(int liveSlotCount) { }

        /// <summary>
        /// Uploads one channel of a star split's LINEAR stars plate, which the render stretches by the stars' own curve
        /// (<see cref="ViewerState.StarStretch"/>, a uniform) and screens over the stretched starless picture
        /// (<see cref="StarScreenActive"/>). A backend with no star plate
        /// storage ignores it, and then shows the starless picture alone.
        /// </summary>
        protected virtual void UploadStarTexture(ReadOnlySpan<float> data, int channel, int imageWidth, int imageHeight) { }

        /// <summary>Frees the star split's plate, for a frame that has none.</summary>
        protected virtual void ReleaseStarTextures() { }

        /// <summary>
        /// Whether the frame on show is a star split (<see cref="AstroImageDocument.StarSplit"/>): its starless plate is the
        /// picture every display lever acts on, and its stretched stars are screened over the result, as the CLI's
        /// <c>--dual-stretch</c> composes them. One curve over the recombined stars lifted the wings of every star with the
        /// faint signal: the blue rings round the enhanced Sculptor master's bright stars.
        /// </summary>
        public bool StarScreenActive { get; private set; }

        /// <summary>
        /// Uploads histogram data from a preview source. Called once per image load (or sequence open).
        /// </summary>
        public abstract void UploadHistogramData(IPreviewSource source);

        /// <summary>
        /// Returns the histogram display, or null if not yet initialized.
        /// </summary>
        protected abstract HistogramDisplay? GetHistogramDisplay();

        /// <summary>
        /// Whether to skip caching the before pixels because memory is short. The cache is worth ~100 MB
        /// of device memory on a large frame, and on a shared-memory (UMA) box that is the same pool the
        /// image decode competes for -- so the point is to avoid BEING the reason the machine runs out.
        /// </summary>
        /// <param name="bytes">Estimated size of the retention, so the question can be "would THIS push
        /// us over" rather than "are we near the line already".</param>
        /// <remarks>
        /// <para>Overridable because the default reads machine-global state that moves underneath it: two
        /// runs of the same action minutes apart legitimately answer differently, which is untestable and,
        /// worse, unexplainable to a user. A test pins it.</para>
        /// <para>Two things the obvious spelling gets wrong, both found by testing rather than by reading:
        /// <see cref="GC.GetGCMemoryInfo()"/> returns ZEROES until the first collection, so a
        /// freshly-started process reads 0 bytes of load against a real threshold and concludes there is
        /// room whatever the truth; and comparing the CURRENT load against the threshold refuses a 100 MB
        /// cache on a box with 1.4 GiB of headroom, because it answers a question nobody asked.</para>
        /// <para>It stays a pre-check, never a prediction. The authoritative answer is the allocation
        /// attempt, which the backend catches and falls back from.</para>
        /// </remarks>
        protected virtual bool ShouldSkipBeforePixelCache(long bytes)
        {
            var info = GC.GetGCMemoryInfo();
            if (info.MemoryLoadBytes <= 0 || info.HighMemoryLoadThresholdBytes <= 0)
            {
                // No reading yet -- which is NOT the same as "plenty of room". Defer to the allocation.
                return false;
            }

            return info.MemoryLoadBytes + bytes >= info.HighMemoryLoadThresholdBytes;
        }

        // What retaining the current channel textures would cost, from the geometry already uploaded.
        private long EstimatedBeforePixelBytes =>
            (long)ImageWidth * ImageHeight * Math.Max(1, ChannelTextureCount) * sizeof(float);

        /// <summary>
        /// Whether pre-enhance pixels are currently retained for the split's left half.
        /// </summary>
        /// <remarks>
        /// Virtual with a no-op default rather than abstract: a backend without a before slot (an
        /// offline raster renderer hosting this chrome for a layout test) is still a legitimate host,
        /// and the split degrades to unavailable on its own. Nothing here is a shim -- a backend that
        /// answers false is answering correctly.
        /// </remarks>
        public virtual bool HasBeforeImageTextures => false;

        /// <summary>The clip the A/B comparison (left) half was last drawn under. A read-back for tests:
        /// the clip is where each split mode's rule actually lands, and it cannot be observed from the
        /// pixels of a stub renderer.</summary>
        internal RectF32 LastComparisonHalfClip { get; private set; }

        /// <summary>The clip the A/B live (right) half was last drawn under. See
        /// <see cref="LastComparisonHalfClip"/>.</summary>
        internal RectF32 LastLiveHalfClip { get; private set; }

        /// <summary>
        /// Size of the retained "before" textures, or (0, 0) when the backend has none. Zero means "the
        /// same frame as the live image", which is what every comparison was until an enhance could bake
        /// a crop in and leave the two halves showing different frames.
        /// </summary>
        public virtual (int Width, int Height) BeforeImageSize => (0, 0);

        /// <summary>Device memory held by the retained before pixels, in bytes; 0 when none.</summary>
        public virtual long BeforeImageTextureBytes => 0;

        /// <summary>
        /// Retains the current image textures as the split's before pixels, so the next upload leaves
        /// them intact. Returns false when the backend cannot or has nothing worth retaining.
        /// </summary>
        public virtual bool TryRetainImageTexturesAsBefore() => false;

        /// <summary>Frees any retained before pixels. Safe when none are held.</summary>
        public virtual void ReleaseBeforeImageTextures() { }

        /// <summary>
        /// Uploads one plane of an UNSHARPENED master into before slot <paramref name="slot"/>, replacing whatever the before slots
        /// held (#1883). The first upload of a set takes the slots over; the next of the same size overwrites in place. Called only
        /// from <see cref="PrepareFrame"/>, outside any recording, and never destroys what a frame in flight may sample. False when
        /// the backend has no before slots or the device could not take it; the split then has no left half and draws no divider.
        /// </summary>
        public virtual bool TryUploadBeforeImageChannel(ReadOnlySpan<float> data, int slot, int width, int height) => false;

        // The unsharpened master the before slots hold, by its source, generation and the channel view it was laid out for; null when they hold
        // something else (an enhance's retained pixels, or nothing).
        private (object Source, SplitCompare Kind, int Generation, ChannelView View)? _unsharpenedUploaded;
        private IUnsharpenedPreview? _wantedStack;
        private IRawFramePreview? _wantedRaw;
        private IPeerStackPreview? _wantedPeer;

        /// <summary>
        /// Keeps A | B's two planetary modes honest (#1883): tells the stack which second image is wanted (its unsharpened master, or the
        /// playhead's raw frame), drops the split when the view is no longer a stack, and puts that image into the before slots once per
        /// image, never on a dial move (a generation moves only when the image itself is rebuilt). Restates what the split needs to know
        /// of the source.
        /// </summary>
        private void SyncUnsharpenedCompare(IPreviewSource? source, ViewerState state)
        {
            var stack = source as IUnsharpenedPreview;
            var frames = source as IRawFramePreview;
            var peers = source as IPeerStackPreview;
            LastPlanetaryChoiceRect = default; // drawn again by this frame's paint, only while the split is on over a stack
            Split.OnStackView = stack is not null;
            Split.SharpeningOn = stack?.SharpeningOn ?? false;
            Split.RawAvailable = frames?.CanShowRaw ?? false;
            Split.PeerAvailable = peers?.PeerKnown ?? false;
            if (peers is not null)
            {
                (Split.OwnName, Split.PeerName) = (peers.OwnName, peers.PeerName);
            }

            if (stack is null && Split.IsOn && Split.Mode is SplitCompare.Unsharpened or SplitCompare.RawVsStack or SplitCompare.LiveVsFull)
            {
                Split.Toggle(hasBeforePixels: false); // on, so this turns it off: the view left the stack, as a stale before is dropped
            }

            var wantPlain = stack is not null && Split.IsOn && Split.Mode is SplitCompare.Unsharpened && stack.SharpeningOn;
            var wantRaw = frames is not null && Split.IsOn && Split.Mode is SplitCompare.RawVsStack && frames.CanShowRaw;
            // Wanted while compared, even before the other stack is built: the controller drives it (reads it from its file) only then.
            var wantPeer = peers is not null && Split.IsOn && Split.Mode is SplitCompare.LiveVsFull && peers.PeerKnown;
            // The stack last told it is wanted is told it no longer is when the view moves off it (the source is gone from here, not from
            // the controller's layers), so a view nobody compares keeps no second image.
            var wantedStack = wantPlain ? stack : null;
            if (!ReferenceEquals(_wantedStack, wantedStack))
            {
                _wantedStack?.WantUnsharpened(false);
                _wantedStack = wantedStack;
            }
            wantedStack?.WantUnsharpened(true);
            var wantedRaw = wantRaw ? frames : null;
            if (!ReferenceEquals(_wantedRaw, wantedRaw))
            {
                _wantedRaw?.WantRaw(false);
                _wantedRaw = wantedRaw;
            }
            wantedRaw?.WantRaw(true);
            var wantedPeer = wantPeer ? peers : null;
            if (!ReferenceEquals(_wantedPeer, wantedPeer))
            {
                _wantedPeer?.WantPeer(false);
                _wantedPeer = wantedPeer;
            }
            wantedPeer?.WantPeer(true);

            if (!wantPlain && !wantRaw && !wantPeer)
            {
                Split.ComparisonOffset = default;
                if (_unsharpenedUploaded is not null)
                {
                    _unsharpenedUploaded = null;
                    ReleaseBeforeImageTextures();
                }
                return;
            }

            var kind = wantPeer ? SplitCompare.LiveVsFull : wantRaw ? SplitCompare.RawVsStack : SplitCompare.Unsharpened;
            object? owner = wantPeer ? peers : wantRaw ? frames : stack;
            if (owner is null)
            {
                return;
            }

            var plainOrRaw = wantPeer ? peers?.Peer : wantRaw ? frames?.Raw : stack?.Unsharpened;
            var generation = wantPeer ? peers?.PeerGeneration ?? 0 : wantRaw ? frames?.RawGeneration ?? 0 : stack?.UnsharpenedGeneration ?? 0;
            if (plainOrRaw is not { Width: > 0, Height: > 0 } plain)
            {
                // Being built: the divider waits for it. Pixels of the OTHER comparison must not show under this one's labels meanwhile.
                if (_unsharpenedUploaded is { } held && (held.Kind != kind || !ReferenceEquals(held.Source, owner)))
                {
                    _unsharpenedUploaded = null;
                    ReleaseBeforeImageTextures();
                }
                return;
            }

            var key = (owner, kind, generation, state.ChannelView); // the source too: two sources count generations alike
            if (_unsharpenedUploaded == key && HasBeforeImageTextures)
            {
                return;
            }

            var bytes = (long)plain.Width * plain.Height * Math.Max(1, plain.ChannelCount) * sizeof(float);
            if (ShouldSkipBeforePixelCache(bytes) || !UploadUnsharpenedAsBefore(plain, state))
            {
                _unsharpenedUploaded = null;
                ReleaseBeforeImageTextures();
                state.StatusMessage = wantPeer
                    ? $"Not enough memory to hold the {peers?.PeerName} stack for A | B"
                    : wantRaw
                        ? "Not enough memory to hold the raw frame for A | B"
                        : "Not enough memory to hold the unsharpened master for A | B";
                return;
            }

            _unsharpenedUploaded = key;
            Split.ComparisonOffset = wantPeer && peers is not null ? peers.PeerOffset : wantRaw && frames is not null ? frames.RawOffset : default;
            state.NeedsRedraw = true;
        }

        // The planes land in the slots the live upload fills for this channel view: all three for a composite colour master, else slot 0
        // holds the one plane the view shows.
        private bool UploadUnsharpenedAsBefore(IPreviewSource plain, ViewerState state)
        {
            var (w, h) = (plain.Width, plain.Height);
            if (state.ChannelView is ChannelView.Composite && plain.ChannelCount >= 3)
            {
                for (var i = 0; i < 3; i++)
                {
                    if (!TryUploadBeforeImageChannel(plain.GetChannelData(i), i, w, h))
                    {
                        return false;
                    }
                }
                return true;
            }

            var channel = state.ChannelView.DisplayedSourceChannel(plain.ChannelCount) ?? 0;
            return TryUploadBeforeImageChannel(plain.GetChannelData(channel), 0, w, h);
        }

        // -----------------------------------------------------------------------
        // Public API
        // -----------------------------------------------------------------------

        /// <summary>
        /// Resizes the viewport. Delegates to <see cref="OnResize"/>.
        /// </summary>
        public void Resize(uint width, uint height)
        {
            Width = width;
            Height = height;
            OnResize(width, height);
        }

        /// <summary>
        /// Sets the surface dimensions used for GPU projection WITHOUT triggering <see cref="OnResize"/>. For
        /// an embedded host that shares the renderer's already-sized surface (the GUI live preview / guide cam),
        /// the projection must match the window but the GPU resources belong to the host, so they must not be
        /// re-created. Call each frame with the renderer's current size (no-op when unchanged).
        /// </summary>
        public void SetSurfaceSize(uint width, uint height)
        {
            if (width != Width || height != Height)
            {
                Width = width;
                Height = height;
            }
        }

        /// <summary>
        /// Returns the image area dimensions (excluding toolbar, sidebar, info panel, status bar).
        /// Derived from the single <see cref="ComputeLayout"/> pass so every consumer agrees with the
        /// arranged image-pane rect rather than recomputing the fileListW/panelW formula independently.
        /// </summary>
        public (float Width, float Height) GetImageAreaSize(ViewerState state)
        {
            if (_layout.ImageArea is { Width: > 0 } area)
            {
                return (area.Width, area.Height);
            }

            // Pre-first-frame fallback (no arrangement computed yet -- e.g. an early layout query).
            var fileListW = state.ShowFileList ? FileListWidth : 0;
            var panelW = state.ShowInfoPanel ? InfoPanelWidth : 0;
            var region = ContentRegion;
            return (region.Width - fileListW - panelW, region.Height - ToolbarHeight - StatusBarHeight);
        }

        /// <summary>
        /// Uploads per-channel R32f textures. Convenience alias for
        /// <see cref="UploadImageTexture(ReadOnlySpan{float}, int, int, int)"/>.
        /// </summary>
        public void UploadChannelTexture(ReadOnlySpan<float> data, int channel, int imageWidth, int imageHeight)
        {
            ImageWidth = imageWidth;
            ImageHeight = imageHeight;
            UploadImageTexture(data, channel, imageWidth, imageHeight);

            // Textures are the image shader's OTHER input, and the UBO byte comparison says
            // nothing about them. This is also the cached layer's one ordering hazard: a host
            // uploads textures from its render callback, which runs AFTER the pre-pass that built
            // the layer, so without this a frame that swapped document would blit a layer drawn
            // from the previous document's pixels. It belongs on the upload itself rather than on
            // UploadDocumentTextures because this is where the content actually changes -- a
            // caller reaching past that wrapper (the channel-view re-upload does) must invalidate
            // too, and here it cannot forget.
            InvalidateCachedImageLayer();
        }

        /// <summary>
        /// Uploads a channel as 8-bit UNORM texels, or returns false when this backend has no 8-bit
        /// path. Alias for <see cref="TryUploadImageTexture"/>.
        /// </summary>
        /// <remarks>
        /// The geometry is stamped only on success, so a decline leaves this widget exactly as it was
        /// and the float upload that follows is the first thing to touch it.
        /// </remarks>
        public bool TryUploadChannelTexture(ReadOnlySpan<byte> data, int channel, int imageWidth, int imageHeight)
        {
            if (!TryUploadImageTexture(data, channel, imageWidth, imageHeight))
            {
                return false;
            }

            ImageWidth = imageWidth;
            ImageHeight = imageHeight;
            InvalidateCachedImageLayer();   // same reason as the float overload above
            return true;
        }

        /// <summary>
        /// Uploads <paramref name="sourceChannel"/> from the document's RETAINED 8-bit samples if they
        /// are available, returning false to mean "caller should upload the floats instead".
        /// </summary>
        /// <remarks>
        /// <para>Where the saving comes from (D3' of <c>docs/plans/viewer-memory-footprint.md</c>): a
        /// float channel costs 4 B/px of device memory, an R8Unorm one costs 1. For a document whose
        /// source container WAS 8-bit this is lossless rather than a quality trade, because the float
        /// plane was widened FROM these very bytes (pinned by
        /// <c>SourceRasterRetentionTests.An8BitTiffKeepsSamplesThatExactlyReproduceTheFloatPlane</c>),
        /// so it also skips a re-quantise.</para>
        /// <para><b>Reaching the raster through the document is deliberate, and does not widen
        /// <see cref="IPreviewSource"/>.</b> That interface is the per-frame playback surface shared
        /// with SER video, and its own remarks establish the pattern: document-only features are
        /// reached by testing <c>source is AstroImageDocument</c> and are simply inactive for a video.
        /// A live camera frame has no retained raster and takes the float path, as before.</para>
        /// <para>Safe because <c>GetChannelData</c> and the raster are the SAME image: the interface
        /// forwards to <c>UnstretchedImage</c>, and any transform that recomputes pixels builds a new
        /// <c>Image</c>, which drops the raster rather than carrying a stale one.</para>
        /// </remarks>
        private bool TryUploadRetainedRaster(IPreviewSource source, int sourceChannel, int textureSlot,
            int imageWidth, int imageHeight)
        {
            if (source is not AstroImageDocument document
                || !document.UnstretchedImage.TryGetSourceRaster(sourceChannel, out var raster))
            {
                return false;
            }

            // The upload is sized from the SOURCE's dimensions, so a raster that disagrees with them
            // would be uploaded as the wrong number of texels and draw a plausible-looking wrong
            // picture. Decline instead; the float path is always correct.
            if (raster.Length != (long)imageWidth * imageHeight)
            {
                return false;
            }

            return TryUploadChannelTexture(raster, textureSlot, imageWidth, imageHeight);
        }

        /// <summary>
        /// Uploads document textures based on the current channel view.
        /// Call when <see cref="ViewerState.NeedsTextureUpdate"/> is true.
        /// </summary>
        public void UploadDocumentTextures(IPreviewSource source, ViewerState state)
        {
            // A document whose float planes went back to its file has nothing to upload from yet, and a read would
            // throw: ask for them, off this thread, and keep the request until they are here. Never a disk read in
            // this call, which is the render thread's.
            if (source is AstroImageDocument { UnstretchedImage.PlanesNeedReload: true } released)
            {
                RequestPlaneReload(released, state);
                return;
            }

            state.NeedsTextureUpdate = false;

            // The pin the reload took held the planes across the gap to this frame; the upload below is what reads them.
            try
            {
                UploadDocumentTexturesChecked(source, state);
            }
            finally
            {
                Interlocked.Exchange(ref _uploadPin, null)?.Dispose();
            }
        }

        private PlanesPin? _uploadPin;

        private void UploadDocumentTexturesChecked(IPreviewSource source, ViewerState state)
        {
            // A texture wider or taller than the device allows is INVALID USAGE, which Vulkan need not
            // report and a strict driver may fault on. A drizzle-2x master off a full-frame sensor
            // (19152 x 12776 from an IMX455) is past the 16384 many GPUs allow, so refuse and say why
            // instead of handing the driver an extent it cannot take.
            if (source.Width > MaxTextureDimension || source.Height > MaxTextureDimension)
            {
                state.StatusMessage = $"{source.Width} x {source.Height} is larger than this GPU's "
                    + $"{MaxTextureDimension}-pixel texture limit, so it cannot be displayed";
                return;
            }

            try
            {
                UploadDocumentTexturesCore(source, state);
            }
            catch (Exception ex) when (IsGpuTimeout(ex))
            {
                // The GPU is stuck, not the upload wrong: ask again once it takes work. Any other failure
                // is not re-armed, because an upload that fails every time would then fail every frame.
                state.NeedsTextureUpdate = true;
                throw;
            }
        }

        private Task? _planeReload;

        private void RequestPlaneReload(AstroImageDocument document, ViewerState state)
        {
            state.NeedsTextureUpdate = true;
            if (_planeReload is { IsCompleted: false })
            {
                return;
            }

            state.StatusMessage = "Reading pixels...";
            _planeReload = Task.Run(async () =>
            {
                try
                {
                    var pin = await document.EnsurePlanesAsync().ConfigureAwait(false);
                    Interlocked.Exchange(ref _uploadPin, pin)?.Dispose();
                }
                catch (Exception ex)
                {
                    // Not re-armed: a read that fails every time would ask again every frame.
                    state.NeedsTextureUpdate = false;
                    state.StatusMessage = $"Could not read the pixels: {TianWen.Lib.StatusText.FromException(ex)}";
                }

                state.NeedsRedraw = true;
            });
        }

        /// <summary>The largest texture edge the display device takes. Unlimited unless a GPU host says.</summary>
        protected virtual int MaxTextureDimension => int.MaxValue;

        /// <summary>Whether <paramref name="ex"/> is the display device timing out (a stuck GPU), which is
        /// worth retrying once it recovers. False unless a GPU host says.</summary>
        protected virtual bool IsGpuTimeout(Exception ex) => false;

        private void UploadDocumentTexturesCore(IPreviewSource source, ViewerState state)
        {
            state.StatusMessage = "Preparing display...";


            // Retain the OUTGOING pixels before anything overwrites them. This is the only moment they
            // are still resident, which is why the request is consumed here and not where it was made.
            if (state.RetainBeforePixelsRequested)
            {
                state.RetainBeforePixelsRequested = false;
                _unsharpenedUploaded = null; // the slots are the enhance's now
                Split.PixelsGeneration =
                    !ShouldSkipBeforePixelCache(EstimatedBeforePixelBytes) && TryRetainImageTexturesAsBefore()
                        ? state.SourceGeneration
                        : null;

                if (Split.PixelsGeneration is not null)
                {
                    // An enhance that lands while the split is already up switches it to comparing
                    // pixels. Only here, because this is the one place that knows the retention actually
                    // SUCCEEDED -- it can be skipped on memory pressure, and a split that flipped to a
                    // pixel comparison with nothing retained would draw no divider at all.
                    Split.AdoptBeforePixels();
                }
            }

            var pixelWidth = source.Width;
            var pixelHeight = source.Height;
            var uploadedSlots = 0;
            // Set again by the one branch that composes a star split; every other upload shows its pixels as they are.
            if (StarScreenActive)
            {
                StarScreenActive = false;
                ReleaseStarTextures();
            }

            // Raw Bayer: upload single channel, GPU shader debayers (bilinear / MHC / VNG per DebayerAlgorithm)
            if (source.SensorType is TianWen.Lib.Imaging.SensorType.RGGB && source.ChannelCount == 1
                && state.ChannelView is ChannelView.Composite)
            {
                ChannelTextureCount = 3; // shader produces RGB
                ImageSourceMode = 2; // RawBayer
                uploadedSlots = 1;     // ... from ONE mosaic texture; see ReleaseUnusedChannelTextures
                BayerOffsetX = source.BayerOffsetX;
                BayerOffsetY = source.BayerOffsetY;
                // Resolved HERE rather than passed through: Auto is a UI intent and the shader has no
                // branch for it, exactly as StretchMode.Auto never reaches the stretch. isBayerMosaic is
                // true by the branch condition above.
                RawBayerDebayerMode = GpuDebayerMode(state.DebayerAlgorithm.ResolveAuto(
                    isBayerMosaic: true, isColour: false, isVideoStream: source.IsVideoStream));
                if (!TryUploadRetainedRaster(source, 0, 0, pixelWidth, pixelHeight))
                {
                    UploadChannelTexture(source.GetChannelData(0), 0, pixelWidth, pixelHeight);
                }
            }
            else if (state.ChannelView is ChannelView.Composite && source.ChannelCount >= 3
                && source is AstroImageDocument { StarSplit: { } split })
            {
                // The star split: the starless plate is the picture, the linear stars go to their own textures.
                ChannelTextureCount = 3;
                ImageSourceMode = 0; // ProcessedChannels
                uploadedSlots = 3;
                for (var i = 0; i < 3; i++)
                {
                    UploadChannelTexture(split.Starless.GetChannelSpan(i), i, pixelWidth, pixelHeight);
                    UploadStarTexture(split.Stars.GetChannelSpan(i), i, pixelWidth, pixelHeight);
                }
                StarScreenActive = true;
            }
            else if (state.ChannelView is ChannelView.Composite && source.ChannelCount >= 3)
            {
                ChannelTextureCount = 3;
                ImageSourceMode = 0; // ProcessedChannels
                uploadedSlots = 3;

                for (var i = 0; i < 3; i++)
                {
                    if (!TryUploadRetainedRaster(source, i, i, pixelWidth, pixelHeight))
                    {
                        UploadChannelTexture(source.GetChannelData(i), i, pixelWidth, pixelHeight);
                    }
                }
            }
            else
            {
                ChannelTextureCount = 1;
                ImageSourceMode = source.ChannelCount == 1 ? 1 : 0; // RawMono or ProcessedChannels
                uploadedSlots = 1;

                // Composite reaches this branch only for an image with fewer than 3 channels (the
                // 3-channel composite is handled above), so channel 0 is what it displays. The
                // mapping itself lives on ChannelView so the cursor readout resolves it the same way.
                var channelIndex = state.ChannelView.DisplayedSourceChannel(source.ChannelCount) ?? 0;

                // Note the asymmetry: the SOURCE channel is channelIndex, the texture slot is 0. A
                // single-channel view of a 3-channel image uploads (say) blue into slot 0, so the
                // raster lookup has to use the source index while the upload uses the slot.
                if (!TryUploadRetainedRaster(source, channelIndex, 0, pixelWidth, pixelHeight))
                {
                    UploadChannelTexture(source.GetChannelData(channelIndex), 0, pixelWidth, pixelHeight);
                }
            }

            // The view may sample fewer channels than the last one did, and nothing else shrinks the
            // slots it stopped using.
            ReleaseUnusedChannelTextures(uploadedSlots);

            // The histogram follows the frame only when it is next DRAWN (RenderHistogram): both live
            // hosts start with the overlay hidden, and a live source takes its histograms on first read,
            // so an upload asking for them here cost a histogram pass and a set of bins per exposure for
            // an overlay nobody had opened (256 KB a channel for a 16-bit sensor, every guide frame).
            _histogramUploadPending = true;

            // A DOCUMENT load ends a burst of uploads, so the host-visible scratch the uploads went
            // through can go back. A LIVE frame does not -- this same method runs per frame for a camera
            // feed (LiveSessionTab, GuiderTab), where releasing the buffer would mean an alloc/free every
            // frame on the imaging hot path.
            //
            // SourceGeneration is what tells them apart, and it is an existing fact rather than a new
            // flag: ViewerController bumps it on each source replacement and nothing in the live path
            // touches it, so a camera feed holds one generation for its whole life while every opened
            // file gets a fresh one. Deliberately not a size threshold -- a large live frame and a
            // document look identical by size, which is exactly the case that must not churn.
            if (state.SourceGeneration != _lastUploadSourceGeneration)
            {
                _lastUploadSourceGeneration = state.SourceGeneration;
                TrimUploadScratch();
            }

            state.StatusMessage = null;
        }

        /// <summary>
        /// The <see cref="ViewerState.SourceGeneration"/> the last upload belonged to. Starts at 0, which
        /// is the generation a never-replaced source has, so a live feed never trims.
        /// </summary>
        private int _lastUploadSourceGeneration;

        /// <summary>
        /// A texture upload happened whose histogram has not been taken yet: the next
        /// <see cref="RenderHistogram"/> takes it, so a hidden overlay never asks the source for one.
        /// </summary>
        private bool _histogramUploadPending;

        /// <summary>
        /// Releases whatever host-visible scratch the texture uploads went through. Called once per
        /// document load, after the last channel. No-op by default: a backend with no such buffer, and
        /// the offline renderer used by the layout tests, have nothing to release.
        /// </summary>
        protected virtual void TrimUploadScratch()
        {
        }

        // -----------------------------------------------------------------------
        // Font resolution
        // -----------------------------------------------------------------------

        /// <summary>
        /// Resolves the faces this viewer draws with, for any role a host has not already supplied.
        /// </summary>
        /// <remarks>
        /// <para>Per ROLE rather than all-or-nothing. A STANDALONE host (tianwen-fits) is the whole app and
        /// has no chrome to inherit from, so it must resolve everything itself; EMBEDDED in a window that
        /// already has a face, that face is kept -- this viewer sits inside that window and should not
        /// label itself differently, and it must certainly not overwrite the window's font for everyone
        /// else sharing those settings. Guarding each role separately rather than returning early on the
        /// text face means a host that pushes one role and not another cannot leave the rest unresolved.</para>
        /// <para>Every caller of an emoji mark still needs a non-emoji fallback: an unavailable glyph does
        /// not draw a placeholder, it draws NOTHING, and a button whose only mark silently disappears is
        /// worse than one built from rectangles. <c>VkGuiRenderer</c> deliberately does not push its fonts
        /// into the preview / guide-cam viewers, which is why this resolves rather than waiting to be told.</para>
        /// </remarks>
        protected void ResolveFontPath()
        {
            // The same single resolve the GUI chrome runs, cached process-wide. Two copies of the probe is
            // how this viewer ended up on the host's monospace default while the GUI had a known face --
            // and Consolas carries no check mark, so the plate-solve tick drew nothing at all.
            var fonts = BundledFonts.Resolve();

            if (string.IsNullOrEmpty(FontPath) && fonts.Text.Length > 0)
            {
                // FontPath is the inherited PixelWidgetBase owner (the layout helpers default to it).
                FontPath = fonts.Text;
            }

            if (string.IsNullOrEmpty(EmojiFontPath))
            {
                EmojiFontPath = fonts.Emoji;
            }

            // The viewer had NO coverage chain before this: only the GUI chrome built one, so a codepoint
            // the primary face lacks drew nothing here while the same string rendered fine in the GUI.
            //
            // Adopted only when the face actually in use IS the one the chain was built over. A host that
            // pushed its own text face would otherwise get coverage answers about a DIFFERENT primary --
            // the chain would report a rune drawable because the bundled face carries it, while this
            // viewer draws with the pushed one and shows nothing. Today no host pushes a font here, so
            // this is a guard against a future one rather than a live bug.
            if (FontFallback is null
                && fonts.Fallback is { } chain
                && string.Equals(FontPath, chain.PrimaryFontPath, StringComparison.Ordinal))
            {
                FontFallback = chain;
            }
        }

        /// <summary>
        /// Draws one glyph from a named face, centred in the given box. Used for the emoji marks, whose
        /// face is not <see cref="PixelWidgetBase{TSurface}.FontPath"/>.
        /// </summary>
        protected void DrawGlyphCentred(string glyph, string fontPath, float x, float y,
            float boxW, float boxH, float fontSize, RGBAColor32 color)
        {
            if (string.IsNullOrEmpty(fontPath) || string.IsNullOrEmpty(glyph))
            {
                return;
            }

            // Clipped to the box, unlike DrawText's full-surface-width rect: a colour emoji's advance is
            // wider than its ink and must not spill into the label beside it.
            var rect = new RectInt(
                new PointInt((int)(x + boxW), (int)(y + boxH)),
                new PointInt((int)x, (int)y));
            Renderer.DrawText(glyph.AsSpan(), fontPath, fontSize, color, rect,
                TextAlign.Center, TextAlign.Center);
        }

        // -----------------------------------------------------------------------
        // Main render orchestration
        // -----------------------------------------------------------------------

        public void Render(IPreviewSource? source, ViewerState state)
        {
            BeginFrame();

            // No pointer-owner clear here on purpose. An open popover claims the pointer by being painted
            // and BeginFrame releases the claim, which this host had to do by hand while DIR.Lib keyed the
            // release on a frame counter nothing here advances (fixed in 9.2, and pinned there by
            // AClosedPopoverStopsOwningThePointerOnAHostThatNeverMovesTheFrameId). Doing it here as well
            // would be worse than redundant: the claim is per WINDOW, so a viewer clearing it in its own
            // render would wipe a claim another widget in the same window had just made, which is the exact
            // failure the engine's per-cycle rule exists to prevent.

            // Tell the widget base where the pointer is, for THIS frame's layout: it resolves the
            // dropdown row highlight and any Layout HoverBackground during paint, because the widget
            // that drew the geometry is the only thing that can say what the pointer is over. Set here
            // rather than in the move handlers so both hosts get it from the one position they already
            // track, and so the value can never be a frame stale. Nothing set it before, which is why
            // no menu in the viewer -- Zoom, the "?" panel, the new context menu -- ever lit a row
            // under the mouse; only the keyboard's HighlightIndex showed.
            Pointer = state.MouseScreenPosition;

            // One preparation pass per frame, wherever it happens. A host that caches the image layer
            // has to render it BEFORE the main render pass opens (render passes cannot nest), which
            // means the layout and the uniforms must already be decided by the time this method runs.
            // PrepareFrame is idempotent, so a host that does none of that just gets the work here and
            // no caching -- the fallback is "behaves exactly as it always did", not "renders wrong".
            PrepareFrame(source, state);
            var document = _document;
            // Read once, so every overlay of this frame draws from the same findings even if a solve lands
            // part way through it.
            var findings = Findings;

            // Draw image FIRST so UI chrome paints on top of it. The stretch and the grid WCS were
            // resolved in PrepareFrame, because the cached image layer needs them before this point.
            if (ImageWidth > 0 && ImageHeight > 0)
            {
                RenderImage(source, state, _preparedStretch, _preparedGridWcs);

                // The half of the sky the photograph must NOT interrupt: constellation figures and
                // boundaries, the grid, the horizon. The imagery half went under the picture inside
                // RenderImage; this goes over it, and the viewer's own overlays then go over this.
                RenderSkyLinesOverImage(_layout.ImageArea);
            }

            // Hand-off point for the AI capability probe: the Task IS the synchronisation primitive,
            // so nothing shared crosses threads and there is no lock on the render path.
            CollectAiCapabilities(state);

            // UI chrome (drawn on top of image). Skipped wholesale for an embedded chromeless preview.
            if (!state.HideChrome)
            {
                RenderToolbar(document, state);
            }

            if (state.ShowFileList)
            {
                RenderFileList(state);
            }

            // Paint + hit-bind the file-list resize divider (the Split's draw==hit node) from the
            // single layout pass -- the grab region is exactly the drawn bar. No-op when there is no
            // file list (no divider node was arranged).
            PaintLayout(_layoutArranged);

            // EVERY sky overlay is clipped to the image pane, once, here -- they are the only things
            // drawn in IMAGE space rather than window space, and the pane is where image space ends.
            //
            // Without this they reach the chrome. An object marker is placed from the WCS, so an object
            // near the frame's edge (or simply near it in the sky, since the gather covers the view and
            // not the sensor) projects outside the picture, and its LABEL is drawn from the marker: the
            // viewer painted "NGC 2546" across the toolbar and a column of Dobashi labels down the
            // metadata panel. Zooming in does the same to the star overlay, whose per-star test is a
            // CULL of the wholly-outside and never trimmed a marker straddling the edge.
            //
            // A clip rather than tighter culling because a marker half inside the pane should show its
            // half, which is what the image quad above already does with the same rect. DIR.Lib's stack
            // intersects with whatever the host already clipped and restores it on pop.
            var overlayArea = _layout.ImageArea;
            PushClip(overlayArea.X, overlayArea.Y, overlayArea.Width, overlayArea.Height);

            // The labels stay with their lines either way: the pane-wide pass draws the same grid from
            // the same WCS, so these still name it -- at the picture's edge rather than the pane's,
            // which is where the frame they belong to is.
            if (state.ShowGrid && findings.Wcs is { HasCDMatrix: true } wcs)
            {
                RenderGridLabels(state, wcs);
            }

            if (state.ShowStarOverlay)
            {
                RenderStarOverlay(state, findings);
            }

            // The rung asks for the catalog it needs; one-shot, off-thread, and a no-op at every rung
            // below Objects. The sky map reads the same one, through its carrier.
            WarmCatalogIfContextNeedsIt(state);
            PublishCatalogToSky();

            // A "?" page change asked for last frame, opened now: the dropdown closes itself after a
            // selection, so the re-open has to land on the far side of that.
            PumpHelpPanel();

            // The selection's ring is solved BEFORE the overlay pass and drawn AFTER it: the overlay
            // needs the ring's name box to keep every label off it (and to leave the selected object's
            // own label out, since the ring names it), while the ring itself has to sit over that
            // object's marker rather than under it.
            var selectionRing = findings.Wcs is { HasCDMatrix: true } ringWcs
                ? SolveSelectionRing(state, ringWcs)
                : null;

            // The hover wash: what a click at the pointer would select, in the object's own shape,
            // painted FIRST of the object marks so the overlay's outline and the selection ring sit
            // over it (the atlas's order, SkyMapTab.DrawHoverSpot). The selection's solver rings it,
            // so the wash IS the ring a click would draw, filled.
            if (state.HoverObject is { } hovered
                && findings.Wcs is { HasCDMatrix: true } hoverWcs
                && SolveObjectRing(in hovered, state, hoverWcs) is { } wash)
            {
                RenderHoverWash(in wash);
            }

            // ONE CATALOGUE, SPLIT BY REGION: this overlay owns what is INSIDE the photograph, the
            // map owns what is outside it. Same objects, two transforms -- this one from the frame's
            // WCS, the map's from its view matrix -- so anything drawn by both is drawn twice at
            // slightly different sizes. That was reported on the Sadr field (Ced 176d, Cr 421 and
            // LDN 897 each wearing two stacked labels), because this overlay deliberately reaches
            // PAST the frame's edge so a click beside the picture can still select.
            //
            // It was fixed by standing this overlay down entirely while the map drew, and that cost
            // more than it paid: the map's markers go BEHIND the photograph by design, so the objects
            // the picture is OF ended up the only ones on screen with no marker at all. On an M8
            // frame, M8 and M20 were unlabelled while every catalogue object around them was named.
            // The split below keeps the duplicate fix and gives the subject its marker back.
            //
            // The other half of that report has to be carried too: the palette's rows drive the MAP,
            // so this overlay must honour them while both are drawing, or switching Dark nebulae off
            // would leave them marked inside the frame by a producer the row does not reach. Hence
            // the flag passed through to the gather.
            var skyOwnsOutside = SkyBackdropActive;
            if (state.ShowOverlays
                && findings.Wcs is { HasCDMatrix: true } overlayWcs && LoadedCatalog is { } db)
            {
                RenderOverlays(state, overlayWcs, db, selectionRing,
                    confineToFrame: skyOwnsOutside,
                    showDarkNebulae: !skyOwnsOutside || SkyBackdrop?.State.ShowDarkNebulae != false,
                    // The [I] row, for the same reason [D] is carried: both drive this producer too
                    // while the backdrop is drawing. Only while it IS drawing -- with no backdrop the
                    // palette is not on screen and its rows govern nothing here.
                    onlyWithPicture: skyOwnsOutside && SkyBackdrop?.State.ShowOnlyObjectsWithPicture == true);
            }
            else
            {
                // Nothing drawn, nothing for a tap to hit: a label from the last frame the overlay was
                // on must not go on answering clicks after it is switched off. The same holds when the
                // map takes over -- a tap then resolves against the map's own objects, not against
                // boxes this pass placed on a previous frame.
                _drawnOverlayObjects = ImmutableArray<DrawnOverlayObject>.Empty;
            }

            // NOT gated on ShowOverlays: a click resolves an object at every rung of the ladder, and a
            // selection that draws nothing cannot be told from a click that missed. Inside the clip
            // above, like every other overlay drawn in image space.
            if (selectionRing is { } ring)
            {
                RenderSelectionHighlight(in ring);
            }

            // A selected DETECTED star (#708): the selection ring's own pair of accent rings at the
            // centroid, through the one image-to-screen mapping. Not gated on ShowStarOverlay, for the
            // same reason the object ring is not gated on ShowOverlays.
            if (state.SelectedStar is { } selectedStar)
            {
                RenderSelectedStar(state, selectedStar);
            }

            // Caller-driven sky annotations (polar alignment, plate-solve verification,
            // target markers, mosaic panel boundaries...). Generic primitive; the
            // renderer doesn't know what the markers represent.
            // The annotation WCS is the frame's own, whatever its source: a still image's, or a live
            // frame's solve (polar alignment solves the live preview frame and records it on the source).
            var annotationWcs = findings.Wcs is { HasCDMatrix: true } frameWcs ? frameWcs : null as WCS?;
            if (!Annotation.IsEmpty && annotationWcs is { } annWcs)
            {
                RenderWcsAnnotation(state, annWcs);
            }

            PopClip();

            if (state.ShowHistogram && source is not null)
            {
                RenderHistogram(source, state);
            }

            if (state.ShowInfoPanel && source is not null)
            {
                RenderInfoPanel(source, state);
            }

            // SER transport bar in its reserved strip (only present for a multi-frame sequence).
            if (state.IsSequence)
            {
                RenderTransportBar(state);
            }

            // The sky's own controls, floating over the frame and everything drawn on it. It has to be
            // ABOVE the picture (the sky pass that opened this frame ran under it) and above the
            // histogram and info panel it can overlap, and below only the dropdowns -- the same
            // z-order it has in a tab host, where the search modal is the one thing that outranks it.
            RenderSkyPalette(_layout.ImageArea);

            // The selected object's own panel, floating over the picture like the atlas's -- above the
            // sky's controls (a click resolves at every rung of the ladder, sky backdrop included) and
            // below only the dropdowns and the tooltip.
            RenderStarLegend(state, findings);
            RenderSelectionPanel(state);
            RenderStarPanel(state);

            if (!state.HideChrome)
            {
                RenderStatusBar(document, state);
            }

            // The white-balance popover, a menu in everything but its contents: painted here with the
            // dropdowns so its regions win z-order and its backdrop closes it on a press anywhere else.
            if (!state.HideChrome && !string.IsNullOrEmpty(FontPath))
            {
                RenderWhiteBalancePanel(state);
                RenderTonePanel(state);
                RenderBackgroundPanel(state);
                RenderEnhancePanel(state);
            }

            // Declared. The node carries its own backdrop and owns z-order, so the "rendered last so
            // their clickables win" rule this block used to state is the engine's now. Still skipped
            // with the chrome, because it is toolbar-driven.
            if (!state.HideChrome && !string.IsNullOrEmpty(FontPath) && state.ToolbarDropdown.IsOpen)
            {
                // The toolbar was painted above, so its button rects are this frame's.
                ReanchorToolbarDropdown(state);
                var viewport = new RectF32(0f, 0f, Width, Height);
                var menu = state.ToolbarDropdown;
                RenderLayout(
                    Layout.Builder.Dropdown(
                        new RectF32(menu.AnchorX, menu.AnchorY, menu.AnchorWidth, 0f), GuiTheme.Themed(menu),
                        fontSize: ToolbarFontSize,
                        textColor: GuiTheme.Palette.BodyText,
                        background: GuiTheme.Palette.PanelBg,
                        highlight: GuiTheme.Palette.Selection,
                        // What RenderDropdownMenu clamped to internally: the space between the anchor
                        // and the bottom edge, which is what makes a long menu scroll in view.
                        maxHeight: MathF.Max(ToolbarFontSize, Height - menu.AnchorY)),
                    viewport,
                    // Everything above is already device pixels (the font size, the anchor, the width
                    // OpenDropdown measured), as it is for the toolbar that anchors the menu. The default
                    // context would scale the tree as design units and square the DPI scale.
                    scale: DesignScale.One);
            }

            // Last of all, so it paints over every other piece of chrome.
            if (!state.HideChrome)
            {
                RenderRevealedRowName();
            }

            // Consumed: the next frame prepares again, here or in its host's pre-pass.
            _framePrepared = false;
        }

        // Set by PrepareFrame, read by Render. Not a per-call parameter because the whole point is that
        // the decisions can be made in a different call than the one that draws them.
        private bool _framePrepared;
        private StretchUniforms _preparedStretch;

        /// <summary>
        /// The uniforms the SHADER was last given, for diagnostics.
        /// </summary>
        /// <remarks>
        /// Public because the host's inspector block reads it from another assembly, exactly as
        /// <see cref="CachedLayerStats"/> beside it does; the PREPARED set rather than a
        /// re-computation: reproducing <c>ComputeStretchUniforms</c>' full argument list somewhere else
        /// just to print it is how a diagnostic ends up disagreeing with the screen, which is worse
        /// than having none. Added while chasing viewer-prerelease-fixes P30, where the measured INPUTS
        /// (pedestal, median, MAD) all read healthy and the frame still rendered as a flat wash -- so
        /// the curve derived FROM them is the only thing left to look at.
        /// </remarks>
        public StretchUniforms PreparedStretch => _preparedStretch;
        private WCS? _preparedGridWcs;

        /// <summary>
        /// Where the photograph was placed this frame: the rect the image quad occupies, which is
        /// also the region this viewer's own object overlay owns while the sky is behind it.
        /// </summary>
        internal ImagePlacement Placement => _placement;

        /// <summary>
        /// The WCS the IMAGE QUAD's own grid is drawn with this frame, or null when that grid stands
        /// down because something else is already drawing one. Read-only view of the prepared field.
        /// </summary>
        internal WCS? PreparedGridWcs => _preparedGridWcs;

        /// <summary>
        /// How many times <see cref="PrepareFrame"/> has actually done its work. Exposed because the
        /// guard it counts is otherwise UNOBSERVABLE: preparing twice in one frame happens to be
        /// harmless (measuring, arranging and clamping are all idempotent), so a test asserting on the
        /// resulting layout passes whether the guard is there or not. What the guard buys is the work
        /// not being repeated every single frame, and this is the only way to see that.
        /// </summary>
        internal int FramePreparations { get; private set; }

        /// <summary>
        /// Everything a frame decides before anything is drawn: per-document calibration restore, the
        /// toolbar band measurement, the one layout pass, the image placement, and the stretch uniforms
        /// plus grid WCS the image draw consumes. Idempotent within a frame.
        /// </summary>
        /// <remarks>
        /// <para>Separate from <see cref="Render"/> because a cached image layer has to be rendered
        /// before the main render pass opens, and deciding what to render into it needs the pane rect,
        /// the placement and the uniforms -- all of which used to be computed inside Render, i.e. too
        /// late to be of any use. A host that renders a cached layer calls this first; Render then finds
        /// the work already done.</para>
        /// <para>A host that does NOT call it loses nothing: Render calls it itself and the viewer
        /// behaves exactly as before. That is deliberate -- the failure mode for forgetting to wire a
        /// pre-pass is "no caching", never "a wrong frame".</para>
        /// </remarks>
        public void PrepareFrame(IPreviewSource? source, ViewerState state)
        {
            if (_framePrepared)
            {
                return;
            }

            _state = state;
            _source = source;
            // Still-only features (plate solve, stars, colour calibration, WCS overlays, info panel)
            // operate on a document; a SER source is not one, so document is null and they stay inactive.
            var document = source as AstroImageDocument;
            _document = document;

            // Textures FIRST, before anything in this frame samples them. A document swap recreates the
            // channel textures, and the recreate destroys the old views after draining PRIOR frames; it
            // cannot un-record what THIS frame's command buffer already holds. The upload used to run
            // from each host's render callback, which comes AFTER the cached-layer pre-pass: the pass
            // bound the old views, the upload destroyed them, the frame was submitted with a dangling
            // view and the GPU faulted. That is the watchdog (LiveKernelEvent 141) that took the Store
            // viewer down on 2026-08-27 and, reproduced under the validation layer, reads
            // "vkCmdBindDescriptorSets(): ... invalid state ... VkImageView was destroyed" followed by
            // VK_ERROR_DEVICE_LOST. PrepareFrame is the one point every host passes before recording
            // anything that samples, so the upload lives here and nowhere else; it also means the layout
            // below already sees the new document's size instead of lagging it by a frame.
            if (source is not null && state.NeedsTextureUpdate && source.Width > 0 && source.Height > 0)
            {
                UploadDocumentTextures(source, state);
            }

            SyncUnsharpenedCompare(source, state);

            RestoreDocumentCalibration(document, state);

            // The toolbar band's HEIGHT is an input to the layout pass below, and what decides it is the
            // measured labels (which change: "Stars" -> "Stars: 5893") against the window width. So the
            // toolbar is measured FIRST and the widths are kept; the placement pass inside RenderToolbar
            // re-walks arithmetic only, and no label is measured twice.
            PrepareToolbarLayout(document, state);

            // Single layout pass: every pane rect (file list / image / info panel) and the image
            // placement derive from this ONE arrangement -- no per-consumer recomputation.
            ComputeLayout(state);
            ComputeImagePlacement(state);

            _preparedStretch = source?.ComputeStretchUniforms(
                    state.StretchMode, state.StretchParameters,
                    bgNeutralizationStrength: state.BackgroundNeutralizationStrength,
                    manualWhiteBalance: state.ManualWhiteBalance,
                    applyColorCalibration: state.ColorCalibrationEnabled)
                ?? new StretchUniforms(StretchMode.None, 1f, default, default, default, default, default);

            // Grid WCS: the frame's own, from its source's findings, a still image's or a plate-solved
            // live frame's alike; the RA/Dec labels (RenderGridLabels) read the same, so a solved live
            // frame's grid is labelled too.
            //
            // ONE grid, never two, and the gate is the SKY being behind the frame rather than which
            // of the sky's two grids won.
            //
            // There are three grid paths and only one may run. With no sky behind it the quad grid
            // here is the only one. With the sky behind it, GEOMETRY picks between the frame's grid
            // drawn pane-wide (RenderPaneWideGrid, while the tangent plane holds) and the map's
            // spherical one (beyond it) -- and the quad grid must stand down for BOTH, because
            // either way something else is already drawing a grid over the picture.
            //
            // Gating on PaneWideGrid alone covered only the first of those. Past the tangent
            // threshold it went false, the map raised its own spherical grid, and this one kept
            // drawing inside the frame as well: two grids, of two different things, meeting at the
            // frame edge at an angle. Reported as "grid line show and hide is out of sync", and
            // visible only zoomed OUT, which is exactly where the handover happens.
            _preparedGridWcs = !state.ShowGrid || SkyBackdropActive
                ? null as WCS?
                : (Findings.Wcs is { HasCDMatrix: true } w ? w : null as WCS?);

            _framePrepared = true;
            FramePreparations++;
        }

        /// <summary>
        /// Per-document calibration caches (BackgroundNeutralization, ColorCalibration) are null on a
        /// freshly loaded doc. If the user had the toggle on for the previous file, restore the visual by
        /// recomputing for the new doc -- otherwise the stretch falls back to identity gains and the
        /// image looks cast-coloured until the user re-clicks Calibrate/NeutBg.
        /// </summary>
        private void RestoreDocumentCalibration(AstroImageDocument? document, ViewerState state)
        {
            if (document is null)
            {
                return;
            }

            // P19: point this frame at the run's display anchor (or make it one) BEFORE anything below
            // reads a statistic off it -- the background neutralisation two lines down is solved from
            // PerChannelBackground, which is the anchor's while one is held.
            ReconcileDisplayAnchor(document, state);

            // Always reapply the current method when the toggle is on -- not just when the doc's cached
            // gain is null. Otherwise a cached doc that was previously viewed under a different method
            // (e.g. Mean) keeps its stale Mean gains even though the toolbar shows Min pivot. The doc's
            // per-method dict makes the re-call a cheap dictionary lookup.
            ViewerActions.NeutraliseBackground(document, state);

            // NO auto-retrigger on file switch. This used to start a fresh SPCC fit on every new file
            // while the toggle was down, which made the calibration look like it followed the user
            // around: opening a DIFFERENT TARGET in the same folder set a ~25 second catalogue match
            // running that nobody had asked for, and left that target calibrated as a side effect of
            // having calibrated something else.
            //
            // A calibration carries by the ANCHOR now, and only within one set -- same geometry,
            // planes, depth, CFA, filter and OBJECT (DisplayCarry). That is what a blink wants: solve
            // one frame, and every comparable frame of the run is held to the same colour balance.
            // A frame from a different set starts uncalibrated and the button is live, so calibrating
            // it is one press rather than something that happens to it.
        }

        // The frame whose display statistics every comparable frame of this folder is shown with, and
        // the folder it belongs to. Held here rather than on ViewerState because it is a DOCUMENT: the
        // state object carries no pixels, and scoping the anchor to the folder is what keeps a run's
        // worth of retained image from outliving the browsing run that wanted it.
        private AstroImageDocument? _displayAnchor;
        private string? _displayAnchorFolder;

        /// <summary>
        /// Reconciles <paramref name="document"/> against the run's display anchor, per
        /// <see cref="DisplayCarry"/>. Idempotent and re-run every frame, so a document served again
        /// from the cache is pointed by the same rule that pointed it the first time.
        /// </summary>
        private void ReconcileDisplayAnchor(AstroImageDocument document, ViewerState state)
        {
            // A different folder is a different run. Dropping the reference here is also what releases
            // the previous folder's retained document.
            if (!string.Equals(_displayAnchorFolder, state.CurrentFolder, StringComparison.OrdinalIgnoreCase))
            {
                _displayAnchor = null;
                _displayAnchorFolder = state.CurrentFolder;
            }

            var previous = _displayAnchor;
            // The run's anchor always stands (the calibration rides on it); whether the DISPLAY reads
            // through it is the user's hold, Ctrl+H. A blink is the software clicking for you and
            // carries nothing more than a click does -- see ViewerState.CarryDisplayAcrossFrames.
            _displayAnchor = DisplayCarry.Apply(document, previous, holdDisplay: state.CarryDisplayAcrossFrames);

            // A HELD blink that walks onto a frame the anchor cannot describe is comparing two different
            // fields, so it stops and says which file ended it -- rather than carrying on past the point
            // where the comparison meant anything. Only a CHANGE of anchor counts: the first frame of a
            // run installs one from nothing, which is not a mismatch. An unheld blink is a click, and a
            // click across targets is allowed.
            if (state.IsBlinking && state.CarryDisplayAcrossFrames && previous is not null && !ReferenceEquals(previous, _displayAnchor))
            {
                state.IsBlinking = false;
                state.StatusMessage =
                    $"Blink stopped: {Path.GetFileName(document.FilePath)} does not match the first frame";
            }
        }

        /// <summary>
        /// Selects the file the run is anchored to -- the reference frame every other frame is being
        /// displayed with, and the one a blink is measured against (<c>Ctrl+Space</c>).
        /// </summary>
        /// <remarks>
        /// The affordance stepping cannot give: once a blink has walked several files, going back to the
        /// reference means finding it in the list by name, and the list does not mark it. Stops the blink
        /// on the way, because coming back to the reference is what you do to LOOK at it.
        /// <para>No-op when nothing is held, or when the anchor's file has left the folder listing.</para>
        /// </remarks>
        private void SnapToDisplayAnchor(ViewerState state)
        {
            if (_displayAnchor is not { } anchor)
            {
                return;
            }

            var name = Path.GetFileName(anchor.FilePath);
            var index = state.ImageFileNames.FindIndex(
                f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return;
            }

            state.IsBlinking = false;
            ViewerActions.SelectFile(state, index);
        }

        // -----------------------------------------------------------------------
        // Image rendering: computes placement, delegates to abstract
        // -----------------------------------------------------------------------

        private void RenderImage(IPreviewSource? source, ViewerState state, StretchUniforms stretch, WCS? gridWcs)
        {
            // Placement (fit/zoom/pan/centering) was computed once in ComputeImagePlacement
            // from the arranged image-pane rect -- read it rather than recompute the formula.
            var p = _placement;
            var live = DisplayRendition.FromState(stretch, state);

            // Restate the track, settle the pin against the rendition being shown right now (the one
            // place the live uniforms exist), and drop a comparison whose source has been replaced.
            Split.SetTrack(_layout.ImageArea);
            Split.ConsumePinRequest(live, DisplayControls.FromState(state));
            if (Split.DropIfStale(state.SourceGeneration))
            {
                ReleaseBeforeImageTextures();
            }

            var area = _layout.ImageArea;

            // The pane paints its own ground before anything is drawn into it, exactly as every panel in
            // this widget does. Two things depend on it, and the second is why it exists at all: the
            // letterbox around a fitted image has to be a stated colour rather than whatever the window
            // was cleared to, and a PARTIAL frame's region is cleared only to the frame's clear colour (SdlVulkan
            // 9.2), which is not necessarily this one. The host loads the previous image and scissors to the
            // damage box, so before 9.2 a pixel nobody drew kept what it had, and a dragged A/B divider left
            // its bar behind everywhere the picture does not reach (P24); the fill stays for the stated colour.
            FillRect(area.X, area.Y, area.Width, area.Height, CanvasGround);

            // The sky the frame was taken from, drawn into the same ground the letterbox uses and
            // under everything below -- the photograph is composited on top of it at its solved place.
            // Nothing downstream changes: the image quad, the crop clip and the overlays are drawn
            // exactly as they are without it.
            RenderSkyBackdrop(state, area);

            if (Split.ResolveDividerX(HasBeforeImageTextures, DpiScale, _cropActive) is not { } splitX)
            {
                // Clipped to the pane, for the same reason the split halves below are: the quad is
                // sized to the ZOOMED image, so once it exceeds the pane it reaches under the file
                // list, the info panel and the toolbar -- and DIR.Lib's clip stack is a real
                // vkCmdSetScissor (VkRenderer.ApplyClip), so those fragments are rejected before the
                // shader runs rather than shaded and painted over. Every one of them would otherwise
                // pay the full demosaic + stretch to end up behind opaque chrome.
                //
                // This path had NO clip at all while the split path had one per half, so the ordinary
                // single-image view was the worse-bounded of the two.
                // A cached layer holding this exact content is a textured quad instead of a
                // demosaic + stretch over every pixel of the pane. It answers false for anything
                // it is not certain about, and then this draws as it always did.
                if (TryDrawImageFromCachedLayer())
                {
                    RenderPlanetaryChoiceRow(area);
                    return;
                }

                // Clipped to what is SHOWN, which is the pane and, when a crop is in force, the crop
                // inside it. The quad still covers the whole image; the border a crop discards is simply
                // never rasterised, which is what makes the crop free and reversible.
                var visible = ClipToShown(area);
                PushClip(visible.X, visible.Y, visible.Width, visible.Height);
                RenderImageQuad(source, state, live, gridWcs,
                    p.OffsetX, p.OffsetY, p.OffsetX + p.DrawW, p.OffsetY + p.DrawH, Width, Height,
                    RenditionSlot.Live, sampleBeforeChannels: false);
                PopClip();
                RenderPlanetaryChoiceRow(area);
                return;
            }

            var comparesPixels = Split.ComparesPixels;
            var comparison = Split.ComparisonRendition(live);

            // The BEFORE pixels can be a different frame from the live ones: an enhance run on a cropped
            // view is cut before the pipeline sees it, so the retained textures are the uncropped
            // original. Drawn on the live quad they stretch by the crop's ratio and bring the canvas
            // ring back with them, and the two halves stop being a comparison at all -- reported
            // 2026-09-09 as "A|B is warping". Same scale, origin backed off by the crop's own offset, so
            // a pixel of the crop lands exactly where the live half draws it.
            var (compareLeft, compareTop, compareW, compareH) = (p.OffsetX, p.OffsetY, p.DrawW, p.DrawH);
            if (comparesPixels
                && _document?.SourceCrop is { } sourceCrop
                && BeforeImageSize is { Width: > 0, Height: > 0 } beforeSize
                && (beforeSize.Width != ImageWidth || beforeSize.Height != ImageHeight))
            {
                compareLeft = p.OffsetX - (sourceCrop.X * p.Scale);
                compareTop = p.OffsetY - (sourceCrop.Y * p.Scale);
                compareW = beforeSize.Width * p.Scale;
                compareH = beforeSize.Height * p.Scale;
            }

            // Raw | Stack: the frame drawn where the stack's registration of it puts the disk, so both halves show the planet in one place.
            // Not a second draw path: the quad is the same size, only its origin moves (the left half is bounded to the live quad below).
            if (Split.Mode is SplitCompare.RawVsStack or SplitCompare.LiveVsFull)
            {
                if (Split.Mode is SplitCompare.LiveVsFull && BeforeImageSize is { Width: > 0, Height: > 0 } peerSize)
                {
                    // The other stack is its own size (a Full master is cropped to where its frames reached), drawn at the scale of this one.
                    compareW = peerSize.Width * p.Scale;
                    compareH = peerSize.Height * p.Scale;
                }
                compareLeft += Split.ComparisonOffset.X * p.Scale;
                compareTop += Split.ComparisonOffset.Y * p.Scale;
            }

            // Both halves draw the WHOLE quad and are cut down by the clip, so the two renditions stay
            // in identical pan/zoom/projection space and features line up across the divider.
            //
            // Clipping goes through DIR.Lib's stack, which intersects with whatever the host already
            // clipped and restores it on pop. Two reasons it must not be a raw scissor: the quad extends
            // BEYOND the image area when zoomed in (ConfineToViewport lets it cover the pane rather than
            // sit inside it), and a scissor set here would REPLACE an enclosing clip instead of narrowing
            // it, with nothing to put it back.
            // Each mode wants a different left half, and the difference is the whole point of it:
            //
            //  - CropExtent shows what the crop TOOK OFF, so its half must NOT be narrowed to the crop.
            //    The quad already covers the whole frame at the right place (the placement backs its
            //    origin off by the crop), so simply not narrowing is the entire implementation.
            //  - BeforePixels after a crop was baked into an enhance is the opposite: the retained
            //    texture is the uncropped original, and a comparison that also changed the FRAME would
            //    be answering two questions at once. Bounded to the live quad, so both halves show the
            //    same region and only the enhancement differs.
            //  - Anything else is the same frame on both sides and takes the ordinary narrowing.
            var leftRect = new RectF32(area.X, area.Y, splitX - area.X, area.Height);
            var leftHalf = Split.ComparesCropExtent
                ? leftRect
                : ClipToShown(leftRect);
            if (comparesPixels && (compareLeft != p.OffsetX || compareTop != p.OffsetY || compareW != p.DrawW || compareH != p.DrawH))
            {
                leftHalf = Intersect(leftHalf, new RectF32(p.OffsetX, p.OffsetY, p.DrawW, p.DrawH));
            }
            LastComparisonHalfClip = leftHalf;
            PushClip(leftHalf.X, leftHalf.Y, leftHalf.Width, leftHalf.Height);
            RenderImageQuad(source, state, comparison, gridWcs,
                compareLeft, compareTop, compareLeft + compareW, compareTop + compareH, Width, Height,
                RenditionSlot.Comparison, sampleBeforeChannels: comparesPixels);
            PopClip();

            var rightHalf = ClipToShown(new RectF32(splitX, area.Y, area.Right - splitX, area.Height));
            LastLiveHalfClip = rightHalf;
            PushClip(rightHalf.X, rightHalf.Y, rightHalf.Width, rightHalf.Height);
            RenderImageQuad(source, state, live, gridWcs,
                p.OffsetX, p.OffsetY, p.OffsetX + p.DrawW, p.OffsetY + p.DrawH, Width, Height,
                RenditionSlot.Live, sampleBeforeChannels: false);
            PopClip();

            RenderSplitDivider(area, splitX);
            RenderSplitLabels(area, splitX, state);
            RenderPlanetaryChoiceRow(area);
        }

        /// <summary>
        /// The before/after split (docs/plans/before-after-slider.md). A control that owns its whole
        /// state, so nothing about it lives on <see cref="ViewerState"/> and no host dispatcher needs a
        /// branch for it.
        /// </summary>
        public SplitCompareController Split { get; } = new SplitCompareController();

        /// <summary>
        /// Tracker for background work the viewer starts, set by the host. Null leaves the work
        /// guarded but untracked, so it is still logged and still cannot fault silently -- it just is
        /// not drained at shutdown.
        /// </summary>
        public BackgroundTaskTracker? Tracker { get; set; }

        /// <summary>Logger for background work and diagnostics, set by the host.</summary>
        public ILogger? Logger { get; set; }

        /// <summary>
        /// The host's lifetime token, so background work the viewer starts ends when the app does.
        /// </summary>
        public CancellationToken AppToken { get; set; }

        /// <summary>
        /// Optional host hook that reports what AI capability this install has, already formatted for
        /// display. Shown in the "?" panel; <c>null</c> means the host wired no AI stack and the panel
        /// says so rather than implying anything is broken.
        /// <para>
        /// Returns lines rather than a report object on purpose: this assembly does not reference
        /// <c>TianWen.AI.Imaging</c>, and it should not start doing so to render a list of strings.
        /// The host owns the model resolver and the RC-Astro wrapper, so it is also the only place
        /// that can answer honestly for the install it IS.
        /// </para>
        /// <para>
        /// It is a delegate rather than a value because the probe launches processes (one license
        /// check per RC product) and must never run at DI time or on the render thread -- the whole
        /// point of <c>AddRcAstroAi()</c> deferring its license probe to first use. So the panel asks
        /// for it, once, on the first open.
        /// </para>
        /// </summary>
        /// <remarks><c>IReadOnlyList</c> rather than <c>ImmutableArray</c> because
        /// <c>BackgroundTaskTracker.TryCollect&lt;TResult&gt;</c> constrains TResult to a reference
        /// type, and ImmutableArray is a struct.</remarks>
        public Func<CancellationToken, Task<IReadOnlyList<string>>>? AiCapabilityProbe { get; set; }

        /// <summary>Design-unit width of the drawn before/after divider.</summary>
        private const float BaseSplitDividerWidth = 2f;

        /// <summary>Design-unit gap between the divider and the label on either side of it.</summary>
        private const float BaseSplitLabelGap = 10f;

        // Both halves get the SAME ink, deliberately. Colouring them differently would read as one
        // side being the good one, and the entire point of the control is to let the eye decide that.
        private static RGBAColor32 SplitLabelText => ViewerTheme.Palette.BodyText;

        /// <summary>Design-unit width of the divider's grab band -- wider than the line it draws, so the
        /// thing is actually catchable with a mouse.</summary>
        private const float BaseSplitGrabWidth = 12f;

        // The divider is a declared split over the image pane (DIR.Lib 11.18): the engine draws the line centred on
        // splitX, binds the wider grab band from the same arrangement, and owns the drag, reporting where the line's
        // left edge is. The press, its moves and its release reach it through whichever router the host runs, so no
        // dispatcher of the viewer has a branch for it (#1489); the viewer has two, and a branch added to one alone
        // was invisible in the other. Only the strip the line crossed is declared damaged.
        //
        // Arranged in device pixels (DesignScale.One), because the controller's track is the pane in pixels: the
        // extent goes in and comes back in the unit the controller holds, with no conversion either way, and the line
        // keeps its one-pixel floor. The half line is the one correction, the controller placing the line's centre.
        private void RenderSplitDivider(RectF32 area, float splitX)
        {
            var lineW = MathF.Max(1f, BaseSplitDividerWidth * DpiScale);
            var grabW = MathF.Max(lineW, BaseSplitGrabWidth * DpiScale);
            var divider = Layout.Builder.Split(Layout.Builder.Spacer(), Layout.Builder.Spacer(),
                resize =>
                {
                    Split.DragTo(resize.FirstExtent + lineW / 2f, resize.Ended);
                    if (Split.LastDragSweep is { } sweep)
                    {
                        RequestDamage(sweep);
                    }

                    if (_state is { } state)
                    {
                        state.NeedsRedraw = true;
                    }
                },
                firstExtent: splitX - area.X - lineW / 2f,
                dividerThickness: lineW,
                grabThickness: grabW,
                dividerHit: new ResizeHandleHit("Split"),
                dividerColor: Split.IsDragging ? ViewerTheme.Palette.Accent : ViewerTheme.Palette.SeparatorStrong);
            RenderLayout(divider, area, scale: DesignScale.One);
        }

        /// <summary>
        /// Names the two halves, on the side of the divider each one occupies.
        /// </summary>
        /// <remarks>
        /// Drawn AFTER the divider so it is never overdrawn, and at the top of the image pane rather
        /// than beside the handle, so the labels do not move while the divider is being dragged --
        /// text that slides under the cursor is harder to read at exactly the moment it is wanted.
        /// </remarks>
        private void RenderSplitLabels(in RectF32 area, float splitX, ViewerState state)
        {
            if (string.IsNullOrEmpty(FontPath))
            {
                return;
            }

            var gap = BaseSplitLabelGap * DpiScale;
            if (Split.HostNamesHalves)
            {
                // Only the divider itself travels then, and the gap covers its line.
                Split.SetLabelExtents(gap, gap);
                return;
            }

            var (leftText, rightText) = Split.HalfLabels(DisplayControls.FromState(state),
                pixelsEnhanced: state.IsEnhanced);
            var fontSize = ToolbarFontSize;
            var top = area.Y + PanelPadding;

            // Right-aligned into the left half, left-aligned into the right half, so each label sits
            // against the divider it belongs to and reads as attached to its own side.
            //
            // A label is DROPPED when its own half is too narrow to hold it, rather than clamped into
            // the pane. Clamping alone put the left label across the divider, where the right label's
            // backing then painted over its tail and left a fragment ("Pi | Live") that reads as a
            // rendering fault. Half a name is worse than no name: the whole point is to say which side
            // is which, and a truncated one says something else.
            var leftW = LabelWidth(leftText, fontSize);
            var rightW = LabelWidth(rightText, fontSize);

            // How far each label reaches from the divider, handed to the control so a DRAG can repaint
            // the strip they actually occupy. Reported BEFORE the fit checks below, and so regardless of
            // whether either is drawn: the frame where a label stops fitting its half is exactly the one
            // that has to erase it. This is the number that used to be guessed at 220 design units --
            // see SplitCompareController.SetLabelExtents.
            Split.SetLabelExtents(gap + leftW, gap + rightW);

            // A label is DROPPED when its own half is too narrow to hold it, rather than clamped into
            // the pane -- see the remarks above.
            if (splitX - gap - leftW >= area.X + PanelPadding)
            {
                DrawSplitLabel(leftText, area, splitX - gap - leftW, top, fontSize);
            }

            if (splitX + gap + rightW <= area.Right - PanelPadding)
            {
                DrawSplitLabel(rightText, area, splitX + gap, top, fontSize);
            }
        }

        // The row under the labels that chooses what a planetary split compares. It does not hang on them, nor on the divider: a host may name the
        // halves itself, and a split on over a stack whose chosen comparison cannot show (a dim option, or its image still being built) draws no
        // divider, but without the row the dimmed option and its reason could never be reached again and the user could not choose another.
        private void RenderPlanetaryChoiceRow(in RectF32 area)
        {
            if (Split.IsOn && Split.OnStackView && !string.IsNullOrEmpty(FontPath))
            {
                var fontSize = ToolbarFontSize;
                RenderPlanetaryChoice(area, area.Y + PanelPadding + SplitLabelHeight(fontSize) + PanelPadding, fontSize);
            }
        }

        private const string SplitSharpeningHit = "SplitSharpening";
        private const string SplitRawVsStackHit = "SplitRawVsStack";
        private const string SplitLiveVsFullHit = "SplitLiveVsFull";

        // Which planetary comparison the split shows (#1883): a declared choice, in the labels' area and only while the split is on over a
        // stack view. An option that cannot compare is dimmed with its reason (AvailabilityOf, the rule the divider and the A | B button
        // read). Arranged in device pixels at DesignScale.One, as the divider is, and centred on the pane so it does not move with the line.
        // The choice is the controller's, per viewer, and never saved.
        private void RenderPlanetaryChoice(in RectF32 area, float top, float fontSize)
        {
            if (!Split.IsOn || !Split.OnStackView || _state is not { } state)
            {
                return;
            }

            ReadOnlySpan<Layout.ButtonGroupOption<SplitCompare>> choices =
            [
                ChoiceOption(SplitCompare.Unsharpened, "Sharpening", SplitSharpeningHit),
                ChoiceOption(SplitCompare.RawVsStack, "Raw | Stack", SplitRawVsStackHit),
                ChoiceOption(SplitCompare.LiveVsFull, $"{Split.PeerName} | {Split.OwnName}", SplitLiveVsFullHit),
            ];
            var pad = PanelPadding;
            var style = PlanetaryChoiceStyle(DpiScale) with { Gap = pad }; // each segment as wide as its own label: the engine measures it
            var group = Layout.Builder.ButtonGroup(choices, Split.Mode, mode =>
            {
                Split.ChoosePlanetary(mode);
                state.NeedsRedraw = true;
            }, style, fontSize);
            var ctx = MeasureContext(scale: DesignScale.One);
            var size = Layout.Engine.Measure(group, new Layout.Size<float>(area.Width, float.MaxValue), ctx);
            if (size.Width > area.Width - pad * 2f)
            {
                return; // a pane too narrow for it: the labels alone, as they drop when they do not fit
            }

            LastPlanetaryChoiceRect = new RectF32(area.X + (area.Width - size.Width) / 2f, top, size.Width, size.Height);
            RenderLayout(group, LastPlanetaryChoiceRect, scale: DesignScale.One);
        }

        private Layout.ButtonGroupOption<SplitCompare> ChoiceOption(SplitCompare mode, string label, string hit)
        {
            var (available, reason) = Split.AvailabilityOf(mode, HasBeforeImageTextures, _cropActive);
            return new Layout.ButtonGroupOption<SplitCompare>(mode, label)
            {
                Hit = new HitResult.ButtonHit(hit),
                DisabledReason = available ? null : reason,
            };
        }

        /// <summary>Where the planetary choice was last drawn (empty while it is not shown): for tests and damage.</summary>
        internal RectF32 LastPlanetaryChoiceRect { get; private set; }

        // One height for the label chip, which the planetary choice below it reads too, so the two cannot drift apart.
        private float SplitLabelHeight(float fontSize) => fontSize + PanelPadding;

        private float LabelWidth(string text, float fontSize) => MeasureText(text, fontSize) + PanelPadding * 2f;

        private void DrawSplitLabel(string text, in RectF32 area, float desiredX, float top, float fontSize)
        {
            var w = LabelWidth(text, fontSize);
            var h = SplitLabelHeight(fontSize);
            // A floor only -- the caller has already refused to draw a label that does not fit its own
            // half, so this just guarantees a sane rect for the degenerate pane sizes.
            var x = Math.Clamp(desiredX, area.X + PanelPadding, MathF.Max(area.X + PanelPadding, area.Right - w - PanelPadding));

            // Same backing as the toolbar tooltip -- a label over a bright star field is unreadable
            // without one, and matching an existing surface keeps it from looking like new chrome.
            FillRect(x, top, w, h, ViewerTheme.Palette.PanelBg);
            DrawText(text, x + PanelPadding, top + (h - fontSize) / 2f, fontSize, SplitLabelText);
        }
        // -----------------------------------------------------------------------
        // Text helpers
        // -----------------------------------------------------------------------

        /// <summary>The fill a section heading draws its rule into.</summary>
        private const string SectionRuleKey = "SectionRule";

        // The rule sits on the text's optical middle rather than its baseline, half an em down the row the fill is laid
        // out in, so it reads as continuing through the words instead of underlining them; and only when it is at least
        // an em long. A line at a fraction of the em is not a node the engine places, since a fill is as tall as its row.
        // Dimmed: a rule at full heading strength competes with the heading it is separating.
        private void DrawSectionRule(Layout.Content.Fill fill, RectF32 rect)
        {
            if (DrawGradeMark(fill, rect))
            {
                return;
            }
            if (fill.Key == SectionRuleKey && rect.Width >= FontSize)
            {
                var color = ViewerTheme.Palette.HeaderText;
                var rule = new RGBAColor32(color.Red, color.Green, color.Blue, (byte)(color.Alpha / 2));
                var ruleY = MathF.Round(rect.Y + FontSize * 0.5f);
                DrawLine(rect.X, ruleY, rect.Right, ruleY, rule);
            }
        }

        /// <summary>
        /// Measures the width of text in pixels.
        /// </summary>
        protected float MeasureText(string text, float fontSize)
        {
            if (string.IsNullOrEmpty(FontPath))
            {
                return text.Length * fontSize * 0.6f;
            }

            return Renderer.MeasureText(text.AsSpan(), FontPath, fontSize).Width;
        }

        /// <summary>
        /// Draws a single line of text at the given screen position, left/top-aligned.
        /// The destination rect spans to the viewport's right edge so the text is never
        /// clipped horizontally; vertical extent is one line height (fontSize * 1.3).
        /// This is the viewer's only string-overload text helper -- chrome colours come
        /// from <see cref="ViewerTheme"/> or the local state-colour fields.
        /// </summary>
        protected void DrawText(string text, float screenX, float screenY, float fontSize, RGBAColor32 color)
        {
            if (string.IsNullOrEmpty(FontPath))
            {
                return;
            }

            var lh = (int)(fontSize * 1.3f);
            var rect = new RectInt(
                new PointInt((int)(screenX + Width), (int)screenY + lh),
                new PointInt((int)screenX, (int)screenY));
            Renderer.DrawText(text.AsSpan(), FontPath, fontSize, color, rect, TextAlign.Near, TextAlign.Near);
        }

    }
}
