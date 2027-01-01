using System;
using System.Collections.Immutable;
using System.Diagnostics;
using TianWen.Lib.Geometry;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Return value of <see cref="MasterPostProcessor.WriteMasterAsync"/>:
/// the (possibly updated) <see cref="IntegrationResult"/> after MaxValue
/// + focal-length backfill, the WCS produced by plate-solve (null when
/// no catalog DB was supplied or the solve failed), and the SPCC outcome of
/// the preview render (null when no preview was rendered or SPCC was skipped)
/// so the CLI can print the deterministic <c>[stack] ... SPCC=...</c> summary.
/// Named record rather than a tuple so callers can deconstruct or assert by
/// field name.
/// </summary>
/// <param name="Result">The integration, its master in the scale that was written.</param>
/// <param name="SolvedWcs">Where the master lies on the sky; null where no solve found it.</param>
/// <param name="Spcc">What the white balance was solved from; null where none was.</param>
/// <param name="EnhanceFailure">Why the enhance that was asked for wrote nothing; null where it wrote its files, or was not asked for.</param>
internal readonly record struct MasterWriteResult(IntegrationResult Result, WCS? SolvedWcs, SpccDiagnostics? Spcc, string? EnhanceFailure = null);

/// <summary>
/// Post-integration disk side-effects: MaxValue header fix-up, plate-solve
/// against an in-process catalog DB, focal-length backfill from the solved
/// pixel scale, and the master FITS + autocrop FITS writes. Pulled out of
/// <see cref="StackingPipeline"/> so the orchestrator stays focused on
/// scan/register/integrate. The autocrop variant always uses the supplied
/// intersection rectangle and shifts the WCS CRPIX so the cropped FITS
/// still maps to the same sky coordinates.
/// </summary>
internal sealed class MasterPostProcessor(ILogger logger, ICelestialObjectDB? catalogDb, SharpenPipeline? sharpenPipeline = null, IProgress<EnhanceProgress>? enhanceProgress = null)
{
    /// <summary>
    /// How the master's pictures are coloured, which its files then state too (<see cref="ImageMeta.Colours"/>); <see cref="PictureColours.Auto"/>
    /// states nothing and shows the balance measured from the stars. A palette for two lines is a look for a filter that passes hydrogen and oxygen,
    /// so a master taken through a broadband one keeps its measured colours and the log says so.
    /// </summary>
    public PictureColours Colours { get; init; }

    /// <summary>What the master's balance holds to be white; null goes by the filter (<see cref="ColourWhite.For"/>). An inherited balance is brought to it.</summary>
    public ColourWhite? White { get; init; }

    /// <summary>The crop step of <see cref="WriteMasterAsync"/>: the stack's own rule, beside the outline the registration states.</summary>
    internal static PixelRect StackCrop(Image master, PixelRect outline, Image? coverage, ILogger? logger = null)
        => MasterAutoCrop.Scan(master, outline, coverage, MasterAutoCropRule.ForStack, logger).Rect;

    /// <summary>
    /// <paramref name="result"/> with its master, and its standard error with it, divided into [0, 1] as it is written; the very same one where nothing stands above 1.
    /// </summary>
    internal static IntegrationResult OnUnitScale(IntegrationResult result, ILogger logger)
    {
        var master = result.Master;
        // Every strategy labels its master with its OBSERVED peak and no sensor full scale
        // (IntegratedMaster.Labelled), and normalises each frame so a channel's sky median lands on NormalizationTarget (0.5) with nothing dividing back, so a
        // star sits tens of times above it: 61.7 on the 10P/Tempel 2 master from the tile
        // strategy, 62.0 from the per-colour drizzle. Before those labels were true this step
        // re-tagged such a master MaxValue = 1 on the belief its data were already in [0, 1], and
        // the file claimed DATAMAX = 1 over pixels up to 62, which the viewer clipped flat.
        // ScaleFloatValuesToUnitCeiling divides by the canonical UnitScaleDivisor (the observed
        // peak here), one scalar for every channel, so colour and the sky-to-star ratio survive.
        // It is NOT ScaleFloatValuesToUnit, whose question is "are these samples ADU?" and which
        // therefore leaves a peak up to 2.0 alone (flat-division overshoot); a layer normalised to a
        // sky of 0.5 can peak at 1.5, and that question wrote it with DATAMAX 1.5. It returns NEW
        // planes: a comet run still holds this integration and builds its composite from it after
        // the master is written, in integration units.
        // The reference check asks "did it divide?", for the log line and the result record; nothing
        // is released on it.
        var divisor = master.UnitScaleDivisor;
        var scaled = master.ScaleFloatValuesToUnitCeiling();
        if (ReferenceEquals(scaled, master))
        {
            return result;
        }

        logger.LogInformation("  master peak {Peak:G4} scaled into [0, 1]", master.MaxValue);
        // The standard error is in the master's units, so it is divided by the same one scalar.
        return result with
        {
            Master = scaled,
            StandardError = result.StandardError is { } se ? StandardErrorPlane.Scaled(se, 1f / divisor) : null,
        };
    }

