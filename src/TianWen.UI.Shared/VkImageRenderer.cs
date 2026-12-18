using System;
using DIR.Lib;
using SharpAstro.Raster;
using SdlVulkan.Renderer;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;

namespace TianWen.UI.Shared;

/// <summary>
/// Vulkan implementation of the FITS image viewer.
/// Extends <see cref="ImageRendererBase{TSurface}"/> with Vulkan-specific GPU rendering
/// via <see cref="VkFitsImagePipeline"/>.
/// </summary>
public class VkImageRenderer : ImageRendererBase<VulkanContext>, IDisposable
{
    private readonly VkRenderer _renderer;
    private readonly VkFitsImagePipeline _fitsPipeline;

    private HistogramDisplay? _histogramDisplay;
    // The statistics the display last took, by REFERENCE: a new array is new statistics (take its bins),
    // the same one again is a sequence playing on top of one frame's statistics (re-bin the pixels).
    private ImageHistogram[]? _histogramStatistics;
    private StretchMode? _histogramLastStretchMode;
    private float _histogramLastNormFactor;

    /// <summary>
    /// Grid spacing options in arcseconds, from fine to coarse.
    /// Must match the base class for WCS grid shader parameters.
    /// </summary>
    private static readonly double[] GridSpacingsArcsec =
    [
        1, 2, 5, 10, 15, 30,                           // sub-arcminute
        60, 120, 300, 600, 900, 1800,                   // arcminutes
        3600, 7200, 18000, 36000, 90000, 180000,        // degrees
    ];

    public VkImageRenderer(VkRenderer renderer, uint width, uint height) : base(renderer)
    {
        _renderer = renderer;
        Width = width;
        Height = height;
        _fitsPipeline = new VkFitsImagePipeline(renderer.Surface);
        ResolveFontPath();
    }

    /// <inheritdoc />
    protected override int MaxTextureDimension => (int)Math.Min(_renderer.Context.MaxImageDimension2D, int.MaxValue);

    /// <summary>A stuck GPU: the one-shot upload gave up waiting, or was not submitted because the device
    /// was already known stuck (<see cref="VulkanDevice.ExecuteOneShot"/>). Worth asking again once it
    /// takes work.</summary>
    protected override bool IsGpuTimeout(Exception ex) => ex is Vortice.Vulkan.VkException { Result: Vortice.Vulkan.VkResult.Timeout };

    private VkObjectPictures? _pictures;
    private IObjectPictureStore? _pictureStore;

    /// <summary>
    /// Where the selection panel's pictures come from. Set by the host from its services; unset, the panel keeps
    /// its picture slot's dark frame and fetches nothing.
    /// </summary>
    public IObjectPictureStore? PictureStore
    {
        get => _pictureStore;
        set
        {
            _pictureStore = value;
            if (_pictures is { } pictures)
            {
                pictures.Store = value;
            }
        }
    }

    protected override void DrawObjectPicture(in ObjectArticleImage image, RectF32 rect)
    {
        _pictures ??= new VkObjectPictures(_renderer.Context, () =>
        {
            if (CurrentViewerState is { } state)
            {
                state.NeedsRedraw = true;
            }
        }, Logger) { Store = _pictureStore };
        _pictures.Draw(_renderer, image, rect);
    }

    private VkRasterPictures? _rasters;

    /// <inheritdoc />
    public override void DrawRaster(string key, ThumbnailRaster raster, RectF32 rect)
    {
        _rasters ??= new VkRasterPictures(_renderer.Context, () =>
        {
            if (CurrentViewerState is { } state)
            {
                state.NeedsRedraw = true;
            }
        });
        _rasters.Draw(_renderer, key, in raster, rect);
    }

    protected override void OnResize(uint width, uint height)
    {
        _renderer.Resize(width, height);

        // The layer targets are a fixed capacity that must not be reallocated mid-frame, so a
        // resize drops them and the next frame re-ensures them at the new pane size.
        if (_renderer.CachedLayerTargetReady)
        {
            _renderer.ReleaseCachedLayerTargets();
        }
        _layerCapacityW = 0;
        _layerCapacityH = 0;
    }

    // ---- cached image layer (see ImageRendererBase.CachedLayer.cs) ----

    /// <summary>The size the targets were allocated at. The renderer allocates once and answers any
    /// smaller request out of the same texture, so the request that first succeeds IS the capacity
    /// until <see cref="OnResize"/> releases the targets; the renderer itself does not expose it.</summary>
    private int _layerCapacityW;
    private int _layerCapacityH;

    /// <inheritdoc/>
    protected override int CachedLayerSlotCount => _renderer.CachedLayerSlotCount;

    /// <inheritdoc/>
    protected override int CachedLayerSlotIndex => _renderer.CachedLayerSlot;

    /// <inheritdoc/>
    protected override bool TryEnsureCachedLayerTargets(int width, int height, out int capacityWidth, out int capacityHeight)
    {
        var fresh = !_renderer.CachedLayerTargetReady;
        var ok = _renderer.EnsureCachedLayerTargets((uint)width, (uint)height);
        if (ok && fresh)
        {
            _layerCapacityW = width;
            _layerCapacityH = height;
        }
        capacityWidth = _layerCapacityW;
        capacityHeight = _layerCapacityH;
        return ok;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <b>Cleared to the pane's own ground, not to black.</b> This layer covers the WHOLE pane, so
    /// its clear colour is what shows everywhere the picture does not reach -- which makes it the
    /// letterbox, and the letterbox has a stated colour (<see cref="ImageRendererBase{TSurface}.CanvasBackground"/>,
    /// 0x1a1a1a in tianwen-fits and 0x121218 in the GUI, each matching the colour its host clears the
    /// window to). Hard-coded black here meant the ground CHANGED with the cache: black while the
    /// layer was in use, the canvas colour on every path that declines it (the A/B split, the sky
    /// behind the frame, the first frame after a load). Reported on auto-crop, which is simply where
    /// it becomes obvious -- cropping shrinks the picture, so there is suddenly enough letterbox to
    /// see the difference in.
    /// </remarks>
    protected override bool TryBeginCachedLayerPass(int width, int height)
        => _renderer.BeginCachedLayer((uint)width, (uint)height, CanvasBackground);

    /// <inheritdoc/>
    protected override void EndCachedLayerPass() => _renderer.EndCachedLayer();

    /// <inheritdoc/>
    protected override void RegisterFrameRollback(Action rollback)
        => _renderer.Context.OnFrameDropped(_renderer.CurrentCommandBuffer, rollback);

    /// <inheritdoc/>
    protected override bool TryDrawCachedLayer(int slot, float x, float y, float w, float h,
        float u0, float v0, float u1, float v1)
    {
        if (!_renderer.IsCachedLayerSlotRendered(slot))
        {
            return false;
        }

        _renderer.DrawTextureRegion(_renderer.CachedLayerDescriptorSet(slot), x, y, w, h, u0, v0, u1, v1);
        return true;
    }

    public override void UploadImageTexture(ReadOnlySpan<float> data, int channel, int imageWidth, int imageHeight)
    {
        _fitsPipeline.UploadChannelTexture(data, channel, imageWidth, imageHeight);
    }

    /// <summary>The pipeline carries a per-channel texel format and recreates on a change, so an 8-bit
    /// channel becomes an <c>R8Unorm</c> texture at a quarter of the device memory. Overriding this at
    /// all is what declares the capability, so there is no flag to keep in step with it.</summary>
    protected override bool TryUploadImageTexture(ReadOnlySpan<byte> data, int channel, int imageWidth, int imageHeight)
    {
        _fitsPipeline.UploadChannelTexture(data, channel, imageWidth, imageHeight);
        return true;
    }

    protected override void UploadStarTexture(ReadOnlySpan<float> data, int channel, int imageWidth, int imageHeight)
        => _fitsPipeline.UploadStarTexture(data, channel, imageWidth, imageHeight);

    protected override void ReleaseStarTextures() => _fitsPipeline.ReleaseStarTextures();

    protected override void ReleaseUnusedChannelTextures(int liveSlotCount)
    {
        _fitsPipeline.ReleaseChannelTexturesFrom(liveSlotCount);
    }

    /// <summary>Hands the pipeline's staging buffer back after a document load. See
    /// <see cref="VkFitsImagePipeline.TrimStagingBuffer"/> for why this is caller-driven.</summary>
    protected override void TrimUploadScratch()
    {
        _fitsPipeline.TrimStagingBuffer();
    }

    public override void UploadHistogramData(IPreviewSource source)
    {
        var stats = source.ChannelStatistics;
        var channels = Math.Min(stats.Length, 3);

        // Recycle to avoid per-frame GC pressure: only allocate when the channel count changes. NEW
        // statistics for the same channels -- a live feed's next exposure, the next file -- are taken in
        // place, whatever their bin count (HistogramDisplay.Refresh grows its buffer only past the widest
        // yet); this used to rebuild the display whenever the bin count moved, which for a raw frame is
        // every time its peak does. For a multi-frame sequence, whose statistics stay those of one frame,
        // refresh the existing display's raw bins IN PLACE from the current frame so the histogram tracks
        // playback while the cached stretch stats stay fixed -- per-frame-accurate, zero allocation. A
        // still image keeps its frame-0 bins (re-binning the same pixels would be wasted work).
        if (_histogramDisplay is null || _histogramDisplay.ChannelCount != channels)
        {
            _histogramDisplay = new HistogramDisplay(stats);
        }
        else if (!ReferenceEquals(stats, _histogramStatistics))
        {
            _histogramDisplay.Refresh(stats);
        }
        else if (source.FrameCount > 1 && !IsCfaMosaicSource(source))
        {
            var n = Math.Min(_histogramDisplay.ChannelCount, source.ChannelCount);
            for (var c = 0; c < n; c++)
            {
                _histogramDisplay.UpdateRawBins(c, source.GetChannelData(c));
            }
        }

        _histogramStatistics = stats;
        _histogramLastStretchMode = null; // force re-upload on next render
    }

    /// <summary>
    /// A Bayer mosaic carried as ONE plane, whose <see cref="IPreviewSource.ChannelStatistics"/> are
    /// nonetheless three -- R, G and B taken over their own photosites on the mosaic in place.
    /// </summary>
    /// <remarks>
    /// The per-frame raw-bin refresh cannot serve that shape and must sit it out. It pairs display
    /// channel c with <c>GetChannelData(c)</c>, which here is a flat walk of the whole interleaved
    /// mosaic, so the loop bound <c>min(3, 1)</c> wrote every colour's photosites into the slot that
    /// MEANS red and left green and blue on their frame-0 bins: one wrong curve and two stale ones,
    /// all three plausible enough to read as a live histogram. Sitting it out keeps the frame-0 bins,
    /// which are at least the three colours they claim to be, until <see cref="HistogramDisplay"/>
    /// gains a CFA-aware update that walks one phase per channel (docs/todo/ui.md).
    /// </remarks>
    private static bool IsCfaMosaicSource(IPreviewSource source)
        => source.ChannelCount == 1 && source.SensorType is not SensorType.Monochrome;

    protected override HistogramDisplay? GetHistogramDisplay() => _histogramDisplay;

    /// <summary>
    /// Recomputes display bins via <see cref="HistogramDisplay"/> and uploads to Vulkan textures.
    /// </summary>
    private void UpdateHistogramTextures(StretchUniforms stretch)
    {
        if (_histogramDisplay is null) return;

        _histogramLastStretchMode = stretch.Mode;
        _histogramLastNormFactor = stretch.NormFactor;

        _histogramDisplay.Recompute(
            stretch.Mode, stretch.NormFactor,
            stretch.Pedestal, stretch.Shadows, stretch.Midtones, stretch.Rescale);

        for (var c = 0; c < _histogramDisplay.ChannelCount; c++)
        {
            _fitsPipeline.UploadHistogramTexture(_histogramDisplay.GetDisplayBins(c), c);
        }
    }

    protected override void RenderImageQuad(IPreviewSource? source, ViewerState state,
        in DisplayRendition rendition, WCS? gridWcs,
        float left, float top, float right, float bottom, uint projW, uint projH,
        RenditionSlot slot, bool sampleBeforeChannels)
    {
        // The pre-enhance pixels the split's left half can show have no stars plate of theirs to screen.
        WriteImageUniforms(source, state, rendition, gridWcs, slot, starScreen: StarScreenActive && !sampleBeforeChannels);

        _fitsPipeline.RecordImageDraw(
            _renderer.CurrentCommandBuffer,
            _renderer.Surface,
            left: left,
            top: top,
            right: right,
            bottom: bottom,
            projW: projW,
            projH: projH,
            uboSlot: (int)slot,
            sampleBeforeChannels: sampleBeforeChannels);
    }

    /// <summary>
    /// The uniform half of <see cref="RenderImageQuad"/> on its own, so the cached-layer decision
    /// can ask whether the shader input moved BEFORE committing to a draw. Writing the UBO is a
    /// memcpy into mapped memory; it records no GPU work, so an extra write costs nothing.
    /// </summary>
    protected override bool TryWriteImageUniforms(IPreviewSource? source, ViewerState state,
        in DisplayRendition rendition, WCS? gridWcs, RenditionSlot slot)
    {
        WriteImageUniforms(source, state, rendition, gridWcs, slot, starScreen: StarScreenActive);
        return true;
    }

    /// <inheritdoc/>
    protected override bool ImageShaderInputChanged(RenditionSlot slot)
        => _fitsPipeline.StretchUboChanged((int)slot);

    /// <param name="uboSlotOverride">Which UBO slot to write, when it is not the rendition's own --
    /// the pane-wide grid pass has a slot of its own so it cannot disturb the image draw already
    /// recorded against slot 0.</param>
    /// <param name="gridModeOverride">2 for the grid-only pass; -1 to derive it from
    /// <paramref name="gridWcs"/> as an image draw does.</param>
    private void WriteImageUniforms(IPreviewSource? source, ViewerState state,
        in DisplayRendition rendition, WCS? gridWcs, RenditionSlot slot,
        int uboSlotOverride = -1, int gridModeOverride = -1, bool starScreen = false)
    {
        // Everything below reads the RENDITION, never state.Curves*/Hdr* directly: the split's
        // comparison half is a pinned snapshot of those dials, so reading state here would leak the
        // live values into the pinned half and the two would differ only in stretch.
        var stretch = rendition.Stretch;
        var bgLevel = source is not null
            ? stretch.ComputePostStretchBackground(source.PerChannelBackground, source.LumaBackground)
            : 0.15f;

        // WCS grid parameters
        var gridMode = gridModeOverride >= 0 ? gridModeOverride : (gridWcs is not null ? 1 : 0);
        float gridSpacingRA = 0f, gridSpacingDec = 0f, gridLineWidth = 0f;
        float crPix1 = 0f, crPix2 = 0f, crValRA = 0f, crValDec = 0f;
        Span<float> cdMatrix = stackalloc float[4];

        if (gridWcs is { } gw)
        {
            var pixelScaleArcsec = gw.PixelScaleArcsec;

            // The pane comes from the ONE arranged layout. This used to re-derive it as projW/projH
            // minus the chrome widths, which duplicated what ComputeLayout already knows and was wrong
            // three ways: it subtracts a toolbar and status bar even under HideChrome, where neither is
            // drawn (every embedded preview in the GUI), it ignores the histogram and SER transport
            // strips that also shrink the pane, and it quietly tied grid spacing to the PROJECTION dims
            // -- so drawing this same quad into a differently sized target would change the spacing for
            // no reason the caller could see.
            var pane = ImageAreaRect;
            var viewImagePixels = MathF.Min(pane.Width, pane.Height) / state.Zoom;
            var viewArcsec = viewImagePixels * pixelScaleArcsec;
            var spacingArcsec = GridSpacingsArcsec[^1];
            foreach (var candidate in GridSpacingsArcsec)
            {
                if (candidate >= viewArcsec / 8.0)
                {
                    spacingArcsec = candidate;
                    break;
                }
            }

            var spacingRad = (float)(spacingArcsec / 3600.0 * (Math.PI / 180.0));
            var spacingRArad = (float)(spacingArcsec / 3600.0 / 15.0 * (Math.PI / 12.0));
            gridSpacingRA = spacingRArad;
            gridSpacingDec = spacingRad;
            gridLineWidth = (float)(1.5 * pixelScaleArcsec / state.Zoom / 3600.0 * (Math.PI / 180.0));

            crPix1 = (float)gw.CRPix1;
            crPix2 = (float)gw.CRPix2;
            crValRA = (float)(gw.CenterRA * (Math.PI / 12.0));
            crValDec = (float)(gw.CenterDec * (Math.PI / 180.0));

            var degToRad = (float)(Math.PI / 180.0);
            cdMatrix[0] = (float)gw.CD1_1 * degToRad;
            cdMatrix[1] = (float)gw.CD2_1 * degToRad;
            cdMatrix[2] = (float)gw.CD1_2 * degToRad;
            cdMatrix[3] = (float)gw.CD2_2 * degToRad;
        }

        var cmd = _renderer.CurrentCommandBuffer;

        _fitsPipeline.UpdateStretchUBO(
            cmd,
            channelCount: ChannelTextureCount,
            stretchMode: (int)stretch.Mode,
            normFactor: stretch.NormFactor,
            curvesBoost: rendition.CurvesBoost,
            curvesMidpoint: bgLevel,
            hdrAmount: rendition.HdrAmount,
            hdrKnee: rendition.HdrKnee,
            pedestal: (stretch.Pedestal.R, stretch.Pedestal.G, stretch.Pedestal.B),
            shadows: (stretch.Shadows.R, stretch.Shadows.G, stretch.Shadows.B),
            midtones: (stretch.Midtones.R, stretch.Midtones.G, stretch.Midtones.B),
            highlights: (stretch.Highlights.R, stretch.Highlights.G, stretch.Highlights.B),
            rescale: (stretch.Rescale.R, stretch.Rescale.G, stretch.Rescale.B),
            whiteBalance: (stretch.WhiteBalance.R, stretch.WhiteBalance.G, stretch.WhiteBalance.B),
            bgNeutralization: (stretch.BackgroundNeutralization.R, stretch.BackgroundNeutralization.G, stretch.BackgroundNeutralization.B),
            // A spline with no knots is no curve, as the CPU render reads it (hasLut); the shader would read zeros.
            curvesMode: rendition.CurveSpan.IsEmpty ? 0 : rendition.CurvesMode,
            curveData: rendition.CurveSpan,
            gridMode: gridMode,
            gridSpacingRA: gridSpacingRA,
            gridSpacingDec: gridSpacingDec,
            gridLineWidth: gridLineWidth,
            imageW: ImageWidth,
            imageH: ImageHeight,
            crPix1: crPix1,
            crPix2: crPix2,
            crValRA: crValRA,
            crValDec: crValDec,
            cdMatrix: cdMatrix,
            imageSource: (VkFitsImagePipeline.ImageSource)ImageSourceMode,
            bayerOffsetX: BayerOffsetX,
            bayerOffsetY: BayerOffsetY,
            lumaWeights: (stretch.LumaWeights.R, stretch.LumaWeights.G, stretch.LumaWeights.B),
            lumaStretch: (stretch.LumaStretch.Shadow, stretch.LumaStretch.Midtones, stretch.LumaStretch.Rescale),
            lumaBlend: stretch.LumaBlend,
            normalizeScale: stretch.NormalizeScale,
            debayerMode: RawBayerDebayerMode,
            // Zoom is screen pixels per image pixel in the quad's own coordinates, so its inverse is
            // how many mosaic texels a screen pixel covers -- what the shader demosaics per below 100%.
            texelsPerPixel: state.Zoom > 0f ? 1f / state.Zoom : 1f,
            finishContrast: stretch.FinishContrast,
            finishSaturation: stretch.FinishSaturation,
            // The star split's curve parameter (ScreenedStars.CurveParameter: the asinh's beta for the dial's stretch factor, or
            // the Star Stretch's 3^amount) and its method; 0 screens nothing.
            starBeta: starScreen && source is AstroImageDocument { StarSplit: not null } split
                ? split.StarSplit.ScreenFor(rendition).CurveParameter : 0f,
            starMethod: rendition.StarMethod,
            starSaturation: rendition.StarSaturation,
            backgroundSky: stretch.BackgroundSky,
            slot: uboSlotOverride >= 0 ? uboSlotOverride : (int)slot);
    }

    /// <inheritdoc/>
    public override bool HasBeforeImageTextures => _fitsPipeline.HasBeforeChannels;

    /// <inheritdoc />
    public override (int Width, int Height) BeforeImageSize
        => (_fitsPipeline.BeforeChannelWidth, _fitsPipeline.BeforeChannelHeight);

    /// <inheritdoc/>
    public override long BeforeImageTextureBytes => _fitsPipeline.BeforeChannelBytes;

    /// <inheritdoc/>
    public override bool TryRetainImageTexturesAsBefore() => _fitsPipeline.TryRetainChannelsAsBefore();

    /// <inheritdoc/>
    public override void ReleaseBeforeImageTextures() => _fitsPipeline.ReleaseBeforeChannels();

    /// <inheritdoc/>
    public override bool TryUploadBeforeImageChannel(ReadOnlySpan<float> data, int slot, int width, int height)
        => _fitsPipeline.TryUploadBeforeChannel(data, slot, width, height);

    protected override void RenderHistogramQuad(StretchUniforms stretch,
        HistogramDisplay histogram, ViewerState state,
        float left, float top, float right, float bottom, uint projW, uint projH)
    {
        // Recompute histogram textures when stretch mode changes
        if (stretch.Mode != _histogramLastStretchMode || stretch.NormFactor != _histogramLastNormFactor)
        {
            UpdateHistogramTextures(stretch);
        }

        var cmd = _renderer.CurrentCommandBuffer;

        _fitsPipeline.UpdateHistogramUBO(
            cmd,
            channelCount: histogram.ChannelCount,
            logPeak: histogram.LogPeak,
            linearPeak: histogram.LinearPeak,
            logScale: state.HistogramLogScale);

        _fitsPipeline.RecordHistogramDraw(
            cmd,
            _renderer.Surface,
            left: left,
            top: top,
            right: right,
            bottom: bottom,
            projW: projW,
            projH: projH);
    }

    /// <inheritdoc/>
    protected override void RenderPaneWideGrid(in WCS wcs, RectF32 pane,
        float imageLeft, float imageTop, float imageWidth, float imageHeight)
    {
        if (CurrentViewerState is not { } state)
        {
            return;
        }

        // The SAME uniform writer the image quad's grid goes through -- same spacing ladder, same
        // line width, same WCS -- so the two halves of one grid cannot drift. Only two things differ:
        // the slot (its own, because the GPU reads a UBO at execute time) and the grid mode, which
        // tells the shader to emit the grid and nothing else.
        //
        // The rendition's stretch fields are written and never read: mode 2 returns before any of the
        // image path runs. Passing the live one anyway costs nothing and keeps this a plain call.
        WriteImageUniforms(CurrentPreviewSource, state, DisplayRendition.FromState(default, state), wcs,
            RenditionSlot.Live,
            uboSlotOverride: VkFitsImagePipeline.UboSlotPaneGrid,
            gridModeOverride: 2);

        _fitsPipeline.RecordPaneGridDraw(_renderer.CurrentCommandBuffer, _renderer.Context,
            pane.X, pane.Y, pane.X + pane.Width, pane.Y + pane.Height,
            imageLeft, imageTop, imageWidth, imageHeight,
            Width, Height);
    }

    protected override void DrawEllipseOverlay(float cx, float cy,
        float semiMajor, float semiMinor, float angleRad, RGBAColor32 color, float thickness)
        => VkOverlayShapes.DrawEllipse(_renderer, DpiScale, cx, cy, semiMajor, semiMinor, angleRad, color, thickness);

    protected override void DrawCrossOverlay(float cx, float cy, float armLength, RGBAColor32 color)
        => VkOverlayShapes.DrawCross(_renderer, DpiScale, cx, cy, armLength, color);

    protected override void DrawLineOverlay(float x0, float y0, float x1, float y1, RGBAColor32 color, float thickness)
        => _renderer.DrawLine(x0, y0, x1, y1, color, Math.Max(1, (int)(thickness * DpiScale)));

    public void Dispose()
    {
        _fitsPipeline.Dispose();
        _pictures?.Dispose();
        _rasters?.Dispose();
    }
}