    /// <summary>
    /// Writes <paramref name="result"/>'s master FITS to <paramref name="masterPath"/>
    /// (with WCS if plate-solve succeeds), plus a sibling <c>_autocrop.fits</c>
    /// when <paramref name="autocropRect"/> is a proper sub-rectangle of the
    /// master. When <paramref name="enhance"/> is set and a <see cref="SharpenPipeline"/>
    /// was supplied, also writes <c>_sharpened.fits</c> + (when autocrop is
    /// active) <c>_sharpened_autocrop.fits</c> sibling files; the raw masters
    /// are never replaced. Returns the (possibly updated)
    /// <see cref="IntegrationResult"/> -- the master may have been scaled into
    /// <c>[0, 1]</c> by its observed peak (a new image; <paramref name="result"/>'s
    /// own master is never modified), and its focal length and MaxValue backfilled.
    /// <para>A mosaic (<see cref="AlignmentProvenance.IsMosaic"/>) is not cropped: no part of it is reached by every light, and its corners may be empty. Its canvas was laid on the sky, so it
    /// brings its plate solution (<paramref name="solution"/>) and none is looked for.</para>
    /// </summary>
    public async Task<MasterWriteResult> WriteMasterAsync(
        IntegrationResult result,
        string masterPath,
        WCS? searchHint,
        ImageDim? imageDim,
        ImageMeta refMeta,
        PixelRect autocropRect,
        IntegrationStrategyKind strategy,
        bool enhance,
        float enhanceBlend,
        bool splitPlates,
        EnhanceOptions enhanceOptions,
        MasterRenderOutputs outputs,
        MaskedBoostOptions? previewBoost = null,
        float ultraHdrPeakNits = 1000f,
        ColourCalibration? inheritedWhiteBalance = null,
        AlignmentProvenance? alignment = null,
        BitMatrix[]? badPixelMask = null,
        WCS? solution = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        // 0) Bring the master into unit scale, where the caller has not.
        result = OnUnitScale(result, logger);
        var master = result.Master;

        // The master states the area every frame reaches, which its coverage plane cannot say (#2952): the crop below starts from it, and so
        // does whoever opens the file later.
        master = master.WithStackSection(autocropRect);
        if (alignment is { IsMosaic: true })
        {
            // Whoever crops it later has to know that its empty corners are part of it.
            master = master.WithAlignment(alignment);
        }

        var colours = await ColoursForAsync(master, refMeta, ct);
        if (colours is not PictureColours.Auto)
        {
            master = master.WithColours(colours);
        }
        result = result with { Master = master };

        // A balance another master hands on is brought to the white asked for here, so that every use of it below holds the same.
        var inherited = inheritedWhiteBalance is { } given ? await MasterPreviewRenderer.AgainstWhiteAsync(given, White, refMeta, ct) : (ColourCalibration?)null;

        // The registration's intersection, less the holes the coverage plane shows in it: the one auto-crop routine (#2291).
        // Of a mosaic everything is kept, its empty corners too: a crop to the largest full rectangle would cut whole panels off.
        autocropRect = alignment is { IsMosaic: true } ? new PixelRect(0, 0, master.Width, master.Height) : StackCrop(master, autocropRect, result.Coverage, logger);

        // Pre-compute the cropped master once -- reused for the autocrop
        // FITS at the end.
        IntegrationResult? croppedResult = null;
        if (autocropRect.Width > 0 && autocropRect.Height > 0 &&
            (autocropRect.Width < master.Width || autocropRect.Height < master.Height))
        {
            croppedResult = CropIntegrationResult(result, autocropRect);
        }

        // 1) Plate solve against the supplied catalog. The FITS-header
        //    WCS hint tells the solver where to look; without one it asks
        //    the stars alone. When the caller didn't supply a catalog DB we
        //    skip the solve entirely (the master FITS gets written without WCS).
        //
        //    Prefer the autocrop as the plate-solve input. Drizzle's
        //    per-channel coverage map leaves NaN cells around the canvas
        //    edge of the full master, and Image.Downsample (called by
        //    CatalogPlateSolver when pixel scale < 1.5"/px) propagates a
        //    single NaN to its entire 2x2 block, thickening the NaN ring
        //    and poisoning star detection. The autocrop is the
        //    intersection of all channels' non-NaN regions so it's safe
        //    by construction. Translate WCS back to the full canvas at
        //    the end by adding the crop origin to CRPIX.
        //
        //    Guard: only prefer autocrop when it covers >= 40% of the
        //    full canvas AND its smallest side spans >= 0.3 deg of sky.
        //    Below either threshold the cropped FOV may not overlap
        //    enough of the catalog query region (or simply lacks
        //    candidate stars) to converge. Fall back to the full master
        //    in that case -- the Downsample fix above makes that path
        //    correct for narrow NaN rings, and the more general future
        //    case (heavy crop on short-FOV scopes) still has a path.
        WCS? solvedWcs = null;
        PixelRect solveCrop = default;
        if (solution is { } known)
        {
            solvedWcs = known;
            logger.LogInformation("  [plateSolve] the canvas was laid on the sky: RA={RA:F4}h Dec={Dec:F4}°, {Scale:F3}\"/px", known.CenterRA, known.CenterDec, known.PixelScaleArcsec);
            StateFocalLength(known);
        }
        else if (catalogDb is { } db)
        {
            try
            {
                // Idempotent re-entry: the CLI fires InitDBAsync at the
                // start of the stack run so Tycho-2 bulk decode overlaps
                // with scan/register/integrate. By the time we get here
                // it's usually already done (this await returns instantly
                // via the _isInitialized fast path); otherwise we block
                // just long enough for the background task to land. Also
                // observes any exception from the fire-and-forget kick-
                // off so init failures surface here instead of becoming
                // unobserved-task crashes.
                await db.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken: ct);

                var solver = new CatalogPlateSolver(db, logger);
                Image solveImage = master;
                ImageDim? solveImageDim = imageDim;
                if (croppedResult is not null && PreferAutocropForPlateSolve(autocropRect, master, imageDim))
                {
                    solveImage = croppedResult.Master;
                    solveCrop = autocropRect;
                    solveImageDim = imageDim is { } dim
                        ? new ImageDim(dim.PixelScale, autocropRect.Width, autocropRect.Height)
                        : null;
                    logger.LogInformation("  [plateSolve] using autocrop ({W}x{H}) as solver input",
                        autocropRect.Width, autocropRect.Height);
                }
                var psResult = await solver.SolveImageAsync(solveImage, imageDim: solveImageDim, searchOrigin: searchHint, cancellationToken: ct);
                if (psResult.Solution is { } w)
                {
                    // Shift CRPIX back to the full-canvas coordinate
                    // space when the solver ran on the autocrop. The
                    // autocrop's CRPIX is offset by (autocropRect.X,
                    // autocropRect.Y) from the master's pixel grid;
                    // adding the offset puts the reference pixel back
                    // where the full master expects it.
                    solvedWcs = solveCrop is { Width: > 0 }
                        ? w with { CRPix1 = w.CRPix1 + solveCrop.X, CRPix2 = w.CRPix2 + solveCrop.Y }
                        : w;
                    logger.LogInformation("  [plateSolve] RA={RA:F4}h Dec={Dec:F4}° matched={Matched}/{Detected} ({Ms} ms)",
                        w.CenterRA, w.CenterDec, psResult.MatchedStars, psResult.DetectedStars, psResult.Elapsed.TotalMilliseconds);

                    StateFocalLength(w);
                }
                else
                {
                    logger.LogInformation("  [plateSolve] no solution (matched={Matched}/{Detected})",
                        psResult.MatchedStars, psResult.DetectedStars);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning("  [plateSolve] failed: {Type}: {Msg}", ex.GetType().Name, ex.Message);
            }
        }
        else
        {
            logger.LogInformation("  [plateSolve] skipped (no catalog DB supplied)");
        }

        // The autocrop FITS is the same master cropped to the area every frame reaches (autocropRect),
        // WCS CRPIX shifted by the crop offset so plate-solve coords
        // still map to the same sky position.
        WCS? croppedWcs = solvedWcs is { } cw && croppedResult is not null
            ? cw with { CRPix1 = cw.CRPix1 - autocropRect.X, CRPix2 = cw.CRPix2 - autocropRect.Y }
            : null;

        // 2) Write the master FITS with WCS baked into the headers, and beside it the defect mask
        //    this integration applied, which nothing kept before. The autocrop FITS and its maps are written at the same time.
        //    A preview reads the master in memory and changes nothing of it, so the files are written beside it. An enhance takes the
        //    memory for itself, and hours on some computers: they are on the disk before it starts.
        var writing = WriteFilesAsync(masterPath, result, solvedWcs, croppedResult, croppedWcs, autocropRect, strategy, alignment, badPixelMask);
        if (enhance)
        {
            await writing;
        }

        PreviewRender? render = null;
        EnhanceOutcome? enhanced = null;
        try
        {
            // The preview PNG, the Ultra HDR JPEG, and the --split-plates TIFFs are display-side
            // outputs that all need ONE SPCC + bg-neut solve (MasterPreviewRenderer). Build it once
            // when any is requested. croppedWcs (autocrop CRPIX shifted by the crop origin) is
            // shared by the autocrop FITS write, the preview, and the plates.
            var renderPreviewPng = (outputs & MasterRenderOutputs.PreviewPng) != 0;
            var emitUltraHdr = (outputs & MasterRenderOutputs.UltraHdr) != 0;
            var renderer = (renderPreviewPng || emitUltraHdr || splitPlates) ? NewRenderer(colours) : null;
            // The saturation count of THIS run (the stacker's, in memory, cropped as the master is): SPCC's clip gate reads it.
            // Never reloaded from disk, where a sidecar of an earlier run could linger. Absent, the peak gate stands alone.
            var saturationMap = master.ChannelCount >= 3
                ? (croppedResult is not null ? croppedResult.Saturation : result.Saturation)
                : null;
            if (saturationMap is not null)
            {
                logger.LogInformation("  [SPCC] saturation map found beside the master; stars touching a saturated pixel are dropped");
            }

            // 2.5) AI enhancement: the canonical program (BlurX-first, split or whole-frame) on the master ->
            //      _sharpened.fits (+ _sharpened_autocrop.fits). The raw masters are never
            //      overwritten. ONE white balance is solved, on the LINEAR master before the
            //      enhance (SPCC, then deblur, gradient, stars, denoise; measured, not PixInsight's:
            //      docs/architecture/stacking-render-pipeline.md), and a
            //      broadband SPCC fit is multiplied into the pixels the enhance sees. That one
            //      balance renders the preview PNG AND the --split-plates stars / starless TIFFs.
            if (enhance && sharpenPipeline is not null)
            {
                enhanced = await EnhanceAndWriteAsync(
                    result, masterPath, solvedWcs, croppedWcs, strategy,
                    croppedResult, autocropRect, enhanceBlend, splitPlates, enhanceOptions,
                    refMeta, renderer, outputs, previewBoost, ultraHdrPeakNits, inherited, alignment, saturationMap, ct);
                render = enhanced.Value.Render;
            }
            else if (enhance && sharpenPipeline is null)
            {
                logger.LogWarning("  [enhance] requested but SharpenPipeline not registered; skipping");
            }

            // 3) Raw-master preview PNG -- only when NOT enhancing (the enhance path renders
            //      its own preview from the enhanced master's SPCC solve above). The raw master
            //      is its own stats source here (no gradient correction available pre-enhance).
            if (!enhance && (renderPreviewPng || emitUltraHdr) && renderer is not null)
            {
                render = await RenderPreviewAsync(
                    renderer, master, croppedResult?.Master, refMeta, solvedWcs, croppedWcs,
                    masterPath, autocropRect, previewBoost, outputs, ultraHdrPeakNits, inherited, saturationMap, ct);
            }
        }
        finally
        {
            // The master is what the run is for: it is on the disk, whole, whatever becomes of its preview.
            await writing;
        }

        // 4) Stamp the colour calibration onto every linear master this run produced.
        //
        // It has to be an append rather than a card in IntegrationFitsWriter, because the white
        // balance does not EXIST when the raw FITS is written: it is solved at step 2.5, or inside
        // the renderer at 3, by which point the file is already on disk. The alternative would be
        // reordering the whole write around the solve, for a header edit that costs milliseconds.
        //
        // Provenance travels WITH the numbers. An inherited triple keeps the donor's source,
        // because how a white balance was derived is a fact about the white balance -- asking
        // "did SPCC run in THIS process" labels a real photometric calibration as a grey-world
        // fallback the moment it is inherited.
        //
        // --inherit-wb with no render (--output-format none) still records the stated triple: a layer
        // built to be COMBINED with another (a comet layer) otherwise carried no WBSOURCE/WBRED/WBGREEN/
        // WBBLUE, and anything rendering it later had to solve its own from a starless plate.
        var rendered = render is { WhiteBalance: not null } drawn ? inherited ?? drawn.Solved : null;
        // The raw masters keep their UNBALANCED pixels and carry the triple still to apply: the linear solve's when
        // the enhance made one, else the render's, else the inherited one.
        if ((enhanced?.Linear ?? rendered ?? inherited) is { } linear)
        {
            await StampColourCalibrationAsync(RawMasterPaths(masterPath, croppedResult is not null), linear with { Applied = false }, ct);
        }
        // An enhanced master whose balance went into its pixels was WRITTEN with the cards saying so (its metadata
        // carries them). One whose balance stayed a display multiplier (the sky-background fallback)
        // carries the multiplier its preview was rendered with: the linear solve's, with its own source (the render
        // was handed it, so the render's diagnostics cannot say it was SPCC), else whatever the render solved itself.
        if (enhanced is { Written: true, Applied: null } && (enhanced.Value.Linear ?? rendered) is { } display)
        {
            await StampColourCalibrationAsync(EnhancedMasterPaths(masterPath, croppedResult is not null), display with { Applied = false }, ct);
        }

        logger.LogInformation("  [post] total {Ms} ms", sw.ElapsedMilliseconds);
        return new MasterWriteResult(result, solvedWcs, enhanced?.Spcc ?? render?.Spcc,
            enhance && sharpenPipeline is null ? "this program has nothing to enhance with" : enhanced?.Failure);

        void StateFocalLength(WCS solved)
        {
            // Standard formula: focalLen_mm = pixelSize_um * bin
            // * 206.265 / pixelScale_arcsec. The source-frame
            // FOCALLEN is whatever the capture software wrote;
            // the plate-solve pixel scale is empirically what
            // the optical train actually produced. Stamp the
            // derived value on the master so the emitted FITS
            // header carries a focal length consistent with
            // the embedded WCS.
            var pxScale = solved.PixelScaleArcsec;
            if (refMeta.PixelSizeX > 0 && refMeta.BinX > 0 && !double.IsNaN(pxScale) && pxScale > 0)
            {
                var effectivePxSize = refMeta.PixelSizeX * refMeta.BinX;
                var derivedFL = CoordinateUtils.FocalLengthMm(effectivePxSize, pxScale);
                if (!double.IsNaN(derivedFL))
                {
                    var rounded = (int)Math.Round(derivedFL);
                    var headerFL = master.ImageMeta.FocalLength;
                    if (rounded > 0 && rounded != headerFL)
                    {
                        logger.LogInformation("  [focalLen] header={Header}mm -> solved={Solved}mm", headerFL, rounded);
                        master = WithUpdatedFocalLength(master, rounded);
                        result = result with { Master = master };
                        if (croppedResult is not null)
                        {
                            croppedResult = croppedResult with { Master = WithUpdatedFocalLength(croppedResult.Master, rounded) };
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Writes the linear master and its autocrop, each with its maps, all of them side by side. The master's failure is the run's; the autocrop's is said, and the
    /// master stands without it.
    /// </summary>
    private Task WriteFilesAsync(
        string masterPath, IntegrationResult master, WCS? wcs, IntegrationResult? cropped, WCS? croppedWcs, PixelRect autocropRect,
        IntegrationStrategyKind strategy, AlignmentProvenance? alignment, BitMatrix[]? badPixelMask) => Task.Run(() =>
        {
            ParallelFor.Run(cropped is null ? 1 : 2, i =>
            {
                if (i == 0)
                {
                    IntegrationFitsWriter.Write(masterPath, master, wcs, strategy, alignment: alignment, badPixelMask: badPixelMask, logger: logger);
                    logger.LogInformation("  wrote {Path}{Wcs}", masterPath, wcs is null ? "" : " (WCS embedded)");
                }
                else if (cropped is not null)
                {
                    try
                    {
                        var cropFitsPath = WithSuffix(masterPath, "_autocrop");
                        IntegrationFitsWriter.Write(cropFitsPath, cropped, croppedWcs, strategy, alignment: alignment?.ForCrop(autocropRect.X, autocropRect.Y), logger: logger);
                        logger.LogInformation("  wrote {Path} (crop {W}x{H})", cropFitsPath, autocropRect.Width, autocropRect.Height);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning("  [autocrop] failed: {Type}: {Msg}", ex.GetType().Name, ex.Message);
                    }
                }
            });
        }, CancellationToken.None);

    /// <summary>What <see cref="EnhanceAndWriteAsync"/> did with the colour: the white balance solved on the linear
    /// master (<paramref name="Linear"/>), the one multiplied into the enhanced pixels (<paramref name="Applied"/>, null
    /// when it stayed a display multiplier), SPCC's diagnostics, the preview render, whether the enhanced masters
    /// were written with all that belongs to them, and why there are none (<paramref name="Failure"/>).</summary>
    private readonly record struct EnhanceOutcome(
        PreviewRender? Render, ColourCalibration? Linear, ColourCalibration? Applied, SpccDiagnostics? Spcc, bool Written, string? Failure = null);

    private MasterPreviewRenderer NewRenderer(PictureColours colours) => new(catalogDb, logger) { Colours = colours, White = White };

    // How this master's pictures are coloured: as asked, save for a mono master, which has no colours, and for a palette on one
    // that names a filter passing more than lines, whose colours are its own. A run may hold both kinds.
    private async Task<PictureColours> ColoursForAsync(Image master, ImageMeta refMeta, CancellationToken ct)
    {
        if (Colours is PictureColours.Auto || master.ChannelCount < 3)
        {
            return PictureColours.Auto;
        }

        if (Colours.Palette is { } palette && await MasterPreviewRenderer.NamesABroadbandFilterAsync(refMeta, master.ChannelCount, ct))
        {
            logger.LogInformation("  [colours] the palette {Palette} mixes hydrogen and oxygen, and this master's filter passes more than their lines: its measured colours are shown", palette.Name);
            return PictureColours.Measured;
        }

        return Colours;
    }

    private static ImmutableArray<string> RawMasterPaths(string masterPath, bool hasAutocrop)
        => hasAutocrop ? [masterPath, WithSuffix(masterPath, "_autocrop")] : [masterPath];

    private static ImmutableArray<string> EnhancedMasterPaths(string masterPath, bool hasAutocrop)
        => hasAutocrop
            ? [WithSuffix(masterPath, "_sharpened"), WithSuffix(masterPath, "_sharpened_autocrop")]
            : [WithSuffix(masterPath, "_sharpened")];

    /// <summary>
    /// Writes <c>WBSOURCE</c> / <c>WBRED</c> / <c>WBGREEN</c> / <c>WBBLUE</c>, and <c>WBWHITE</c> beside a balance measured from stars, onto
    /// the linear masters.
    ///
    /// <para><b>Why the white balance has to be ON the file.</b> SPCC fits against catalogue stars, so a
    /// STAR-REMOVED plate cannot re-derive it -- not merely with difficulty, but at all. A comet layer is
    /// starless by construction, so unless it inherits the star layer's calibration the two cannot be
    /// combined into one image. In memory the triple only ever reached <c>GroupResult.Spcc</c>, where it
    /// died with the process.</para>
    ///
    /// <para><b>Only the white balance travels.</b> Background neutralisation stays per-plate, solved
    /// from a plate's own pixels: grafting one plate's bg-neut onto another whose background differs
    /// double-corrects it into a colour cast, which is the regression --split-plates already learned.</para>
    ///
    /// <para>Best-effort by design. A master that fails to take the cards is still a perfectly good
    /// master, so a stamping failure is a warning and never fails the group.</para>
    /// </summary>
    private async Task StampColourCalibrationAsync(ImmutableArray<string> targets, ColourCalibration calibration, CancellationToken ct)
    {
        var (wb, source) = (calibration.Gains, calibration.Source);
        // A guess from the sky holds nothing to be white.
        FitsHeaderEditor.CardEdit[] white = source is ColourCalibrationSource.Spcc
            ? [FitsHeaderEditor.StringCard(ColourWhiteExtensions.Card, calibration.White.CardValue, "What the white balance holds to be white")]
            : [];
        // Whatever a card of these holds is replaced: nothing else writes them, so there is no user value to preserve.
        FitsHeaderEditor.CardEdit[] cards =
        [
            FitsHeaderEditor.StringCard("WBSOURCE", ColourCalibration.CardOf(source), "How the white balance was derived"),
            FitsHeaderEditor.NumericCard("WBRED", wb.R, "Red white-balance multiplier"),
            FitsHeaderEditor.NumericCard("WBGREEN", wb.G, "Green white-balance multiplier"),
            FitsHeaderEditor.NumericCard("WBBLUE", wb.B, "Blue white-balance multiplier"),
            .. white,
        ];
        var stamped = 0;
        foreach (var target in targets)
        {
            if (!File.Exists(target))
            {
                continue;
            }
            try
            {
                // All at once, and where the header stands: the file is this run's own.
                var result = await FitsHeaderEditor.StampOwnAsync(target, cards, ct);
                if (result.Outcome is not FitsHeaderEditor.TagOutcome.Tagged)
                {
                    logger.LogWarning("  [colourCal] could not stamp {Path}: {Outcome} {Detail}", target, result.Outcome, result.Detail);
                    continue;
                }
                stamped++;
            }
            catch (Exception ex)
            {
                logger.LogWarning("  [colourCal] could not stamp {Path}: {Type}: {Msg}",
                    target, ex.GetType().Name, ex.Message);
            }
        }

        logger.LogInformation("  [colourCal] {Source} WB ({R:F3}, {G:F3}, {B:F3}) stamped onto {Count} master(s)",
            source, wb.R, wb.G, wb.B, stamped);
    }

    /// <summary>
    /// Gate for routing the plate-solve through the autocrop instead of
    /// the full master. Autocrop is the intersection of all channels'
    /// non-NaN regions, so it sidesteps NaN-propagation hazards in
    /// <see cref="Image.Downsample"/> and <see cref="Image.Background"/>.
    /// We only take that path when the cropped image still has enough
    /// sky to reasonably converge:
    /// <list type="bullet">
    ///   <item>Area &gt;= 40% of full canvas -- below this the crop is
    ///   "brutal" enough that we may not have enough overlap with the
    ///   catalog query window (which is sized to the full FOV).</item>
    ///   <item>Smallest cropped side spans &gt;= 0.3 deg of sky -- on a
    ///   narrow-FOV scope (e.g. C8 @ 2032mm) a 40% area crop could still
    ///   collapse to a sub-tenth-degree slice. Below ~0.3 deg the
    ///   Tycho-2 catalog within the crop has too few stars for the
    ///   brightness-rank match to be stable.</item>
    /// </list>
    /// Either threshold failing returns the full master as the plate-
    /// solve input. The Downsample NaN-aware fix makes that path work
    /// for typical narrow-ring drizzle masters; broader pathologies
    /// (heavy short-FOV crop) accept the catalog overlap risk.
    /// </summary>
    private static bool PreferAutocropForPlateSolve(PixelRect crop, Image master, ImageDim? imageDim)
    {
        const double MinAreaRatio = 0.40;
        const double MinSideDeg = 0.30;
        const double ArcSecPerDeg = 3600.0;

        if (crop.Width <= 0 || crop.Height <= 0) return false;

        var fullArea = (long)master.Width * master.Height;
        var cropArea = (long)crop.Width * crop.Height;
        if (fullArea <= 0 || (double)cropArea / fullArea < MinAreaRatio) return false;

        if (imageDim is { PixelScale: var pxScale and > 0 })
        {
            var minSideArcsec = pxScale * Math.Min(crop.Width, crop.Height);
            if (minSideArcsec / ArcSecPerDeg < MinSideDeg) return false;
        }

        return true;
    }

    private static string WithSuffix(string path, string suffix)
    {
        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        return Path.Combine(dir, stem + suffix + ext);
    }

    /// <summary>
    /// Runs the canonical AI enhancement pipeline against the master and
    /// writes the sharpened sibling FITS files. Cropping the enhanced master
    /// to <paramref name="autocropRect"/> reuses the same single forward pass
    /// for the autocrop variant; the raw master FITS (already on disk) is
    /// untouched. The white balance is solved ONCE, on the linear master BEFORE the
    /// enhance (SPCC, then deblur, gradient, stars, denoise; measured, not PixInsight's:
    /// docs/architecture/stacking-render-pipeline.md); a
    /// broadband SPCC fit is multiplied into the pixels the enhance sees and the enhanced
    /// masters say so (<see cref="ColourCalibration.Applied"/>), and anything else stays a
    /// display multiplier. That one balance renders the preview PNG and (with
    /// <paramref name="splitPlates"/>) the stars / starless TIFFs, so all three share the
    /// calibration and the plates Screen-blend back to the preview. Failures log + return
    /// without throwing so a misbehaving model never breaks the canonical stacking output;
    /// the linear solve is returned either way, for the raw masters' cards.
    /// </summary>
    private async Task<EnhanceOutcome> EnhanceAndWriteAsync(
        IntegrationResult master,
        string masterPath,
        WCS? solvedWcs,
        WCS? croppedWcs,
        IntegrationStrategyKind strategy,
        IntegrationResult? croppedResult,
        PixelRect autocropRect,
        float enhanceBlend,
        bool splitPlates,
        EnhanceOptions enhanceOptions,
        ImageMeta refMeta,
        MasterPreviewRenderer? renderer,
        MasterRenderOutputs outputs,
        MaskedBoostOptions? previewBoost,
        float ultraHdrPeakNits,
        ColourCalibration? inheritedWhiteBalance,
        AlignmentProvenance? alignment,
        Image? saturationMap,
        CancellationToken ct)
    {
        Debug.Assert(sharpenPipeline is not null, "EnhanceAndWriteAsync called without SharpenPipeline -- guard upstream");
        var sw = Stopwatch.StartNew();

        // Give the integration's working set back before enhancing. The input-frame
        // arrays (held by the InRam sink) are dead by now but linger on the LOH.
        // The AI enhancers run on DirectML, and on an INTEGRATED GPU (e.g. the
        // Snapdragon Adreno on win-arm64) system RAM IS VRAM -- a bloated managed
        // heap starves GPU allocations and triggers a device-removed / TDR
        // (887A0007). This bites hardest with the RC-Astro backend: it's a separate
        // process that re-hydrates its OWN copy of the image + ONNX/GPU staging on
        // top of our heap. Gated to the enhance path, so the normal stack loop never
        // pays for it.
        var heapBeforeGB = GC.GetTotalMemory(forceFullCollection: false) / 1e9;
        ManagedHeap.GiveBack();
        logger.LogDebug("  [enhance] gave back what is no longer used: {Before:F2} GB in use before, {After:F2} GB after",
            heapBeforeGB, GC.GetTotalMemory(forceFullCollection: false) / 1e9);

        // ONE white balance, solved on the LINEAR master before the enhance (the crop where there is one, as the preview
        // renders it): SPCC first and then every enhancer, an order measured rather than PixInsight's (#1399). Solved on the enhanced master instead
        // it read the stars the deblur and the denoise had reshaped, 5 to 26 percent bluer on Centaurus A
        // (docs/architecture/stacking-render-pipeline.md). A balance measured from the stars is multiplied into the pixels the
        // enhance sees (WhiteBalanceSolve.ToApply); a guess from the sky stays a display multiplier, shared by the preview.
        // An inherited triple is the caller's statement and is not re-solved; whether it is photometric is still a
        // property of THIS frame's filter.
        WhiteBalanceSolve solve = default;
        ColourCalibration? toApply = null;
        if (master.Master.ChannelCount >= 3)
        {
            if (inheritedWhiteBalance is { } inherited)
            {
                // Applied describes the DONOR's pixels (its WBAPPLD card), never this master's, which are as integrated:
                // asked about the donor's flag, a triple from a balanced donor stayed a display multiplier and this master
                // was enhanced unbalanced (#1399).
                var stated = inherited with { Applied = false };
                solve = new WhiteBalanceSolve(stated, null, LineSelective: await MasterPreviewRenderer.IsLineSelectiveAsync(refMeta, master.Master.ChannelCount, ct));
                toApply = await MasterPreviewRenderer.StatedToApplyAsync(stated, refMeta, ct: ct);
            }
            else
            {
                solve = await (renderer ?? NewRenderer(PictureColours.Auto)).SolveWhiteBalanceAsync(
                    croppedResult?.Master ?? master.Master, croppedResult is not null ? croppedWcs : solvedWcs, refMeta, ct, saturationMap);
                toApply = solve.ToApply;
            }
            if (toApply is { } applying)
            {
                logger.LogInformation("  [enhance] {Source} white balance ({R:F3}, {G:F3}, {B:F3}) applied to the linear master before the enhance",
                    ColourCalibration.CardOf(applying.Source), applying.R, applying.G, applying.B);
            }
            else if (solve.Calibration is { } display)
            {
                logger.LogInformation("  [enhance] {Source} white balance ({R:F3}, {G:F3}, {B:F3}) stays a display multiplier ({Why})",
                    ColourCalibration.CardOf(display.Source), display.R, display.G, display.B,
                    display.Source is ColourCalibrationSource.Spcc ? "nothing is known of how the camera sees colour" : "a guess from the sky, measured on no star");
            }
        }

        // What fails after this is true (a preview, a plate's own file) leaves an enhanced master behind, whole.
        var isWritten = false;
        try
        {
            // Linear-in / linear-out, with the per-step Blend exposed via
            // --enhance-blend. GhsStretch / dual-stretch are deliberately NOT
            // included -- a stacked master stays in linear photon-space so
            // downstream PixInsight / Affinity / tianwen-render workflows apply
            // their own stretch. The program's shape (split with a star remover,
            // BlurX-first where a deblurrer serves, whole-frame otherwise) is
            // SharpenPipeline.CanonicalProgram's whole job, so it is read from
            // there rather than restated here.
            var blend = Math.Clamp(enhanceBlend, 0f, 1f);
            var program = sharpenPipeline.CanonicalProgram(master.Master, enhanceOptions) with
            {
                WhiteBalance = toApply,
                DeblurBlend = blend,
                StellarBlend = blend,
                DeconvolveBlend = blend,
                DenoiseBlend = blend,
            };
            // --split-plates exports the split program's stars / starless lineage, and only a star
            // remover produces one. Without it the master is enhanced whole-frame and there is nothing
            // to export, which has to be said: a flag that silently writes nothing reads as a bug.
            var keepPlates = splitPlates && program.SplitStars;
            if (splitPlates && !keepPlates)
            {
                logger.LogWarning("  [split-plates] skipped: no star remover serves this master (RC-Astro StarXTerminator is not installed or not licensed, and TianWen's own remover's weights are not installed), so it is enhanced whole-frame and has no stars / starless plates");
            }
            if (enhanceOptions.RemoveHalos && !program.SplitStars)
            {
                logger.LogWarning("  [remove-halos] skipped: no star remover serves this master, so it is enhanced whole-frame and keeps its halos (a halo is taken off the starless plate)");
            }
            // --split-plates keeps the stars / starless lineage so the SAME pass
            // feeds the per-plate TIFF export; otherwise discard intermediates.
            // The stacker's own coverage plane, on the master's grid, for the denoise's bound (#2652); and the master's plate
            // solution on that grid, from which a remover that reads catalogue planes is given the frame's scene (#2722).
            var request = new SharpenRequest(master.Master, program.ToSteps(),
                KeepIntermediates: keepPlates ? SharpenIntermediates.StarsAndStarlessLineage : SharpenIntermediates.None,
                Coverage: master.Coverage, Wcs: solvedWcs);
            var sharpenResult = await sharpenPipeline.ProcessAsync(request, enhanceOptions, enhanceProgress, ct);
            if (sharpenResult.Final is not { } enhancedMaster)
            {
                logger.LogWarning("  [enhance] SharpenPipeline returned no Final image; skipping write");
                return new EnhanceOutcome(null, solve.Calibration, null, solve.Spcc, Written: false, "no step of it had anything to do");
            }

            // Reuse the original IntegrationResult shell (FrameCount, RejectionMap,
            // MeanRejectionRate) so IntegrationFitsWriter keeps the same provenance
            // headers; just swap Master for the enhanced pixels. The standard error is NOT carried: it measures the
            // integration's noise, which the enhance changed, so beside these pixels it would state the wrong thing.
            var sharpenedPath = WithSuffix(masterPath, "_sharpened");
            IntegrationFitsWriter.Write(sharpenedPath, master with { Master = enhancedMaster, StandardError = null }, solvedWcs, strategy, alignment: alignment,
                modifiedBy: SharpenPipeline.SoftwareModifier, logger: logger);
            logger.LogInformation("  wrote {Path} (enhance blend={Blend:F2}, {Ms} ms)", sharpenedPath, blend, sw.ElapsedMilliseconds);

            Image? enhancedCropped = null;
            if (croppedResult is not null)
            {
                enhancedCropped = CropImage(enhancedMaster, autocropRect);
                var sharpenedCropPath = WithSuffix(masterPath, "_sharpened_autocrop");
                IntegrationFitsWriter.Write(sharpenedCropPath, croppedResult with { Master = enhancedCropped, StandardError = null }, croppedWcs, strategy, alignment: alignment,
                    modifiedBy: SharpenPipeline.SoftwareModifier, logger: logger);
                logger.LogInformation("  wrote {Path} (crop {W}x{H})", sharpenedCropPath, autocropRect.Width, autocropRect.Height);
            }
            isWritten = true;

            // The preview and the --split-plates TIFFs share the ONE white balance solved on the linear master: none of
            // their own where it is already in the pixels (the renderer reads that off the metadata), else the solved
            // multiplier. Only a master with no balance to share (no stars to solve on) has one solved here. Background
            // neutralisation stays per image. The stars-only + denoised-starless plates are the kept lineage
            // (StarsAndStarlessLineage above) -- NO second AI pass.
            var renderPreviewPng = (outputs & MasterRenderOutputs.PreviewPng) != 0;
            var emitUltraHdr = (outputs & MasterRenderOutputs.UltraHdr) != 0;
            PreviewRender? spcc = null;
            if (renderer is not null && (renderPreviewPng || emitUltraHdr || keepPlates))
            {
                var solveImg = enhancedCropped ?? enhancedMaster;
                var solveWcs = enhancedCropped is not null ? croppedWcs : solvedWcs;
                // The Ultra HDR JPEG and (when requested) the PNG share the same path stem +
                // crop; the display artifacts are always the autocrop when there is one.
                var pngStem = enhancedCropped is not null
                    ? WithSuffix(masterPath, "_autocrop")
                    : masterPath;
                var pngPath = renderPreviewPng
                    ? Path.ChangeExtension(pngStem, ".png")
                    : string.Empty;   // solve-only / uhdr-only: the renderer skips the PNG write on an empty path
                var uhdrPath = emitUltraHdr ? Path.ChangeExtension(pngStem, ".jpg") : null;
                var render = await renderer.RenderAsync(
                    solveImg, refMeta, solveWcs, statsSource: solveImg, pngPath, statsWcs: solveWcs,
                    peakNits: ultraHdrPeakNits, whiteBalanceOverride: sharpenResult.AppliedWhiteBalance is null ? solve.Calibration?.Gains : null,
                    maskedBoost: previewBoost, ultraHdrPath: uhdrPath, colourIsAGuess: solve.ColourIsAGuess, ct: ct);
                spcc = render;

                if (keepPlates)
                {
                    // Each plate self-stretches from its own pixels and shares ONLY the
                    // master's one SPCC white balance (render.WhiteBalance) -- the
                    // PixInsight order: WB once, then a per-plate stretch. Sharing the
                    // master's full uniforms (render.Uniforms) would graft the master's
                    // bg-neut onto a plate whose background differs and tint it.
                    var stars = sharpenResult.SharpenedStars ?? sharpenResult.StarsOnly;
                    var starless = sharpenResult.DenoisedStarless ?? sharpenResult.DeconvolvedStarless ?? sharpenResult.Starless;
                    var doCrop = croppedResult is not null;
                    if (stars is not null)
                    {
                        await RenderPlateTiffAsync(renderer, stars, render.WhiteBalance, solve.ColourIsAGuess, WithSuffix(masterPath, "_stars"), doCrop, autocropRect, ct);
                    }
                    if (starless is not null)
                    {
                        await RenderPlateTiffAsync(renderer, starless, render.WhiteBalance, solve.ColourIsAGuess, WithSuffix(masterPath, "_starless"), doCrop, autocropRect, ct);
                    }
                }
            }

            enhancedCropped?.Release();
            enhancedMaster.Release();
            if (keepPlates)
            {
                sharpenResult.Starless?.Release();
                sharpenResult.StarsOnly?.Release();
                sharpenResult.SharpenedStars?.Release();
                sharpenResult.DeconvolvedStarless?.Release();
                sharpenResult.DenoisedStarless?.Release();
            }
            return new EnhanceOutcome(spcc, solve.Calibration, sharpenResult.AppliedWhiteBalance, solve.Spcc, Written: true);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("  [enhance] cancelled after {Ms} ms", sw.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("  [enhance] failed after {Ms} ms: {Type}: {Msg}", sw.ElapsedMilliseconds, ex.GetType().Name, ex.Message);
            return new EnhanceOutcome(null, solve.Calibration, null, solve.Spcc, Written: false, isWritten ? null : ex.Message);
        }
    }

    /// <summary>
    /// Renders the preview PNG from the RAW master -- always the autocrop (NaN-ring-free)
    /// unless coverage is full and there is no <c>_autocrop.fits</c>, in which case the
    /// bare master PNG is it. The render image IS its own stats source (raw stats + raw
    /// render): this is the only solve combination that is colour-neutral for BOTH the
    /// near-zero-background drizzle masters and the high-pedestal non-drizzle masters.
    /// (The split plates are rendered separately from the enhanced master in
    /// <see cref="EnhanceAndWriteAsync"/>.) Returns the SPCC diagnostics for the CLI
    /// summary.
    /// </summary>
    private async Task<PreviewRender?> RenderPreviewAsync(
        MasterPreviewRenderer renderer,
        Image fullMaster, Image? cropMaster, ImageMeta sensorMeta,
        WCS? fullWcs, WCS? cropWcs, string masterPath, PixelRect autocropRect,
        MaskedBoostOptions? previewBoost, MasterRenderOutputs outputs, float ultraHdrPeakNits,
        ColourCalibration? inheritedWhiteBalance,
        Image? saturationMap,
        CancellationToken ct)
    {
        var previewImg = cropMaster ?? fullMaster;
        var previewWcs = cropMaster is not null ? cropWcs : fullWcs;
        // Display artifacts (PNG + Ultra HDR JPEG) share the same stem + crop.
        var pngStem = cropMaster is not null ? WithSuffix(masterPath, "_autocrop") : masterPath;
        var pngPath = (outputs & MasterRenderOutputs.PreviewPng) != 0
            ? Path.ChangeExtension(pngStem, ".png")
            : string.Empty;   // uhdr-only: RenderAsync skips the PNG write on an empty path
        var uhdrPath = (outputs & MasterRenderOutputs.UltraHdr) != 0
            ? Path.ChangeExtension(pngStem, ".jpg")
            : null;

        var render = await renderer.RenderAsync(
            previewImg, sensorMeta, previewWcs, statsSource: previewImg, pngPath, statsWcs: previewWcs,
            peakNits: ultraHdrPeakNits, whiteBalanceOverride: inheritedWhiteBalance is { } inh ? (inh.R, inh.G, inh.B) : null,
            maskedBoost: previewBoost, ultraHdrPath: uhdrPath, saturationMap: saturationMap,
            colourIsAGuess: inheritedWhiteBalance is { Source: ColourCalibrationSource.SkyBackground }
                && await MasterPreviewRenderer.IsLineSelectiveAsync(sensorMeta, previewImg.ChannelCount, ct), ct: ct);
        return render;
    }

    /// <summary>Crop the plate to the autocrop AABB (so it matches the preview's stats
    /// region) then write its stretched float TIFF -- the plate self-stretches from its own
    /// pixels and shares only <paramref name="sharedWb"/> (the master's SPCC white balance).
    /// The input <paramref name="plate"/> is owned by the caller; only the crop copy is
    /// released here.</summary>
    private async Task RenderPlateTiffAsync(
        MasterPreviewRenderer renderer, Image plate, (float R, float G, float B)? sharedWb, bool colourIsAGuess,
        string fitsBasePath, bool doCrop, PixelRect autocropRect, CancellationToken ct)
    {
        var src = doCrop ? CropImage(plate, autocropRect) : plate;
        try
        {
            await renderer.RenderStretchedPlateTiffAsync(src, sharedWb, Path.ChangeExtension(fitsBasePath, ".tif"), colourIsAGuess, ct);
        }
        finally
        {
            if (doCrop) src.Release(); // CropImage allocated a copy; the original plate is released by the caller
        }
    }

    internal static IntegrationResult CropIntegrationResult(IntegrationResult full, PixelRect rect)
    {
        // Both sidecars are per-pixel maps OF the master, so both follow it through the crop. The
        // rejection map is null for a strategy that rejects nothing (drizzle), and the coverage plane
        // was not being cropped at all: the autocrop master came out 2628x2919 beside a 3414x3121
        // coverage sidecar, a sidecar describing a different picture. Nothing had caught it because
        // until this commit only drizzle wrote coverage, and drizzle put it in the rejection slot,
        // which WAS cropped.
        var croppedMaster = CropImage(full.Master, rect);
        var croppedRejection = full.RejectionMap is { } rejection ? CropImage(rejection, rect) : null;
        var croppedCoverage = full.Coverage is { } coverage ? CropImage(coverage, rect) : null;
        var croppedStandardError = full.StandardError is { } standardError ? CropImage(standardError, rect) : null;
        var croppedSaturation = full.Saturation is { } saturation ? CropImage(saturation, rect) : null;
        return full with
        {
            Saturation = croppedSaturation,
            Master = croppedMaster,
            RejectionMap = croppedRejection,
            Coverage = croppedCoverage,
            StandardError = croppedStandardError,
        };
    }

    private static Image WithUpdatedFocalLength(Image src, int focalLengthMm)
    {
        var data = new float[src.ChannelCount][,];
        for (var c = 0; c < src.ChannelCount; c++)
        {
            data[c] = src.GetChannelArray(c);
        }
        var meta = src.ImageMeta with { FocalLength = focalLengthMm };
        return new Image(data, src.BitDepth, src.MaxValue, src.MinValue, src.Pedestal, meta, src.SamplesAreUnitReferred);
    }

    // Hoisted onto Image so the viewer's save can crop the same way this does. Kept as a named
    // local here because the call sites read as pipeline steps, not as image arithmetic.
    private static Image CropImage(Image src, PixelRect rect) => src.Crop(rect);
}
